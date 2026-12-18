namespace IgorBot.Schema;

/// <summary>
///     Timing and reason selection for a member-removed event that races with a kick or ban handler.
/// </summary>
internal static class MemberDeparturePolicy
{
    /// <summary>
    ///     How long to wait for a concurrent terminal-status write before classifying a leave as voluntary.
    /// </summary>
    public static readonly TimeSpan ConcurrentTerminalStatusGrace = TimeSpan.FromMilliseconds(500);

    public static bool ShouldWaitForConcurrentTerminalWrite(GuildMember member) =>
        MemberLifecycleClassifier.IsEligibleForVoluntaryLeave(member);

    /// <summary>
    ///     A leave event names the Discord join of the member who left. Skip it only when a rejoin
    ///     has already stored a later Discord join, so the event cannot change that new stay.
    ///     A leave whose join is later than the stored one is still processed: the bot missed the
    ///     rejoin, and the departure, channel, and panel still need to be recorded. Documents that
    ///     never recorded a Discord join keep the previous behavior.
    /// </summary>
    public static bool TargetsCurrentStay(GuildMember member, DateTimeOffset? departedDiscordJoin)
    {
        if (departedDiscordJoin is not DateTimeOffset departed || departed == default ||
            member.DiscordJoinedAt is not DateTime current)
        {
            return true;
        }

        // BSON stores milliseconds. A wider tolerance can admit a different stay.
        DateTimeOffset stored = new(DateTime.SpecifyKind(current, DateTimeKind.Utc));
        return stored.ToUnixTimeMilliseconds() <= departed.ToUnixTimeMilliseconds();
    }

    // A rejoin clears the old pointer. Never follow the new stay's pointer for deferred cleanup.
    public static bool CanCleanPreviousChannel(GuildMember captured, GuildMember current, DateTimeOffset departedJoin) =>
        captured.JoinedAt < current.JoinedAt &&
        captured.Channel is { } channel && channel.ChannelId != current.Channel?.ChannelId &&
        TargetsCurrentStay(captured, departedJoin);

    public static string ReasonFor(VoluntaryLeavePath path) =>
        path switch
        {
            VoluntaryLeavePath.LegacyUnknown => "legacy_unknown_voluntary_leave",
            VoluntaryLeavePath.LegacyDiscoveredBySync => "legacy_discovered_voluntary_leave",
            _ => "voluntary_leave"
        };
}
