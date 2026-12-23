using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PaymentModule.Application.Common.Configuration;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Refunds.Commands.ProcessRefund;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Ports;
using PaymentModule.Domain.ValueObjects;
using PaymentModule.Infrastructure.Gateways;
using Xunit;

namespace PaymentModule.SecurityTests;

/// <summary>
/// A refund gives back what the provider actually charged. When a payment came in for a
/// different amount or currency than the order, the main server refunds it in full; that
/// refund must return the charged money (25.00, or USD), never the order's 2500.00 LKR.
/// Rows saved before the paid columns existed have no charged figure and fall back to the order.
/// </summary>
public class RefundChargedAmountTests
{
    private readonly string _dbName = $"refund-{Guid.NewGuid()}";
    private readonly RecordingGateway _gateway = new();

    [Fact]
    public async Task A_full_refund_of_an_underpaid_order_returns_what_was_charged()
    {
        var txn = await AddCompleted(orderAmount: 2500.00m, paid: 25.00m, paidCurrency: "LKR");

        var response = await Refund(txn);

        Assert.True(response.IsSuccess);
        Assert.Equal("FULL", response.RefundType);
        Assert.Equal(25.00m, response.RefundedAmount);
        Assert.Equal((null, "LKR"), Assert.Single(_gateway.Calls));   // full refund: no amount sent
        Assert.Equal("REFUNDED", (await Load(txn)).Status);
    }

    [Fact]
    public async Task A_refund_of_a_payment_in_another_currency_uses_that_currency()
    {
        var txn = await AddCompleted(orderAmount: 2500.00m, paid: 2500.00m, paidCurrency: "USD");

        var response = await Refund(txn);

        Assert.True(response.IsSuccess);
        Assert.Equal((null, "USD"), Assert.Single(_gateway.Calls));
    }

    [Fact]
    public async Task Refunding_the_order_amount_when_less_was_charged_is_refused()
    {
        var txn = await AddCompleted(orderAmount: 2500.00m, paid: 25.00m, paidCurrency: "LKR");

        var response = await Refund(txn, amount: 2500.00m);

        Assert.False(response.IsSuccess);
        Assert.Contains("exceeds the refundable balance", response.ErrorMessage);
        Assert.Empty(_gateway.Calls);
    }

    [Fact]
    public async Task An_older_payment_with_no_charged_figure_refunds_the_order_amount()
    {
        var txn = await AddCompleted(orderAmount: 2500.00m, paid: null, paidCurrency: null);

        var response = await Refund(txn);

        Assert.True(response.IsSuccess);
        Assert.Equal(2500.00m, response.RefundedAmount);
        Assert.Equal((null, "LKR"), Assert.Single(_gateway.Calls));
    }

    // ── Harness ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Ambiguous_provider_response_holds_the_refund_without_a_second_gateway_call()
    {
        var payment = await AddCompleted(orderAmount: 2500m, paid: 2500m, paidCurrency: "LKR");
        _gateway.Result = new RefundResult(false, "UNKNOWN", null, null, IsOutcomeUnknown: true);
        var refundId = Guid.NewGuid();
        var first = await Refund(payment, amount: 300m, id: refundId);
        var repeated = await Refund(payment, amount: 300m, id: refundId);

        Assert.Equal("VERIFICATION_REQUIRED", first.Status);
        Assert.Equal(first.Status, repeated.Status);
        Assert.Single(_gateway.Calls);
        await using var db = Db();
        var stored = await db.Refunds.SingleAsync();
        Assert.Equal(RefundStatus.Processing, stored.Status);
        Assert.Equal(300m, stored.Amount);
    }

    private async Task<Transaction> AddCompleted(decimal orderAmount, decimal? paid, string? paidCurrency)
    {
        await using var db = Db();
        var txn = new Transaction(Guid.NewGuid(), $"ORD-{Guid.NewGuid():N}", Guid.NewGuid().ToString(), orderAmount, "LKR",
            RecordingGateway.Name, "Kasun Perera", "kasun@example.lk");
        txn.MarkAsCompleted("PAY-1", paid, paidCurrency);
        txn.ClearDomainEvents();
        db.Transactions.Add(txn);
        await db.SaveChangesAsync();
        return txn;
    }

    private async Task<PaymentModule.Contracts.Refunds.RefundResponse> Refund(Transaction txn, decimal? amount = null, Guid? id = null)
    {
        await using var db = Db();
        var resolver = new PaymentGatewayResolver(
            [_gateway],
            Options.Create(new PaymentGatewayOptions { Provider = RecordingGateway.Name }),
            NullLogger<PaymentGatewayResolver>.Instance);
        var handler = new ProcessRefundCommandHandler(db, resolver, NullLogger<ProcessRefundCommandHandler>.Instance);

        return await handler.Handle(
            new ProcessRefundCommand((id ?? Guid.NewGuid()).ToString(), txn.OrderId, txn.Id.ToString(),
                "PAYMENT_MISMATCH", txn.CustomerRef, amount),
            CancellationToken.None);
    }

    private async Task<Transaction> Load(Transaction txn)
    {
        await using var db = Db();
        return await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == txn.Id);
    }

    /// <summary>Records each refund call; always succeeds.</summary>
    private sealed class RecordingGateway : IPaymentGateway
    {
        public const string Name = "stub";
        public List<(decimal? Amount, string Currency)> Calls { get; } = [];
        public string Provider => Name;
        public bool SupportsPartialRefunds => true;
        public RefundResult Result { get; set; } = new(true, "SUCCESS", "RF-1", null);
        public IReadOnlyCollection<string> SupportedCurrencies { get; } = ["LKR", "USD"];

        public Task<RefundResult> RefundAsync(
            string providerRefId, decimal? amount, string currency, string description, CancellationToken ct)
        {
            Calls.Add((amount, currency));
            return Task.FromResult(Result);
        }

        public Task<PaymentIntentResult> CreatePaymentIntent(
            TransactionId id, Money amount, IReadOnlyDictionary<string, string>? metadata,
            CancellationToken ct, string? paymentMethodToken = null) => throw new NotSupportedException();
        public Task<CardSetupResult> InitiateCardSetup(
            string orderId, IReadOnlyDictionary<string, string>? metadata, CancellationToken ct) => throw new NotSupportedException();
        public Task<WebhookResult> HandleWebhook(
            string payload, IDictionary<string, string> headers, CancellationToken ct) => throw new NotSupportedException();
        public Task<TransactionStatusResult> GetTransactionStatus(string orderId, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private TestDb Db() => new(
        new DbContextOptionsBuilder<TestDb>()
            .UseInMemoryDatabase(_dbName)
            // The handler opens real transactions for its row lock; the in-memory provider has none.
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
