using System.Text;

namespace PaymentModule.Api.Security;

/// <summary>
/// Validates requests to S2S controller actions using SecurityHeaderValidator.
///
/// Logging: never logs header values, the body or the signature — they carry the API key and
/// customer data. Method, path and the rejection reason are enough to diagnose a failure.
/// </summary>
public class NewS2SSecurityMiddleware
{
    private readonly RequestDelegate _next;
    private readonly SecurityHeaderValidator _validator;
    private readonly ILogger<NewS2SSecurityMiddleware> _logger;

    public NewS2SSecurityMiddleware(
        RequestDelegate next,
        SecurityHeaderValidator validator,
        ILogger<NewS2SSecurityMiddleware> logger)
    {
        _next      = next;
        _validator = validator;
        _logger    = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!S2SEndpoints.RequiresS2S(context))
        {
            await _next(context);
            return;
        }

        // Read body (EnableBuffering so the controller can re-read it)
        context.Request.EnableBuffering();
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        context.Request.Body.Position = 0;

        var method = context.Request.Method.ToUpperInvariant();
        var path   = (context.Request.PathBase + context.Request.Path + context.Request.QueryString).ToString();

        var result = _validator.Validate(
            payloadJson: body,
            xApiKey:     context.Request.Headers["x-api-key"].ToString(),
            xNonce:      context.Request.Headers["x-nonce"].ToString(),
            xTimestamp:  context.Request.Headers["x-timestamp"].ToString(),
            xSignature:  context.Request.Headers["x-signature"].ToString(),
            httpMethod:  method,
            requestPath: path,
            source:      "incoming-request");

        if (!result.IsValid)
        {
            _logger.LogWarning("[NewS2S] Rejected {Method} {Path} — {Reason}", method, path, result.Reason);
            context.Response.StatusCode  = 401;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync($"{{\"error\":\"Unauthorized\",\"reason\":\"{result.Reason}\"}}");
            return;
        }

        _logger.LogDebug("[NewS2S] Accepted {Method} {Path}", method, path);
        context.Request.Body.Position = 0;
        await _next(context);
    }
}
