using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PaymentModule.Infrastructure.Communication.Core.Abstractions;
using PaymentModule.Infrastructure.Configuration;
using PaymentModule.Infrastructure.Security;

namespace PaymentModule.Infrastructure.Communication.Core.Producers;

public class HttpProducer(
    HttpClient httpClient,
    IS2SHeaderGenerator headerGenerator,
    IHostEnvironment environment,
    ILogger<HttpProducer> logger) : IMessageProducer
{
    public async Task<ProducerResult> SendAsync(
        string endpointOrQueue,
        string payload,
        CancellationToken ct,
        string? correlationId = null,
        IDictionary<string, object?>? headers = null)
    {
        if (!Uri.TryCreate(endpointOrQueue, UriKind.Absolute, out var destination)
            || !PaperMakerOptions.IsWebhookDestinationAllowed(destination, allowLoopbackHttp: !environment.IsProduction()))
        {
            const string error = "The PaperMaker webhook destination requires a valid HTTPS URL.";
            logger.LogWarning("HTTP S2S request skipped. {Reason}", error);
            return ProducerResult.Fail(error);
        }

        try
        {
            var timestamp = headers is not null && headers.TryGetValue("x-timestamp", out var timestampValue)
                ? timestampValue?.ToString()
                : null;
            var idempotencyKey = headers is not null && headers.TryGetValue("x-idempotency-key", out var keyValue)
                ? keyValue?.ToString()
                : null;

            var signedHeaders = headerGenerator.GenerateHeaders(
                "POST", destination.AbsoluteUri, payload, timestamp, idempotencyKey);
            if (!string.IsNullOrWhiteSpace(correlationId))
                signedHeaders["X-Correlation-ID"] = correlationId;

            using var request = new HttpRequestMessage(HttpMethod.Post, destination)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            foreach (var header in signedHeaders)
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);

            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("HTTP S2S request succeeded with status {StatusCode}.", (int)response.StatusCode);
                return ProducerResult.Ok();
            }

            logger.LogWarning("HTTP S2S request failed with status {StatusCode}.", (int)response.StatusCode);
            return ProducerResult.Fail($"Webhook returned HTTP {(int)response.StatusCode}.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var errorType = ex.GetType().Name;
            logger.LogError("HTTP S2S request failed with {ErrorType}.", errorType);
            return ProducerResult.Fail($"Webhook request failed ({errorType}).");
        }
    }
}
