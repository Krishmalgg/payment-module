using PaymentModule.Contracts.Events;

namespace PaymentModule.Application.Features.Payments.Interfaces;

/// <summary>
/// Port (Interface) for notifying external systems about payment status changes.
/// This abstraction allows the Application layer to remain independent of infrastructure details.
/// </summary>
public interface IPaymentStatusNotifier
{
    /// <summary>
    /// Notifies external systems (e.g., PaperMaker) about a payment status change.
    /// This method adds the notification to the Outbox for reliable delivery.
    /// </summary>
    /// <param name="payload">The payment status data to send</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Task representing the async operation</returns>
    Task NotifyAsync(PaymentStatusChangedEvent payload, CancellationToken cancellationToken = default);

    /// <summary>
    /// Alerts the main server that a payment was flagged SUSPICIOUS, with the reason. Goes through
    /// the same outbox as status changes and is routed to the suspicious-activity destination.
    /// </summary>
    Task NotifySuspiciousAsync(SuspiciousActivityEvent alert, CancellationToken cancellationToken = default);
}
