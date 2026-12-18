using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.Exceptions;
using DSharpPlus.EventArgs;

using IgorBot.Services;
using IgorBot.Util;

using MongoDB.Driver;
using MongoDB.Entities;

using Serilog;

namespace IgorBot.Schema;

internal sealed partial class GuildMember
{
    /// <summary>
    ///     One gate per member so a status-panel refresh and an application deletion, which run on
    ///     different instances, cannot interleave their read and Discord edit. An entry lives only
    ///     while an operation holds the gate or is waiting for it.
    /// </summary>
    private static readonly Dictionary<string, ApplicationWidgetGate> ApplicationWidgetGates = new();

    private static readonly object ApplicationWidgetGateSync = new();

    /// <summary>
    ///     Transitions this member to a new <see cref="MemberStatus" />, recording a history event,
    ///     mirroring to the legacy timestamp fields for backwards compatibility, and persisting.
    ///     The canonical-state fields and the history-array append are issued as a single atomic
    ///     MongoDB <c>updateOne</c> ($set + $push) so no intermediate state is visible to other
    ///     readers and a concurrent append to StatusHistory cannot be lost by a full-document
    ///     replace racing with this call.
    /// </summary>
    public async Task TransitionToAsync(
        DB db,
        MemberStatus next,
        string? reason = null,
        ulong? actorId = null)
    {
        await TransitionCoreAsync(db, next, reason, actorId, null);
    }

    /// <summary>
    ///     Compare-and-set variant of <see cref="TransitionToAsync" />: the write only applies when the persisted
    ///     status is one of <paramref name="allowedFrom" /> (defaults to <see cref="MemberTransitionPolicy" />).
    ///     Returns <see langword="false" /> and leaves the in-memory object untouched when another writer got there
    ///     first; the caller decides whether to reload or give up.
    /// </summary>
    public Task<bool> TryTransitionAsync(
        DB db,
        MemberStatus next,
        IReadOnlyCollection<MemberStatus>? allowedFrom = null,
        string? reason = null,
        ulong? actorId = null,
        Func<FilterDefinitionBuilder<GuildMember>, FilterDefinition<GuildMember>>? extraMatch = null)
    {
        allowedFrom ??= MemberTransitionPolicy.AllowedFrom(next);
        return TransitionCoreAsync(db, next, reason, actorId, allowedFrom, extraMatch);
    }

    /// <summary>
    ///     Records <paramref name="marked"/> only from the status persisted at the write.
    ///     Returns that replaced status, or null when the stay changed or the write lost the race twice.
    ///     A click that observed an older status must not roll a newer promotion back to it.
    /// </summary>
    internal async Task<MemberStatus?> TryMarkRemovalAsync(
        DB db,
        MemberStatus marked,
        DateTime? retainedJoinedAt,
        string? reason,
        ulong? actorId)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            GuildMember? current = await db.Find<GuildMember>().OneAsync(ID);
            if (current is null ||
                (retainedJoinedAt is DateTime stay && current.JoinedAt != stay))
            {
                return null;
            }

            Status = current.Status;
            StatusHistory = current.StatusHistory;

            if (current.Status == marked)
            {
                if (!await TryTransitionAsync(
                        db,
                        marked,
                        reason: reason,
                        actorId: actorId,
                        extraMatch: StayFilter(retainedJoinedAt)))
                {
                    return null;
                }

                return StatusPanelReconciliationPolicy.StatusToRestoreAfterFailedRemoval(current, marked);
            }

            IReadOnlyCollection<MemberStatus>? legal = MemberTransitionPolicy.AllowedFrom(marked);
            if (legal is not null && !legal.Contains(current.Status))
            {
                return null;
            }

            MemberStatus observed = current.Status;
            if (await TryTransitionAsync(
                    db,
                    marked,
                    allowedFrom: [observed],
                    reason: reason,
                    actorId: actorId,
                    extraMatch: StayFilter(retainedJoinedAt)))
            {
                return observed;
            }
        }

        return null;
    }

    private static Func<FilterDefinitionBuilder<GuildMember>, FilterDefinition<GuildMember>>? StayFilter(
        DateTime? retainedJoinedAt) =>
        retainedJoinedAt is DateTime joined ? filters => filters.Eq(member => member.JoinedAt, joined) : null;

    private async Task<bool> TransitionCoreAsync(
        DB db,
        MemberStatus next,
        string? reason,
        ulong? actorId,
        IReadOnlyCollection<MemberStatus>? allowedFrom,
        Func<FilterDefinitionBuilder<GuildMember>, FilterDefinition<GuildMember>>? extraMatch = null)
    {
        if (Status == next)
        {
            // A stale in-memory status must not make a conditional transition report success.
            if (allowedFrom is null && extraMatch is null)
            {
                return true;
            }

            FilterDefinitionBuilder<GuildMember> filters = Builders<GuildMember>.Filter;
            FilterDefinition<GuildMember> unchanged = filters.Eq(m => m.ID, ID) & filters.Eq(m => m.Status, next);
            if (extraMatch is not null)
            {
                unchanged &= extraMatch(filters);
            }

            return await db.Collection<GuildMember>().CountDocumentsAsync(unchanged, new CountOptions { Limit = 1 }) == 1;
        }

        Log.Information(
            "GuildMember {MemberId} transitioning {From} -> {To} reason={Reason} actor={ActorId}",
            ID, Status, next, reason, actorId);

        DateTime now = DateTime.UtcNow;

        MemberStatusEvent evt = new()
        {
            From = Status, To = next, At = now, Reason = reason, ActorId = actorId
        };

        // Build an atomic updateOne: $set the canonical fields + $push the history event.
        // All legacy timestamp/flag fields are cleared first so that rollbacks (e.g.
        // BannedByModerator → Onboarding) never leave stale values like BannedAt or
        // RemovedByModeration=true in the document. Each switch branch then re-sets only
        // the fields that belong to the target status.
        Update<GuildMember> update = db.Update<GuildMember>()
            .MatchID(ID)
            .Modify(m => m.Status, next)
            .Modify(m => m.StatusChangedAt, (DateTime?)now)
            .Modify(m => m.StatusReason, reason)
            .Modify(b => b.Push(m => m.StatusHistory, evt))
            // Clear all legacy terminal fields unconditionally.
            .Modify(m => m.LeftAt, (DateTime?)null)
            .Modify(m => m.KickedAt, (DateTime?)null)
            .Modify(m => m.BannedAt, (DateTime?)null)
            .Modify(m => m.AutoKickedAt, (DateTime?)null)
            .Modify(m => m.PromotedAt, (DateTime?)null)
            .Modify(m => m.FullMemberAt, (DateTime?)null)
            .Modify(m => m.StrangerRoleRemovedAt, (DateTime?)null)
            .Modify(m => m.RemovedByModeration, false);

        // Re-set only the fields that apply to the target status.
        switch (next)
        {
            case MemberStatus.LeftVoluntarily:
                update = update.Modify(m => m.LeftAt, (DateTime?)now);
                break;
            case MemberStatus.KickedByModerator:
            case MemberStatus.KickedExternally:
                update = update
                    .Modify(m => m.KickedAt, (DateTime?)now)
                    .Modify(m => m.RemovedByModeration, true);
                break;
            case MemberStatus.BannedByModerator:
            case MemberStatus.BannedByHoneypot:
            case MemberStatus.BannedExternally:
                update = update
                    .Modify(m => m.BannedAt, (DateTime?)now)
                    .Modify(m => m.RemovedByModeration, true);
                break;
            case MemberStatus.AutoKicked:
                update = update.Modify(m => m.AutoKickedAt, (DateTime?)now);
                break;
            case MemberStatus.FullMember:
                update = update
                    .Modify(m => m.PromotedAt, (DateTime?)now)
                    .Modify(m => m.FullMemberAt, (DateTime?)now);
                break;
            case MemberStatus.StrangerRoleRemoved:
                update = update.Modify(m => m.StrangerRoleRemovedAt, (DateTime?)now);
                break;
        }

        if (allowedFrom is not null)
        {
            MemberStatus[] allowed = allowedFrom.ToArray();
            bool includesUnknown = allowed.Contains(MemberStatus.Unknown);
            update = update.Match(f => includesUnknown
                ? f.In(m => m.Status, allowed) | f.Exists(m => m.Status, false)
                : f.In(m => m.Status, allowed));
        }

        if (extraMatch is not null)
        {
            update = update.Match(extraMatch);
        }

        UpdateResult result = await update.ExecuteAsync();

        if ((allowedFrom is not null || extraMatch is not null) && result.MatchedCount == 0)
        {
            Log.Warning(
                "GuildMember {MemberId} transition {From} -> {To} rejected: persisted status is not in the allowed set",
                ID, Status, next);
            return false;
        }

        Log.Information(
            "GuildMember {MemberId} transitioned {From} -> {To}",
            ID, Status, next);

        // Mirror to in-memory state only after the DB write succeeded so the
        // in-memory object never gets ahead of what is persisted.
        // Clear all legacy fields first, matching the DB update above.
        LeftAt = null;
        KickedAt = null;
        BannedAt = null;
        AutoKickedAt = null;
        PromotedAt = null;
        FullMemberAt = null;
        StrangerRoleRemovedAt = null;
        RemovedByModeration = false;

        StatusHistory.Add(evt);
        Status = next;
        StatusChangedAt = now;
        StatusReason = reason;

        switch (next)
        {
            case MemberStatus.LeftVoluntarily:
                LeftAt = now;
                break;
            case MemberStatus.KickedByModerator:
            case MemberStatus.KickedExternally:
                KickedAt = now;
                RemovedByModeration = true;
                break;
            case MemberStatus.BannedByModerator:
            case MemberStatus.BannedByHoneypot:
            case MemberStatus.BannedExternally:
                BannedAt = now;
                RemovedByModeration = true;
                break;
            case MemberStatus.AutoKicked:
                AutoKickedAt = now;
                break;
            case MemberStatus.FullMember:
                PromotedAt = now;
                FullMemberAt = now;
                break;
            case MemberStatus.StrangerRoleRemoved:
                StrangerRoleRemovedAt = now;
                break;
        }

        return true;
    }

    /// <summary>
    ///     Resets certain properties to their defaults. Call when a member (re-)joined.
    ///     Appends a rejoin event to <see cref="StatusHistory" /> in memory; the caller is
    ///     responsible for persisting via <c>db.SaveAsync</c>.
    /// </summary>
    public void Reset()
    {
        const string rejoinReason = "rejoin";
        DateTime now = DateTime.UtcNow;

        Log.Information(
            "GuildMember {MemberId} Reset from {PreviousStatus} (rejoin)",
            ID, Status);

        // Record the rejoin before wiping the lifecycle fields so the history
        // shows what state the member was in when they came back.
        StatusHistory.Add(new MemberStatusEvent
        {
            From = Status,
            To = MemberStatus.New,
            At = now,
            Reason = rejoinReason
        });

        LeftAt = null;
        KickedAt = null;
        BannedAt = null;
        AutoKickedAt = null;
        PromotedAt = null;
        FullMemberAt = null;
        StrangerRoleRemovedAt = null;
        RemovedByModeration = false;

        // Canonical fields use the same timestamp and reason as the history entry.
        Status = MemberStatus.New;
        StatusChangedAt = now;
        StatusReason = rejoinReason;

        Application = null;
        Channel = null;
        LastOnboardingDecision = null;
    }

    /// <summary>
    ///     Deletes the application widget form the database.
    /// </summary>
    public async Task DeleteApplication(DB db)
    {
        if (Application is null)
        {
            return;
        }

        StrangerApplicationEmbed application = Application;
        await ClearApplicationReferenceAsync(db, application);
        await db.DeleteAsync(application);
        Application = null;
    }

    /// <summary>
    ///     Deletes the newbie channel form the database.
    /// </summary>
    public async Task DeleteChannel(DB db)
    {
        if (Channel is null)
        {
            return;
        }

        NewbieChannel channel = Channel;

        // Targeted update matched on the channel ID: a newer channel assigned meanwhile is never wiped.
        await db.Update<GuildMember>()
            .MatchID(ID)
            .Match(f => f.Eq(m => m.Channel!.ID, channel.ID))
            .Modify(m => m.Channel, (NewbieChannel?)null)
            .ExecuteAsync();

        await db.DeleteAsync(channel);
        Channel = null;
    }

    /// <summary>
    ///     Clears the embedded application reference, but only while it still points at
    ///     <paramref name="application" />.
    /// </summary>
    private async Task ClearApplicationReferenceAsync(DB db, StrangerApplicationEmbed application)
    {
        await db.Update<GuildMember>()
            .MatchID(ID)
            .Match(f => f.Eq(m => m.Application!.ID, application.ID))
            .Modify(m => m.Application, (StrangerApplicationEmbed?)null)
            .ExecuteAsync();
    }

    /// <summary>
    ///     Persists the auto-kick flag on the embedded application (the authoritative copy) without touching
    ///     anything else on the member document.
    /// </summary>
    public async Task SetAutoKickEnabledAsync(DB db, bool enabled)
    {
        if (Application is null)
        {
            return;
        }

        await db.Update<GuildMember>()
            .MatchID(ID)
            .Match(f => f.Eq(m => m.Application!.ID, Application.ID))
            .Modify(m => m.Application!.IsAutoKickEnabled, enabled)
            .ExecuteAsync();
        Application.IsAutoKickEnabled = enabled;
    }

    /// <summary>
    ///     Persists the questionnaire submission timestamp and optional screening decision on the embedded
    ///     application.
    /// </summary>
    public async Task<bool> SetQuestionnaireSubmittedAsync(DB db, DateTime submittedAt, OnboardingDecisionRecord? decision,
        ulong? submissionChannelId = null, ulong? submissionMessageId = null)
    {
        if (Application is null ||
            (Application.Decision is { } previousDecision &&
             (previousDecision.AutomationAttempted || previousDecision.Outcome is not ("Unavailable" or "Disabled"))) ||
            Status is not (MemberStatus.Unknown or MemberStatus.Onboarding or MemberStatus.QuestionnaireSubmitted) ||
            submissionChannelId is null or 0 || submissionMessageId is null or 0)
        {
            return false;
        }

        Update<GuildMember> update = db.Update<GuildMember>()
            .MatchID(ID)
            .Match(f => f.Eq(m => m.Application!.ID, Application.ID) &
                        f.Eq(m => m.Application!.QuestionnaireSubmittedAt, Application.QuestionnaireSubmittedAt) &
                        f.Eq(m => m.Application!.Decision, Application.Decision) &
                        (Status == MemberStatus.Unknown
                            ? f.Eq(m => m.Status, Status) | f.Exists(m => m.Status, false)
                            : f.Eq(m => m.Status, Status)))
            .Modify(m => m.Application!.QuestionnaireSubmittedAt, (DateTime?)submittedAt)
            .Modify(m => m.Application!.SubmissionChannelId, submissionChannelId)
            .Modify(m => m.Application!.SubmissionMessageId, submissionMessageId)
            .Modify(m => m.Application!.Decision, decision);
        if (decision is not null)
        {
            update = update.Modify(m => m.LastOnboardingDecision, decision);
        }

        MemberStatusEvent? submittedEvent = null;
        if (Status != MemberStatus.QuestionnaireSubmitted)
        {
            submittedEvent = new MemberStatusEvent { From = Status, To = MemberStatus.QuestionnaireSubmitted, At = submittedAt };
            update = update.Modify(m => m.Status, MemberStatus.QuestionnaireSubmitted)
                .Modify(m => m.StatusChangedAt, (DateTime?)submittedAt)
                .Modify(m => m.StatusReason, (string?)null)
                .Modify(b => b.Push(m => m.StatusHistory, submittedEvent));
        }

        if ((await update.ExecuteAsync()).MatchedCount == 0)
        {
            return false;
        }
        Application.QuestionnaireSubmittedAt = submittedAt;
        Application.SubmissionChannelId = submissionChannelId;
        Application.SubmissionMessageId = submissionMessageId;
        Application.Decision = decision;
        if (decision is not null)
        {
            LastOnboardingDecision = decision;
        }
        if (submittedEvent is not null)
        {
            StatusHistory.Add(submittedEvent);
            Status = MemberStatus.QuestionnaireSubmitted;
            StatusChangedAt = submittedAt;
            StatusReason = null;
        }
        return true;
    }

    /// <summary>
    ///     Persists the screening decision on the embedded application.
    /// </summary>
    public async Task SetApplicationDecisionAsync(DB db, OnboardingDecisionRecord decision)
    {
        if (Application is null)
        {
            return;
        }

        await db.Update<GuildMember>()
            .MatchID(ID)
            .Match(f => f.Eq(m => m.Application!.ID, Application.ID) &
                        f.Eq(m => m.Application!.QuestionnaireSubmittedAt, Application.QuestionnaireSubmittedAt) &
                        f.Eq(m => m.Application!.Decision!.EvaluatedAt, decision.EvaluatedAt))
            .Modify(m => m.Application!.Decision, decision)
            .Modify(m => m.LastOnboardingDecision, decision)
            .ExecuteAsync();
        Application.Decision = decision;
    }

    /// <summary>
    ///     Stamps <see cref="LeftAt" /> for legacy queries without touching the canonical status.
    /// </summary>
    public async Task StampLeftAtAsync(DB db)
    {
        DateTime now = DateTime.UtcNow;
        UpdateResult result = await db.Update<GuildMember>()
            .MatchID(ID)
            .Match(m => m.JoinedAt == JoinedAt)
            .Modify(m => m.LeftAt, (DateTime?)now)
            .ExecuteAsync();
        if (result.MatchedCount > 0)
        {
            LeftAt = now;
        }
    }

    /// <summary>
    ///     Persists the in-progress onboarding flag with a targeted update.
    /// </summary>
    public async Task SetOnboardingInProgressAsync(DB db, bool value)
    {
        await db.Update<GuildMember>()
            .MatchID(ID)
            .Modify(m => m.IsOnboardingInProgress, value)
            .ExecuteAsync();
        IsOnboardingInProgress = value;
    }

    /// <summary>
    ///     Updates the cached display strings with a targeted update.
    /// </summary>
    public async Task UpdateDisplayAsync(DB db, string member, string mention)
    {
        await db.Update<GuildMember>()
            .MatchID(ID)
            .Modify(m => m.Member, member)
            .Modify(m => m.Mention, mention)
            .ExecuteAsync();
        Member = member;
        Mention = mention;
    }

    /// <summary>
    ///     Atomically creates the member document if it does not exist (<c>$setOnInsert</c> upsert) and returns
    ///     the persisted document. Safe against concurrent creators: exactly one of them reports
    ///     <c>created == true</c>, and nobody overwrites existing data.
    /// </summary>
    public static async Task<(GuildMember Member, bool Created)> EnsureExistsAsync(
        DB db,
        ulong guildId,
        ulong memberId,
        string display,
        string mention,
        MemberStatus initialStatus,
        string? initialReason,
        MemberStatusEvent? initialEvent = null,
        DateTime? discordJoinedAt = null)
    {
        string id = $"{guildId}-{memberId}";
        DateTime now = DateTime.UtcNow;
        List<MemberStatusEvent> history = initialEvent is null ? [] : [initialEvent];

        FilterDefinition<GuildMember> filter = Builders<GuildMember>.Filter.Eq(m => m.ID, id);
        UpdateDefinition<GuildMember> upsert = Builders<GuildMember>.Update
            .SetOnInsert(m => m.GuildId, guildId)
            .SetOnInsert(m => m.MemberId, memberId)
            .SetOnInsert(m => m.Member, display)
            .SetOnInsert(m => m.Mention, mention)
            .SetOnInsert(m => m.JoinedAt, now)
            .SetOnInsert(m => m.DiscordJoinedAt, discordJoinedAt)
            .SetOnInsert(m => m.Status, initialStatus)
            .SetOnInsert(m => m.StatusChangedAt, initialStatus == MemberStatus.Unknown ? null : (DateTime?)now)
            .SetOnInsert(m => m.StatusReason, initialReason)
            .SetOnInsert(m => m.StatusHistory, history)
            .SetOnInsert(m => m.RemovedByModeration, false)
            .SetOnInsert(m => m.IsOnboardingInProgress, false);

        GuildMember? before = null;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                before = await db.Collection<GuildMember>().FindOneAndUpdateAsync(
                    filter,
                    upsert,
                    new FindOneAndUpdateOptions<GuildMember>
                    {
                        IsUpsert = true, ReturnDocument = ReturnDocument.Before
                    });
                break;
            }
            catch (MongoCommandException ex) when (attempt == 0 && ex.Code == 11000)
            {
                // Lost the upsert race to another creator; the retry matches their document.
            }
            catch (MongoWriteException ex) when (attempt == 0 && ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
            }
        }

        GuildMember? current = await db.Find<GuildMember>().OneAsync(id);
        return (current ?? throw new InvalidOperationException($"Member {id} vanished after upsert."),
            before is null);
    }

    /// <summary>
    ///     Atomically re-activates a returning member: one <c>$set</c> + <c>$push</c> that clears lifecycle fields,
    ///     detaches the old channel/widget and records a rejoin event. Skipped (returns <see langword="false" />)
    ///     when a honeypot ban was recorded moments ago, so a slow join handler cannot undo a ban that raced it.
    /// </summary>
    public async Task<bool> ReactivateAsync(DB db, DateTime? discordJoinedAt = null)
    {
        DateTime now = DateTime.UtcNow;
        DateTime banCutoff = now - MemberTransitionPolicy.ExternalKickUpgradeWindow;

        MemberStatusEvent evt = new()
        {
            From = Status, To = MemberStatus.New, At = now, Reason = "rejoin"
        };

        var update = db.Update<GuildMember>()
            .MatchID(ID)
            .Match(f => !(f.Eq(m => m.Status, MemberStatus.BannedByHoneypot) &
                          f.Gt(m => m.StatusChangedAt, (DateTime?)banCutoff)))
            .Modify(m => m.JoinedAt, now)
            .Modify(m => m.Status, MemberStatus.New)
            .Modify(m => m.StatusChangedAt, (DateTime?)now)
            .Modify(m => m.StatusReason, "rejoin")
            .Modify(b => b.Push(m => m.StatusHistory, evt))
            .Modify(m => m.LeftAt, (DateTime?)null)
            .Modify(m => m.KickedAt, (DateTime?)null)
            .Modify(m => m.BannedAt, (DateTime?)null)
            .Modify(m => m.AutoKickedAt, (DateTime?)null)
            .Modify(m => m.PromotedAt, (DateTime?)null)
            .Modify(m => m.FullMemberAt, (DateTime?)null)
            .Modify(m => m.StrangerRoleRemovedAt, (DateTime?)null)
            .Modify(m => m.RemovedByModeration, false)
            .Modify(m => m.Application, (StrangerApplicationEmbed?)null)
            .Modify(m => m.Channel, (NewbieChannel?)null)
            .Modify(m => m.LastOnboardingDecision, (OnboardingDecisionRecord?)null);
        if (discordJoinedAt is DateTime discordJoin)
        {
            update = update.Modify(m => m.DiscordJoinedAt, (DateTime?)discordJoin);
        }

        UpdateResult result = await update.ExecuteAsync();

        if (result.MatchedCount == 0)
        {
            Log.Warning("GuildMember {MemberId} rejoin reset skipped: fresh honeypot ban recorded", ID);
            return false;
        }

        Reset();
        JoinedAt = now;
        if (discordJoinedAt is DateTime recordedJoin)
        {
            DiscordJoinedAt = recordedJoin;
        }

        return true;
    }


    /// <summary>
    ///     Create a newbie channel in the database.
    /// </summary>
    public async Task CreateNewbieChannel(DB db, DiscordGuild guild, DiscordChannel channel)
    {
        NewbieChannel newbieChannel =
            new() { GuildId = guild.Id, ChannelId = channel.Id, ChannelName = channel.Name, Mention = channel.Mention };
        await db.SaveAsync(newbieChannel);

        // Targeted update: don't overwrite concurrent changes to the rest of the member document.
        await db.Update<GuildMember>().MatchID(ID).Modify(m => m.Channel, newbieChannel).ExecuteAsync();
        Channel = newbieChannel;
    }

    /// <summary>
    ///     Creates the Discord message widget and application a new application.
    /// </summary>
    public async Task CreateApplicationWidget(
        DB db,
        DiscordClient client,
        DiscordGuild guild,
        DiscordChannel strangerStatusChannel
    )
    {
        DiscordEmbedBuilder initialEmbed = GetStatusWidget(client);

        // Create message so we have a unique ID
        DiscordMessage statusMsg = await strangerStatusChannel.SendMessageAsync(initialEmbed);
        StrangerApplicationEmbed? application = null;

        try
        {
            // Create application entity
            application = new StrangerApplicationEmbed
            {
                GuildId = guild.Id, ChannelId = strangerStatusChannel.Id, MessageId = statusMsg.Id
            };

            // generates entity ID
            await db.SaveAsync(application);

            DiscordMessageBuilder messageBuilder = new DiscordMessageBuilder().AddEmbed(initialEmbed);

            foreach (IReadOnlyList<DiscordButtonComponent> row in GetStatusWidgetButtonRows(application, true))
            {
                messageBuilder.AddActionRowComponent(row);
            }

            // Add action buttons to message
            await statusMsg.ModifyAsync(messageBuilder);

            // Store in DB
            await db.Update<GuildMember>().MatchID(ID).Modify(m => m.Application, application).ExecuteAsync();
            Application = application;
        }
        catch
        {
            // Don't leave a half-created widget behind (message and/or application record).
            Application = null;
            try
            {
                await statusMsg.DeleteAsync();
            }
            catch (Exception)
            {
                // best effort
            }

            if (application is not null && !application.HasDefaultID())
            {
                try
                {
                    await db.DeleteAsync(application);
                }
                catch (Exception)
                {
                    // best effort
                }
            }

            throw;
        }
    }

    /// <summary>
    ///     Updates the Discord message from the persisted member.
    ///     Reloads under the per-member widget gate and does nothing when that member no longer has an
    ///     application, so a stale snapshot cannot put buttons back on a panel that was already cleared.
    /// </summary>
    public Task UpdateApplicationWidget(DB db, DiscordClient client, bool isDeleted = false)
    {
        return WithApplicationWidgetGateAsync(async () =>
        {
            GuildMember? source = await db.Find<GuildMember>().OneAsync(ID);
            if (source?.Application is null)
            {
                return;
            }

            await source.EditApplicationWidgetMessageAsync(client, isDeleted);
        });
    }

    /// <summary>
    ///     Builds the status message for this member's current application.
    /// </summary>
    internal DiscordMessageBuilder BuildApplicationWidgetMessage(DiscordClient client, bool includeApplicationActions)
    {
        if (Application is null)
        {
            throw new InvalidOperationException("Application is null, can't identify status widget.");
        }

        DiscordMessageBuilder status = new();
        status.AddEmbed(GetStatusWidget(client));
        foreach (IReadOnlyList<DiscordButtonComponent> row in GetStatusWidgetButtonRows(Application, includeApplicationActions))
        {
            status.AddActionRowComponent(row);
        }

        return status;
    }

    /// <summary>
    ///     Writes this instance's widget to Discord. Caller must already hold the member's widget gate.
    /// </summary>
    private async Task EditApplicationWidgetMessageAsync(DiscordClient client, bool isDeleted)
    {
        if (Application is null)
        {
            throw new InvalidOperationException("Application is null, can't identify status widget.");
        }

        DiscordMessageBuilder status = BuildApplicationWidgetMessage(client, !isDeleted);
        DiscordGuild guild = client.Guilds[GuildId];
        DiscordChannel channel = guild.FindChannel(Application.ChannelId) ?? await guild.GetChannelAsync(Application.ChannelId);
        DiscordMessage statusMessage = await channel.GetMessageAsync(Application.MessageId);
        await statusMessage.ModifyAsync(status);
    }

    /// <summary>
    ///     Respond to an interaction with an updated status widget.
    ///     Reloads the member first so a snapshot taken at click time cannot put buttons back
    ///     onto a panel whose application was deleted by a concurrent role or removal event.
    /// </summary>
    public Task RespondToInteraction(
        ComponentInteractionCreatedEventArgs args,
        DiscordClient client,
        DB db,
        DateTime? admittedJoinedAt = null)
    {
        return WithApplicationWidgetGateAsync(async () =>
        {
            GuildMember source = await db.Find<GuildMember>().OneAsync(ID) ?? this;
            // The stay check and the embed come from this reload. A rejoin that lands after an
            // earlier read must not publish the new stay on the panel that was clicked.
            if (admittedJoinedAt is DateTime admitted && source.JoinedAt != admitted)
            {
                Log.Information(
                    "Removal of {MemberId} completed after a new stay began; leaving that stay off the old panel",
                    ID);
                DiscordWebhookBuilder inert = new();
                foreach (DiscordEmbed embed in args.Message.Embeds)
                {
                    inert.AddEmbed(embed);
                }

                await args.Interaction.EditOriginalResponseAsync(inert);
                return;
            }

            // Kick and ban stay: their ids name the member, not a particular panel.
            // Promote and disable-auto-kick name an application message, so they belong only on that message.
            bool panelMatchesApplication = source.Application?.MessageId == args.Message.Id;
            await args.Interaction.EditOriginalResponseAsync(
                source.GetInteractionResponse(client, panelMatchesApplication));
        });
    }

    /// <summary>
    ///     Responds to an interaction with the persisted status embed and no buttons. Runs under the member's
    ///     widget gate and reloads first, so a final status published by a concurrent refresh is not overwritten
    ///     with the embed captured at click time.
    /// </summary>
    public Task RespondToInteractionInert(
        ComponentInteractionCreatedEventArgs args, DiscordClient client, DB db, string? applicationId)
    {
        return WithApplicationWidgetGateAsync(async () =>
        {
            GuildMember source = await db.Find<GuildMember>().OneAsync(ID) ?? this;
            DiscordWebhookBuilder response = new();

            // A rejoin may have attached a different application; never publish its data on the clicked panel.
            if (applicationId is not null && source.Application?.ID == applicationId &&
                source.Application.MessageId == args.Message.Id)
            {
                response.AddEmbed(source.GetStatusWidget(client));
            }
            else
            {
                foreach (DiscordEmbed embed in args.Message.Embeds)
                {
                    response.AddEmbed(embed);
                }
            }

            await args.Interaction.EditOriginalResponseAsync(response);
        });
    }

    /// <summary>
    ///     Updates the application widget with the last status and removes the application association with this member from
    ///     the DB. Reloads under the widget gate so a stale snapshot cannot overwrite a newer panel or detach a rejoin's
    ///     application.
    /// </summary>
    public Task DeleteApplicationWidget(DB db, DiscordClient client)
    {
        if (Application is null)
        {
            return Task.CompletedTask;
        }

        string capturedApplicationId = Application.ID;
        return WithApplicationWidgetGateAsync(() => DeleteApplicationWidgetCore(db, client, capturedApplicationId));
    }

    private async Task DeleteApplicationWidgetCore(DB db, DiscordClient client, string capturedApplicationId)
    {
        GuildMember? source = await db.Find<GuildMember>().OneAsync(ID);
        if (source is not { Application: { } application } || application.ID != capturedApplicationId)
        {
            // A rejoin attached a different widget. Leave that panel and its database link alone.
            return;
        }

        try
        {
            // Already inside the member gate. The public refresh takes that gate itself and would deadlock.
            await source.EditApplicationWidgetMessageAsync(client, isDeleted: true);
        }
        catch (NotFoundException)
        {
            // Message already gone; the DB reference must still be cleared.
            Log.Warning("Application widget message for {MemberId} no longer exists", ID);
        }

        await source.ClearApplicationReferenceAsync(db, application);
        await db.DeleteAsync(application);
        source.Application = null;
        if (Application?.ID == application.ID)
        {
            Application = null;
        }
    }

    /// <summary>
    ///     Reloads this member under the widget gate and applies a startup reconciliation to the application message
    ///     <paramref name="messageId"/>. A concurrent rejoin that attached a different widget is left untouched.
    ///     <paramref name="edit"/> returns <see cref="PanelEditResult.Missing"/> when the Discord message is gone
    ///     and <see cref="PanelEditResult.Unavailable"/> when the edit must be retried without retiring the application.
    /// </summary>
    internal async Task<TrackedWidgetReconcileResult> ReconcileTrackedWidgetAsync(
        DB db,
        ulong messageId,
        TrackedWidgetReconciliation instruction,
        Func<GuildMember, bool, Task<PanelEditResult>> edit,
        Func<GuildMember, Task<TrackedWidgetReconciliation?>>? refresh = null,
        Func<GuildMember, Task<bool>>? confirmDetach = null)
    {
        TrackedWidgetReconcileResult result = TrackedWidgetReconcileResult.Superseded;
        await WithApplicationWidgetGateAsync(async () =>
        {
            GuildMember? source = await db.Find<GuildMember>().OneAsync(ID);
            if (source?.Application is null || source.Application.MessageId != messageId)
            {
                return;
            }

            TrackedWidgetReconciliation step = instruction;
            if (refresh is not null)
            {
                // Read roles after the gate and the reload, immediately before the write.
                TrackedWidgetReconciliation? refreshed = await refresh(source);
                if (refreshed is null)
                {
                    result = TrackedWidgetReconcileResult.Deferred;
                    return;
                }

                step = refreshed.Value;
            }
            if (step.TransitionTo is MemberStatus next && source.Status != next)
            {
                MemberStatus before = source.Status;
                // The application message must still be the one this pass observed. A rejoin clears it
                // and sets Status back to New, which is also a legal source for these transitions.
                if (!await source.TryTransitionAsync(
                        db,
                        next,
                        step.TransitionFrom,
                        step.TransitionReason,
                        extraMatch: filters =>
                        {
                            var match = filters.Eq(member => member.Application!.MessageId, messageId);
                            if (next == MemberStatus.QuestionnaireSubmitted)
                            {
                                // A later promotion or a different submission must win over recovery.
                                match &= filters.Eq(m => m.StatusReason, StatusPanelReconciliationPolicy.PromotedWhileOfflineReason)
                                         & filters.Eq(m => m.StatusChangedAt, source.StatusChangedAt)
                                         & filters.Eq(m => m.Application!.QuestionnaireSubmittedAt,
                                             source.Application!.QuestionnaireSubmittedAt);
                            }

                            return match;
                        }))
                {
                    GuildMember? fresh = await db.Find<GuildMember>().OneAsync(ID);
                    if (fresh?.Application?.MessageId != messageId)
                    {
                        return;
                    }

                    // A different lifecycle won the race. Leave the panel for the next pass.
                    if (fresh.Status != before && fresh.Status != next)
                    {
                        Log.Warning(
                            "Status panel reconciliation for {MemberId} skipped: transition to {Status} was rejected",
                            ID, next);
                        return;
                    }

                    source = fresh;
                    if (source.Status != next)
                    {
                        Log.Warning(
                            "Status panel reconciliation for {MemberId} could not record {Status}; repairing buttons only",
                            ID, next);
                        step = step with { TransitionTo = null };
                    }
                }
            }

            if (step.DisableAutoKick && source.Application is not null)
            {
                await source.SetAutoKickEnabledAsync(db, false);
            }

            if (step.Redraw)
            {
                bool includeApplicationActions = !step.Detach && source.CanShowApplicationActions && !source.HasLeftGuild;
                PanelEditResult edited = await edit(source, includeApplicationActions);
                if (edited == PanelEditResult.Unavailable)
                {
                    result = TrackedWidgetReconcileResult.Unavailable;
                    return;
                }

                bool activeApplicant = source.CanShowApplicationActions && !source.HasLeftGuild;
                if (edited == PanelEditResult.Missing && !activeApplicant)
                {
                    step = step with { Detach = true };
                }
            }

            if (step.Detach && source.Application is not null)
            {
                // Admission and this delete share one lock. A removal that started while roles were
                // being read still owns the application, including the database work below.
                bool detached = await MemberRemovalFlight.TryRunExclusiveAsync(ID, async () =>
                {
                    GuildMember? current = await db.Find<GuildMember>().OneAsync(ID);
                    if (current?.Application is null || current.Application.MessageId != messageId)
                    {
                        return false;
                    }

                    if (current.CanShowApplicationActions && !current.HasLeftGuild)
                    {
                        return false;
                    }

                    // The edit can outlast the roles that justified retiring the application.
                    if (confirmDetach is not null && !await confirmDetach(current))
                    {
                        return false;
                    }

                    StrangerApplicationEmbed application = current.Application;
                    await current.ClearApplicationReferenceAsync(db, application);
                    await db.DeleteAsync(application);
                    current.Application = null;
                    if (Application?.ID == application.ID)
                    {
                        Application = null;
                    }

                    source = current;
                    return true;
                });
                if (!detached)
                {
                    result = TrackedWidgetReconcileResult.Deferred;
                    return;
                }
            }

            result = TrackedWidgetReconcileResult.Applied;
        });
        return result;
    }

    private async Task WithApplicationWidgetGateAsync(Func<Task> work)
    {
        ApplicationWidgetGate gate = EnterApplicationWidgetGate(ID);
        try
        {
            await gate.Semaphore.WaitAsync();
            try
            {
                await work();
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            ExitApplicationWidgetGate(ID, gate);
        }
    }

    /// <summary>
    ///     Counts this operation, including the time it spends waiting, and creates the gate if needed.
    /// </summary>
    private static ApplicationWidgetGate EnterApplicationWidgetGate(string memberId)
    {
        lock (ApplicationWidgetGateSync)
        {
            if (!ApplicationWidgetGates.TryGetValue(memberId, out ApplicationWidgetGate? gate))
            {
                gate = new ApplicationWidgetGate();
                ApplicationWidgetGates.Add(memberId, gate);
            }

            gate.References++;
            return gate;
        }
    }

    /// <summary>
    ///     Drops this operation's count and removes the gate only when nothing is holding or waiting on it.
    /// </summary>
    private static void ExitApplicationWidgetGate(string memberId, ApplicationWidgetGate gate)
    {
        lock (ApplicationWidgetGateSync)
        {
            gate.References--;
            if (gate.References > 0)
            {
                return;
            }

            if (ApplicationWidgetGates.TryGetValue(memberId, out ApplicationWidgetGate? current) &&
                ReferenceEquals(current, gate))
            {
                ApplicationWidgetGates.Remove(memberId);
            }

            gate.Semaphore.Dispose();
        }
    }

    private sealed class ApplicationWidgetGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        /// <summary>
        ///     Operations that hold the semaphore or are queued on it.
        /// </summary>
        public int References;
    }

    /// <summary>
    ///     Removes the application widget entirely: deletes the Discord message and the application record.
    ///     Unlike <see cref="DeleteApplicationWidget" />, the message is not kept as a final-status record.
    /// </summary>
    public async Task RemoveApplicationWidget(DB db, DiscordClient client)
    {
        if (Application is null)
        {
            return;
        }

        try
        {
            DiscordChannel? channel = client.Guilds[GuildId].FindChannel(Application.ChannelId);
            if (channel is not null)
            {
                DiscordMessage message = await channel.GetMessageAsync(Application.MessageId);
                await message.DeleteAsync();
            }
        }
        catch (NotFoundException)
        {
            // message already gone
        }

        StrangerApplicationEmbed application = Application;
        await ClearApplicationReferenceAsync(db, application);
        await db.DeleteAsync(application);
        Application = null;
    }
}
