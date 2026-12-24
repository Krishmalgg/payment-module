using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Refunds.Interfaces;
using PaymentModule.Contracts.Events;
using PaymentModule.Contracts.Refunds;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;
using System.Text.Json;

namespace PaymentModule.Application.Features.Refunds.Commands.ProcessRefund;

public class ProcessRefundCommandHandler : IRequestHandler<ProcessRefundCommand, RefundResponse>
{
    private readonly IApplicationDbContext _context;
    private readonly IPaymentGatewayResolver _gateways;
    private readonly ILogger<ProcessRefundCommandHandler> _logger;
    private readonly IRefundStatusNotifier? _notifier;

    public ProcessRefundCommandHandler(
        IApplicationDbContext context,
        IPaymentGatewayResolver gateways,
        ILogger<ProcessRefundCommandHandler> logger, IRefundStatusNotifier? notifier = null)
    {
        _context = context;
        _gateways = gateways;
        _logger = logger;
        _notifier = notifier;
    }

    public async Task<RefundResponse> Handle(ProcessRefundCommand request, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Processing refund for TransactionId: {TransactionId}, RefundId: {RefundId}",
            request.TransactionId, request.RefundId);

        // Validate required fields
        if (string.IsNullOrEmpty(request.RefundId))
        {
            _logger.LogWarning("RefundId is required but was null or empty");
            return RefundFailed(string.Empty, "refund_id is required");
        }

        if (string.IsNullOrEmpty(request.TransactionId))
        {
            _logger.LogWarning("TransactionId is required but was null or empty");
            return RefundFailed(request.RefundId, "transaction_id is required");
        }

        if (string.IsNullOrEmpty(request.CustomerRef))
        {
            _logger.LogWarning("customer_ref is required but was null or empty");
            return RefundFailed(request.RefundId, "customer_ref is required");
        }

        if (!Guid.TryParse(request.RefundId, out var refundGuid))
        {
            _logger.LogWarning("RefundId {RefundId} is not a GUID", request.RefundId);
            return RefundFailed(request.RefundId, "refund_id must be a GUID");
        }

        // Everything up to the reservation runs in one database transaction that holds a row lock
        // on the payment. Without the lock, two refunds for the same payment could both read the
        // same committed total and both pass the balance check.
        await using var reservation = await _context.Database.BeginTransactionAsync(cancellationToken);

        var transaction = await _context.FindTransactionForUpdateAsync(
            Guid.TryParse(request.TransactionId, out var txnId) ? txnId : null,
            request.OrderId,
            cancellationToken);
        if (transaction == null)
        {
            _logger.LogWarning("Transaction not found for TransactionId: {TransactionId}", request.TransactionId);
            return RefundFailed(request.RefundId, "Transaction not found");
        }

        // Ownership validation
        if (!string.Equals(transaction.CustomerRef, request.CustomerRef, StringComparison.Ordinal))
        {
            _logger.LogWarning("Ownership validation failed. Transaction customer: {TransactionCustomer}, request customer: {RequestCustomer}",
                transaction.CustomerRef, request.CustomerRef);
            return RefundFailed(request.RefundId, "Unauthorized: Transaction does not belong to user");
        }

        if (string.IsNullOrEmpty(transaction.ProviderRefId))
        {
            _logger.LogWarning("Transaction {TransactionId} does not have ProviderRefId", request.TransactionId);
            return RefundFailed(request.RefundId, "Transaction does not have a provider reference ID");
        }

        // Route to the gateway that originally processed this transaction, so a refund
        // always goes back to the same provider even after the default changes. The caller
        // cannot choose: money can only be returned by the gateway that took it.
        var gateway = _gateways.Resolve(transaction.Provider);
        var transactionKey = transaction.Id.ToString();

        // 1. Idempotency: the same RefundId is the same request. A retry gets the outcome it already has.
        var existingRefund = await _context.Refunds
            .FirstOrDefaultAsync(r => r.RefundId == refundGuid, cancellationToken);

        if (existingRefund != null && existingRefund.TransactionId != transactionKey)
            return RefundFailed(request.RefundId, "Refund id belongs to another payment.");

        if (existingRefund?.Status == RefundStatus.Success)
        {
            _logger.LogInformation("Returning SUCCESS for existing refund {RefundId} of Transaction: {TransactionId}",
                request.RefundId, request.TransactionId);

            return Result(
                IsSuccess: true,
                RefundId: existingRefund.RefundId.ToString(),
                Status: existingRefund.Status,
                ProviderRefundRef: existingRefund.ProviderRefundRef,
                ErrorMessage: null,
                RefundType: ClassifyRefund(existingRefund.Amount, transaction.ChargedAmount),
                RefundedAmount: existingRefund.Amount
            );
        }

        if (existingRefund?.Status == RefundStatus.Processing)
        {
            _logger.LogWarning("Refund {RefundId} is already in progress", request.RefundId);
            return Result(
                IsSuccess: true,
                RefundId: existingRefund.RefundId.ToString(),
                Status: existingRefund.FailureReason is null && existingRefund.ProviderRefundRef is not null
                    ? RefundStatus.Processing : "VERIFICATION_REQUIRED",
                ProviderRefundRef: existingRefund.ProviderRefundRef,
                ErrorMessage: existingRefund.FailureReason
            );
        }

        if (transaction.Status is not ("COMPLETED" or "PARTIALLY_REFUNDED"))
            return RefundFailed(request.RefundId, "This payment is not eligible for a refund.");

        // 2. How much is still refundable? Refunds that succeeded or are in flight both count.
        var committed = await _context.Refunds
            .Where(r => r.TransactionId == transactionKey
                     && (r.Status == RefundStatus.Success || r.Status == RefundStatus.Processing))
            .SumAsync(r => r.Amount, cancellationToken);

        // Refund what the provider actually charged, which differs from the order amount when the
        // payment was a mismatch (the main server then refunds it in full).
        var remaining = transaction.ChargedAmount - committed;
        if (remaining <= 0)
        {
            return RefundFailed(request.RefundId, "Transaction has already been fully refunded");
        }

        // No amount means "refund what is left" (the full amount when nothing was refunded before).
        var requested = request.Amount ?? remaining;

        if (requested <= 0)
        {
            return RefundFailed(request.RefundId, "amount must be greater than zero");
        }

        if (requested > remaining)
        {
            return RefundFailed(request.RefundId, "amount exceeds the refundable balance of this transaction");
        }

        var refundType = ClassifyRefund(requested, transaction.ChargedAmount);

        if (refundType == RefundType.PARTIAL && !gateway.SupportsPartialRefunds)
        {
            return RefundFailed(request.RefundId, $"{gateway.Provider} does not support partial refunds");
        }

        // 3. Reserve the amount. Save the refund as PROCESSING while the lock is still held, so a
        //    concurrent request sees it in the committed total above.
        var refund = existingRefund ?? new Refund(refundGuid, transactionKey, requested, transaction.ChargedCurrency);
        if (existingRefund != null)
        {
            refund.SetAmount(requested);
        }

        refund.MarkAsProcessing();

        if (existingRefund == null)
        {
            _context.Refunds.Add(refund);
        }

        await _context.SaveChangesAsync(cancellationToken);
        await reservation.CommitAsync(cancellationToken);

        // The reservation above makes repeat submissions safe. Resending an uncertain provider
        // write is a separate operation and may move money a second time.
        var gatewayAmount = refundType == RefundType.FULL ? (decimal?)null : requested;
        PaymentModule.Domain.ValueObjects.RefundResult providerResult;
        try
        {
            providerResult = await gateway.RefundOperationAsync(refund.RefundId,
                transaction.ProviderRefId!, gatewayAmount, transaction.ChargedCurrency,
                request.Reason, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Refund {RefundId} requires provider verification.", request.RefundId);
            providerResult = new(false, "UNKNOWN", null, null, IsOutcomeUnknown: true);
        }

        if (providerResult.IsOutcomeUnknown)
        {
            const string reason = "Verify this refund in the payment provider before sending it again.";
            refund.RequireVerification(reason);
            await _context.SaveChangesAsync(cancellationToken);
            return Result(true, request.RefundId, "VERIFICATION_REQUIRED", ErrorMessage: reason);
        }

        // 5a. Accepted, final answer later: the gateway confirms by webhook (RefundWebhookHandler).
        //     The refund stays PROCESSING, so its amount stays reserved until then.
        if (providerResult is { IsSuccess: true, IsPending: true })
        {
            refund.AwaitProviderConfirmation(providerResult.ProviderRefundId);
            await _context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Refund {RefundId} accepted by {Provider} (ref {ProviderRefundId}); awaiting its confirmation.",
                request.RefundId, gateway.Provider, providerResult.ProviderRefundId);

            return Result(
                IsSuccess: true,
                RefundId: request.RefundId,
                Status: RefundStatus.Processing,
                ProviderRefundRef: providerResult.ProviderRefundId,
                ErrorMessage: null,
                RefundType: refundType,
                RefundedAmount: requested
            );
        }

        // 5b. Success: lock the payment again, so the status is set from the settled total.
        if (providerResult is { IsSuccess: true })
        {
            await RefundSettlement.SucceedAsync(
                _context, refund, providerResult.ProviderRefundId,
                payment => NotifyAsync(refund, payment, error: null, cancellationToken), cancellationToken);

            _logger.LogInformation("Refund successful for RefundId: {RefundId}, ProviderRefundId: {ProviderRefundId}, Type: {RefundType}",
                request.RefundId, providerResult.ProviderRefundId, refundType);

            return Result(
                IsSuccess: true,
                RefundId: request.RefundId,
                Status: RefundStatus.Success,
                ProviderRefundRef: providerResult.ProviderRefundId,
                ErrorMessage: null,
                RefundType: refundType,
                RefundedAmount: requested
            );
        }

        // 5c. Failure: marking the refund FAILED releases its reserved amount.
        var failureReason = providerResult.ErrorMessage ?? "The payment provider declined the refund.";

        var failedEntry = new FailedMessage(
            id: Guid.NewGuid(),
            messageType: "Refund",
            source: "payment.refund.requests",
            communicationType: "RabbitMq",
            payload: JsonSerializer.Serialize(request),
            failureReason: failureReason,
            retryCount: refund.RetryCount
        );

        _context.FailedMessages.Add(failedEntry);
        await RefundSettlement.FailAsync(_context, refund, failureReason,
            payment => NotifyAsync(refund, payment, failureReason, cancellationToken), cancellationToken);

        _logger.LogError("Refund failed and moved to FailedMessages. RefundId: {RefundId}, Reason: {Reason}",
            request.RefundId, failureReason);

        return RefundFailed(request.RefundId, failureReason);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Whole amount returns as FULL; anything less as PARTIAL. Derived here, never stored.
    /// </summary>
    private Task NotifyAsync(Refund refund, Transaction? payment, string? error, CancellationToken ct) =>
        _notifier is null || payment is null
            ? Task.CompletedTask
            : _notifier.NotifyAsync(new RefundStatusChangedEvent
            {
                RefundId = refund.RefundId.ToString(),
                OrderId = payment.OrderId,
                TransactionId = payment.Id,
                CustomerRef = payment.CustomerRef,
                Status = refund.Status,
                Amount = refund.Amount,
                Currency = refund.Currency,
                ProviderRefundRef = refund.ProviderRefundRef,
                ErrorMessage = error,
                TransactionStatus = payment.Status,
                OccurredAt = DateTime.UtcNow
            }, ct);

    private static RefundType ClassifyRefund(decimal refundAmount, decimal transactionAmount) =>
        refundAmount == transactionAmount ? RefundType.FULL : RefundType.PARTIAL;

    private static RefundResponse RefundFailed(string refundId, string message) =>
        Result(
            IsSuccess: false,
            RefundId: refundId,
            Status: RefundStatus.Failed,
            ErrorMessage: message
        );

    /// <summary>Builds the shared wire response. RefundType goes on the wire as "FULL" / "PARTIAL".</summary>
    private static RefundResponse Result(
        bool IsSuccess,
        string RefundId,
        string Status,
        string? ProviderRefundRef = null,
        string? ErrorMessage = null,
        RefundType? RefundType = null,
        decimal? RefundedAmount = null) => new()
    {
        IsSuccess = IsSuccess,
        RefundId = RefundId,
        Status = Status,
        ProviderRefundRef = ProviderRefundRef,
        ErrorMessage = ErrorMessage,
        RefundType = RefundType?.ToString(),
        RefundedAmount = RefundedAmount
    };

}
