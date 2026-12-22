namespace PaymentModule.Application.Common.Mappings;

public static class CardNumberMasking
{
    /// <summary>
    /// Returns a card number safe to show: a number the provider already masked is kept as is,
    /// anything else is masked down to its last four digits.
    /// </summary>
    public static string Mask(string? cardNo)
    {
        if (string.IsNullOrEmpty(cardNo)) return string.Empty;

        // The provider already returned a masked number: leave it alone.
        if (cardNo.Contains('*')) return cardNo;

        if (cardNo.Length < 4) return cardNo;

        return new string('*', cardNo.Length - 4) + cardNo[^4..];
    }
}
