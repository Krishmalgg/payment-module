using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PaymentModule.Domain.ValueObjects;
using PaymentModule.Infrastructure.Configuration;
using PaymentModule.Infrastructure.Gateways.Adapters;
using PaymentModule.Infrastructure.Gateways.PayHere;
using Polly;
using Polly.Registry;
using Xunit;

namespace PaymentModule.SecurityTests;

/// <summary>
/// The customer fields PayHere's checkout and preapproval forms are pre-filled with.
/// </summary>
public class PayHereCustomerFieldsTests
{
    private const string MerchantId = "1211149";
    private const string MerchantSecret = "MTU3ODM5NTk0MTE1Nzg0MDI1MDQxMTU3ODM5NTk0MQ==";

    private static PayHereAdapter BuildAdapter()
    {
        var options = Options.Create(new PayHereOptions
        {
            MerchantId = MerchantId,
            MerchantSecret = MerchantSecret,
            DefaultCurrency = "LKR",
            PreapprovalAmount = "0.00",
            ReturnUrl = "https://app.test/return",
            CancelUrl = "https://app.test/cancel",
            PreapprovalNotifyUrl = "https://api.test/notify"
        });

        var registry = new ResiliencePipelineRegistry<string>();
        registry.TryAddBuilder("payment-gateway", (builder, _) => builder.AddTimeout(TimeSpan.FromSeconds(30)));

        return new PayHereAdapter(
            options,
            registry,
            new FakeHttpClientFactory(),
            NullLogger<PayHereAdapter>.Instance,
            new MemoryCache(new MemoryCacheOptions()));
    }

    private sealed class FakeHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private static readonly Dictionary<string, string> Customer = new()
    {
        ["user_id"] = "u-1",
        ["first_name"] = "Nimal",
        ["last_name"] = "Perera",
        ["email"] = "nimal@example.com",
        ["phone"] = "0771234567",
        ["address"] = "12 Galle Rd",
        ["city"] = "Colombo",
        ["country"] = "LK"
    };

    [Fact]
    public async Task Card_setup_form_is_filled_from_the_customer_details()
    {
        var setup = await BuildAdapter().InitiateCardSetup("CARD_1", Customer, CancellationToken.None);

        Assert.Equal("Nimal", setup.Fields["first_name"]);
        Assert.Equal("Perera", setup.Fields["last_name"]);
        Assert.Equal("nimal@example.com", setup.Fields["email"]);
        Assert.Equal("0771234567", setup.Fields["phone"]);
        Assert.Equal("12 Galle Rd", setup.Fields["address"]);
        Assert.Equal("Colombo", setup.Fields["city"]);
        Assert.Equal("Sri Lanka", setup.Fields["country"]);
        Assert.Equal("https://app.test/cancel", setup.Fields["cancel_url"]);
    }

    [Fact]
    public async Task Card_setup_hash_does_not_depend_on_the_customer_details()
    {
        var adapter = BuildAdapter();
        var withCustomer = await adapter.InitiateCardSetup("CARD_1", Customer, CancellationToken.None);
        var without = await adapter.InitiateCardSetup("CARD_1", null, CancellationToken.None);

        var expected = PayHereSecurity.GeneratePreapprovalHash(MerchantId, "CARD_1", "LKR", "0.00", MerchantSecret);
        Assert.Equal(expected, withCustomer.Fields["hash"]);
        Assert.Equal(expected, without.Fields["hash"]);
    }

    [Fact]
    public async Task Card_setup_without_customer_details_adds_no_customer_fields()
    {
        var setup = await BuildAdapter().InitiateCardSetup(
            "CARD_1", new Dictionary<string, string> { ["user_id"] = "u-1" }, CancellationToken.None);

        foreach (var field in new[] { "first_name", "last_name", "email", "phone", "address", "city", "country" })
            Assert.False(setup.Fields.ContainsKey(field), field);
    }

    [Fact]
    public async Task Checkout_form_carries_phone_and_the_country_name()
    {
        var result = await BuildAdapter().CreatePaymentIntent(
            new TransactionId(Guid.NewGuid()), new Money(1500m, "LKR"), Customer, CancellationToken.None);

        Assert.Equal("0771234567", result.Fields["phone"]);
        Assert.Equal("Sri Lanka", result.Fields["country"]);
    }

    [Theory]
    [InlineData("lk", "Sri Lanka")]
    [InlineData("Sri Lanka", "Sri Lanka")]
    [InlineData("IN", "IN")]
    public async Task Country_codes_are_translated_and_other_values_pass_through(string sent, string expected)
    {
        var meta = new Dictionary<string, string>(Customer) { ["country"] = sent };
        var setup = await BuildAdapter().InitiateCardSetup("CARD_1", meta, CancellationToken.None);

        Assert.Equal(expected, setup.Fields["country"]);
    }
}
