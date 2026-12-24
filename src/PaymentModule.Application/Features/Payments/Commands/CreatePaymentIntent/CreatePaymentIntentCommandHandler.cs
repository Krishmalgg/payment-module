using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Common.Mappings;
using PaymentModule.Application.Features.Payments.Common;
using PaymentModule.Contracts.Common;
using PaymentModule.Contracts.Payments;
using PaymentModule.Domain.Common;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;
using PaymentModule.Domain.ValueObjects;

namespace PaymentModule.Application.Features.Payments.Commands.CreatePaymentIntent;

public class CreatePaymentIntentCommandHandler
    : IRequestHandler<CreatePaymentIntentCommand, InitiatePaymentResponse>
{
    private readonly IPaymentGatewayResolver _gateways;
    private readonly IApplicationDbContext _dbContext;
    private readonly ILogger<CreatePaymentIntentCommandHandler> _logger;

    public CreatePaymentIntentCommandHandler(
        IPaymentGatewayResolver gateways,
        IApplicationDbContext dbContext,
        ILogger<CreatePaymentIntentCommandHandler> logger)
    {
        _gateways = gateways;
        _dbContext = dbContext;
        _logger = logger;
    }

    public async Task<InitiatePaymentResponse> Handle(
        CreatePaymentIntentCommand request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.OrderId))
            throw new ArgumentException("OrderId is required");

        // userData.customerRef identifies the customer (the old userId name is not accepted).
        if (request.UserData is null)
            throw new ArgumentException("UserData is required");

        var user = request.UserData;
        var customerRef = CustomerReference.Normalize(user.ResolveCustomerRef(), "UserData.CustomerRef");

        // Saved cards are paid with by id only. A raw token would be charged without any check
        // of who owns it or whether it was deleted, so it is refused outright.
        if (user.HasRawToken())
            throw new ArgumentException(
                "Raw card tokens are not accepted. To pay with a saved card, send UserData.PaymentMethodId " +
                "(the card's id from GET /payments/stored-cards) and Provider.");

        // A stored card decides the gateway: its token only works with the gateway that
        // issued it. Load it first so the gateway is chosen from the card, not the request.
        var storedCard = await FindStoredCardAsync(user, customerRef, cancellationToken);

        // Which provider handles this payment. No hardcoded provider name anywhere below.
        var gateway = ResolveGateway(request.Provider, storedCard);

        // Each gateway accepts its own set of currencies (PayPal has no LKR, for example),
        // so this can only be checked once the gateway is known.
        if (!gateway.SupportsCurrency(request.Currency))
            throw new ArgumentException(
                $"{gateway.Provider} does not accept {request.Currency.ToUpperInvariant()}. " +
                $"Accepted: {string.Join(", ", gateway.SupportedCurrencies)}");

        // The token only ever comes from our own database, for a card this user owns.
        var token = storedCard?.CustomerToken;

        var metadata = CustomerMetadata.Build(user, request.OrderId, request.Metadata);

        var displayName = user.ResolveDisplayName();
        if (string.IsNullOrWhiteSpace(displayName))
            throw new ArgumentException("A customer name is required (FirstName/LastName or FullName)");

        // --- PRE-PERSISTENCE (avoid the webhook-arrives-first race) ---
        var transaction = new Transaction(
            Guid.NewGuid(),
            request.OrderId!,
            customerRef,
            request.Amount,
            request.Currency,
            gateway.Provider.ToUpperInvariant(),
            displayName,
            user.Email);

        try
        {
            _dbContext.Transactions.Add(transaction);
            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Transaction {OrderId} pre-registered as PENDING.", transaction.OrderId);
        }
        catch (DbUpdateException)
        {
            _dbContext.Transactions.Remove(transaction);
            var existing = await _dbContext.Transactions.AsNoTracking()
                .SingleOrDefaultAsync(t => t.OrderId == request.OrderId, cancellationToken);
            if (existing is null) throw;
            if (!string.Equals(existing.CustomerRef, customerRef, StringComparison.Ordinal)
                || existing.Amount != request.Amount
                || !string.Equals(existing.Currency, request.Currency, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(existing.Provider, gateway.Provider, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("This order already exists with different payment details.");

            var status = Enum.TryParse<PaymentStatus>(existing.Status, ignoreCase: true, out var parsedStatus)
                ? parsedStatus : PaymentStatus.Pending;
            return new InitiatePaymentResponse
            {
                TransactionId = existing.Id.ToString(),
                OrderId = existing.OrderId,
                Provider = gateway.Provider,
                Url = status == PaymentStatus.Pending ? existing.ApprovalUrl : null,
                Action = status == PaymentStatus.Pending && existing.ApprovalUrl != null
                    ? CheckoutAction.Redirect.ToWire() : CheckoutAction.None.ToWire(),
                Status = status.ToWire()
            };
        }

        var result = await gateway.CreatePaymentIntent(
            new TransactionId(transaction.Id),
            new Money(request.Amount, request.Currency),
            metadata,
            cancellationToken,
            token);

        if (result.ProviderOrderId is { } remoteId)
        {
            transaction.AttachOrder(remoteId, result.Url);
            if (result.Status == PaymentStatus.Completed && result.ProviderReference is { } capture)
                transaction.MarkAsCompleted(capture, request.Amount, request.Currency);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        if (result.Status == PaymentStatus.Failed)
        {
            transaction.MarkAsFailed();
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        _logger.LogInformation(
            "Gateway {Provider} returned action={Action} status={Status} for Order {OrderId}",
            result.Provider, result.Action, result.Status, request.OrderId);

        return new InitiatePaymentResponse
        {
            TransactionId = transaction.Id.ToString(),
            OrderId = transaction.OrderId,
            Provider = result.Provider,
            Action = result.Action.ToWire(),
            Status = result.Status.ToWire(),
            Url = result.Url,
            Fields = result.Fields
        };
    }

    /// <summary>
    /// Picks the gateway. With a stored card the request must name the card's own provider:
    /// a missing or different one is refused rather than silently overridden, because the
    /// customer chose a gateway and should be told their card cannot be used with it.
    /// </summary>
    private IPaymentGateway ResolveGateway(string? requestedProvider, StoredCard? storedCard)
    {
        if (storedCard is null)
            return _gateways.ResolveForNewOperation(requestedProvider);

        if (string.IsNullOrWhiteSpace(requestedProvider))
            throw new ArgumentException(
                $"Provider is required when paying with a saved card (stored card {storedCard.Id} uses {storedCard.Provider}).");

        if (!string.Equals(requestedProvider.Trim(), storedCard.Provider, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Stored card {storedCard.Id} was saved with {storedCard.Provider} and cannot be charged through {requestedProvider}.");
        }

        return _gateways.ResolveForNewOperation(storedCard.Provider);
    }

    /// <summary>
    /// Loads the stored card named by PaymentMethodId, for THIS user only.
    /// Scoping the lookup by CustomerRef is what stops one user charging another user's card.
    /// Returns null when the request does not use a stored card.
    /// </summary>
    private async Task<StoredCard?> FindStoredCardAsync(
        UserData user,
        string customerRef,
        CancellationToken ct)
    {
        if (user.PaymentMethodId is not { } cardId)
            return null;

        var card = await _dbContext.StoredCards
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(c => c.Id == cardId && c.CustomerRef == customerRef && c.Status == "ACTIVE", ct);

        if (card is null)
        {
            throw new ArgumentException(
                $"Stored card {cardId} was not found, is not active, or does not belong to this user.");
        }

        return card;
    }
}
