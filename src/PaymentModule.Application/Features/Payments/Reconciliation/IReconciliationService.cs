namespace PaymentModule.Application.Features.Payments.Reconciliation;

/// <summary>
/// Finds payments stuck in PENDING and asks the provider what actually happened.
///
/// Exists because notifications are not reliable: a dead tunnel, a restart, or a
/// provider outage loses them permanently, and the payment then sits PENDING forever
/// while the customer's money is gone. This is the mechanism that closes that gap.
/// </summary>
public interface IReconciliationService
{
    Task<ReconciliationSummary> ReconcileAsync(CancellationToken ct);
}

/// <summary>Outcome of one reconciliation sweep, for logging and metrics.</summary>
public record ReconciliationSummary(
    int Examined,
    int Settled,
    int StillPending,
    int Abandoned,
    int QueryFailed,
    int NeedsAttention
)
{
    public static readonly ReconciliationSummary Empty = new(0, 0, 0, 0, 0, 0);

    public bool DidAnything => Settled > 0 || Abandoned > 0 || NeedsAttention > 0;

    public override string ToString() =>
        $"examined={Examined} settled={Settled} stillPending={StillPending} " +
        $"abandoned={Abandoned} queryFailed={QueryFailed} needsAttention={NeedsAttention}";
}
