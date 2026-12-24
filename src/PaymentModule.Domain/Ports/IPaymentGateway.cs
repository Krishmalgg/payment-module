using PaymentModule.Domain.ValueObjects;

namespace PaymentModule.Domain.Ports;

/// <summary>
/// Provider-neutral payment gateway contract.
///
/// Implementations translate between this vocabulary and one provider's API. No
/// provider-specific term, status code or field name may appear in this interface
/// or in the types it returns — that is the whole point of the port.
/// </summary>
public interface IPaymentGateway
{
    /// <summary>
    /// Canonical lowercase provider key — "payhere", "paypal", "stripe", "mock".
    /// The adapter names itself so registration and routing never hardcode a list.
    /// </summary>
    string Provider { get; }

    /// <summary>
    /// Whether this provider accepts a refund for less than the full captured amount, and more
    /// than one refund against the same payment. Defaults to false; an adapter overrides it only
    /// once the provider's rules are confirmed.
    /// </summary>
    bool SupportsCardSetup => true;

    Task<RefundResult> RefundOperationAsync(Guid operationId, string reference, decimal? amount,
        string currency, string description, CancellationToken ct) =>
        RefundAsync(reference, amount, currency, description, ct);

    bool SupportsPartialRefunds => false;

    /// <summary>True if rebuilding a pending setup's checkout form does not create any provider-side operation.</summary>
    bool CanRebuildCardSetupAction => false;

    /// <summary>
    /// ISO 4217 codes this provider accepts (upper case). Gateways differ (PayPal has no LKR,
    /// for example), so each adapter declares its own list and a payment is checked against
    /// the gateway that will actually take it. Deliberately has no default: a new adapter
    /// must state what it supports rather than silently accept everything.
    /// </summary>
    IReadOnlyCollection<string> SupportedCurrencies { get; }

    /// <summary>Whether <paramref name="currency"/> is in <see cref="SupportedCurrencies"/>, ignoring case.</summary>
    bool SupportsCurrency(string? currency) =>
        !string.IsNullOrWhiteSpace(currency)
        && SupportedCurrencies.Contains(currency.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Starts a payment. When <paramref name="paymentMethodToken"/> is supplied the
    /// adapter may charge the saved card immediately instead of returning a checkout action.
    /// </summary>
    Task<PaymentIntentResult> CreatePaymentIntent(
        TransactionId id,
        Money amount,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken ct,
        string? paymentMethodToken = null);

    /// <summary>
    /// Starts a card tokenisation flow (PayHere preapproval / Stripe SetupIntent / PayPal vault).
    /// </summary>
    Task<CardSetupResult> InitiateCardSetup(
        string orderId,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken ct);

    /// <summary>
    /// Verifies and parses a provider notification into neutral terms.
    /// Signature verification MUST happen inside the adapter.
    /// </summary>
    Task<WebhookResult> HandleWebhook(
        string payload,
        IDictionary<string, string> headers,
        CancellationToken ct);

    /// <summary>
    /// Asks the provider what actually happened to an order, instead of waiting to be told.
    ///
    /// This is what makes lost notifications survivable: a webhook that never arrives
    /// (dead tunnel, restart, provider outage) leaves a payment stuck forever unless
    /// something can go and ask. Implementations must distinguish "provider has no
    /// record" from "the query failed" — see <see cref="TransactionStatusResult.Found"/>.
    /// </summary>
    Task<TransactionStatusResult> GetTransactionStatus(
        string orderId,
        CancellationToken ct);

    /// <summary>
    /// Refunds a captured payment. A null <paramref name="amount"/> means a full refund.
    /// </summary>
    Task<RefundResult> RefundAsync(
        string providerRefId,
        decimal? amount,
        string currency,
        string description,
        CancellationToken ct);
}
