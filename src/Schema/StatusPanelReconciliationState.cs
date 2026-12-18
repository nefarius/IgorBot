using System.Diagnostics.CodeAnalysis;

using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Entities;

namespace IgorBot.Schema;

/// <summary>
///     Durable per-guild cursor for the stranger-status channel scan. The backlog walks history once.
///     Later runs read messages newer than <see cref="HighWaterMessageId"/> and re-check
///     <see cref="WatchMessageIds"/>, which still depend on live membership.
/// </summary>
internal sealed class StatusPanelReconciliationState : IEntity
{
    /// <summary>Guild snowflake ID.</summary>
    public ulong GuildId { get; set; }

    /// <summary>Stranger status channel snowflake ID this cursor belongs to.</summary>
    public ulong ChannelId { get; set; }

    /// <summary>True once every historical message at or before the first scan's newest message has been evaluated.</summary>
    public bool BacklogScanComplete { get; set; }

    /// <summary>
    ///     Exclusive upper bound for the next backward page. Null starts at the newest messages in the channel.
    /// </summary>
    public ulong? BacklogBeforeMessageId { get; set; }

    /// <summary>Newest message ID that has been fully evaluated. Forward scans fetch messages after this ID.</summary>
    public ulong HighWaterMessageId { get; set; }

    /// <summary>
    ///     Panels behind the high-water mark that a later run must evaluate again: member-action buttons that
    ///     stay valid only while the member is still in the guild, and messages that were the live application
    ///     when last scanned so a rejoin cannot leave them behind the cursor.
    /// </summary>
    public List<ulong> WatchMessageIds { get; set; } = [];

    /// <summary>UTC timestamp of the last cursor write.</summary>
    public DateTime LastReconciledAt { get; set; } = DateTime.UtcNow;

    [SuppressMessage("ReSharper", "InconsistentNaming")]
    [BsonId]
    public string ID { get; set; } = null!;

    [SuppressMessage("ReSharper", "InconsistentNaming")]
    public string GenerateNewID() => $"{GuildId}-{ChannelId}";

    public bool HasDefaultID() => string.IsNullOrEmpty(ID);
}
