using PaymentModule.Domain.Common;

namespace PaymentModule.Domain.Events;

public class TransactionStatusChangedEvent : DomainEvent
{
    public Guid TransactionId { get; }
    public string OldStatus { get; }
    public string NewStatus { get; }
    public string OrderId { get; }
    public decimal Amount { get; }
    public string Currency { get; }
    public string CustomerRef { get; }
    public string? Email { get; }
    public string FullName { get; }
    public string? ProviderRefId { get; }

    /// <summary>Why the payment changed, when there is more to say than the status (e.g. why it is SUSPICIOUS).</summary>
    public string? Reason { get; }

    public TransactionStatusChangedEvent(
        Guid transactionId, 
        string oldStatus, 
        string newStatus, 
        string orderId, 
        decimal amount, 
        string currency,
        string customerRef,
        string? email,
        string fullName,
        string? providerRefId,
        string? reason = null)
    {
        TransactionId = transactionId;
        OldStatus = oldStatus;
        NewStatus = newStatus;
        OrderId = orderId;
        Amount = amount;
        Currency = currency;
        CustomerRef = customerRef;
        Email = email;
        FullName = fullName;
        ProviderRefId = providerRefId;
        Reason = reason;
    }
}
