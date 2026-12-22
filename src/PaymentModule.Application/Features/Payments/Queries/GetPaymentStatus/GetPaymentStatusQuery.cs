using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Payments.Webhooks;
using PaymentModule.Contracts.Payments;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Exceptions;
using PaymentModule.Domain.Ports;

namespace PaymentModule.Application.Features.Payments.Queries.GetPaymentStatus;

/// <summary>
/// Where a payment stands now, for the customer who owns it. Null when the order does not exist
/// or belongs to another customer (the caller answers 404 either way).
///
/// A payment still PENDING (or SUSPICIOUS) is checked with its gateway first, and a final answer
/// is applied through the same handler a webhook uses. So a lost webhook is repaired the moment
/// someone asks, and the usual status event still goes out through the outbox. This works the
/// same for every gateway: it only uses <see cref="IPaymentGateway.GetTransactionStatus"/>.
/// </summary>
public record GetPaymentStatusQuery(string OrderId, string CustomerRef) : IRequest<PaymentStatusDto?>;

public class GetPaymentStatusQueryHandler : IRequestHandler<GetPaymentStatusQuery, PaymentStatusDto?>
{
    private readonly IApplicationDbContext _db;
    private readonly IPaymentGatewayResolver _gateways;
    private readonly IWebhookEventHandler _paymentHandler;
    private readonly ProviderCheckThrottle _throttle;
    private readonly ILogger<GetPaymentStatusQueryHandler> _logger;

    public GetPaymentStatusQueryHandler(
        IApplicationDbContext db,
        IPaymentGatewayResolver gateways,
        IEnumerable<IWebhookEventHandler> handlers,
        ProviderCheckThrottle throttle,
        ILogger<GetPaymentStatusQueryHandler> logger)
    {
        _db = db;
        _gateways = gateways;
        _throttle = throttle;
        _logger = logger;

        // Same handler as webhooks and reconciliation: one code path for settling a payment.
        _paymentHandler = handlers.FirstOrDefault(h => h.EventType == WebhookEventType.Payment)
            ?? throw new InvalidOperationException("No IWebhookEventHandler registered for Payment.");
    }

    public async Task<PaymentStatusDto?> Handle(GetPaymentStatusQuery request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.OrderId) || string.IsNullOrWhiteSpace(request.CustomerRef))
            return null;

        var transaction = await _db.Transactions
            .FirstOrDefaultAsync(t => t.OrderId == request.OrderId, ct);

        // Another customer's order is "not found", so order ids cannot be probed.
        if (transaction is null || !string.Equals(transaction.CustomerRef, request.CustomerRef.Trim(), StringComparison.Ordinal))
            return null;

        var checkedWithProvider = false;
        if (transaction.Status is "PENDING" or "SUSPICIOUS" && _throttle.TryEnter(transaction.OrderId))
        {
            checkedWithProvider = await CheckWithProviderAsync(transaction, ct);
        }

        var refundKey = transaction.Id.ToString();   // Refund.TransactionId holds the payment id as text
        var refunded = await _db.Refunds
            .Where(r => r.TransactionId == refundKey && r.Status == RefundStatus.Success)
            .SumAsync(r => (decimal?)r.Amount, ct) ?? 0m;

        return new PaymentStatusDto
        {
            TransactionId = transaction.Id,
            OrderId = transaction.OrderId,
            CustomerRef = transaction.CustomerRef,
            Provider = transaction.Provider.ToLowerInvariant(),
            Status = transaction.Status,
            Amount = transaction.Amount,
            Currency = transaction.Currency,
            PaidAmount = transaction.PaidAmount,
            PaidCurrency = transaction.PaidCurrency,
            RefundedAmount = refunded,
            ProviderReference = transaction.ProviderRefId,
            CheckedWithProvider = checkedWithProvider,
            CreatedAt = transaction.CreatedAt,
            UpdatedAt = transaction.UpdatedAt,
            CompletedAt = transaction.CompletedAt
        };
    }

    /// <summary>
    /// Asks the gateway and applies a final answer. Never closes a payment because of its age or
    /// because the gateway has no record: that is reconciliation's job, with its own time limits.
    /// Returns whether the gateway answered.
    /// </summary>
    private async Task<bool> CheckWithProviderAsync(Transaction transaction, CancellationToken ct)
    {
        IPaymentGateway gateway;
        try
        {
            gateway = _gateways.Resolve(transaction.Provider);
        }
        catch (UnknownProviderException ex)
        {
            _logger.LogError(ex, "Status check: order {OrderId} uses unregistered provider {Provider}.",
                transaction.OrderId, transaction.Provider);
            return false;
        }

        var result = await gateway.GetTransactionStatus(transaction.OrderId, ct);

        if (result.ErrorMessage is not null)
        {
            _logger.LogWarning("Status check: {Provider} query failed for {OrderId}: {Error}",
                gateway.Provider, transaction.OrderId, result.ErrorMessage);
            return false;
        }

        if (result.IsTerminal)
        {
            _logger.LogInformation("Status check: {Provider} reports {Status} for {OrderId}. Applying.",
                gateway.Provider, result.Status, transaction.OrderId);
            await _paymentHandler.HandleAsync(result.ToWebhookResult(), gateway.Provider, ct);
        }

        return true;
    }
}
