using PaymentModule.Domain.Common;
using PaymentModule.Domain.Events;

namespace PaymentModule.Domain.Entities;

/// <summary>
/// Represents a payment transaction
/// All database column mappings are in TransactionConfiguration.cs
/// </summary>
public class Transaction : BaseEntity
{
    // Database Identity
    public Guid Id { get; private set; }
    
    // Business Identity
    public string OrderId { get; private set; } = null!;
    /// <summary>The caller's id for the paying customer (see <see cref="CustomerReference"/>).</summary>
    public string CustomerRef { get; private set; } = null!;
    
    // Payment Details — what the ORDER asked for
    public decimal Amount { get; private set; }
    public string Currency { get; internal set; } = "LKR";

    // What the provider actually CHARGED, from its signed notification or its API (reconciliation).
    // Null until the payment completes, or when the provider did not report it. It normally equals
    // Amount/Currency; when it does not, the caller (main server) decides what to do — it is told
    // the charged figures and refunds the payment as a mismatch.
    public decimal? PaidAmount { get; private set; }
    public string? PaidCurrency { get; private set; }

    /// <summary>What the provider charged when known, else what the order asked for.</summary>
    public decimal ChargedAmount => PaidAmount ?? Amount;

    /// <summary>The currency the provider charged in when known, else the order's.</summary>
    public string ChargedCurrency => PaidCurrency ?? Currency;

    /// <summary>True when the provider charged a different amount or currency than the order asked for.</summary>
    public bool ChargeDiffersFromOrder =>
        (PaidAmount is { } paid && decimal.Round(paid, 2) != decimal.Round(Amount, 2)) ||
        (PaidCurrency is { } cur && !string.Equals(cur, Currency, StringComparison.OrdinalIgnoreCase));
    public string Status { get; internal set; } = "PENDING";
    
    // Provider Information
    public string Provider { get; internal set; } = null!;
    public string? ProviderOrderId { get; private set; }
    public string? ApprovalUrl { get; private set; }
    public void AttachOrder(string id, string? url)
    {
        ProviderOrderId = id;
        ApprovalUrl = url;
    }

    public string? ProviderRefId { get; internal set; }
    
    // Customer Snapshot
    public string FullName { get; private set; } = null!;
    public string? Email { get; private set; }
    
    // Timestamps (CreatedAt, UpdatedAt from BaseEntity)
    public DateTime? CompletedAt { get; internal set; }

    public Transaction(
        Guid id,
        string orderId,
        string customerRef,
        decimal amount,
        string currency, // No default - must be provided
        string provider, 
        string fullName, 
        string? email = null)
    {
        Id = id;
        OrderId = orderId;
        CustomerRef = CustomerReference.Normalize(customerRef);
        Amount = amount;
        Currency = currency;
        Provider = provider;
        FullName = fullName;
        Email = email;
        Status = "PENDING";
    }

    /// <summary>
    /// From PENDING, SUSPICIOUS or FAILED. FAILED is allowed on purpose: a payment closed as
    /// failed (e.g. by reconciliation) can still be charged later, and the money must then be
    /// recorded and reported, so the main server can refund or deliver it.
    /// A payment that is already COMPLETED or (partly) REFUNDED is never moved back: a replayed
    /// "completed" notification after a refund must not undo the refund.
    /// </summary>
    /// <param name="paidAmount">What the provider reports it charged; null when it did not say.</param>
    /// <param name="paidCurrency">The currency it charged in; null when it did not say.</param>
    public void MarkAsCompleted(string providerRefId, decimal? paidAmount = null, string? paidCurrency = null)
    {
        if (Status is not ("PENDING" or "SUSPICIOUS" or "FAILED")) return;

        var oldStatus = Status;
        Status = "COMPLETED";
        ProviderRefId = providerRefId;
        if (paidAmount is { } amount) PaidAmount = amount;
        if (!string.IsNullOrWhiteSpace(paidCurrency)) PaidCurrency = paidCurrency.Trim().ToUpperInvariant();

        CompletedAt = DateTime.UtcNow;
        AddDomainEvent(new TransactionStatusChangedEvent(Id, oldStatus, Status, OrderId, ChargedAmount, ChargedCurrency, CustomerRef, Email, FullName, ProviderRefId));
        MarkAsUpdated();
    }

    /// <summary>
    /// Also from SUSPICIOUS: SUSPICIOUS is not final. When the provider's genuine (signed)
    /// answer arrives — webhook or reconciliation — it overrides the suspicion.
    /// </summary>
    public void MarkAsFailed()
    {
        if (Status is "COMPLETED" or "FAILED" or "REFUNDED" or "PARTIALLY_REFUNDED" or "CHARGEBACK") return;

        var oldStatus = Status;
        Status = "FAILED";
        AddDomainEvent(new TransactionStatusChangedEvent(Id, oldStatus, Status, OrderId, ChargedAmount, ChargedCurrency, CustomerRef, Email, FullName, ProviderRefId));
        MarkAsUpdated();
    }

    /// <summary>
    /// Flags a payment we cannot trust yet, e.g. a notification whose signature failed.
    /// Only a PENDING payment can become suspicious:
    ///   • a settled one (COMPLETED, FAILED, REFUNDED...) must not be undone by an unsigned message;
    ///   • an already SUSPICIOUS one raises no second event, so repeated forgeries send one alert.
    /// SUSPICIOUS is not final: MarkAsCompleted / MarkAsFailed / MarkAsRefunded override it
    /// when the provider's genuine answer arrives.
    /// </summary>
    public void MarkAsSuspicious(string reason)
    {
        if (Status != "PENDING") return;

        var oldStatus = Status;
        Status = "SUSPICIOUS";
        AddDomainEvent(new TransactionStatusChangedEvent(Id, oldStatus, Status, OrderId, ChargedAmount, ChargedCurrency, CustomerRef, Email, FullName, ProviderRefId, reason));
        MarkAsUpdated();
    }

    public void MarkAsChargeback()
    {
        if (Status == "CHARGEBACK") return;

        var oldStatus = Status;
        Status = "CHARGEBACK";
        AddDomainEvent(new TransactionStatusChangedEvent(Id, oldStatus, Status, OrderId, ChargedAmount, ChargedCurrency, CustomerRef, Email, FullName, ProviderRefId));
        MarkAsUpdated();
    }

    public void MarkAsPartiallyRefunded()
    {
        if (Status is "PARTIALLY_REFUNDED" or "CHARGEBACK") return;

        var oldStatus = Status;
        Status = "PARTIALLY_REFUNDED";
        AddDomainEvent(new TransactionStatusChangedEvent(Id, oldStatus, Status, OrderId, ChargedAmount, ChargedCurrency, CustomerRef, Email, FullName, ProviderRefId));
        MarkAsUpdated();
    }

    public void MarkAsRefunded()
    {
        if (Status is "REFUNDED" or "CHARGEBACK") return;

        var oldStatus = Status;
        Status = "REFUNDED";
        AddDomainEvent(new TransactionStatusChangedEvent(Id, oldStatus, Status, OrderId, ChargedAmount, ChargedCurrency, CustomerRef, Email, FullName, ProviderRefId));
        MarkAsUpdated();
    }

    // Private constructor for EF Core
    private Transaction() { }
}