using Microsoft.Extensions.Logging.Abstractions;
using PaymentModule.Application.Features.Payments.Events;
using PaymentModule.Application.Features.Payments.Interfaces;
using PaymentModule.Contracts.Events;
using PaymentModule.Domain.Events;

namespace PaymentModule.SecurityTests;

/// <summary>
/// Which status changes TransactionStatusChangedEventHandler puts in the outbox for the main
/// server. A suspicion is an alert, and its later override by the provider's genuine answer
/// must reach the main server too — otherwise the main server is left believing SUSPICIOUS.
/// </summary>
public class StatusNotificationRuleTests
{
    private sealed class CapturingNotifier : IPaymentStatusNotifier
    {
        public List<PaymentStatusChangedEvent> Sent { get; } = [];
        public List<SuspiciousActivityEvent> Alerts { get; } = [];

        public Task NotifyAsync(PaymentStatusChangedEvent payload, CancellationToken cancellationToken = default)
        {
            Sent.Add(payload);
            return Task.CompletedTask;
        }

        public Task NotifySuspiciousAsync(SuspiciousActivityEvent alert, CancellationToken cancellationToken = default)
        {
            Alerts.Add(alert);
            return Task.CompletedTask;
        }
    }

    private static async Task<CapturingNotifier> Raise(string oldStatus, string newStatus, string? reason = null)
    {
        var notifier = new CapturingNotifier();
        var handler = new TransactionStatusChangedEventHandler(
            notifier, NullLogger<TransactionStatusChangedEventHandler>.Instance);

        await handler.Handle(new TransactionStatusChangedEvent(
            Guid.NewGuid(), oldStatus, newStatus, "ORD-1", 2500m, "LKR",
            Guid.NewGuid().ToString(), "kasun@example.lk", "Kasun Perera", "320025000000", reason), CancellationToken.None);

        return notifier;
    }

    [Fact]
    public async Task Pending_to_suspicious_sends_the_alert_with_its_reason()
    {
        var notifier = await Raise("PENDING", "SUSPICIOUS", "A payhere payment notification failed signature verification");

        var alert = Assert.Single(notifier.Alerts);
        Assert.Equal("SUSPICIOUS", alert.Status);
        Assert.Equal("ORD-1", alert.OrderId);
        Assert.Equal("A payhere payment notification failed signature verification", alert.Reason);
        Assert.Empty(notifier.Sent);
    }

    [Fact]
    public async Task An_alert_without_a_recorded_reason_still_says_something()
    {
        var alert = Assert.Single((await Raise("PENDING", "SUSPICIOUS")).Alerts);
        Assert.False(string.IsNullOrWhiteSpace(alert.Reason));
    }

    [Fact]
    public void The_alert_json_is_routed_as_suspicious_and_keeps_its_reason()
    {
        // PaymentStatusNotifier.HandleAsync reads every outbox payload as a status message to
        // pick the destination. If the alert failed that read, it would go to the normal status
        // queue. It then sends the JSON as is, so the reason must be in it.
        var alert = new SuspiciousActivityEvent
        {
            TransactionId = Guid.NewGuid().ToString(), OrderId = "ORD-1", Status = "SUSPICIOUS",
            Reason = "signature verification failed",
        };
        var json = System.Text.Json.JsonSerializer.Serialize(alert);

        var asRead = System.Text.Json.JsonSerializer.Deserialize<PaymentStatusChangedEvent>(
            json, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        Assert.Equal("SUSPICIOUS", asRead.Status);
        Assert.Contains("\"reason\":\"signature verification failed\"", json);
    }

    [Theory]
    [InlineData("PENDING", "COMPLETED")]
    [InlineData("PENDING", "FAILED")]
    [InlineData("COMPLETED", "CHARGEBACK")]
    [InlineData("SUSPICIOUS", "COMPLETED")] // suspicion overridden by the genuine answer
    [InlineData("SUSPICIOUS", "FAILED")]
    [InlineData("FAILED", "COMPLETED")]     // late payment: charged after the order was closed as failed
    public async Task Sends_the_change_to_the_main_server(string from, string to)
    {
        var sent = Assert.Single((await Raise(from, to)).Sent);
        Assert.Equal(to, sent.Status);
        Assert.Equal("ORD-1", sent.OrderId);
    }

    [Theory]
    [InlineData("COMPLETED", "REFUNDED")]   // refunds answer synchronously
    [InlineData("PENDING", "REFUNDED")]
    [InlineData("SUSPICIOUS", "REFUNDED")]
    [InlineData("COMPLETED", "PARTIALLY_REFUNDED")]
    [InlineData("FAILED", "REFUNDED")]
    public async Task Does_not_send(string from, string to)
    {
        var notifier = await Raise(from, to);
        Assert.Empty(notifier.Sent);
        Assert.Empty(notifier.Alerts);
    }
}
