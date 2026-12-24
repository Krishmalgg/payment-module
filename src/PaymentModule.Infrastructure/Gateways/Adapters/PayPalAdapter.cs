using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;
using PaymentModule.Domain.ValueObjects;
using PaymentModule.Infrastructure.Configuration;

namespace PaymentModule.Infrastructure.Gateways.Adapters;

public sealed class PayPalAdapter : IPaymentGateway
{
    private readonly PayPalOptions options;
    private readonly IHttpClientFactory factory;
    private readonly IServiceScopeFactory scopes;
    private readonly SemaphoreSlim auth = new(1);
    private readonly SemaphoreSlim[] locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private string? token;
    private DateTime expires;
    private readonly string host;
    public string Provider => "paypal";
    public bool SupportsPartialRefunds => true;
    public bool SupportsCardSetup => options.VaultEnabled;
    public bool CanRebuildCardSetupAction => true;
    public IReadOnlyCollection<string> SupportedCurrencies => new[] { "USD", "EUR", "GBP", "AUD", "CAD" };

    public PayPalAdapter(IOptions<PayPalOptions> settings, IHttpClientFactory factory, IServiceScopeFactory scopes)
    {
        options = settings.Value;
        this.factory = factory;
        this.scopes = scopes;
        host = options.Environment.ToLowerInvariant() switch
        {
            "sandbox" => "https://api-m.sandbox.paypal.com",
            "live" => "https://api-m.paypal.com",
            _ => throw new InvalidOperationException("Invalid PayPal environment")
        };
        if (new[] { options.ClientId, options.ClientSecret, options.MerchantId, options.WebhookId }.Any(string.IsNullOrWhiteSpace)
            || new[] { options.ReturnUrl, options.CancelUrl }.Any(url =>
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https"))
            throw new InvalidOperationException("PayPal credentials, merchant ID, webhook ID and HTTPS return/cancel URLs are required.");
    }

    private async Task<string> Access(HttpClient client, CancellationToken ct)
    {
        await auth.WaitAsync(ct);
        try
        {
            if (token != null && expires > DateTime.UtcNow) return token;
            using var req = new HttpRequestMessage(HttpMethod.Post, host + "/v1/oauth2/token");
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(options.ClientId + ":" + options.ClientSecret)));
            req.Content = new FormUrlEncodedContent(new Dictionary<string,string> { ["grant_type"] = "client_credentials" });
            using var res = await client.SendAsync(req, ct);
            res.EnsureSuccessStatusCode();
            var data = await res.Content.ReadFromJsonAsync<JsonObject>(ct);
            token = Required(data, "access_token");
            expires = DateTime.UtcNow.AddSeconds(data!["expires_in"]!.GetValue<int>() - 60);
            return token;
        }
        finally { auth.Release(); }
    }

    private async Task<JsonObject> Call(string path, CancellationToken ct, object? body = null, string? key = null)
    {
        using var client = factory.CreateClient("paypal");
        using var req = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, host + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await Access(client, ct));
        if (body != null) req.Content = JsonContent.Create(body);
        if (key != null)
        {
            req.Headers.Add("PayPal-Request-Id", key);
            req.Headers.Add("Prefer", "return=representation");
        }
        using var res = await client.SendAsync(req, ct);
        if (res.StatusCode == HttpStatusCode.Unauthorized) token = null;
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new InvalidDataException();
    }

    private static string Required(JsonNode? node, string field) =>
        node?[field]?.GetValue<string>() is { Length: > 0 } value ? value : throw new InvalidDataException(field);
    private static object Amount(decimal value, string currency) =>
        value > 0 && decimal.Round(value, 2) == value
            ? new { currency_code = currency.ToUpperInvariant(), value = value.ToString("F2", CultureInfo.InvariantCulture) }
            : throw new ArgumentException("Invalid PayPal amount");
    private static void CheckAmount(JsonNode? node, decimal value, string currency)
    {
        if (Required(node, "currency_code") != currency.ToUpperInvariant() ||
            decimal.Parse(Required(node, "value"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) != value)
            throw new InvalidDataException("PayPal amount mismatch");
    }

    public async Task<PaymentIntentResult> CreatePaymentIntent(TransactionId id, Money amount,
        IReadOnlyDictionary<string,string>? metadata, CancellationToken ct, string? paymentMethodToken = null)
    {
        if (paymentMethodToken != null && !SupportsCardSetup) throw new ArgumentException("Vault disabled");
        var context = new { return_url = options.ReturnUrl, cancel_url = options.CancelUrl };
        object source = paymentMethodToken == null
            ? new { paypal = new { experience_context = context } }
            : new { card = new { vault_id = paymentMethodToken, experience_context = context } };
        var order = await Call("/v2/checkout/orders", ct, new
        {
            intent = "CAPTURE",
            purchase_units = new[] { new { custom_id = id.Value.ToString(), amount = Amount(amount.Value, amount.Currency) } },
            payment_source = source
        }, "ord-" + id.Value.ToString("N"));
        var remote = Required(order, "id");
        var url = order["links"]?.AsArray().FirstOrDefault(l => l?["rel"]?.ToString() is "approve" or "payer-action")?["href"]?.ToString();
        if (url != null && (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https" ||
            !u.Host.EndsWith(".paypal.com", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException();
        return new(Provider, url == null ? CheckoutAction.None : CheckoutAction.Redirect,
            PaymentStatus.Pending, url, new Dictionary<string,string>(), ProviderOrderId: remote);
    }

    public async Task<TransactionStatusResult> GetTransactionStatus(string orderId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        var tx = await db.Transactions.AsNoTracking().SingleOrDefaultAsync(t => t.OrderId == orderId && t.Provider == "PAYPAL", ct);
        if (tx?.ProviderOrderId == null) return TransactionStatusResult.Failed(orderId, "Missing provider order");
        try { return await Inspect(tx, ct); }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        { return TransactionStatusResult.NotFound(orderId); }
        catch (Exception) when (!ct.IsCancellationRequested)
        { return TransactionStatusResult.Failed(orderId, "PayPal verification failed"); }
    }

    private async Task<TransactionStatusResult> Inspect(Transaction tx, CancellationToken ct)
    {
        var gate = locks[tx.Id.ToByteArray()[0] % locks.Length];
        await gate.WaitAsync(ct);
        try
        {
            var path = "/v2/checkout/orders/" + Uri.EscapeDataString(tx.ProviderOrderId!);
            var order = await Call(path, ct);
            var unit = order["purchase_units"]!.AsArray().Single()!;
            if (Required(order,"id") != tx.ProviderOrderId || Required(unit,"custom_id") != tx.Id.ToString()
                || Required(unit["payee"],"merchant_id") != options.MerchantId)
                throw new InvalidDataException("PayPal order mismatch");
            CheckAmount(unit["amount"], tx.Amount, tx.Currency);
            if (order["status"]?.ToString() == "APPROVED" && tx.Status == "PENDING" &&
                unit["payments"]?["captures"] == null)
            {
                order = await Call(path + "/capture", ct, new {}, "cap-" + tx.Id.ToString("N"));
                if (Required(order,"id") != tx.ProviderOrderId) throw new InvalidDataException();
                unit = order["purchase_units"]!.AsArray().Single()!;
            }
            var capture = unit["payments"]?["captures"]?.AsArray().SingleOrDefault();
            if (capture == null) return new(true, order["status"]?.ToString() == "VOIDED"
                ? PaymentStatus.Cancelled : PaymentStatus.Pending, tx.OrderId);
            CheckAmount(capture["amount"], tx.Amount, tx.Currency);
            var status = Required(capture,"status") switch
            {
                "COMPLETED" => PaymentStatus.Completed,
                "DECLINED" or "FAILED" => PaymentStatus.Failed,
                _ => PaymentStatus.Pending
            };
            return new(true, status, tx.OrderId, Required(capture,"id"), tx.Amount, tx.Currency);
        }
        finally { gate.Release(); }
    }

    public Task<RefundResult> RefundAsync(string reference, decimal? amount, string currency, string description, CancellationToken ct)
        => throw new InvalidOperationException("PayPal refunds require a stable refund ID");

    public async Task<RefundResult> RefundOperationAsync(Guid operationId, string reference, decimal? amount,
        string currency, string description, CancellationToken ct)
    {
        var body = new Dictionary<string,object> { ["invoice_id"] = operationId.ToString() };
        if (amount.HasValue) body["amount"] = Amount(amount.Value, currency);
        var refund = await Call("/v2/payments/captures/" + Uri.EscapeDataString(reference) + "/refund",
            ct, body, "ref-" + operationId.ToString("N"));
        var status = Required(refund,"status");
        return new(status is "COMPLETED" or "PENDING", status, Required(refund,"id"), null, status == "PENDING",
            status is not ("COMPLETED" or "PENDING" or "FAILED" or "CANCELLED"));
    }

    public async Task<WebhookResult> HandleWebhook(string payload, IDictionary<string,string> headers, CancellationToken ct)
    {
        var h = new Dictionary<string,string>(headers, StringComparer.OrdinalIgnoreCase);
        var data = JsonNode.Parse(payload)!;
        var body = new JsonObject { ["webhook_id"] = options.WebhookId, ["webhook_event"] = data };
        foreach (var key in new[] { "auth_algo", "cert_url", "transmission_id", "transmission_sig", "transmission_time" })
        {
            if (!h.TryGetValue("paypal-" + key.Replace('_','-'), out var value)) return WebhookResult.Invalid("", "Missing signature");
            body[key] = value;
        }
        var verification = await Call("/v1/notifications/verify-webhook-signature", ct, body);
        if (verification["verification_status"]?.ToString() != "SUCCESS") return WebhookResult.Invalid("", "Invalid signature");
        var kind = Required(data,"event_type");
        var resource = data["resource"]!;
        var receipt = new PayPalReceipt
        {
            Id = Required(data,"id"),
            Kind = kind,
            ResourceId = Required(resource,"id"),
            OrderId = resource["supplementary_data"]?["related_ids"]?["order_id"]?.ToString()
        };
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentModule.Infrastructure.Persistence.DbContext.SecureDbContext>();
        if (!await db.Set<PayPalReceipt>().AnyAsync(e => e.Id == receipt.Id, ct))
        {
            db.Add(receipt);
            await db.SaveChangesAsync(ct);
        }
        // Settlement is retried independently of PayPal's delivery schedule.
        return new(true, WebhookEventType.Unknown, PaymentStatus.Pending, receipt.Id);
    }

    public async Task<WebhookResult> ReadReceipt(PayPalReceipt receipt, CancellationToken ct)
    {
        var kind = receipt.Kind;
        var id = receipt.ResourceId;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        if (kind is "PAYMENT.CAPTURE.REFUNDED" or "PAYMENT.REFUND.PENDING" or "PAYMENT.REFUND.FAILED")
        {
            var refund = await Call("/v2/payments/refunds/" + Uri.EscapeDataString(id), ct);
            if (!Guid.TryParse(refund["invoice_id"]?.ToString(), out var invoice))
                return new(true, WebhookEventType.Unknown, PaymentStatus.Unknown, id);
            var local = await db.Refunds.AsNoTracking().SingleAsync(r => r.RefundId == invoice, ct);
            var paymentId = Guid.Parse(local.TransactionId);
            var payment = await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == paymentId && t.Provider == "PAYPAL", ct);
            if (Required(refund,"id") != id || (local.ProviderRefundRef != null && local.ProviderRefundRef != id)
                || !refund["links"]!.AsArray().Any(l => l?["rel"]?.ToString() == "up" &&
                    new Uri(Required(l,"href")).AbsolutePath == "/v2/payments/captures/" + payment.ProviderRefId))
                throw new InvalidDataException("Refund reference mismatch");
            CheckAmount(refund["amount"], local.Amount, local.Currency);
            var status = Required(refund,"status") switch
            {
                "COMPLETED" => PaymentStatus.Refunded,
                "FAILED" or "CANCELLED" => PaymentStatus.Failed,
                _ => PaymentStatus.Pending
            };
            return new(true, WebhookEventType.Refund, status, payment.OrderId, id,
                Metadata: new Dictionary<string,string> { ["refund_id"] = invoice.ToString() });
        }
        if (kind is not ("CHECKOUT.ORDER.APPROVED" or "PAYMENT.CAPTURE.COMPLETED" or "PAYMENT.CAPTURE.PENDING"
            or "PAYMENT.CAPTURE.DECLINED" or "PAYMENT.CAPTURE.REVERSED" or "PAYMENT.CAPTURE.DENIED"))
            return new(true, WebhookEventType.Unknown, PaymentStatus.Unknown, id);
        var remote = kind == "CHECKOUT.ORDER.APPROVED" ? id :
            receipt.OrderId ?? throw new InvalidDataException("Missing order reference");
        var tx = await db.Transactions.AsNoTracking().SingleAsync(t => t.Provider == "PAYPAL" && t.ProviderOrderId == remote, ct);
        if (kind == "PAYMENT.CAPTURE.REVERSED" && tx.ProviderRefId == id)
            return new(true, WebhookEventType.Payment, PaymentStatus.Chargeback, tx.OrderId, id);
        var result = await Inspect(tx, ct);
        if (kind == "CHECKOUT.ORDER.APPROVED" && result.Status == PaymentStatus.Pending && result.ProviderReference == null)
            throw new InvalidOperationException("Approval is not visible yet");
        return result.ToWebhookResult();
    }

    public async Task<CardSetupResult> InitiateCardSetup(string orderId, IReadOnlyDictionary<string,string>? metadata, CancellationToken ct)
    {
        if (!SupportsCardSetup) throw new ArgumentException("Vault disabled");
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        var owner = metadata!["user_id"];
        var card = await db.StoredCards.IgnoreQueryFilters().SingleAsync(c => c.OrderId == orderId && c.CustomerRef == owner, ct);
        if (!card.Provider.Equals(Provider, StringComparison.OrdinalIgnoreCase) || card.Status != "PENDING")
            throw new ArgumentException("Invalid setup");
        if (card.SetupReference == null)
        {
            var setup = await Call("/v3/vault/setup-tokens", ct,
                new { payment_source = new { card = new {} } }, "set-" + card.Id.ToString("N"));
            card.AttachSetup(Required(setup,"id"));
            await db.SaveChangesAsync(ct);
        }
        return new(Provider, CheckoutAction.HostedFields, null, new Dictionary<string,string>
            { ["setupToken"] = card.SetupReference!, ["clientId"] = options.ClientId });
    }

    public async Task<CardDetails> CompleteSetup(StoredCard card, CancellationToken ct)
    {
        if (!SupportsCardSetup || card.SetupReference == null) throw new ArgumentException("Invalid setup");
        var result = await Call("/v3/vault/payment-tokens", ct,
            new { payment_source = new { token = new { id = card.SetupReference, type = "SETUP_TOKEN" } } },
            "tok-" + card.Id.ToString("N"));
        var info = result["payment_source"]!["card"];
        return new(Required(result,"id"), info?["name"]?.ToString() ?? "", "************" + Required(info,"last_digits"),
            Required(info,"expiry"), Required(info,"brand"));
    }
}
