using System.Reflection;

using FluentAssertions;

using IgorBot.Schema;
using IgorBot.Services;

namespace IgorBot.Tests.Services;

public sealed class StatusPanelReconciliationPolicyTests
{
    private const ulong StrangerRole = 8;
    private const ulong MemberRole = 9;

    [Fact]
    public void TryIdentify_ReadsMemberFromDatabaseIdAndApplicationFromPromote()
    {
        StatusPanelView panel = Panel("10-20", "KickedByModerator",
            Button("10-1-2", StrangerApplicationEmbed.StrangerCommandPromote, "Promote"));

        StatusPanelReconciliationPolicy.TryIdentify(panel, out StatusPanelIdentity identity).Should().BeTrue();
        identity.MemberDocumentId.Should().Be("10-20");
        identity.ApplicationId.Should().Be("10-1-2");
    }

    [Fact]
    public void TryIdentify_FallsBackToKickCustomId()
    {
        StatusPanelView panel = new(
            2, true, DateTimeOffset.UtcNow, null, null,
            [[Button("10-20", GuildMember.StrangerCommandKick, "Kick")]]);

        StatusPanelReconciliationPolicy.TryIdentify(panel, out StatusPanelIdentity identity).Should().BeTrue();
        identity.MemberDocumentId.Should().Be("10-20");
        identity.ApplicationId.Should().BeNull();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void TryIdentify_IgnoresNonPanels(bool authoredByBot, bool withButtons)
    {
        StatusPanelButtonView[] buttons = withButtons
            ? [Button("10-20", GuildMember.StrangerCommandKick, "Kick")]
            : [];
        StatusPanelView panel = new(2, authoredByBot, DateTimeOffset.UtcNow, "10-20", "Onboarding",
            buttons.Length == 0 ? [] : [buttons]);

        StatusPanelReconciliationPolicy.TryIdentify(panel, out _).Should().BeFalse();
    }

    [Fact]
    public void ButtonsMatch_RejectsStuckDisabledButtons()
    {
        IReadOnlyList<IReadOnlyList<StatusPanelButtonView>> actual =
            [[Button("10-20", GuildMember.StrangerCommandKick, "Kick", disabled: true)]];
        IReadOnlyList<ModerationButton> expected =
            [new(ModerationButtonStyle.Secondary, "strangers|10-20|kick", "Kick")];

        StatusPanelReconciliationPolicy.ButtonsMatch(actual, [expected]).Should().BeFalse();
        StatusPanelReconciliationPolicy.ButtonsMatch(
            [[Button("10-20", GuildMember.StrangerCommandKick, "Kick")]], [expected]).Should().BeTrue();
    }

    [Fact]
    public void DecideTracked_KickedPanelWithPromote_ClearsButtonsAndDetaches()
    {
        GuildMember member = Member(MemberStatus.KickedByModerator, App());
        StatusPanelView panel = Panel(member.ID, nameof(MemberStatus.KickedByModerator),
            Button(App().ID, StrangerApplicationEmbed.StrangerCommandPromote, "Promote"));

        PanelReconciliationDecision decision = StatusPanelReconciliationPolicy.DecideTracked(
            member, panel, LiveMember.NotInGuild(), StrangerRole, MemberRole);

        decision.Disposition.Should().Be(PanelDisposition.RedrawTracked);
        decision.Detach.Should().BeTrue();
        decision.TransitionTo.Should().BeNull();
        decision.Buttons.Should().BeEmpty();
    }

    [Fact]
    public void DecideTracked_AlreadyCleanDeparture_DetachesWithoutRedraw()
    {
        GuildMember member = Member(MemberStatus.KickedByModerator, App());
        StatusPanelView panel = new(2, true, DateTimeOffset.UtcNow, member.ID, nameof(MemberStatus.KickedByModerator), []);

        PanelReconciliationDecision decision = StatusPanelReconciliationPolicy.DecideTracked(
            member, panel, LiveMember.NotInGuild(), StrangerRole, MemberRole);

        decision.Disposition.Should().Be(PanelDisposition.Skip);
        decision.Detach.Should().BeTrue();
    }

    [Fact]
    public void DecideTracked_UnknownMembership_RetriesActiveApplicantAndRepairsDeparture()
    {
        GuildMember active = Member(MemberStatus.Onboarding, App(submitted: false));
        StatusPanelView panel = Panel(active.ID, nameof(MemberStatus.Onboarding),
            Button(active.ID, GuildMember.StrangerCommandKick, "Kick"));

        StatusPanelReconciliationPolicy.DecideTracked(active, panel, LiveMember.Unknown, StrangerRole, MemberRole)
            .Disposition.Should().Be(PanelDisposition.Retry);

        GuildMember kicked = Member(MemberStatus.KickedByModerator, App());
        StatusPanelView stuck = Panel(kicked.ID, nameof(MemberStatus.KickedByModerator),
            Button(App().ID, StrangerApplicationEmbed.StrangerCommandPromote, "Promote"));
        StatusPanelReconciliationPolicy.DecideTracked(kicked, stuck, LiveMember.Unknown, StrangerRole, MemberRole)
            .Disposition.Should().Be(PanelDisposition.Retry);

        GuildMember left = Member(MemberStatus.LeftVoluntarily, App());
        PanelReconciliationDecision repaired = StatusPanelReconciliationPolicy.DecideTracked(
            left, stuck, LiveMember.Unknown, StrangerRole, MemberRole);
        repaired.Disposition.Should().Be(PanelDisposition.RedrawTracked);
        repaired.Detach.Should().BeTrue();
        repaired.Buttons.Should().BeEmpty();
    }

    [Fact]
    public void DecideTracked_LeftWhileOffline_RecordsVoluntaryLeave()
    {
        GuildMember member = Member(MemberStatus.Onboarding, App(submitted: false));
        StatusPanelView panel = Panel(member.ID, nameof(MemberStatus.Onboarding),
            Button(member.ID, GuildMember.StrangerCommandKick, "Kick"));

        PanelReconciliationDecision decision = StatusPanelReconciliationPolicy.DecideTracked(
            member, panel, LiveMember.NotInGuild(), StrangerRole, MemberRole);

        decision.TransitionTo.Should().Be(MemberStatus.LeftVoluntarily);
        decision.TransitionReason.Should().Be(StatusPanelReconciliationPolicy.LeftWhileOfflineReason);
        decision.Detach.Should().BeTrue();
        decision.Buttons.Should().BeEmpty();
    }

    [Fact]
    public void DecideTracked_BannedWhileOffline_RecordsExternalBan()
    {
        GuildMember member = Member(MemberStatus.QuestionnaireSubmitted, App());
        PanelReconciliationDecision decision = StatusPanelReconciliationPolicy.DecideTracked(
            member,
            Panel(member.ID, nameof(MemberStatus.QuestionnaireSubmitted),
                Button(App().ID, StrangerApplicationEmbed.StrangerCommandPromote, "Promote")),
            LiveMember.NotInGuild(banned: true),
            StrangerRole,
            MemberRole);

        decision.TransitionTo.Should().Be(MemberStatus.BannedExternally);
        decision.TransitionReason.Should().Be(StatusPanelReconciliationPolicy.BannedWhileOfflineReason);
        decision.TransitionFrom.Should().BeEquivalentTo(StatusPanelReconciliationPolicy.OfflineBanFrom);
    }

    [Fact]
    public void DecideTracked_MemberRoleWithoutStrangerRole_PromotesAndDetaches()
    {
        GuildMember member = Member(MemberStatus.Onboarding, App(submitted: false));
        PanelReconciliationDecision decision = StatusPanelReconciliationPolicy.DecideTracked(
            member,
            Panel(member.ID, nameof(MemberStatus.Onboarding),
                Button(member.ID, GuildMember.StrangerCommandKick, "Kick"),
                Button(member.ID, GuildMember.StrangerCommandBan, "Ban")),
            LiveMember.InGuild(MemberRole),
            StrangerRole,
            MemberRole);

        decision.TransitionTo.Should().Be(MemberStatus.FullMember);
        decision.Detach.Should().BeTrue();
        decision.Buttons.Should().ContainSingle().Which.Select(button => button.Label).Should().Equal("Kick", "Ban");
    }

    [Fact]
    public void DecideTracked_MissedRejoin_DoesNotRetireTheLinkedApplication()
    {
        GuildMember member = Member(MemberStatus.QuestionnaireSubmitted, App());
        StatusPanelView panel = Panel(member.ID, nameof(MemberStatus.QuestionnaireSubmitted),
            Button(App().ID, StrangerApplicationEmbed.StrangerCommandPromote, "Promote")) with
        {
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-30)
        };

        PanelReconciliationDecision decision = StatusPanelReconciliationPolicy.DecideTracked(
            member, panel, LiveMember.InGuild(DateTimeOffset.UtcNow), StrangerRole, MemberRole);

        decision.TransitionTo.Should().BeNull();
        decision.Detach.Should().BeFalse();
        decision.Disposition.Should().Be(PanelDisposition.ReplaceButtons);
        decision.Buttons.Should().BeEmpty();
    }

    [Fact]
    public void DecideTracked_MissedRejoin_ClearsFullMemberButtonsThatAlreadyMatch()
    {
        GuildMember member = Member(MemberStatus.FullMember, App());
        StatusPanelView panel = Panel(member.ID, nameof(MemberStatus.FullMember),
            Button(member.ID, GuildMember.StrangerCommandKick, "Kick"),
            Button(member.ID, GuildMember.StrangerCommandBan, "Ban")) with
        {
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-30)
        };

        PanelReconciliationDecision decision = StatusPanelReconciliationPolicy.DecideTracked(
            member, panel, LiveMember.InGuild(DateTimeOffset.UtcNow, MemberRole), StrangerRole, MemberRole);

        decision.TransitionTo.Should().BeNull();
        decision.Detach.Should().BeFalse();
        decision.Disposition.Should().Be(PanelDisposition.ReplaceButtons);
        decision.Buttons.Should().BeEmpty();
    }

    [Fact]
    public void DecideTracked_StrangerRoleRemoved_RecordsRemoval()
    {
        GuildMember member = Member(MemberStatus.QuestionnaireSubmitted, App());
        PanelReconciliationDecision decision = StatusPanelReconciliationPolicy.DecideTracked(
            member,
            Panel(member.ID, nameof(MemberStatus.QuestionnaireSubmitted),
                Button(App().ID, StrangerApplicationEmbed.StrangerCommandPromote, "Promote")),
            LiveMember.InGuild(),
            StrangerRole,
            MemberRole);

        decision.TransitionTo.Should().Be(MemberStatus.StrangerRoleRemoved);
        decision.Detach.Should().BeTrue();
        decision.Buttons.Should().ContainSingle().Which.Select(button => button.Label).Should().Equal("Kick", "Ban");
    }

    [Fact]
    public void DecideTracked_PartialPromotion_KeepsTheIdleKickWithoutDetaching()
    {
        GuildMember member = Member(MemberStatus.QuestionnaireSubmitted, App());
        PanelReconciliationDecision decision = StatusPanelReconciliationPolicy.DecideTracked(
            member,
            Panel(member.ID, nameof(MemberStatus.QuestionnaireSubmitted),
                Button(member.ID, GuildMember.StrangerCommandKick, "Kick"),
                Button(member.ID, GuildMember.StrangerCommandBan, "Ban"),
                Button(App().ID, StrangerApplicationEmbed.StrangerCommandPromote, "Promote"),
                Button(App().ID, StrangerApplicationEmbed.StrangerCommandDisableAutoKick, "Disable auto-kick")),
            LiveMember.InGuild(StrangerRole, MemberRole),
            StrangerRole,
            MemberRole);

        decision.TransitionTo.Should().BeNull();
        decision.Detach.Should().BeFalse();
        decision.DisableAutoKick.Should().BeFalse();
        decision.Disposition.Should().Be(PanelDisposition.RedrawTracked);
        decision.Buttons.SelectMany(row => row).Select(button => button.Label)
            .Should().Equal("Kick", "Ban", "Promote", "Disable auto-kick");
    }

    [Fact]
    public void DecideTracked_ActiveApplicant_RedrawsOnlyStuckButtons()
    {
        GuildMember member = Member(MemberStatus.Onboarding, App(submitted: false));
        StatusPanelButtonView[] stuck =
        [
            Button(member.ID, GuildMember.StrangerCommandKick, "Kick", disabled: true),
            Button(member.ID, GuildMember.StrangerCommandBan, "Ban", disabled: true),
            Button(App(submitted: false).ID, StrangerApplicationEmbed.StrangerCommandDisableAutoKick, "Disable auto-kick", disabled: true)
        ];

        PanelReconciliationDecision decision = StatusPanelReconciliationPolicy.DecideTracked(
            member, new StatusPanelView(2, true, DateTimeOffset.UtcNow, member.ID, nameof(MemberStatus.Onboarding), [stuck]),
            LiveMember.InGuild(StrangerRole), StrangerRole, MemberRole);

        decision.Disposition.Should().Be(PanelDisposition.RedrawTracked);
        decision.Detach.Should().BeFalse();
        decision.TransitionTo.Should().BeNull();
    }

    [Fact]
    public void DecideDetached_MissingOrDepartedOrStalePanel_StripsButtons()
    {
        StatusPanelView panel = Panel("10-20", nameof(MemberStatus.Onboarding),
            Button("10-1-2", StrangerApplicationEmbed.StrangerCommandPromote, "Promote"));

        StatusPanelReconciliationPolicy.DecideDetached(null, panel, LiveMember.NotInGuild())
            .Buttons.Should().BeEmpty();
        StatusPanelReconciliationPolicy.DecideDetached(null, panel, LiveMember.NotInGuild())
            .Disposition.Should().Be(PanelDisposition.ReplaceButtons);

        GuildMember kicked = Member(MemberStatus.KickedByModerator);
        StatusPanelReconciliationPolicy.DecideDetached(kicked, panel, LiveMember.NotInGuild())
            .Buttons.Should().BeEmpty();

        GuildMember applicant = Member(MemberStatus.Onboarding, App(messageId: 99));
        StatusPanelReconciliationPolicy.DecideDetached(applicant, panel, LiveMember.InGuild(StrangerRole))
            .Buttons.Should().BeEmpty();
    }

    [Fact]
    public void DecideTracked_InterruptedPromotion_KeepsTheApplicationWhenTheMemberRoleIsGone()
    {
        GuildMember member = Member(MemberStatus.FullMember, App());
        StatusPanelView panel = Panel(member.ID, nameof(MemberStatus.FullMember),
            Button(member.ID, GuildMember.StrangerCommandKick, "Kick"),
            Button(App().ID, StrangerApplicationEmbed.StrangerCommandPromote, "Promote"));

        StatusPanelReconciliationPolicy.DecideTracked(
                member, panel, LiveMember.InGuild(StrangerRole), StrangerRole, MemberRole)
            .Disposition.Should().Be(PanelDisposition.Retry);

        StatusPanelReconciliationPolicy.DecideTracked(
                member, panel, LiveMember.InGuild(), StrangerRole, MemberRole)
            .Disposition.Should().Be(PanelDisposition.Retry);

        PanelReconciliationDecision completed = StatusPanelReconciliationPolicy.DecideTracked(
            member, panel, LiveMember.InGuild(MemberRole), StrangerRole, MemberRole);
        completed.Detach.Should().BeTrue();
        completed.Disposition.Should().Be(PanelDisposition.RedrawTracked);
    }

    [Fact]
    public void RetainedRemoval_StopsWhenTheStayChanges()
    {
        DateTime joined = DateTime.UtcNow;
        GuildMember member = Member(MemberStatus.FullMember);
        member.JoinedAt = joined;

        StatusPanelReconciliationPolicy.RetainedRemovalMayStart(member, joined, MemberStatus.KickedByModerator)
            .Should().BeTrue();
        member.JoinedAt = joined.AddMinutes(1);
        StatusPanelReconciliationPolicy.RetainedRemovalMayStart(member, joined, MemberStatus.KickedByModerator)
            .Should().BeFalse();

        member.JoinedAt = joined;
        member.Status = MemberStatus.KickedByModerator;
        StatusPanelReconciliationPolicy.RetainedRemovalMayFinish(member, joined, MemberStatus.KickedByModerator)
            .Should().BeTrue();
        member.JoinedAt = joined.AddMinutes(1);
        member.Status = MemberStatus.New;
        StatusPanelReconciliationPolicy.RetainedRemovalMayFinish(member, joined, MemberStatus.KickedByModerator)
            .Should().BeFalse();

        member.JoinedAt = joined;
        member.Status = MemberStatus.KickedByModerator;
        StatusPanelReconciliationPolicy.RetainedRemovalMayStart(member, joined, MemberStatus.KickedByModerator)
            .Should().BeTrue();
        StatusPanelReconciliationPolicy.IsRetainedMemberAction(
            hasApplication: false, GuildMember.StrangerCommandKick, MemberStatus.KickedByModerator, panelPredatesJoin: false)
            .Should().BeTrue();
        StatusPanelReconciliationPolicy.IsRetainedMemberAction(
            hasApplication: true, GuildMember.StrangerCommandKick, MemberStatus.FullMember, panelPredatesJoin: false)
            .Should().BeFalse();
        StatusPanelReconciliationPolicy.IsRetainedMemberAction(
            hasApplication: false, GuildMember.StrangerCommandBan, MemberStatus.KickedByModerator, panelPredatesJoin: false)
            .Should().BeFalse();
        StatusPanelReconciliationPolicy.RetainedPanelInCurrentStatusChannel(7, 7).Should().BeTrue();
        StatusPanelReconciliationPolicy.RetainedPanelInCurrentStatusChannel(4, 7).Should().BeFalse();
        StatusPanelReconciliationPolicy.RetainedPanelInCurrentStatusChannel(7, 0).Should().BeFalse();
    }

    [Fact]
    public void DecideDetached_UnfinishedKick_KeepsTheButtonWhileTheMemberIsPresent()
    {
        GuildMember member = Member(MemberStatus.KickedByModerator);
        StatusPanelView panel = Panel(member.ID, nameof(MemberStatus.KickedByModerator),
            Button(member.ID, GuildMember.StrangerCommandKick, "Kick", disabled: true),
            Button(member.ID, GuildMember.StrangerCommandBan, "Ban", disabled: true));

        PanelReconciliationDecision present =
            StatusPanelReconciliationPolicy.DecideDetached(member, panel, LiveMember.InGuild());
        present.Buttons.Should().ContainSingle().Which.Should().ContainSingle();
        present.Buttons[0][0].Label.Should().Be("Kick");
        present.Buttons[0][0].Enabled.Should().BeTrue();

        StatusPanelReconciliationPolicy.DecideDetached(member, panel, LiveMember.NotInGuild())
            .Buttons.Should().BeEmpty();

        // Recorded join is an hour ago. This panel is from that stay, but Discord now reports a
        // newer join the bot never stored. The old kick must not be offered for the new stay.
        StatusPanelView missedRejoin = panel with { CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-30) };
        StatusPanelReconciliationPolicy.DecideDetached(
                member, missedRejoin, LiveMember.InGuild(DateTimeOffset.UtcNow))
            .Buttons.Should().BeEmpty();
        StatusPanelReconciliationPolicy.DecideDetached(
                member, missedRejoin, LiveMember.InGuild(missedRejoin.CreatedAt.AddMinutes(-5)))
            .Buttons.Should().ContainSingle().Which.Should().ContainSingle()
            .Which.Enabled.Should().BeTrue();
    }

    [Fact]
    public void ButtonlessEmbed_IsRememberedOnlyWhileItCanStillGainButtons()
    {
        StatusPanelView fresh = new(2, true, DateTimeOffset.UtcNow, null, null, []);
        StatusPanelView settled = fresh with
        {
            CreatedAt = DateTimeOffset.UtcNow - StatusPanelReconciliationPolicy.UnpublishedPanelGrace - TimeSpan.FromSeconds(1)
        };
        StatusPanelView withButtons = Panel("10-20", nameof(MemberStatus.Onboarding),
            Button("10-20", GuildMember.StrangerCommandKick, "Kick"));

        StatusPanelReconciliationPolicy.MayStillGainButtons(fresh).Should().BeTrue();
        StatusPanelReconciliationPolicy.MayStillGainButtons(settled).Should().BeFalse();
        StatusPanelReconciliationPolicy.MayStillGainButtons(withButtons).Should().BeFalse();
    }

    [Fact]
    public void MemberRemovalFlight_StaysActiveUntilEveryCallerFinishes()
    {
        const string memberId = "flight-10-20";
        MemberRemovalFlight.Enter(memberId);
        MemberRemovalFlight.Enter(memberId);
        MemberRemovalFlight.Exit(memberId);
        MemberRemovalFlight.IsInFlight(memberId).Should().BeTrue();
        MemberRemovalFlight.Exit(memberId);
        MemberRemovalFlight.IsInFlight(memberId).Should().BeFalse();
    }

    [Fact]
    public async Task MemberRemovalFlight_KeepsTheCommitWaitingUntilTheRemovalAdmits()
    {
        const string memberId = "flight-detach-commit";
        bool ran = false;
        MemberRemovalFlight.Enter(memberId);
        bool blocked = await MemberRemovalFlight.TryRunExclusiveAsync(memberId, () =>
        {
            ran = true;
            return Task.FromResult(true);
        });
        blocked.Should().BeFalse();
        ran.Should().BeFalse();
        MemberRemovalFlight.Exit(memberId);

        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> commit = MemberRemovalFlight.TryRunExclusiveAsync(memberId, async () =>
        {
            started.TrySetResult();
            await release.Task;
            ran = true;
            return true;
        });
        await started.Task;
        Task enter = Task.Run(() => MemberRemovalFlight.Enter(memberId));
        try
        {
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (!MemberRemovalFlight.IsWaiting(memberId))
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException("The entrant did not reach the removal gate.");
                }

                await Task.Yield();
            }

            enter.IsCompleted.Should().BeFalse();
        }
        finally
        {
            release.TrySetResult();
        }

        (await commit).Should().BeTrue();
        await enter;
        MemberRemovalFlight.IsInFlight(memberId).Should().BeTrue();
        MemberRemovalFlight.Exit(memberId);
        ran.Should().BeTrue();
    }

    [Fact]
    public async Task MemberRemovalFlight_AnnouncementStaysInFlightOnceItIsClaimed()
    {
        const string memberId = "flight-announce";
        MemberRemovalFlight.TryAnnounce(memberId).Should().BeTrue();
        MemberRemovalFlight.IsInFlight(memberId).Should().BeTrue();
        MemberRemovalFlight.TryEnter(memberId).Should().BeFalse();
        MemberRemovalFlight.TryAnnounce(memberId).Should().BeFalse();
        await MemberRemovalFlight.EnterAsync(memberId);
        MemberRemovalFlight.IsInFlight(memberId).Should().BeTrue();
        MemberRemovalFlight.TryEnter(memberId).Should().BeFalse();
        MemberRemovalFlight.TryAnnounce(memberId).Should().BeFalse();
        MemberRemovalFlight.Exit(memberId);
        MemberRemovalFlight.IsInFlight(memberId).Should().BeFalse();
        MemberRemovalFlight.TryEnter(memberId).Should().BeTrue();
        MemberRemovalFlight.Exit(memberId);
    }

    [Fact]
    public void FailedRemoval_RestoresTheStatusTheMarkReplaced()
    {
        GuildMember resumed = Member(MemberStatus.KickedByModerator);
        resumed.StatusHistory.Add(new MemberStatusEvent
        {
            From = MemberStatus.FullMember,
            To = MemberStatus.KickedByModerator
        });
        StatusPanelReconciliationPolicy.StatusToRestoreAfterFailedRemoval(resumed, MemberStatus.KickedByModerator)
            .Should().Be(MemberStatus.FullMember);

        GuildMember fresh = Member(MemberStatus.FullMember);
        StatusPanelReconciliationPolicy.StatusToRestoreAfterFailedRemoval(fresh, MemberStatus.KickedByModerator)
            .Should().Be(MemberStatus.FullMember);
    }

    [Fact]
    public void PanelFromAnEarlierJoin_DoesNotBelongToTheCurrentMembership()
    {
        DateTime joined = DateTime.UtcNow;
        StatusPanelReconciliationPolicy.PanelPredatesCurrentMembership(joined.AddMinutes(-5), joined).Should().BeTrue();
        StatusPanelReconciliationPolicy.PanelPredatesCurrentMembership(joined.AddMinutes(5), joined).Should().BeFalse();
    }

    [Fact]
    public void DecideTracked_InterruptedBanRestoresOnlyBanForTheSameStay()
    {
        GuildMember member = Member(MemberStatus.BannedByModerator, App());
        StatusPanelView panel = Panel(member.ID, nameof(MemberStatus.QuestionnaireSubmitted),
            Button(member.ID, GuildMember.StrangerCommandKick, "Kick", disabled: true),
            Button(member.ID, GuildMember.StrangerCommandBan, "Ban", disabled: true),
            Button(App().ID, StrangerApplicationEmbed.StrangerCommandPromote, "Promote", disabled: true));

        PanelReconciliationDecision retry = StatusPanelReconciliationPolicy.DecideTracked(
            member, panel, LiveMember.InGuild(StrangerRole), StrangerRole, MemberRole);
        retry.Detach.Should().BeFalse();
        retry.Buttons.SelectMany(row => row).Should().ContainSingle()
            .Which.Should().Be(new ModerationButton(ModerationButtonStyle.Danger,
                $"strangers|{member.ID}|ban", "Ban", true));

        PanelReconciliationDecision rejoined = StatusPanelReconciliationPolicy.DecideTracked(
            member, panel, LiveMember.InGuild(panel.CreatedAt.AddSeconds(1), StrangerRole), StrangerRole, MemberRole);
        rejoined.Disposition.Should().Be(PanelDisposition.ReplaceButtons);
        rejoined.Buttons.Should().BeEmpty();
        rejoined.Detach.Should().BeFalse();
    }

    [Fact]
    public void DecideTracked_UnconfirmedRemoval_KeepsTheApplicationWhileTheMemberIsPresent()
    {
        GuildMember member = Member(MemberStatus.AutoKicked, App());
        StatusPanelView panel = Panel(member.ID, nameof(MemberStatus.AutoKicked),
            Button(App().ID, StrangerApplicationEmbed.StrangerCommandPromote, "Promote"));

        StatusPanelReconciliationPolicy.DecideTracked(member, panel, LiveMember.InGuild(StrangerRole), StrangerRole, MemberRole)
            .Disposition.Should().Be(PanelDisposition.Retry);

        PanelReconciliationDecision gone = StatusPanelReconciliationPolicy.DecideTracked(
            member, panel, LiveMember.NotInGuild(), StrangerRole, MemberRole);
        gone.Detach.Should().BeTrue();
        gone.Disposition.Should().Be(PanelDisposition.RedrawTracked);
    }

    [Fact]
    public void DecideDetached_UnpublishedApplicantPanel_WaitsForTheApplicationLink()
    {
        GuildMember applicant = Member(MemberStatus.Onboarding);
        StatusPanelView fresh = Panel(applicant.ID, nameof(MemberStatus.Onboarding),
            Button(applicant.ID, GuildMember.StrangerCommandKick, "Kick"));

        StatusPanelReconciliationPolicy.DecideDetached(applicant, fresh, LiveMember.InGuild(StrangerRole))
            .Disposition.Should().Be(PanelDisposition.Retry);
        StatusPanelReconciliationPolicy.DecideDetached(applicant, fresh, LiveMember.NotInGuild())
            .Disposition.Should().Be(PanelDisposition.ReplaceButtons);

        StatusPanelView settled = fresh with { CreatedAt = DateTimeOffset.UtcNow - StatusPanelReconciliationPolicy.UnpublishedPanelGrace - TimeSpan.FromSeconds(1) };
        StatusPanelReconciliationPolicy.DecideDetached(applicant, settled, LiveMember.InGuild(StrangerRole))
            .Disposition.Should().Be(PanelDisposition.ReplaceButtons);

        StatusPanelView recent = fresh with { CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-30) };
        StatusPanelReconciliationPolicy.DecideDetached(
                applicant, recent, LiveMember.InGuild(DateTimeOffset.UtcNow.AddSeconds(-10), StrangerRole))
            .Disposition.Should().Be(PanelDisposition.ReplaceButtons);
        StatusPanelReconciliationPolicy.DecideDetached(
                applicant, recent, LiveMember.InGuild(recent.CreatedAt.AddSeconds(-20), StrangerRole))
            .Disposition.Should().Be(PanelDisposition.Retry);
    }

    [Fact]
    public void DecideDetached_FullMemberCurrentPanel_KeepsEnabledKickAndBan()
    {
        GuildMember member = Member(MemberStatus.FullMember);
        StatusPanelButtonView[] buttons =
        [
            Button(member.ID, GuildMember.StrangerCommandKick, "Kick", disabled: true),
            Button(member.ID, GuildMember.StrangerCommandBan, "Ban"),
            Button("10-1-2", StrangerApplicationEmbed.StrangerCommandPromote, "Promote")
        ];
        StatusPanelView panel = new(2, true, DateTimeOffset.UtcNow, member.ID, nameof(MemberStatus.FullMember), [buttons]);

        PanelReconciliationDecision decision =
            StatusPanelReconciliationPolicy.DecideDetached(member, panel, LiveMember.InGuild(MemberRole));

        decision.Disposition.Should().Be(PanelDisposition.ReplaceButtons);
        decision.Buttons.Should().ContainSingle();
        decision.Buttons[0].Select(button => button.Label).Should().Equal("Kick", "Ban");
        decision.Buttons[0].Single(button => button.Label == "Kick").Enabled.Should().BeFalse();

        StatusPanelView busy = new(2, true, DateTimeOffset.UtcNow, member.ID, nameof(MemberStatus.FullMember),
        [[
            Button(member.ID, GuildMember.StrangerCommandKick, "Kick", disabled: true),
            Button(member.ID, GuildMember.StrangerCommandBan, "Ban", disabled: true)
        ]]);
        PanelReconciliationDecision restored =
            StatusPanelReconciliationPolicy.DecideDetached(member, busy, LiveMember.InGuild(MemberRole));
        restored.Buttons.Should().ContainSingle().Which.Should().OnlyContain(button => button.Enabled);
        decision.Buttons[0].Single(button => button.Label == "Ban").Enabled.Should().BeTrue();

        StatusPanelView clean = new(2, true, DateTimeOffset.UtcNow, member.ID, nameof(MemberStatus.FullMember),
            [[Button(member.ID, GuildMember.StrangerCommandKick, "Kick"), Button(member.ID, GuildMember.StrangerCommandBan, "Ban")]]);
        StatusPanelReconciliationPolicy.DecideDetached(member, clean, LiveMember.InGuild(MemberRole))
            .Disposition.Should().Be(PanelDisposition.Skip);
    }

    [Fact]
    public void DecideDetached_PanelOlderThanJoin_StripsButtons()
    {
        GuildMember member = Member(MemberStatus.FullMember);
        member.JoinedAt = DateTime.UtcNow;
        StatusPanelView panel = new(
            2, true, DateTimeOffset.UtcNow.AddDays(-2), member.ID, nameof(MemberStatus.FullMember),
            [[Button(member.ID, GuildMember.StrangerCommandKick, "Kick")]]);

        StatusPanelReconciliationPolicy.DecideDetached(member, panel, LiveMember.InGuild(MemberRole))
            .Buttons.Should().BeEmpty();
    }

    [Fact]
    public void DecideDetached_UnknownMembership_Retries()
    {
        StatusPanelReconciliationPolicy.DecideDetached(
                Member(MemberStatus.KickedByModerator),
                Panel("10-20", nameof(MemberStatus.KickedByModerator),
                    Button("10-1-2", StrangerApplicationEmbed.StrangerCommandPromote, "Promote")),
                LiveMember.Unknown)
            .Disposition.Should().Be(PanelDisposition.Retry);
    }

    [Fact]
    public void AdvanceBacklog_WalksBackwardThenCompletes()
    {
        PanelScanCursor cursor = new(false, null, 0);
        PanelScanStep first = StatusPanelReconciliationPolicy.AdvanceBacklog(cursor, [50, 40], 2, retry: false);
        first.Halt.Should().BeFalse();
        first.Cursor.BacklogComplete.Should().BeFalse();
        first.Cursor.BacklogBeforeMessageId.Should().Be(40);
        first.Cursor.HighWaterMessageId.Should().Be(50);

        PanelScanStep retry = StatusPanelReconciliationPolicy.AdvanceBacklog(first.Cursor, [30, 20], 2, retry: true);
        retry.Halt.Should().BeTrue();
        retry.Cursor.Should().Be(first.Cursor);

        PanelScanStep last = StatusPanelReconciliationPolicy.AdvanceBacklog(first.Cursor, [30], 2, retry: false);
        last.Cursor.BacklogComplete.Should().BeTrue();
        last.Cursor.HighWaterMessageId.Should().Be(50);
        last.Cursor.BacklogBeforeMessageId.Should().BeNull();
    }

    [Fact]
    public void AdvanceForward_StopsAtFailedMessageAndKeepsOlderSuccesses()
    {
        PanelScanCursor cursor = new(true, null, 10);
        PanelScanStep failed = StatusPanelReconciliationPolicy.AdvanceForward(cursor, [11, 12, 13], 3, retryFromMessageId: 12);
        failed.Halt.Should().BeTrue();
        failed.Cursor.HighWaterMessageId.Should().Be(11);

        PanelScanStep done = StatusPanelReconciliationPolicy.AdvanceForward(cursor, [11], 3, retryFromMessageId: null);
        done.PageComplete.Should().BeTrue();
        done.Cursor.HighWaterMessageId.Should().Be(11);
    }

    [Fact]
    public void NeedsLiveMembershipForDetached_MatchesWhetherLiveMembershipChangesTheDecision()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (MemberStatus status in Enum.GetValues<MemberStatus>())
        {
            foreach (bool withApplication in new[] { false, true })
            {
                foreach (TimeSpan panelAge in new[] { TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5), TimeSpan.FromDays(3) })
                {
                    GuildMember member = Member(status, withApplication ? App() : null);
                    member.JoinedAt = now.UtcDateTime.AddHours(-2);
                    StatusPanelView panel = new(
                        2, true, now - panelAge, member.ID, status.ToString(),
                        [[
                            Button(member.ID, GuildMember.StrangerCommandKick, "Kick"),
                            Button(member.ID, GuildMember.StrangerCommandBan, "Ban")
                        ]]);

                    bool needs = StatusPanelReconciliationPolicy.NeedsLiveMembershipForDetached(member, panel);
                    PanelReconciliationDecision absent =
                        StatusPanelReconciliationPolicy.DecideDetached(member, panel, LiveMember.NotInGuild());
                    PanelReconciliationDecision present = StatusPanelReconciliationPolicy.DecideDetached(
                        member, panel, LiveMember.InGuild(panel.CreatedAt.AddMinutes(-1), MemberRole));
                    PanelReconciliationDecision rejoined = StatusPanelReconciliationPolicy.DecideDetached(
                        member, panel, LiveMember.InGuild(now.AddMinutes(1), MemberRole));
                    bool differs = !SameDecision(absent, present) || !SameDecision(absent, rejoined);
                    needs.Should().Be(differs,
                        because: $"{status} application={withApplication} age={panelAge} must probe only when membership changes the buttons");
                }
            }
        }

        StatusPanelReconciliationPolicy.NeedsLiveMembershipForDetached(null, Panel("missing", "Onboarding"))
            .Should().BeFalse();
    }

    private static bool SameDecision(PanelReconciliationDecision left, PanelReconciliationDecision right)
    {
        if (left.Disposition != right.Disposition || left.Detach != right.Detach ||
            left.TransitionTo != right.TransitionTo || left.Buttons.Count != right.Buttons.Count)
        {
            return false;
        }

        for (int row = 0; row < left.Buttons.Count; row++)
        {
            if (left.Buttons[row].Count != right.Buttons[row].Count)
            {
                return false;
            }

            for (int index = 0; index < left.Buttons[row].Count; index++)
            {
                ModerationButton actual = left.Buttons[row][index];
                ModerationButton expected = right.Buttons[row][index];
                if (actual.CustomId != expected.CustomId || actual.Label != expected.Label ||
                    actual.Enabled != expected.Enabled)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static StatusPanelButtonView Button(string id, string action, string label, bool disabled = false) =>
        new($"strangers|{id}|{action}", label, disabled);

    private static StatusPanelView Panel(string memberId, string status, params StatusPanelButtonView[] buttons) =>
        new(2, true, DateTimeOffset.UtcNow, memberId, status, [buttons]);

    private static StrangerApplicationEmbed App(bool submitted = true, bool autoKick = true, ulong messageId = 2) =>
        new()
        {
            GuildId = 10, ChannelId = 1, MessageId = messageId, ID = "10-1-2",
            IsAutoKickEnabled = autoKick,
            QuestionnaireSubmittedAt = submitted ? DateTime.UtcNow : null
        };

    private static GuildMember Member(MemberStatus status, StrangerApplicationEmbed? application = null)
    {
        GuildMember member = new()
        {
            GuildId = 10, MemberId = 20, Member = "user", Mention = "<@20>", ID = "10-20", Status = status,
            JoinedAt = DateTime.UtcNow.AddHours(-1)
        };
        if (application is not null)
        {
            SetPrivate(member, "Application", application);
        }

        return member;
    }

    private static void SetPrivate(object obj, string propertyName, object? value)
    {
        PropertyInfo property = obj.GetType().GetProperty(propertyName,
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!;
        property.SetValue(obj, value);
    }
}
