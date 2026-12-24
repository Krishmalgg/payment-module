namespace PaymentModule.Api.Security;

/// <summary>
/// Marks a callback that authenticates the request with the payment provider's own verification.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class ProviderWebhookAttribute : Attribute
{
}
