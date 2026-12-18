using Coravel.Invocable;
using Coravel.Queuing.Interfaces;

using IgorBot.Services;

namespace IgorBot.Invocables;

/// <summary>
///     Manual run of status panel reconciliation for every configured guild.
/// </summary>
internal sealed class StatusPanelReconciliationInvokable(
    IStatusPanelReconciliationService reconciliation,
    ILogger<StatusPanelReconciliationInvokable> logger) : IInvocable, ICancellableInvocable, ICancellableTask
{
    private CancellationToken _token;

    public CancellationToken CancellationToken
    {
        get => _token;
        set => _token = value;
    }

    public CancellationToken Token
    {
        get => _token;
        set => _token = value;
    }

    public async Task Invoke()
    {
        try
        {
            await reconciliation.ReconcileAllAsync(CancellationToken);
        }
        catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Status panel reconciliation cancelled");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Status panel reconciliation failed");
        }
    }
}
