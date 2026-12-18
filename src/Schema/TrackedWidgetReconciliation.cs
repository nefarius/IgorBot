namespace IgorBot.Schema;

/// <summary>
///     Result of a panel edit. <see cref="PanelEditResult.Missing"/> is a confirmed disappearance.
///     <see cref="PanelEditResult.Unavailable"/> must be retried and must not retire the application.
/// </summary>
internal enum PanelEditResult
{
    Edited,
    Missing,
    Unavailable
}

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
    Superseded,

    /// <summary>Discord could not be updated. The application link stays so the next run can retry.</summary>
    Unavailable,

    /// <summary>The fresh read no longer asks for a write. Nothing was changed.</summary>
    Deferred
}
