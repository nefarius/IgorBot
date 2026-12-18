namespace IgorBot.Schema;

/// <summary>
///     What a startup reconciliation pass should do to one database-tracked status panel.
///     Applied under the member's widget gate after a fresh reload.
/// </summary>
internal readonly record struct TrackedWidgetReconciliation(
    MemberStatus? TransitionTo,
    IReadOnlyCollection<MemberStatus>? TransitionFrom,
    string? TransitionReason,
    bool DisableAutoKick,
    bool Redraw,
    bool Detach);

/// <summary>
///     Whether the tracked panel still belonged to this member when the gate was entered.
/// </summary>
internal enum TrackedWidgetReconcileResult
{
    Applied,
    Superseded
}
