using IgorBot.Core;
using IgorBot.Schema;
using IgorBot.Util;

using MongoDB.Entities;

namespace IgorBot.Services;

internal interface IStatusPanelReconciliationService
{
    Task ReconcileAllAsync(CancellationToken ct = default);

    Task ReconcileGuildAsync(ulong guildId, CancellationToken ct = default);
}

/// <summary>
///     Repairs stranger status panels whose buttons no longer match the member's lifecycle.
///     Database-tracked panels are reconciled on every run. Channel history is backfilled once, then only new
///     messages are read.
/// </summary>
internal sealed class StatusPanelReconciliationService(
    DB db,
    IGuildConfigService guildConfigService,
    IStatusPanelReconciliationClient client,
    IDiscordReadinessService readiness,
    ILogger<StatusPanelReconciliationService> logger) : IStatusPanelReconciliationService
{
    internal int PageSize { get; init; } = 100;

    /// <summary>
    ///     Pages read per phase before the run stops and leaves the cursor for the next startup or manual job.
    ///     One page is one Discord history request; cancellation still stops the scan between pages.
    /// </summary>
    internal int MaxPagesPerRun { get; init; } = 100;

    public async Task ReconcileAllAsync(CancellationToken ct = default)
    {
        foreach (GuildConfig config in await guildConfigService.GetAllAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            await ReconcileGuildAsync(config.GuildId, ct);
        }
    }

    public Task ReconcileGuildAsync(ulong guildId, CancellationToken ct = default) =>
        SingleFlight.RunAsync(
            $"status-panel-reconciliation:{guildId}",
            () => ReconcileCoreAsync(guildId, ct),
            logger);

    private async Task ReconcileCoreAsync(ulong guildId, CancellationToken ct)
    {
        GuildConfig? config = await guildConfigService.GetAsync(guildId, ct);
        if (config is null)
        {
            return;
        }

        if (!client.IsGuildAvailable(guildId))
        {
            if (readiness.IsGuildReady(guildId))
            {
                logger.LogWarning(
                    "Guild {GuildId} not present in client, skipping status panel reconciliation", guildId);
            }
            else
            {
                logger.LogDebug(
                    "Guild {GuildId} not yet available, skipping status panel reconciliation", guildId);
            }

            return;
        }

        logger.LogInformation("Running status panel reconciliation for guild {GuildId}", guildId);
        IReadOnlyDictionary<ulong, LiveMember> roster = await client.GetRosterAsync(guildId, ct);
        HashSet<ulong> handled = [];
        int tracked = await ReconcileTrackedAsync(config, roster, handled, ct);
        int history = config.StrangerStatusChannelId == 0
            ? 0
            : await ReconcileHistoryAsync(config, roster, handled, ct);
        logger.LogInformation(
            "Status panel reconciliation for guild {GuildId} done: tracked={Tracked} historyEdits={History}",
            guildId, tracked, history);
    }

    private async Task<int> ReconcileTrackedAsync(
        GuildConfig config,
        IReadOnlyDictionary<ulong, LiveMember> roster,
        HashSet<ulong> handled,
        CancellationToken ct)
    {
        List<GuildMember> tracked = await db.Find<GuildMember>()
            .Match(member => member.GuildId == config.GuildId && member.Application != null)
            .ExecuteAsync(ct);
        int changes = 0;
        foreach (GuildMember member in tracked)
        {
            ct.ThrowIfCancellationRequested();
            if (member.Application is null)
            {
                continue;
            }

            ulong messageId = member.Application.MessageId;
            try
            {
                (bool skipInHistory, bool changed) = await ReconcileOneTrackedAsync(config, member, roster, ct);
                if (skipInHistory)
                {
                    handled.Add(messageId);
                }

                if (changed)
                {
                    changes++;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Keep the database link so the next run retries, and don't let this message stall history.
                handled.Add(messageId);
                logger.LogError(ex, "Failed to reconcile tracked status panel for {MemberId}", member.ID);
            }
        }

        return changes;
    }

    private async Task<(bool SkipInHistory, bool Changed)> ReconcileOneTrackedAsync(
        GuildConfig config,
        GuildMember member,
        IReadOnlyDictionary<ulong, LiveMember> roster,
        CancellationToken ct)
    {
        StrangerApplicationEmbed application = member.Application!;
        PanelFetch fetch = await client.GetPanelAsync(config.GuildId, application.ChannelId, application.MessageId, ct);
        if (fetch.Kind == PanelFetchKind.Unavailable)
        {
            logger.LogWarning(
                "Status panel {MessageId} for {MemberId} could not be read; will retry",
                application.MessageId, member.ID);
            return (true, false);
        }

        if (fetch.Kind == PanelFetchKind.Missing || fetch.Panel is null)
        {
            TrackedWidgetReconcileResult detached = await member.ReconcileTrackedWidgetAsync(
                db,
                application.MessageId,
                new TrackedWidgetReconciliation(null, null, null, false, false, true),
                (_, _) => Task.FromResult(false));
            if (detached == TrackedWidgetReconcileResult.Applied)
            {
                logger.LogInformation(
                    "Detached missing status panel {MessageId} for {MemberId}", application.MessageId, member.ID);
            }

            return (detached == TrackedWidgetReconcileResult.Applied, detached == TrackedWidgetReconcileResult.Applied);
        }

        LiveMember live = await ResolveLiveAsync(config.GuildId, member.MemberId, roster, ct);
        PanelReconciliationDecision decision = StatusPanelReconciliationPolicy.DecideTracked(
            member, fetch.Panel, live, config.StrangerRoleId, config.MemberRoleId);
        if (decision.Disposition == PanelDisposition.Retry)
        {
            logger.LogInformation(
                "Deferring status panel {MessageId} for {MemberId}: live membership is unknown",
                application.MessageId, member.ID);
            return (true, false);
        }

        bool redraw = decision.Disposition == PanelDisposition.RedrawTracked;
        bool work = redraw || decision.Detach || decision.TransitionTo is not null || decision.DisableAutoKick;
        if (!work)
        {
            return (true, false);
        }

        TrackedWidgetReconcileResult result = await member.ReconcileTrackedWidgetAsync(
            db,
            application.MessageId,
            new TrackedWidgetReconciliation(
                decision.TransitionTo,
                decision.TransitionFrom,
                decision.TransitionReason,
                decision.DisableAutoKick,
                redraw,
                decision.Detach),
            (fresh, include) => client.EditTrackedAsync(fresh, include, ct));
        if (result == TrackedWidgetReconcileResult.Applied)
        {
            logger.LogInformation(
                "Reconciled status panel {MessageId} for {MemberId}: transition={Transition} redraw={Redraw} detach={Detach}",
                application.MessageId, member.ID, decision.TransitionTo, redraw, decision.Detach);
        }

        // A rejoin replaced the widget. Leave the message for the history scan.
        return (result == TrackedWidgetReconcileResult.Applied, result == TrackedWidgetReconcileResult.Applied);
    }

    private async Task<int> ReconcileHistoryAsync(
        GuildConfig config,
        IReadOnlyDictionary<ulong, LiveMember> roster,
        HashSet<ulong> handled,
        CancellationToken ct)
    {
        string stateId = $"{config.GuildId}-{config.StrangerStatusChannelId}";
        StatusPanelReconciliationState? state = await db.Find<StatusPanelReconciliationState>().OneAsync(stateId, ct);
        PanelScanCursor cursor = new(
            state?.BacklogScanComplete ?? false,
            state?.BacklogBeforeMessageId,
            state?.HighWaterMessageId ?? 0);
        int edits = 0;
        if (!cursor.BacklogComplete)
        {
            (cursor, state, int backlogEdits) = await WalkBacklogAsync(config, roster, handled, state, cursor, ct);
            edits += backlogEdits;
        }

        if (cursor.BacklogComplete)
        {
            int forwardEdits = await WalkForwardAsync(config, roster, handled, state, cursor, ct);
            edits += forwardEdits;
        }

        return edits;
    }

    private async Task<(PanelScanCursor Cursor, StatusPanelReconciliationState? State, int Edits)> WalkBacklogAsync(
        GuildConfig config,
        IReadOnlyDictionary<ulong, LiveMember> roster,
        HashSet<ulong> handled,
        StatusPanelReconciliationState? state,
        PanelScanCursor cursor,
        CancellationToken ct)
    {
        int edits = 0;
        for (int page = 0; page < MaxPagesPerRun && !cursor.BacklogComplete; page++)
        {
            ct.ThrowIfCancellationRequested();
            PanelPage batch = cursor.BacklogBeforeMessageId is ulong before
                ? await client.GetPanelsBeforeAsync(
                    config.GuildId, config.StrangerStatusChannelId, before, PageSize, ct)
                : await client.GetLatestPanelsAsync(config.GuildId, config.StrangerStatusChannelId, PageSize, ct);
            if (!batch.Messages.Any() && (batch.ChannelMissing || batch.Unavailable))
            {
                LogUnreadableHistory(config, batch);
                break;
            }

            ulong? failed = null;
            foreach (StatusPanelView message in batch.Messages)
            {
                ct.ThrowIfCancellationRequested();
                HistoryOutcome outcome = await HandleHistoryMessageAsync(config, roster, handled, message, ct);
                if (outcome == HistoryOutcome.Edited)
                {
                    edits++;
                }
                else if (outcome == HistoryOutcome.Retry)
                {
                    failed = message.MessageId;
                    break;
                }
            }

            PanelScanStep step = StatusPanelReconciliationPolicy.AdvanceBacklog(
                cursor, batch.Messages.Select(message => message.MessageId).ToArray(), PageSize, failed.HasValue);
            cursor = step.Cursor;
            state = await SaveCursorAsync(state, config, cursor);
            if (step.Halt)
            {
                break;
            }
        }

        return (cursor, state, edits);
    }

    private async Task<int> WalkForwardAsync(
        GuildConfig config,
        IReadOnlyDictionary<ulong, LiveMember> roster,
        HashSet<ulong> handled,
        StatusPanelReconciliationState? state,
        PanelScanCursor cursor,
        CancellationToken ct)
    {
        int edits = 0;
        for (int page = 0; page < MaxPagesPerRun; page++)
        {
            ct.ThrowIfCancellationRequested();
            PanelPage batch = await client.GetPanelsAfterAsync(
                config.GuildId, config.StrangerStatusChannelId, cursor.HighWaterMessageId, PageSize, ct);
            if (batch.ChannelMissing || batch.Unavailable)
            {
                LogUnreadableHistory(config, batch);
                break;
            }

            List<StatusPanelView> ordered = batch.Messages.OrderBy(message => message.MessageId).ToList();
            ulong? failed = null;
            foreach (StatusPanelView message in ordered)
            {
                ct.ThrowIfCancellationRequested();
                HistoryOutcome outcome = await HandleHistoryMessageAsync(config, roster, handled, message, ct);
                if (outcome == HistoryOutcome.Edited)
                {
                    edits++;
                }
                else if (outcome == HistoryOutcome.Retry)
                {
                    failed = message.MessageId;
                    break;
                }
            }

            PanelScanStep step = StatusPanelReconciliationPolicy.AdvanceForward(
                cursor, ordered.Select(message => message.MessageId).ToArray(), PageSize, failed);
            cursor = step.Cursor;
            await SaveCursorAsync(state, config, cursor);
            if (step.Halt || step.PageComplete)
            {
                break;
            }
        }

        return edits;
    }

    private async Task<HistoryOutcome> HandleHistoryMessageAsync(
        GuildConfig config,
        IReadOnlyDictionary<ulong, LiveMember> roster,
        HashSet<ulong> handled,
        StatusPanelView message,
        CancellationToken ct)
    {
        if (handled.Contains(message.MessageId) ||
            !StatusPanelReconciliationPolicy.TryIdentify(message, out StatusPanelIdentity identity))
        {
            return HistoryOutcome.Done;
        }

        try
        {
            GuildMember? member = await db.Find<GuildMember>().OneAsync(identity.MemberDocumentId, ct);
            if (member?.Application?.MessageId == message.MessageId)
            {
                return HistoryOutcome.Done;
            }

            LiveMember live = member is null
                ? LiveMember.NotInGuild()
                : await ResolveLiveAsync(config.GuildId, member.MemberId, roster, ct);
            PanelReconciliationDecision decision =
                StatusPanelReconciliationPolicy.DecideDetached(member, message, live);
            if (decision.Disposition == PanelDisposition.Retry)
            {
                logger.LogInformation(
                    "Deferring historical status panel {MessageId}: live membership is unknown", message.MessageId);
                return HistoryOutcome.Retry;
            }

            if (decision.Disposition != PanelDisposition.ReplaceButtons)
            {
                return HistoryOutcome.Done;
            }

            bool edited = await client.EditPreservingEmbedsAsync(
                config.GuildId, config.StrangerStatusChannelId, message.MessageId, decision.Buttons, ct);
            if (!edited)
            {
                logger.LogInformation("Historical status panel {MessageId} is already gone", message.MessageId);
                return HistoryOutcome.Done;
            }

            logger.LogInformation(
                "Cleared impossible buttons on historical status panel {MessageId} for {MemberId}",
                message.MessageId, identity.MemberDocumentId);
            return HistoryOutcome.Edited;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to reconcile historical status panel {MessageId}", message.MessageId);
            return HistoryOutcome.Retry;
        }
    }

    private async Task<LiveMember> ResolveLiveAsync(
        ulong guildId,
        ulong memberId,
        IReadOnlyDictionary<ulong, LiveMember> roster,
        CancellationToken ct)
    {
        if (roster.TryGetValue(memberId, out LiveMember live))
        {
            return live;
        }

        return await client.ConfirmAbsentMemberAsync(guildId, memberId, ct);
    }

    private async Task<StatusPanelReconciliationState> SaveCursorAsync(
        StatusPanelReconciliationState? existing,
        GuildConfig config,
        PanelScanCursor cursor)
    {
        StatusPanelReconciliationState state = existing ?? new StatusPanelReconciliationState
        {
            GuildId = config.GuildId,
            ChannelId = config.StrangerStatusChannelId
        };
        if (existing is not null &&
            state.BacklogScanComplete == cursor.BacklogComplete &&
            state.BacklogBeforeMessageId == cursor.BacklogBeforeMessageId &&
            state.HighWaterMessageId == cursor.HighWaterMessageId)
        {
            return state;
        }

        state.GuildId = config.GuildId;
        state.ChannelId = config.StrangerStatusChannelId;
        state.BacklogScanComplete = cursor.BacklogComplete;
        state.BacklogBeforeMessageId = cursor.BacklogBeforeMessageId;
        state.HighWaterMessageId = cursor.HighWaterMessageId;
        state.LastReconciledAt = DateTime.UtcNow;
        state.ID = state.GenerateNewID();
        await db.SaveAsync(state);
        return state;
    }

    private void LogUnreadableHistory(GuildConfig config, PanelPage page)
    {
        if (page.ChannelMissing)
        {
            logger.LogWarning(
                "Stranger status channel {ChannelId} is missing for guild {GuildId}; history scan paused",
                config.StrangerStatusChannelId, config.GuildId);
            return;
        }

        logger.LogWarning(
            "Status channel history for guild {GuildId} could not be read; will retry", config.GuildId);
    }

    private enum HistoryOutcome
    {
        Done,
        Edited,
        Retry
    }
}
