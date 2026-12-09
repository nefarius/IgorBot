using FluentAssertions;

using IgorBot.Schema;

namespace IgorBot.Tests.Schema;

public sealed class StatusPanelButtonTests
{
    [Theory]
    [InlineData(MemberStatus.KickedByModerator)]
    [InlineData(MemberStatus.BannedByModerator)]
    [InlineData(MemberStatus.KickedExternally)]
    [InlineData(MemberStatus.BannedExternally)]
    [InlineData(MemberStatus.BannedByHoneypot)]
    [InlineData(MemberStatus.AutoKicked)]
    [InlineData(MemberStatus.LeftVoluntarily)]
    public void DepartedMember_HasNoButtons(MemberStatus status)
    {
        GuildMember member = Build(status);
        member.GetStatusWidgetButtonRows(App(true, true), true).Should().BeEmpty();
        member.GetStatusWidgetButtonRows(App(true, false), true).Should().BeEmpty();
    }

    [Theory]
    [InlineData(MemberStatus.FullMember)]
    [InlineData(MemberStatus.StrangerRoleRemoved)]
    public void NoLongerApplicant_KeepsOnlyMemberActions(MemberStatus status)
    {
        IReadOnlyList<IReadOnlyList<DSharpPlus.Entities.DiscordButtonComponent>> rows =
            Build(status).GetStatusWidgetButtonRows(App(true, true), true);
        rows.Should().HaveCount(1);
        rows[0].Select(b => b.Label).Should().Equal("Kick", "Ban");
    }

    [Theory]
    [InlineData(MemberStatus.New)]
    [InlineData(MemberStatus.Onboarding)]
    [InlineData(MemberStatus.QuestionnaireSubmitted)]
    public void ActiveApplicant_ShowsApplicationActionsOnlyWhenIncluded(MemberStatus status)
    {
        GuildMember member = Build(status);
        member.GetStatusWidgetButtonRows(App(true, true), true).Select(r => r.Select(b => b.Label))
            .Should().BeEquivalentTo(new[] { new[] { "Kick", "Ban" }, new[] { "Promote", "Disable auto-kick" } });
        member.GetStatusWidgetButtonRows(App(true, true), false).Should().HaveCount(1);
    }

    [Fact]
    public void Unknown_DependsOnTimestamps()
    {
        GuildMember active = Build(MemberStatus.Unknown);
        active.GetStatusWidgetButtonRows(App(true, false), true).Should().HaveCount(2);

        GuildMember promoted = Build(MemberStatus.Unknown);
        promoted.PromotedAt = DateTime.UtcNow;
        promoted.GetStatusWidgetButtonRows(App(true, false), true).Should().HaveCount(1);

        GuildMember kicked = Build(MemberStatus.Unknown);
        kicked.KickedAt = DateTime.UtcNow.AddMinutes(1);
        kicked.GetStatusWidgetButtonRows(App(true, false), true).Should().BeEmpty();
    }

    private static StrangerApplicationEmbed App(bool submitted, bool autoKick) =>
        new()
        {
            GuildId = 10UL, ChannelId = 1UL, MessageId = 2UL, ID = "app",
            IsAutoKickEnabled = autoKick,
            QuestionnaireSubmittedAt = submitted ? DateTime.UtcNow : null
        };

    private static GuildMember Build(MemberStatus status) =>
        new()
        {
            GuildId = 10UL, MemberId = 20UL, Member = "user", Mention = "<@20>", ID = "10-20", Status = status
        };
}
