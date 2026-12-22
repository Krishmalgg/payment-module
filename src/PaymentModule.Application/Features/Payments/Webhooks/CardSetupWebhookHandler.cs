using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Common.Mappings;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;

namespace PaymentModule.Application.Features.Payments.Webhooks;

/// <summary>
/// Activates a StoredCard once a provider confirms tokenisation succeeded.
/// </summary>
public class CardSetupWebhookHandler : IWebhookEventHandler
{
    private readonly IApplicationDbContext _dbContext;
    private readonly ILogger<CardSetupWebhookHandler> _logger;

    public WebhookEventType EventType => WebhookEventType.CardSetup;

    public CardSetupWebhookHandler(
        IApplicationDbContext dbContext,
        ILogger<CardSetupWebhookHandler> logger)
    {
        _dbContext = dbContext;
        _logger = logger;
    }

    public async Task<object> HandleAsync(WebhookResult result, string provider, CancellationToken ct)
    {
        // Unverified = not from the provider. Refuse it before reading or changing anything:
        // failing the setup here (as this once did) let anyone who knew a setup's order id
        // kill a customer's pending card. The genuine notification still completes it.
        if (!result.SignatureValid)
        {
            _logger.LogError("[SECURITY] Unverified {Provider} card setup webhook for order {OrderId} refused. No record changed.",
                provider, result.OrderId);
            return new { status = "error", message = "Signature mismatch" };
        }

        // Untracked first look: just enough to route and validate the notification.
        var setup = await _dbContext.StoredCards
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(c => c.OrderId == result.OrderId)
            .Select(c => new { c.Id, c.CustomerRef, c.Provider })
            .FirstOrDefaultAsync(ct);

        if (setup is null)
        {
            // Unlike payments there is no create-on-the-fly path here: a card can only
            // be activated against a setup we ourselves started.
            _logger.LogWarning("StoredCard not found for OrderId {OrderId}.", result.OrderId);
            return new { status = "error", message = "Record not found" };
        }

        // A card setup started with one gateway can only be completed by that gateway.
        // Anything else is a misrouted or forged notification: refuse it without touching the card.
        if (!string.Equals(setup.Provider, provider, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError(
                "[SECURITY] Card setup {OrderId} belongs to {CardProvider} but a {Provider} webhook tried to complete it.",
                result.OrderId, setup.Provider, provider);
            return new { status = "error", message = "Provider mismatch" };
        }

        // Everything below changes this user's cards (activation, duplicates, default), so it runs
        // in one transaction holding the user's card rows, after any concurrent change has committed.
        await using var tx = await _dbContext.Database.BeginTransactionAsync(ct);
        await _dbContext.LockStoredCardsForUpdateAsync(setup.CustomerRef, ct);

        // This setup's card plus the user's ACTIVE cards (possible duplicates, current default).
        var cards = await _dbContext.StoredCards
            .IgnoreQueryFilters()
            .Where(c => c.CustomerRef == setup.CustomerRef
                        && (c.Id == setup.Id || c.Status == StoredCardStatus.Active))
            .ToListAsync(ct);

        var storedCard = cards.Single(c => c.Id == setup.Id);

        if (storedCard.IsActive())
        {
            _logger.LogWarning("Duplicate card setup webhook for {OrderId}; already ACTIVE.", result.OrderId);
            return new { status = "success", message = "Card already registered" };
        }

        // The owner deleted the card before the notification arrived (or it was already replaced).
        // Never bring it back: acknowledge so the provider stops retrying.
        if (storedCard.IsRemoved())
        {
            _logger.LogWarning("Card setup webhook for {OrderId} ignored; stored card {CardId} is {Status}.",
                result.OrderId, storedCard.Id, storedCard.Status);
            return new { status = "success", message = "Card no longer saved" };
        }

        if (result.Status == PaymentStatus.Completed && result.Card?.Token is { Length: > 0 })
        {
            _logger.LogInformation("Card registered for Order {OrderId}. Card {CardId}, Masked: {Masked}",
                result.OrderId, storedCard.Id, CardNumberMasking.Mask(result.Card.MaskedNumber));

            storedCard.Activate(
                result.Card.Token,
                result.Card.HolderName ?? string.Empty,
                result.Card.MaskedNumber ?? string.Empty,
                result.Card.Expiry ?? string.Empty,
                result.Card.Brand ?? string.Empty);

            // The card number is typed on the provider's page, so a repeat of an already saved
            // card can only be spotted now. The new card (fresh token) wins; older copies retire.
            var replaced = cards
                .Where(c => c.Id != storedCard.Id && c.IsActive() && c.IsSameCardAs(storedCard))
                .ToList();

            foreach (var old in replaced)
            {
                old.MarkAsDuplicateOf(storedCard.Id);
                _logger.LogInformation(
                    "Stored card {OldCardId} ({Masked}) replaced by the same card saved again as {NewCardId}.",
                    old.Id, CardNumberMasking.Mask(old.CardNo), storedCard.Id);
            }

            // Saved before the default is set, so the one-default-per-user index never sees two.
            await _dbContext.SaveChangesAsync(ct);

            // The user's first card becomes the default, and so does a card replacing the default.
            if (!cards.Any(c => c.IsActive() && c.IsDefault))
            {
                storedCard.MakeDefault();
                await _dbContext.SaveChangesAsync(ct);
            }
        }
        else
        {
            _logger.LogWarning("Card setup failed for Order {OrderId}. Status={Status} (raw={Raw})",
                result.OrderId, result.Status, result.RawStatus);
            storedCard.MarkAsFailed();
            await _dbContext.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);
        return new { status = "success" };
    }
}
