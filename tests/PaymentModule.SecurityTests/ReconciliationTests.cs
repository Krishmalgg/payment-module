using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PaymentModule.Application.Common.Configuration;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Payments.Reconciliation;
using PaymentModule.Application.Features.Payments.Webhooks;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;
using PaymentModule.Domain.ValueObjects;
using PaymentModule.Infrastructure.Gateways;
using Xunit;

namespace PaymentModule.SecurityTests;

/// <summary>
/// Covers the reconciliation policy. The rules under test are safety rules, not
/// conveniences: a regression here silently corrupts payment state.
/// </summary>
public class ReconciliationTests
{
    // ── Test doubles ─────────────────────────────────────────────────────────

    /// <summary>Gateway whose status answers the test dictates.</summary>
    private sealed class StubGateway : IPaymentGateway
    {
        private readonly Func<string, TransactionStatusResult> _answer;
        public string Provider { get; }
        public int QueryCount { get; private set; }
        public IReadOnlyCollection<string> SupportedCurrencies { get; } = ["LKR"];

        public StubGateway(string provider, Func<string, TransactionStatusResult> answer)
        {
            Provider = provider;
            _answer = answer;
        }

        public Task<TransactionStatusResult> GetTransactionStatus(string orderId, CancellationToken ct)
        {
            QueryCount++;
            return Task.FromResult(_answer(orderId));
        }

        public Task<PaymentIntentResult> CreatePaymentIntent(
            TransactionId id, Money amount, IReadOnlyDictionary<string, string>? metadata,
            CancellationToken ct, string? paymentMethodToken = null) => throw new NotSupportedException();
        public Task<CardSetupResult> InitiateCardSetup(
            string orderId, IReadOnlyDictionary<string, string>? metadata, CancellationToken ct) => throw new NotSupportedException();
        public Task<WebhookResult> HandleWebhook(
            string payload, IDictionary<string, string> headers, CancellationToken ct) => throw new NotSupportedException();
        public Task<RefundResult> RefundAsync(
            string providerRefId, decimal? amount, string currency, string description, CancellationToken ct) => throw new NotSupportedException();
    }

    // ── Harness ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Minimal in-memory IApplicationDbContext. Deliberately NOT SecureDbContext: that
    /// pulls in MediatR publishing, the outbox trigger and encryption, none of which
    /// this policy depends on.
    /// </summary>
    private sealed class TestDb : Microsoft.EntityFrameworkCore.DbContext, IApplicationDbContext
    {
        public TestDb(DbContextOptions<TestDb> options) : base(options) { }

        public DbSet<Transaction> Transactions => Set<Transaction>();
        public DbSet<StoredCard> StoredCards => Set<StoredCard>();
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
        public DbSet<Refund> Refunds => Set<Refund>();
        public DbSet<FailedMessage> FailedMessages => Set<FailedMessage>();

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken) =>
            base.SaveChangesAsync(cancellationToken);

        // In-memory provider has no row locks; this is only used by tests that never refund.
        // No row locks in the in-memory provider; tests run one request at a time.
        public Task LockStoredCardsForUpdateAsync(string customerRef, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<Transaction?> FindTransactionForUpdateAsync(Guid? transactionId, string? orderId, CancellationToken cancellationToken) =>
            Transactions.FirstOrDefaultAsync(x =>
                (transactionId.HasValue && x.Id == transactionId.Value) ||
                (orderId != null && x.OrderId == orderId), cancellationToken);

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

    private static TestDb NewDb() => new(
        new DbContextOptionsBuilder<TestDb>()
            .UseInMemoryDatabase($"recon-{Guid.NewGuid()}")
            .Options);

    private static Transaction Pending(TestDb db, string orderId, TimeSpan age,
                                       string provider = "stub", decimal amount = 350m)
    {
        var t = new Transaction(Guid.NewGuid(), orderId, Guid.NewGuid().ToString(), amount, "LKR",
                                provider, "Test Buyer", "buyer@example.com");
        db.Transactions.Add(t);
        db.SaveChanges();

        // CreatedAt is set by BaseEntity at construction; rewrite it to simulate age.
        db.Entry(t).Property(nameof(Transaction.CreatedAt)).CurrentValue = DateTime.UtcNow - age;
        db.SaveChanges();
        return t;
    }

    private static ReconciliationService Build(
        TestDb db, IPaymentGateway gateway, ReconciliationOptions? opts = null)
    {
        var resolver = new PaymentGatewayResolver(
            [gateway],
            Options.Create(new PaymentGatewayOptions { Provider = gateway.Provider }),
            NullLogger<PaymentGatewayResolver>.Instance);

        var handler = new PaymentWebhookHandler(db, NullLogger<PaymentWebhookHandler>.Instance);

        return new ReconciliationService(
            db, resolver, [handler],
            Options.Create(opts ?? new ReconciliationOptions()),
            NullLogger<ReconciliationService>.Instance);
    }

    // ── Core behaviour ───────────────────────────────────────────────────────

    [Fact]
    public async Task Settles_a_payment_whose_webhook_never_arrived()
    {
        // The whole point: provider took the money, notification was lost.
        using var db = NewDb();
        var txn = Pending(db, "ORD-1", TimeSpan.FromMinutes(30));
        var gw = new StubGateway("stub", o => new TransactionStatusResult(
            true, PaymentStatus.Completed, o, ProviderReference: "PAY-99", Amount: 350m));

        var summary = await Build(db, gw).ReconcileAsync(CancellationToken.None);

        Assert.Equal(1, summary.Settled);
        Assert.Equal("COMPLETED", txn.Status);
        Assert.Equal("PAY-99", txn.ProviderRefId);
    }

    [Fact]
    public async Task Applies_a_failure_reported_by_the_provider()
    {
        using var db = NewDb();
        var txn = Pending(db, "ORD-2", TimeSpan.FromMinutes(30));
        var gw = new StubGateway("stub", o => new TransactionStatusResult(true, PaymentStatus.Failed, o));

        await Build(db, gw).ReconcileAsync(CancellationToken.None);

        Assert.Equal("FAILED", txn.Status);
    }

    [Fact]
    public async Task Raises_a_domain_event_so_the_customer_is_notified()
    {
        // Reconciliation must go through the domain methods, not write the column —
        // otherwise the outbox never fires and the customer's page never updates.
        using var db = NewDb();
        var txn = Pending(db, "ORD-3", TimeSpan.FromMinutes(30));
        var gw = new StubGateway("stub", o => new TransactionStatusResult(true, PaymentStatus.Completed, o));

        await Build(db, gw).ReconcileAsync(CancellationToken.None);

        Assert.Contains(txn.DomainEvents, e => e.GetType().Name.Contains("StatusChanged"));
    }

    // ── SUSPICIOUS payments (e.g. flagged by a forged webhook) are not stuck ──

    private static Transaction Suspicious(TestDb db, string orderId, TimeSpan age)
    {
        var t = Pending(db, orderId, age);
        t.MarkAsSuspicious("Webhook signature verification failed");
        t.ClearDomainEvents();
        db.SaveChanges();
        return t;
    }

    [Fact]
    public async Task Settles_a_suspicious_payment_the_provider_reports_as_paid()
    {
        // A forged webhook flagged it and the genuine webhook was lost: PayHere's own answer wins.
        using var db = NewDb();
        var txn = Suspicious(db, "ORD-S1", TimeSpan.FromMinutes(30));
        var gw = new StubGateway("stub", o => new TransactionStatusResult(
            true, PaymentStatus.Completed, o, ProviderReference: "PAY-77", Amount: 350m));

        var summary = await Build(db, gw).ReconcileAsync(CancellationToken.None);

        Assert.Equal(1, summary.Settled);
        Assert.Equal("COMPLETED", txn.Status);
        Assert.Contains(txn.DomainEvents.OfType<PaymentModule.Domain.Events.TransactionStatusChangedEvent>(),
            e => e.OldStatus == "SUSPICIOUS" && e.NewStatus == "COMPLETED");
    }

    [Fact]
    public async Task Closes_a_suspicious_payment_the_provider_has_no_record_of()
    {
        // The forgery claimed "paid", but no money ever moved.
        using var db = NewDb();
        var txn = Suspicious(db, "ORD-S2", TimeSpan.FromHours(2));
        var gw = new StubGateway("stub", o => TransactionStatusResult.NotFound(o));

        await Build(db, gw).ReconcileAsync(CancellationToken.None);

        Assert.Equal("FAILED", txn.Status);
    }

    [Fact]
    public async Task Records_what_the_provider_charged_when_it_differs_from_the_order()
    {
        // The provider's search answer is the truth about the money, same as a signed webhook:
        // the payment is settled with the charged figure, so the main server sees the mismatch.
        using var db = NewDb();
        var txn = Pending(db, "ORD-M1", TimeSpan.FromMinutes(30));   // order is 350 LKR
        var gw = new StubGateway("stub", o => new TransactionStatusResult(
            true, PaymentStatus.Completed, o, ProviderReference: "PAY-55", Amount: 3.50m, Currency: "LKR"));

        await Build(db, gw).ReconcileAsync(CancellationToken.None);

        Assert.Equal("COMPLETED", txn.Status);
        Assert.Equal(3.50m, txn.PaidAmount);
        Assert.True(txn.ChargeDiffersFromOrder);
        var sent = Assert.Single(txn.DomainEvents.OfType<PaymentModule.Domain.Events.TransactionStatusChangedEvent>());
        Assert.Equal(3.50m, sent.Amount);
    }

    // ── Safety rules ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Never_touches_a_payment_the_provider_still_reports_as_pending()
    {
        // Age alone must NEVER settle or cancel a payment.
        using var db = NewDb();
        var txn = Pending(db, "ORD-4", TimeSpan.FromDays(3));
        var gw = new StubGateway("stub", o => new TransactionStatusResult(true, PaymentStatus.Pending, o));

        var summary = await Build(db, gw).ReconcileAsync(CancellationToken.None);

        Assert.Equal("PENDING", txn.Status);
        Assert.Equal(0, summary.Settled);
        Assert.Equal(1, summary.NeedsAttention);   // escalated to a human, not auto-resolved
    }

    [Fact]
    public async Task Never_closes_a_payment_when_the_query_itself_failed()
    {
        // A network blip must not be mistaken for "no record" and close a real payment.
        using var db = NewDb();
        var txn = Pending(db, "ORD-5", TimeSpan.FromDays(3));
        var gw = new StubGateway("stub", o => TransactionStatusResult.Failed(o, "timeout"));

        var summary = await Build(db, gw).ReconcileAsync(CancellationToken.None);

        Assert.Equal("PENDING", txn.Status);
        Assert.Equal(1, summary.QueryFailed);
        Assert.Equal(0, summary.Abandoned);
    }

    [Fact]
    public async Task Ignores_transactions_that_are_too_young()
    {
        // Sweeping too early just races the webhook.
        using var db = NewDb();
        var txn = Pending(db, "ORD-6", TimeSpan.FromMinutes(1));
        var gw = new StubGateway("stub", o => new TransactionStatusResult(true, PaymentStatus.Completed, o));

        var summary = await Build(db, gw).ReconcileAsync(CancellationToken.None);

        Assert.Equal(0, summary.Examined);
        Assert.Equal(0, gw.QueryCount);
        Assert.Equal("PENDING", txn.Status);
    }

    // ── Abandonment (the one safe auto-close) ────────────────────────────────

    [Fact]
    public async Task Closes_an_old_order_the_provider_has_no_record_of()
    {
        // No record = no money moved = safe to close.
        using var db = NewDb();
        var txn = Pending(db, "ORD-7", TimeSpan.FromHours(3));
        var gw = new StubGateway("stub", TransactionStatusResult.NotFound);

        var summary = await Build(db, gw).ReconcileAsync(CancellationToken.None);

        Assert.Equal(1, summary.Abandoned);
        Assert.Equal("FAILED", txn.Status);
    }

    [Fact]
    public async Task Waits_before_abandoning_an_order_with_no_record()
    {
        // The customer may still be on the PayHere page.
        using var db = NewDb();
        var txn = Pending(db, "ORD-8", TimeSpan.FromMinutes(10));
        var gw = new StubGateway("stub", TransactionStatusResult.NotFound);

        var summary = await Build(db, gw).ReconcileAsync(CancellationToken.None);

        Assert.Equal(0, summary.Abandoned);
        Assert.Equal("PENDING", txn.Status);
    }

    // ── Idempotency & batching ───────────────────────────────────────────────

    [Fact]
    public async Task Leaves_already_settled_transactions_alone_on_a_second_sweep()
    {
        using var db = NewDb();
        var txn = Pending(db, "ORD-9", TimeSpan.FromMinutes(30));
        var gw = new StubGateway("stub", o => new TransactionStatusResult(
            true, PaymentStatus.Completed, o, ProviderReference: "PAY-1"));
        var svc = Build(db, gw);

        await svc.ReconcileAsync(CancellationToken.None);
        var second = await svc.ReconcileAsync(CancellationToken.None);

        Assert.Equal("COMPLETED", txn.Status);
        Assert.Equal(0, second.Examined);    // no longer PENDING, so not picked up again
        Assert.Equal(1, gw.QueryCount);      // provider queried exactly once
    }

    [Fact]
    public async Task Respects_the_batch_size()
    {
        using var db = NewDb();
        for (var i = 0; i < 10; i++) Pending(db, $"ORD-B{i}", TimeSpan.FromMinutes(30));
        var gw = new StubGateway("stub", o => new TransactionStatusResult(true, PaymentStatus.Completed, o));

        var summary = await Build(db, gw, new ReconciliationOptions { BatchSize = 3 })
            .ReconcileAsync(CancellationToken.None);

        Assert.Equal(3, summary.Examined);
        Assert.Equal(3, gw.QueryCount);
    }

    [Fact]
    public async Task Skips_a_transaction_whose_provider_is_no_longer_registered()
    {
        // Historic rows must not crash the sweep for everyone else.
        using var db = NewDb();
        Pending(db, "ORD-OLD", TimeSpan.FromHours(2), provider: "retired-gateway");
        var gw = new StubGateway("stub", o => new TransactionStatusResult(true, PaymentStatus.Completed, o));

        var summary = await Build(db, gw).ReconcileAsync(CancellationToken.None);

        Assert.Equal(1, summary.NeedsAttention);
        Assert.Equal(0, gw.QueryCount);
    }
}
