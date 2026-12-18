using System.Diagnostics.CodeAnalysis;

using DSharpPlus;
using DSharpPlus.Entities;

using MongoDB.Entities;

namespace IgorBot.Schema;

/// <summary>
///     Stores runtime data of a guild member.
/// </summary>
[SuppressMessage("ReSharper", "MemberCanBePrivate.Global")]
[SuppressMessage("ReSharper", "UnusedMember.Global")]
[SuppressMessage("ReSharper", "UnusedMember.Local")]
internal sealed partial class GuildMember : IEntity
{
    internal const string StrangerCommandKick = "kick";
    internal const string StrangerCommandBan = "ban";

    /// <summary>
    ///     Gets a list of button components for actions on this embed.
    /// </summary>
    private IEnumerable<DiscordButtonComponent> ButtonComponents =>
        ModerationWidgetSpec.MemberActions(ID).Select(ToDiscordButton);

    /// <summary>
    ///     The embed color depending on member state.
    /// </summary>
    private DiscordColor EmbedColor => Status switch
    {
        MemberStatus.New => DiscordColor.Blue,
        MemberStatus.Onboarding => DiscordColor.Blue,
        MemberStatus.QuestionnaireSubmitted => DiscordColor.Yellow,
        MemberStatus.FullMember => DiscordColor.Green,
        MemberStatus.LeftVoluntarily => DiscordColor.DarkGray,
        MemberStatus.KickedByModerator => DiscordColor.Orange,
        MemberStatus.KickedExternally => DiscordColor.Orange,
        MemberStatus.AutoKicked => DiscordColor.Gray,
        MemberStatus.BannedByModerator => DiscordColor.Red,
        MemberStatus.BannedByHoneypot => DiscordColor.DarkRed,
        MemberStatus.BannedExternally => DiscordColor.DarkRed,
        MemberStatus.StrangerRoleRemoved => DiscordColor.Blurple,
        // Unknown: fall back to legacy logic
        _ => IsNew ? DiscordColor.Blue :
             HasLeftGuild ? DiscordColor.DarkGray :
             IsBanned ? DiscordColor.Red :
             IsFullMember ? DiscordColor.Green : DiscordColor.None
    };

    internal static DiscordButtonComponent ToDiscordButton(ModerationButton button) =>
        new(
            button.Style switch
            {
                ModerationButtonStyle.Danger => DiscordButtonStyle.Danger,
                ModerationButtonStyle.Success => DiscordButtonStyle.Success,
                _ => DiscordButtonStyle.Secondary
            },
            button.CustomId,
            button.Label,
            !button.Enabled);

    [SuppressMessage("ReSharper", "InconsistentNaming")]
    public string GenerateNewID()
    {
        return $"{GuildId}-{MemberId}";
    }

    public bool HasDefaultID()
    {
        return string.IsNullOrEmpty(ID);
    }

    /// <summary>
    ///     Builds an interaction response.
    /// </summary>
    /// <param name="includeApplicationActions">
    ///     When <see langword="false" />, the clicked panel is not the member's current application message.
    ///     Member actions stay; another application's buttons are not copied onto it.
    /// </param>
    private DiscordWebhookBuilder GetInteractionResponse(DiscordClient client, bool includeApplicationActions)
    {
        DiscordWebhookBuilder builder = new();

        DiscordEmbedBuilder statusEmbed = GetStatusWidget(client);

        builder.AddEmbed(statusEmbed);

        foreach (IReadOnlyList<DiscordButtonComponent> row in GetStatusWidgetButtonRows(Application, includeApplicationActions))
        {
            builder.AddActionRowComponent(row);
        }

        return builder;
    }

    /// <summary>
    ///     True while promote and disable-auto-kick still make sense for this member.
    /// </summary>
    internal bool CanShowApplicationActions => Status switch
    {
        MemberStatus.New or MemberStatus.Onboarding or MemberStatus.QuestionnaireSubmitted => true,
        MemberStatus.Unknown => !HasLeftGuild && !IsFullMember &&
                                !(StrangerRoleRemovedAt.HasValue && StrangerRoleRemovedAt.Value >= JoinedAt) &&
                                !(FullMemberAt.HasValue && FullMemberAt.Value >= JoinedAt),
        _ => false
    };

    /// <summary>
    ///     Button rows for the status panel; the single source for creation, refresh and interaction responses.
    /// </summary>
    internal IReadOnlyList<IReadOnlyList<DiscordButtonComponent>> GetStatusWidgetButtonRows(
        StrangerApplicationEmbed? application, bool includeApplicationActions)
    {
        return ModerationWidgetSpec.StatusPanelRows(
                ID,
                HasLeftGuild,
                includeApplicationActions && CanShowApplicationActions,
                application?.ID,
                application?.QuestionnaireSubmittedAt.HasValue ?? false,
                application?.IsAutoKickEnabled ?? false)
            .Select(row => (IReadOnlyList<DiscordButtonComponent>)row.Select(ToDiscordButton).ToArray())
            .ToArray();
    }

    /// <summary>
    ///     Builds the status widget (Discord message embed).
    /// </summary>
    private DiscordEmbedBuilder GetStatusWidget(DiscordClient client)
    {
        DiscordGuild guild = client.Guilds[GuildId];

        if (guild.Members.TryGetValue(MemberId, out DiscordMember? member))
        {
            Member = member.ToString();
            Mention = member.Mention;
        }

        DiscordEmbedBuilder statusEmbed = new()
        {
            Title = $"Stranger {Member}",
            Description = "Stranger status panel",
            Timestamp = DateTimeOffset.UtcNow,
            Color = EmbedColor,
            Footer = new DiscordEmbedBuilder.EmbedFooter
            {
                IconUrl = client.CurrentUser.AvatarUrl, Text = "Onboarding by Igor"
            }
        };

        statusEmbed.AddField("Member", Mention);
        statusEmbed.AddField("Database ID", ID);
        statusEmbed.AddField("Status", Status.ToString(), true);
        // After the widget is detached the screening result lives on the member. A rejoin clears it.
        if ((Application?.Decision ?? LastOnboardingDecision) is { } decision)
        {
            statusEmbed.AddField("Screening", decision.ToScreeningText());
        }
        statusEmbed.AddField("Created at", Formatter.Timestamp(CreatedAt));
        statusEmbed.AddField("Joined at", Formatter.Timestamp(JoinedAt), true);

        if (StatusChangedAt.HasValue && Status != MemberStatus.Unknown && Status != MemberStatus.New)
        {
            statusEmbed.AddField("Status changed at", Formatter.Timestamp(StatusChangedAt.Value), true);
        }

        if (!string.IsNullOrEmpty(StatusReason))
        {
            statusEmbed.AddField("Reason", StatusReason, true);
        }

        if (Channel is not null)
        {
            statusEmbed.AddField("Newbie channel", Channel.Mention);
        }

        if (PromotedAt.HasValue)
        {
            statusEmbed.AddField("Promoted at", Formatter.Timestamp(PromotedAt.Value));
        }

        if (KickedAt.HasValue)
        {
            statusEmbed.AddField("Kicked at", Formatter.Timestamp(KickedAt.Value));
        }

        if (AutoKickedAt.HasValue)
        {
            statusEmbed.AddField("Auto-Kicked at", Formatter.Timestamp(AutoKickedAt.Value));
        }

        if (BannedAt.HasValue)
        {
            statusEmbed.AddField("Banned at", Formatter.Timestamp(BannedAt.Value));
        }

        if (HasLeftGuild && !RemovedByModeration && LeftAt.HasValue)
        {
            statusEmbed.AddField("Left at", Formatter.Timestamp(LeftAt.Value));
        }

        if (HasLeftGuild && RemovedByModeration && LeftAt.HasValue)
        {
            statusEmbed.AddField("Removed by moderation action at", Formatter.Timestamp(LeftAt!.Value));
        }

        return statusEmbed;
    }

    public override string ToString()
    {
        return string.IsNullOrEmpty(Member) ? ID : Member;
    }
}