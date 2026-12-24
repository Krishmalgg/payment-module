using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using PaymentModule.Infrastructure.Persistence.DbContext;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.ValueObjects;
using PaymentModule.Infrastructure.Configuration;
using PaymentModule.Infrastructure.Gateways.Adapters;
using Xunit;

namespace PaymentModule.SecurityTests;

public class PayPalAdapterTests
{
    [Fact]
    public void Provider_migration_matches_the_postgres_model()
    {
        using var db = new SecureDbContext(new DbContextOptionsBuilder<SecureDbContext>()
            .UseNpgsql("Host=localhost;Database=model_check").Options,
            null!, null!, null!, new ConfigurationBuilder().Build());
        Assert.Contains("20261224120000_PaymentProviderReferences", db.Database.GetMigrations());
        Assert.False(db.Database.HasPendingModelChanges());
    }

    private sealed class Api : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);
        public List<(string Path, string Key, JsonNode Body)> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api-m.sandbox.paypal.com", request.RequestUri!.Host);
            var path = request.RequestUri.AbsolutePath;
            if (path == "/v1/oauth2/token")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "test", expires_in = 300 }) };
            Assert.Equal("Bearer test", request.Headers.Authorization!.ToString());
            Calls.Add((path, request.Headers.GetValues("PayPal-Request-Id").Single(),
                JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!));
            return new(HttpStatusCode.OK)
            {
                Content = path == "/v2/checkout/orders"
                    ? JsonContent.Create(new { id = "ORDER", links = new[] { new { rel = "payer-action", href = "https://www.sandbox.paypal.com/approve" } } })
                    : JsonContent.Create(new { id = "REFUND", status = "PENDING" })
            };
        }
    }

    private readonly Api api = new();
    private PayPalAdapter Adapter => new(Options.Create(new PayPalOptions
    {
        ClientId = "test", ClientSecret = "test", MerchantId = "seller", WebhookId = "hook",
        ReturnUrl = "https://example.org/return", CancelUrl = "https://example.org/cancel"
    }), api, null!);

    [Fact]
    public async Task Approval_requires_capture_and_preserves_the_local_reference()
    {
        var id = Guid.NewGuid();
        var result = await Adapter.CreatePaymentIntent(new TransactionId(id), new Money(25.5m,"usd"), null, default);
        Assert.Equal(PaymentStatus.Pending, result.Status);
        Assert.Equal(CheckoutAction.Redirect, result.Action);
        Assert.Equal("ORDER", result.ProviderOrderId);
        Assert.Null(result.ProviderReference);
        var unit = Assert.Single(api.Calls).Body["purchase_units"]![0]!;
        Assert.Equal(id.ToString(), unit["custom_id"]!.ToString());
        Assert.Equal("25.50", unit["amount"]!["value"]!.ToString());
    }

    [Fact]
    public async Task Refund_retries_reuse_the_key_and_separate_equal_partials()
    {
        var id = Guid.NewGuid();
        var gateway = Adapter;
        foreach (var key in new[] { id, id, Guid.NewGuid() })
            Assert.True((await gateway.RefundOperationAsync(key, "CAP", 5m, "USD", "", default)).IsPending);
        Assert.Equal(api.Calls[0].Key, api.Calls[1].Key);
        Assert.NotEqual(api.Calls[0].Key, api.Calls[2].Key);
        Assert.Equal("/v2/payments/captures/CAP/refund", api.Calls[0].Path);
        Assert.Equal("5.00", api.Calls[0].Body["amount"]!["value"]!.ToString());
        await gateway.RefundOperationAsync(Guid.NewGuid(), "CAP2", null, "USD", "", default);
        Assert.Null(api.Calls.Last().Body["amount"]);
    }

    [Fact]
    public async Task Unsigned_webhook_cannot_trigger_capture()
    {
        var result = await Adapter.HandleWebhook("{}", new Dictionary<string,string>(), default);
        Assert.False(result.SignatureValid);
        Assert.Empty(api.Calls);
    }
}
