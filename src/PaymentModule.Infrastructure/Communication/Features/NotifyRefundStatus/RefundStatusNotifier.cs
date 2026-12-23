using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Refunds.Interfaces;
using PaymentModule.Contracts;
using PaymentModule.Contracts.Events;
using PaymentModule.Infrastructure.Communication.Core.Abstractions;
using PaymentModule.Infrastructure.Communication.Core.Factory;
using PaymentModule.Infrastructure.Communication.Core.Outbox;

namespace PaymentModule.Infrastructure.Communication.Features.NotifyRefundStatus;

/// <summary>
/// Delivers <see cref="RefundStatusChangedEvent"/> to the main server through the outbox, the
/// same way payment status events go: RabbitMQ queue <see cref="PaymentQueues.RefundStatusNotification"/>
/// (Messaging:RabbitMq:Queues:RefundStatusNotification), or HTTP POST to PaperMaker:RefundNotificationUrl.
/// </summary>
public class RefundStatusNotifier : IRefundStatusNotifier, IOutboxMessageHandler
{
    private readonly IOutboxService _outboxService;
    private readonly ProducerFactory _producerFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<RefundStatusNotifier> _logger;

    public string MessageType => "RefundStatus";

    public RefundStatusNotifier(
        IOutboxService outboxService,
        ProducerFactory producerFactory,
        IConfiguration configuration,
        ILogger<RefundStatusNotifier> logger)
    {
        _outboxService = outboxService;
        _producerFactory = producerFactory;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task NotifyAsync(RefundStatusChangedEvent refundEvent, CancellationToken cancellationToken = default)
    {
        var payloadJson = JsonSerializer.Serialize(refundEvent);   // [JsonPropertyName] gives camelCase
        await _outboxService.AddMessageAsync(MessageType, payloadJson, cancellationToken);
        _logger.LogInformation("Refund status {Status} for refund {RefundId} added to outbox.",
            refundEvent.Status, refundEvent.RefundId);
    }

    public async Task<ProducerResult> HandleAsync(string payload, CancellationToken cancellationToken)
    {
        var producer = _producerFactory.GetProducer();

        var isRabbitMq = string.Equals(
            _configuration["PaymentServer:CommunicationMode"] ?? _configuration["Messaging:Provider"] ?? "RabbitMq",
            "RabbitMq",
            StringComparison.OrdinalIgnoreCase);

        var destination = isRabbitMq
            ? _configuration["Messaging:RabbitMq:Queues:RefundStatusNotification"] ?? PaymentQueues.RefundStatusNotification
            : _configuration["PaperMaker:RefundNotificationUrl"] ?? "http://localhost:5201/api/webhooks/notifications/refund";

        var idempotencyKey = Guid.NewGuid().ToString();
        var headers = new Dictionary<string, object?>
        {
            [S2SHeaders.IdempotencyKey] = idempotencyKey,
            [S2SHeaders.Timestamp] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()
        };

        _logger.LogInformation("Sending refund status to {Destination} (IdempotencyKey: {Key})", destination, idempotencyKey);

        var correlationId = isRabbitMq ? Guid.NewGuid().ToString() : null;
        return await producer.SendAsync(destination, payload, cancellationToken, correlationId, headers);
    }
}
