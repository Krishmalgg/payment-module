namespace PaymentModule.Domain.ValueObjects;

/// <param name="IsPending">
/// The gateway accepted the refund but reports the outcome later (by webhook). Only meaningful
/// with <paramref name="IsSuccess"/> true. Gateways that answer at once leave it false.
/// </param>
public record RefundResult(
    bool IsSuccess,
    string Status,
    string? ProviderRefundId,
    string? ErrorMessage,
    bool IsPending = false,
    bool IsOutcomeUnknown = false
);
