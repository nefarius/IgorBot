using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using DSharpPlus.Exceptions;

using IgorBot.Core;
using IgorBot.Schema;
using IgorBot.Services;
using IgorBot.Util;

using MongoDB.Driver;
using MongoDB.Entities;

namespace IgorBot.Modules;

internal partial class ApplicationWorkflow(
    DB db,
    ILogger<ApplicationWorkflow> logger,
    IGuildConfigService guildConfigService,
    IOnboardingSubmitter onboardingSubmitter,
    IMemberPromotionService promotionService,
    IHostApplicationLifetime lifetime)
    :
        IEventHandler<GuildMemberAddedEventArgs>,
        IEventHandler<GuildMemberUpdatedEventArgs>,
        IEventHandler<GuildMemberRemovedEventArgs>,
        IEventHandler<GuildBanAddedEventArgs>,
        IEventHandler<ComponentInteractionCreatedEventArgs>
{
    public async Task HandleEventAsync(DiscordClient sender, ComponentInteractionCreatedEventArgs args)
    {
        if (!ComponentInteractionParser.TryParse(args.Id, out ComponentInteractionRoute route))
        {
            logger.LogError("Failed to parse custom ID {CustomId}", args.Id);
            ObservableBackgroundWork.Run(
                _ => args.Interaction.CreateResponseAsync(
                    DiscordInteractionResponseType.UpdateMessage,
                    new DiscordInteractionResponseBuilder().WithContent($"Exception: invalid custom ID '{args.Id}'")),
                lifetime.ApplicationStopping,
                logger,
                "component parse-error response");
            return;
        }

        GuildConfig? guildConfig = await guildConfigService.GetAsync(args.Guild.Id);
        if (guildConfig == null)
        {
            logger.LogWarning("Guild {GuildId} not configured, ignoring component interaction", args.Guild.Id);
            await args.Interaction.CreateResponseAsync(
                DiscordInteractionResponseType.ChannelMessageWithSource,
                new DiscordInteractionResponseBuilder()
                    .WithContent("This server is not configured yet.")
                    .AsEphemeral(true));
            return;
        }

        logger.LogDebug("Got {Collection} - {Id} with action {Action}", route.Category, route.DatabaseId, route.Action);

        // Admit the removal before the panel is disabled when the gate is free, so reconciliation
        // does not turn the button back on. A detach commit already holding the gate must not delay
        // Discord's acknowledgement, so that click is announced and claimed after the response.
        bool removal = route.Category == "strangers" &&
                       route.Action is GuildMember.StrangerCommandKick or GuildMember.StrangerCommandBan;
        bool claimed = removal && MemberRemovalFlight.TryEnter(route.DatabaseId);
        bool announced = false;
        if (removal && !claimed)
        {
            if (!MemberRemovalFlight.TryAnnounce(route.DatabaseId))
            {
                await args.Interaction.CreateResponseAsync(
                    DiscordInteractionResponseType.ChannelMessageWithSource,
                    new DiscordInteractionResponseBuilder()
                        .WithContent("A removal is already in progress for this member.")
                        .AsEphemeral(true));
                return;
            }

            announced = true;
        }

        try
        {
            await args.Interaction.CreateResponseAsync(
                DiscordInteractionResponseType.UpdateMessage,
                BuildBusyMirror(args.Message));
        }
        catch
        {
            if (claimed)
            {
                MemberRemovalFlight.Exit(route.DatabaseId);
            }
            else if (announced)
            {
                MemberRemovalFlight.Renounce(route.DatabaseId);
            }

            throw;
        }

        if (removal && lifetime.ApplicationStopping.IsCancellationRequested)
        {
            if (claimed)
            {
                MemberRemovalFlight.Exit(route.DatabaseId);
            }
            else if (announced)
            {
                MemberRemovalFlight.Renounce(route.DatabaseId);
            }

            return;
        }

        ObservableBackgroundWork.Run(async cancellationToken =>
        {
            bool holdsClaim = claimed;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (announced)
                {
                    await MemberRemovalFlight.EnterAsync(route.DatabaseId);
                    holdsClaim = true;
                }
                switch (route.Category)
                {
                    case "strangers":

                        logger.LogDebug("Database ID: {Id}", route.DatabaseId);

                        GuildMember? dbMember = (await db.Find<GuildMember>()
                                .ManyAsync(m => m.Eq(f => f.Application!.ID, route.DatabaseId)))
                            .FirstOrDefault();

                        if (dbMember is null)
                        {
                            dbMember = await db.Find<GuildMember>().OneAsync(route.DatabaseId);

                            if (dbMember is null)
                            {
                                logger.LogError("Guild member for this application not found in DB");
                                await ReportMissingEntryAsync(args, "Member entry not found in database!");
                                break;
                            }
                        }

                        StrangerApplicationEmbed? application = dbMember.Application;

                        // Kick and ban name the member document, so they still resolve after a rejoin
                        // attaches a new application. A panel posted before this stay must not remove it.
                        DateTime admittedJoinedAt = dbMember.JoinedAt;
                        bool panelPredatesStay =
                            route.Action is (GuildMember.StrangerCommandKick or GuildMember.StrangerCommandBan) &&
                            StatusPanelReconciliationPolicy.PanelPredatesCurrentMembership(
                                args.Message.Timestamp, admittedJoinedAt);
                        if (panelPredatesStay)
                        {
                            logger.LogWarning(
                                "Kick or ban ignored: panel {MessageId} predates the current stay of {MemberId}",
                                args.Message.Id, dbMember.ID);
                            await ReportMissingEntryAsync(
                                args, "This panel belongs to an earlier stay and was not applied.", sender, dbMember);
                            break;
                        }

                        // Kick and ban on a detached panel stay usable for a full member, someone whose
                        // stranger role was removed, or a removal that was recorded and never sent.
                        bool retainedMemberAction = StatusPanelReconciliationPolicy.IsRetainedMemberAction(
                            application is not null,
                            route.Action,
                            dbMember.Status,
                            panelPredatesJoin: false);
                        ulong panelChannelId = args.Channel?.Id ?? args.Message.ChannelId;
                        if (retainedMemberAction &&
                            !StatusPanelReconciliationPolicy.RetainedPanelInCurrentStatusChannel(
                                panelChannelId, guildConfig.StrangerStatusChannelId))
                        {
                            logger.LogWarning(
                                "Kick or ban ignored: panel {MessageId} is outside the current status channel for {MemberId}",
                                args.Message.Id, dbMember.ID);
                            await ReportMissingEntryAsync(
                                args,
                                "This panel is not in the current status channel and was not applied.",
                                sender,
                                dbMember);
                            break;
                        }

                        if (application is null && !retainedMemberAction)
                        {
                            logger.LogError("DB Entry with {Id} not found", route.DatabaseId);
                            await ReportMissingEntryAsync(args, "Application entry not found in database!");
                            break;
                        }

                        DiscordMember member;

                        try
                        {
                            // A completed kick may still be visible in the gateway cache.
                            member = await args.Guild.GetMemberAsync(dbMember.MemberId, removal);
                        }
                        catch (NotFoundException)
                        {
                            await ReportMissingEntryAsync(args, "Member not found in Guild!", sender, dbMember);
                            break;
                        }

                        // The database join is unchanged when the bot missed the leave and the rejoin.
                        // Discord's own join time is what says this panel belongs to the previous stay.
                        if (route.Action is (GuildMember.StrangerCommandKick or GuildMember.StrangerCommandBan) &&
                            StatusPanelReconciliationPolicy.PanelPredatesDiscordJoin(
                                args.Message.Timestamp, member.JoinedAt))
                        {
                            logger.LogWarning(
                                "Kick or ban ignored: panel {MessageId} predates Discord's join for {MemberId}",
                                args.Message.Id, dbMember.ID);
                            await ReportMissingEntryAsync(
                                args, "This panel belongs to an earlier stay and was not applied.", sender, dbMember);
                            break;
                        }

                        switch (route.Action)
                        {
                            case GuildMember.StrangerCommandKick:

                                await HandleStrangerKick(
                                    args, sender, dbMember, member, retainedMemberAction ? admittedJoinedAt : null);
                                break;

                            case GuildMember.StrangerCommandBan:

                                await HandleStrangerBan(
                                    args, sender, dbMember, member, retainedMemberAction ? admittedJoinedAt : null);
                                break;

                            case StrangerApplicationEmbed.StrangerCommandPromote:

                                await HandleStrangerPromote(args, sender, dbMember, member, guildConfig);
                                break;

                            case StrangerApplicationEmbed.StrangerCommandDisableAutoKick:

                                await HandleStrangerDisableAutoKick(args, sender, dbMember);
                                break;

                            default:

                                await args.Interaction.EditOriginalResponseAsync(
                                    new DiscordWebhookBuilder().WithContent("Unknown action!"));
                                break;
                        }

                        break;

                    default:
                        await args.Interaction.EditOriginalResponseAsync(
                            new DiscordWebhookBuilder().WithContent("Unknown collection!"));
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled exception in interaction processing");
                try
                {
                    await args.Interaction.EditOriginalResponseAsync(
                        BuildRestoredWidget(args.Message)
                            .WithContent("An error occurred while processing the action. Please try again."));
                }
                catch (Exception editEx)
                {
                    logger.LogError(editEx, "Failed to restore widget after interaction error");
                }
            }
            finally
            {
                if (holdsClaim)
                {
                    MemberRemovalFlight.Exit(route.DatabaseId);
                }
                else if (announced)
                {
                    MemberRemovalFlight.Renounce(route.DatabaseId);
                }
            }
        }, lifetime.ApplicationStopping, logger, "component interaction");
    }

    private async Task HandleStrangerPromote(ComponentInteractionCreatedEventArgs args, DiscordClient client,
        GuildMember entry,
        DiscordMember member, GuildConfig guildConfig)
    {
        await promotionService.PromoteAsync(
            entry, guildConfig, actorId: args.User.Id, reason: null);
        await entry.RespondToInteraction(args, client, db);
    }

    private async Task HandleStrangerBan(ComponentInteractionCreatedEventArgs args, DiscordClient client,
        GuildMember entry,
        DiscordMember member,
        DateTime? retainedJoinedAt)
    {
        MemberRemovalFlight.Enter(entry.ID);
        try
        {
        logger.LogInformation("{User} initiating ban of {Member} (current status {Status})",
            args.User, member, entry.Status);

        if (retainedJoinedAt is DateTime joinedAt &&
            !await RetainedStayStillAdmitsRemovalAsync(entry, joinedAt, MemberStatus.BannedByModerator))
        {
            await RejectStaleRetainedPanelAsync(args);
            return;
        }

        // Pre-mark in DB so that the GuildMemberRemoved event that fires immediately
        // after BanAsync sees the correct terminal status even if this process restarts.
        // The replaced status is the one persisted at the write, not the click's older snapshot.
        DateTime admittedStay = retainedJoinedAt ?? entry.JoinedAt;
        if (await entry.TryMarkRemovalAsync(
                db, MemberStatus.BannedByModerator, admittedStay, args.User.ToString(), args.User.Id)
            is not MemberStatus previousStatus)
        {
            logger.LogWarning("Ban of {Member} by {User} rejected: status changed concurrently", member, args.User);
            await args.Interaction.EditOriginalResponseAsync(BuildRestoredWidget(args.Message)
                .WithContent("This member was already handled by someone else; the panel may be outdated."));
            return;
        }

        try
        {
            if (!await RetainedStayStillMarkedAsync(entry, admittedStay, MemberStatus.BannedByModerator))
            {
                await RejectRejoinedBeforeRemovalAsync(args, member);
                return;
            }

            await member.BanAsync(TimeSpan.Zero);

            logger.LogInformation("{Member} ban completed by {User}", member, args.User);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "BanAsync failed for {Member}, rolling back status to {Previous}",
                member, previousStatus);
            try
            {
                await entry.TryTransitionAsync(db, previousStatus,
                    allowedFrom: [MemberStatus.BannedByModerator],
                    reason: $"rollback after failed ban by {args.User}", actorId: args.User.Id,
                    extraMatch: StayMatch(admittedStay));
            }
            catch (Exception rollbackEx)
            {
                logger.LogError(rollbackEx,
                    "Rollback to {Previous} failed for {Member} after BanAsync failure (actor: {User})",
                    previousStatus, member, args.User);
            }

            throw;
        }

        await FinishRemovalResponseAsync(args, client, entry, admittedStay);
        }
        finally
        {
            MemberRemovalFlight.Exit(entry.ID);
        }
    }

    private async Task HandleStrangerKick(ComponentInteractionCreatedEventArgs args, DiscordClient client,
        GuildMember entry,
        DiscordMember member,
        DateTime? retainedJoinedAt)
    {
        MemberRemovalFlight.Enter(entry.ID);
        try
        {
        logger.LogInformation("{User} initiating kick of {Member} (current status {Status})",
            args.User, member, entry.Status);

        if (retainedJoinedAt is DateTime joinedAt &&
            !await RetainedStayStillAdmitsRemovalAsync(entry, joinedAt, MemberStatus.KickedByModerator))
        {
            await RejectStaleRetainedPanelAsync(args);
            return;
        }

        // Pre-mark in DB so that the GuildMemberRemoved event that fires immediately
        // after RemoveAsync sees the correct terminal status even if this process restarts.
        // The replaced status is the one persisted at the write, not the click's older snapshot.
        DateTime admittedStay = retainedJoinedAt ?? entry.JoinedAt;
        if (await entry.TryMarkRemovalAsync(
                db, MemberStatus.KickedByModerator, admittedStay, args.User.ToString(), args.User.Id)
            is not MemberStatus previousStatus)
        {
            logger.LogWarning("Kick of {Member} by {User} rejected: status changed concurrently", member, args.User);
            await args.Interaction.EditOriginalResponseAsync(BuildRestoredWidget(args.Message)
                .WithContent("This member was already handled by someone else; the panel may be outdated."));
            return;
        }

        try
        {
            if (!await RetainedStayStillMarkedAsync(entry, admittedStay, MemberStatus.KickedByModerator))
            {
                await RejectRejoinedBeforeRemovalAsync(args, member);
                return;
            }

            await member.RemoveAsync();

            logger.LogInformation("{Member} kick completed by {User}", member, args.User);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "RemoveAsync failed for {Member}, rolling back status to {Previous}",
                member, previousStatus);
            try
            {
                await entry.TryTransitionAsync(db, previousStatus,
                    allowedFrom: [MemberStatus.KickedByModerator],
                    reason: $"rollback after failed kick by {args.User}", actorId: args.User.Id,
                    extraMatch: StayMatch(admittedStay));
            }
            catch (Exception rollbackEx)
            {
                logger.LogError(rollbackEx,
                    "Rollback to {Previous} failed for {Member} after RemoveAsync failure (actor: {User})",
                    previousStatus, member, args.User);
            }

            throw;
        }

        await FinishRemovalResponseAsync(args, client, entry, admittedStay);
        }
        finally
        {
            MemberRemovalFlight.Exit(entry.ID);
        }
    }

    /// <summary>
    ///     Publishes the removal on the panel that was clicked. The stay is checked on the same reload
    ///     that builds the embed, so a rejoin keeps the clicked panel's embed and drops its buttons.
    /// </summary>
    private Task FinishRemovalResponseAsync(
        ComponentInteractionCreatedEventArgs args,
        DiscordClient client,
        GuildMember entry,
        DateTime admittedJoinedAt) =>
        entry.RespondToInteraction(args, client, db, admittedJoinedAt);

    private async Task<bool> RetainedStayStillAdmitsRemovalAsync(
        GuildMember entry, DateTime admittedJoinedAt, MemberStatus marked)
    {
        GuildMember? current = await db.Find<GuildMember>().OneAsync(entry.ID);
        return current is not null &&
               StatusPanelReconciliationPolicy.RetainedRemovalMayStart(current, admittedJoinedAt, marked);
    }

    private async Task<bool> RetainedStayStillMarkedAsync(
        GuildMember entry, DateTime admittedJoinedAt, MemberStatus marked)
    {
        GuildMember? current = await db.Find<GuildMember>().OneAsync(entry.ID);
        return current is not null &&
               StatusPanelReconciliationPolicy.RetainedRemovalMayFinish(current, admittedJoinedAt, marked);
    }

    private static Func<FilterDefinitionBuilder<GuildMember>, FilterDefinition<GuildMember>>? StayMatch(
        DateTime? admittedJoinedAt) =>
        admittedJoinedAt is DateTime joinedAt ? filters => filters.Eq(member => member.JoinedAt, joinedAt) : null;

    private async Task RejectStaleRetainedPanelAsync(ComponentInteractionCreatedEventArgs args)
    {
        logger.LogWarning("Retained kick or ban ignored: panel no longer matches the member's current stay");
        await args.Interaction.EditOriginalResponseAsync(BuildRestoredWidget(args.Message)
            .WithContent("This panel belongs to an earlier stay and was not applied."));
    }

    private async Task RejectRejoinedBeforeRemovalAsync(
        ComponentInteractionCreatedEventArgs args, DiscordMember member)
    {
        logger.LogWarning("Retained kick or ban was not sent: {Member} rejoined after the click", member);
        await args.Interaction.EditOriginalResponseAsync(BuildRestoredWidget(args.Message)
            .WithContent("This member rejoined before the removal was sent; the new stay was left unchanged."));
    }

    private async Task HandleStrangerDisableAutoKick(
        ComponentInteractionCreatedEventArgs args,
        DiscordClient client,
        GuildMember entry)
    {
        logger.LogInformation("Disabling auto-kick for {Member}", entry);

        await entry.SetAutoKickEnabledAsync(db, false);

        await entry.RespondToInteraction(args, client, db);
    }

    /// <summary>
    ///     Keeps the panel embed and drops every button, then reports the lookup failure ephemerally.
    ///     A content-only edit would replace the embed, which is what made a stale click look like the panel vanished.
    /// </summary>
    private async Task ReportMissingEntryAsync(ComponentInteractionCreatedEventArgs args, string error,
        DiscordClient? client = null, GuildMember? member = null)
    {
        if (client is not null && member is not null)
        {
            // Persisted state under the widget gate, so a concurrent final-status refresh is preserved.
            // A failure here must not reach the generic handler, which would restore the click-time buttons.
            try
            {
                await member.RespondToInteractionInert(args, client, db, member.Application?.ID);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to redraw the status panel; falling back to the click-time embed");
                await args.Interaction.EditOriginalResponseAsync(BuildInertWidget(args.Message));
            }
        }
        else
        {
            await args.Interaction.EditOriginalResponseAsync(BuildInertWidget(args.Message));
        }

        // The panel is already inert. A follow-up failure must not reach the outer catch,
        // which would put the original buttons back via BuildRestoredWidget.
        try
        {
            await args.Interaction.CreateFollowupMessageAsync(
                new DiscordFollowupMessageBuilder().WithContent(error).AsEphemeral(true));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to publish the missing-entry notice; leaving the status panel inert");
        }
    }

    /// <summary>
    ///     Builds an immediate interaction response that mirrors the current message with all buttons disabled,
    ///     providing instant visual feedback while the action runs in the background.
    /// </summary>
    private static DiscordInteractionResponseBuilder BuildBusyMirror(DiscordMessage message)
    {
        DiscordInteractionResponseBuilder builder = new();

        foreach (DiscordEmbed embed in message.Embeds)
        {
            builder.AddEmbed(embed);
        }

        foreach (DiscordActionRowComponent row in message.ComponentActionRows ?? [])
        {
            List<DiscordButtonComponent> cloned = [];
            foreach (DiscordComponent component in row.Components)
            {
                if (component is DiscordButtonComponent button)
                {
                    cloned.Add(new DiscordButtonComponent(button).Disable());
                }
            }

            if (cloned.Count > 0)
            {
                builder.AddActionRowComponent(cloned);
            }
        }

        return builder;
    }

    /// <summary>
    ///     Builds a webhook edit that restores the original message so moderators can retry after an error.
    ///     Buttons keep the disabled state they had when the interaction started.
    /// </summary>
    private static DiscordWebhookBuilder BuildRestoredWidget(DiscordMessage message)
    {
        DiscordWebhookBuilder builder = new();

        foreach (DiscordEmbed embed in message.Embeds)
        {
            builder.AddEmbed(embed);
        }

        foreach (DiscordActionRowComponent row in message.ComponentActionRows ?? [])
        {
            List<DiscordButtonComponent> cloned = [];
            foreach (DiscordComponent component in row.Components)
            {
                if (component is DiscordButtonComponent button)
                {
                    cloned.Add(new DiscordButtonComponent(button));
                }
            }

            if (cloned.Count > 0)
            {
                builder.AddActionRowComponent(cloned);
            }
        }

        return builder;
    }

    /// <summary>
    ///     Builds a webhook edit that keeps the current embeds and sends an empty component list,
    ///     so a stale custom ID cannot be clicked again and the panel itself stays in the channel.
    /// </summary>
    private static DiscordWebhookBuilder BuildInertWidget(DiscordMessage message)
    {
        DiscordWebhookBuilder builder = new();

        foreach (DiscordEmbed embed in message.Embeds)
        {
            builder.AddEmbed(embed);
        }

        return builder;
    }
}
