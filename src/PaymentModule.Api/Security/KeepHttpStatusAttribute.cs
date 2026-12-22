namespace PaymentModule.Api.Security;

/// <summary>
/// Opt-in for <see cref="S2SResponseSigningFilter"/>: keep the action's HTTP status code
/// (204, 404...) instead of the legacy behaviour of always answering 200 with the envelope.
/// A 204 is sent without a body; its security headers are still added.
///
/// Older endpoints do not carry this attribute, so their responses are unchanged.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class KeepHttpStatusAttribute : Attribute
{
}
