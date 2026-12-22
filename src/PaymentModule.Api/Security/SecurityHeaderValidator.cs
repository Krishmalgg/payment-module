using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PaymentModule.Api.Security;

/// <summary>
/// Validates the S2S security headers on an incoming request.
/// Mirrors PaymentModule.Client.Security — adapted for the Payment Server, which accepts
/// several API keys and HMAC secrets (rotation).
///
/// Checks, in this order:
///   1. API key        — the caller is known (constant-time compare)
///   2. Timestamp      — within ±TimestampWindowSeconds of now, for EVERY method (GET/DELETE too)
///   3. HMAC signature — over METHOD + PATH+QUERY + TIMESTAMP + NONCE + BODY, nothing else
///   4. Nonce          — never seen before; remembered for as long as its timestamp is acceptable
///
/// Why this order: the nonce is recorded only after the signature checks out, so a caller
/// without the HMAC secret cannot fill the nonce memory. Why the nonce lives as long as the
/// window: a request is replayable exactly while its timestamp is still accepted; once that
/// passes, step 2 rejects it, so forgetting the nonce then is safe.
///
/// The old "payload + nonce + timestamp" signature is no longer accepted: it does not cover the
/// method or path, so a signed body could be sent to a different endpoint.
/// </summary>
public class SecurityHeaderValidator
{
    /// <summary>How far x-timestamp may be from the server clock, either way.</summary>
    public const int TimestampWindowSeconds = 30;

    private const int MaxNonceLength = 128;

    private readonly HmacSigner _hmacSigner;
    private readonly S2SSecurityOptions _options;
    private readonly ILogger<SecurityHeaderValidator> _logger;
    private readonly TimeProvider _time;

    // nonce → the unix-seconds timestamp it was signed with
    private readonly ConcurrentDictionary<string, long> _usedNonces = new(StringComparer.Ordinal);

    public SecurityHeaderValidator(
        HmacSigner hmacSigner,
        IOptions<S2SSecurityOptions> options,
        ILogger<SecurityHeaderValidator> logger,
        TimeProvider? timeProvider = null)
    {
        _hmacSigner = hmacSigner;
        _options = options.Value;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Validates all S2S security headers on an incoming request.
    /// </summary>
    /// <param name="payloadJson">Raw body exactly as received ("" for GET/DELETE).</param>
    /// <param name="httpMethod">HTTP method, part of the signed string.</param>
    /// <param name="requestPath">PathBase + Path + QueryString, part of the signed string.</param>
    /// <param name="source">Label used in log messages.</param>
    public ValidationResult Validate(
        string payloadJson,
        string xApiKey,
        string xNonce,
        string xTimestamp,
        string xSignature,
        string? httpMethod = null,
        string? requestPath = null,
        string source = "request")
    {
        try
        {
            // 1. API key
            if (!IsKnownApiKey(xApiKey))
            {
                _logger.LogWarning("[SecurityHeaderValidator] Invalid x-api-key for {Source}", source);
                return ValidationResult.Fail("Invalid API Key");
            }

            // 2. Timestamp — every method, not only POST/PUT/PATCH
            if (!long.TryParse(xTimestamp, out var timestamp))
                return ValidationResult.Fail("Missing or invalid x-timestamp");

            var now = _time.GetUtcNow().ToUnixTimeSeconds();
            if (Math.Abs(now - timestamp) > TimestampWindowSeconds)
            {
                _logger.LogWarning("[SecurityHeaderValidator] Stale x-timestamp for {Source} (off by {Diff}s)",
                    source, now - timestamp);
                return ValidationResult.Fail("Request timestamp expired");
            }

            if (string.IsNullOrEmpty(xNonce) || xNonce.Length > MaxNonceLength)
                return ValidationResult.Fail("Missing or invalid x-nonce");

            if (string.IsNullOrEmpty(httpMethod) || string.IsNullOrEmpty(requestPath))
                return ValidationResult.Fail("Validation error");

            // 3. HMAC over METHOD + PATH + TIMESTAMP + NONCE + BODY, with any configured secret
            var signatureOk = _options.HmacSecrets.Any(secret =>
                _hmacSigner.VerifySignature(httpMethod, requestPath, payloadJson,
                    xTimestamp, xNonce, xSignature, secret));

            if (!signatureOk)
            {
                // Never log the expected signature: it would be a valid signature for the
                // caller's own input, readable by anyone who can read the logs.
                _logger.LogWarning("[SecurityHeaderValidator] HMAC mismatch for {Source} {Method} {Path}",
                    source, httpMethod, requestPath);
                return ValidationResult.Fail("Invalid HMAC signature");
            }

            // 4. Nonce — atomic: of two identical requests racing, only one gets in
            if (!_usedNonces.TryAdd(xNonce, timestamp))
            {
                _logger.LogWarning("[SecurityHeaderValidator] Replayed nonce for {Source} {Method} {Path}",
                    source, httpMethod, requestPath);
                return ValidationResult.Fail("Duplicate nonce (replay detected)");
            }

            // Cleanup can run while the signature is checked. Confirm the request
            // is still current after reserving its nonce.
            if (_time.GetUtcNow().ToUnixTimeSeconds() - timestamp > TimestampWindowSeconds)
                return ValidationResult.Fail("Request timestamp expired");

            return ValidationResult.Ok();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SecurityHeaderValidator] Error validating {Source} headers", source);
            return ValidationResult.Fail("Validation error");
        }
    }

    /// <summary>Returns the number of tracked nonces, including any awaiting cleanup.</summary>
    public int ActiveNonceCount => _usedNonces.Count;

    internal void CleanupExpiredNonces()
    {
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        foreach (var entry in _usedNonces)
        {
            if (now - entry.Value > TimestampWindowSeconds)
                _usedNonces.TryRemove(entry);
        }
    }

    // ── Private ───────────────────────────────────────────────────────────────

    private bool IsKnownApiKey(string xApiKey)
    {
        if (string.IsNullOrEmpty(xApiKey)) return false;
        var provided = Encoding.UTF8.GetBytes(xApiKey);
        var known = false;
        foreach (var key in _options.ApiKeys)
        {
            if (string.IsNullOrEmpty(key)) continue;
            known |= CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), provided);
        }
        return known;
    }
}

/// <summary>Result of a security header validation check.</summary>
public sealed class ValidationResult
{
    public bool IsValid { get; }
    public string? Reason { get; }

    private ValidationResult(bool ok, string? reason) { IsValid = ok; Reason = reason; }

    public static ValidationResult Ok()             => new(true, null);
    public static ValidationResult Fail(string why) => new(false, why);
}
