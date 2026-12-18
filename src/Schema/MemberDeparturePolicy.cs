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
    ///     A leave event names the Discord join of the member who left. Once a rejoin has stored a
    ///     different Discord join, that event must not change the new stay. Documents that never
    ///     recorded a Discord join keep the previous behavior.
    /// </summary>
    public static bool TargetsCurrentStay(GuildMember member, DateTimeOffset? departedDiscordJoin)
    {
        if (departedDiscordJoin is not DateTimeOffset departed || member.DiscordJoinedAt is not DateTime current)
        {
            return true;
        }

        DateTime currentUtc = DateTime.SpecifyKind(current, DateTimeKind.Utc);
        return Math.Abs((currentUtc - departed.UtcDateTime).TotalSeconds) <= 1;
    }

    public static string ReasonFor(VoluntaryLeavePath path) =>
        path switch
        {
            VoluntaryLeavePath.LegacyUnknown => "legacy_unknown_voluntary_leave",
            VoluntaryLeavePath.LegacyDiscoveredBySync => "legacy_discovered_voluntary_leave",
            _ => "voluntary_leave"
        };
}
