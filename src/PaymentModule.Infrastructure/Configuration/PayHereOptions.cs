namespace PaymentModule.Infrastructure.Configuration;

public class PayHereOptions
{
    public string MerchantId { get; set; } = string.Empty;
    public string MerchantSecret { get; set; } = string.Empty;
    public string AppId { get; set; } = string.Empty;
    public string AppSecret { get; set; } = string.Empty;
    public string CheckoutUrl { get; set; } = string.Empty;
    public string PreapprovalUrl { get; set; } = string.Empty;
    public string PreapprovalAmount { get; set; } = string.Empty;
    public string PreapprovalNotifyUrl { get; set; } = string.Empty;
    public string DefaultCurrency { get; set; } = string.Empty;

    /// <summary>
    /// Currencies PayHere will take for this merchant account (PayHere documents LKR, USD,
    /// GBP, EUR and AUD; list fewer if your account is enabled for fewer).
    /// Empty by default on purpose: the configuration binder appends to an array that already
    /// has items, so a default here could never be narrowed from appsettings. With nothing
    /// configured, every PayHere payment is refused, so a missing setting shows up at once.
    /// </summary>
    public string[] SupportedCurrencies { get; set; } = [];
    public string ReturnUrl { get; set; } = string.Empty;
    public string CancelUrl { get; set; } = string.Empty;
    public string CheckoutNotifyUrl { get; set; } = string.Empty;
    public string InstantPayNotifyUrl { get; set; } = string.Empty;
    public string ChargeUrl { get; set; } = string.Empty;
    public string OAuthTokenUrl { get; set; } = string.Empty;
    public string RefundUrl { get; set; } = string.Empty;

    /// <summary>Payment Retrieval API, used by reconciliation to ask what actually happened.</summary>
    public string SearchUrl { get; set; } = "https://sandbox.payhere.lk/merchant/v1/payment/search";

    /// <summary>
    /// Allows partial refunds, and several refunds against one payment, up to the original amount.
    /// Turn off if the provider rejects them.
    /// </summary>
    public bool SupportsPartialRefunds { get; set; } = true;
}


