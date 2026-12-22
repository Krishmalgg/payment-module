namespace PaymentModule.Domain.Enums;

/// <summary>
/// Whether a refund returns the whole captured amount or only part of it.
/// Derived when the refund is processed and returned to the caller. It is not stored in the database.
/// </summary>
public enum RefundType
{
    FULL,
    PARTIAL
}
