using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Domain.Common;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;

namespace PaymentModule.Application.Features.Payments.Webhooks;

/// <summary>
/// Applies a payment notification to the Transaction record.
///
/// Knows nothing about any provider: it acts on the domain status alone.
/// </summary>
public class PaymentWebhookHandler : IWebhookEventHandler
{
    /// <summary>customerRef recorded when a payment arrives by webhook without its customer.</summary>
    public const string UnknownCustomerRef = "unknown";

    private readonly IApplicationDbContext _dbContext;
    private readonly ILogger<PaymentWebhookHandler> _logger;

    public WebhookEventType EventType => WebhookEventType.Payment;

    public PaymentWebhookHandler(
        IApplicationDbContext dbContext,
        ILogger<PaymentWebhookHandler> logger)
    {
        _dbContext = dbContext;
        _logger = logger;
    }

    public async Task<object> HandleAsync(WebhookResult result, string provider, CancellationToken ct)
    {
        var transaction = await _dbContext.Transactions
            .FirstOrDefaultAsync(t => t.OrderId == result.OrderId, ct);

        if (transaction is not null && !string.Equals(transaction.Provider, provider, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Payment notification gateway mismatch for order {OrderId}.", result.OrderId);
            return new { status = "error", message = "Provider mismatch" };
        }

        // --- Unverified (signature failed): flag for review, never apply its content ---
        if (!result.SignatureValid)
            return await FlagUnverifiedAsync(transaction, result, provider, ct);

        // --- A completed or refunded payment is never reopened ---
        // (SUSPICIOUS is NOT terminal: this genuine, signed notification overrides it below.
        //  FAILED is not either: a late "completed" means the customer was charged after all.)
        if (transaction?.Status == "CHARGEBACK"
            || (result.Status != PaymentStatus.Chargeback
                && transaction?.Status is ("COMPLETED" or "REFUNDED" or "PARTIALLY_REFUNDED")))
        {
            _logger.LogWarning(
                "Duplicate webhook: Transaction {OrderId} already {Current}. Ignoring status {Status}.",
                result.OrderId, transaction.Status, result.Status);
            return new { status = "success", message = "Payment Already Completed" };
        }

        if (transaction?.Status == "SUSPICIOUS")
        {
            _logger.LogWarning(
                "Genuine {Provider} notification ({Status}) for SUSPICIOUS order {OrderId}: overriding the suspicion.",
                provider, result.Status, result.OrderId);
        }

        // --- Resiliency fallback: the notification beat our own pre-persistence ---
        var isNew = false;
        if (transaction is null)
        {
            _logger.LogInformation(
                "Transaction not found for OrderId {OrderId}. Creating on-the-fly.", result.OrderId);

            // The customer comes back in the gateway's passthrough field (PayHere custom_1).
            // When the provider stripped it, the payment is still recorded, under "unknown".
            var echoedRef = result.Meta.GetValueOrDefault("user_id")?.Trim();
            var customerRef = string.IsNullOrEmpty(echoedRef) || echoedRef.Length > CustomerReference.MaxLength
                ? UnknownCustomerRef
                : echoedRef;

            transaction = new Transaction(
                Guid.NewGuid(),
                result.OrderId,
                customerRef,
                result.Amount ?? 0m,
                result.Currency ?? "LKR",
                provider.ToUpperInvariant(),
                result.Card?.HolderName ?? "Webhook Customer",
                result.Meta.GetValueOrDefault("email"));

            _dbContext.Transactions.Add(transaction);
            isNew = true;
        }

        var previousStatus = transaction.Status;

        switch (result.Status)
        {
            case PaymentStatus.Completed:
                // Record what the provider actually charged. The status event carries these
                // figures, so the main server can compare them with its order and refund a
                // mismatch — deciding that is its job, not ours.
                transaction.MarkAsCompleted(result.ProviderReference ?? string.Empty, result.Amount, result.Currency);
                if (transaction.ChargeDiffersFromOrder)
                {
                    _logger.LogWarning(
                        "Order {OrderId}: {Provider} charged {PaidAmount} {PaidCurrency} but the order is {Amount} {Currency}. " +
                        "Completed with the charged figures; the main server decides (mismatch refund).",
                        result.OrderId, provider, transaction.PaidAmount, transaction.PaidCurrency,
                        transaction.Amount, transaction.Currency);
                }
                break;

            case PaymentStatus.Failed:
            case PaymentStatus.Cancelled:
                transaction.MarkAsFailed();
                break;

            case PaymentStatus.Chargeback:
                transaction.MarkAsChargeback();
                break;

            case PaymentStatus.Refunded:
                transaction.MarkAsRefunded();
                break;

            case PaymentStatus.Pending:
                _logger.LogInformation("Order {OrderId} still pending; awaiting a further notification.",
                    result.OrderId);
                break;

            default:
                _logger.LogWarning(
                    "Unmapped status from {Provider} for order {OrderId} (raw={Raw}). Leaving unchanged.",
                    provider, result.OrderId, result.RawStatus);
                break;
        }

        if (transaction.Status != previousStatus || isNew)
        {
            try
            {
                await _dbContext.SaveChangesAsync(ct);
                _logger.LogInformation("Webhook applied. OrderId={OrderId} Status={Status}",
                    result.OrderId, transaction.Status);
            }
            catch (DbUpdateException)
            {
                // The command handler may have saved the same row concurrently.
                // A provider retry will reconcile if anything was actually missed.
                _logger.LogWarning("Concurrent write for Order {OrderId}; skipping.", result.OrderId);
            }
        }
        else
        {
            _logger.LogInformation("No status change for Order {OrderId}; remains {Status}.",
                result.OrderId, transaction.Status);
        }

        return new { status = "success" };
    }

    /// <summary>
    /// A notification whose signature failed did not come from the provider, so nothing in it
    /// is true. A PENDING payment becomes SUSPICIOUS — its domain event goes through the outbox
    /// and alerts the main server — but the payment is NOT locked: the provider's genuine
    /// notification (or reconciliation) later overrides it with COMPLETED / FAILED.
    /// Anything else is left alone: an unknown order is not created, and a settled payment
    /// (or one already SUSPICIOUS, which would only repeat the alert) does not change.
    /// </summary>
    private async Task<object> FlagUnverifiedAsync(
        Transaction? transaction, WebhookResult result, string provider, CancellationToken ct)
    {
        if (transaction is null)
        {
            _logger.LogError(
                "[SECURITY] Unverified {Provider} webhook for unknown order {OrderId}. Discarded; no record created.",
                provider, result.OrderId);
            return new { status = "error", message = "Signature verification failed" };
        }

        if (transaction.Status != "PENDING")
        {
            _logger.LogError(
                "[SECURITY] Unverified {Provider} webhook for order {OrderId} ignored; payment is already {Status}.",
                provider, result.OrderId, transaction.Status);
            return new { status = "error", message = "Signature verification failed" };
        }

        transaction.MarkAsSuspicious(
            $"A {provider} payment notification for this order failed signature verification, " +
            "so it did not come from the provider. The payment is on hold until the provider confirms it.");
        await _dbContext.SaveChangesAsync(ct);

        _logger.LogError(
            "[SECURITY] Unverified {Provider} webhook for order {OrderId}: payment flagged SUSPICIOUS, main server alerted. " +
            "A genuine notification will still settle it.",
            provider, result.OrderId);
        return new { status = "error", message = "Signature verification failed" };
    }
}
