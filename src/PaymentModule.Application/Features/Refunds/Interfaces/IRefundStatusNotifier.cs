using PaymentModule.Contracts.Events;

namespace PaymentModule.Application.Features.Refunds.Interfaces;

/// <summary>
/// Tells the caller (main server) that a refund which was PROCESSING reached its final state.
/// Adds the message to the outbox; call it inside the database transaction that changes the refund,
/// so the change and its notification are saved together.
/// </summary>
public interface IRefundStatusNotifier
{
    Task NotifyAsync(RefundStatusChangedEvent refundEvent, CancellationToken cancellationToken = default);
}
