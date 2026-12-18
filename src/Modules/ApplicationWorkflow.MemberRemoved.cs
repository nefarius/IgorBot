using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using DSharpPlus.Exceptions;

using IgorBot.Schema;
using IgorBot.Util;

using static IgorBot.Schema.MemberLifecycleClassifier;

namespace IgorBot.Modules;

internal partial class ApplicationWorkflow
{
    //
    // Called when member left the Guild
    // 
    public async Task HandleEventAsync(DiscordClient sender, GuildMemberRemovedEventArgs e)
    {
        if (e.Member.IsBot)
        {
            return;
        }

        if (await guildConfigService.GetAsync(e.Guild.Id) == null)
        {
            return;
        }

        // Capture Discord-side state immediately — roles and join date are unavailable
        // after the member leaves, so log them here before the DB lookup.
        string roles = e.Member.Roles.Any()
            ? string.Join(", ", e.Member.Roles.Select(r => $"{r.Name}({r.Id})"))
            : "(none)";

        logger.LogInformation(
            "{Member} left — Discord roles at removal: [{Roles}], Discord joined {DiscordJoinedAt}",
            e.Member, roles, e.Member.JoinedAt);

        string entityId = $"{e.Guild.Id}-{e.Member.Id}";
        GuildMember? memberOrNull = await db.Find<GuildMember>().OneAsync(entityId);

        if (memberOrNull is null)
        {
            logger.LogWarning("{Member} not found in DB", e.Member);
            return;
        }

        GuildMember captured = memberOrNull;
        DateTimeOffset departedJoin = e.Member.JoinedAt;
        DateTime observedStay = captured.JoinedAt;
        ObservableBackgroundWork.Run(async cancellationToken =>
        {
            GuildMember member = (await db.Find<GuildMember>().OneAsync(entityId)) ?? captured;
            if (member.JoinedAt != observedStay || !MemberDeparturePolicy.TargetsCurrentStay(member, departedJoin))
            {
                logger.LogInformation(
                    "{Member} departure belongs to an earlier stay; leaving the current stay untouched", e.Member);
                await CleanupPreviousChannelAsync(member);
                return;
            }

            // Record departure. Only transition to LeftVoluntarily when no more-specific
            // terminal cause (mod kick, ban, auto-kick, honeypot) has already been set.
            // For un-migrated documents (Status == Unknown) the legacy timestamp fields
            // are the source of truth — check them before overwriting with LeftVoluntarily.

            // When the initially-loaded status is still non-terminal, a concurrent handler
            // (AuditLogKickHandler for external kicks, or GuildBanAdded for external bans)
            // may be writing a terminal status to the DB right now. Wait briefly then
            // re-fetch so we see their result before making the classification decision.
            if (MemberDeparturePolicy.ShouldWaitForConcurrentTerminalWrite(member))
            {
                await Task.Delay(MemberDeparturePolicy.ConcurrentTerminalStatusGrace, cancellationToken);
                member = (await db.Find<GuildMember>().OneAsync(entityId)) ?? member;
                if (member.JoinedAt != observedStay || !MemberDeparturePolicy.TargetsCurrentStay(member, departedJoin))
                {
                    logger.LogInformation(
                        "{Member} rejoined while the departure was waiting; leaving the current stay untouched",
                        e.Member);
                    await CleanupPreviousChannelAsync(member);
                    return;
                }
            }

            MemberStatusEvent? lastEvent = member.StatusHistory.LastOrDefault();

            logger.LogInformation(
                "Member {Member} departure snapshot — " +
                "status={Status} since {StatusChangedAt} (reason={StatusReason}), " +
                "RemovedByModeration={RemovedByModeration}, " +
                "KickedAt={KickedAt}, BannedAt={BannedAt}, AutoKickedAt={AutoKickedAt}, " +
                "JoinedAt={JoinedAt}, HasApplication={HasApplication}, HasChannel={HasChannel}, " +
                "historyDepth={HistoryDepth}, " +
                "lastTransition=[{LastFrom}->{LastTo} at {LastAt} actor={LastActor} reason={LastReason}]",
                e.Member,
                member.Status, member.StatusChangedAt, member.StatusReason,
                member.RemovedByModeration,
                member.KickedAt, member.BannedAt, member.AutoKickedAt,
                member.JoinedAt, member.Application is not null, member.Channel is not null,
                member.StatusHistory.Count,
                lastEvent?.From, lastEvent?.To, lastEvent?.At, lastEvent?.ActorId, lastEvent?.Reason);

            if (IsEligibleForVoluntaryLeave(member))
            {
                VoluntaryLeavePath path = ClassifyVoluntaryLeavePath(member);
                string reason = MemberDeparturePolicy.ReasonFor(path);

                logger.LogInformation(
                    "Classifying {Member} as voluntary leave (path={Path}, status was {Status})",
                    e.Member, path, member.Status);

                // Conditional: a rejoin or a more specific terminal status written meanwhile must win.
                if (!await member.TryTransitionAsync(db, MemberStatus.LeftVoluntarily, reason: reason,
                        extraMatch: StayMatch(observedStay)))
                {
                    logger.LogInformation(
                        "Voluntary-leave transition for {Member} skipped: status changed concurrently", e.Member);
                }
            }
            else
            {
                // Terminal state was already set (e.g. by honeypot, KickStaleInvokable, or a
                // panel action that fired before the Discord event arrived). Just stamp LeftAt
                // for legacy queries without overwriting the canonical status.
                logger.LogInformation(
                    "Preserving terminal status {Status} for {Member}, stamping LeftAt only",
                    member.Status, e.Member);
                await member.StampLeftAtAsync(db);
            }

            await CleanupChannelAsync(member);

            Task CleanupPreviousChannelAsync(GuildMember current) =>
                MemberDeparturePolicy.CanCleanPreviousChannel(captured, current, departedJoin)
                    ? CleanupChannelAsync(captured)
                    : Task.CompletedTask;

            async Task CleanupChannelAsync(GuildMember owner)
            {
                if (owner.Channel is not { } newbieChannel)
                {
                    return;
                }

                try
                {
                    DiscordChannel? discordChannel = e.Guild.FindChannel(newbieChannel.ChannelId);
                    if (discordChannel is null)
                    {
                        // A cache miss is not proof of deletion; confirm through the REST API.
                        try
                        {
                            discordChannel = await e.Guild.GetChannelAsync(newbieChannel.ChannelId);
                        }
                        catch (NotFoundException)
                        {
                            // confirmed gone
                        }
                    }

                    if (discordChannel is null)
                    {
                        logger.LogWarning("Couldn't find temporary channel to delete");
                    }
                    else
                    {
                        logger.LogInformation("Removing channel {Channel}", discordChannel);

                        try
                        {
                            await discordChannel.DeleteAsync($"{e.Member} has been removed");
                        }
                        catch (NotFoundException)
                        {
                            logger.LogWarning("Temporary channel {ChannelId} was already deleted",
                                newbieChannel.ChannelId);
                        }
                    }

                    // The Discord channel is gone (deleted, missing or never cached): drop the DB reference.
                    await owner.DeleteChannel(db);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to remove temporary channel {ChannelId} for {Member}",
                        newbieChannel.ChannelId, e.Member);
                }
            }

            StrangerApplicationEmbed? application = member.Application;

            if (application is not null)
            {
                try
                {
                    if (member.RemovedByModeration)
                    {
                        logger.LogWarning("{Member} left due to moderator action", e.Member);

                        // Keep the Discord panel as the final-status record with no buttons, and drop the
                        // database link so startup reconciliation does not revisit a finished moderation panel.
                        await member.DeleteApplicationWidget(db, sender);
                        return;
                    }

                    logger.LogInformation(
                        member.AutoKickedAt.HasValue
                            ? "{Member} removed due to idle timeout"
                            : "{Member} left by themselves", e.Member);

                    await member.DeleteApplicationWidget(db, sender);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to update status message");
                }
            }
        }, lifetime.ApplicationStopping, logger, "member-removed");
    }

}
