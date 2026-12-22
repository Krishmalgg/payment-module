using PaymentModule.Contracts.Common;

namespace PaymentModule.Application.Features.Payments.Common;

/// <summary>
/// Server-side reading of the shared <see cref="UserData"/> contract. The contract is a plain
/// data shape; everything that interprets it (deprecated fields, name splitting) lives here,
/// so the rules stay in the payment server and never ship to callers.
/// </summary>
public static class UserDataExtensions
{
#pragma warning disable CS0618 // Reading the deprecated fields is the point of this class.

    /// <summary>The customer reference (customerRef). The old userId name is not accepted.</summary>
    public static string? ResolveCustomerRef(this UserData user) =>
        string.IsNullOrWhiteSpace(user.CustomerRef) ? null : user.CustomerRef.Trim();

    /// <summary>True when the caller sent a raw card token, which is refused.</summary>
    public static bool HasRawToken(this UserData user) =>
        !string.IsNullOrWhiteSpace(user.PaymentMethodToken) || !string.IsNullOrWhiteSpace(user.CustomerToken);

    /// <summary>
    /// Resolves first/last name. Uses the explicit fields when given; otherwise falls back
    /// to splitting FullName on the LAST space, so "Mary Jane Watson" yields
    /// ("Mary Jane", "Watson").
    /// </summary>
    public static (string First, string Last) ResolveName(this UserData user)
    {
        if (!string.IsNullOrWhiteSpace(user.FirstName) || !string.IsNullOrWhiteSpace(user.LastName))
            return (user.FirstName?.Trim() ?? string.Empty, user.LastName?.Trim() ?? string.Empty);

        var full = user.FullName?.Trim();
        if (string.IsNullOrWhiteSpace(full)) return (string.Empty, string.Empty);

        var idx = full.LastIndexOf(' ');
        return idx < 0
            ? (full, string.Empty)
            : (full[..idx].Trim(), full[(idx + 1)..].Trim());
    }

    /// <summary>Display name for the Transaction record, from whichever fields were supplied.</summary>
    public static string ResolveDisplayName(this UserData user)
    {
        if (!string.IsNullOrWhiteSpace(user.FullName)) return user.FullName.Trim();
        var (first, last) = user.ResolveName();
        return $"{first} {last}".Trim();
    }

    /// <summary>Billing address, merging the deprecated flat fields when Billing is absent.</summary>
    public static BillingAddress ResolveBilling(this UserData user) => user.Billing ?? new BillingAddress
    {
        Line1 = user.Address,
        City = user.City,
        Country = user.Country
    };

#pragma warning restore CS0618
}
