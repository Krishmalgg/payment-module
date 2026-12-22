namespace PaymentModule.Domain.Common;

/// <summary>
/// The caller's own id for a customer ("customerRef"). Opaque to the payment server: any string
/// the calling app can look its customer up by (a GUID, "cust_42", "student-0091"...).
/// </summary>
public static class CustomerReference
{
    /// <summary>Longest customerRef stored. Matches the database columns.</summary>
    public const int MaxLength = 128;

    /// <summary>
    /// Trims <paramref name="value"/> and checks it can be stored.
    /// Throws <see cref="ArgumentException"/> (answered as 400) when it is empty or too long.
    /// </summary>
    public static string Normalize(string? value, string paramName = "customerRef")
    {
        var trimmed = value?.Trim();

        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("customerRef is required.", paramName);

        if (trimmed.Length > MaxLength)
            throw new ArgumentException($"customerRef must be at most {MaxLength} characters.", paramName);

        return trimmed;
    }
}
