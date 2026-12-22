using PaymentModule.Contracts.Common;
using PaymentModule.Application.Features.Payments.Commands.CreatePaymentIntent;
using PaymentModule.Domain.Ports;
using PaymentModule.Domain.ValueObjects;
using Xunit;

namespace PaymentModule.SecurityTests;

/// <summary>
/// Currency rules are split in two:
///   - the validator checks only the FORMAT (three letters), for every request;
///   - whether a currency is ACCEPTED is decided by the gateway that will take the payment
///     (IPaymentGateway.SupportedCurrencies), because gateways differ.
/// The handler-level check is covered in <see cref="GatewayRoutingTests"/>.
/// </summary>
public class CurrencyValidationTests
{
    private static readonly CreatePaymentIntentValidator Validator = new();

    private static CreatePaymentIntentCommand Command(string currency) =>
        new(100m, currency, null, null, "ORD-1", new UserData { CustomerRef = Guid.NewGuid().ToString() });

    [Theory]
    [InlineData("LKR")]
    [InlineData("JPY")]   // valid format; whether it is accepted is the gateway's call, not the validator's
    [InlineData("usd")]
    public void Validator_accepts_any_well_formed_code(string currency)
    {
        Assert.True(Validator.Validate(Command(currency)).IsValid);
    }

    [Theory]
    [InlineData("US")]
    [InlineData("USDD")]
    [InlineData("12A")]
    public void Validator_rejects_a_malformed_code_as_a_format_problem(string currency)
    {
        var result = Validator.Validate(Command(currency));

        Assert.False(result.IsValid);
        Assert.Contains("ISO 4217", result.Errors[0].ErrorMessage);
    }

    private sealed class CurrencyGateway(params string[] currencies) : IPaymentGateway
    {
        public string Provider => "currency-test";
        public IReadOnlyCollection<string> SupportedCurrencies { get; } = currencies;

        public Task<PaymentIntentResult> CreatePaymentIntent(TransactionId id, Money amount,
            IReadOnlyDictionary<string, string>? metadata, CancellationToken ct, string? paymentMethodToken = null) =>
            throw new NotSupportedException();
        public Task<CardSetupResult> InitiateCardSetup(string orderId,
            IReadOnlyDictionary<string, string>? metadata, CancellationToken ct) => throw new NotSupportedException();
        public Task<WebhookResult> HandleWebhook(string payload, IDictionary<string, string> headers,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<TransactionStatusResult> GetTransactionStatus(string orderId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<RefundResult> RefundAsync(string providerRefId, decimal? amount, string currency,
            string description, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void Gateway_accepts_only_its_own_currencies_ignoring_case()
    {
        IPaymentGateway gateway = new CurrencyGateway("LKR", "USD");

        Assert.True(gateway.SupportsCurrency("LKR"));
        Assert.True(gateway.SupportsCurrency("usd"));
        Assert.False(gateway.SupportsCurrency("EUR"));
        Assert.False(gateway.SupportsCurrency(null));
        Assert.False(gateway.SupportsCurrency(""));
    }

    [Fact]
    public void Gateway_with_no_configured_currencies_accepts_nothing()
    {
        IPaymentGateway gateway = new CurrencyGateway();

        Assert.False(gateway.SupportsCurrency("LKR"));
    }
}
