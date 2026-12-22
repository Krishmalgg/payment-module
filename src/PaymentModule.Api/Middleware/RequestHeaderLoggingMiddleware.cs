using Microsoft.AspNetCore.Http;

namespace PaymentModule.Api.Middleware;

/// <summary>
/// Logs incoming request headers at Debug level (off in production, where the minimum level is
/// Information). Credentials and signatures are masked even then: logs are read by more people,
/// and kept longer, than the secrets they would expose.
/// </summary>
public class RequestHeaderLoggingMiddleware
{
    private static readonly HashSet<string> SensitiveHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "x-api-key", "x-signature", "x-hmac-signature", "authorization",
        "proxy-authorization", "cookie", "set-cookie",
    };

    private readonly RequestDelegate _next;
    private readonly ILogger<RequestHeaderLoggingMiddleware> _logger;

    public RequestHeaderLoggingMiddleware(RequestDelegate next, ILogger<RequestHeaderLoggingMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("[Header Logger] Incoming request {Method} {Path}", context.Request.Method, context.Request.Path);
            foreach (var header in context.Request.Headers)
                _logger.LogDebug("[Header Logger] {Header}: {Value}", header.Key, MaskHeader(header.Key, header.Value.ToString()));
        }

        await _next(context);
    }

    /// <summary>The value to log for a header: "***" for credentials and signatures.</summary>
    public static string MaskHeader(string name, string value) =>
        SensitiveHeaders.Contains(name) ? "***" : value;
}
