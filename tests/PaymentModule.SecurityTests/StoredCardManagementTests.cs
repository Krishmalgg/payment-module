using PaymentModule.Contracts.Common;
using PaymentModule.Contracts.Cards;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PaymentModule.Application.Common.Configuration;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Payments.Commands.CreatePaymentIntent;
using PaymentModule.Application.Features.Payments.Commands.DeleteStoredCard;
using PaymentModule.Application.Features.Payments.Commands.SetDefaultStoredCard;
using PaymentModule.Application.Features.Payments.Queries.GetCardSetup;
using PaymentModule.Application.Features.Payments.Queries.GetStoredCards;
using PaymentModule.Application.Features.Payments.Webhooks;
using PaymentModule.Domain.Entities;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;
using PaymentModule.Domain.ValueObjects;
using PaymentModule.Infrastructure.Gateways;
using Xunit;

namespace PaymentModule.SecurityTests;

/// <summary>
/// Saved-card management: delete, default card, the same card saved twice, and the
/// setup-result lookup the main server calls when the customer returns from PayHere.
/// Every scenario runs through the real handlers against an in-memory database, with a
/// fresh DbContext per step as in a real request.
/// </summary>
public class StoredCardManagementTests
{
    // ── Test doubles ─────────────────────────────────────────────────────────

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

    private sealed class RecordingGateway : IPaymentGateway
    {
        public string Provider => "payhere";
        public IReadOnlyCollection<string> SupportedCurrencies { get; } = ["LKR", "USD"];
        public List<string?> ChargedTokens { get; } = [];

        public Task<PaymentIntentResult> CreatePaymentIntent(
            TransactionId id, Money amount, IReadOnlyDictionary<string, string>? metadata,
            CancellationToken ct, string? paymentMethodToken = null)
        {
            ChargedTokens.Add(paymentMethodToken);
            return Task.FromResult(new PaymentIntentResult(
                Provider, CheckoutAction.None, PaymentStatus.Pending, null, new Dictionary<string, string>()));
        }

        public Task<CardSetupResult> InitiateCardSetup(
            string orderId, IReadOnlyDictionary<string, string>? metadata, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<WebhookResult> HandleWebhook(string payload, IDictionary<string, string> headers, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<TransactionStatusResult> GetTransactionStatus(string orderId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<RefundResult> RefundAsync(string providerRefId, decimal? amount, string currency,
            string description, CancellationToken ct) => throw new NotSupportedException();
    }

    // ── Harness ──────────────────────────────────────────────────────────────

    private const string Visa4242 = "************4242";

    private readonly string _dbName = $"cards-{Guid.NewGuid()}";
    private readonly string _user = Guid.NewGuid().ToString();
    private readonly string _otherUser = Guid.NewGuid().ToString();
    private readonly RecordingGateway _gateway = new();

    /// <summary>A fresh context on the shared in-memory store, like one request.</summary>
    private TestDb Db() => new(
        new DbContextOptionsBuilder<TestDb>()
            .UseInMemoryDatabase(_dbName)
            // The handlers open real transactions; the in-memory provider has none to give.
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    /// <summary>What add-card does: a PENDING card waiting for the provider's notification.</summary>
    private async Task<string> StartSetup(string? user = null)
    {
        var orderId = "CARD_" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        await using var db = Db();
        db.StoredCards.Add(new StoredCard(Guid.NewGuid(), user ?? _user, orderId, "payhere"));
        await db.SaveChangesAsync();
        return orderId;
    }

    /// <summary>PayHere's preapproval notification for <paramref name="orderId"/>.</summary>
    private async Task<object> Notify(
        string orderId, string token, string masked = Visa4242, string expiry = "12/30",
        string brand = "VISA", bool success = true)
    {
        await using var db = Db();
        var handler = new CardSetupWebhookHandler(db, NullLogger<CardSetupWebhookHandler>.Instance);
        var result = new WebhookResult(
            SignatureValid: true,
            EventType: WebhookEventType.CardSetup,
            Status: success ? PaymentStatus.Completed : PaymentStatus.Failed,
            OrderId: orderId,
            Card: success ? new CardDetails(token, "Test Teacher", masked, expiry, brand) : null);
        return await handler.HandleAsync(result, "payhere", CancellationToken.None);
    }

    /// <summary>Starts a setup and completes it. Returns the new card's id and the setup order id.</summary>
    private async Task<(Guid CardId, string OrderId)> AddCard(
        string token, string masked = Visa4242, string expiry = "12/30", string? user = null)
    {
        var orderId = await StartSetup(user);
        await Notify(orderId, token, masked, expiry);
        var card = await Card(orderId);
        return (card.Id, orderId);
    }

    private async Task<StoredCard> Card(string orderId)
    {
        await using var db = Db();
        return await db.StoredCards.AsNoTracking().SingleAsync(c => c.OrderId == orderId);
    }

    private async Task<StoredCard> Card(Guid id)
    {
        await using var db = Db();
        return await db.StoredCards.AsNoTracking().SingleAsync(c => c.Id == id);
    }

    private async Task<List<StoredCardDto>> List(string? user = null)
    {
        await using var db = Db();
        return await new GetStoredCardsQueryHandler(db, NullLogger<GetStoredCardsQueryHandler>.Instance)
            .Handle(new GetStoredCardsQuery(user ?? _user), CancellationToken.None);
    }

    private async Task<bool> Delete(Guid cardId, string? user = null)
    {
        await using var db = Db();
        return await new DeleteStoredCardCommandHandler(db, NullLogger<DeleteStoredCardCommandHandler>.Instance)
            .Handle(new DeleteStoredCardCommand(user ?? _user, cardId), CancellationToken.None);
    }

    private async Task<bool> SetDefault(Guid cardId, string? user = null)
    {
        await using var db = Db();
        return await new SetDefaultStoredCardCommandHandler(db, NullLogger<SetDefaultStoredCardCommandHandler>.Instance)
            .Handle(new SetDefaultStoredCardCommand(user ?? _user, cardId), CancellationToken.None);
    }

    private async Task<CardSetupStatusDto?> Lookup(string orderId, string? user = null)
    {
        await using var db = Db();
        return await new GetCardSetupQueryHandler(db)
            .Handle(new GetCardSetupQuery(user ?? _user, orderId), CancellationToken.None);
    }

    /// <summary>Charges a saved card by id, the way the main server does (UserData.PaymentMethodId).</summary>
    private async Task Charge(Guid cardId)
    {
        await using var db = Db();
        var resolver = new PaymentGatewayResolver(
            [_gateway],
            Options.Create(new PaymentGatewayOptions { Provider = "payhere" }),
            NullLogger<PaymentGatewayResolver>.Instance);
        var handler = new CreatePaymentIntentCommandHandler(resolver, db, NullLogger<CreatePaymentIntentCommandHandler>.Instance);

        await handler.Handle(
            new CreatePaymentIntentCommand(500m, "LKR", null, null, "ORD-" + Guid.NewGuid().ToString("N")[..8],
                new UserData { CustomerRef = _user.ToString(), Email = "teacher@example.com",
                             FirstName = "Test", LastName = "Teacher", PaymentMethodId = cardId },
                "payhere"),
            CancellationToken.None);
    }

    private async Task<int> DefaultsOf(string user)
    {
        await using var db = Db();
        return await db.StoredCards.CountAsync(c => c.CustomerRef == user && c.IsDefault && c.Status == StoredCardStatus.Active);
    }

    // ── Delete ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deleted_card_leaves_the_list_loses_its_token_and_cannot_be_charged()
    {
        var (cardId, _) = await AddCard("tok_1");
        await Charge(cardId);                          // sanity: chargeable before delete
        Assert.Equal(["tok_1"], _gateway.ChargedTokens);

        Assert.True(await Delete(cardId));

        Assert.Empty(await List());

        var row = await Card(cardId);
        Assert.Equal(StoredCardStatus.Deleted, row.Status);
        Assert.Null(row.CustomerToken);
        Assert.False(row.IsDefault);
        Assert.NotNull(row.DeletedAt);
        // Kept for audit.
        Assert.Equal(Visa4242, row.CardNo);
        Assert.Equal("12/30", row.CardExpiry);
        Assert.Equal("VISA", row.CardType);

        await Assert.ThrowsAsync<ArgumentException>(() => Charge(cardId));
        Assert.Single(_gateway.ChargedTokens);         // nothing new reached the gateway
    }

    [Fact]
    public async Task Deleting_twice_is_fine()
    {
        var (cardId, _) = await AddCard("tok_1");

        Assert.True(await Delete(cardId));
        Assert.True(await Delete(cardId));             // → 204 again
    }

    [Fact]
    public async Task Another_users_card_cannot_be_deleted()
    {
        var (cardId, _) = await AddCard("tok_1");

        Assert.False(await Delete(cardId, _otherUser)); // → 404
        Assert.False(await Delete(Guid.NewGuid()));     // unknown id → 404

        Assert.Equal(StoredCardStatus.Active, (await Card(cardId)).Status);
        Assert.Equal("tok_1", (await Card(cardId)).CustomerToken);
    }

    [Fact]
    public async Task Deleting_the_default_makes_the_newest_remaining_card_the_default()
    {
        var (first, _) = await AddCard("tok_1", "************1111");
        await Task.Delay(15);
        var (second, _) = await AddCard("tok_2", "************2222");
        await Task.Delay(15);
        var (third, _) = await AddCard("tok_3", "************3333");

        Assert.True((await Card(first)).IsDefault);

        Assert.True(await Delete(first));

        Assert.False((await Card(second)).IsDefault);
        Assert.True((await Card(third)).IsDefault);
        Assert.Equal(1, await DefaultsOf(_user));
    }

    [Fact]
    public async Task Deleting_a_card_that_is_not_the_default_keeps_the_default()
    {
        var (first, _) = await AddCard("tok_1", "************1111");
        var (second, _) = await AddCard("tok_2", "************2222");

        Assert.True(await Delete(second));

        Assert.True((await Card(first)).IsDefault);
    }

    [Fact]
    public async Task A_setup_completed_after_its_card_was_deleted_does_not_bring_it_back()
    {
        var orderId = await StartSetup();
        var pending = await Card(orderId);
        Assert.True(await Delete(pending.Id));          // the teacher gave up before PayHere answered

        await Notify(orderId, "tok_late");

        var row = await Card(orderId);
        Assert.Equal(StoredCardStatus.Deleted, row.Status);
        Assert.Null(row.CustomerToken);
        Assert.Empty(await List());
    }

    // ── Default card ─────────────────────────────────────────────────────────

    [Fact]
    public async Task The_first_card_becomes_the_default_and_later_ones_do_not()
    {
        var (first, _) = await AddCard("tok_1", "************1111");
        var (second, _) = await AddCard("tok_2", "************2222");

        var list = await List();
        Assert.True(list.Single(c => c.Id == first).IsDefault);
        Assert.False(list.Single(c => c.Id == second).IsDefault);
        Assert.Equal(first, list[0].Id);                // default listed first
    }

    [Fact]
    public async Task Setting_a_default_leaves_exactly_one_default()
    {
        var (first, _) = await AddCard("tok_1", "************1111");
        var (second, _) = await AddCard("tok_2", "************2222");

        Assert.True(await SetDefault(second));

        Assert.False((await Card(first)).IsDefault);
        Assert.True((await Card(second)).IsDefault);
        Assert.Equal(1, await DefaultsOf(_user));

        Assert.True(await SetDefault(second));          // already default: still fine
        Assert.Equal(1, await DefaultsOf(_user));
    }

    [Fact]
    public async Task Only_an_active_card_of_the_owner_can_become_the_default()
    {
        var (deleted, _) = await AddCard("tok_1", "************1111");
        var (duplicateOld, _) = await AddCard("tok_2", "************2222");
        var (keep, _) = await AddCard("tok_3", "************3333");
        await AddCard("tok_2b", "************2222");    // same card again → duplicateOld becomes DUPLICATE
        await Delete(deleted);
        var pendingOrder = await StartSetup();
        var pending = await Card(pendingOrder);

        Assert.Equal(StoredCardStatus.Duplicate, (await Card(duplicateOld)).Status);

        Assert.False(await SetDefault(deleted));            // DELETED → 404
        Assert.False(await SetDefault(duplicateOld));       // DUPLICATE → 404
        Assert.False(await SetDefault(pending.Id));         // not set up yet → 404
        Assert.False(await SetDefault(keep, _otherUser));   // other user's card → 404
        Assert.False(await SetDefault(Guid.NewGuid()));     // unknown → 404

        Assert.Equal(1, await DefaultsOf(_user));
        Assert.Equal(0, await DefaultsOf(_otherUser));
    }

    // ── Same card added again ────────────────────────────────────────────────

    [Fact]
    public async Task Adding_the_same_card_again_replaces_the_old_copy()
    {
        var (oldId, _) = await AddCard("tok_old");
        Assert.True((await Card(oldId)).IsDefault);

        var (newId, newOrder) = await AddCard("tok_new");

        Assert.NotEqual(oldId, newId);

        var fresh = await Card(newId);
        Assert.Equal(StoredCardStatus.Active, fresh.Status);
        Assert.Equal("tok_new", fresh.CustomerToken);
        Assert.True(fresh.IsDefault);                   // the default moved to the new card

        var old = await Card(oldId);
        Assert.Equal(StoredCardStatus.Duplicate, old.Status);
        Assert.Null(old.CustomerToken);
        Assert.False(old.IsDefault);
        Assert.Equal(newId, old.ReplacedByCardId);

        var list = await List();
        Assert.Equal(newId, Assert.Single(list).Id);    // shown once
        Assert.True(list[0].IsDefault);

        await Assert.ThrowsAsync<ArgumentException>(() => Charge(oldId));
        await Charge(newId);
        Assert.Equal(["tok_new"], _gateway.ChargedTokens);

        var setup = await Lookup(newOrder);
        Assert.NotNull(setup);
        Assert.Equal("ADDED", setup.Status);
        Assert.True(setup.ReplacedExisting);
        Assert.Equal(newId, setup.Card!.Id);
        Assert.True(setup.Card.IsDefault);
    }

    [Fact]
    public async Task Replacing_a_card_that_is_not_the_default_keeps_the_current_default()
    {
        var (defaultCard, _) = await AddCard("tok_1", "************1111");
        var (other, _) = await AddCard("tok_2", "************2222");

        var (replacement, _) = await AddCard("tok_2b", "************2222");

        Assert.True((await Card(defaultCard)).IsDefault);
        Assert.False((await Card(replacement)).IsDefault);
        Assert.Equal(StoredCardStatus.Duplicate, (await Card(other)).Status);
        Assert.Equal(2, (await List()).Count);
    }

    [Fact]
    public async Task Same_last_four_digits_with_a_different_expiry_is_a_separate_card()
    {
        var (expiring, _) = await AddCard("tok_1", expiry: "12/26");
        var (renewed, renewedOrder) = await AddCard("tok_2", expiry: "12/30");

        Assert.Equal(StoredCardStatus.Active, (await Card(expiring)).Status);
        Assert.Equal(StoredCardStatus.Active, (await Card(renewed)).Status);
        Assert.Equal(2, (await List()).Count);
        Assert.False((await Lookup(renewedOrder))!.ReplacedExisting);
    }

    [Fact]
    public async Task The_same_card_saved_by_another_user_is_not_a_duplicate()
    {
        var (mine, _) = await AddCard("tok_1");
        await AddCard("tok_2", user: _otherUser);

        Assert.Equal(StoredCardStatus.Active, (await Card(mine)).Status);
        Assert.Single(await List());
        Assert.Single(await List(_otherUser));
    }

    [Fact]
    public async Task A_repeated_notification_for_the_same_setup_changes_nothing()
    {
        var (cardId, orderId) = await AddCard("tok_1");

        await Notify(orderId, "tok_1");

        var row = await Card(cardId);
        Assert.Equal(StoredCardStatus.Active, row.Status);
        Assert.True(row.IsDefault);
        Assert.Single(await List());
    }

    // ── Setup result lookup ──────────────────────────────────────────────────

    [Fact]
    public async Task Lookup_reports_pending_then_added()
    {
        var orderId = await StartSetup();

        var before = await Lookup(orderId);
        Assert.NotNull(before);
        Assert.Equal("PENDING", before.Status);
        Assert.False(before.ReplacedExisting);
        Assert.Null(before.Card);

        await Notify(orderId, "tok_1");

        var after = await Lookup(orderId);
        Assert.NotNull(after);
        Assert.Equal("ADDED", after.Status);
        Assert.False(after.ReplacedExisting);
        Assert.NotNull(after.Card);
        Assert.Equal(Visa4242, after.Card.CardNo);
        Assert.Equal("VISA", after.Card.Brand);
        Assert.Equal("12/30", after.Card.Expiry);
        Assert.True(after.Card.IsDefault);
    }

    [Theory]
    [InlineData(PaymentStatus.Pending)]
    [InlineData(PaymentStatus.Completed)]
    public async Task Callback_without_a_token_leaves_the_setup_pending(PaymentStatus status)
    {
        var orderId = await StartSetup();
        await using (var db = Db())
        {
            var handler = new CardSetupWebhookHandler(db, NullLogger<CardSetupWebhookHandler>.Instance);
            var result = new WebhookResult(
                SignatureValid: true,
                EventType: WebhookEventType.CardSetup,
                Status: status,
                OrderId: orderId);
            await handler.HandleAsync(result, "payhere", CancellationToken.None);
        }

        Assert.Equal("PENDING", (await Lookup(orderId))!.Status);
        Assert.Empty(await List());

        await Notify(orderId, "tok_1");

        Assert.Equal("ADDED", (await Lookup(orderId))!.Status);
        Assert.Single(await List());
    }

    [Fact]
    public async Task Lookup_reports_a_failed_setup()
    {
        var orderId = await StartSetup();
        await Notify(orderId, "", success: false);

        var setup = await Lookup(orderId);
        Assert.NotNull(setup);
        Assert.Equal("FAILED", setup.Status);
        Assert.Null(setup.Card);
        Assert.Empty(await List());
    }

    [Fact]
    public async Task Lookup_of_another_users_setup_is_not_found()
    {
        var (_, orderId) = await AddCard("tok_1");

        Assert.Null(await Lookup(orderId, _otherUser));   // → 404
        Assert.Null(await Lookup("CARD_UNKNOWN"));         // → 404
    }

    [Fact]
    public async Task Lookup_never_exposes_the_token()
    {
        // The response types themselves have no token field.
        Assert.DoesNotContain(typeof(CardSetupStatusDto).GetProperties(), p => p.Name.Contains("Token"));
        Assert.DoesNotContain(typeof(CardSetupCardDto).GetProperties(), p => p.Name.Contains("Token"));
    }
}
