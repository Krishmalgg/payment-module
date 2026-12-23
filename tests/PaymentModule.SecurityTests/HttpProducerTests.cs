using System.Net;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PaymentModule.Infrastructure.Communication.Core.Producers;
using PaymentModule.Infrastructure.Security;

namespace PaymentModule.SecurityTests;

public class HttpProducerTests
{
    private const string Payload = """{"name":"private-customer-marker"}""";
    private const string ApiKey = "fixture-key-never-log";
    private const string Signature = "fixture-signature-never-log";
    private const string ResponseBody = "private-response-marker";

    [Theory]
    [InlineData("/api/webhooks/notifications/status")]
    [InlineData("/api/webhooks/notifications/refund")]
    [InlineData("/api/webhooks/notifications/suspicious")]
    public async Task Sends_signed_notifications_to_the_supplied_https_route_without_logging_secrets(string path)
    {
        using var handler = new WebhookHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var logger = new CapturingLogger();
        var producer = new HttpProducer(client, new SigningHeaders(), new Host(Environments.Production), logger);
        var destination = "https://webhook-receiver.example" + path;

        var result = await producer.SendAsync(destination, Payload, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(destination, handler.LastDestination);
        Assert.Equal(Payload, handler.LastPayload);
        Assert.Equal(ApiKey, handler.LastApiKey);
        Assert.Equal(Signature, handler.LastSignature);
        AssertNoPrivateData(logger.Messages);
    }

    [Fact]
    public async Task A_failed_response_reports_the_status_without_returning_or_logging_its_body()
    {
        using var handler = new WebhookHandler(HttpStatusCode.UnprocessableEntity);
        using var client = new HttpClient(handler);
        var logger = new CapturingLogger();
        var producer = new HttpProducer(client, new SigningHeaders(), new Host(Environments.Production), logger);

        var result = await producer.SendAsync("https://webhook-receiver.example/status", Payload, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("Webhook returned HTTP 422.", result.ErrorMessage);
        AssertNoPrivateData(logger.Messages);
    }

    [Theory]
    [InlineData("Production", "http://localhost:5201/status", false)]
    [InlineData("Development", "http://webhook-receiver.example/status", false)]
    [InlineData("Development", "http://localhost:5201/status", true)]
    [InlineData("Production", "invalid-destination", false)]
    public async Task Enforces_https_except_for_local_development(string environment, string destination, bool accepted)
    {
        using var handler = new WebhookHandler(HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var producer = new HttpProducer(client, new SigningHeaders(), new Host(environment), new CapturingLogger());

        var result = await producer.SendAsync(destination, Payload, CancellationToken.None);

        Assert.Equal(accepted, result.Success);
        Assert.Equal(accepted ? destination : null, handler.LastDestination);
    }

    private static void AssertNoPrivateData(IEnumerable<string> messages) =>
        Assert.All(messages, message =>
        {
            Assert.DoesNotContain("private-customer-marker", message);
            Assert.DoesNotContain(ApiKey, message);
            Assert.DoesNotContain(Signature, message);
            Assert.DoesNotContain(ResponseBody, message);
        });

    private sealed class WebhookHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        public string? LastDestination { get; private set; }
        public string? LastPayload { get; private set; }
        public string? LastApiKey { get; private set; }
        public string? LastSignature { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastDestination = request.RequestUri?.AbsoluteUri;
            LastPayload = await request.Content!.ReadAsStringAsync(ct);
            LastApiKey = request.Headers.GetValues("x-api-key").Single();
            LastSignature = request.Headers.GetValues("x-signature").Single();
            return new HttpResponseMessage(statusCode) { Content = new StringContent(ResponseBody) };
        }
    }

    private sealed class SigningHeaders : IS2SHeaderGenerator
    {
        public Dictionary<string, string> GenerateHeaders(
            string method, string url, string body, string? timestamp = null, string? idempotencyKey = null) =>
            new() { ["x-api-key"] = ApiKey, ["x-signature"] = Signature };
    }

    private sealed class Host(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Payments.Tests";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CapturingLogger : ILogger<HttpProducer>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
