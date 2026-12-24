namespace PaymentModule.Application.Common.Configuration;

/// <summary>
/// Binds the "PaymentGateway" configuration section.
///
/// Lives in the Application layer because it expresses business policy (which provider
/// a request gets when it names none), not an infrastructure detail.
///
/// Accepted currencies used to live here as one list for every gateway. They now belong
/// to each adapter (<see cref="PaymentModule.Domain.Ports.IPaymentGateway.SupportedCurrencies"/>),
/// because gateways differ and a payment must be checked against the one that takes it.
/// </summary>
public class PaymentGatewayOptions
{
    /// <summary>Provider key used when a request does not name one. Must match an adapter's Provider.</summary>
    public string Provider { get; set; } = "mock";

    /// <summary>Providers available for new payments and card setups. Null preserves existing routing.</summary>
    public string[]? EnabledProviders { get; set; }
}
