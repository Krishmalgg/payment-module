using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace PaymentModule.Api.Middleware;

public class RequestBodyLoggingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<RequestBodyLoggingMiddleware> _logger;
    private const int MaxLogBytes = 16 * 1024; // 16KB

    public RequestBodyLoggingMiddleware(RequestDelegate next, ILogger<RequestBodyLoggingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Only log for requests that have a body
        if (context.Request.ContentLength == null || context.Request.ContentLength == 0)
        {
            await _next(context);
            return;
        }

        try
        {
            context.Request.EnableBuffering();
            context.Request.Body.Position = 0;

            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
            var fullBody = await reader.ReadToEndAsync();
            context.Request.Body.Position = 0;

            var preview = fullBody.Length > MaxLogBytes ? fullBody.Substring(0, MaxLogBytes) + "...(truncated)" : fullBody;

            // Only redacted bodies are logged. Anything that cannot be redacted (invalid JSON,
            // other content types) is logged as its length only.
            var contentType = context.Request.ContentType ?? "";
            string? redacted = null;
            if (contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var doc = JsonDocument.Parse(preview);
                    redacted = RedactJson(doc.RootElement);
                }
                catch (JsonException) { /* not loggable */ }
            }
            else if (contentType.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            {
                redacted = RedactForm(preview);
            }

            if (redacted is not null)
                _logger.LogInformation("[Body Logger] {Method} {Path} Payload: {Payload}", context.Request.Method, context.Request.Path, redacted);
            else
                _logger.LogInformation("[Body Logger] {Method} {Path} Payload not logged ({ContentType}, {Length} chars)",
                    context.Request.Method, context.Request.Path, contentType, fullBody.Length);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Body Logger] Failed to read request body for {Path}", context.Request.Path);
        }

        await _next(context);
    }

    /// <summary>Form body (a=b&amp;c=d, e.g. PayHere notifications) with sensitive values masked.</summary>
    public static string RedactForm(string body)
    {
        var parts = body.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(pair =>
        {
            var eq = pair.IndexOf('=');
            var rawKey = eq < 0 ? pair : pair[..eq];
            var key = Uri.UnescapeDataString(rawKey.Replace('+', ' '));
            return IsSensitiveKey(key) ? $"{rawKey}=***REDACTED***" : pair;
        });
        return string.Join('&', parts);
    }

    public static string RedactJson(JsonElement element)
    {
        using var ms = new MemoryStream();
        using var writer = new Utf8JsonWriter(ms);
        WriteElement(writer, element);
        writer.Flush();
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject())
                {
                    writer.WritePropertyName(prop.Name);
                    if (IsSensitiveKey(prop.Name))
                    {
                        writer.WriteStringValue("***REDACTED***");
                    }
                    else
                    {
                        WriteElement(writer, prop.Value);
                    }
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteElement(writer, item);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var l)) writer.WriteNumberValue(l);
                else if (element.TryGetDouble(out var d)) writer.WriteNumberValue(d);
                else writer.WriteRawValue(element.GetRawText());
                break;
            case JsonValueKind.True:
            case JsonValueKind.False:
                writer.WriteBooleanValue(element.GetBoolean());
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                writer.WriteRawValue(element.GetRawText());
                break;
        }
    }

    // Compared after lower-casing and removing '_', '-' and spaces, so "first_name",
    // "firstName" and "First-Name" all match "firstname".
    private static readonly HashSet<string> SensitiveKeys = new(StringComparer.Ordinal)
    {
        // card and credential data
        "cardnumber", "cardno", "cvv", "cvv2", "pan", "cardexpiry", "cardholdername",
        "password", "apikey", "xapikey", "xsignature", "xhmacsignature", "md5sig", "signature",
        // customer personal data
        "email", "phone", "mobile", "firstname", "lastname", "fullname", "name",
        "address", "line1", "line2", "city", "state", "postalcode", "zip",
    };

    public static bool IsSensitiveKey(string key)
    {
        var s = new string(key.Where(c => c is not ('_' or '-' or ' ')).ToArray()).ToLowerInvariant();
        // any *token* (customer_token, paymentMethodToken...) or *secret* field
        return SensitiveKeys.Contains(s) || s.Contains("token") || s.Contains("secret");
    }
}
