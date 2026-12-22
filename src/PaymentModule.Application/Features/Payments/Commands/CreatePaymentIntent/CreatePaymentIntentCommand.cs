using MediatR;
using PaymentModule.Contracts.Common;
using PaymentModule.Contracts.Payments;

namespace PaymentModule.Application.Features.Payments.Commands.CreatePaymentIntent;

// UserData and BillingAddress are the shared wire types from PaymentModule.Contracts.
// The server's reading of them (deprecated fields, refused raw tokens, name splitting)
// is in Features/Payments/Common/UserDataExtensions.cs.
//
// A saved card is paid with by its id only (UserData.PaymentMethodId), together with the
// command's Provider. Raw card tokens are refused.

public record CreatePaymentIntentCommand(
    decimal Amount,
    string Currency,
    Dictionary<string, string>? Metadata,
    string? IdempotencyKey,
    string? OrderId,
    UserData UserData,
    // Optional provider override ("payhere", "mock"). Falls back to the configured default.
    string? Provider = null
) : IRequest<InitiatePaymentResponse>
{
    /// <summary>
    /// Builds the command from the shared wire request (HTTP body or RabbitMQ message).
    /// An idempotency key sent as a header wins over one in the body.
    /// </summary>
    public static CreatePaymentIntentCommand FromRequest(InitiatePaymentRequest request, string? headerIdempotencyKey = null) =>
        new(
            request.Amount,
            request.Currency,
            request.Metadata,
            !string.IsNullOrWhiteSpace(headerIdempotencyKey) ? headerIdempotencyKey : request.IdempotencyKey,
            request.OrderId,
            // Missing userData is refused by the handler ("CustomerRef is required").
            request.UserData ?? new UserData(),
            request.Provider);
}
