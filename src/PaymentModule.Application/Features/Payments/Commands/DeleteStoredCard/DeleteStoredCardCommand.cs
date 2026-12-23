using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Common.Mappings;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;

namespace PaymentModule.Application.Features.Payments.Commands.DeleteStoredCard;

/// <summary>
/// Soft-deletes a saved card of <paramref name="CustomerRef"/>. Returns false when the card does not
/// exist or belongs to someone else (the caller answers 404 either way, so other users' card
/// ids are never confirmed). Deleting an already deleted card returns true.
/// </summary>
public record DeleteStoredCardCommand(string CustomerRef, Guid CardId) : IRequest<bool>;

public class DeleteStoredCardCommandHandler : IRequestHandler<DeleteStoredCardCommand, bool>
{
    private readonly IApplicationDbContext _db;
    private readonly ILogger<DeleteStoredCardCommandHandler> _logger;

    public DeleteStoredCardCommandHandler(IApplicationDbContext db, ILogger<DeleteStoredCardCommandHandler> logger)
    {
        _db = db;
        _logger = logger;
    }

    public Task<bool> Handle(DeleteStoredCardCommand request, CancellationToken ct) =>
        _db.ExecuteStoredCardWriteAsync(token => UpdateCardAsync(request, token), ct);

    private async Task<bool> UpdateCardAsync(DeleteStoredCardCommand request, CancellationToken ct)
    {
        // The card itself plus the user's ACTIVE cards (candidates for the new default).
        var cards = await _db.StoredCards
            .IgnoreQueryFilters()
            .Where(c => c.CustomerRef == request.CustomerRef
                        && (c.Id == request.CardId || c.Status == StoredCardStatus.Active))
            .ToListAsync(ct);

        var card = cards.FirstOrDefault(c => c.Id == request.CardId);
        if (card is null)
        {
            _logger.LogWarning("Delete refused: stored card {CardId} not found for customer {CustomerRef}.",
                request.CardId, request.CustomerRef);
            return false;
        }

        if (card.Status == StoredCardStatus.Deleted)
        {
            _logger.LogInformation("Stored card {CardId} was already deleted.", card.Id);
            return true;
        }

        card.Delete();
        // Saved before a new default is set, so the one-default-per-user index never sees two.
        await _db.SaveChangesAsync(ct);

        // Keep a default whenever the user still has an ACTIVE card: the newest one takes over.
        var remaining = cards.Where(c => c.IsActive()).ToList();
        StoredCard? newDefault = null;
        if (remaining.Count > 0 && !remaining.Any(c => c.IsDefault))
        {
            newDefault = remaining.OrderByDescending(c => c.CreatedAt).First();
            newDefault.MakeDefault();
            await _db.SaveChangesAsync(ct);
        }


        _logger.LogInformation(
            "Stored card {CardId} ({Masked}) deleted for customer {CustomerRef}. New default: {NewDefault}",
            card.Id, CardNumberMasking.Mask(card.CardNo), request.CustomerRef, newDefault?.Id.ToString() ?? "(unchanged)");

        return true;
    }
}
