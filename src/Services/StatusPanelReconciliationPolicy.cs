using IgorBot.Modules;
using IgorBot.Schema;

namespace IgorBot.Services;

internal enum LiveMembership
{
    Unknown,
    NotInGuild,
    InGuild
}

/// <summary>
///     Discord's view of a member at reconciliation time. <see cref="LiveMembership.Unknown"/> means the lookup failed
///     and the panel must be retried rather than rewritten.
/// </summary>
internal readonly record struct LiveMember(
    LiveMembership Membership,
    bool Banned,
    IReadOnlyCollection<ulong> RoleIds,
    DateTimeOffset? JoinedAt = null)
{
    public static LiveMember InGuild(params ulong[] roleIds) => new(LiveMembership.InGuild, false, roleIds);

    public static LiveMember InGuild(DateTimeOffset joinedAt, params ulong[] roleIds) =>
        new(LiveMembership.InGuild, false, roleIds, joinedAt);

    public static LiveMember NotInGuild(bool banned = false) => new(LiveMembership.NotInGuild, banned, []);

    public static LiveMember Unknown { get; } = new(LiveMembership.Unknown, false, []);

    public bool HasRole(ulong roleId) => roleId != 0 && RoleIds.Contains(roleId);
}

/// <summary>One button currently attached to a status panel message.</summary>
internal readonly record struct StatusPanelButtonView(string CustomId, string Label, bool Disabled);

/// <summary>
///     The parts of a Discord message reconciliation needs. Built by the Discord client; the policy stays free of
///     Discord types.
/// </summary>
internal sealed record StatusPanelView(
    ulong MessageId,
    bool AuthoredByBot,
    DateTimeOffset CreatedAt,
    string? DatabaseId,
    string? Status,
    IReadOnlyList<IReadOnlyList<StatusPanelButtonView>> Buttons);

/// <summary>Member document id and, when an application button is present, that application id.</summary>
internal readonly record struct StatusPanelIdentity(string MemberDocumentId, string? ApplicationId);

internal enum PanelDisposition
{
    /// <summary>No Discord edit. The caller may still detach a database link.</summary>
    Skip,

    /// <summary>Live membership could not be confirmed. Do not edit, and do not advance past this message.</summary>
    Retry,

    /// <summary>Rebuild the database-tracked panel from the persisted member.</summary>
    RedrawTracked,

    /// <summary>Keep the historical embeds and replace the button rows.</summary>
    ReplaceButtons
}

internal readonly record struct PanelReconciliationDecision(
    PanelDisposition Disposition,
    MemberStatus? TransitionTo,
    IReadOnlyCollection<MemberStatus>? TransitionFrom,
    string? TransitionReason,
    bool DisableAutoKick,
    bool Detach,
    IReadOnlyList<IReadOnlyList<ModerationButton>> Buttons);

/// <summary>Cursor persisted between status-channel scans.</summary>
internal readonly record struct PanelScanCursor(bool BacklogComplete, ulong? BacklogBeforeMessageId, ulong HighWaterMessageId);

/// <summary>Next cursor after one history page, and whether the scan must stop.</summary>
internal readonly record struct PanelScanStep(PanelScanCursor Cursor, bool Halt, bool PageComplete);

/// <summary>
///     Pure decisions for repairing stranger status panels. Discord I/O and database writes live in the service.
/// </summary>
internal static class StatusPanelReconciliationPolicy
{
    public const string LeftWhileOfflineReason = "reconciliation: left while offline";
    public const string BannedWhileOfflineReason = "reconciliation: banned while offline";
    public const string PromotedWhileOfflineReason = "reconciliation: member role without stranger role";
    public const string StrangerRoleRemovedReason = "reconciliation: stranger role removed while offline";

    /// <summary>
    ///     Statuses an offline ban may replace. Mirrors the external-ban handler so a newer bot-driven ban wins.
    /// </summary>
    public static IReadOnlyCollection<MemberStatus> OfflineBanFrom { get; } =
    [
        MemberStatus.Unknown,
        MemberStatus.New,
        MemberStatus.Onboarding,
        MemberStatus.QuestionnaireSubmitted,
        MemberStatus.FullMember,
        MemberStatus.StrangerRoleRemoved,
        MemberStatus.LeftVoluntarily,
        MemberStatus.KickedByModerator,
        MemberStatus.KickedExternally,
        MemberStatus.AutoKicked
    ];

    public static bool TryIdentify(StatusPanelView panel, out StatusPanelIdentity identity)
    {
        identity = default;
        if (!panel.AuthoredByBot || !HasButtons(panel))
        {
            return false;
        }

        string? memberId = string.IsNullOrWhiteSpace(panel.DatabaseId) ? null : panel.DatabaseId.Trim();
        string? applicationId = null;
        foreach (StatusPanelButtonView button in panel.Buttons.SelectMany(row => row))
        {
            if (!ComponentInteractionParser.TryParse(button.CustomId, out ComponentInteractionRoute route) ||
                !string.Equals(route.Category, "strangers", StringComparison.Ordinal))
            {
                continue;
            }

            if (route.Action is GuildMember.StrangerCommandKick or GuildMember.StrangerCommandBan)
            {
                memberId ??= route.DatabaseId;
            }
            else if (route.Action is StrangerApplicationEmbed.StrangerCommandPromote
                     or StrangerApplicationEmbed.StrangerCommandDisableAutoKick)
            {
                applicationId ??= route.DatabaseId;
            }
        }

        if (string.IsNullOrEmpty(memberId))
        {
            return false;
        }

        identity = new StatusPanelIdentity(memberId, applicationId);
        return true;
    }

    public static bool ButtonsMatch(
        IReadOnlyList<IReadOnlyList<StatusPanelButtonView>> actual,
        IReadOnlyList<IReadOnlyList<ModerationButton>> expected)
    {
        if (actual.Count != expected.Count)
        {
            return false;
        }

        for (int row = 0; row < actual.Count; row++)
        {
            if (actual[row].Count != expected[row].Count)
            {
                return false;
            }

            for (int index = 0; index < actual[row].Count; index++)
            {
                StatusPanelButtonView button = actual[row][index];
                ModerationButton wanted = expected[row][index];
                if (!string.Equals(button.CustomId, wanted.CustomId, StringComparison.Ordinal) ||
                    !string.Equals(button.Label, wanted.Label, StringComparison.Ordinal) ||
                    button.Disabled != !wanted.Enabled)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    ///     Decision for the panel that <paramref name="member"/>.<c>Application</c> still points at.
    /// </summary>
    public static PanelReconciliationDecision DecideTracked(
        GuildMember member,
        StatusPanelView panel,
        LiveMember live,
        ulong strangerRoleId,
        ulong memberRoleId)
    {
        if (member.Application is null)
        {
            return Skip(detach: false);
        }

        // Kick, ban, auto-kick, and honeypot record the departure before Discord confirms it, then roll the
        // status back if the member is still present. Keep the application until absence is confirmed.
        // An unknown lookup is not confirmation, so it must not detach these records.
        if (IsUnconfirmedRemoval(member.Status) && live.Membership != LiveMembership.NotInGuild)
        {
            if (live.Membership == LiveMembership.InGuild &&
                UnfinishedRemovalAction(member.Status) is string action)
            {
                if (PanelPredatesJoin(panel, member) || PanelPredatesDiscordJoin(panel.CreatedAt, live.JoinedAt))
                {
                    return ButtonsOrSkip(panel, []);
                }

                // A restart may have left the busy mirror disabled. Only a moderator can retry.
                return ButtonsOrSkip(panel, KeepMemberActions(panel, member.ID, action));
            }

            return Retry();
        }

        if (live.Membership == LiveMembership.Unknown)
        {
            // A recorded departure does not need Discord to confirm the buttons are impossible.
            if (!member.HasLeftGuild)
            {
                return Retry();
            }
        }

        if (PanelPredatesDiscordJoin(panel.CreatedAt, live.JoinedAt))
        {
            // The roles belong to a later stay. They must not promote, remove, or delete this application.
            return ButtonsOrSkip(panel, []);
        }

        MemberStatus status = member.Status;
        MemberStatus? transition = null;
        IReadOnlyCollection<MemberStatus>? transitionFrom = null;
        string? reason = null;
        bool disableAutoKick = false;
        bool detach;
        bool includeApplicationActions;
        bool inGuild = live.Membership == LiveMembership.InGuild;
        bool rolesConfigured = strangerRoleId != 0 && memberRoleId != 0 && strangerRoleId != memberRoleId;

        if (live.Membership == LiveMembership.NotInGuild && member.IsInGuild)
        {
            if (live.Banned)
            {
                transition = MemberStatus.BannedExternally;
                transitionFrom = OfflineBanFrom;
                reason = BannedWhileOfflineReason;
            }
            else
            {
                transition = MemberStatus.LeftVoluntarily;
                transitionFrom = MemberTransitionPolicy.AllowedFrom(MemberStatus.LeftVoluntarily);
                reason = LeftWhileOfflineReason;
            }

            status = transition.Value;
            detach = true;
            includeApplicationActions = false;
        }
        else if (inGuild && rolesConfigured && live.HasRole(memberRoleId) && !live.HasRole(strangerRoleId))
        {
            if (member.Status != MemberStatus.FullMember)
            {
                transition = MemberStatus.FullMember;
                transitionFrom = MemberTransitionPolicy.AllowedFrom(MemberStatus.FullMember);
                reason = PromotedWhileOfflineReason;
                status = MemberStatus.FullMember;
            }

            detach = true;
            includeApplicationActions = false;
        }
        else if (inGuild && rolesConfigured && !live.HasRole(memberRoleId) && !live.HasRole(strangerRoleId) &&
                 member.Status is MemberStatus.Onboarding or MemberStatus.QuestionnaireSubmitted)
        {
            transition = MemberStatus.StrangerRoleRemoved;
            transitionFrom = MemberTransitionPolicy.AllowedFrom(MemberStatus.StrangerRoleRemoved);
            reason = StrangerRoleRemovedReason;
            status = MemberStatus.StrangerRoleRemoved;
            detach = true;
            includeApplicationActions = false;
        }
        else if (inGuild && rolesConfigured && live.HasRole(memberRoleId) && live.HasRole(strangerRoleId))
        {
            // Both roles mean a promotion is still open. Leave the idle-kick flag alone: it is also
            // the moderator's opt-out, and a later stranger-only pass cannot tell a glimpse from that click.
            // Kick Stale already skips anyone who currently holds the member role.
            detach = false;
            includeApplicationActions = true;
        }
        else if (inGuild && rolesConfigured && live.HasRole(strangerRoleId) && !live.HasRole(memberRoleId) &&
                 member.StatusHistory.LastOrDefault() is { } last &&
                 last.To == member.Status && last.Reason == member.StatusReason &&
                 (last.To, last.Reason) is (MemberStatus.FullMember, PromotedWhileOfflineReason)
                     or (MemberStatus.StrangerRoleRemoved, StrangerRoleRemovedReason) &&
                 last.From == (member.Application.QuestionnaireSubmittedAt.HasValue
                     ? MemberStatus.QuestionnaireSubmitted : MemberStatus.Onboarding))
        {
            // Only undo a provisional role change we recorded for this applicant.
            transition = status = last.From;
            transitionFrom = [last.To];
            reason = "reconciliation: stranger role restored before application retirement";
            detach = false;
            includeApplicationActions = true;
        }
        else if (KeepsApplicationUntilRolesSettle(member, live, strangerRoleId, memberRoleId))
        {
            // Status was recorded, then the panel edit failed and the member role was taken away.
            // The application is still the applicant's record, so do not retire it on the retry.
            return Retry();
        }
        else if (member.HasLeftGuild || !member.CanShowApplicationActions)
        {
            detach = true;
            includeApplicationActions = false;
        }
        else
        {
            detach = false;
            includeApplicationActions = true;
        }

        bool autoKick = disableAutoKick ? false : member.Application.IsAutoKickEnabled;
        IReadOnlyList<IReadOnlyList<ModerationButton>> buttons =
            ExpectedButtons(member, status, includeApplicationActions, autoKick);
        bool redraw = transition is not null || disableAutoKick || !StatusMatches(panel, status) ||
                      !ButtonsMatch(panel.Buttons, buttons);
        return new PanelReconciliationDecision(
            redraw ? PanelDisposition.RedrawTracked : PanelDisposition.Skip,
            transition,
            transitionFrom,
            reason,
            disableAutoKick,
            detach,
            buttons);
    }

    /// <summary>
    ///     Decision for a historical panel that is not the member's current application message.
    ///     Embeds are always preserved; only impossible buttons change.
    /// </summary>
    public static PanelReconciliationDecision DecideDetached(
        GuildMember? member,
        StatusPanelView panel,
        LiveMember live)
    {
        if (live.Membership == LiveMembership.Unknown)
        {
            return Retry();
        }

        // The widget is posted before the application link is stored. A brand-new panel for an applicant
        // who has no link yet is still being published, so leave its buttons for the next pass.
        if (live.Membership == LiveMembership.InGuild &&
            member is { CanShowApplicationActions: true, Application: null } &&
            panel.CreatedAt > DateTimeOffset.UtcNow - UnpublishedPanelGrace &&
            !PanelPredatesDiscordJoin(panel.CreatedAt, live.JoinedAt))
        {
            return Retry();
        }

        // A kick or ban records its status before Discord accepts it. If the process stops in
        // between, the member is still here and the same button has to be able to finish the removal.
        if (live.Membership == LiveMembership.InGuild &&
            member is { Application: null } &&
            !PanelPredatesJoin(panel, member) &&
            !PanelPredatesDiscordJoin(panel.CreatedAt, live.JoinedAt) &&
            UnfinishedRemovalAction(member.Status) is string unfinished)
        {
            return ButtonsOrSkip(panel, KeepMemberActions(panel, member.ID, unfinished));
        }

        bool notInGuild = live.Membership == LiveMembership.NotInGuild;
        // Discord's join time catches a leave and rejoin the bot never recorded. The stored
        // JoinedAt still describes the old stay, so the panel would otherwise look current.
        bool predatesJoin = member is not null &&
                            (member.Application is not null || PanelPredatesJoin(panel, member) ||
                             PanelPredatesDiscordJoin(panel.CreatedAt, live.JoinedAt));
        bool activeApplicant = member is { CanShowApplicationActions: true, IsInGuild: true };
        if (member is null || member.HasLeftGuild || notInGuild || predatesJoin || activeApplicant)
        {
            return ButtonsOrSkip(panel, []);
        }

        if (member.Application is null &&
            member.Status is MemberStatus.FullMember or MemberStatus.StrangerRoleRemoved)
        {
            return ButtonsOrSkip(panel, KeepMemberActions(panel, member.ID));
        }

        return ButtonsOrSkip(panel, []);
    }

    /// <summary>
    ///     True when <see cref="DecideDetached"/> can keep buttons or defer only because the member is still in the guild.
    ///     A recorded departure whose buttons are impossible either way does not need a live lookup.
    /// </summary>
    public static bool NeedsLiveMembershipForDetached(GuildMember? member, StatusPanelView panel)
    {
        if (member is not { Application: null })
        {
            return false;
        }

        if (member.CanShowApplicationActions &&
            panel.CreatedAt > DateTimeOffset.UtcNow - UnpublishedPanelGrace)
        {
            return true;
        }

        return !PanelPredatesJoin(panel, member) &&
               member.Status is MemberStatus.FullMember
                   or MemberStatus.StrangerRoleRemoved
                   or MemberStatus.KickedByModerator
                   or MemberStatus.BannedByModerator;
    }

    public static PanelScanStep AdvanceBacklog(
        PanelScanCursor cursor,
        IReadOnlyList<ulong> messageIds,
        int pageSize,
        bool retry)
    {
        if (retry)
        {
            return new PanelScanStep(cursor, Halt: true, PageComplete: false);
        }

        ulong high = cursor.HighWaterMessageId;
        if (messageIds.Count > 0)
        {
            high = Math.Max(high, messageIds.Max());
        }

        if (messageIds.Count < pageSize)
        {
            return new PanelScanStep(new PanelScanCursor(true, null, high), Halt: false, PageComplete: true);
        }

        return new PanelScanStep(
            new PanelScanCursor(false, messageIds.Min(), high),
            Halt: false,
            PageComplete: true);
    }

    public static PanelScanStep AdvanceForward(
        PanelScanCursor cursor,
        IReadOnlyList<ulong> oldestFirst,
        int pageSize,
        ulong? retryFromMessageId)
    {
        if (retryFromMessageId is ulong failed)
        {
            ulong high = cursor.HighWaterMessageId;
            foreach (ulong id in oldestFirst)
            {
                if (id >= failed)
                {
                    break;
                }

                high = Math.Max(high, id);
            }

            return new PanelScanStep(cursor with { HighWaterMessageId = high }, Halt: true, PageComplete: false);
        }

        ulong next = oldestFirst.Count == 0
            ? cursor.HighWaterMessageId
            : Math.Max(cursor.HighWaterMessageId, oldestFirst.Max());
        bool more = oldestFirst.Count >= pageSize;
        return new PanelScanStep(cursor with { HighWaterMessageId = next }, Halt: false, PageComplete: !more);
    }

    private static PanelReconciliationDecision ButtonsOrSkip(
        StatusPanelView panel,
        IReadOnlyList<IReadOnlyList<ModerationButton>> buttons)
    {
        if (ButtonsMatch(panel.Buttons, buttons))
        {
            return Skip(detach: false);
        }

        return new PanelReconciliationDecision(
            PanelDisposition.ReplaceButtons, null, null, null, false, false, buttons);
    }

    private static string? UnfinishedRemovalAction(MemberStatus status) => status switch
    {
        MemberStatus.KickedByModerator => GuildMember.StrangerCommandKick,
        MemberStatus.BannedByModerator => GuildMember.StrangerCommandBan,
        _ => null
    };

    private static IReadOnlyList<IReadOnlyList<ModerationButton>> KeepMemberActions(
        StatusPanelView panel, string memberId, string? onlyAction = null)
    {
        List<ModerationButton> kept = [];
        foreach (StatusPanelButtonView button in panel.Buttons.SelectMany(row => row))
        {
            if (!ComponentInteractionParser.TryParse(button.CustomId, out ComponentInteractionRoute route) ||
                !string.Equals(route.Category, "strangers", StringComparison.Ordinal) ||
                !string.Equals(route.DatabaseId, memberId, StringComparison.Ordinal))
            {
                continue;
            }

            if (onlyAction is not null && route.Action != onlyAction)
            {
                continue;
            }

            // A retry of a removal that was recorded and never sent must be clickable. The busy
            // mirror disables every control before that record is written, so the channel message
            // can still be showing the disabled copy.
            bool enabled = onlyAction is not null || !button.Disabled;
            if (route.Action == GuildMember.StrangerCommandKick)
            {
                kept.Add(new ModerationButton(
                    ModerationButtonStyle.Secondary, button.CustomId, button.Label, enabled));
            }
            else if (route.Action == GuildMember.StrangerCommandBan)
            {
                kept.Add(new ModerationButton(
                    ModerationButtonStyle.Danger, button.CustomId, button.Label, enabled));
            }
        }

        if (onlyAction is null && kept.Count > 0 && kept.All(button => !button.Enabled))
        {
            // Every member control is disabled only while a click is in flight. The status was
            // never recorded, so put the original actions back. A panel that still has one
            // enabled control keeps the disabled one as it was.
            kept = kept.ConvertAll(button => button with { Enabled = true });
        }

        return kept.Count == 0 ? [] : [kept];
    }

    private static IReadOnlyList<IReadOnlyList<ModerationButton>> ExpectedButtons(
        GuildMember member,
        MemberStatus status,
        bool includeApplicationActions,
        bool autoKickEnabled)
    {
        bool hasLeft = status == MemberStatus.Unknown ? member.HasLeftGuild : IsDeparture(status);
        bool canShow = status switch
        {
            MemberStatus.New or MemberStatus.Onboarding or MemberStatus.QuestionnaireSubmitted => true,
            MemberStatus.Unknown => member.CanShowApplicationActions,
            _ => false
        };
        return ModerationWidgetSpec.StatusPanelRows(
            member.ID,
            hasLeft,
            includeApplicationActions && canShow,
            member.Application?.ID,
            member.Application?.QuestionnaireSubmittedAt.HasValue ?? false,
            autoKickEnabled);
    }

    internal static bool IsUnconfirmedRemoval(MemberStatus status) =>
        status is MemberStatus.AutoKicked or MemberStatus.KickedByModerator
            or MemberStatus.BannedByModerator or MemberStatus.BannedByHoneypot;

    /// <summary>
    ///     A promotion or stranger-role removal was stored, then Discord no longer shows the role that
    ///     completed it. The linked application is still the applicant's record until that settles.
    /// </summary>
    internal static bool KeepsApplicationUntilRolesSettle(
        GuildMember member,
        LiveMember live,
        ulong strangerRoleId,
        ulong memberRoleId)
    {
        if (live.Membership != LiveMembership.InGuild ||
            strangerRoleId == 0 || memberRoleId == 0 || strangerRoleId == memberRoleId)
        {
            return false;
        }

        if (live.HasRole(strangerRoleId) && live.HasRole(memberRoleId))
        {
            return true;
        }

        if (member.Status == MemberStatus.FullMember && !live.HasRole(memberRoleId))
        {
            return true;
        }

        return member.Status == MemberStatus.StrangerRoleRemoved &&
               live.HasRole(strangerRoleId) &&
               !live.HasRole(memberRoleId);
    }

    /// <summary>
    ///     A detached kick or ban may start only while the clicked panel still belongs to this stay.
    ///     <paramref name="marked"/> is also allowed, so a pre-marked removal can be sent after a restart.
    /// </summary>
    internal static bool RetainedRemovalMayStart(
        GuildMember member, DateTime admittedJoinedAt, MemberStatus marked) =>
        member.Application is null &&
        member.JoinedAt == admittedJoinedAt &&
        (member.Status is MemberStatus.FullMember or MemberStatus.StrangerRoleRemoved ||
         member.Status == marked);

    /// <summary>
    ///     Kick and ban without an application are only for a detached panel from the current stay,
    ///     including one whose removal was pre-marked and then never sent.
    /// </summary>
    internal static bool IsRetainedMemberAction(
        bool hasApplication, string action, MemberStatus status, bool panelPredatesJoin)
    {
        if (hasApplication || panelPredatesJoin ||
            action is not (GuildMember.StrangerCommandKick or GuildMember.StrangerCommandBan))
        {
            return false;
        }

        if (status is MemberStatus.FullMember or MemberStatus.StrangerRoleRemoved)
        {
            return true;
        }

        return action == GuildMember.StrangerCommandKick && status == MemberStatus.KickedByModerator ||
               action == GuildMember.StrangerCommandBan && status == MemberStatus.BannedByModerator;
    }

    /// <summary>
    ///     A retained kick or ban is honored only in the channel configured as the stranger status channel now.
    ///     Buttons left in a former channel must not still remove the member.
    /// </summary>
    internal static bool RetainedPanelInCurrentStatusChannel(ulong messageChannelId, ulong configuredChannelId) =>
        configuredChannelId != 0 && messageChannelId == configuredChannelId;

    /// <summary>
    ///     A bot embed with no buttons may still be receiving its controls. Remember it until that window closes.
    /// </summary>
    internal static bool MayStillGainButtons(StatusPanelView panel) =>
        panel.AuthoredByBot &&
        !HasButtons(panel) &&
        panel.CreatedAt > DateTimeOffset.UtcNow - UnpublishedPanelGrace;

    /// <summary>
    ///     The pre-marked removal still belongs to the stay that admitted the click.
    /// </summary>
    internal static bool RetainedRemovalMayFinish(
        GuildMember member, DateTime admittedJoinedAt, MemberStatus marked) =>
        member.JoinedAt == admittedJoinedAt && member.Status == marked;

    /// <summary>
    ///     Status to restore when Discord rejects a kick or ban. A click that resumes a mark recorded
    ///     before the process stopped must restore the status that mark was entered from.
    /// </summary>
    internal static MemberStatus StatusToRestoreAfterFailedRemoval(GuildMember member, MemberStatus marked)
    {
        if (member.Status != marked)
        {
            return member.Status;
        }

        for (int index = member.StatusHistory.Count - 1; index >= 0; index--)
        {
            MemberStatusEvent transition = member.StatusHistory[index];
            if (transition.To == marked && transition.From != marked)
            {
                return transition.From;
            }
        }

        return marked;
    }

    private static bool IsDeparture(MemberStatus status) =>
        status is MemberStatus.LeftVoluntarily or MemberStatus.KickedByModerator or MemberStatus.KickedExternally
            or MemberStatus.BannedByModerator or MemberStatus.BannedExternally or MemberStatus.BannedByHoneypot
            or MemberStatus.AutoKicked;

    private static bool StatusMatches(StatusPanelView panel, MemberStatus status) =>
        string.Equals(panel.Status?.Trim(), status.ToString(), StringComparison.Ordinal);

    private static bool PanelPredatesJoin(StatusPanelView panel, GuildMember member) =>
        PanelPredatesCurrentMembership(panel.CreatedAt, member.JoinedAt);

    /// <summary>
    ///     True when the panel was posted before the member's current join. A rejoin reuses the same
    ///     document, so an older panel must not act on the new stay.
    /// </summary>
    internal static bool PanelPredatesDiscordJoin(DateTimeOffset createdAt, DateTimeOffset? discordJoinedAt) =>
        discordJoinedAt is DateTimeOffset joined && createdAt < joined;

    internal static bool PanelPredatesCurrentMembership(DateTimeOffset createdAt, DateTime joinedAt)
    {
        DateTime joined = DateTime.SpecifyKind(joinedAt, DateTimeKind.Utc);
        return createdAt.UtcDateTime < joined;
    }

    /// <summary>
    ///     How long a just-posted panel is left alone while its application link is saved.
    /// </summary>
    internal static readonly TimeSpan UnpublishedPanelGrace = TimeSpan.FromMinutes(2);

    private static bool HasButtons(StatusPanelView panel) => panel.Buttons.Any(row => row.Count > 0);

    private static PanelReconciliationDecision Skip(bool detach) =>
        new(PanelDisposition.Skip, null, null, null, false, detach, []);

    private static PanelReconciliationDecision Retry() =>
        new(PanelDisposition.Retry, null, null, null, false, false, []);
}

/// <summary>
///     Kick and ban handlers in this process. Reconciliation must not offer the button again
///     while one of them is still talking to Discord, or a second click can race the first rollback.
/// </summary>
internal static class MemberRemovalFlight
{
    private static readonly object Sync = new();

    private static readonly Dictionary<string, Slot> Slots = new();

    private sealed class Slot
    {
        public readonly SemaphoreSlim Gate = new(1, 1);

        public int Count;

        public int Pending;

        public int References;

        public int Waiters;
    }

    public static bool IsInFlight(string memberId)
    {
        lock (Sync)
        {
            return Slots.TryGetValue(memberId, out Slot? slot) && (slot.Count > 0 || slot.Pending > 0);
        }
    }

    /// <summary>True while a caller is blocked on this member's removal gate.</summary>
    internal static bool IsWaiting(string memberId)
    {
        lock (Sync)
        {
            return Slots.TryGetValue(memberId, out Slot? slot) && slot.Waiters > 0;
        }
    }

    /// <summary>
    ///     Admits one click per member without waiting on a detach commit.
    /// </summary>
    public static bool TryEnter(string memberId)
    {
        Slot slot = Borrow(memberId);
        try
        {
            if (!slot.Gate.Wait(0))
            {
                return false;
            }

            try
            {
                lock (Sync)
                {
                    if (slot.Count > 0 || slot.Pending > 0)
                    {
                        return false;
                    }

                    slot.Count++;
                    return true;
                }
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        finally
        {
            Return(memberId, slot);
        }
    }

    /// <summary>
    ///     Records the click before the gate is free. Reconciliation and a detach commit both see it,
    ///     and the acknowledgement does not wait.
    /// </summary>
    public static bool TryAnnounce(string memberId)
    {
        lock (Sync)
        {
            if (Slots.TryGetValue(memberId, out Slot? existing) && (existing.Count > 0 || existing.Pending > 0))
            {
                return false;
            }

            BorrowLocked(memberId).Pending++;
            return true;
        }
    }

    /// <summary>Drops a pending click that never became an admission.</summary>
    public static void Renounce(string memberId)
    {
        lock (Sync)
        {
            if (!Slots.TryGetValue(memberId, out Slot? slot))
            {
                return;
            }

            slot.Pending = Math.Max(0, slot.Pending - 1);
            slot.References--;
            TryDrop(memberId, slot);
        }
    }

    public static void Enter(string memberId)
    {
        Slot slot = Borrow(memberId);
        try
        {
            Wait(slot);
            try
            {
                slot.Count++;
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        finally
        {
            Return(memberId, slot);
        }
    }

    public static async Task EnterAsync(string memberId)
    {
        Slot slot = Borrow(memberId);
        try
        {
            await WaitAsync(slot);
            try
            {
                // Pending and Count change together. A reader must not see the announcement
                // gone before the claim is counted, or reconciliation can turn the button back on.
                lock (Sync)
                {
                    if (slot.Pending > 0)
                    {
                        slot.Pending--;
                        slot.References--;
                    }

                    slot.Count++;
                }
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        finally
        {
            Return(memberId, slot);
        }
    }

    public static void Exit(string memberId)
    {
        Slot? slot;
        lock (Sync)
        {
            if (!Slots.TryGetValue(memberId, out slot))
            {
                return;
            }

            slot.References++;
        }

        try
        {
            Wait(slot);
            try
            {
                slot.Count = Math.Max(0, slot.Count - 1);
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        finally
        {
            Return(memberId, slot);
        }
    }

    /// <summary>
    ///     Runs <paramref name="commit"/> only while no removal is admitted or announced, holding that
    ///     exclusion for the whole commit. A kick or ban that arrives during the commit waits until it finishes.
    /// </summary>
    public static async Task<bool> TryRunExclusiveAsync(string memberId, Func<Task<bool>> commit)
    {
        Slot slot = Borrow(memberId);
        try
        {
            await WaitAsync(slot);
            try
            {
                if (slot.Count > 0 || slot.Pending > 0)
                {
                    return false;
                }

                return await commit();
            }
            finally
            {
                slot.Gate.Release();
            }
        }
        finally
        {
            Return(memberId, slot);
        }
    }

    private static void Wait(Slot slot)
    {
        NoteWaiting(slot);
        try
        {
            slot.Gate.Wait();
        }
        catch
        {
            ClearWaiting(slot);
            throw;
        }

        ClearWaiting(slot);
    }

    private static async Task WaitAsync(Slot slot)
    {
        NoteWaiting(slot);
        try
        {
            await slot.Gate.WaitAsync();
        }
        catch
        {
            ClearWaiting(slot);
            throw;
        }

        ClearWaiting(slot);
    }

    private static void NoteWaiting(Slot slot)
    {
        lock (Sync)
        {
            slot.Waiters++;
        }
    }

    private static void ClearWaiting(Slot slot)
    {
        lock (Sync)
        {
            slot.Waiters = Math.Max(0, slot.Waiters - 1);
        }
    }

    private static Slot Borrow(string memberId)
    {
        lock (Sync)
        {
            return BorrowLocked(memberId);
        }
    }

    private static Slot BorrowLocked(string memberId)
    {
        if (!Slots.TryGetValue(memberId, out Slot? slot))
        {
            slot = new Slot();
            Slots.Add(memberId, slot);
        }

        slot.References++;
        return slot;
    }

    private static void Return(string memberId, Slot slot)
    {
        lock (Sync)
        {
            slot.References--;
            TryDrop(memberId, slot);
        }
    }

    private static void TryDrop(string memberId, Slot slot)
    {
        if (slot.References > 0 || slot.Count > 0 || slot.Pending > 0 || slot.Waiters > 0)
        {
            return;
        }

        if (Slots.TryGetValue(memberId, out Slot? current) && ReferenceEquals(current, slot))
        {
            Slots.Remove(memberId);
        }

        slot.Gate.Dispose();
    }
}
