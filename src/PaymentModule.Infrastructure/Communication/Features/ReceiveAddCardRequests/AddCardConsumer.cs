using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using System.Text.Json;
using RabbitMQ.Client;
using PaymentModule.Application.Features.Payments.Commands.AddCard;
using PaymentModule.Contracts.Cards;
using PaymentModule.Contracts.Messaging;
using PaymentModule.Infrastructure.Communication.Core.Abstractions;
using PaymentModule.Infrastructure.Communication.Core.Connection;
using PaymentModule.Infrastructure.Communication.Core.Producers;

namespace PaymentModule.Infrastructure.Communication.Features.ReceiveAddCardRequests;

/// <summary>
/// Consumes AddCard requests from RabbitMQ and dispatches them to the application layer.
/// </summary>
public class AddCardConsumer : RabbitMqBaseConsumer
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IConfiguration _configuration;
    private readonly ILogger<AddCardConsumer> _logger;

    protected override string QueueName => _configuration["Messaging:RabbitMq:Queues:AddCard"] ?? "payment.addcard.requests";

    public AddCardConsumer(
        RabbitMqConnection connection,
        ILogger<AddCardConsumer> logger,
        IServiceProvider serviceProvider,
        IConfiguration configuration) : base(connection, logger, serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task<bool> ProcessMessageAsync(string message, IReadOnlyBasicProperties properties)
    {
        try
        {
            _logger.LogInformation("Processing AddCard request from RabbitMQ");

            var wire = JsonSerializer.Deserialize<AddCardRequest>(message, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (wire == null)
            {
                _logger.LogWarning("Received null or invalid AddCard request");
                return true; // Don't retry invalid data
            }

            // customerRef (the old userId name is not accepted) is resolved and checked here; a bad one is answered
            // with an error envelope by the catch below.
            var command = AddCardCommand.FromRequest(wire);

            using var scope = _serviceProvider.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

            // Trigger the application logic
            var result = await mediator.Send(command);

            var finalResponseQueue = _configuration["Messaging:RabbitMq:Queues:AddCardResponse"]
                ?? "payment.addcard.responses";

            if (!string.IsNullOrEmpty(finalResponseQueue))
            {
                var producer = scope.ServiceProvider.GetRequiredService<RabbitMqProducer>();
                // The shared envelope (PaymentModule.Contracts), same shape as the HTTP response.
                var responsePayload = JsonSerializer.Serialize(ResponseEnvelope<AddCardResponse>.Success(result));

                await producer.SendAsync(finalResponseQueue, responsePayload, CancellationToken.None, properties.CorrelationId);
                _logger.LogInformation(
                    "Successfully sent add card result to response queue: {Queue} (CorrelationId: {CorrelationId})",
                    finalResponseQueue,
                    properties.CorrelationId);
            }
            else
            {
                _logger.LogWarning("AddCard result not returned: No default response queue found.");
            }

            _logger.LogInformation("Successfully initiated preapproval for customer {CustomerRef}. OrderId: {OrderId}", command.CustomerRef, result.OrderId);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process AddCard request from RabbitMQ");

            try
            {
                using var scope = _serviceProvider.CreateScope();
                var producer = scope.ServiceProvider.GetRequiredService<RabbitMqProducer>();
                var finalResponseQueue = _configuration["Messaging:RabbitMq:Queues:AddCardResponse"]
                    ?? "payment.addcard.responses";

                var errorPayload = JsonSerializer.Serialize(ResponseEnvelope<AddCardResponse>.Failure(ex.Message));

                await producer.SendAsync(finalResponseQueue, errorPayload, CancellationToken.None, properties.CorrelationId);
            }
            catch (Exception sendEx)
            {
                _logger.LogError(sendEx, "Failed to send add card error response to queue");
            }

            return false; // Retry
        }
    }
}
