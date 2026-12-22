using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PaymentModule.Application.Common.Configuration;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Payments.Commands.ProcessWebhook;
using PaymentModule.Application.Features.Payments.Webhooks;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Events;
using PaymentModule.Domain.Ports;
using PaymentModule.Infrastructure.Configuration;
using PaymentModule.Infrastructure.Gateways;
using PaymentModule.Infrastructure.Gateways.Adapters;
using PaymentModule.Infrastructure.Gateways.PayHere;
using Polly;
using Polly.Registry;

namespace PaymentModule.SecurityTests;

/// <summary>
/// A webhook whose md5sig does not verify did not come from PayHere. The rules:
///   • a PENDING payment becomes SUSPICIOUS and the main server is alerted (via the outbox);
///   • it is NOT locked: the genuine, signed notification still settles it (COMPLETED / FAILED),
///     and that change goes to the main server too;
///   • a settled payment is never changed by an unsigned message, an unknown order is never
///     created, and repeated forgeries raise one alert, not one each;
///   • a card setup is never failed by an unsigned message.
///
/// These run the real path: PayHere form body → PayHereAdapter (md5sig check) →
/// ProcessWebhookCommandHandler → the real handlers → an in-memory database. The status-change
/// events checked here are what TransactionStatusChangedEventHandler turns into outbox messages.
/// </summary>
public class ForgedWebhookTests
{
    private const string MerchantId = "1211149";
    private const string MerchantSecret = "MTU3ODM5NTk0MTE1Nzg0MDI1MDQxMTU3ODM5NTk0MQ==";
    private const string JunkSig = "0123456789ABCDEF0123456789ABCDEF";

    private readonly string _dbName = $"forged-{Guid.NewGuid()}";

    // ── Forged, then genuine: flagged, alerted, then overridden ───────────────

    [Fact]
    public async Task A_forged_paid_webhook_flags_the_order_and_the_genuine_one_still_completes_it()
    {
        await AddTransaction("ORD-1001");

        // Attacker: right order id, junk signature.
        var forged = await PostWebhook(Form("ORD-1001", "2500.00", "LKR", "2", md5sig: JunkSig));
        Assert.Contains("Signature verification failed", forged.Response.ToString());
        Assert.Equal("SUSPICIOUS", (await Transaction("ORD-1001")).Status);
        Assert.Equal(("PENDING", "SUSPICIOUS"), Assert.Single(forged.StatusChanges));   // the alert
        Assert.Contains("failed signature verification", Assert.Single(forged.Reasons));

        // PayHere: the genuine notification overrides the suspicion.
        var genuine = await PostWebhook(Form("ORD-1001", "2500.00", "LKR", "2"));
        Assert.Equal("COMPLETED", (await Transaction("ORD-1001")).Status);
        Assert.Equal(("SUSPICIOUS", "COMPLETED"), Assert.Single(genuine.StatusChanges)); // main server told
    }

    [Theory]
    [InlineData("-2")] // failed
    [InlineData("-1")] // cancelled
    public async Task A_genuine_failure_after_a_forgery_fails_the_order(string statusCode)
    {
        await AddTransaction("ORD-2002");
        await PostWebhook(Form("ORD-2002", "2500.00", "LKR", "2", md5sig: JunkSig));

        var genuine = await PostWebhook(Form("ORD-2002", "2500.00", "LKR", statusCode));

        Assert.Equal("FAILED", (await Transaction("ORD-2002")).Status);
        Assert.Equal(("SUSPICIOUS", "FAILED"), Assert.Single(genuine.StatusChanges));
    }

    [Theory]
    [InlineData("2")]  // claims paid
    [InlineData("-2")] // claims failed
    [InlineData("-3")] // claims chargeback
    public async Task A_forged_webhook_never_applies_the_status_it_claims(string statusCode)
    {
        await AddTransaction("ORD-3003");

        await PostWebhook(Form("ORD-3003", "2500.00", "LKR", statusCode, md5sig: JunkSig));

        Assert.Equal("SUSPICIOUS", (await Transaction("ORD-3003")).Status);
    }

    [Fact]
    public async Task A_payload_changed_after_payhere_signed_it_is_treated_as_forged()
    {
        // Genuine signature over 25.00, amount then edited: md5sig covers the amount.
        await AddTransaction("ORD-4004");
        var tampered = Form("ORD-4004", "25.00", "LKR", "2").Replace("payhere_amount=25.00", "payhere_amount=2500.00");

        await PostWebhook(tampered);

        Assert.Equal("SUSPICIOUS", (await Transaction("ORD-4004")).Status);
    }

    // ── What a forgery must never do ──────────────────────────────────────────

    [Fact]
    public async Task Repeated_forgeries_send_one_alert_not_one_each()
    {
        await AddTransaction("ORD-5005");

        var first = await PostWebhook(Form("ORD-5005", "2500.00", "LKR", "2", md5sig: JunkSig));
        var second = await PostWebhook(Form("ORD-5005", "2500.00", "LKR", "2", md5sig: JunkSig));

        Assert.Single(first.StatusChanges);
        Assert.Empty(second.StatusChanges);
    }

    [Theory]
    [InlineData("COMPLETED")]
    [InlineData("FAILED")]
    [InlineData("REFUNDED")]
    public async Task A_forgery_does_not_touch_a_settled_payment(string settled)
    {
        await AddTransaction("ORD-6006", settled);

        var forged = await PostWebhook(Form("ORD-6006", "2500.00", "LKR", "-2", md5sig: JunkSig));

        Assert.Equal(settled, (await Transaction("ORD-6006")).Status);
        Assert.Empty(forged.StatusChanges);
    }

    [Fact]
    public async Task A_forged_webhook_for_an_unknown_order_creates_no_record()
    {
        await PostWebhook(Form("ORD-NOT-OURS", "9999.00", "LKR", "2", md5sig: JunkSig));

        await using var db = Db();
        Assert.False(await db.Transactions.AnyAsync());
    }

    [Fact]
    public async Task A_forged_card_setup_webhook_leaves_the_setup_pending_and_the_genuine_one_still_activates_it()
    {
        await AddPendingCardSetup("CARD_ABC123");

        var forged = await PostWebhook(
            Form("CARD_ABC123", "10.00", "LKR", "-2", md5sig: JunkSig, extra: CardFields),
            WebhookEventType.CardSetup);
        Assert.Contains("Signature mismatch", forged.Response.ToString());
        Assert.Equal(StoredCardStatus.Pending, (await Card("CARD_ABC123")).Status);

        await PostWebhook(Form("CARD_ABC123", "10.00", "LKR", "2", extra: CardFields), WebhookEventType.CardSetup);
        Assert.Equal(StoredCardStatus.Active, (await Card("CARD_ABC123")).Status);
    }

    // ── A genuine payment for a different amount or currency ──────────────────
    // The signature is valid, so PayHere really charged it. The payment server records what was
    // charged and tells the main server that figure (not the order's), so the main server can see
    // the mismatch and refund it. The payment server does not refund it itself.

    [Fact]
    public async Task A_genuine_payment_for_less_than_the_order_reports_what_was_charged()
    {
        await AddTransaction("ORD-7007");   // order is 2500.00 LKR

        var reply = await PostWebhook(Form("ORD-7007", "25.00", "LKR", "2"));

        var saved = await Transaction("ORD-7007");
        Assert.Equal("COMPLETED", saved.Status);
        Assert.Equal(2500.00m, saved.Amount);          // the order is unchanged
        Assert.Equal(25.00m, saved.PaidAmount);        // what PayHere charged
        Assert.True(saved.ChargeDiffersFromOrder);
        Assert.Equal((25.00m, "LKR"), Assert.Single(reply.Charges));   // what the main server is told
    }

    [Fact]
    public async Task A_genuine_payment_in_another_currency_reports_that_currency()
    {
        await AddTransaction("ORD-7008");   // order is 2500.00 LKR

        var reply = await PostWebhook(Form("ORD-7008", "2500.00", "USD", "2"));

        var saved = await Transaction("ORD-7008");
        Assert.Equal("COMPLETED", saved.Status);
        Assert.Equal("USD", saved.PaidCurrency);
        Assert.True(saved.ChargeDiffersFromOrder);
        Assert.Equal((2500.00m, "USD"), Assert.Single(reply.Charges));
    }

    [Fact]
    public async Task A_matching_payment_reports_the_order_amount()
    {
        await AddTransaction("ORD-7009");

        var reply = await PostWebhook(Form("ORD-7009", "2500.00", "LKR", "2"));

        var saved = await Transaction("ORD-7009");
        Assert.False(saved.ChargeDiffersFromOrder);
        Assert.Equal((2500.00m, "LKR"), Assert.Single(reply.Charges));
    }

    // ── Harness ───────────────────────────────────────────────────────────────

    private static readonly string[] CardFields =
    [
        "customer_token=tok_abc", "card_holder_name=KASUN+PERERA",
        "card_no=************4242", "card_expiry=12%2F30", "method=VISA",
    ];

    /// <summary>
    /// A PayHere notification body. md5sig defaults to the genuine signature PayHere would
    /// compute; pass one to forge it.
    /// </summary>
    private static string Form(string orderId, string amount, string currency, string statusCode,
        string? md5sig = null, string[]? extra = null)
    {
        md5sig ??= PayHereSecurity.GenerateNotificationSignature(
            MerchantId, orderId, amount, currency, statusCode, MerchantSecret);

        var pairs = new List<string>
        {
            $"merchant_id={MerchantId}", $"order_id={orderId}", $"payhere_amount={amount}",
            $"payhere_currency={currency}", $"status_code={statusCode}", $"md5sig={md5sig}",
        };
        if (extra is null) pairs.Add("payment_id=320025000000");
        else pairs.AddRange(extra);
        return string.Join("&", pairs);
    }

    private sealed record Reply(
        object Response,
        List<(string Old, string New)> StatusChanges,
        List<string?> Reasons,
        List<(decimal Amount, string Currency)> Charges);

    /// <summary>
    /// What WebhooksController does: one ProcessWebhookCommand per request, fresh context.
    /// Also returns the status changes raised — the events that become outbox messages.
    /// </summary>
    private async Task<Reply> PostWebhook(string body, WebhookEventType? route = null)
    {
        await using var db = Db();
        var resolver = new PaymentGatewayResolver(
            [BuildAdapter()],
            Options.Create(new PaymentGatewayOptions { Provider = "payhere" }),
            NullLogger<PaymentGatewayResolver>.Instance);
        var dispatcher = new ProcessWebhookCommandHandler(
            resolver,
            [
                new PaymentWebhookHandler(db, NullLogger<PaymentWebhookHandler>.Instance),
                new CardSetupWebhookHandler(db, NullLogger<CardSetupWebhookHandler>.Instance),
            ],
            NullLogger<ProcessWebhookCommandHandler>.Instance);

        var response = await dispatcher.Handle(new ProcessWebhookCommand("payhere", body, null, route), CancellationToken.None);

        var events = db.ChangeTracker.Entries<Transaction>()
            .SelectMany(e => e.Entity.DomainEvents.OfType<TransactionStatusChangedEvent>())
            .ToList();
        return new Reply(response, events.Select(e => (e.OldStatus, e.NewStatus)).ToList(),
            events.Select(e => e.Reason).ToList(),
            events.Select(e => (e.Amount, e.Currency)).ToList());
    }

    private static PayHereAdapter BuildAdapter()
    {
        var registry = new ResiliencePipelineRegistry<string>();
        registry.TryAddBuilder("payment-gateway", (builder, _) => builder.AddTimeout(TimeSpan.FromSeconds(30)));
        return new PayHereAdapter(
            Options.Create(new PayHereOptions { MerchantId = MerchantId, MerchantSecret = MerchantSecret }),
            registry,
            new NoHttp(),
            NullLogger<PayHereAdapter>.Instance,
            new MemoryCache(new MemoryCacheOptions()));
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private async Task AddTransaction(string orderId, string status = "PENDING")
    {
        await using var db = Db();
        var transaction = new Transaction(Guid.NewGuid(), orderId, Guid.NewGuid().ToString(), 2500.00m, "LKR",
            "PAYHERE", "Kasun Perera", "kasun@example.lk");
        switch (status)
        {
            case "COMPLETED": transaction.MarkAsCompleted("320025000000"); break;
            case "FAILED": transaction.MarkAsFailed(); break;
            case "REFUNDED": transaction.MarkAsCompleted("320025000000"); transaction.MarkAsRefunded(); break;
        }
        db.Transactions.Add(transaction);
        await db.SaveChangesAsync();
    }

    private async Task AddPendingCardSetup(string orderId)
    {
        await using var db = Db();
        db.StoredCards.Add(new StoredCard(Guid.NewGuid(), Guid.NewGuid().ToString(), orderId, "payhere"));
        await db.SaveChangesAsync();
    }

    private async Task<Transaction> Transaction(string orderId)
    {
        await using var db = Db();
        return await db.Transactions.AsNoTracking().SingleAsync(t => t.OrderId == orderId);
    }

    private async Task<StoredCard> Card(string orderId)
    {
        await using var db = Db();
        return await db.StoredCards.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.OrderId == orderId);
    }

    private TestDb Db() => new(
        new DbContextOptionsBuilder<TestDb>()
            .UseInMemoryDatabase(_dbName)
            // The card handler opens a real transaction; the in-memory provider has none to give.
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

        // No row locks in the in-memory provider; tests run one request at a time.
        public Task LockStoredCardsForUpdateAsync(string customerRef, CancellationToken cancellationToken) =>
            Task.CompletedTask;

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
