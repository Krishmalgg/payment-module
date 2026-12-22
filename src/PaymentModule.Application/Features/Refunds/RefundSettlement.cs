using Microsoft.EntityFrameworkCore;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Domain.Entities;

namespace PaymentModule.Application.Features.Refunds;

/// <summary>
/// The one place a refund reaches its final state, whether the gateway answered at once
/// (refund request) or confirmed later (refund webhook). Both paths settle a refund the same
/// way: under a lock on the payment, with the payment's status set from the settled total.
/// </summary>
public static class RefundSettlement
{
    /// <summary>
    /// Marks <paramref name="refund"/> SUCCESS and sets its payment to REFUNDED or
    /// PARTIALLY_REFUNDED. <paramref name="beforeCommit"/> runs inside the same database
    /// transaction (use it to add the outbox notification). Returns the payment.
    /// </summary>
    public static async Task<Transaction?> SucceedAsync(
        IApplicationDbContext db,
        Refund refund,
        string? providerRefundRef,
        Func<Transaction?, Task>? beforeCommit,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var payment = await LockPaymentAsync(db, refund, ct);

        refund.MarkAsSuccess(providerRefundRef);
        await db.SaveChangesAsync(ct);

        if (payment is not null)
        {
            var settled = await db.Refunds
                .Where(r => r.TransactionId == refund.TransactionId && r.Status == RefundStatus.Success)
                .SumAsync(r => r.Amount, ct);

            if (settled >= payment.ChargedAmount)
                payment.MarkAsRefunded();
            else
                payment.MarkAsPartiallyRefunded();

            await db.SaveChangesAsync(ct);
        }

        if (beforeCommit is not null) await beforeCommit(payment);

        await tx.CommitAsync(ct);
        return payment;
    }

    /// <summary>
    /// Marks <paramref name="refund"/> FAILED, which releases its reserved amount. The payment's
    /// status does not change. <paramref name="beforeCommit"/> runs inside the same transaction.
    /// </summary>
    public static async Task<Transaction?> FailAsync(
        IApplicationDbContext db,
        Refund refund,
        string reason,
        Func<Transaction?, Task>? beforeCommit,
        CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var payment = await LockPaymentAsync(db, refund, ct);

        refund.MarkAsFailed(reason);
        await db.SaveChangesAsync(ct);

        if (beforeCommit is not null) await beforeCommit(payment);

        await tx.CommitAsync(ct);
        return payment;
    }

    private static Task<Transaction?> LockPaymentAsync(IApplicationDbContext db, Refund refund, CancellationToken ct) =>
        Guid.TryParse(refund.TransactionId, out var paymentId)
            ? db.FindTransactionForUpdateAsync(paymentId, null, ct)
            : Task.FromResult<Transaction?>(null);
}
