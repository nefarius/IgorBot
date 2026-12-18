using System.Diagnostics;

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
///     Database-tracked panels are reconciled on every run. Channel history is backfilled once, then later runs
///     read new messages and re-check panels that still depend on live membership.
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
            try
            {
                await ReconcileGuildAsync(config.GuildId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Status panel reconciliation failed for guild {GuildId}", config.GuildId);
            }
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
        Stopwatch clock = Stopwatch.StartNew();
        IReadOnlyDictionary<ulong, LiveMember> roster = await client.GetRosterAsync(guildId, ct);
        HashSet<ulong> handled = [];
        (int tracked, HashSet<ulong> watch) = await ReconcileTrackedAsync(config, roster, handled, clock, ct);
        int history = config.StrangerStatusChannelId == 0
            ? 0
            : await ReconcileHistoryAsync(config, roster, handled, watch, clock, ct);
        logger.LogInformation(
            "Status panel reconciliation for guild {GuildId} done: tracked={Tracked} historyEdits={History} elapsed={Elapsed}",
            guildId, tracked, history, FormatDuration(clock.Elapsed));
    }

    private async Task<(int Changes, HashSet<ulong> Watch)> ReconcileTrackedAsync(
        GuildConfig config,
        IReadOnlyDictionary<ulong, LiveMember> roster,
        HashSet<ulong> handled,
        Stopwatch clock,
        CancellationToken ct)
    {
        List<GuildMember> tracked = await db.Find<GuildMember>()
            .Match(member => member.GuildId == config.GuildId && member.Application != null)
            .ExecuteAsync(ct);
        // Hand off before unlinking: a restart between the two passes must not lose a panel
        // behind the history cursor. Persist the whole batch without advancing the scan.
        if (tracked.Count > 0 && config.StrangerStatusChannelId != 0)
        {
            string key = $"{config.GuildId}-{config.StrangerStatusChannelId}";
            StatusPanelReconciliationState? state = await db.Find<StatusPanelReconciliationState>().OneAsync(key, ct);
            HashSet<ulong> pending = new(state?.WatchMessageIds ?? []);
            pending.UnionWith(tracked.Where(m => m.Application?.ChannelId == config.StrangerStatusChannelId)
                .Select(m => m.Application!.MessageId));
            await SaveCursorAsync(state, config, new PanelScanCursor(
                state?.BacklogScanComplete ?? false, state?.BacklogBeforeMessageId, state?.HighWaterMessageId ?? 0), pending);
        }

        logger.LogInformation(
            "Status panel reconciliation for guild {GuildId} loaded {RosterCount} live members and {TrackedCount} tracked panels",
            config.GuildId, roster.Count, tracked.Count);

        int changes = 0;
        int processed = 0;
        int sinceProgress = 0;
        TimeSpan progressLoggedAt = TimeSpan.Zero;
        HashSet<ulong> watch = [];
        foreach (GuildMember member in tracked)
        {
            ct.ThrowIfCancellationRequested();
            processed++;
            if (member.Application is null)
            {
                LogTrackedProgress(config, clock, tracked.Count, processed, changes, ref sinceProgress, ref progressLoggedAt);
                continue;
            }

            ulong messageId = member.Application.MessageId;
            bool inHistoryChannel = member.Application.ChannelId == config.StrangerStatusChannelId;
            try
            {
                TrackedPass pass = await ReconcileOneTrackedAsync(config, member, roster, ct);
                if (pass.SkipInHistory)
                {
                    handled.Add(messageId);
                }

                if (pass.WatchMessage && inHistoryChannel)
                {
                    watch.Add(messageId);
                }

                if (pass.Changed)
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
                // The application link may already have been cleared. Remember the message so a later
                // run can revisit it after history moves the cursor past it.
                handled.Add(messageId);
                if (inHistoryChannel)
                {
                    watch.Add(messageId);
                }
                logger.LogError(ex, "Failed to reconcile tracked status panel for {MemberId}", member.ID);
            }

            LogTrackedProgress(config, clock, tracked.Count, processed, changes, ref sinceProgress, ref progressLoggedAt);
        }

        return (changes, watch);
    }

    private void LogTrackedProgress(
        GuildConfig config,
        Stopwatch clock,
        int total,
        int processed,
        int changes,
        ref int sinceProgress,
        ref TimeSpan progressLoggedAt)
    {
        sinceProgress++;
        if (total <= 1 ||
            (sinceProgress < 10 && clock.Elapsed - progressLoggedAt < TimeSpan.FromSeconds(30)))
        {
            return;
        }

        sinceProgress = 0;
        progressLoggedAt = clock.Elapsed;
        int remaining = total - processed;
        TimeSpan eta = processed == 0
            ? TimeSpan.Zero
            : TimeSpan.FromSeconds(clock.Elapsed.TotalSeconds / processed * remaining);
        logger.LogInformation(
            "Status panel reconciliation progress for guild {GuildId}: {Processed}/{Total} changed={Changed} elapsed={Elapsed} eta={Eta}",
            config.GuildId, processed, total, changes, FormatDuration(clock.Elapsed), FormatDuration(eta));
    }

    private async Task<TrackedPass> ReconcileOneTrackedAsync(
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
            return new TrackedPass(true, false, true);
        }

        if (fetch.Kind == PanelFetchKind.Missing || fetch.Panel is null)
        {
            // A missing display is not proof the application is finished. Keep an active applicant's
            // submission, timer, and screening state for the daily orphan check to confirm.
            if (member.CanShowApplicationActions && !member.HasLeftGuild)
            {
                logger.LogWarning(
                    "Status panel {MessageId} for active applicant {MemberId} is missing; keeping the application",
                    application.MessageId, member.ID);
                return new TrackedPass(true, false, false);
            }

            // The refresh under the widget gate is the membership check. The edit itself does not
            // talk to Discord, so a second probe after it cannot observe a newer role change.
            MemberStatus? missingRefreshStatus = null;
            TrackedWidgetReconcileResult detached = await member.ReconcileTrackedWidgetAsync(
                db,
                application.MessageId,
                new TrackedWidgetReconciliation(null, null, null, false, false, true),
                (_, _) => Task.FromResult(PanelEditResult.Missing),
                async fresh =>
                {
                    // The scan snapshot can be older than a click that already claimed this removal.
                    // Keep the application until that click finishes or Discord shows the member is gone,
                    // so a failed kick or ban can still roll its status back.
                    if (MemberRemovalFlight.IsInFlight(fresh.ID) ||
                        (fresh.CanShowApplicationActions && !fresh.HasLeftGuild))
                    {
                        return null;
                    }

                    // A missing message is not proof the promotion finished. Re-read roles under the
                    // gate and keep the application while Discord still contradicts the stored status.
                    // Ban status does not decide whether a missing panel can be detached.
                    LiveMember probed = await client.ProbeMemberAsync(
                        config.GuildId, fresh.MemberId, ct, checkBan: false);
                    if (MemberRemovalFlight.IsInFlight(fresh.ID))
                    {
                        return null;
                    }

                    if (probed.Membership == LiveMembership.Unknown ||
                        (StatusPanelReconciliationPolicy.IsUnconfirmedRemoval(fresh.Status) &&
                         probed.Membership != LiveMembership.NotInGuild) ||
                        StatusPanelReconciliationPolicy.KeepsApplicationUntilRolesSettle(
                            fresh, probed, config.StrangerRoleId, config.MemberRoleId))
                    {
                        return null;
                    }

                    missingRefreshStatus = fresh.Status;
                    return new TrackedWidgetReconciliation(null, null, null, false, false, true);
                },
                current => missingRefreshStatus is MemberStatus status && current.Status == status
                    ? Task.FromResult(true)
                    : RolesStillAllowDetachAsync(config, current, null, ct));
            if (detached == TrackedWidgetReconcileResult.Deferred)
            {
                logger.LogInformation(
                    "Status panel {MessageId} for {MemberId} is missing while the application is still needed; keeping it",
                    application.MessageId, member.ID);
            }

            if (detached == TrackedWidgetReconcileResult.Applied)
            {
                logger.LogInformation(
                    "Detached missing status panel {MessageId} for {MemberId}", application.MessageId, member.ID);
            }

            return detached switch
            {
                TrackedWidgetReconcileResult.Applied => new TrackedPass(true, true, false),
                TrackedWidgetReconcileResult.Superseded => new TrackedPass(false, false, true),
                _ => new TrackedPass(true, false, false)
            };
        }

        // The roster decides whether this panel is worth opening. Refresh probes under the widget
        // gate before any write, so an absence here does not need its own member or ban lookup.
        LiveMember live = roster.TryGetValue(member.MemberId, out LiveMember rosterMember)
            ? rosterMember
            : LiveMember.NotInGuild();
        PanelReconciliationDecision decision = StatusPanelReconciliationPolicy.DecideTracked(
            member, fetch.Panel, live, config.StrangerRoleId, config.MemberRoleId);
        if (decision.Disposition == PanelDisposition.Retry)
        {
            logger.LogInformation(
                "Deferring status panel {MessageId} for {MemberId}: live membership is unknown",
                application.MessageId, member.ID);
            return new TrackedPass(true, false, true);
        }

        bool redraw = decision.Disposition == PanelDisposition.RedrawTracked;
        bool work = redraw || decision.Disposition == PanelDisposition.ReplaceButtons ||
                    decision.Detach || decision.TransitionTo is not null || decision.DisableAutoKick;
        if (!work)
        {
            return new TrackedPass(true, false, true);
        }

        // The roster decision only decides that this panel needs work. The write re-reads roles under the
        // widget gate, so a role removed before the commit cannot disable auto-kick.
        PanelReconciliationDecision committed = decision;
        MemberStatus? refreshedStatus = null;
        LiveMembership? probedMembership = null;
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
            (current, include) => client.EditTrackedAsync(current, include, ct),
            async fresh =>
            {
                // A ban only changes the departure recorded for someone the database still considers present.
                LiveMember probed = await client.ProbeMemberAsync(
                    config.GuildId, fresh.MemberId, ct, checkBan: fresh.IsInGuild);
                if (MemberRemovalFlight.IsInFlight(fresh.ID))
                {
                    return null;
                }

                PanelReconciliationDecision again = StatusPanelReconciliationPolicy.DecideTracked(
                    fresh, fetch.Panel, probed, config.StrangerRoleId, config.MemberRoleId);
                if (again.Disposition == PanelDisposition.Retry)
                {
                    logger.LogInformation(
                        "Deferring status panel {MessageId} for {MemberId}: live membership is unknown",
                        application.MessageId, fresh.ID);
                    return null;
                }

                if (again.Disposition == PanelDisposition.ReplaceButtons)
                {
                    // Preserve the embed for stale stays and interrupted moderator removals.
                    // Never restore a retry in a former status channel.
                    if (again.Buttons.Count > 0 && application.ChannelId != config.StrangerStatusChannelId)
                    {
                        return null;
                    }
                    PanelEditResult edited = await client.EditPreservingEmbedsAsync(
                        config.GuildId, application.ChannelId, application.MessageId, again.Buttons, ct);
                    if (edited != PanelEditResult.Edited)
                    {
                        return null;
                    }

                    committed = again;
                    refreshedStatus = fresh.Status;
                    probedMembership = probed.Membership;
                    return new TrackedWidgetReconciliation(null, null, null, false, false, false);
                }

                bool againRedraw = again.Disposition == PanelDisposition.RedrawTracked;
                bool againWork = againRedraw || again.Detach || again.TransitionTo is not null || again.DisableAutoKick;
                if (!againWork)
                {
                    return null;
                }

                committed = again;
                refreshedStatus = fresh.Status;
                probedMembership = probed.Membership;
                return new TrackedWidgetReconciliation(
                    again.TransitionTo,
                    again.TransitionFrom,
                    again.TransitionReason,
                    again.DisableAutoKick,
                    againRedraw,
                    again.Detach);
            },
            current => current.HasLeftGuild &&
                       refreshedStatus is MemberStatus status &&
                       current.Status == status &&
                       probedMembership == LiveMembership.NotInGuild
                ? Task.FromResult(true)
                : RolesStillAllowDetachAsync(config, current, fetch.Panel.CreatedAt, ct));
        if (result == TrackedWidgetReconcileResult.Applied)
        {
            logger.LogInformation(
                "Reconciled status panel {MessageId} for {MemberId}: transition={Transition} redraw={Redraw} detach={Detach}",
                application.MessageId, member.ID, committed.TransitionTo, committed.Disposition == PanelDisposition.RedrawTracked, committed.Detach);
            decision = committed;
        }

        bool leavesMemberActions = decision.Detach &&
                                   (decision.TransitionTo ?? member.Status) is MemberStatus.FullMember
                                       or MemberStatus.StrangerRoleRemoved;
        return result switch
        {
            TrackedWidgetReconcileResult.Applied => new TrackedPass(true, true, !decision.Detach || leavesMemberActions),
            // The widget was replaced. History must still be able to find the old message after the cursor moves on.
            TrackedWidgetReconcileResult.Superseded => new TrackedPass(false, false, true),
            TrackedWidgetReconcileResult.Deferred => new TrackedPass(true, false, true),
            _ => new TrackedPass(true, false, true)
        };
    }

    private async Task<int> ReconcileHistoryAsync(
        GuildConfig config,
        IReadOnlyDictionary<ulong, LiveMember> roster,
        HashSet<ulong> handled,
        HashSet<ulong> watchSeed,
        Stopwatch clock,
        CancellationToken ct)
    {
        string stateId = $"{config.GuildId}-{config.StrangerStatusChannelId}";
        StatusPanelReconciliationState? state = await db.Find<StatusPanelReconciliationState>().OneAsync(stateId, ct);
        PanelScanCursor cursor = new(
            state?.BacklogScanComplete ?? false,
            state?.BacklogBeforeMessageId,
            state?.HighWaterMessageId ?? 0);
        HashSet<ulong> watch = new(state?.WatchMessageIds ?? []);
        watch.ExceptWith(handled);
        watch.UnionWith(watchSeed);
        logger.LogInformation(
            "Status panel history scan for guild {GuildId}: watched={Watched} backlogComplete={BacklogComplete} backlogBefore={BacklogBefore} highWater={HighWater}",
            config.GuildId, watch.Count, cursor.BacklogComplete, cursor.BacklogBeforeMessageId, cursor.HighWaterMessageId);
        HistoryProgress progress = new(clock);
        int edits = await RevisitWatchedAsync(config, roster, handled, watch, ct);
        state = await SaveCursorAsync(state, config, cursor, watch);
        if (!cursor.BacklogComplete)
        {
            (cursor, state, int backlogEdits) = await WalkBacklogAsync(
                config, roster, handled, watch, state, cursor, progress, ct);
            edits += backlogEdits;
        }

        if (cursor.BacklogComplete)
        {
            int forwardEdits = await WalkForwardAsync(
                config, roster, handled, watch, state, cursor, progress, ct);
            edits += forwardEdits;
        }

        return edits;
    }

    private async Task<int> RevisitWatchedAsync(
        GuildConfig config,
        IReadOnlyDictionary<ulong, LiveMember> roster,
        HashSet<ulong> handled,
        HashSet<ulong> watch,
        CancellationToken ct)
    {
        int edits = 0;
        foreach (ulong messageId in watch.OrderBy(id => id).ToArray())
        {
            ct.ThrowIfCancellationRequested();
            if (handled.Contains(messageId))
            {
                continue;
            }

            PanelFetch fetch;
            try
            {
                fetch = await client.GetPanelAsync(
                    config.GuildId, config.StrangerStatusChannelId, messageId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Leave the id on the watch list. A failed read must not abort the rest of the guild.
                logger.LogError(ex, "Failed to read watched status panel {MessageId}", messageId);
                continue;
            }
            if (fetch.Kind == PanelFetchKind.Unavailable)
            {
                continue;
            }

            if (fetch.Kind == PanelFetchKind.Missing || fetch.Panel is null)
            {
                watch.Remove(messageId);
                continue;
            }

            HistoryOutcome outcome = await HandleHistoryMessageAsync(config, roster, handled, watch, fetch.Panel, ct);
            if (outcome == HistoryOutcome.Edited)
            {
                edits++;
            }

            if (outcome != HistoryOutcome.Retry)
            {
                handled.Add(messageId);
            }
        }

        return edits;
    }

    private async Task<(PanelScanCursor Cursor, StatusPanelReconciliationState? State, int Edits)> WalkBacklogAsync(
        GuildConfig config,
        IReadOnlyDictionary<ulong, LiveMember> roster,
        HashSet<ulong> handled,
        HashSet<ulong> watch,
        StatusPanelReconciliationState? state,
        PanelScanCursor cursor,
        HistoryProgress progress,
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

            foreach (StatusPanelView message in batch.Messages)
            {
                ct.ThrowIfCancellationRequested();
                HistoryOutcome outcome = await HandleHistoryMessageAsync(config, roster, handled, watch, message, ct);
                if (outcome == HistoryOutcome.Edited)
                {
                    edits++;
                }
            }

            // A retry stays on the watch list. It does not keep later panels on this page from being repaired.
            PanelScanStep step = StatusPanelReconciliationPolicy.AdvanceBacklog(
                cursor, batch.Messages.Select(message => message.MessageId).ToArray(), PageSize, retry: false);
            cursor = step.Cursor;
            state = await SaveCursorAsync(state, config, cursor, watch);
            LogHistoryProgress(config, "backlog", page + 1, edits, progress);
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
        HashSet<ulong> watch,
        StatusPanelReconciliationState? state,
        PanelScanCursor cursor,
        HistoryProgress progress,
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
            foreach (StatusPanelView message in ordered)
            {
                ct.ThrowIfCancellationRequested();
                HistoryOutcome outcome = await HandleHistoryMessageAsync(config, roster, handled, watch, message, ct);
                if (outcome == HistoryOutcome.Edited)
                {
                    edits++;
                }
            }

            // A retry stays on the watch list, so the high-water mark can move past it.
            PanelScanStep step = StatusPanelReconciliationPolicy.AdvanceForward(
                cursor, ordered.Select(message => message.MessageId).ToArray(), PageSize, retryFromMessageId: null);
            cursor = step.Cursor;
            await SaveCursorAsync(state, config, cursor, watch);
            LogHistoryProgress(config, "forward", page + 1, edits, progress);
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
        HashSet<ulong> watch,
        StatusPanelView message,
        CancellationToken ct)
    {
        if (handled.Contains(message.MessageId))
        {
            return HistoryOutcome.Done;
        }

        if (!StatusPanelReconciliationPolicy.TryIdentify(message, out StatusPanelIdentity identity))
        {
            if (StatusPanelReconciliationPolicy.MayStillGainButtons(message))
            {
                watch.Add(message.MessageId);
                return HistoryOutcome.Retry;
            }

            watch.Remove(message.MessageId);
            return HistoryOutcome.Done;
        }

        try
        {
            GuildMember? member = await db.Find<GuildMember>().OneAsync(identity.MemberDocumentId, ct);
            if (member?.Application?.MessageId == message.MessageId)
            {
                // Phase 1 owns the live widget. Remember the id so a later rejoin cannot hide it behind the cursor.
                watch.Add(message.MessageId);
                return HistoryOutcome.Done;
            }

            if (member is not null && MemberRemovalFlight.IsInFlight(member.ID))
            {
                watch.Add(message.MessageId);
                logger.LogInformation(
                    "Deferring historical status panel {MessageId}: removal for {MemberId} is still in flight",
                    message.MessageId, member.ID);
                return HistoryOutcome.Retry;
            }

            LiveMember live = member is null ||
                              !StatusPanelReconciliationPolicy.NeedsLiveMembershipForDetached(member, message)
                ? LiveMember.NotInGuild()
                : await ResolveLiveAsync(config.GuildId, member.MemberId, roster, ct, checkBan: false);
            PanelReconciliationDecision decision =
                StatusPanelReconciliationPolicy.DecideDetached(member, message, live);
            if (decision.Disposition == PanelDisposition.Retry)
            {
                watch.Add(message.MessageId);
                logger.LogInformation(
                    "Deferring historical status panel {MessageId}: live membership is unknown", message.MessageId);
                return HistoryOutcome.Retry;
            }

            if (decision.Disposition != PanelDisposition.ReplaceButtons)
            {
                // Skip means the buttons already match a set that is still valid, so membership can change later.
                watch.Add(message.MessageId);
                return HistoryOutcome.Done;
            }

            if (member is not null && MemberRemovalFlight.IsInFlight(member.ID))
            {
                // The decision was made before the click claimed the member. Do not publish it now.
                watch.Add(message.MessageId);
                logger.LogInformation(
                    "Deferring historical status panel {MessageId}: removal for {MemberId} started before the edit",
                    message.MessageId, member.ID);
                return HistoryOutcome.Retry;
            }

            PanelEditResult edited = await client.EditPreservingEmbedsAsync(
                config.GuildId, config.StrangerStatusChannelId, message.MessageId, decision.Buttons, ct);
            if (edited == PanelEditResult.Unavailable)
            {
                watch.Add(message.MessageId);
                logger.LogWarning(
                    "Historical status panel {MessageId} could not be edited; will retry", message.MessageId);
                return HistoryOutcome.Retry;
            }

            if (edited == PanelEditResult.Missing)
            {
                watch.Remove(message.MessageId);
                logger.LogInformation("Historical status panel {MessageId} is already gone", message.MessageId);
                return HistoryOutcome.Done;
            }

            Remember(watch, message.MessageId, decision.Buttons);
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
            watch.Add(message.MessageId);
            logger.LogError(ex, "Failed to reconcile historical status panel {MessageId}", message.MessageId);
            return HistoryOutcome.Retry;
        }
    }

    private static void Remember(HashSet<ulong> watch, ulong messageId, IReadOnlyList<IReadOnlyList<ModerationButton>> buttons)
    {
        if (buttons.Any(row => row.Count > 0))
        {
            watch.Add(messageId);
            return;
        }

        watch.Remove(messageId);
    }

    /// <summary>
    ///     The role read that justified retirement can be stale by the time the panel edit finishes.
    ///     Ask Discord once more before deleting the application.
    /// </summary>
    private async Task<bool> RolesStillAllowDetachAsync(
        GuildConfig config, GuildMember member, DateTimeOffset? panelCreatedAt, CancellationToken ct)
    {
        LiveMember live = await client.ProbeMemberAsync(config.GuildId, member.MemberId, ct, checkBan: false);
        if (live.Membership == LiveMembership.Unknown)
        {
            return false;
        }

        // A rejoin during the edit makes the member role look like the promotion that justified retirement.
        if (panelCreatedAt is DateTimeOffset created &&
            StatusPanelReconciliationPolicy.PanelPredatesDiscordJoin(created, live.JoinedAt))
        {
            return false;
        }

        if (StatusPanelReconciliationPolicy.IsUnconfirmedRemoval(member.Status) &&
            live.Membership != LiveMembership.NotInGuild)
        {
            return false;
        }

        return !StatusPanelReconciliationPolicy.KeepsApplicationUntilRolesSettle(
            member, live, config.StrangerRoleId, config.MemberRoleId);
    }

    private async Task<LiveMember> ResolveLiveAsync(
        ulong guildId,
        ulong memberId,
        IReadOnlyDictionary<ulong, LiveMember> roster,
        CancellationToken ct,
        bool checkBan = false)
    {
        if (roster.TryGetValue(memberId, out LiveMember live))
        {
            return live;
        }

        return await client.ConfirmAbsentMemberAsync(guildId, memberId, ct, checkBan);
    }

    private void LogHistoryProgress(GuildConfig config, string phase, int pages, int edits, HistoryProgress progress)
    {
        if (!progress.Due())
        {
            return;
        }

        logger.LogInformation(
            "Status panel history progress for guild {GuildId}: phase={Phase} pages={Pages} edits={Edits} elapsed={Elapsed}",
            config.GuildId, phase, pages, edits, FormatDuration(progress.Clock.Elapsed));
    }

    private static string FormatDuration(TimeSpan value) =>
        (value < TimeSpan.Zero ? TimeSpan.Zero : value).ToString(@"h\:mm\:ss");

    private sealed class HistoryProgress(Stopwatch clock)
    {
        public Stopwatch Clock { get; } = clock;

        private int _pagesSinceLog;

        private TimeSpan _loggedAt;

        public bool Due()
        {
            _pagesSinceLog++;
            if (_pagesSinceLog < 5 && Clock.Elapsed - _loggedAt < TimeSpan.FromSeconds(30))
            {
                return false;
            }

            _pagesSinceLog = 0;
            _loggedAt = Clock.Elapsed;
            return true;
        }
    }

    private async Task<StatusPanelReconciliationState> SaveCursorAsync(
        StatusPanelReconciliationState? existing,
        GuildConfig config,
        PanelScanCursor cursor,
        IReadOnlyCollection<ulong> watch)
    {
        List<ulong> watched = watch.OrderBy(id => id).ToList();
        StatusPanelReconciliationState state = existing ?? new StatusPanelReconciliationState
        {
            GuildId = config.GuildId,
            ChannelId = config.StrangerStatusChannelId
        };
        bool cursorSame = existing is not null &&
                          state.BacklogScanComplete == cursor.BacklogComplete &&
                          state.BacklogBeforeMessageId == cursor.BacklogBeforeMessageId &&
                          state.HighWaterMessageId == cursor.HighWaterMessageId;
        bool watchSame = existing is not null && (state.WatchMessageIds ?? []).SequenceEqual(watched);
        if (cursorSame && watchSame)
        {
            return state;
        }

        state.GuildId = config.GuildId;
        state.ChannelId = config.StrangerStatusChannelId;
        state.BacklogScanComplete = cursor.BacklogComplete;
        state.BacklogBeforeMessageId = cursor.BacklogBeforeMessageId;
        state.HighWaterMessageId = cursor.HighWaterMessageId;
        state.WatchMessageIds = watched;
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

    private readonly record struct TrackedPass(bool SkipInHistory, bool Changed, bool WatchMessage);
}
