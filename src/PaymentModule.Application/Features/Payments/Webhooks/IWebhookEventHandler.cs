using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;

namespace PaymentModule.Application.Features.Payments.Webhooks;

/// <summary>
/// Handles one kind of provider notification.
///
/// Handlers declare the event type they serve, exactly as gateway adapters declare
/// their provider name, so the dispatcher never holds a hardcoded list. Adding
/// refund webhooks later means adding one class and registering it.
///
/// SECURITY CONTRACT — read before writing a new handler:
/// A handler is also invoked when <see cref="WebhookResult.SignatureValid"/> is false. Nothing
/// in such a payload is true — status, amounts, card details — so the ONLY thing it may do is
/// flag the record for review (e.g. a PENDING payment → SUSPICIOUS, which alerts the main
/// server). It must never apply the payload's outcome, create a record, fail a record, or
/// make the record final: a forged notice must not stop the genuine one, which arrives
/// signed later (webhook or reconciliation), from settling it.
/// </summary>
public interface IWebhookEventHandler
{
    /// <summary>The event type this handler serves.</summary>
    WebhookEventType EventType { get; }

    /// <summary>
    /// Applies an already-verified-and-translated notification.
    /// </summary>
    /// <param name="result">Parsed notification. Check SignatureValid before trusting it.</param>
    /// <param name="provider">Canonical provider key, e.g. "payhere".</param>
    Task<object> HandleAsync(WebhookResult result, string provider, CancellationToken ct);
}
