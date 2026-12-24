using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Common.Mappings;
using PaymentModule.Application.Features.Payments.Common;
using PaymentModule.Contracts.Cards;
using PaymentModule.Contracts.Common;
using PaymentModule.Domain.Common;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;

namespace PaymentModule.Application.Features.Payments.Commands.AddCard;

public record AddCardCommand(
    string CustomerRef,
    string? OrderId = null,
    // Optional provider override ("payhere", "mock"). Falls back to the configured default.
    string? Provider = null,
    // Optional customer details, in the same shape as checkout's userData. Gateways that
    // show a form (PayHere) pre-fill it from these. Absent: the card setup is started
    // without customer details, as before.
    UserData? UserData = null,
    // Optional free-form values passed to the gateway.
    Dictionary<string, string>? Metadata = null
) : IRequest<AddCardResponse>
{
    /// <summary>
    /// Builds the command from the shared wire request (HTTP body or RabbitMQ message).
    /// The customer is read from customerRef, then userData.customerRef. The old userId name is
    /// not accepted. Any string up to <see cref="CustomerReference.MaxLength"/> characters.
    /// </summary>
    public static AddCardCommand FromRequest(AddCardRequest request)
    {
        var customerRef = FirstNonBlank(request.CustomerRef, request.UserData?.ResolveCustomerRef());

        return new AddCardCommand(
            CustomerReference.Normalize(customerRef), request.OrderId, request.Provider, request.UserData, request.Metadata);
    }

    private static string? FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

public class AddCardCommandHandler : IRequestHandler<AddCardCommand, AddCardResponse>
{
    private readonly IApplicationDbContext _context;
    private readonly IPaymentGatewayResolver _gateways;
    private readonly ILogger<AddCardCommandHandler> _logger;

    public AddCardCommandHandler(
        IApplicationDbContext context,
        IPaymentGatewayResolver gateways,
        ILogger<AddCardCommandHandler> logger)
    {
        _context = context;
        _gateways = gateways;
        _logger = logger;
    }

    public async Task<AddCardResponse> Handle(AddCardCommand request, CancellationToken cancellationToken)
    {
        var gateway = _gateways.ResolveForNewOperation(request.Provider);

        var orderId = !string.IsNullOrWhiteSpace(request.OrderId)
            ? request.OrderId
            : "CARD_" + Guid.NewGuid().ToString("N").ToUpperInvariant()[..12];

        if (!gateway.SupportsCardSetup)
            throw new ArgumentException("Card setup is disabled for this provider.");
        var existing = await _context.ExecuteStoredCardWriteAsync(
            ct => ReserveSetupAsync(request, orderId, gateway.Provider, ct), cancellationToken);
        if (existing is not null && string.IsNullOrWhiteSpace(request.Provider))
            gateway = _gateways.ResolveForNewOperation(existing.Provider);

        // A PayHere form is generated locally and can be rebuilt for the same pending setup.
        // Other adapters may create a new setup remotely, so their retries poll the existing setup.
        if (existing is not null && (existing.Status != StoredCardStatus.Pending || !gateway.CanRebuildCardSetupAction))
            return new AddCardResponse { Success = true, Provider = gateway.Provider, Action = CheckoutAction.None.ToWire(), OrderId = orderId };

        // 2. Start the provider's tokenisation flow.
        //    The command's CustomerRef is the owner the card is stored against, so it always
        //    wins over the one inside UserData.
        var metadata = CustomerMetadata.Build(request.UserData, orderId, request.Metadata);

        if (metadata.TryGetValue("user_id", out var sentRef) && sentRef != request.CustomerRef)
        {
            _logger.LogWarning(
                "AddCard userData.customerRef {SentRef} does not match customerRef {CustomerRef}; using customerRef.",
                sentRef, request.CustomerRef);
        }

        // Gateway-facing key stays "user_id": adapters echo it back (PayHere custom_1).
        metadata["user_id"] = request.CustomerRef;

        var setup = await gateway.InitiateCardSetup(orderId, metadata, cancellationToken);

        _logger.LogInformation(
            "Card setup started with {Provider} for customer {CustomerRef}. OrderId: {OrderId}, Action: {Action}",
            setup.Provider, request.CustomerRef, orderId, setup.Action);

        return new AddCardResponse
        {
            Success = true,
            Provider = setup.Provider,
            Action = setup.Action.ToWire(),
            OrderId = orderId,
            Url = setup.Url,
            Fields = setup.Fields
        };
    }

    private async Task<StoredCard?> ReserveSetupAsync(
        AddCardCommand request, string orderId, string provider, CancellationToken ct)
    {
        var existing = await _context.StoredCards.IgnoreQueryFilters().AsNoTracking()
            .Where(card => card.CustomerRef == request.CustomerRef && card.OrderId == orderId)
            .OrderByDescending(card => card.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (existing is null)
        {
            _context.StoredCards.Add(new StoredCard(Guid.NewGuid(), request.CustomerRef, orderId, provider));
            await _context.SaveChangesAsync(ct);
        }
        else if (!string.IsNullOrWhiteSpace(request.Provider)
                 && !string.Equals(existing.Provider, provider, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("This card setup already belongs to another provider.");
        }

        return existing;
    }
}
