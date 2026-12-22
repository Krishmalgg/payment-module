using System.Globalization;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;
using PaymentModule.Domain.ValueObjects;
using PaymentModule.Infrastructure.Configuration;
using PaymentModule.Infrastructure.Gateways.PayHere;
using PaymentModule.Infrastructure.Gateways.PayHere.DTOs;
using Polly;
using Polly.Registry;
using System.Text.Json;

namespace PaymentModule.Infrastructure.Gateways.Adapters;

/// <summary>
/// PayHere implementation of <see cref="IPaymentGateway"/>.
///
/// Every PayHere-specific concept — md5sig, status_code "2", custom_1/custom_2,
/// preapproval, the hidden-form checkout model — is contained in this file and
/// translated into the neutral port vocabulary before it leaves.
/// </summary>
public class PayHereAdapter : IPaymentGateway
{
    private readonly PayHereOptions _options;
    private readonly ResiliencePipeline _pipeline;
    private readonly HttpClient _httpClient;
    private readonly ILogger<PayHereAdapter> _logger;
    private readonly IMemoryCache _cache;

    // Static so all instances share the same lock — guards against cache stampede
    // when multiple concurrent requests all see a token cache miss simultaneously.
    private static readonly SemaphoreSlim _tokenLock = new(1, 1);

    private const string TokenCacheKey = "PayHere_AccessToken";

    public string Provider => "payhere";

    /// <summary>Partial refunds (and several refunds per payment) are enabled through configuration.</summary>
    public bool SupportsPartialRefunds => _options.SupportsPartialRefunds;
    public bool CanRebuildCardSetupAction => true;

    /// <summary>Configured under PayHere:SupportedCurrencies.</summary>
    public IReadOnlyCollection<string> SupportedCurrencies => _options.SupportedCurrencies;

    public PayHereAdapter(
        IOptions<PayHereOptions> options,
        ResiliencePipelineProvider<string> pipelineProvider,
        IHttpClientFactory httpClientFactory,
        ILogger<PayHereAdapter> logger,
        IMemoryCache cache)
    {
        _options = options.Value;
        _pipeline = pipelineProvider.GetPipeline("payment-gateway");
        _httpClient = httpClientFactory.CreateClient();
        _logger = logger;
        _cache = cache;
    }

    // ── Status translation ───────────────────────────────────────────────────

    /// <summary>
    /// The single place where PayHere status codes become domain statuses.
    /// Nothing outside this adapter may branch on these raw values.
    /// </summary>
    private static PaymentStatus MapStatus(string? payHereStatusCode) => payHereStatusCode switch
    {
        "2" => PaymentStatus.Completed,
        "0" => PaymentStatus.Pending,
        "-1" => PaymentStatus.Cancelled,
        "-2" => PaymentStatus.Failed,
        "-3" => PaymentStatus.Chargeback,
        _ => PaymentStatus.Unknown
    };

    // ── Payments ─────────────────────────────────────────────────────────────

    public async Task<PaymentIntentResult> CreatePaymentIntent(
        TransactionId id,
        Money amount,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken ct,
        string? paymentMethodToken = null)
    {
        var meta = metadata ?? new Dictionary<string, string>();
        var orderId = meta.TryGetValue("order_id", out var metaOrderId) ? metaOrderId : id.Value.ToString();
        var amountStr = amount.Value.ToString("0.00", CultureInfo.InvariantCulture);

        // --- Instant charge against a stored card token ---
        if (!string.IsNullOrEmpty(paymentMethodToken))
        {
            _logger.LogInformation("Payment method token present. Attempting instant charge for Order {OrderId}", orderId);

            var chargeStatus = await ChargeCustomerAsync(orderId, amountStr, amount.Currency, paymentMethodToken, meta, ct);
            // Pending includes an ambiguous response. The existing reconciliation checks the same order.
            return new PaymentIntentResult(
                Provider: Provider,
                Action: CheckoutAction.None,
                Status: chargeStatus,
                Url: null,
                Fields: new Dictionary<string, string>
                {
                    ["order_id"] = orderId,
                    ["amount"] = amountStr,
                    ["currency"] = amount.Currency
                });
        }

        // --- Hosted checkout: PayHere requires a signed hidden-form POST ---
        var hash = PayHereSecurity.GenerateHash(
            _options.MerchantId, orderId, amountStr, amount.Currency, _options.MerchantSecret);

        var fields = new Dictionary<string, string>
        {
            ["merchant_id"] = _options.MerchantId,
            ["return_url"] = _options.ReturnUrl,
            ["cancel_url"] = _options.CancelUrl,
            ["notify_url"] = _options.CheckoutNotifyUrl,
            ["order_id"] = orderId,
            ["items"] = meta.GetValueOrDefault("items", "Payment"),
            ["amount"] = amountStr,
            ["currency"] = amount.Currency,
            ["hash"] = hash,
            ["first_name"] = meta.GetValueOrDefault("first_name", ""),
            ["last_name"] = meta.GetValueOrDefault("last_name", ""),
            ["email"] = meta.GetValueOrDefault("email", ""),
            ["phone"] = meta.GetValueOrDefault("phone", ""),
            ["address"] = meta.GetValueOrDefault("address", ""),
            ["city"] = meta.GetValueOrDefault("city", ""),
            ["country"] = ToPayHereCountry(meta.GetValueOrDefault("country", ""))
        };

        // PayHere echoes custom_1/custom_2 back on the webhook — use them to carry our metadata.
        if (meta.TryGetValue("user_id", out var userId)) fields["custom_1"] = userId;
        if (meta.TryGetValue("email", out var email)) fields["custom_2"] = email;

        return new PaymentIntentResult(
            Provider: Provider,
            Action: CheckoutAction.FormPost,
            Status: PaymentStatus.Pending,
            Url: _options.CheckoutUrl,
            Fields: fields);
    }

    // ── Card setup (PayHere calls this "preapproval") ────────────────────────

    public Task<CardSetupResult> InitiateCardSetup(
        string orderId,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken ct)
    {
        var hash = PayHereSecurity.GeneratePreapprovalHash(
            _options.MerchantId,
            orderId,
            _options.DefaultCurrency,
            _options.PreapprovalAmount,
            _options.MerchantSecret);

        var fields = new Dictionary<string, string>
        {
            ["merchant_id"] = _options.MerchantId,
            ["return_url"] = _options.ReturnUrl,
            ["cancel_url"] = _options.CancelUrl,
            ["notify_url"] = _options.PreapprovalNotifyUrl,
            ["order_id"] = orderId,
            ["items"] = "Add Card",
            ["currency"] = _options.DefaultCurrency,
            ["amount"] = _options.PreapprovalAmount,
            ["hash"] = hash
        };

        // Customer details pre-fill PayHere's form. They are not part of the preapproval hash,
        // and are sent only when the caller supplied them, so a request without customer
        // details produces the same form as before.
        var meta = metadata ?? new Dictionary<string, string>();
        void Fill(string field, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) fields[field] = value;
        }

        Fill("first_name", meta.GetValueOrDefault("first_name"));
        Fill("last_name", meta.GetValueOrDefault("last_name"));
        Fill("email", meta.GetValueOrDefault("email"));
        Fill("phone", meta.GetValueOrDefault("phone"));
        Fill("address", meta.GetValueOrDefault("address"));
        Fill("city", meta.GetValueOrDefault("city"));
        Fill("country", ToPayHereCountry(meta.GetValueOrDefault("country")));

        return Task.FromResult(new CardSetupResult(
            Provider: Provider,
            Action: CheckoutAction.FormPost,
            Url: _options.PreapprovalUrl,
            Fields: fields));
    }

    /// <summary>
    /// PayHere wants the country's name, while callers send an ISO 3166 alpha-2 code.
    /// Known codes are translated; anything else (a name already, or an unmapped code)
    /// is passed through unchanged.
    /// </summary>
    private static readonly Dictionary<string, string> CountryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["LK"] = "Sri Lanka"
    };

    private static string ToPayHereCountry(string? country)
    {
        var value = country?.Trim() ?? string.Empty;
        return CountryNames.TryGetValue(value, out var name) ? name : value;
    }

    // ── Webhooks ─────────────────────────────────────────────────────────────

    public Task<WebhookResult> HandleWebhook(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken ct)
    {
        var form = ParseForm(payload);

        var hasMerchantId = form.TryGetValue("merchant_id", out var merchantId);
        var hasOrderId = form.TryGetValue("order_id", out var orderId);
        var hasAmount = form.TryGetValue("payhere_amount", out var amount);
        var hasCurrency = form.TryGetValue("payhere_currency", out var currency);
        var hasStatus = form.TryGetValue("status_code", out var statusCode);
        var hasSignature = form.TryGetValue("md5sig", out var remoteSig);

        if (!hasMerchantId || !hasOrderId || !hasAmount || !hasCurrency || !hasStatus || !hasSignature)
        {
            return Task.FromResult(WebhookResult.Invalid(orderId ?? "", "Missing required fields", statusCode));
        }

        var signatureValid = PayHereSecurity.VerifyNotificationSignature(
            merchantId!, orderId!, amount!, currency!, statusCode!, _options.MerchantSecret, remoteSig!);

        var customerToken = form.GetValueOrDefault("customer_token", "");
        var paymentId = form.GetValueOrDefault("payment_id", "");

        // PayHere uses the same notification format for both flows. A preapproval
        // notification carries a customer_token but no payment_id.
        var eventType = !string.IsNullOrEmpty(customerToken) && string.IsNullOrEmpty(paymentId)
            ? WebhookEventType.CardSetup
            : WebhookEventType.Payment;

        var card = string.IsNullOrEmpty(customerToken)
            ? null
            : new CardDetails(
                Token: customerToken,
                HolderName: form.GetValueOrDefault("card_holder_name", ""),
                MaskedNumber: form.GetValueOrDefault("card_no", ""),
                Expiry: form.GetValueOrDefault("card_expiry", ""),
                Brand: form.GetValueOrDefault("method", ""));

        // custom_1/custom_2 are PayHere's passthrough slots — unpack them into neutral metadata.
        var metadata = new Dictionary<string, string>();
        var custom1 = form.GetValueOrDefault("custom_1", "");
        var custom2 = form.GetValueOrDefault("custom_2", "");
        if (!string.IsNullOrEmpty(custom1)) metadata["user_id"] = custom1;
        if (!string.IsNullOrEmpty(custom2)) metadata["email"] = custom2;

        decimal? parsedAmount = decimal.TryParse(amount, NumberStyles.Any, CultureInfo.InvariantCulture, out var a)
            ? a
            : null;

        return Task.FromResult(new WebhookResult(
            SignatureValid: signatureValid,
            EventType: eventType,
            Status: MapStatus(statusCode),
            OrderId: orderId ?? string.Empty,
            ProviderReference: string.IsNullOrEmpty(paymentId) ? null : paymentId,
            Amount: parsedAmount,
            Currency: currency,
            Card: card,
            Metadata: metadata,
            RawStatus: statusCode));
    }

    // ── Status query (reconciliation) ────────────────────────────────────────

    /// <summary>
    /// PayHere Payment Retrieval API: GET /merchant/v1/payment/search?order_id=...
    /// Uses the same OAuth token as charge and refund.
    ///
    /// Response shape:
    ///   { "status": 1,  "msg": "...", "data": [ { ... } ] }   -> found
    ///   { "status": -1, "msg": "No payments found", "data": null } -> genuinely no record
    /// </summary>
    public async Task<TransactionStatusResult> GetTransactionStatus(string orderId, CancellationToken ct)
    {
        try
        {
            var uri = $"{_options.SearchUrl}?order_id={Uri.EscapeDataString(orderId)}";

            var response = await SendSearchAsync(uri, ct);

            // A 401 means PayHere rejected the cached token, which can expire before our cache does.
            // Drop it, fetch a fresh one and retry once.
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                _logger.LogWarning("PayHere rejected the access token while searching {OrderId}. Refreshing and retrying once.", orderId);
                _cache.Remove(TokenCacheKey);
                response = await SendSearchAsync(uri, ct);
            }

            var content = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("PayHere search failed for {OrderId}: HTTP {Code}", orderId, response.StatusCode);
                return TransactionStatusResult.Failed(orderId, $"HTTP {response.StatusCode}");
            }

            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;

            // status != 1 is not one answer but several, told apart by "msg":
            //   "No payments found"  -> no record: nothing was charged, the order may be closed.
            //   "Payment is Pending" -> the customer is still paying (e.g. at the bank's OTP page).
            //                           Must NOT be read as "no record", or a payment still in
            //                           progress is closed as FAILED and later charged anyway.
            //   anything else        -> unknown: treated as a failed query, so nothing changes
            //                           and reconciliation asks again next time.
            if (!root.TryGetProperty("status", out var statusEl)
                || statusEl.ValueKind != JsonValueKind.Number
                || statusEl.GetInt32() != 1)
            {
                var msg = root.TryGetProperty("msg", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()
                    : null;
                return InterpretNoDataAnswer(orderId, msg);
            }

            if (!root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array
                || data.GetArrayLength() == 0)
            {
                return TransactionStatusResult.NotFound(orderId);
            }

            var item = data[0];

            // PayHere reports the outcome as a numeric status_code, and in some responses
            // as a textual status. Prefer the numeric form; fall back to the text.
            string? raw = null;
            PaymentStatus mapped;

            if (item.TryGetProperty("status_code", out var sc) && sc.ValueKind == JsonValueKind.Number)
            {
                raw = sc.GetInt32().ToString(CultureInfo.InvariantCulture);
                mapped = MapStatus(raw);
            }
            else if (item.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
            {
                raw = st.GetString();
                mapped = MapTextualStatus(raw);
            }
            else
            {
                _logger.LogWarning("PayHere search for {OrderId} returned no status field.", orderId);
                return TransactionStatusResult.Failed(orderId, "No status field in response");
            }

            decimal? amount = item.TryGetProperty("amount", out var amt)
                ? amt.ValueKind switch
                {
                    JsonValueKind.Number => amt.GetDecimal(),
                    JsonValueKind.String => decimal.TryParse(amt.GetString(), NumberStyles.Any,
                        CultureInfo.InvariantCulture, out var pa) ? pa : null,
                    _ => null
                }
                : null;

            var paymentId = item.TryGetProperty("payment_id", out var pid)
                ? (pid.ValueKind == JsonValueKind.Number
                    ? pid.GetInt64().ToString(CultureInfo.InvariantCulture)
                    : pid.GetString())
                : null;

            var currency = item.TryGetProperty("currency", out var cur) && cur.ValueKind == JsonValueKind.String
                ? cur.GetString()
                : null;

            _logger.LogInformation(
                "PayHere search for {OrderId}: status={Status} (raw={Raw}) paymentId={PaymentId}",
                orderId, mapped, raw, paymentId);

            return new TransactionStatusResult(
                Found: true,
                Status: mapped,
                OrderId: orderId,
                ProviderReference: paymentId,
                Amount: amount,
                Currency: currency,
                RawStatus: raw);
        }
        catch (Exception ex)
        {
            // A failed query must NOT be mistaken for "no record" — that would let a
            // network blip close a real payment as abandoned.
            _logger.LogError(ex, "PayHere status query failed for {OrderId}", orderId);
            return TransactionStatusResult.Failed(orderId, ex.Message);
        }
    }

    /// <summary>
    /// Reads a search answer that carries no payment data (status != 1) by its message.
    /// Only an explicit "no payments found" may close an order; "pending" keeps it open,
    /// and an answer we do not recognise changes nothing.
    /// </summary>
    internal TransactionStatusResult InterpretNoDataAnswer(string orderId, string? msg)
    {
        var text = msg ?? string.Empty;

        if (text.Contains("pending", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("PayHere reports order {OrderId} still pending: {Msg}", orderId, msg);
            return new TransactionStatusResult(true, PaymentStatus.Pending, orderId, RawStatus: msg);
        }

        if (text.Contains("no payment", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("PayHere has no record for {OrderId}: {Msg}", orderId, msg);
            return TransactionStatusResult.NotFound(orderId);
        }

        _logger.LogWarning("PayHere search for {OrderId} gave an unrecognised answer: {Msg}. Treating as a failed query.",
            orderId, msg);
        return TransactionStatusResult.Failed(orderId, $"Unrecognised PayHere answer: {msg}");
    }

    /// <summary>Textual status variant used by some PayHere retrieval responses.</summary>
    private static PaymentStatus MapTextualStatus(string? status) => status?.ToUpperInvariant() switch
    {
        "RECEIVED" or "SUCCESS" or "COMPLETED" => PaymentStatus.Completed,
        "PENDING" => PaymentStatus.Pending,
        "CANCELED" or "CANCELLED" => PaymentStatus.Cancelled,
        "FAILED" => PaymentStatus.Failed,
        "CHARGEDBACK" or "CHARGEBACK" => PaymentStatus.Chargeback,
        "REFUNDED" => PaymentStatus.Refunded,
        _ => PaymentStatus.Unknown
    };

    // ── Refunds ──────────────────────────────────────────────────────────────

    public async Task<RefundResult> RefundAsync(
        string providerRefId,
        decimal? amount,
        string currency,
        string description,
        CancellationToken ct)
    {
        try
        {
            var accessToken = await GetAccessTokenAsync(ct);

            _logger.LogInformation("Initiating refund for Payment ID: {PaymentId}, Amount: {Amount}",
                providerRefId, amount?.ToString(CultureInfo.InvariantCulture) ?? "FULL");

            var request = new PayHereRefundRequestDto
            {
                PaymentId = providerRefId,
                Description = description,
                // Null omits the amount field (full refund). A value makes it a partial refund.
                Amount = amount,
                Currency = currency
            };

            using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            operation.CancelAfter(TimeSpan.FromSeconds(30));
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _options.RefundUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(request), System.Text.Encoding.UTF8, "application/json"),
                Headers = { { "Authorization", $"Bearer {accessToken}" } }
            };
            using var response = await _httpClient.SendAsync(httpRequest, operation.Token);
            if (!response.IsSuccessStatusCode)
                return new RefundResult(false, "UNKNOWN", null, null, IsOutcomeUnknown: true);

            var content = await response.Content.ReadAsStringAsync(operation.Token);
            using var body = JsonDocument.Parse(content);
            if (!body.RootElement.TryGetProperty("status", out var status) || !status.TryGetInt32(out var statusCode)
                || statusCode is not (1 or 0 or -1))
                return new RefundResult(false, "UNKNOWN", null, null, IsOutcomeUnknown: true);

            var refundResponse = body.RootElement.Deserialize<PayHereRefundResponseDto>();
            return new RefundResult(
                IsSuccess: statusCode == 1,
                Status: statusCode == 1 ? "SUCCESS" : "FAILED",
                ProviderRefundId: refundResponse?.ProviderRefundId,
                ErrorMessage: refundResponse?.Error);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "PayHere refund result requires verification for payment {PaymentId}.", providerRefId);
            return new RefundResult(false, "UNKNOWN", null, null, IsOutcomeUnknown: true);
        }
    }

    private async Task<PaymentStatus> ChargeCustomerAsync(
        string orderId,
        string amount,
        string currency,
        string customerToken,
        IReadOnlyDictionary<string, string> metadata,
        CancellationToken ct)
    {
        try
        {
            var accessToken = await GetAccessTokenAsync(ct);
            var payload = new
            {
                order_id = orderId,
                items = metadata.GetValueOrDefault("items", "Payment"),
                currency,
                amount = decimal.Parse(amount, CultureInfo.InvariantCulture),
                customer_token = customerToken,
                notify_url = _options.InstantPayNotifyUrl,
                custom_1 = metadata.GetValueOrDefault("user_id"),
                custom_2 = metadata.GetValueOrDefault("email")
            };

            using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            operation.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Post, _options.ChargeUrl)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json"),
                Headers = { { "Authorization", $"Bearer {accessToken}" } }
            };
            using var response = await _httpClient.SendAsync(request, operation.Token);
            if (!response.IsSuccessStatusCode) return PaymentStatus.Pending;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(operation.Token));
            var status = doc.RootElement.TryGetProperty("status", out var value) && value.TryGetInt32(out var code)
                ? code : (int?)null;
            return status is 0 or -1 ? PaymentStatus.Failed : PaymentStatus.Pending;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "PayHere charge result requires verification for order {OrderId}.", orderId);
            return PaymentStatus.Pending;
        }
    }

    private async Task<HttpResponseMessage> SendSearchAsync(string uri, CancellationToken ct)
    {
        var accessToken = await GetAccessTokenAsync(ct);

        return await _pipeline.ExecuteAsync(async token =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, uri)
            {
                Headers = { { "Authorization", $"Bearer {accessToken}" } }
            };

            var res = await _httpClient.SendAsync(request, token);

            if ((int)res.StatusCode >= 500 || res.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                res.EnsureSuccessStatusCode();
            }

            return res;
        }, ct);
    }

    private async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        const string cacheKey = TokenCacheKey;

        // Fast path — no lock needed (vast majority of calls hit this)
        if (_cache.TryGetValue(cacheKey, out string? cachedToken))
        {
            return cachedToken!;
        }

        // Slow path — serialize concurrent fetches so only one thread calls PayHere OAuth
        await _tokenLock.WaitAsync(ct);
        try
        {
            // Double-check: another thread may have fetched while we waited for the lock
            if (_cache.TryGetValue(cacheKey, out cachedToken))
            {
                return cachedToken!;
            }

            _logger.LogInformation("Fetching new PayHere access token...");
            var authToken = Convert.ToBase64String(
                System.Text.Encoding.ASCII.GetBytes($"{_options.AppId}:{_options.AppSecret}"));

            var response = await _pipeline.ExecuteAsync(async token =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, _options.OAuthTokenUrl)
                {
                    Content = new FormUrlEncodedContent(new[]
                    {
                        new KeyValuePair<string, string>("grant_type", "client_credentials")
                    }),
                    Headers = { { "Authorization", $"Basic {authToken}" } }
                };

                var res = await _httpClient.SendAsync(request, token);

                if ((int)res.StatusCode >= 500 || res.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                {
                    res.EnsureSuccessStatusCode();
                }

                return res;
            }, ct);

            response.EnsureSuccessStatusCode();

            var content = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(content);
            var newToken = doc.RootElement.GetProperty("access_token").GetString()!;

            // Honour the lifetime PayHere reports, with a safety margin. Fall back to 50 minutes if it is missing.
            var lifetime = doc.RootElement.TryGetProperty("expires_in", out var expiresIn)
                           && expiresIn.ValueKind == JsonValueKind.Number
                ? TimeSpan.FromSeconds(Math.Max(60, expiresIn.GetInt32() - 120))
                : TimeSpan.FromMinutes(50);

            _logger.LogInformation("PayHere access token cached for {Lifetime}.", lifetime);
            _cache.Set(cacheKey, newToken, new MemoryCacheEntryOptions()
                .SetAbsoluteExpiration(lifetime));

            return newToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static Dictionary<string, string> ParseForm(string payload)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(payload)) return dict;

        foreach (var p in payload.Split('&'))
        {
            var kv = p.Split('=', 2);

            // WebUtility.UrlDecode (not Uri.UnescapeDataString) because this is
            // application/x-www-form-urlencoded, where a space is '+' and a literal
            // plus is '%2B'. Uri.UnescapeDataString leaves '+' alone, which would
            // silently corrupt names and e-mail addresses.
            var key = System.Net.WebUtility.UrlDecode(kv[0] ?? "");
            var val = kv.Length == 2 ? System.Net.WebUtility.UrlDecode(kv[1]) : "";
            if (!string.IsNullOrEmpty(key)) dict[key] = val;
        }
        return dict;
    }
}
