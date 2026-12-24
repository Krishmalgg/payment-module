namespace PaymentModule.Infrastructure.Configuration;

public sealed class PayPalOptions
{
    public string Environment { get; set; } = "Sandbox";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string MerchantId { get; set; } = "";
    public string WebhookId { get; set; } = "";
    public string ReturnUrl { get; set; } = "";
    public string CancelUrl { get; set; } = "";
    public bool VaultEnabled { get; set; }
}
