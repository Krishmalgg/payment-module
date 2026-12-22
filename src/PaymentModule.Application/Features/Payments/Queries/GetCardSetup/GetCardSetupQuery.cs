using MediatR;
using Microsoft.EntityFrameworkCore;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Common.Mappings;
using PaymentModule.Contracts;
using PaymentModule.Contracts.Cards;
using PaymentModule.Domain.Enums;

namespace PaymentModule.Application.Features.Payments.Queries.GetCardSetup;

/// <summary>
/// The outcome of one add-card attempt, looked up by the OrderId the add-card response returned.
/// Null when the setup does not exist or belongs to another user (the caller answers 404).
///
/// Result (shared wire type <see cref="CardSetupStatusDto"/>):
///   Status: PENDING (notification not arrived yet), ADDED (succeeded), FAILED (see <see cref="CardSetupStatuses"/>).
///   ReplacedExisting: true when this setup replaced an older copy of the same card.
///   Card: the saved card while it is still ACTIVE; null when PENDING, FAILED, or since deleted/replaced.
/// </summary>
public record GetCardSetupQuery(string CustomerRef, string OrderId) : IRequest<CardSetupStatusDto?>;

public class GetCardSetupQueryHandler : IRequestHandler<GetCardSetupQuery, CardSetupStatusDto?>
{
    private readonly IApplicationDbContext _db;

    public GetCardSetupQueryHandler(IApplicationDbContext db) => _db = db;

    public async Task<CardSetupStatusDto?> Handle(GetCardSetupQuery request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.OrderId))
            return null;

        var card = await _db.StoredCards
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(c => c.OrderId == request.OrderId && c.CustomerRef == request.CustomerRef)
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (card is null)
            return null;

        var status = card.Status switch
        {
            StoredCardStatus.Pending => CardSetupStatuses.Pending,
            StoredCardStatus.Failed => CardSetupStatuses.Failed,
            // ACTIVE, or ACTIVE at some point and since deleted / replaced: the setup itself succeeded.
            _ => CardSetupStatuses.Added
        };

        var replacedExisting = await _db.StoredCards
            .IgnoreQueryFilters()
            .AnyAsync(c => c.CustomerRef == request.CustomerRef && c.ReplacedByCardId == card.Id, ct);

        var cardDto = card.IsActive()
            ? new CardSetupCardDto
            {
                Id = card.Id,
                CardNo = CardNumberMasking.Mask(card.CardNo),
                Brand = card.CardType ?? string.Empty,
                Expiry = card.CardExpiry ?? string.Empty,
                IsDefault = card.IsDefault
            }
            : null;

        return new CardSetupStatusDto { Status = status, ReplacedExisting = replacedExisting, Card = cardDto };
    }
}
