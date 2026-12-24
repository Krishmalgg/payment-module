namespace PaymentModule.Infrastructure.Gateways.Adapters;

// Only verified event references are retained. Re-read financial data from PayPal.
public sealed class PayPalReceipt
{
    public string Id { get; set; } = null!;
    public string Kind { get; set; } = null!;
    public string ResourceId { get; set; } = null!;
    public string? OrderId { get; set; }
    public DateTime? NextAttempt { get; set; } = DateTime.UtcNow;
    public int Attempts { get; set; }
}
