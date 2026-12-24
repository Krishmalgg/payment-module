using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PaymentModule.Api.Controllers.V1;
using PaymentModule.Api.Middleware;
using PaymentModule.Api.Security;
using PaymentModule.Application.Features.Payments.Commands.CreatePaymentIntent;
using PaymentModule.Application.Features.Payments.Queries.GetCardSetup;
using PaymentModule.Application.Features.Payments.Queries.GetStoredCards;
using PaymentModule.Contracts.Cards;
using PaymentModule.Contracts.Payments;

namespace PaymentModule.SecurityTests;

/// <summary>
/// End to end over real HTTP: a Kestrel server on a random localhost port running the actual
/// S2S pipeline (logging middlewares → NewS2SSecurityMiddleware → PaymentsController →
/// S2SResponseSigningFilter), called by a client that signs and verifies exactly like the SDK
/// (paymentSDKNEW: HttpTransport + SecurityHeadersHandler + PaymentResponseUnwrapper).
/// If the server's signed bytes ever drift from what the SDK checks, these tests fail.
/// Only the mediator is fake, so no database or gateway is needed.
/// </summary>
public sealed class S2SSigningEndToEndTests : IClassFixture<S2SSigningEndToEndTests.Server>
{
    private const string ApiKey = "test-api-key-0d7f1c2e";
    private const string HmacSecret = "test-hmac-secret-9b4a6e31";
    private const string CustomerRef = "6f1d2c3b-4a59-4e8f-9a7b-1c2d3e4f5a6b";
    private const string Email = "kasun.perera@example.lk";
    private const string Phone = "+94771234567";

    private readonly Server _server;

    public S2SSigningEndToEndTests(Server server) => _server = server;

    // ── The SDK calls work and verify ─────────────────────────────────────────

    [Fact]
    public async Task Initiate_signed_like_the_sdk_is_accepted_and_the_response_verifies_like_the_sdk()
    {
        var response = await SendSigned(HttpMethod.Post, "/api/v1/payments/initiate", SdkInitiateBody());

        Assert.Equal(HttpStatusCode.OK, response.Status);
        var payload = SdkVerifyResponse(response, "POST", "/api/v1/payments/initiate");

        Assert.True(response.Envelope.GetProperty("isSuccess").GetBoolean());
        var result = JsonSerializer.Deserialize<InitiatePaymentResponse>(payload)!;
        Assert.Equal("ORD-1001", result.OrderId);
        // Characters JSON writers escape differently (non-ASCII, '+', '&', '<') survive signing.
        Assert.Equal("Kāsun & Co <test> +94", result.Fields["first_name"]);

        // The PascalCase body the SDK sends reached the handler with its customerRef.
        var command = Assert.IsType<CreatePaymentIntentCommand>(_server.Mediator.LastRequest);
        Assert.Equal(CustomerRef, command.UserData.CustomerRef);
    }

    [Fact]
    public async Task Stored_cards_GET_with_an_array_payload_verifies_like_the_sdk()
    {
        var path = $"/api/v1/payments/stored-cards/{CustomerRef}";
        var response = await SendSigned(HttpMethod.Get, path, body: "");

        Assert.Equal(HttpStatusCode.OK, response.Status);
        var payload = SdkVerifyResponse(response, "GET", path);
        var cards = JsonSerializer.Deserialize<List<StoredCardDto>>(payload)!;
        Assert.Equal("**** 4242", Assert.Single(cards).CardNo);
    }

    [Fact]
    public async Task Card_setup_GET_with_a_query_string_verifies_like_the_sdk()
    {
        // The query string is part of what both sides sign.
        var path = $"/api/v1/payments/card-setups/ORD-77?customerRef={CustomerRef}";
        var response = await SendSigned(HttpMethod.Get, path, body: "");

        Assert.Equal(HttpStatusCode.OK, response.Status);
        var payload = SdkVerifyResponse(response, "GET", path);
        Assert.Equal("ADDED", JsonSerializer.Deserialize<CardSetupStatusDto>(payload)!.Status);
    }

    // ── Requests the server must refuse ───────────────────────────────────────

    [Fact]
    public async Task A_body_changed_after_signing_is_refused()
    {
        var signedBody = SdkInitiateBody();
        var tampered = signedBody.Replace("2500.00", "1.00");
        var response = await SendSigned(HttpMethod.Post, "/api/v1/payments/initiate", signedBody, sendBody: tampered);

        Assert.Equal(HttpStatusCode.Unauthorized, response.Status);
        Assert.Contains("Invalid HMAC signature", response.Body);
    }

    [Fact]
    public async Task A_request_signed_for_another_path_is_refused()
    {
        var headers = SdkSign("POST", "/api/v1/payments/add-card", SdkInitiateBody(), _server.Clock.Unix);
        var response = await Send(HttpMethod.Post, "/api/v1/payments/initiate", SdkInitiateBody(), headers);

        Assert.Equal(HttpStatusCode.Unauthorized, response.Status);
    }

    [Fact]
    public async Task The_same_request_sent_twice_is_refused_the_second_time()
    {
        var body = SdkInitiateBody();
        var headers = SdkSign("POST", "/api/v1/payments/initiate", body, _server.Clock.Unix);

        var first = await Send(HttpMethod.Post, "/api/v1/payments/initiate", body, headers);
        var replay = await Send(HttpMethod.Post, "/api/v1/payments/initiate", body, headers);

        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.Status);
        Assert.Contains("Duplicate nonce", replay.Body);
    }

    [Fact]
    public async Task A_replay_20_seconds_later_is_still_refused()
    {
        // Before the fix nonces were forgotten after 10 s while timestamps were accepted for 30 s,
        // so this replay got through.
        var body = SdkInitiateBody();
        var headers = SdkSign("POST", "/api/v1/payments/initiate", body, _server.Clock.Unix);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "/api/v1/payments/initiate", body, headers)).Status);

        _server.Clock.Advance(TimeSpan.FromSeconds(20));
        var replay = await Send(HttpMethod.Post, "/api/v1/payments/initiate", body, headers);

        Assert.Equal(HttpStatusCode.Unauthorized, replay.Status);
        Assert.Contains("Duplicate nonce", replay.Body);
    }

    [Theory]
    [InlineData(-120)]
    [InlineData(+120)]
    public async Task A_GET_with_an_old_or_future_timestamp_is_refused(int offsetSeconds)
    {
        // Before the fix GET and DELETE had no time limit: a captured request worked forever.
        var path = $"/api/v1/payments/stored-cards/{CustomerRef}";
        var headers = SdkSign("GET", path, "", _server.Clock.Unix + offsetSeconds);
        var response = await Send(HttpMethod.Get, path, null, headers);

        Assert.Equal(HttpStatusCode.Unauthorized, response.Status);
        Assert.Contains("timestamp expired", response.Body);
    }

    [Fact]
    public async Task The_old_payload_only_signature_is_refused()
    {
        var body = SdkInitiateBody();
        var nonce = Guid.NewGuid().ToString("N").ToUpperInvariant();
        var timestamp = _server.Clock.Unix.ToString();
        var legacySignature = HmacBase64($"{body}{nonce}{timestamp}");

        var response = await Send(HttpMethod.Post, "/api/v1/payments/initiate", body, new()
        {
            ["x-api-key"] = ApiKey, ["x-nonce"] = nonce, ["x-timestamp"] = timestamp, ["x-signature"] = legacySignature,
        });

        Assert.Equal(HttpStatusCode.Unauthorized, response.Status);
        Assert.Contains("Invalid HMAC signature", response.Body);
    }

    [Fact]
    public async Task A_wrong_api_key_is_refused()
    {
        var body = SdkInitiateBody();
        var headers = SdkSign("POST", "/api/v1/payments/initiate", body, _server.Clock.Unix);
        headers["x-api-key"] = "not-the-key";

        var response = await Send(HttpMethod.Post, "/api/v1/payments/initiate", body, headers);

        Assert.Equal(HttpStatusCode.Unauthorized, response.Status);
        Assert.Contains("Invalid API Key", response.Body);
    }

    // ── Nothing secret leaks ──────────────────────────────────────────────────

    [Fact]
    public async Task Logs_contain_no_api_key_secret_signature_or_customer_details()
    {
        var body = SdkInitiateBody();
        var headers = SdkSign("POST", "/api/v1/payments/initiate", body, _server.Clock.Unix);
        var response = await Send(HttpMethod.Post, "/api/v1/payments/initiate", body, headers);
        Assert.Equal(HttpStatusCode.OK, response.Status);

        // Every PaymentModule log line, at every level including Debug.
        var logs = string.Join("\n", _server.Logs.Lines);
        Assert.NotEmpty(_server.Logs.Lines);
        Assert.DoesNotContain(ApiKey, logs);
        Assert.DoesNotContain(HmacSecret, logs);
        Assert.DoesNotContain(headers["x-signature"], logs);
        Assert.DoesNotContain(response.Headers["x-signature"], logs);
        Assert.DoesNotContain(Email, logs);
        Assert.DoesNotContain(Phone, logs);
    }

    [Theory]
    [InlineData("customer_token=abc123&email=a%40b.lk&order_id=ORD-1&phone=0771234567",
                "customer_token=***REDACTED***&email=***REDACTED***&order_id=ORD-1&phone=***REDACTED***")]
    [InlineData("md5sig=ABCDEF&status_code=2", "md5sig=***REDACTED***&status_code=2")]
    public void Form_bodies_are_redacted_before_logging(string body, string expected) =>
        Assert.Equal(expected, RequestBodyLoggingMiddleware.RedactForm(body));

    [Theory]
    [InlineData("x-api-key", "***")]
    [InlineData("X-Signature", "***")]
    [InlineData("Authorization", "***")]
    [InlineData("x-timestamp", "1765500000")]
    public void Credential_headers_are_masked_before_logging(string header, string expected) =>
        Assert.Equal(expected, RequestHeaderLoggingMiddleware.MaskHeader(header, header == "x-timestamp" ? "1765500000" : "secret"));

    // ── SDK behaviour, copied from paymentSDKNEW ──────────────────────────────

    /// <summary>
    /// The body as the SDK sends it: its own request classes serialised with default options
    /// (PascalCase names), which the server reads case-insensitively.
    /// </summary>
    private static string SdkInitiateBody() => JsonSerializer.Serialize(new
    {
        Provider = "payhere",
        OrderId = "ORD-1001",
        Amount = 2500.00m,
        Currency = "LKR",
        UserData = new
        {
            CustomerRef,
            Email,
            FirstName = "Kāsun",
            LastName = "Perera",
            Phone,
            Billing = new { Line1 = "12 Galle Rd", City = "Colombo", Country = "LK" },
        },
    });

    /// <summary>SDK SecurityHeadersHandler.SignOutgoing: Base64 HMAC of METHOD+PATH+TS+NONCE+BODY.</summary>
    private static Dictionary<string, string> SdkSign(string method, string path, string body, long timestamp)
    {
        var nonce = Guid.NewGuid().ToString("N").ToUpperInvariant();
        var ts = timestamp.ToString();
        return new()
        {
            ["x-api-key"] = ApiKey,
            ["x-nonce"] = nonce,
            ["x-timestamp"] = ts,
            ["x-signature"] = HmacBase64($"{method}{path}{ts}{nonce}{body}"),
        };
    }

    /// <summary>
    /// SDK HttpTransport + SecurityHeadersHandler.ValidateIncoming: same x-api-key, x-timestamp
    /// within 10 s, HMAC over METHOD + PATH + TS + NONCE + the raw "payload" text of the envelope.
    /// Returns that payload text.
    /// </summary>
    private static string SdkVerifyResponse(Reply response, string method, string path)
    {
        Assert.Equal(ApiKey, response.Headers["x-api-key"]);

        var ts = response.Headers["x-timestamp"];
        Assert.InRange(Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - long.Parse(ts)), 0, 10);

        var payload = response.Envelope.GetProperty("payload").GetRawText();
        var expected = HmacBytes($"{method}{path}{ts}{response.Headers["x-nonce"]}{payload}");
        var provided = Convert.FromBase64String(response.Headers["x-signature"]);
        Assert.True(CryptographicOperations.FixedTimeEquals(expected, provided),
            "Response signature does not verify the way the SDK checks it. payload=" + payload);
        return payload;
    }

    private static byte[] HmacBytes(string canonical) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(HmacSecret), Encoding.UTF8.GetBytes(canonical));

    private static string HmacBase64(string canonical) => Convert.ToBase64String(HmacBytes(canonical));

    // ── Plumbing ──────────────────────────────────────────────────────────────

    private Task<Reply> SendSigned(HttpMethod method, string path, string body, string? sendBody = null) =>
        Send(method, path, sendBody ?? body, SdkSign(method.Method, path, body, _server.Clock.Unix));

    private async Task<Reply> Send(HttpMethod method, string path, string? body, Dictionary<string, string> headers)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null && method != HttpMethod.Get)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        foreach (var (key, value) in headers)
            request.Headers.TryAddWithoutValidation(key, value);

        using var response = await _server.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var responseHeaders = response.Headers.ToDictionary(
            h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        return new Reply(response.StatusCode, text, responseHeaders);
    }

    private sealed record Reply(HttpStatusCode Status, string Body, Dictionary<string, string> Headers)
    {
        public JsonElement Envelope => JsonDocument.Parse(Body).RootElement;
    }

    public sealed class Server : IAsyncLifetime
    {
        private WebApplication? _app;

        public TestClock Clock { get; } = new();
        public FakeMediator Mediator { get; } = new();
        public LogCapture Logs { get; } = new();
        public HttpClient Client { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                // Controllers are discovered from the API assembly, as in the real app.
                ApplicationName = typeof(PaymentsController).Assembly.GetName().Name,
                EnvironmentName = "Production",
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Trace);
            builder.Logging.AddProvider(Logs);

            builder.Services.Configure<S2SSecurityOptions>(o =>
            {
                o.ApiKeys = [ApiKey];
                o.HmacSecrets = [HmacSecret];
            });
            builder.Services.AddSingleton<TimeProvider>(Clock);
            builder.Services.AddSingleton<HmacSigner>();
            builder.Services.AddSingleton<SecurityHeadersHandler>();
            builder.Services.AddSingleton<SecurityHeaderValidator>();
            builder.Services.AddScoped<S2SResponseSigningFilter>();
            builder.Services.AddSingleton<IMediator>(Mediator);

            // Same MVC + versioning setup as Program.cs.
            builder.Services.AddControllers(o => o.Filters.AddService<S2SResponseSigningFilter>());
            builder.Services.AddApiVersioning(o =>
            {
                o.DefaultApiVersion = new Asp.Versioning.ApiVersion(1);
                o.AssumeDefaultVersionWhenUnspecified = true;
                o.ApiVersionReader = new Asp.Versioning.UrlSegmentApiVersionReader();
            }).AddMvc();

            _app = builder.Build();
            _app.UseRouting();
            _app.UseMiddleware<RequestHeaderLoggingMiddleware>();
            _app.UseMiddleware<RequestBodyLoggingMiddleware>();
            _app.UseMiddleware<NewS2SSecurityMiddleware>();
            _app.MapControllers();

            await _app.StartAsync();
            var address = _app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();
            Client = new HttpClient { BaseAddress = new Uri(address) };
        }

        public async Task DisposeAsync()
        {
            Client.Dispose();
            if (_app is not null) await _app.DisposeAsync();
        }
    }

    /// <summary>A clock the tests can move forward; starts at the real time.</summary>
    public sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public long Unix => _now.ToUnixTimeSeconds();
        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>Answers the controller's requests with fixed data; records the last request.</summary>
    public sealed class FakeMediator : IMediator
    {
        public object? LastRequest { get; private set; }

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken ct = default)
        {
            LastRequest = request;
            object response = request switch
            {
                CreatePaymentIntentCommand c => new InitiatePaymentResponse
                {
                    TransactionId = "0b8f5a52-6a3e-4a7e-8f5e-2f9f4c1d2e3a",
                    OrderId = c.OrderId ?? "",
                    Provider = "payhere",
                    Action = "form_post",
                    Status = "pending",
                    Url = "https://sandbox.payhere.lk/pay/checkout",
                    Fields = new Dictionary<string, string>
                    {
                        ["first_name"] = "Kāsun & Co <test> +94",
                        ["amount"] = "2500.00",
                    },
                },
                GetStoredCardsQuery => new List<StoredCardDto>
                {
                    new() { Id = Guid.NewGuid(), Provider = "payhere", CardNo = "**** 4242",
                            Brand = "VISA", CardExpiry = "12/29", IsDefault = true },
                },
                GetCardSetupQuery => new CardSetupStatusDto { Status = "ADDED" },
                _ => throw new NotSupportedException(request.GetType().Name),
            };
            return Task.FromResult((TResponse)response);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken ct = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken ct = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken ct = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken ct = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    /// <summary>Collects every log line written by PaymentModule code, at every level.</summary>
    public sealed class LogCapture : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _lines = new();
        public IReadOnlyCollection<string> Lines => _lines;

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _lines);
        public void Dispose() { }

        private sealed class Logger(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => category.StartsWith("PaymentModule", StringComparison.Ordinal);

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                    lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception}");
            }
        }
    }
}
