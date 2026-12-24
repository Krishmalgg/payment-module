namespace PaymentModule.Api.Security;

/// <summary>
/// The endpoints only the main server may call. Requests to them must carry a valid
/// x-api-key + HMAC signature (NewS2SSecurityMiddleware), and only their responses are
/// signed (S2SResponseSigningFilter). Everything else — the public success/cancel pages,
/// health, and the provider webhooks — is neither checked nor signed, so the S2S API key
/// and signatures never go out on a public response.
/// </summary>
public static class S2SSecuredPaths
{
    private static readonly string[] Prefixes =
    [
        "/api/v1/payment-gateways",
        "/api/v1/payments/initiate",
        "/api/v1/payments/intents",
        "/api/v1/payments/add-card",
        "/api/v1/communication/add-card",
        "/api/v1/payments/refund",
        "/api/v1/payments/stored-cards",
        "/api/v1/payments/card-setups",
        "/api/v1/payments/transactions",
    ];

    public static bool IsSecured(PathString path) =>
        Prefixes.Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));
}
