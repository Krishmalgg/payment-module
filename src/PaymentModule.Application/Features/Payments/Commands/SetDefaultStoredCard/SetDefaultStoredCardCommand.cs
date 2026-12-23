using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Domain.Enums;

namespace PaymentModule.Application.Features.Payments.Commands.SetDefaultStoredCard;

/// <summary>
/// Makes an ACTIVE card of <paramref name="CustomerRef"/> their default. Returns false when the card
/// does not exist, belongs to someone else, or is not ACTIVE (the caller answers 404).
/// </summary>
public record SetDefaultStoredCardCommand(string CustomerRef, Guid CardId) : IRequest<bool>;

public class SetDefaultStoredCardCommandHandler : IRequestHandler<SetDefaultStoredCardCommand, bool>
{
    private readonly IApplicationDbContext _db;
    private readonly ILogger<SetDefaultStoredCardCommandHandler> _logger;

    public SetDefaultStoredCardCommandHandler(IApplicationDbContext db, ILogger<SetDefaultStoredCardCommandHandler> logger)
    {
        _db = db;
        _logger = logger;
    }

    public Task<bool> Handle(SetDefaultStoredCardCommand request, CancellationToken ct) =>
        _db.ExecuteStoredCardWriteAsync(token => UpdateCardAsync(request, token), ct);

    private async Task<bool> UpdateCardAsync(SetDefaultStoredCardCommand request, CancellationToken ct)
    {
        var activeCards = await _db.StoredCards
            .IgnoreQueryFilters()
            .Where(c => c.CustomerRef == request.CustomerRef && c.Status == StoredCardStatus.Active)
            .ToListAsync(ct);

        var card = activeCards.FirstOrDefault(c => c.Id == request.CardId);
        if (card is null)
        {
            _logger.LogWarning("Set-default refused: no ACTIVE stored card {CardId} for customer {CustomerRef}.",
                request.CardId, request.CustomerRef);
            return false;
        }

        if (card.IsDefault)
            return true;

        // Clear the old default and save first, so the one-default-per-user index never sees two.
        foreach (var other in activeCards.Where(c => c.IsDefault))
            other.ClearDefault();
        await _db.SaveChangesAsync(ct);

        card.MakeDefault();
        await _db.SaveChangesAsync(ct);


        _logger.LogInformation("Stored card {CardId} is now the default for customer {CustomerRef}.", card.Id, request.CustomerRef);
        return true;
    }
}
