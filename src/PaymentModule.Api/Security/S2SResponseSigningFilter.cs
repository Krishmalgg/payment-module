using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace PaymentModule.Api.Security;

/// <summary>
/// IAsyncResultFilter — runs after every secured action.
///
/// Responsibilities (single responsibility each, delegated):
///   1. Extract the raw business-logic payload from ObjectResult
///   2. Serialise the PAYLOAD ONLY (this is what gets signed)
///   3. Decide isSuccess / the status code
///   4. Delegate HMAC signing + HTTP header injection to SecurityHeadersHandler
///   5. Write the envelope {"payload":...,"isSuccess":...} itself, around the EXACT payload
///      bytes that were signed
///
/// WHAT IS SIGNED:
///   HMAC is over payload JSON, NOT over the envelope.
///   Main Server verifies: takes the raw text of envelope.payload, recomputes the HMAC.
///
/// Why step 5 does not hand the envelope to ASP.NET to serialise: ASP.NET writes JSON with
/// relaxed escaping ("ā", "&amp;", "+" as-is) while this filter signs with strict escaping
/// ("\u0101", "\u0026", "\u002B"). Any payload with such a character — a "+94" phone number,
/// an "&amp;" in an address, a non-English name — then failed the SDK's check. Writing the signed
/// bytes ourselves makes the two identical, whatever JSON options the app configures.
///
/// Only registered when Security:IsNewS2sValidation = true (Program.cs).
/// </summary>
public class S2SResponseSigningFilter : IAsyncResultFilter
{
    private readonly SecurityHeadersHandler _headersHandler;
    private readonly ILogger<S2SResponseSigningFilter> _logger;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public S2SResponseSigningFilter(
        SecurityHeadersHandler headersHandler,
        ILogger<S2SResponseSigningFilter> logger)
    {
        _headersHandler  = headersHandler;
        _logger          = logger;
    }

    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        var request  = context.HttpContext.Request;
        var response = context.HttpContext.Response;

        // Only S2S endpoints are signed. A signed response carries x-api-key, so signing the
        // public pages (success/cancel) or the provider webhooks would hand the key to anyone.
        if (!S2SSecuredPaths.IsSecured(request.Path))
        {
            await next();
            return;
        }

        // ── 1. Extract raw payload ────────────────────────────────────────────
        var rawPayload = (context.Result as ObjectResult)?.Value;

        // ── 2. Serialise PAYLOAD ONLY — this is the body that will be signed ──
        var payloadJson = rawPayload is not null
            ? JsonSerializer.Serialize(rawPayload, JsonOpts)
            : "{}";

        // ── 3. Correlation, status, isSuccess ─────────────────────────────────
        var correlationId  = request.Headers["X-Correlation-ID"].FirstOrDefault()
                             ?? Guid.NewGuid().ToString();
        var idempotencyKey = request.Headers["Idempotency-Key"].FirstOrDefault();

        // Endpoints marked [KeepHttpStatus] answer with their real status code (204, 404...).
        var keepStatus = context.ActionDescriptor.EndpointMetadata.OfType<KeepHttpStatusAttribute>().Any();
        var statusCode = (context.Result as IStatusCodeActionResult)?.StatusCode ?? StatusCodes.Status200OK;

        // Determine success: 2xx status codes are success
        var isSuccess = keepStatus
            ? statusCode is >= 200 and < 300
            : context.Result is ObjectResult objResult && objResult.StatusCode.HasValue
                ? objResult.StatusCode.Value is >= 200 and < 300
                : true;

        // ── 4. Sign PAYLOAD and inject security headers ───────────────────────
        var method       = request.Method.ToUpperInvariant();
        var pathAndQuery = (request.PathBase + request.Path + request.QueryString).ToString();

        _headersHandler.AddResponseHeaders(response.Headers, method, pathAndQuery, payloadJson);

        // Echo correlation / idempotency headers so Main Server can match the response
        response.Headers["X-Correlation-ID"] = correlationId;
        if (!string.IsNullOrEmpty(idempotencyKey))
            response.Headers["Idempotency-Key"] = idempotencyKey;

        // No payload, headers or signature in the logs: they carry customer data and the API key.
        _logger.LogInformation(
            "[S2SResponseSigningFilter] {Method} {Path} | isSuccess={Success} | correlationId={C}",
            method, pathAndQuery, isSuccess, correlationId);

        // ── 5. Replace result with the envelope ───────────────────────────────
        if (keepStatus && statusCode == StatusCodes.Status204NoContent)
        {
            // A 204 cannot carry a body; the headers above still sign the empty payload ("{}").
            context.Result = new NoContentResult();
            await next();
            return;
        }

        context.Result = new ContentResult
        {
            Content     = BuildEnvelope(payloadJson, isSuccess),
            ContentType = "application/json; charset=utf-8",
            StatusCode  = keepStatus ? statusCode : StatusCodes.Status200OK,
        };

        await next();
    }

    /// <summary>
    /// {"payload":&lt;payloadJson verbatim&gt;,"isSuccess":bool}: the wire shape of
    /// PaymentModule.Contracts.Messaging.ResponseEnvelope&lt;T&gt;, which the SDK unwraps
    /// (PaymentResponseUnwrapper). Written by hand rather than by serialising ResponseEnvelope,
    /// so the payload is copied byte for byte and still matches its signature.
    /// </summary>
    public static string BuildEnvelope(string payloadJson, bool isSuccess)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("payload");
            writer.WriteRawValue(payloadJson, skipInputValidation: true);
            writer.WriteBoolean("isSuccess", isSuccess);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}

