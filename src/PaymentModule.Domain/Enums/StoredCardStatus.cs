namespace PaymentModule.Domain.Enums;

/// <summary>
/// Values of <c>StoredCard.Status</c>. Stored as strings in the database.
/// Only <see cref="Active"/> cards are listed to clients or can be charged.
/// </summary>
public static class StoredCardStatus
{
    /// <summary>Card setup started; the provider's notification has not arrived yet.</summary>
    public const string Pending = "PENDING";

    /// <summary>Tokenised and usable.</summary>
    public const string Active = "ACTIVE";

    /// <summary>The provider reported the setup failed (or its notification failed verification).</summary>
    public const string Failed = "FAILED";

    /// <summary>Removed by its owner. Token wiped; row kept for audit.</summary>
    public const string Deleted = "DELETED";

    /// <summary>The same card was saved again; this older row was replaced. Token wiped; row kept for audit.</summary>
    public const string Duplicate = "DUPLICATE";
}
