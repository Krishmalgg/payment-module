using PaymentModule.Domain.Common;
using PaymentModule.Domain.Enums;

namespace PaymentModule.Domain.Entities;

/// <summary>
/// Represents a card tokenised by a payment provider for reuse.
/// </summary>
public class StoredCard : BaseEntity
{
    public Guid Id { get; private set; }
    /// <summary>The caller's id for the customer who owns the card (see <see cref="CustomerReference"/>).</summary>
    public string CustomerRef { get; private set; } = null!;
    public string OrderId { get; private set; } = null!;

    /// <summary>
    /// Canonical lowercase key of the gateway that issued <see cref="CustomerToken"/>
    /// ("payhere", "paypal"...). A token only works with the gateway that issued it,
    /// so every charge against this card must go to this provider.
    /// </summary>
    public string Provider { get; private set; } = null!;
    
    // Masked card details for display
    public string? SetupReference { get; private set; }
    public void AttachSetup(string reference) => SetupReference = reference;
    public string? CardHolderName { get; private set; }
    public string? CardNo { get; private set; }
    public string? CardExpiry { get; private set; }
    
    // The secure token used for future payments
    public string? CustomerToken { get; private set; }
    
    public string? CardType { get; private set; }
    
    public string Status { get; private set; } = StoredCardStatus.Pending;

    /// <summary>
    /// The card used when the customer does not pick one. At most one ACTIVE card per user
    /// is the default (enforced by a partial unique index).
    /// </summary>
    public bool IsDefault { get; private set; }

    /// <summary>When the owner deleted the card. Null unless <see cref="Status"/> is DELETED.</summary>
    public DateTime? DeletedAt { get; private set; }

    /// <summary>
    /// Set when the same card was saved again: the id of the newer card that replaced this one.
    /// </summary>
    public Guid? ReplacedByCardId { get; private set; }

    public StoredCard(
        Guid id, 
        string customerRef,
        string orderId,
        string provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
            throw new ArgumentException("A stored card must record the provider that issued it.", nameof(provider));

        Id = id;
        CustomerRef = CustomerReference.Normalize(customerRef);
        OrderId = orderId;
        Provider = provider.Trim().ToLowerInvariant();
        Status = StoredCardStatus.Pending;
    }

    /// <summary>True once the card is tokenised and has not been deleted or replaced.</summary>
    public bool IsActive() => Status == StoredCardStatus.Active;

    /// <summary>True when the card is gone for good: deleted by its owner or replaced by a newer copy.</summary>
    public bool IsRemoved() => Status is StoredCardStatus.Deleted or StoredCardStatus.Duplicate;

    public void Activate(string customerToken, string cardHolderName, string cardNo, string cardExpiry, string cardType)
    {
        if (IsRemoved())
            throw new InvalidOperationException($"Stored card {Id} is {Status} and cannot be activated.");

        CustomerToken = customerToken;
        CardHolderName = cardHolderName;
        CardNo = cardNo;
        CardExpiry = cardExpiry;
        CardType = cardType;
        Status = StoredCardStatus.Active;
        MarkAsUpdated();
    }

    public void MarkAsFailed()
    {
        Status = StoredCardStatus.Failed;
        MarkAsUpdated();
    }

    /// <summary>
    /// Soft delete: the token is wiped so the card can never be charged again, while the
    /// masked number, brand and expiry stay for audit. Safe to call twice.
    /// </summary>
    public void Delete()
    {
        if (Status == StoredCardStatus.Deleted)
            return;

        Status = StoredCardStatus.Deleted;
        CustomerToken = null;
        IsDefault = false;
        DeletedAt = DateTime.UtcNow;
        MarkAsUpdated();
    }

    /// <summary>
    /// The same card was saved again as <paramref name="newCardId"/>. This older copy is retired:
    /// its token is wiped and it points at the card that replaced it.
    /// </summary>
    public void MarkAsDuplicateOf(Guid newCardId)
    {
        if (newCardId == Id)
            throw new ArgumentException("A card cannot replace itself.", nameof(newCardId));

        Status = StoredCardStatus.Duplicate;
        CustomerToken = null;
        IsDefault = false;
        ReplacedByCardId = newCardId;
        MarkAsUpdated();
    }

    public void MakeDefault()
    {
        if (!IsActive())
            throw new InvalidOperationException($"Stored card {Id} is {Status}; only an ACTIVE card can be the default.");

        if (IsDefault)
            return;

        IsDefault = true;
        MarkAsUpdated();
    }

    public void ClearDefault()
    {
        if (!IsDefault)
            return;

        IsDefault = false;
        MarkAsUpdated();
    }

    /// <summary>
    /// True when <paramref name="other"/> is the same physical card saved through the same gateway:
    /// same masked number, expiry and brand. A renewed card (new expiry) is a different card.
    /// Cards with missing details never match, so incomplete data cannot retire a good card.
    /// </summary>
    public bool IsSameCardAs(StoredCard other)
    {
        static bool Same(string? a, string? b) =>
            !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
            && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

        return other.Id != Id
            && other.CustomerRef == CustomerRef
            && string.Equals(other.Provider, Provider, StringComparison.OrdinalIgnoreCase)
            && Same(other.CardNo, CardNo)
            && Same(other.CardExpiry, CardExpiry)
            && Same(other.CardType, CardType);
    }

    // Private constructor for EF Core
    private StoredCard() { }
}
