namespace IgorBot.Schema;

internal enum ModerationButtonStyle
{
    Secondary,
    Danger,
    Success
}

/// <summary>
///     App-owned description of one moderation button. Discord component objects are built from this.
/// </summary>
internal readonly record struct ModerationButton(
    ModerationButtonStyle Style,
    string CustomId,
    string Label,
    bool Enabled = true);

/// <summary>
///     Button rows shown on stranger status widgets.
/// </summary>
internal static class ModerationWidgetSpec
{
    public static IReadOnlyList<ModerationButton> MemberActions(string memberId) =>
    [
        new(ModerationButtonStyle.Secondary, $"strangers|{memberId}|{GuildMember.StrangerCommandKick}", "Kick"),
        new(ModerationButtonStyle.Danger, $"strangers|{memberId}|{GuildMember.StrangerCommandBan}", "Ban")
    ];

    public static IReadOnlyList<ModerationButton> ApplicationActions(
        string applicationId,
        bool questionnaireSubmitted,
        bool autoKickEnabled)
    {
        List<ModerationButton> buttons = [];
        if (questionnaireSubmitted)
        {
            buttons.Add(new ModerationButton(
                ModerationButtonStyle.Success,
                $"strangers|{applicationId}|{StrangerApplicationEmbed.StrangerCommandPromote}",
                "Promote"));
        }

        if (autoKickEnabled)
        {
            buttons.Add(new ModerationButton(
                ModerationButtonStyle.Secondary,
                $"strangers|{applicationId}|{StrangerApplicationEmbed.StrangerCommandDisableAutoKick}",
                "Disable auto-kick"));
        }

        return buttons;
    }

    /// <summary>
    ///     Action rows for a status panel. A member who left the guild gets no buttons at all, and application
    ///     actions additionally require an active application.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<ModerationButton>> StatusPanelRows(
        string memberId,
        bool hasLeftGuild,
        bool allowApplicationActions,
        string? applicationId,
        bool questionnaireSubmitted,
        bool autoKickEnabled)
    {
        List<IReadOnlyList<ModerationButton>> rows = [];
        if (hasLeftGuild)
        {
            return rows;
        }

        rows.Add(MemberActions(memberId));
        if (allowApplicationActions && !string.IsNullOrEmpty(applicationId))
        {
            IReadOnlyList<ModerationButton> application =
                ApplicationActions(applicationId, questionnaireSubmitted, autoKickEnabled);
            if (application.Count > 0)
            {
                rows.Add(application);
            }
        }

        return rows;
    }

    public static IReadOnlyList<ModerationButton> DisableAll(IEnumerable<ModerationButton> buttons) =>
        buttons.Select(button => button with { Enabled = false }).ToArray();

    public static IReadOnlyList<ModerationButton> EnableAll(IEnumerable<ModerationButton> buttons) =>
        buttons.Select(button => button with { Enabled = true }).ToArray();
}
