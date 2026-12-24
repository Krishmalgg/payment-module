using System.Text.Json;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using PaymentModule.Application.Features.Payments.Commands.CreatePaymentIntent;
using PaymentModule.Application.Features.Payments.Commands.AddCard;
using PaymentModule.Application.Features.Payments.Queries.GetStoredCards;
using PaymentModule.Application.Features.Payments.Commands.DeleteStoredCard;
using PaymentModule.Application.Features.Payments.Commands.SetDefaultStoredCard;
using PaymentModule.Application.Features.Payments.Queries.GetCardSetup;
using PaymentModule.Application.Features.Payments.Queries.GetPaymentStatus;
using PaymentModule.Api.Security;
using PaymentModule.Domain.Common;
using PaymentModule.Contracts.Cards;
using PaymentModule.Contracts.Payments;
using PaymentModule.Contracts.Refunds;
using PaymentModule.Application.Features.Refunds.Commands.ProcessRefund;

namespace PaymentModule.Api.Controllers.V1;

[ApiController]
[Asp.Versioning.ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/payments")]
public class PaymentsController : ControllerBase
{
    private readonly IMediator _mediator;
    private readonly ILogger<PaymentsController> _logger;

    public PaymentsController(
        IMediator mediator,
        ILogger<PaymentsController> logger)
    {
        _mediator = mediator;
        _logger = logger;
    }

    [HttpPost("initiate")]
    public async Task<IActionResult> CreateIntent(
        [FromBody] JsonElement body,
        [FromHeader(Name = "x-idempotency-key")] string? idempotencyKey,
        CancellationToken ct)
    {
        // Support two body shapes:
        // 1) The shared InitiatePaymentRequest JSON (PaymentModule.Contracts)
        // 2) Envelope JSON that contains a `Payload` property with the request inside
        InitiatePaymentRequest? request = null;
        //That line of code configures the JSON deserializer to ignore capital and lowercase letters when matching the JSON properties
        var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        try
        {
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("Payload", out var payload))
            {
                request = JsonSerializer.Deserialize<InitiatePaymentRequest>(payload.GetRawText(), jsonOptions);
            }
            else
            {
                request = JsonSerializer.Deserialize<InitiatePaymentRequest>(body.GetRawText(), jsonOptions);
            }
        }
        catch (JsonException ex)
        {
            return BadRequest(new { error = "Invalid request payload", details = ex.Message });
        }

        if (request == null)
        {
            return BadRequest(new { error = "Request body could not be deserialized to InitiatePaymentRequest" });
        }

        // The header idempotency key wins over one in the body.
        var command = CreatePaymentIntentCommand.FromRequest(request, idempotencyKey);

        // Ids only: the command carries the customer's name, email, phone and address.
        _logger.LogInformation("[CreateIntent] OrderId={OrderId} Provider={Provider}",
            request.OrderId, request.Provider ?? "(default)");

        var result = await _mediator.Send(command, ct);

        return Ok(result);
    }

    [HttpPost("add-card")]
    public async Task<IActionResult> AddCard([FromBody] AddCardRequest request, CancellationToken ct)
    {
        // customerRef is resolved and checked in FromRequest; a missing or bad one is a 400.
        var result = await _mediator.Send(AddCardCommand.FromRequest(request), ct);
        return Ok(result);
    }

    [HttpGet("stored-cards/{customerRef}")]
    public async Task<IActionResult> GetStoredCards(string customerRef, [FromQuery] string? provider = null)
    {
        if (!TryParseCustomer(customerRef, out var owner))
            return BadRequest(new { error = CustomerRefError });

        var cards = await _mediator.Send(new GetStoredCardsQuery(owner, provider));
        _logger.LogInformation("GetStoredCards returned {Count} cards for customer {CustomerRef}", cards.Count, owner);

        // Return raw payload here — `S2SResponseSigningFilter` will wrap & sign the response.
        return Ok(cards);
    }

    /// <summary>
    /// Soft-deletes a saved card. 204 when deleted (also when it already was), 404 when the card
    /// does not exist or belongs to another user.
    /// </summary>
    [HttpDelete("stored-cards/{cardId:guid}")]
    [KeepHttpStatus]
    public async Task<IActionResult> DeleteStoredCard(
        Guid cardId, [FromQuery] string? customerRef, CancellationToken ct)
    {
        if (!TryParseCustomer(customerRef, out var owner))
            return BadRequest(new { error = CustomerRefError });

        var found = await _mediator.Send(new DeleteStoredCardCommand(owner, cardId), ct);
        return found ? NoContent() : NotFound(new { error = "Stored card not found" });
    }

    /// <summary>
    /// Makes an ACTIVE saved card the user's default. 204 on success, 404 when the card does not
    /// exist, belongs to another user, or is not ACTIVE.
    /// </summary>
    [HttpPut("stored-cards/{cardId:guid}/default")]
    [KeepHttpStatus]
    public async Task<IActionResult> SetDefaultStoredCard(
        Guid cardId, [FromQuery] string? customerRef, CancellationToken ct)
    {
        if (!TryParseCustomer(customerRef, out var owner))
            return BadRequest(new { error = CustomerRefError });

        var found = await _mediator.Send(new SetDefaultStoredCardCommand(owner, cardId), ct);
        return found ? NoContent() : NotFound(new { error = "Stored card not found" });
    }

    /// <summary>
    /// Outcome of an add-card attempt, by the OrderId the add-card response returned:
    /// { status: PENDING | ADDED | FAILED, replacedExisting, card }. 404 for another user's setup.
    /// </summary>
    [HttpGet("card-setups/{orderId}")]
    [KeepHttpStatus]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetCardSetup(
        string orderId, [FromQuery] string? customerRef, CancellationToken ct)
    {
        if (!TryParseCustomer(customerRef, out var owner))
            return BadRequest(new { error = CustomerRefError });

        var setup = await _mediator.Send(new GetCardSetupQuery(owner, orderId), ct);
        return setup is not null ? Ok(setup) : NotFound(new { error = "Card setup not found" });
    }

    /// <summary>
    /// Where a payment stands now, for the main server to ask instead of waiting for the status
    /// event (e.g. RabbitMQ is down, or the customer pressed "refresh"). A PENDING payment is
    /// checked with its gateway first. 404 when the order does not exist or belongs to another
    /// customer.
    /// </summary>
    [HttpGet("transactions/{orderId}")]
    [KeepHttpStatus]
    public async Task<IActionResult> GetPaymentStatus(
        string orderId, [FromQuery] string? customerRef, CancellationToken ct)
    {
        if (!TryParseCustomer(customerRef, out var owner))
            return BadRequest(new { error = CustomerRefError });

        var status = await _mediator.Send(new GetPaymentStatusQuery(orderId, owner), ct);
        return status is not null ? Ok(status) : NotFound(new { error = "Payment not found" });
    }

    [HttpPost("refund")]
    public async Task<IActionResult> ProcessRefund(
        [FromBody] RefundRequest? request,
        CancellationToken ct)
    {
        if (request == null)
        {
            _logger.LogWarning("Refund rejected: request body is missing");
            return BadRequest(new { error = "Request body is required" });
        }

        try
        {
            _logger.LogInformation(
                "Received refund request. RefundId={RefundId} TransactionId={TransactionId} Amount={Amount}",
                request.RefundId, request.TransactionId, request.Amount?.ToString() ?? "FULL");

            if (string.IsNullOrEmpty(request.RefundId))
            {
                _logger.LogWarning("Refund rejected: refund_id is missing");
                return BadRequest(new { error = "refund_id is required" });
            }
            if (string.IsNullOrEmpty(request.TransactionId))
            {
                _logger.LogWarning("Refund rejected: transaction_id is missing (RefundId={RefundId})", request.RefundId);
                return BadRequest(new { error = "transaction_id is required" });
            }
            // customer_ref (the old user_id name is not accepted).
            var command = ProcessRefundCommand.FromRequest(request);
            if (string.IsNullOrEmpty(command.CustomerRef))
            {
                _logger.LogWarning("Refund rejected: customer_ref is missing (RefundId={RefundId})", request.RefundId);
                return BadRequest(new { error = "customer_ref is required" });
            }

            var result = await _mediator.Send(command, ct);

            if (result.IsSuccess)
            {
                return Ok(result);
            }
            else
            {
                return BadRequest(result);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing refund request");
            return StatusCode(500, new { error = "Internal server error processing refund" });
        }
    }

    private static readonly string CustomerRefError =
        $"customerRef is required (at most {CustomerReference.MaxLength} characters)";

    /// <summary>
    /// Reads the customer from the customerRef value (the old userId name is not accepted).
    /// Any non-empty string up to <see cref="CustomerReference.MaxLength"/> characters.
    /// </summary>
    private static bool TryParseCustomer(string? customerRef, out string owner)
    {
        owner = customerRef?.Trim() ?? string.Empty;
        return owner.Length is > 0 and <= CustomerReference.MaxLength;
    }
}
