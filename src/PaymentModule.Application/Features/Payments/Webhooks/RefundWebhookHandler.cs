using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Refunds;
using PaymentModule.Application.Features.Refunds.Interfaces;
using PaymentModule.Contracts.Events;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;

namespace PaymentModule.Application.Features.Payments.Webhooks;

/// <summary>
/// Settles a refund the gateway confirms later, for any gateway.
///
/// The gateway's adapter turns its notification into a neutral <see cref="WebhookResult"/>
/// (EventType Refund), exactly as for checkout results:
///   ProviderReference  the gateway's refund id (as returned by RefundAsync), and/or
///   Metadata["refund_id"]  our refund id, when the gateway echoes metadata back;
///   Status  Refunded/Completed = refund done, Failed/Cancelled = refund failed, Pending = not yet.
///
/// Only a refund still PROCESSING is changed. It is settled through <see cref="RefundSettlement"/>,
/// the same code the immediate refund answer uses, and the main server is told with a
/// <see cref="RefundStatusChangedEvent"/> saved in the same database transaction (outbox).
/// </summary>
public class RefundWebhookHandler : IWebhookEventHandler
{
    private readonly IApplicationDbContext _db;
    private readonly IRefundStatusNotifier _notifier;
    private readonly ILogger<RefundWebhookHandler> _logger;

    public RefundWebhookHandler(
        IApplicationDbContext db,
        IRefundStatusNotifier notifier,
        ILogger<RefundWebhookHandler> logger)
    {
        _db = db;
        _notifier = notifier;
        _logger = logger;
    }

    public WebhookEventType EventType => WebhookEventType.Refund;

    public async Task<object> HandleAsync(WebhookResult result, string provider, CancellationToken ct)
    {
        // Unverified: nothing in it is true. A refund has no "suspicious" state to flag, so the
        // only safe action is none. The genuine notification (or a retry of the refund) settles it.
        if (!result.SignatureValid)
        {
            _logger.LogError("[SECURITY] Unverified {Provider} refund webhook for order {OrderId} refused. No record changed.",
                provider, result.OrderId);
            return new { status = "error", message = "Signature mismatch" };
        }

        var refund = await FindRefundAsync(result, ct);
        if (refund is null)
        {
            // Acknowledge: a refund made outside this server (e.g. in the gateway's dashboard)
            // has no record here, and rejecting it would only make the gateway retry.
            _logger.LogWarning(
                "{Provider} refund webhook for order {OrderId} (ref {Ref}) matches no refund. Ignored.",
                provider, result.OrderId, result.ProviderReference);
            return new { status = "ignored", message = "Unknown refund" };
        }

        var payment = Guid.TryParse(refund.TransactionId, out var paymentId)
            ? await _db.Transactions.AsNoTracking().FirstOrDefaultAsync(t => t.Id == paymentId, ct)
            : null;

        // A refund can only be confirmed by the gateway that took the payment.
        if (payment is not null && !string.Equals(payment.Provider, provider, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError(
                "[SECURITY] Refund {RefundId} belongs to a {PaymentProvider} payment but a {Provider} webhook tried to settle it.",
                refund.RefundId, payment.Provider, provider);
            return new { status = "error", message = "Provider mismatch" };
        }

        var outcome = result.Status switch
        {
            PaymentStatus.Refunded or PaymentStatus.Completed => RefundStatus.Success,
            PaymentStatus.Failed or PaymentStatus.Cancelled => RefundStatus.Failed,
            _ => null
        };

        if (outcome is null)
        {
            _logger.LogInformation("Refund {RefundId}: {Provider} reports {Status} (raw={Raw}); waiting for the final answer.",
                refund.RefundId, provider, result.Status, result.RawStatus);
            return new { status = "success", message = "Refund not final yet" };
        }

        if (refund.Status != RefundStatus.Processing)
        {
            if (refund.Status == outcome)
            {
                _logger.LogInformation("Refund {RefundId} already {Status}; duplicate webhook acknowledged.",
                    refund.RefundId, refund.Status);
                return new { status = "success", message = "Refund already settled" };
            }

            // E.g. we recorded FAILED and the gateway now says done: money moved that our record
            // does not show. Never flip it silently; a person must look.
            _logger.LogCritical(
                "Refund {RefundId} is {Current} but {Provider} reports {Reported}. Manual investigation required — NOT changing it.",
                refund.RefundId, refund.Status, provider, outcome);
            return new { status = "success", message = "Refund state conflict logged" };
        }

        if (outcome == RefundStatus.Success)
        {
            await RefundSettlement.SucceedAsync(_db, refund, result.ProviderReference,
                settled => NotifyAsync(refund, settled, errorMessage: null, ct), ct);
        }
        else
        {
            var reason = result.ErrorMessage ?? $"{provider} reported the refund as {result.Status}";
            await RefundSettlement.FailAsync(_db, refund, reason,
                settled => NotifyAsync(refund, settled, reason, ct), ct);
        }

        _logger.LogInformation("Refund {RefundId} settled as {Status} by {Provider} webhook.",
            refund.RefundId, refund.Status, provider);

        return new { status = "success" };
    }

    /// <summary>By the gateway's refund id first, then by our own id if the gateway echoed it.</summary>
    private async Task<Refund?> FindRefundAsync(WebhookResult result, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(result.ProviderReference))
        {
            var byProviderRef = await _db.Refunds
                .FirstOrDefaultAsync(r => r.ProviderRefundRef == result.ProviderReference, ct);
            if (byProviderRef is not null) return byProviderRef;
        }

        if (Guid.TryParse(result.Meta.GetValueOrDefault("refund_id"), out var refundId))
        {
            return await _db.Refunds.FirstOrDefaultAsync(r => r.RefundId == refundId, ct);
        }

        return null;
    }

    private Task NotifyAsync(Refund refund, Transaction? payment, string? errorMessage, CancellationToken ct) =>
        _notifier.NotifyAsync(new RefundStatusChangedEvent
        {
            RefundId = refund.RefundId.ToString(),
            OrderId = payment?.OrderId ?? string.Empty,
            TransactionId = payment?.Id ?? Guid.Empty,
            CustomerRef = payment?.CustomerRef ?? string.Empty,
            Status = refund.Status,
            Amount = refund.Amount,
            Currency = refund.Currency,
            ProviderRefundRef = refund.ProviderRefundRef,
            ErrorMessage = errorMessage,
            TransactionStatus = payment?.Status ?? string.Empty,
            OccurredAt = DateTime.UtcNow
        }, ct);
}
