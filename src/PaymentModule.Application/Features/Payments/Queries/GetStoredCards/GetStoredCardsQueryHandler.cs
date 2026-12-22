using PaymentModule.Contracts.Cards;
using MediatR;
using Microsoft.EntityFrameworkCore;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Common.Mappings;
using Microsoft.Extensions.Logging;

namespace PaymentModule.Application.Features.Payments.Queries.GetStoredCards;

public class GetStoredCardsQueryHandler : IRequestHandler<GetStoredCardsQuery, List<StoredCardDto>>
{
    private readonly IApplicationDbContext _dbContext;
    private readonly ILogger<GetStoredCardsQueryHandler> _logger;

    public GetStoredCardsQueryHandler(IApplicationDbContext dbContext, ILogger<GetStoredCardsQueryHandler> logger)
    {
        _dbContext = dbContext;
        _logger = logger;
    }

    public async Task<List<StoredCardDto>> Handle(GetStoredCardsQuery request, CancellationToken cancellationToken)
    {
        // Use IgnoreQueryFilters to bypass RLS and allow S2S access to any user's cards
        _logger.LogInformation("GetStoredCards request for customer: {CustomerRef}, Provider: {Provider}",
            request.CustomerRef, request.Provider ?? "(any)");

        var query = _dbContext.StoredCards
            .IgnoreQueryFilters()
            .Where(x => x.CustomerRef == request.CustomerRef && x.Status == "ACTIVE");

        // Providers are stored as canonical lowercase keys, so normalise the filter the same way.
        if (!string.IsNullOrWhiteSpace(request.Provider))
        {
            var provider = request.Provider.Trim().ToLowerInvariant();
            query = query.Where(x => x.Provider == provider);
        }

        // Default card first, then newest. Only ACTIVE cards are listed, so DELETED and
        // DUPLICATE cards never appear.
        var cards = await query
            .OrderByDescending(x => x.IsDefault)
            .ThenByDescending(x => x.CreatedAt)
            .Select(x => new StoredCardDto
            {
                Id = x.Id,
                Provider = x.Provider,
                CardHolderName = x.CardHolderName,
                CardNo = CardNumberMasking.Mask(x.CardNo), // Ensure we don't return full number if it was raw, but here it's decrypted
                CardExpiry = x.CardExpiry,
                Brand = x.CardType,
                IsDefault = x.IsDefault
            })
            .ToListAsync(cancellationToken);
        _logger.LogInformation("Fetched {Count} stored cards for customer {CustomerRef}", cards.Count, request.CustomerRef);

        return cards;
    }
}
