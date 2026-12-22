using MediatR;
using Microsoft.Extensions.Logging;
using PaymentModule.Application.Features.Payments.Interfaces;
using PaymentModule.Contracts.Events;
using PaymentModule.Domain.Events;

namespace PaymentModule.Application.Features.Payments.Events;

public class TransactionStatusChangedEventHandler : INotificationHandler<TransactionStatusChangedEvent>
{
    private readonly IPaymentStatusNotifier _paymentStatusNotifier;
    private readonly ILogger<TransactionStatusChangedEventHandler> _logger;

    public TransactionStatusChangedEventHandler(
        IPaymentStatusNotifier paymentStatusNotifier, 
        ILogger<TransactionStatusChangedEventHandler> logger)
    {
        _paymentStatusNotifier = paymentStatusNotifier;
        _logger = logger;
    }

    public async Task Handle(TransactionStatusChangedEvent notification, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Domain Event: Transaction {TransactionId} changed status from {OldStatus} to {NewStatus}", 
            notification.TransactionId, notification.OldStatus, notification.NewStatus);

        // Tell the main server about a payment's outcome: changes out of PENDING, and out of
        // SUSPICIOUS — a suspicion (e.g. a forged webhook) is overridden when the provider's
        // genuine answer arrives, and the main server must hear that answer too.
        // PENDING → SUSPICIOUS itself goes out as well; the notifier routes it to the
        // suspicious-activity destination (the alert).
        // FAILED → COMPLETED goes out too: a late payment on an order already reported as failed.
        // The customer was charged, so the main server must hear it (and refund or deliver).
        var latePayment = notification.OldStatus == "FAILED" && notification.NewStatus == "COMPLETED";
        if (notification.OldStatus is not ("PENDING" or "SUSPICIOUS")
            && !latePayment && notification.NewStatus != "CHARGEBACK")
        {
            return;
        }

        if (latePayment)
        {
            _logger.LogWarning(
                "Late payment: order {OrderId} was FAILED and is now COMPLETED. Notifying the main server.",
                notification.OrderId);
        }

        // Skip webhook for REFUNDED status - refund results are returned synchronously
        if (notification.NewStatus == "REFUNDED")
        {
            _logger.LogInformation("Skipping webhook for REFUNDED status - refund handled synchronously");
            return;
        }

        if (notification.NewStatus == "SUSPICIOUS")
        {
            // The alert: same outbox, routed to the suspicious-activity destination, with the reason.
            await _paymentStatusNotifier.NotifySuspiciousAsync(new SuspiciousActivityEvent
            {
                TransactionId = notification.TransactionId.ToString(),
                OrderId = notification.OrderId,
                Amount = notification.Amount,
                Currency = notification.Currency,
                CustomerRef = notification.CustomerRef,
                UserEmail = notification.Email ?? string.Empty,
                FullName = notification.FullName,
                Status = notification.NewStatus,
                Reason = notification.Reason ?? "Flagged as suspicious",
                OccurredAt = DateTime.UtcNow
            }, cancellationToken);
            return;
        }

        // Use the centralized notifier feature
        // This internally handles serialization and adding to the outbox with the correct type "PaymentStatus"
        await _paymentStatusNotifier.NotifyAsync(new PaymentStatusChangedEvent
        {
            TransactionId = notification.TransactionId,
            OrderId = notification.OrderId,
            Amount = notification.Amount,
            Currency = notification.Currency,
            CustomerRef = notification.CustomerRef,
            UserEmail = notification.Email ?? string.Empty,
            FullName = notification.FullName,
            Status = notification.NewStatus,
            ProviderReference = notification.ProviderRefId,
            OccurredAt = DateTime.UtcNow
        }, cancellationToken);

        _logger.LogInformation("✅ Redirected TransactionStatusChanged domain event to IPaymentStatusNotifier for {OrderId}", notification.OrderId);
    }
}
