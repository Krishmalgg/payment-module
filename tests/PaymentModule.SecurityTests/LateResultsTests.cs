using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PaymentModule.Application.Common.Configuration;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Payments.Queries.GetPaymentStatus;
using PaymentModule.Application.Features.Payments.Webhooks;
using PaymentModule.Application.Features.Refunds.Commands.ProcessRefund;
using PaymentModule.Application.Features.Refunds.Interfaces;
using PaymentModule.Contracts.Events;
using PaymentModule.Contracts.Messaging;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;
using PaymentModule.Domain.ValueObjects;
using PaymentModule.Infrastructure.Configuration;
using PaymentModule.Infrastructure.Gateways;
using PaymentModule.Infrastructure.Gateways.Adapters;
using Polly;
using Polly.Registry;
using Xunit;

namespace PaymentModule.SecurityTests;

/// <summary>
/// Results that arrive late or are asked for: PayHere's "pending" answer, a payment charged
/// after it was closed as failed, the status lookup, and refunds a gateway confirms later.
/// </summary>
public class LateResultsTests
{
    private const string Customer = "cust_42";
    private readonly string _dbName = $"late-{Guid.NewGuid()}";
    private readonly FakeGateway _gateway = new();

    // ── B1: PayHere "Payment is Pending" is not "no record" ──────────────────

    private static PayHereAdapter PayHere()
    {
        var registry = new ResiliencePipelineRegistry<string>();
        registry.TryAddBuilder("payment-gateway", (builder, _) => builder.AddTimeout(TimeSpan.FromSeconds(30)));
        return new PayHereAdapter(
            Options.Create(new PayHereOptions()), registry, new NoHttp(),
            NullLogger<PayHereAdapter>.Instance, new MemoryCache(new MemoryCacheOptions()));
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Fact]
    public void PayHere_pending_answer_keeps_the_order_open()
    {
        var result = PayHere().InterpretNoDataAnswer("ORD-1", "Payment is Pending");

        Assert.True(result.Found);
        Assert.Equal(PaymentStatus.Pending, result.Status);
        Assert.False(result.IsTerminal);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public void PayHere_no_payments_found_is_no_record()
    {
        var result = PayHere().InterpretNoDataAnswer("ORD-1", "No payments found");

        Assert.False(result.Found);
        Assert.Null(result.ErrorMessage);   // a real answer: the order may be closed
    }

    [Theory]
    [InlineData("Invalid merchant")]
    [InlineData(null)]
    public void PayHere_unrecognised_answer_is_a_failed_query_that_changes_nothing(string? msg)
    {
        var result = PayHere().InterpretNoDataAnswer("ORD-1", msg);

        Assert.False(result.Found);
        Assert.NotNull(result.ErrorMessage);   // reconciliation skips it and asks again
    }

    // ── Late payment and refunded payments ───────────────────────────────────

    private static Transaction NewPayment(string? orderId = null) =>
        new(Guid.NewGuid(), orderId ?? $"ORD-{Guid.NewGuid():N}", Customer, 2500m, "LKR", FakeGateway.Name, "Kasun Perera");

    [Fact]
    public void A_failed_payment_can_still_complete_when_the_customer_is_charged_late()
    {
        var payment = NewPayment();
        payment.MarkAsFailed();
        payment.ClearDomainEvents();

        payment.MarkAsCompleted("PAY-9", 2500m, "LKR");

        Assert.Equal("COMPLETED", payment.Status);
        var change = Assert.IsType<PaymentModule.Domain.Events.TransactionStatusChangedEvent>(Assert.Single(payment.DomainEvents));
        Assert.Equal(("FAILED", "COMPLETED"), (change.OldStatus, change.NewStatus));
    }

    [Fact]
    public async Task A_confirmed_chargeback_changes_a_completed_payment_once()
    {
        await using var db = Db();
        var payment = NewPayment();
        payment.MarkAsCompleted("PAY-9", 2500m, "LKR");
        payment.ClearDomainEvents();
        db.Transactions.Add(payment);
        await db.SaveChangesAsync();

        var handler = new PaymentWebhookHandler(db, NullLogger<PaymentWebhookHandler>.Instance);
        var chargeback = new TransactionStatusResult(true, PaymentStatus.Chargeback, payment.OrderId).ToWebhookResult();
        var latePayment = new TransactionStatusResult(true, PaymentStatus.Completed, payment.OrderId, "PAY-9").ToWebhookResult();

        await handler.HandleAsync(chargeback, FakeGateway.Name, CancellationToken.None);
        await handler.HandleAsync(chargeback, FakeGateway.Name, CancellationToken.None);
        await handler.HandleAsync(latePayment, FakeGateway.Name, CancellationToken.None);

        var stored = await db.Transactions.AsNoTracking().SingleAsync();
        Assert.Equal("CHARGEBACK", stored.Status);
        var change = Assert.IsType<PaymentModule.Domain.Events.TransactionStatusChangedEvent>(Assert.Single(payment.DomainEvents));
        Assert.Equal(("COMPLETED", "CHARGEBACK"), (change.OldStatus, change.NewStatus));
    }

    [Theory]
    [InlineData("REFUNDED")]
    [InlineData("PARTIALLY_REFUNDED")]
    public void A_refunded_payment_is_never_moved_back(string refundedState)
    {
        var payment = NewPayment();
        payment.MarkAsCompleted("PAY-9");
        if (refundedState == "REFUNDED") payment.MarkAsRefunded(); else payment.MarkAsPartiallyRefunded();
        payment.ClearDomainEvents();

        payment.MarkAsCompleted("PAY-9");   // a replayed "completed" notification
        payment.MarkAsFailed();             // or a stray "failed" one

        Assert.Equal(refundedState, payment.Status);
        Assert.Empty(payment.DomainEvents);
    }

    // ── Status lookup ────────────────────────────────────────────────────────

    private async Task<Transaction> AddPending(string? orderId = null)
    {
        await using var db = Db();
        var payment = NewPayment(orderId);
        db.Transactions.Add(payment);
        await db.SaveChangesAsync();
        return payment;
    }

    private GetPaymentStatusQueryHandler StatusHandler(TestDb db, ProviderCheckThrottle? throttle = null) =>
        new(db, Resolver(),
            [new PaymentWebhookHandler(db, NullLogger<PaymentWebhookHandler>.Instance)],
            throttle ?? new ProviderCheckThrottle(),
            NullLogger<GetPaymentStatusQueryHandler>.Instance);

    [Fact]
    public async Task Status_lookup_settles_a_pending_payment_the_gateway_says_is_completed()
    {
        var payment = await AddPending();
        _gateway.StatusAnswer = new TransactionStatusResult(true, PaymentStatus.Completed, payment.OrderId, "PAY-77", 2500m, "LKR");

        await using var db = Db();
        var status = await StatusHandler(db).Handle(new GetPaymentStatusQuery(payment.OrderId, Customer), CancellationToken.None);

        Assert.NotNull(status);
        Assert.Equal("COMPLETED", status.Status);
        Assert.Equal("PAY-77", status.ProviderReference);
        Assert.True(status.CheckedWithProvider);
        Assert.Equal(1, _gateway.StatusQueries);
    }

    [Fact]
    public async Task Status_lookup_never_closes_a_payment_the_gateway_has_no_record_of()
    {
        var payment = await AddPending();
        _gateway.StatusAnswer = TransactionStatusResult.NotFound(payment.OrderId);

        await using var db = Db();
        var status = await StatusHandler(db).Handle(new GetPaymentStatusQuery(payment.OrderId, Customer), CancellationToken.None);

        Assert.Equal("PENDING", status!.Status);   // only reconciliation closes, with its own time limits
    }

    [Fact]
    public async Task Status_lookup_of_another_customers_order_is_not_found()
    {
        var payment = await AddPending();

        await using var db = Db();
        var status = await StatusHandler(db).Handle(new GetPaymentStatusQuery(payment.OrderId, "someone_else"), CancellationToken.None);

        Assert.Null(status);
        Assert.Equal(0, _gateway.StatusQueries);
    }

    [Fact]
    public async Task Pressing_refresh_repeatedly_asks_the_gateway_once()
    {
        var payment = await AddPending();
        _gateway.StatusAnswer = new TransactionStatusResult(true, PaymentStatus.Pending, payment.OrderId);
        var throttle = new ProviderCheckThrottle();

        for (var i = 0; i < 5; i++)
        {
            await using var db = Db();
            await StatusHandler(db, throttle).Handle(new GetPaymentStatusQuery(payment.OrderId, Customer), CancellationToken.None);
        }

        Assert.Equal(1, _gateway.StatusQueries);
    }

    [Fact]
    public void The_throttle_allows_a_new_check_after_the_interval()
    {
        var now = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        var throttle = new ProviderCheckThrottle(() => now);

        Assert.True(throttle.TryEnter("ORD-1"));
        Assert.False(throttle.TryEnter("ORD-1"));
        Assert.True(throttle.TryEnter("ORD-2"));

        now += ProviderCheckThrottle.MinInterval;
        Assert.True(throttle.TryEnter("ORD-1"));
    }

    // ── Refunds the gateway confirms later ───────────────────────────────────

    private async Task<(Transaction Payment, string RefundId)> RefundAcceptedForLater()
    {
        Transaction payment;
        await using (var db = Db())
        {
            payment = NewPayment();
            payment.MarkAsCompleted("PAY-1", 2500m, "LKR");
            payment.ClearDomainEvents();
            db.Transactions.Add(payment);
            await db.SaveChangesAsync();
        }

        _gateway.RefundAnswer = new RefundResult(true, "PENDING", "RF-LATER", null, IsPending: true);
        var refundId = Guid.NewGuid().ToString();

        await using (var db = Db())
        {
            var response = await new ProcessRefundCommandHandler(db, Resolver(), NullLogger<ProcessRefundCommandHandler>.Instance)
                .Handle(new ProcessRefundCommand(refundId, payment.OrderId, payment.Id.ToString(), "customer request", Customer),
                    CancellationToken.None);

            Assert.True(response.IsSuccess);
            Assert.Equal("PROCESSING", response.Status);
            Assert.Equal("RF-LATER", response.ProviderRefundRef);
        }

        return (payment, refundId);
    }

    private async Task<object> RefundWebhook(WebhookResult result, CapturingRefundNotifier notifier, string provider = FakeGateway.Name)
    {
        await using var db = Db();
        return await new RefundWebhookHandler(db, notifier, NullLogger<RefundWebhookHandler>.Instance)
            .HandleAsync(result, provider, CancellationToken.None);
    }

    private static WebhookResult RefundNotice(PaymentStatus status, bool signed = true, string providerRef = "RF-LATER") =>
        new(signed, WebhookEventType.Refund, status, "ORD-x", ProviderReference: providerRef);

    private async Task<(Refund Refund, Transaction Payment)> Load(string refundId, Guid paymentId)
    {
        await using var db = Db();
        return (await db.Refunds.AsNoTracking().SingleAsync(r => r.RefundId == Guid.Parse(refundId)),
                await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == paymentId));
    }

    [Fact]
    public async Task A_refund_confirmed_later_settles_and_tells_the_main_server()
    {
        var (payment, refundId) = await RefundAcceptedForLater();
        var notifier = new CapturingRefundNotifier();

        await RefundWebhook(RefundNotice(PaymentStatus.Refunded), notifier);

        var (refund, settled) = await Load(refundId, payment.Id);
        Assert.Equal("SUCCESS", refund.Status);
        Assert.Equal("REFUNDED", settled.Status);

        var sent = Assert.Single(notifier.Sent);
        Assert.Equal(refundId, sent.RefundId);
        Assert.Equal("SUCCESS", sent.Status);
        Assert.Equal(Customer, sent.CustomerRef);
        Assert.Equal(payment.OrderId, sent.OrderId);
        Assert.Equal("REFUNDED", sent.TransactionStatus);
    }

    [Fact]
    public async Task A_refund_the_gateway_later_rejects_fails_and_leaves_the_payment_completed()
    {
        var (payment, refundId) = await RefundAcceptedForLater();
        var notifier = new CapturingRefundNotifier();

        await RefundWebhook(RefundNotice(PaymentStatus.Failed), notifier);

        var (refund, settled) = await Load(refundId, payment.Id);
        Assert.Equal("FAILED", refund.Status);
        Assert.Equal("COMPLETED", settled.Status);
        Assert.Equal("FAILED", Assert.Single(notifier.Sent).Status);
    }

    [Fact]
    public async Task An_unsigned_refund_notice_changes_nothing()
    {
        var (payment, refundId) = await RefundAcceptedForLater();
        var notifier = new CapturingRefundNotifier();

        await RefundWebhook(RefundNotice(PaymentStatus.Refunded, signed: false), notifier);

        Assert.Equal("PROCESSING", (await Load(refundId, payment.Id)).Refund.Status);
        Assert.Empty(notifier.Sent);
    }

    [Fact]
    public async Task A_refund_notice_from_another_gateway_changes_nothing()
    {
        var (payment, refundId) = await RefundAcceptedForLater();
        var notifier = new CapturingRefundNotifier();

        await RefundWebhook(RefundNotice(PaymentStatus.Refunded), notifier, provider: "someothergateway");

        Assert.Equal("PROCESSING", (await Load(refundId, payment.Id)).Refund.Status);
        Assert.Empty(notifier.Sent);
    }

    [Fact]
    public async Task A_repeated_refund_notice_is_acknowledged_once()
    {
        var (payment, refundId) = await RefundAcceptedForLater();
        var notifier = new CapturingRefundNotifier();

        await RefundWebhook(RefundNotice(PaymentStatus.Refunded), notifier);
        await RefundWebhook(RefundNotice(PaymentStatus.Refunded), notifier);

        Assert.Single(notifier.Sent);
        Assert.Equal("SUCCESS", (await Load(refundId, payment.Id)).Refund.Status);
    }

    [Fact]
    public async Task A_refund_notice_for_an_unknown_refund_is_ignored()
    {
        var notifier = new CapturingRefundNotifier();

        await RefundWebhook(RefundNotice(PaymentStatus.Refunded, providerRef: "RF-NOT-OURS"), notifier);

        Assert.Empty(notifier.Sent);
    }

    // ── Response envelope ────────────────────────────────────────────────────

    [Fact]
    public void The_response_envelope_keeps_its_wire_shape()
    {
        var ok = System.Text.Json.JsonSerializer.Serialize(ResponseEnvelope<object>.Success(new { cards = Array.Empty<object>() }));
        var failed = System.Text.Json.JsonSerializer.Serialize(ResponseEnvelope<object>.Failure("boom"));

        Assert.Equal("""{"isSuccess":true,"payload":{"cards":[]}}""", ok);
        Assert.Equal("""{"isSuccess":false,"error":"boom"}""", failed);
    }

    // ── Harness ──────────────────────────────────────────────────────────────

    private PaymentGatewayResolver Resolver() => new(
        [_gateway],
        Options.Create(new PaymentGatewayOptions { Provider = FakeGateway.Name }),
        NullLogger<PaymentGatewayResolver>.Instance);

    private sealed class CapturingRefundNotifier : IRefundStatusNotifier
    {
        public List<RefundStatusChangedEvent> Sent { get; } = [];

        public Task NotifyAsync(RefundStatusChangedEvent refundEvent, CancellationToken cancellationToken = default)
        {
            Sent.Add(refundEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeGateway : IPaymentGateway
    {
        public const string Name = "fake";
        public string Provider => Name;
        public bool SupportsPartialRefunds => true;
        public IReadOnlyCollection<string> SupportedCurrencies { get; } = ["LKR"];

        public TransactionStatusResult? StatusAnswer { get; set; }
        public int StatusQueries { get; private set; }
        public RefundResult RefundAnswer { get; set; } = new(true, "SUCCESS", "RF-1", null);

        public Task<TransactionStatusResult> GetTransactionStatus(string orderId, CancellationToken ct)
        {
            StatusQueries++;
            return Task.FromResult(StatusAnswer ?? TransactionStatusResult.Failed(orderId, "no answer set"));
        }

        public Task<RefundResult> RefundAsync(string providerRefId, decimal? amount, string currency, string description, CancellationToken ct) =>
            Task.FromResult(RefundAnswer);

        public Task<PaymentIntentResult> CreatePaymentIntent(TransactionId id, Money amount,
            IReadOnlyDictionary<string, string>? metadata, CancellationToken ct, string? paymentMethodToken = null) =>
            throw new NotSupportedException();
        public Task<CardSetupResult> InitiateCardSetup(string orderId, IReadOnlyDictionary<string, string>? metadata, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<WebhookResult> HandleWebhook(string payload, IDictionary<string, string> headers, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private TestDb Db() => new(
        new DbContextOptionsBuilder<TestDb>()
            .UseInMemoryDatabase(_dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    private sealed class TestDb : DbContext, IApplicationDbContext
    {
        public TestDb(DbContextOptions<TestDb> options) : base(options) { }

        public DbSet<Transaction> Transactions => Set<Transaction>();
        public DbSet<StoredCard> StoredCards => Set<StoredCard>();
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
        public DbSet<Refund> Refunds => Set<Refund>();
        public DbSet<FailedMessage> FailedMessages => Set<FailedMessage>();

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken) =>
            base.SaveChangesAsync(cancellationToken);

        public Task<Transaction?> FindTransactionForUpdateAsync(Guid? transactionId, string? orderId, CancellationToken cancellationToken) =>
            Transactions.FirstOrDefaultAsync(x =>
                (transactionId.HasValue && x.Id == transactionId.Value) ||
                (orderId != null && x.OrderId == orderId), cancellationToken);

        public Task<T> ExecuteStoredCardWriteAsync<T>(
            Func<CancellationToken, Task<T>> write, CancellationToken cancellationToken) => write(cancellationToken);

        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<Transaction>().HasKey(x => x.Id);
            b.Entity<StoredCard>().HasKey(x => x.Id);
            b.Entity<OutboxMessage>().HasKey(x => x.Id);
            b.Entity<Refund>().HasKey(x => x.RefundId);
            b.Entity<FailedMessage>().HasKey(x => x.Id);
            b.Entity<Transaction>().Ignore(x => x.DomainEvents);
            b.Entity<StoredCard>().Ignore(x => x.DomainEvents);
        }
    }
}
