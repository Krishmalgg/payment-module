using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Payments.Queries.GetPaymentStatus;
using PaymentModule.Application.Features.Payments.Webhooks;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;
using PaymentModule.Infrastructure.Gateways.Adapters;

namespace PaymentModule.Api.Controllers.V1;

[ApiController]
[Route("api/v1")]
public class GatewayOperationsController(IPaymentGatewayResolver gateways, IApplicationDbContext db,
    IEnumerable<IWebhookEventHandler> handlers, IMediator mediator) : ControllerBase
{
    [HttpGet("payment-gateways")]
    public IActionResult ListGateways() => Ok(new
    {
        defaultProvider = gateways.ResolveDefault().Provider,
        gateways = gateways.EnabledProviders.Select(gateways.Resolve).Select(g => new
        {
            g.Provider, currencies = g.SupportedCurrencies, supportsAddCard = g.SupportsCardSetup, g.SupportsPartialRefunds
        }).ToArray()
    });

    public record Approval(Guid TransactionId, string CustomerRef);
    public record Setup(string OrderId, string CustomerRef);

    [HttpPost("payments/transactions/complete")]
    public async Task<IActionResult> Complete(Approval input, CancellationToken ct)
    {
        var tx = await db.Transactions.AsNoTracking().SingleOrDefaultAsync(t => t.Id == input.TransactionId, ct);
        if (tx == null || tx.CustomerRef != input.CustomerRef || tx.Provider != "PAYPAL") return NotFound();
        return Ok(await mediator.Send(new GetPaymentStatusQuery(tx.OrderId, tx.CustomerRef), ct));
    }

    [HttpPost("payments/card-setups/complete")]
    public async Task<IActionResult> CompleteCard(Setup input, CancellationToken ct)
    {
        var card = await db.StoredCards.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(c => c.OrderId == input.OrderId, ct);
        if (card == null || card.CustomerRef != input.CustomerRef || card.Provider != "paypal") return NotFound();
        if (card.IsActive()) return Ok(new { status = "success" });
        if (card.Status != StoredCardStatus.Pending || gateways.Resolve(card.Provider) is not PayPalAdapter adapter)
            return BadRequest();
        var details = await adapter.CompleteSetup(card, ct);
        var result = new WebhookResult(true, WebhookEventType.CardSetup, PaymentStatus.Completed, card.OrderId, Card: details);
        return Ok(await handlers.Single(h => h.EventType == result.EventType).HandleAsync(result, card.Provider, ct));
    }
}
