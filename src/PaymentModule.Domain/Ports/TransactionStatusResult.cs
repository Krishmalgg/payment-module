using PaymentModule.Domain.Enums;

namespace PaymentModule.Domain.Ports;

/// <summary>
/// The answer to "what does the provider think happened to this order?", obtained by
/// querying the provider directly rather than waiting for it to notify us.
///
/// Deliberately a separate type from <see cref="WebhookResult"/>: a notification is
/// pushed and must be signature-verified, whereas this is pulled over an already
/// authenticated API call. Conflating them would put a meaningless SignatureValid
/// flag on a query result.
/// </summary>
/// <param name="Found">
/// False means the provider has NO record of this order. That is meaningful, not an
/// error: it means no money moved, so the order can safely be closed as abandoned
/// once it is old enough.
/// </param>
public record TransactionStatusResult(
    bool Found,
    PaymentStatus Status,
    string OrderId,
    string? ProviderReference = null,
    decimal? Amount = null,
    string? Currency = null,
    string? RawStatus = null,
    string? ErrorMessage = null
)
{
    /// <summary>The provider has no record of this order — nothing was charged.</summary>
    public static TransactionStatusResult NotFound(string orderId) =>
        new(false, PaymentStatus.Unknown, orderId);

    /// <summary>The query itself failed (network, auth, malformed response). Status is unknown; try again later.</summary>
    public static TransactionStatusResult Failed(string orderId, string error) =>
        new(false, PaymentStatus.Unknown, orderId, ErrorMessage: error);

    /// <summary>True when the provider gave a definite, final answer we can act on.</summary>
    public bool IsTerminal => Found && Status is
        PaymentStatus.Completed or
        PaymentStatus.Failed or
        PaymentStatus.Cancelled or
        PaymentStatus.Chargeback or
        PaymentStatus.Refunded;

    /// <summary>
    /// Converts a query answer into the same shape a notification produces, so the
    /// existing webhook handler can apply it — one code path for "how a payment
    /// reaches a terminal state", whether we were told or we asked.
    /// SignatureValid is true because the data came from an authenticated API call.
    /// </summary>
    public WebhookResult ToWebhookResult() => new(
        SignatureValid: true,
        EventType: WebhookEventType.Payment,
        Status: Status,
        OrderId: OrderId,
        ProviderReference: ProviderReference,
        Amount: Amount,
        Currency: Currency,
        RawStatus: RawStatus);
}
