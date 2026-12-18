using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.Exceptions;

using IgorBot.Schema;
using IgorBot.Util;

namespace IgorBot.Services;

internal enum PanelFetchKind
{
    Found,
    Missing,
    Unavailable
}

internal readonly record struct PanelFetch(PanelFetchKind Kind, StatusPanelView? Panel)
{
    public static PanelFetch Found(StatusPanelView panel) => new(PanelFetchKind.Found, panel);

    public static PanelFetch Missing { get; } = new(PanelFetchKind.Missing, null);

    public static PanelFetch Unavailable { get; } = new(PanelFetchKind.Unavailable, null);
}

/// <summary>One page of status-channel history, or why the page could not be read.</summary>
internal readonly record struct PanelPage(bool ChannelMissing, bool Unavailable, IReadOnlyList<StatusPanelView> Messages)
{
    public static PanelPage Ok(IReadOnlyList<StatusPanelView> messages) => new(false, false, messages);

    public static PanelPage MissingChannel { get; } = new(true, false, []);

    public static PanelPage Failed { get; } = new(false, true, []);
}

/// <summary>
///     Discord reads and edits used by status panel reconciliation. Isolated so the scan can run against a fake.
/// </summary>
internal interface IStatusPanelReconciliationClient
{
    bool IsGuildAvailable(ulong guildId);

    Task<IReadOnlyDictionary<ulong, LiveMember>> GetRosterAsync(ulong guildId, CancellationToken ct);

    /// <summary>
    ///     Reads a member who was missing from the roster.
    ///     <paramref name="checkBan"/> is set only when a ban would change the recorded departure.
    /// </summary>
    Task<LiveMember> ConfirmAbsentMemberAsync(
        ulong guildId, ulong memberId, CancellationToken ct, bool checkBan = false);

    /// <summary>Live guild read that ignores the roster snapshot from the start of the run.</summary>
    Task<LiveMember> ProbeMemberAsync(
        ulong guildId, ulong memberId, CancellationToken ct, bool checkBan = false);

    Task<PanelFetch> GetPanelAsync(ulong guildId, ulong channelId, ulong messageId, CancellationToken ct);

    Task<PanelPage> GetLatestPanelsAsync(ulong guildId, ulong channelId, int limit, CancellationToken ct);

    Task<PanelPage> GetPanelsBeforeAsync(ulong guildId, ulong channelId, ulong beforeId, int limit, CancellationToken ct);

    Task<PanelPage> GetPanelsAfterAsync(ulong guildId, ulong channelId, ulong afterId, int limit, CancellationToken ct);

    Task<PanelEditResult> EditTrackedAsync(GuildMember member, bool includeApplicationActions, CancellationToken ct);

    Task<PanelEditResult> EditPreservingEmbedsAsync(
        ulong guildId,
        ulong channelId,
        ulong messageId,
        IReadOnlyList<IReadOnlyList<ModerationButton>> buttons,
        CancellationToken ct);
}

internal sealed class DiscordStatusPanelReconciliationClient(DiscordClient discord) : IStatusPanelReconciliationClient
{
    private static readonly TimeSpan Throttle = TimeSpan.FromSeconds(1.2);

    private readonly SemaphoreSlim _throttle = new(1, 1);

    private readonly object _messageGate = new();

    private (ulong ChannelId, ulong MessageId, DiscordMessage Message)? _fetchedMessage;

    public bool IsGuildAvailable(ulong guildId) => discord.Guilds.ContainsKey(guildId);

    public async Task<IReadOnlyDictionary<ulong, LiveMember>> GetRosterAsync(ulong guildId, CancellationToken ct)
    {
        await WaitAsync(ct);
        List<DiscordMember> members = await discord.Guilds[guildId].GetAllMembersAsync(ct).MaterializeAsync(ct);
        Dictionary<ulong, LiveMember> roster = new(members.Count);
        foreach (DiscordMember member in members)
        {
            roster[member.Id] = LiveMember.InGuild(member.JoinedAt, member.Roles.Select(role => role.Id).ToArray());
        }

        return roster;
    }

    public Task<LiveMember> ConfirmAbsentMemberAsync(
        ulong guildId, ulong memberId, CancellationToken ct, bool checkBan = false) =>
        ReadMemberAsync(discord.Guilds[guildId], memberId, checkBan, ct);

    public Task<LiveMember> ProbeMemberAsync(
        ulong guildId, ulong memberId, CancellationToken ct, bool checkBan = false) =>
        discord.Guilds.TryGetValue(guildId, out DiscordGuild? guild)
            ? ReadMemberAsync(guild, memberId, checkBan, ct)
            : Task.FromResult(LiveMember.Unknown);

    private async Task<LiveMember> ReadMemberAsync(
        DiscordGuild guild, ulong memberId, bool checkBan, CancellationToken ct)
    {
        await WaitAsync(ct);
        try
        {
            DiscordMember member = await guild.GetMemberAsync(memberId, true);
            return LiveMember.InGuild(member.JoinedAt, member.Roles.Select(role => role.Id).ToArray());
        }
        catch (NotFoundException)
        {
            if (!checkBan)
            {
                return LiveMember.NotInGuild();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LiveMember.Unknown;
        }

        await WaitAsync(ct);
        try
        {
            await guild.GetBanAsync(memberId);
            return LiveMember.NotInGuild(banned: true);
        }
        catch (NotFoundException)
        {
            return LiveMember.NotInGuild();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LiveMember.Unknown;
        }
    }

    public async Task<PanelFetch> GetPanelAsync(ulong guildId, ulong channelId, ulong messageId, CancellationToken ct)
    {
        if (!discord.Guilds.TryGetValue(guildId, out DiscordGuild? guild))
        {
            return PanelFetch.Unavailable;
        }

        DiscordChannel? channel = await ResolveChannelAsync(guild, channelId, ct);
        if (channel is null)
        {
            return PanelFetch.Missing;
        }

        try
        {
            await WaitAsync(ct);
            DiscordMessage message = await channel.GetMessageAsync(messageId);
            RememberMessage(channelId, messageId, message);
            return PanelFetch.Found(Map(message));
        }
        catch (NotFoundException)
        {
            return PanelFetch.Missing;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return PanelFetch.Unavailable;
        }
    }

    public Task<PanelPage> GetLatestPanelsAsync(ulong guildId, ulong channelId, int limit, CancellationToken ct) =>
        ReadPageAsync(guildId, channelId, ct, channel => channel.GetMessagesAsync(limit, ct));

    public Task<PanelPage> GetPanelsBeforeAsync(
        ulong guildId, ulong channelId, ulong beforeId, int limit, CancellationToken ct) =>
        ReadPageAsync(guildId, channelId, ct, channel => channel.GetMessagesBeforeAsync(beforeId, limit, ct));

    public Task<PanelPage> GetPanelsAfterAsync(
        ulong guildId, ulong channelId, ulong afterId, int limit, CancellationToken ct) =>
        ReadPageAsync(guildId, channelId, ct, channel => channel.GetMessagesAfterAsync(afterId, limit, ct));

    public async Task<PanelEditResult> EditTrackedAsync(
        GuildMember member, bool includeApplicationActions, CancellationToken ct)
    {
        if (member.Application is null)
        {
            return PanelEditResult.Missing;
        }

        if (!discord.Guilds.TryGetValue(member.GuildId, out DiscordGuild? guild))
        {
            return PanelEditResult.Unavailable;
        }

        DiscordChannel? channel = await ResolveChannelAsync(guild, member.Application.ChannelId, ct);
        if (channel is null)
        {
            return PanelEditResult.Missing;
        }

        try
        {
            DiscordMessage? message = TakeMessage(member.Application.ChannelId, member.Application.MessageId);
            if (message is null)
            {
                await WaitAsync(ct);
                message = await channel.GetMessageAsync(member.Application.MessageId);
            }

            await WaitAsync(ct);
            await message.ModifyAsync(member.BuildApplicationWidgetMessage(discord, includeApplicationActions));
            return PanelEditResult.Edited;
        }
        catch (NotFoundException)
        {
            return PanelEditResult.Missing;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return PanelEditResult.Unavailable;
        }
    }

    public async Task<PanelEditResult> EditPreservingEmbedsAsync(
        ulong guildId,
        ulong channelId,
        ulong messageId,
        IReadOnlyList<IReadOnlyList<ModerationButton>> buttons,
        CancellationToken ct)
    {
        if (!discord.Guilds.TryGetValue(guildId, out DiscordGuild? guild))
        {
            return PanelEditResult.Unavailable;
        }

        DiscordChannel? channel = await ResolveChannelAsync(guild, channelId, ct);
        if (channel is null)
        {
            return PanelEditResult.Missing;
        }

        DiscordMessage message;
        try
        {
            await WaitAsync(ct);
            message = await channel.GetMessageAsync(messageId);
        }
        catch (NotFoundException)
        {
            return PanelEditResult.Missing;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return PanelEditResult.Unavailable;
        }

        DiscordMessageBuilder builder = new();
        if (!string.IsNullOrEmpty(message.Content))
        {
            builder.WithContent(message.Content);
        }

        foreach (DiscordEmbed embed in message.Embeds)
        {
            builder.AddEmbed(embed);
        }

        foreach (IReadOnlyList<ModerationButton> row in buttons)
        {
            builder.AddActionRowComponent(row.Select(GuildMember.ToDiscordButton));
        }

        try
        {
            await WaitAsync(ct);
            await message.ModifyAsync(builder);
            return PanelEditResult.Edited;
        }
        catch (NotFoundException)
        {
            return PanelEditResult.Missing;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return PanelEditResult.Unavailable;
        }
    }

    private async Task<PanelPage> ReadPageAsync(
        ulong guildId,
        ulong channelId,
        CancellationToken ct,
        Func<DiscordChannel, IAsyncEnumerable<DiscordMessage>> read)
    {
        if (!discord.Guilds.TryGetValue(guildId, out DiscordGuild? guild))
        {
            return PanelPage.Failed;
        }

        DiscordChannel? channel = await ResolveChannelAsync(guild, channelId, ct);
        if (channel is null)
        {
            return PanelPage.MissingChannel;
        }

        try
        {
            await WaitAsync(ct);
            List<DiscordMessage> messages = await read(channel).MaterializeAsync(ct);
            return PanelPage.Ok(messages.Select(Map).ToArray());
        }
        catch (NotFoundException)
        {
            return PanelPage.MissingChannel;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return PanelPage.Failed;
        }
    }

    private async Task<DiscordChannel?> ResolveChannelAsync(DiscordGuild guild, ulong channelId, CancellationToken ct)
    {
        DiscordChannel? channel = guild.FindChannel(channelId);
        if (channel is not null)
        {
            return channel;
        }

        try
        {
            await WaitAsync(ct);
            return await guild.GetChannelAsync(channelId);
        }
        catch (NotFoundException)
        {
            return null;
        }
    }

    private StatusPanelView Map(DiscordMessage message)
    {
        string? databaseId = null;
        string? status = null;
        foreach (DiscordEmbed embed in message.Embeds)
        {
            foreach (DiscordEmbedField field in embed.Fields ?? [])
            {
                if (string.Equals(field.Name, "Database ID", StringComparison.Ordinal))
                {
                    databaseId = field.Value;
                }
                else if (string.Equals(field.Name, "Status", StringComparison.Ordinal))
                {
                    status = field.Value;
                }
            }
        }

        List<IReadOnlyList<StatusPanelButtonView>> rows = [];
        foreach (DiscordActionRowComponent row in message.ComponentActionRows ?? [])
        {
            List<StatusPanelButtonView> buttons = [];
            foreach (DiscordComponent component in row.Components)
            {
                if (component is DiscordButtonComponent button && !string.IsNullOrEmpty(button.CustomId))
                {
                    buttons.Add(new StatusPanelButtonView(button.CustomId, button.Label ?? "", button.Disabled));
                }
            }

            if (buttons.Count > 0)
            {
                rows.Add(buttons);
            }
        }

        bool authoredByBot = discord.CurrentUser is not null && message.Author?.Id == discord.CurrentUser.Id;
        return new StatusPanelView(message.Id, authoredByBot, message.Timestamp, databaseId, status, rows);
    }

    private void RememberMessage(ulong channelId, ulong messageId, DiscordMessage message)
    {
        lock (_messageGate)
        {
            _fetchedMessage = (channelId, messageId, message);
        }
    }

    private DiscordMessage? TakeMessage(ulong channelId, ulong messageId)
    {
        lock (_messageGate)
        {
            if (_fetchedMessage is not { } fetched ||
                fetched.ChannelId != channelId ||
                fetched.MessageId != messageId)
            {
                return null;
            }

            _fetchedMessage = null;
            return fetched.Message;
        }
    }

    private async Task WaitAsync(CancellationToken ct)
    {
        await _throttle.WaitAsync(ct);
        try
        {
            await Task.Delay(Throttle, ct);
        }
        finally
        {
            _throttle.Release();
        }
    }
}
