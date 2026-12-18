using FluentAssertions;

using IgorBot.Core;
using IgorBot.Schema;
using IgorBot.Services;

using Microsoft.Extensions.Logging.Abstractions;

using MongoDB.Entities;

namespace IgorBot.Tests.Integration;

[Xunit.Collection("Mongo")]
public sealed class StatusPanelReconciliationTests(MongoFixture mongo) : IAsyncLifetime
{
    private const ulong GuildId = 10;
    private const ulong ChannelId = 7;
    private const ulong StrangerRole = 8;
    private const ulong MemberRole = 9;

    private DB _db = null!;

    public async Task InitializeAsync() => _db = await mongo.CreateDatabaseAsync(Guid.NewGuid().ToString("N"));

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task TrackedKickedPanel_ClearsPromoteAndDetaches()
    {
        GuildMember member = await SeedAsync(MemberStatus.KickedByModerator, messageId: 100, submitted: true);
        FakePanels panels = new()
        {
            Messages =
            [
                View(100, member.ID, nameof(MemberStatus.KickedByModerator),
                    Button(ApplicationId(100), StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        panels.TrackedEdits.Should().ContainSingle()
            .Which.IncludeApplicationActions.Should().BeFalse();
        panels.PreservedEdits.Should().BeEmpty();
        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Application.Should().BeNull();
        loaded.Status.Should().Be(MemberStatus.KickedByModerator);
        (await _db.Find<StrangerApplicationEmbed>().OneAsync(ApplicationId(100))).Should().BeNull();
    }

    [Fact]
    public async Task MemberMissingWhileOnboarding_IsRecordedAsLeftOrBanned()
    {
        GuildMember left = await SeedAsync(MemberStatus.Onboarding, messageId: 201, submitted: false);
        GuildMember banned = await SeedAsync(MemberStatus.QuestionnaireSubmitted, messageId: 202, submitted: true, memberId: 21);
        FakePanels panels = new()
        {
            Messages =
            [
                View(201, left.ID, nameof(MemberStatus.Onboarding),
                    Button(left.ID, GuildMember.StrangerCommandKick, "Kick")),
                View(202, banned.ID, nameof(MemberStatus.QuestionnaireSubmitted),
                    Button(ApplicationId(202), StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))
            ]
        };
        panels.Absent[banned.MemberId] = LiveMember.NotInGuild(banned: true);

        await Service(panels).ReconcileGuildAsync(GuildId);

        GuildMember leftLoaded = (await _db.Find<GuildMember>().OneAsync(left.ID))!;
        leftLoaded.Status.Should().Be(MemberStatus.LeftVoluntarily);
        leftLoaded.StatusReason.Should().Be(StatusPanelReconciliationPolicy.LeftWhileOfflineReason);
        leftLoaded.Application.Should().BeNull();

        GuildMember bannedLoaded = (await _db.Find<GuildMember>().OneAsync(banned.ID))!;
        bannedLoaded.Status.Should().Be(MemberStatus.BannedExternally);
        bannedLoaded.StatusReason.Should().Be(StatusPanelReconciliationPolicy.BannedWhileOfflineReason);
        bannedLoaded.Application.Should().BeNull();
        panels.TrackedEdits.Should().OnlyContain(edit => edit.IncludeApplicationActions == false);
        panels.BanChecks.Should().Be(2);
        panels.MemberReads.Should().Be(4);
    }

    [Fact]
    public async Task LiveRoles_PromoteOrRemoveStrangerAndKeepPartialAutoKick()
    {
        GuildMember promoted = await SeedAsync(MemberStatus.Onboarding, messageId: 301, submitted: false, memberId: 31);
        GuildMember removed = await SeedAsync(MemberStatus.Onboarding, messageId: 302, submitted: false, memberId: 32);
        GuildMember partial = await SeedAsync(MemberStatus.QuestionnaireSubmitted, messageId: 303, submitted: true, memberId: 33);
        FakePanels panels = new()
        {
            Roster =
            {
                [promoted.MemberId] = LiveMember.InGuild(MemberRole),
                [removed.MemberId] = LiveMember.InGuild(),
                [partial.MemberId] = LiveMember.InGuild(StrangerRole, MemberRole)
            },
            Messages =
            [
                View(301, promoted.ID, nameof(MemberStatus.Onboarding),
                    Button(promoted.ID, GuildMember.StrangerCommandKick, "Kick")),
                View(302, removed.ID, nameof(MemberStatus.Onboarding),
                    Button(removed.ID, GuildMember.StrangerCommandKick, "Kick")),
                View(303, partial.ID, nameof(MemberStatus.QuestionnaireSubmitted),
                    Button(partial.ID, GuildMember.StrangerCommandKick, "Kick"),
                    Button(ApplicationId(303), StrangerApplicationEmbed.StrangerCommandPromote, "Promote"),
                    Button(ApplicationId(303), StrangerApplicationEmbed.StrangerCommandDisableAutoKick, "Disable auto-kick"))
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        (await _db.Find<GuildMember>().OneAsync(promoted.ID))!.Status.Should().Be(MemberStatus.FullMember);
        (await _db.Find<GuildMember>().OneAsync(promoted.ID))!.Application.Should().BeNull();
        (await _db.Find<GuildMember>().OneAsync(removed.ID))!.Status.Should().Be(MemberStatus.StrangerRoleRemoved);
        GuildMember partialLoaded = (await _db.Find<GuildMember>().OneAsync(partial.ID))!;
        partialLoaded.Status.Should().Be(MemberStatus.QuestionnaireSubmitted);
        partialLoaded.Application.Should().NotBeNull();
        partialLoaded.Application!.IsAutoKickEnabled.Should().BeTrue();
        panels.TrackedEdits.Should().Contain(edit => edit.MemberId == partial.ID && edit.IncludeApplicationActions);
    }

    [Fact]
    public async Task UnknownMembership_LeavesTheActivePanelForTheNextRun()
    {
        GuildMember member = await SeedAsync(MemberStatus.Onboarding, messageId: 401, submitted: false);
        FakePanels panels = new()
        {
            UnknownMembers = [member.MemberId],
            Messages =
            [
                View(401, member.ID, nameof(MemberStatus.Onboarding),
                    Button(member.ID, GuildMember.StrangerCommandKick, "Kick"))
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Status.Should().Be(MemberStatus.Onboarding);
        loaded.Application.Should().NotBeNull();
        panels.TrackedEdits.Should().BeEmpty();
    }

    [Fact]
    public async Task HistoryBackfill_StripsDetachedPanelsAndLaterRunsOnlyMoveForward()
    {
        GuildMember kicked = await SeedAsync(MemberStatus.KickedByModerator, messageId: null, submitted: false, memberId: 51);
        GuildMember full = await SeedAsync(MemberStatus.FullMember, messageId: null, submitted: false, memberId: 52);
        await _db.Update<GuildMember>().MatchID(full.ID).Modify(member => member.JoinedAt, DateTime.UtcNow.AddDays(-1)).ExecuteAsync();
        FakePanels panels = new()
        {
            Roster = { [full.MemberId] = LiveMember.InGuild(MemberRole) },
            Messages =
            [
                View(10, kicked.ID, nameof(MemberStatus.KickedByModerator),
                    Button("old-app", StrangerApplicationEmbed.StrangerCommandPromote, "Promote")),
                View(20, full.ID, nameof(MemberStatus.FullMember),
                    Button(full.ID, GuildMember.StrangerCommandKick, "Kick", disabled: true),
                    Button(full.ID, GuildMember.StrangerCommandBan, "Ban"),
                    Button("old-app", StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))
            ]
        };
        StatusPanelReconciliationService service = Service(panels, pageSize: 10, maxPages: 5);

        await service.ReconcileGuildAsync(GuildId);

        panels.PreservedEdits.Should().Contain(edit => edit.MessageId == 10 && edit.ButtonCount == 0);
        panels.PreservedEdits.Should().Contain(edit => edit.MessageId == 20 && edit.ButtonCount == 2);
        StatusPanelReconciliationState state =
            (await _db.Find<StatusPanelReconciliationState>().OneAsync($"{GuildId}-{ChannelId}"))!;
        state.BacklogScanComplete.Should().BeTrue();
        state.HighWaterMessageId.Should().Be(20);
        int latest = panels.LatestCalls;
        int after = panels.AfterCalls;

        panels.Messages.Add(View(30, kicked.ID, nameof(MemberStatus.KickedByModerator),
            Button("old-app", StrangerApplicationEmbed.StrangerCommandPromote, "Promote")));
        await service.ReconcileGuildAsync(GuildId);

        panels.LatestCalls.Should().Be(latest);
        panels.BeforeCalls.Should().Be(0);
        panels.AfterCalls.Should().BeGreaterThan(after);
        panels.PreservedEdits.Should().Contain(edit => edit.MessageId == 30 && edit.ButtonCount == 0);
    }

    [Fact]
    public async Task HistoryBackfill_ResumesAfterAShortRunAndATransientEditFailure()
    {
        FakePanels panels = new()
        {
            Messages =
            [
                View(10, "missing", nameof(MemberStatus.Onboarding),
                    Button("missing", GuildMember.StrangerCommandKick, "Kick")),
                View(20, "missing", nameof(MemberStatus.Onboarding),
                    Button("missing", GuildMember.StrangerCommandKick, "Kick")),
                View(30, "missing", nameof(MemberStatus.Onboarding),
                    Button("missing", GuildMember.StrangerCommandKick, "Kick")),
                View(40, "missing", nameof(MemberStatus.Onboarding),
                    Button("missing", GuildMember.StrangerCommandKick, "Kick"))
            ]
        };
        StatusPanelReconciliationService service = Service(panels, pageSize: 2, maxPages: 1);

        await service.ReconcileGuildAsync(GuildId);

        panels.LatestCalls.Should().Be(1);
        panels.BeforeCalls.Should().Be(0);
        StatusPanelReconciliationState paused =
            (await _db.Find<StatusPanelReconciliationState>().OneAsync($"{GuildId}-{ChannelId}"))!;
        paused.BacklogScanComplete.Should().BeFalse();
        paused.HighWaterMessageId.Should().Be(40);
        paused.BacklogBeforeMessageId.Should().Be(30);

        await service.ReconcileGuildAsync(GuildId);

        panels.LatestCalls.Should().Be(1);
        panels.BeforeCalls.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task HistoryBackfill_UnreadablePageKeepsCursorUntilAccessReturns()
    {
        FakePanels panels = new()
        {
            Messages = [.. new ulong[] { 10, 20, 30 }.Select(id =>
                View(id, "missing", nameof(MemberStatus.Onboarding),
                    Button("missing", GuildMember.StrangerCommandKick, "Kick")))]
        };
        await Service(panels, pageSize: 2, maxPages: 1).ReconcileGuildAsync(GuildId);

        panels.BeforeUnavailable = true;
        await Service(panels, pageSize: 2).ReconcileGuildAsync(GuildId);
        string key = $"{GuildId}-{ChannelId}";
        StatusPanelReconciliationState paused = (await _db.Find<StatusPanelReconciliationState>().OneAsync(key))!;
        paused.BacklogScanComplete.Should().BeFalse();
        paused.BacklogBeforeMessageId.Should().Be(20);
        paused.HighWaterMessageId.Should().Be(30);
        panels.PreservedEdits.Should().NotContain(edit => edit.MessageId == 10);

        panels.BeforeUnavailable = false;
        await Service(panels, pageSize: 2).ReconcileGuildAsync(GuildId);
        panels.PreservedEdits.Should().ContainSingle(edit => edit.MessageId == 10 && edit.ButtonCount == 0);
        (await _db.Find<StatusPanelReconciliationState>().OneAsync(key))!.BacklogScanComplete.Should().BeTrue();
    }

    [Fact]
    public async Task HistoryBackfill_RetriesTheSamePageAfterATransientEditFailure()
    {
        FakePanels panels = new()
        {
            FailPreserveMessageId = 15,
            PreserveFailures = 1,
            Messages =
            [
                View(15, "missing", nameof(MemberStatus.Onboarding),
                    Button("missing", StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))
            ]
        };
        StatusPanelReconciliationService service = Service(panels, pageSize: 10, maxPages: 5);

        await service.ReconcileGuildAsync(GuildId);

        StatusPanelReconciliationState paused =
            (await _db.Find<StatusPanelReconciliationState>().OneAsync($"{GuildId}-{ChannelId}"))!;
        paused.WatchMessageIds.Should().Contain(15UL);
        panels.PreservedEdits.Should().BeEmpty();

        await service.ReconcileGuildAsync(GuildId);

        panels.PreservedEdits.Should().ContainSingle().Which.MessageId.Should().Be(15);
        (await _db.Find<StatusPanelReconciliationState>().OneAsync($"{GuildId}-{ChannelId}"))!
            .WatchMessageIds.Should().NotContain(15UL);
    }

    [Fact]
    public async Task DeleteApplicationWidget_DoesNotDetachANewerRejoinWidget()
    {
        (GuildMember created, _) = await GuildMember.EnsureExistsAsync(
            _db, GuildId, 70, "user", "<@70>", MemberStatus.Onboarding, "setup");
        StrangerApplicationEmbed oldWidget = await AttachAsync(created.ID, 70);
        GuildMember stale = (await _db.Find<GuildMember>().OneAsync(created.ID))!;
        StrangerApplicationEmbed newer = await AttachAsync(created.ID, 71);

        await stale.DeleteApplicationWidget(_db, null!);

        (await _db.Find<GuildMember>().OneAsync(created.ID))!.Application!.ID.Should().Be(newer.ID);
        (await _db.Find<StrangerApplicationEmbed>().OneAsync(oldWidget.ID)).Should().NotBeNull();
    }

    [Fact]
    public async Task MissingPanel_KeepsAnActiveApplication()
    {
        GuildMember member = await SeedAsync(MemberStatus.Onboarding, messageId: 501, submitted: false);

        await Service(new FakePanels()).ReconcileGuildAsync(GuildId);

        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Status.Should().Be(MemberStatus.Onboarding);
        loaded.Application.Should().NotBeNull();
        (await _db.Find<StrangerApplicationEmbed>().OneAsync(ApplicationId(501))).Should().NotBeNull();
    }

    [Fact]
    public async Task MissingPanel_KeepsAnApplicationWhileRemovalIsUnconfirmed()
    {
        GuildMember member = await SeedAsync(MemberStatus.AutoKicked, messageId: 506, submitted: false, memberId: 46);
        FakePanels panels = new()
        {
            Roster = { [member.MemberId] = LiveMember.InGuild(StrangerRole) }
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Status.Should().Be(MemberStatus.AutoKicked);
        loaded.Application.Should().NotBeNull();
    }

    [Fact]
    public async Task MissingPanel_DetachesADepartedMember()
    {
        GuildMember member = await SeedAsync(MemberStatus.KickedByModerator, messageId: 502, submitted: true);

        await Service(new FakePanels()).ReconcileGuildAsync(GuildId);

        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Application.Should().BeNull();
        loaded.Status.Should().Be(MemberStatus.KickedByModerator);
        (await _db.Find<StrangerApplicationEmbed>().OneAsync(ApplicationId(502))).Should().BeNull();
    }

    [Fact]
    public async Task UnavailableEdit_DoesNotDeleteTheApplication()
    {
        GuildMember member = await SeedAsync(MemberStatus.Onboarding, messageId: 503, submitted: false);
        FakePanels panels = new()
        {
            UnavailableTracked = { member.ID },
            Roster = { [member.MemberId] = LiveMember.InGuild(StrangerRole) },
            Messages =
            [
                View(503, member.ID, nameof(MemberStatus.Onboarding),
                    Button(member.ID, GuildMember.StrangerCommandKick, "Kick"))
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        panels.TrackedEdits.Should().BeEmpty();
        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Application.Should().NotBeNull();
        loaded.Status.Should().Be(MemberStatus.Onboarding);
    }

    [Fact]
    public async Task StaleRoster_DoesNotDisableAutoKick()
    {
        GuildMember member = await SeedAsync(MemberStatus.QuestionnaireSubmitted, messageId: 504, submitted: true, memberId: 44);
        FakePanels panels = new()
        {
            Roster = { [member.MemberId] = LiveMember.InGuild(StrangerRole, MemberRole) },
            Probe = { [member.MemberId] = LiveMember.InGuild(StrangerRole) },
            Messages =
            [
                View(504, member.ID, nameof(MemberStatus.QuestionnaireSubmitted),
                    Button(member.ID, GuildMember.StrangerCommandKick, "Kick"),
                    Button(member.ID, GuildMember.StrangerCommandBan, "Ban"),
                    Button(ApplicationId(504), StrangerApplicationEmbed.StrangerCommandPromote, "Promote"),
                    Button(ApplicationId(504), StrangerApplicationEmbed.StrangerCommandDisableAutoKick, "Disable auto-kick"))
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Application.Should().NotBeNull();
        loaded.Application!.IsAutoKickEnabled.Should().BeTrue();
        loaded.Status.Should().Be(MemberStatus.QuestionnaireSubmitted);
        panels.TrackedEdits.Should().OnlyContain(edit => edit.IncludeApplicationActions);
    }

    [Fact]
    public async Task WatchedMemberPanel_LosesButtonsAfterAnOfflineDeparture()
    {
        GuildMember full = await SeedAsync(MemberStatus.FullMember, messageId: null, submitted: false, memberId: 55);
        await _db.Update<GuildMember>().MatchID(full.ID).Modify(member => member.JoinedAt, DateTime.UtcNow.AddDays(-1)).ExecuteAsync();
        FakePanels panels = new()
        {
            Roster = { [full.MemberId] = LiveMember.InGuild(MemberRole) },
            Messages =
            [
                View(60, full.ID, nameof(MemberStatus.FullMember),
                    Button(full.ID, GuildMember.StrangerCommandKick, "Kick"),
                    Button(full.ID, GuildMember.StrangerCommandBan, "Ban"))
            ]
        };
        StatusPanelReconciliationService service = Service(panels);

        await service.ReconcileGuildAsync(GuildId);

        StatusPanelReconciliationState watched =
            (await _db.Find<StatusPanelReconciliationState>().OneAsync($"{GuildId}-{ChannelId}"))!;
        watched.BacklogScanComplete.Should().BeTrue();
        watched.WatchMessageIds.Should().Contain(60UL);
        panels.PreservedEdits.Should().BeEmpty();

        panels.Roster.Clear();
        await service.ReconcileGuildAsync(GuildId);

        panels.PreservedEdits.Should().ContainSingle()
            .Which.Should().Be(new PreservedEdit(60, 0));
        (await _db.Find<StatusPanelReconciliationState>().OneAsync($"{GuildId}-{ChannelId}"))!
            .WatchMessageIds.Should().NotContain(60UL);
    }

    [Fact]
    public async Task ReplacedApplication_IsStrippedAfterTheCursorMovesOn()
    {
        GuildMember member = await SeedAsync(MemberStatus.Onboarding, messageId: 70, submitted: false, memberId: 56);
        FakePanels panels = new()
        {
            Roster = { [member.MemberId] = LiveMember.InGuild(StrangerRole) },
            Messages =
            [
                View(70, member.ID, nameof(MemberStatus.Onboarding),
                    Button(member.ID, GuildMember.StrangerCommandKick, "Kick"),
                    Button(member.ID, GuildMember.StrangerCommandBan, "Ban"),
                    Button(ApplicationId(70), StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))
            ]
        };
        StatusPanelReconciliationService service = Service(panels);

        await service.ReconcileGuildAsync(GuildId);

        (await _db.Find<StatusPanelReconciliationState>().OneAsync($"{GuildId}-{ChannelId}"))!
            .WatchMessageIds.Should().Contain(70UL);

        await AttachAsync(member.ID, 71);
        panels.Messages.Add(View(71, member.ID, nameof(MemberStatus.Onboarding),
            Button(member.ID, GuildMember.StrangerCommandKick, "Kick"),
            Button(ApplicationId(71), StrangerApplicationEmbed.StrangerCommandPromote, "Promote")));
        await service.ReconcileGuildAsync(GuildId);

        panels.PreservedEdits.Should().Contain(edit => edit.MessageId == 70 && edit.ButtonCount == 0);
    }

    [Fact]
    public async Task HistoryScan_RepairsLaterPanelsWhenOneEditStaysUnavailable()
    {
        FakePanels panels = new()
        {
            StuckPreserve = { 30 },
            Messages =
            [
                View(20, "missing", nameof(MemberStatus.Onboarding),
                    Button("missing", StrangerApplicationEmbed.StrangerCommandPromote, "Promote")),
                View(30, "missing", nameof(MemberStatus.Onboarding),
                    Button("missing", StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        panels.PreservedEdits.Should().ContainSingle()
            .Which.Should().Be(new PreservedEdit(20, 0));
        StatusPanelReconciliationState state =
            (await _db.Find<StatusPanelReconciliationState>().OneAsync($"{GuildId}-{ChannelId}"))!;
        state.BacklogScanComplete.Should().BeTrue();
        state.HighWaterMessageId.Should().Be(30);
        state.WatchMessageIds.Should().Contain(30UL);
    }

    [Fact]
    public async Task MissingEdit_KeepsAnActiveApplicationAndDetachesADeparture()
    {
        GuildMember active = await SeedAsync(MemberStatus.Onboarding, messageId: 81, submitted: false, memberId: 81);
        GuildMember kicked = await SeedAsync(MemberStatus.KickedByModerator, messageId: 82, submitted: true, memberId: 82);
        FakePanels panels = new()
        {
            MissingTracked = { active.ID, kicked.ID },
            Roster = { [active.MemberId] = LiveMember.InGuild(StrangerRole) },
            Messages =
            [
                View(81, active.ID, nameof(MemberStatus.Onboarding),
                    Button(active.ID, GuildMember.StrangerCommandKick, "Kick")),
                View(82, kicked.ID, nameof(MemberStatus.KickedByModerator),
                    Button(ApplicationId(82), StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        (await _db.Find<GuildMember>().OneAsync(active.ID))!.Application.Should().NotBeNull();
        (await _db.Find<GuildMember>().OneAsync(kicked.ID))!.Application.Should().BeNull();
    }

    [Fact]
    public async Task MissingPanel_KeepsAPromotionWhoseRolesNoLongerMatch()
    {
        GuildMember strangerOnly = await SeedAsync(MemberStatus.FullMember, messageId: 83, submitted: true, memberId: 83);
        GuildMember neitherRole = await SeedAsync(MemberStatus.FullMember, messageId: 84, submitted: true, memberId: 84);
        GuildMember completed = await SeedAsync(MemberStatus.FullMember, messageId: 85, submitted: true, memberId: 85);
        FakePanels panels = new()
        {
            Roster =
            {
                [strangerOnly.MemberId] = LiveMember.InGuild(StrangerRole),
                [neitherRole.MemberId] = LiveMember.InGuild(),
                [completed.MemberId] = LiveMember.InGuild(MemberRole)
            }
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        (await _db.Find<GuildMember>().OneAsync(strangerOnly.ID))!.Application.Should().NotBeNull();
        (await _db.Find<GuildMember>().OneAsync(neitherRole.ID))!.Application.Should().NotBeNull();
        (await _db.Find<GuildMember>().OneAsync(completed.ID))!.Application.Should().BeNull();
    }

    [Fact]
    public async Task TrackedPanel_MissedRejoin_KeepsTheApplicationAndClearsItsButtons()
    {
        GuildMember member = await SeedAsync(
            MemberStatus.QuestionnaireSubmitted, messageId: 86, submitted: true, memberId: 86);
        FakePanels panels = new()
        {
            Roster = { [member.MemberId] = LiveMember.InGuild(DateTimeOffset.UtcNow.AddMinutes(1)) },
            Messages =
            [
                View(86, member.ID, nameof(MemberStatus.QuestionnaireSubmitted),
                    Button(ApplicationId(86), StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Status.Should().Be(MemberStatus.QuestionnaireSubmitted);
        loaded.Application.Should().NotBeNull();
        panels.TrackedEdits.Should().BeEmpty();
        panels.PreservedEdits.Should().Contain(edit => edit.MessageId == 86 && edit.ButtonCount == 0);
    }

    [Fact]
    public async Task TrackedPanel_FreshJoinClearsButtonsWhenTheRosterStillShowsTheOldStay()
    {
        GuildMember member = await SeedAsync(
            MemberStatus.QuestionnaireSubmitted, messageId: 88, submitted: true, memberId: 88);
        FakePanels panels = new()
        {
            Roster = { [member.MemberId] = LiveMember.InGuild(MemberRole) },
            Probe = { [member.MemberId] = LiveMember.InGuild(DateTimeOffset.UtcNow.AddMinutes(1), MemberRole) },
            Messages =
            [
                View(88, member.ID, nameof(MemberStatus.QuestionnaireSubmitted),
                    Button(ApplicationId(88), StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Status.Should().Be(MemberStatus.QuestionnaireSubmitted);
        loaded.Application.Should().NotBeNull();
        panels.TrackedEdits.Should().BeEmpty();
        panels.PreservedEdits.Should().Contain(edit => edit.MessageId == 88 && edit.ButtonCount == 0);
    }

    [Fact]
    public async Task MissingPanel_KeepsTheApplicationWhenRemovalIsMarkedBeforeTheGate()
    {
        GuildMember member = await SeedAsync(MemberStatus.FullMember, messageId: 89, submitted: true, memberId: 89);
        FakePanels panels = new()
        {
            Roster = { [member.MemberId] = LiveMember.InGuild(MemberRole) },
            BeforeGetPanel = async messageId =>
            {
                if (messageId != 89)
                {
                    return;
                }

                bool marked = await member.TryTransitionAsync(
                    _db, MemberStatus.KickedByModerator, reason: "click admitted before the gate");
                marked.Should().BeTrue();
            }
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Status.Should().Be(MemberStatus.KickedByModerator);
        loaded.Application.Should().NotBeNull();
    }

    [Fact]
    public async Task MissingPanel_KeepsTheApplicationWhenRemovalStartsDuringTheProbe()
    {
        GuildMember member = await SeedAsync(MemberStatus.FullMember, messageId: 91, submitted: true, memberId: 91);
        FakePanels panels = new()
        {
            Roster = { [member.MemberId] = LiveMember.InGuild(MemberRole) },
            BeforeProbe = memberId =>
            {
                if (memberId == member.MemberId)
                {
                    MemberRemovalFlight.Enter(member.ID);
                }

                return Task.CompletedTask;
            }
        };

        try
        {
            await Service(panels).ReconcileGuildAsync(GuildId);
            GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
            loaded.Status.Should().Be(MemberStatus.FullMember);
            loaded.Application.Should().NotBeNull();
        }
        finally
        {
            if (MemberRemovalFlight.IsInFlight(member.ID))
            {
                MemberRemovalFlight.Exit(member.ID);
            }
        }
    }

    [Fact]
    public async Task TrackedEditFailure_RemembersThePanelAfterTheCursorMovesOn()
    {
        GuildMember member = await SeedAsync(MemberStatus.Onboarding, messageId: 15, submitted: false, memberId: 15);
        FakePanels panels = new()
        {
            ThrowTracked = { member.ID },
            Roster = { [member.MemberId] = LiveMember.InGuild(StrangerRole) },
            Messages =
            [
                View(15, member.ID, nameof(MemberStatus.Onboarding),
                    Button(member.ID, GuildMember.StrangerCommandKick, "Kick"))
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        (await _db.Find<GuildMember>().OneAsync(member.ID))!.Application.Should().NotBeNull();
        StatusPanelReconciliationState state =
            (await _db.Find<StatusPanelReconciliationState>().OneAsync($"{GuildId}-{ChannelId}"))!;
        state.HighWaterMessageId.Should().Be(15);
        state.WatchMessageIds.Should().Contain(15UL);
    }

    [Fact]
    public async Task HistoryScan_WatchesAButtonlessEmbedThatIsStillBeingPublished()
    {
        DateTimeOffset settled = DateTimeOffset.UtcNow -
                                 StatusPanelReconciliationPolicy.UnpublishedPanelGrace - TimeSpan.FromSeconds(1);
        FakePanels panels = new()
        {
            Messages =
            [
                new StatusPanelView(14, true, settled, null, null, []),
                new StatusPanelView(15, true, DateTimeOffset.UtcNow, null, null, [])
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        StatusPanelReconciliationState state =
            (await _db.Find<StatusPanelReconciliationState>().OneAsync($"{GuildId}-{ChannelId}"))!;
        state.HighWaterMessageId.Should().Be(15);
        state.WatchMessageIds.Should().Contain(15UL).And.NotContain(14UL);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryScan_LeavesTheButtonDisabledWhileTheRemovalIsStillRunning(bool linked)
    {
        GuildMember member = await SeedAsync(MemberStatus.KickedByModerator, messageId: linked ? 71UL : null,
            submitted: false, memberId: 71);
        FakePanels panels = new()
        {
            Roster = { [member.MemberId] = LiveMember.InGuild() },
            Messages =
            [
                View(71, member.ID, nameof(MemberStatus.KickedByModerator),
                    Button(member.ID, GuildMember.StrangerCommandKick, "Kick", disabled: true),
                    Button(member.ID, GuildMember.StrangerCommandBan, "Ban", disabled: true))
            ]
        };

        MemberRemovalFlight.Enter(member.ID);
        try
        {
            await Service(panels).ReconcileGuildAsync(GuildId);
            panels.PreservedEdits.Should().BeEmpty();
            StatusPanelReconciliationState state =
                (await _db.Find<StatusPanelReconciliationState>().OneAsync($"{GuildId}-{ChannelId}"))!;
            state.WatchMessageIds.Should().Contain(71UL);
        }
        finally
        {
            MemberRemovalFlight.Exit(member.ID);
        }

        await Service(panels).ReconcileGuildAsync(GuildId);
        panels.PreservedEdits.Should().ContainSingle().Which.Should().Be(new PreservedEdit(71, 1));
        if (linked)
        {
            (await _db.Find<GuildMember>().OneAsync(member.ID))!.Application!.MessageId.Should().Be(71);
        }
    }

    [Fact]
    public async Task RetainedKick_DoesNotMarkARejoinedStay()
    {
        GuildMember member = await SeedAsync(MemberStatus.FullMember, messageId: null, submitted: false, memberId: 70);
        DateTime previousJoin = member.JoinedAt;
        (await member.ReactivateAsync(_db)).Should().BeTrue();

        bool marked = await member.TryTransitionAsync(
            _db,
            MemberStatus.KickedByModerator,
            reason: "stale panel",
            extraMatch: filters => filters.Eq(m => m.JoinedAt, previousJoin));

        marked.Should().BeFalse();
        GuildMember rejoined = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        rejoined.Status.Should().Be(MemberStatus.New);
        rejoined.JoinedAt.Should().NotBe(previousJoin);
    }

    [Fact]
    public async Task RemovalMark_OverlappingClicksCannotBothOwnTheSameKick()
    {
        GuildMember first = await SeedAsync(MemberStatus.FullMember, null, false, memberId: 97);
        GuildMember second = (await _db.Find<GuildMember>().OneAsync(first.ID))!;
        MemberRemovalFlight.TryEnter(first.ID).Should().BeTrue();
        try
        {
            (await first.TryMarkRemovalAsync(_db, MemberStatus.KickedByModerator, first.JoinedAt, "kick", 1))
                .Should().Be(MemberStatus.FullMember);

            // Force the second click after the first mark but before the first Discord call completes.
            if (MemberRemovalFlight.TryEnter(second.ID))
            {
                try
                {
                    (await second.TryMarkRemovalAsync(_db, MemberStatus.KickedByModerator, second.JoinedAt, "kick", 2))
                        .Should().BeNull("the second click must not receive authority to undo the first kick");
                }
                finally
                {
                    MemberRemovalFlight.Exit(second.ID);
                }
            }
        }
        finally
        {
            MemberRemovalFlight.Exit(first.ID);
        }
    }

    [Fact]
    public async Task RemovalMark_ReplacesThePersistedStatusRatherThanTheStaleSnapshot()
    {
        GuildMember stale = await SeedAsync(
            MemberStatus.StrangerRoleRemoved, messageId: null, submitted: false, memberId: 92);
        GuildMember promoted = (await _db.Find<GuildMember>().OneAsync(stale.ID))!;
        (await promoted.TryTransitionAsync(_db, MemberStatus.FullMember, reason: "role event")).Should().BeTrue();

        MemberStatus? replaced = await stale.TryMarkRemovalAsync(
            _db, MemberStatus.KickedByModerator, retainedJoinedAt: null, reason: "kick", actorId: null);

        replaced.Should().Be(MemberStatus.FullMember);
        GuildMember marked = (await _db.Find<GuildMember>().OneAsync(stale.ID))!;
        marked.Status.Should().Be(MemberStatus.KickedByModerator);
        marked.StatusHistory.Should().Contain(evt =>
            evt.From == MemberStatus.FullMember && evt.To == MemberStatus.KickedByModerator);

        (await stale.TryTransitionAsync(
            _db,
            replaced!.Value,
            allowedFrom: [MemberStatus.KickedByModerator],
            reason: "rollback after failed kick")).Should().BeTrue();
        (await _db.Find<GuildMember>().OneAsync(stale.ID))!.Status.Should().Be(MemberStatus.FullMember);
    }

    [Fact]
    public async Task RemovalMark_DoesNotMarkARejoinedStayFromALinkedClick()
    {
        GuildMember member = await SeedAsync(
            MemberStatus.Onboarding, messageId: 93, submitted: false, memberId: 93);
        DateTime admitted = member.JoinedAt;
        (await member.TryTransitionAsync(_db, MemberStatus.QuestionnaireSubmitted, reason: "same stay"))
            .Should().BeTrue();

        MemberStatus? sameStay = await member.TryMarkRemovalAsync(
            _db, MemberStatus.KickedByModerator, admitted, reason: "linked click", actorId: null);
        sameStay.Should().Be(MemberStatus.QuestionnaireSubmitted);

        (await member.TryTransitionAsync(
            _db,
            MemberStatus.QuestionnaireSubmitted,
            allowedFrom: [MemberStatus.KickedByModerator],
            reason: "restore")).Should().BeTrue();
        (await member.ReactivateAsync(_db)).Should().BeTrue();

        MemberStatus? rejoined = await member.TryMarkRemovalAsync(
            _db, MemberStatus.KickedByModerator, admitted, reason: "linked click", actorId: null);
        rejoined.Should().BeNull();
        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Status.Should().Be(MemberStatus.New);
        loaded.JoinedAt.Should().NotBe(admitted);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task TrackedRoleChange_RestoresTheApplicantWhenStrangerOnlyRolesReturn(bool promoted, bool submitted)
    {
        MemberStatus original = submitted ? MemberStatus.QuestionnaireSubmitted : MemberStatus.Onboarding;
        MemberStatus provisional = promoted ? MemberStatus.FullMember : MemberStatus.StrangerRoleRemoved;
        GuildMember member = await SeedAsync(original, messageId: 94, submitted: submitted, memberId: 94);
        FakePanels panels = new()
        {
            Roster = { [member.MemberId] = promoted ? LiveMember.InGuild(MemberRole) : LiveMember.InGuild() },
            Messages =
            [
                View(94, member.ID, original.ToString(),
                    Button(member.ID, GuildMember.StrangerCommandKick, "Kick"))
            ]
        };
        panels.OnTrackedEdit = () => panels.Probe[member.MemberId] = LiveMember.InGuild(StrangerRole);

        await Service(panels).ReconcileGuildAsync(GuildId);

        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Status.Should().Be(provisional);
        loaded.Application.Should().NotBeNull();

        // A later run sees stable stranger-only roles. Screening queries QuestionnaireSubmitted.
        panels.Roster[member.MemberId] = LiveMember.InGuild(StrangerRole);
        panels.Messages = [View(94, member.ID, provisional.ToString(),
            Button(member.ID, GuildMember.StrangerCommandKick, "Kick"),
            Button(member.ID, GuildMember.StrangerCommandBan, "Ban"))];
        panels.TrackedEdits.Clear();
        await Service(panels).ReconcileGuildAsync(GuildId);

        GuildMember retried = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        retried.Application!.QuestionnaireSubmittedAt.Should().Be(member.Application!.QuestionnaireSubmittedAt);
        retried.Status.Should().Be(original);
        panels.TrackedEdits.Should().ContainSingle().Which.IncludeApplicationActions.Should().BeTrue();
        panels.BanChecks.Should().Be(0);
        panels.MemberReads.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task TrackedPromotion_BothRolesDuringEditKeepSubmissionUntilPromotionCompletes()
    {
        GuildMember member = await SeedAsync(MemberStatus.QuestionnaireSubmitted, 96, submitted: true);
        FakePanels panels = new()
        {
            Roster = { [member.MemberId] = LiveMember.InGuild(MemberRole) },
            Messages = [View(96, member.ID, nameof(MemberStatus.QuestionnaireSubmitted),
                Button(ApplicationId(96), StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))]
        };
        panels.OnTrackedEdit = () => panels.Probe[member.MemberId] = LiveMember.InGuild(StrangerRole, MemberRole);
        await Service(panels).ReconcileGuildAsync(GuildId);
        (await _db.Find<GuildMember>().OneAsync(member.ID))!.Application!.MessageId.Should().Be(96);

        panels.OnTrackedEdit = null;
        panels.Probe.Clear();
        await Service(panels).ReconcileGuildAsync(GuildId);
        (await _db.Find<GuildMember>().OneAsync(member.ID))!.Application.Should().BeNull();
    }

    [Fact]
    public async Task TrackedPromotion_WatchesPanelBeforeLosingTheLinkBehindTheCursor()
    {
        FakePanels panels = new() { Messages = [View(100, "missing", nameof(MemberStatus.FullMember))] };
        await Service(panels).ReconcileGuildAsync(GuildId);
        GuildMember member = await SeedAsync(MemberStatus.QuestionnaireSubmitted, 98, submitted: true);
        panels.Roster[member.MemberId] = LiveMember.InGuild(MemberRole);
        panels.Messages.Add(View(98, member.ID, nameof(MemberStatus.QuestionnaireSubmitted),
            Button(member.ID, GuildMember.StrangerCommandKick, "Kick")));
        using CancellationTokenSource stop = new();
        panels.OnTrackedEdit = stop.Cancel;
        Func<Task> run = () => Service(panels).ReconcileGuildAsync(GuildId, stop.Token);
        await run.Should().ThrowAsync<OperationCanceledException>();
        (await _db.Find<GuildMember>().OneAsync(member.ID))!.Application.Should().BeNull();
        StatusPanelReconciliationState state =
            (await _db.Find<StatusPanelReconciliationState>().OneAsync($"{GuildId}-{ChannelId}"))!;
        state.HighWaterMessageId.Should().Be(100);
        state.WatchMessageIds.Should().Contain(98UL);

        panels.Roster.Clear();
        await Service(panels).ReconcileGuildAsync(GuildId);
        panels.PreservedEdits.Should().Contain(new PreservedEdit(98, 0));
    }

    [Fact]
    public async Task TrackedPromotion_KeepsTheApplicationWhenTheMemberRejoinsDuringTheEdit()
    {
        GuildMember member = await SeedAsync(
            MemberStatus.QuestionnaireSubmitted, messageId: 95, submitted: true, memberId: 95);
        FakePanels panels = new()
        {
            Roster = { [member.MemberId] = LiveMember.InGuild(MemberRole) },
            Messages =
            [
                View(95, member.ID, nameof(MemberStatus.QuestionnaireSubmitted),
                    Button(ApplicationId(95), StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))
            ]
        };
        panels.OnTrackedEdit = () =>
            panels.Probe[member.MemberId] = LiveMember.InGuild(DateTimeOffset.UtcNow.AddMinutes(1), MemberRole);

        await Service(panels).ReconcileGuildAsync(GuildId);

        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Status.Should().Be(MemberStatus.FullMember);
        loaded.Application.Should().NotBeNull();
        panels.BanChecks.Should().Be(0);
        panels.MemberReads.Should().Be(2);
    }

    [Fact]
    public async Task StatusTransition_RequiresTheObservedApplicationMessage()
    {
        GuildMember member = await SeedAsync(MemberStatus.Onboarding, messageId: 90, submitted: false);
        bool rejected = await member.TryTransitionAsync(
            _db,
            MemberStatus.LeftVoluntarily,
            reason: "stale reconciliation",
            extraMatch: filters => filters.Eq(m => m.Application!.MessageId, 999UL));

        rejected.Should().BeFalse();
        (await _db.Find<GuildMember>().OneAsync(member.ID))!.Status.Should().Be(MemberStatus.Onboarding);

        bool applied = await member.TryTransitionAsync(
            _db,
            MemberStatus.LeftVoluntarily,
            reason: StatusPanelReconciliationPolicy.LeftWhileOfflineReason,
            extraMatch: filters => filters.Eq(m => m.Application!.MessageId, 90UL));
        applied.Should().BeTrue();
        (await _db.Find<GuildMember>().OneAsync(member.ID))!.Status.Should().Be(MemberStatus.LeftVoluntarily);
    }

    [Theory]
    [InlineData(MemberStatus.LeftVoluntarily)]
    [InlineData(MemberStatus.AutoKicked)]
    [InlineData(MemberStatus.KickedByModerator)]
    public async Task DepartedTrackedPanel_ProbesAgainBeforeDetachAndSkipsTheBanCheck(MemberStatus status)
    {
        GuildMember member = await SeedAsync(status, messageId: 410, submitted: true, memberId: 41);
        FakePanels panels = new()
        {
            Messages =
            [
                View(410, member.ID, status.ToString(),
                    Button(ApplicationId(410), StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        (await _db.Find<GuildMember>().OneAsync(member.ID))!.Application.Should().BeNull();
        panels.MemberReads.Should().Be(2);
        panels.BanChecks.Should().Be(0);
        panels.ConfirmAbsentCalls.Should().Be(0);
    }

    [Fact]
    public async Task DepartedTrackedPanel_KeepsTheApplicationWhenTheMemberRejoinsDuringTheEdit()
    {
        GuildMember member = await SeedAsync(
            MemberStatus.LeftVoluntarily, messageId: 411, submitted: true, memberId: 42);
        FakePanels panels = new()
        {
            Messages =
            [
                View(411, member.ID, nameof(MemberStatus.LeftVoluntarily),
                    Button(ApplicationId(411), StrangerApplicationEmbed.StrangerCommandPromote, "Promote"))
            ]
        };
        panels.OnTrackedEdit = () =>
            panels.Probe[member.MemberId] = LiveMember.InGuild(DateTimeOffset.UtcNow.AddMinutes(1));

        await Service(panels).ReconcileGuildAsync(GuildId);

        GuildMember loaded = (await _db.Find<GuildMember>().OneAsync(member.ID))!;
        loaded.Status.Should().Be(MemberStatus.LeftVoluntarily);
        loaded.Application.Should().NotBeNull();
        panels.BanChecks.Should().Be(0);
    }

    [Theory]
    [InlineData(MemberStatus.LeftVoluntarily)]
    [InlineData(MemberStatus.AutoKicked)]
    public async Task HistoricalDepartedPanel_DoesNotProbeMembershipOrBans(MemberStatus status)
    {
        GuildMember member = await SeedAsync(status, messageId: null, submitted: false, memberId: 78);
        FakePanels panels = new()
        {
            Messages =
            [
                View(78, member.ID, status.ToString(),
                    Button(member.ID, GuildMember.StrangerCommandKick, "Kick"))
            ]
        };

        await Service(panels).ReconcileGuildAsync(GuildId);

        panels.MemberReads.Should().Be(0);
        panels.BanChecks.Should().Be(0);
        panels.ConfirmAbsentCalls.Should().Be(0);
        panels.PreservedEdits.Should().Contain(edit => edit.MessageId == 78 && edit.ButtonCount == 0);
    }

    private StatusPanelReconciliationService Service(FakePanels panels, int pageSize = 100, int maxPages = 5) =>
        new(
            _db,
            new ConfigService(),
            panels,
            new Ready(),
            NullLogger<StatusPanelReconciliationService>.Instance)
        {
            PageSize = pageSize,
            MaxPagesPerRun = maxPages
        };

    private async Task<GuildMember> SeedAsync(
        MemberStatus status, ulong? messageId, bool submitted, ulong memberId = 20)
    {
        (GuildMember member, _) = await GuildMember.EnsureExistsAsync(
            _db, GuildId, memberId, "user", $"<@{memberId}>", MemberStatus.New, "setup");
        if (status != MemberStatus.New)
        {
            await member.TransitionToAsync(_db, status, "setup");
        }

        if (messageId is ulong id)
        {
            await AttachAsync(member.ID, id, submitted);
        }

        return (await _db.Find<GuildMember>().OneAsync(member.ID))!;
    }

    private async Task<StrangerApplicationEmbed> AttachAsync(string memberId, ulong messageId, bool submitted = true)
    {
        StrangerApplicationEmbed application = new()
        {
            GuildId = GuildId,
            ChannelId = ChannelId,
            MessageId = messageId,
            IsAutoKickEnabled = true,
            QuestionnaireSubmittedAt = submitted ? DateTime.UtcNow : null
        };
        await _db.SaveAsync(application);
        await _db.Update<GuildMember>().MatchID(memberId).Modify(member => member.Application, application).ExecuteAsync();
        return application;
    }

    private static string ApplicationId(ulong messageId) => $"{GuildId}-{ChannelId}-{messageId}";

    private static StatusPanelButtonView Button(string id, string action, string label, bool disabled = false) =>
        new($"strangers|{id}|{action}", label, disabled);

    private static StatusPanelView View(ulong messageId, string memberId, string status, params StatusPanelButtonView[] buttons) =>
        new(messageId, true, DateTimeOffset.UtcNow, memberId, status, [buttons]);

    private sealed class ConfigService : IGuildConfigService
    {
        public Task<GuildConfig?> GetAsync(ulong guildId, CancellationToken ct = default) =>
            Task.FromResult<GuildConfig?>(guildId == GuildId ? Config() : null);

        public Task<IReadOnlyList<GuildConfig>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GuildConfig>>([Config()]);

        public Task SaveAsync(GuildConfig config, CancellationToken ct = default) => Task.CompletedTask;

        private static GuildConfig Config() => new()
        {
            GuildId = GuildId,
            StrangerRoleId = StrangerRole,
            MemberRoleId = MemberRole,
            StrangerStatusChannelId = ChannelId
        };
    }

    private sealed class Ready : IDiscordReadinessService
    {
        public void MarkGuildAvailable(ulong guildId)
        {
        }

        public bool IsGuildReady(ulong guildId) => true;

        public void Reset()
        {
        }
    }

    private sealed class FakePanels : IStatusPanelReconciliationClient
    {
        public bool Available { get; set; } = true;

        public Dictionary<ulong, LiveMember> Roster { get; } = new();

        public Dictionary<ulong, LiveMember> Absent { get; } = new();

        public Dictionary<ulong, LiveMember> Probe { get; } = new();

        public HashSet<ulong> UnknownMembers { get; set; } = [];

        public HashSet<string> UnavailableTracked { get; } = [];

        public HashSet<string> MissingTracked { get; } = [];

        public HashSet<string> ThrowTracked { get; } = [];

        public int UnavailablePreserve { get; set; }

        public HashSet<ulong> StuckPreserve { get; } = [];

        public List<StatusPanelView> Messages { get; set; } = [];

        public List<TrackedEdit> TrackedEdits { get; } = [];

        public List<PreservedEdit> PreservedEdits { get; } = [];

        public int LatestCalls { get; private set; }

        public int BeforeCalls { get; private set; }

        public bool BeforeUnavailable { get; set; }

        public int AfterCalls { get; private set; }

        public ulong? FailPreserveMessageId { get; set; }

        public int PreserveFailures { get; set; }

        public int MemberReads { get; private set; }

        public int BanChecks { get; private set; }

        public int ConfirmAbsentCalls { get; private set; }

        public Func<ulong, Task>? BeforeGetPanel { get; set; }

        public Func<ulong, Task>? BeforeProbe { get; set; }

        public Action? OnTrackedEdit { get; set; }

        public bool IsGuildAvailable(ulong guildId) => Available;

        public Task<IReadOnlyDictionary<ulong, LiveMember>> GetRosterAsync(ulong guildId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<ulong, LiveMember>>(Roster);

        public Task<LiveMember> ConfirmAbsentMemberAsync(
            ulong guildId, ulong memberId, CancellationToken ct, bool checkBan = false)
        {
            ConfirmAbsentCalls++;
            return Task.FromResult(ResolveAbsent(memberId, checkBan));
        }

        public async Task<LiveMember> ProbeMemberAsync(
            ulong guildId, ulong memberId, CancellationToken ct, bool checkBan = false)
        {
            if (BeforeProbe is not null)
            {
                await BeforeProbe(memberId);
            }

            MemberReads++;
            if (Probe.TryGetValue(memberId, out LiveMember probed))
            {
                return probed;
            }

            if (Roster.TryGetValue(memberId, out LiveMember live))
            {
                return live;
            }

            return ResolveAbsent(memberId, checkBan);
        }

        private LiveMember ResolveAbsent(ulong memberId, bool checkBan)
        {
            if (UnknownMembers.Contains(memberId))
            {
                return LiveMember.Unknown;
            }

            if (!checkBan)
            {
                return LiveMember.NotInGuild();
            }

            BanChecks++;
            return Absent.TryGetValue(memberId, out LiveMember live) ? live : LiveMember.NotInGuild();
        }

        public async Task<PanelFetch> GetPanelAsync(ulong guildId, ulong channelId, ulong messageId, CancellationToken ct)
        {
            if (BeforeGetPanel is not null)
            {
                await BeforeGetPanel(messageId);
            }

            StatusPanelView? panel = Messages.FirstOrDefault(message => message.MessageId == messageId);
            return panel is null ? PanelFetch.Missing : PanelFetch.Found(panel);
        }

        public Task<PanelPage> GetLatestPanelsAsync(ulong guildId, ulong channelId, int limit, CancellationToken ct)
        {
            LatestCalls++;
            return Task.FromResult(Page(Messages.OrderByDescending(message => message.MessageId).Take(limit)));
        }

        public Task<PanelPage> GetPanelsBeforeAsync(
            ulong guildId, ulong channelId, ulong beforeId, int limit, CancellationToken ct)
        {
            BeforeCalls++;
            if (BeforeUnavailable)
            {
                return Task.FromResult(PanelPage.Failed);
            }

            return Task.FromResult(Page(
                Messages.Where(message => message.MessageId < beforeId).OrderByDescending(message => message.MessageId).Take(limit)));
        }

        public Task<PanelPage> GetPanelsAfterAsync(
            ulong guildId, ulong channelId, ulong afterId, int limit, CancellationToken ct)
        {
            AfterCalls++;
            return Task.FromResult(Page(
                Messages.Where(message => message.MessageId > afterId).OrderBy(message => message.MessageId).Take(limit)));
        }

        public Task<PanelEditResult> EditTrackedAsync(GuildMember member, bool includeApplicationActions, CancellationToken ct)
        {
            if (ThrowTracked.Contains(member.ID))
            {
                throw new InvalidOperationException("tracked edit failed");
            }

            if (UnavailableTracked.Contains(member.ID))
            {
                return Task.FromResult(PanelEditResult.Unavailable);
            }

            if (MissingTracked.Contains(member.ID))
            {
                return Task.FromResult(PanelEditResult.Missing);
            }

            OnTrackedEdit?.Invoke();
            TrackedEdits.Add(new TrackedEdit(member.ID, member.Status, includeApplicationActions));
            return Task.FromResult(PanelEditResult.Edited);
        }

        public Task<PanelEditResult> EditPreservingEmbedsAsync(
            ulong guildId,
            ulong channelId,
            ulong messageId,
            IReadOnlyList<IReadOnlyList<ModerationButton>> buttons,
            CancellationToken ct)
        {
            if (FailPreserveMessageId == messageId && PreserveFailures > 0)
            {
                PreserveFailures--;
                throw new InvalidOperationException("transient discord failure");
            }

            if (StuckPreserve.Contains(messageId) || UnavailablePreserve > 0)
            {
                if (UnavailablePreserve > 0)
                {
                    UnavailablePreserve--;
                }

                return Task.FromResult(PanelEditResult.Unavailable);
            }

            PreservedEdits.Add(new PreservedEdit(messageId, buttons.Sum(row => row.Count)));
            return Task.FromResult(PanelEditResult.Edited);
        }

        private static PanelPage Page(IEnumerable<StatusPanelView> messages) => PanelPage.Ok(messages.ToArray());
    }

    private readonly record struct TrackedEdit(string MemberId, MemberStatus Status, bool IncludeApplicationActions);

    private readonly record struct PreservedEdit(ulong MessageId, int ButtonCount);
}
