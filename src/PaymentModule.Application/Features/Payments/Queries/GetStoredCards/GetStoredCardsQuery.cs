using PaymentModule.Contracts.Cards;
using MediatR;

namespace PaymentModule.Application.Features.Payments.Queries.GetStoredCards;

/// <param name="CustomerRef">Whose cards to list.</param>
/// <param name="Provider">
/// Optional gateway filter ("payhere", "paypal"). When the customer has chosen a gateway,
/// pass it so only cards that gateway can charge are offered. Null lists every gateway's cards.
/// </param>
public record GetStoredCardsQuery(string CustomerRef, string? Provider = null) : IRequest<List<StoredCardDto>>;
