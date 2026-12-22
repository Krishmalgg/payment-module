// These tests deliberately send the refused raw-token fields (marked [Obsolete] in Contracts).
#pragma warning disable CS0618

using PaymentModule.Contracts.Common;
using PaymentModule.Contracts.Cards;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PaymentModule.Application.Common.Configuration;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Payments.Commands.AddCard;
using PaymentModule.Application.Features.Payments.Commands.CreatePaymentIntent;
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
/// With more than one gateway, every operation must reach the RIGHT one:
///   - a stored card is charged only through the gateway that issued its token;
///   - a currency is accepted only if the chosen gateway takes it;
///   - a card setup can only be completed by the gateway it was started with.
/// </summary>
public class GatewayRoutingTests
{
    // ── Test doubles ─────────────────────────────────────────────────────────

    /// <summary>Gateway that records what it was asked to charge.</summary>
    private sealed class RecordingGateway : IPaymentGateway
    {
        public RecordingGateway(string provider, params string[] currencies)
        {
            Provider = provider;
            SupportedCurrencies = currencies.Length > 0 ? currencies : ["LKR", "USD"];
        }

        public string Provider { get; }
        public IReadOnlyCollection<string> SupportedCurrencies { get; }
        public int Charges { get; private set; }
        public string? LastToken { get; private set; }
        public IReadOnlyDictionary<string, string>? LastCardSetupMetadata { get; private set; }

        public Task<PaymentIntentResult> CreatePaymentIntent(
            TransactionId id, Money amount, IReadOnlyDictionary<string, string>? metadata,
            CancellationToken ct, string? paymentMethodToken = null)
        {
            Charges++;
            LastToken = paymentMethodToken;
            return Task.FromResult(new PaymentIntentResult(
                Provider, CheckoutAction.None, PaymentStatus.Pending, null, new Dictionary<string, string>()));
        }

        public Task<CardSetupResult> InitiateCardSetup(
            string orderId, IReadOnlyDictionary<string, string>? metadata, CancellationToken ct)
        {
            LastCardSetupMetadata = metadata;
            return Task.FromResult(new CardSetupResult(Provider, CheckoutAction.Redirect, "https://example.test", new Dictionary<string, string>()));
        }

        public Task<WebhookResult> HandleWebhook(string payload, IDictionary<string, string> headers, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<TransactionStatusResult> GetTransactionStatus(string orderId, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<RefundResult> RefundAsync(string providerRefId, decimal? amount, string currency,
            string description, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>Minimal in-memory IApplicationDbContext (same shape as in ReconciliationTests).</summary>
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

    // ── Harness ──────────────────────────────────────────────────────────────

    private static readonly string User = Guid.NewGuid().ToString();

    private static TestDb NewDb() => new(
        new DbContextOptionsBuilder<TestDb>()
            .UseInMemoryDatabase($"routing-{Guid.NewGuid()}")
            .Options);

    private static PaymentGatewayResolver Resolver(string defaultProvider, params IPaymentGateway[] gateways) =>
        new(gateways,
            Options.Create(new PaymentGatewayOptions { Provider = defaultProvider }),
            NullLogger<PaymentGatewayResolver>.Instance);

    private static StoredCard ActiveCard(TestDb db, string provider, string token = "tok_123")
    {
        var card = new StoredCard(Guid.NewGuid(), User, "CARD_" + Guid.NewGuid().ToString("N")[..8], provider);
        card.Activate(token, "Test Buyer", "************4242", "12/30", "VISA");
        db.StoredCards.Add(card);
        db.SaveChanges();
        return card;
    }

    private static CreatePaymentIntentCommand Pay(Guid? cardId = null, string? provider = null, string currency = "LKR") =>
        new(500m, currency, null, null, "ORD-" + Guid.NewGuid().ToString("N")[..8],
            new UserData { CustomerRef = User.ToString(), Email = "buyer@example.com",
                         FirstName = "Test", LastName = "Buyer", PaymentMethodId = cardId },
            provider);

    private static CreatePaymentIntentCommandHandler PayHandler(TestDb db, IPaymentGatewayResolver resolver) =>
        new(resolver, db, NullLogger<CreatePaymentIntentCommandHandler>.Instance);

    // ── Stored cards decide the gateway ──────────────────────────────────────

    [Fact]
    public void Stored_card_requires_a_provider_and_stores_it_lowercase()
    {
        Assert.Throws<ArgumentException>(() => new StoredCard(Guid.NewGuid(), User, "CARD_1", " "));

        var card = new StoredCard(Guid.NewGuid(), User, "CARD_1", " PayHere ");
        Assert.Equal("payhere", card.Provider);
    }

    [Fact]
    public async Task Paying_with_a_stored_card_charges_its_token_through_its_gateway_not_the_default()
    {
        using var db = NewDb();
        var payhere = new RecordingGateway("payhere");
        var paypal = new RecordingGateway("paypal");
        var card = ActiveCard(db, "payhere", token: "payhere_token");

        // Default is PayPal; the request names the card's gateway, so PayHere takes it.
        var response = await PayHandler(db, Resolver("paypal", payhere, paypal))
            .Handle(Pay(cardId: card.Id, provider: "payhere"), CancellationToken.None);

        Assert.Equal("payhere", response.Provider);
        Assert.Equal(1, payhere.Charges);
        Assert.Equal("payhere_token", payhere.LastToken);   // token read from our database
        Assert.Equal(0, paypal.Charges);
    }

    [Fact]
    public async Task Paying_with_a_stored_card_without_naming_the_gateway_is_refused()
    {
        using var db = NewDb();
        var payhere = new RecordingGateway("payhere");
        var card = ActiveCard(db, "payhere");

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            PayHandler(db, Resolver("payhere", payhere))
                .Handle(Pay(cardId: card.Id), CancellationToken.None));

        Assert.Contains("Provider is required", ex.Message);
        Assert.Equal(0, payhere.Charges);
        Assert.Empty(db.Transactions);

        // Thrown inside an async handler: the API must still recognise it as ours and answer 400.
        Assert.True(PaymentModule.Api.Middleware.BadRequestExceptionFilter.IsThrownByOurCode(ex));
    }

    // ── Raw card tokens are refused ──────────────────────────────────────────

    [Theory]
    [InlineData("customerToken")]
    [InlineData("paymentMethodToken")]
    public async Task A_raw_card_token_is_refused_even_for_the_users_own_card(string field)
    {
        using var db = NewDb();
        var payhere = new RecordingGateway("payhere");
        ActiveCard(db, "payhere", token: "my_own_token");

        var user = new UserData { CustomerRef = User.ToString(), Email = "buyer@example.com",
            FirstName = "Test", LastName = "Buyer",
            CustomerToken = field == "customerToken" ? "my_own_token" : null,
            PaymentMethodToken = field == "paymentMethodToken" ? "my_own_token" : null };

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            PayHandler(db, Resolver("payhere", payhere))
                .Handle(new CreatePaymentIntentCommand(500m, "LKR", null, null, "ORD-RAW", user, "payhere"),
                        CancellationToken.None));

        Assert.Contains("PaymentMethodId", ex.Message);
        Assert.Equal(0, payhere.Charges);
        Assert.Empty(db.Transactions);
    }

    [Fact]
    public async Task Another_users_card_token_cannot_be_charged()
    {
        using var db = NewDb();
        var payhere = new RecordingGateway("payhere");
        var victimCard = new StoredCard(Guid.NewGuid(), Guid.NewGuid().ToString(), "CARD_VICTIM", "payhere");
        victimCard.Activate("victim_token", "Victim", "************1111", "12/30", "VISA");
        db.StoredCards.Add(victimCard);
        db.SaveChanges();

        // Neither the victim's token nor the victim's card id works for another user.
        var byToken = new UserData { CustomerRef = User.ToString(), Email = "buyer@example.com",
            FirstName = "Test", LastName = "Buyer", CustomerToken = "victim_token" };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PayHandler(db, Resolver("payhere", payhere))
                .Handle(new CreatePaymentIntentCommand(500m, "LKR", null, null, "ORD-T", byToken, "payhere"),
                        CancellationToken.None));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            PayHandler(db, Resolver("payhere", payhere))
                .Handle(Pay(cardId: victimCard.Id, provider: "payhere"), CancellationToken.None));

        Assert.Equal(0, payhere.Charges);
    }

    [Fact]
    public void The_stored_cards_response_has_no_token()
    {
        Assert.DoesNotContain(typeof(StoredCardDto).GetProperties(),
            p => p.Name.Contains("Token", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Naming_a_different_gateway_for_a_stored_card_is_refused_and_nothing_is_charged()
    {
        using var db = NewDb();
        var payhere = new RecordingGateway("payhere");
        var paypal = new RecordingGateway("paypal");
        var card = ActiveCard(db, "payhere");

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            PayHandler(db, Resolver("payhere", payhere, paypal))
                .Handle(Pay(cardId: card.Id, provider: "paypal"), CancellationToken.None));

        Assert.Contains("payhere", ex.Message);
        Assert.Equal(0, payhere.Charges);
        Assert.Equal(0, paypal.Charges);
        Assert.Empty(db.Transactions);
    }

    [Fact]
    public async Task Naming_the_cards_own_gateway_in_any_case_is_allowed()
    {
        using var db = NewDb();
        var payhere = new RecordingGateway("payhere");
        var card = ActiveCard(db, "payhere");

        var response = await PayHandler(db, Resolver("payhere", payhere))
            .Handle(Pay(cardId: card.Id, provider: "PayHere"), CancellationToken.None);

        Assert.Equal("payhere", response.Provider);
    }

    [Fact]
    public async Task Without_a_stored_card_the_customers_chosen_gateway_is_used()
    {
        using var db = NewDb();
        var payhere = new RecordingGateway("payhere");
        var paypal = new RecordingGateway("paypal", "USD");

        var response = await PayHandler(db, Resolver("payhere", payhere, paypal))
            .Handle(Pay(provider: "paypal", currency: "USD"), CancellationToken.None);

        Assert.Equal("paypal", response.Provider);
        Assert.Equal(1, paypal.Charges);
        Assert.Equal(0, payhere.Charges);
    }

    // ── Currency is checked against the gateway that takes the payment ───────

    [Fact]
    public async Task A_currency_the_chosen_gateway_does_not_take_is_refused_before_anything_is_saved()
    {
        using var db = NewDb();
        var payhere = new RecordingGateway("payhere", "LKR", "USD");
        var paypal = new RecordingGateway("paypal", "USD", "EUR");   // no LKR

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            PayHandler(db, Resolver("payhere", payhere, paypal))
                .Handle(Pay(provider: "paypal", currency: "LKR"), CancellationToken.None));

        Assert.Contains("paypal does not accept LKR", ex.Message);
        Assert.Equal(0, paypal.Charges);
        Assert.Empty(db.Transactions);
    }

    [Fact]
    public async Task Currency_is_checked_against_the_stored_cards_gateway()
    {
        using var db = NewDb();
        var payhere = new RecordingGateway("payhere", "LKR");
        var paypal = new RecordingGateway("paypal", "USD", "EUR");
        var card = ActiveCard(db, "paypal");

        // LKR would be fine for the default (PayHere), but the card belongs to PayPal.
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            PayHandler(db, Resolver("payhere", payhere, paypal))
                .Handle(Pay(cardId: card.Id, provider: "paypal", currency: "LKR"), CancellationToken.None));

        Assert.Contains("paypal does not accept LKR", ex.Message);

        Assert.Equal(0, paypal.Charges);
        Assert.Equal(0, payhere.Charges);
    }

    // ── Add card / list cards ────────────────────────────────────────────────

    [Fact]
    public async Task Adding_a_card_records_the_gateway_that_will_issue_its_token()
    {
        using var db = NewDb();
        var resolver = Resolver("payhere", new RecordingGateway("payhere"), new RecordingGateway("paypal"));

        await new AddCardCommandHandler(db, resolver, NullLogger<AddCardCommandHandler>.Instance)
            .Handle(new AddCardCommand(User, Provider: "paypal"), CancellationToken.None);

        var card = Assert.Single(db.StoredCards);
        Assert.Equal("paypal", card.Provider);
    }

    [Fact]
    public async Task Adding_a_card_passes_the_customer_details_to_the_gateway()
    {
        using var db = NewDb();
        var payhere = new RecordingGateway("payhere");
        var user = new UserData {
            CustomerRef = User.ToString(), FirstName = "Nimal", LastName = "Perera",
            Email = "nimal@example.com", Phone = "0771234567",
            Billing = new BillingAddress { Line1 = "12 Galle Rd", City = "Colombo", Country = "LK" } };

        await new AddCardCommandHandler(db, Resolver("payhere", payhere), NullLogger<AddCardCommandHandler>.Instance)
            .Handle(new AddCardCommand(User, UserData: user), CancellationToken.None);

        var meta = payhere.LastCardSetupMetadata!;
        Assert.Equal(User.ToString(), meta["user_id"]);
        Assert.Equal("Nimal", meta["first_name"]);
        Assert.Equal("Perera", meta["last_name"]);
        Assert.Equal("nimal@example.com", meta["email"]);
        Assert.Equal("0771234567", meta["phone"]);
        Assert.Equal("12 Galle Rd", meta["address"]);
        Assert.Equal("Colombo", meta["city"]);
        Assert.Equal("LK", meta["country"]);
    }

    [Fact]
    public async Task Adding_a_card_without_customer_details_sends_only_the_user_id()
    {
        using var db = NewDb();
        var payhere = new RecordingGateway("payhere");

        await new AddCardCommandHandler(db, Resolver("payhere", payhere), NullLogger<AddCardCommandHandler>.Instance)
            .Handle(new AddCardCommand(User), CancellationToken.None);

        var meta = payhere.LastCardSetupMetadata!;
        Assert.Equal(User.ToString(), meta["user_id"]);
        Assert.False(meta.ContainsKey("first_name"));
        Assert.False(meta.ContainsKey("email"));
    }

    [Fact]
    public async Task Adding_a_card_stores_it_against_the_command_user_not_the_user_data_one()
    {
        using var db = NewDb();
        var payhere = new RecordingGateway("payhere");
        var other = new UserData { CustomerRef = Guid.NewGuid().ToString(), FirstName = "Other" };

        await new AddCardCommandHandler(db, Resolver("payhere", payhere), NullLogger<AddCardCommandHandler>.Instance)
            .Handle(new AddCardCommand(User, UserData: other), CancellationToken.None);

        Assert.Equal(User.ToString(), payhere.LastCardSetupMetadata!["user_id"]);
        Assert.Equal(User, Assert.Single(db.StoredCards).CustomerRef);
    }

    [Fact]
    public async Task Stored_cards_can_be_filtered_by_gateway()
    {
        using var db = NewDb();
        var payhereCard = ActiveCard(db, "payhere");
        var paypalCard = ActiveCard(db, "paypal");
        var handler = new GetStoredCardsQueryHandler(db, NullLogger<GetStoredCardsQueryHandler>.Instance);

        var all = await handler.Handle(new GetStoredCardsQuery(User), CancellationToken.None);
        var onlyPayPal = await handler.Handle(new GetStoredCardsQuery(User, "PayPal"), CancellationToken.None);

        Assert.Equal(2, all.Count);
        var card = Assert.Single(onlyPayPal);
        Assert.Equal(paypalCard.Id, card.Id);
        Assert.Equal("paypal", card.Provider);
        Assert.DoesNotContain(onlyPayPal, c => c.Id == payhereCard.Id);
    }

    // ── Card setup webhooks ──────────────────────────────────────────────────

    [Fact]
    public async Task A_card_setup_cannot_be_completed_by_a_different_gateways_webhook()
    {
        using var db = NewDb();
        var card = new StoredCard(Guid.NewGuid(), User, "CARD_SETUP_1", "payhere");
        db.StoredCards.Add(card);
        db.SaveChanges();

        var webhook = new WebhookResult(
            SignatureValid: true,
            EventType: WebhookEventType.CardSetup,
            Status: PaymentStatus.Completed,
            OrderId: "CARD_SETUP_1",
            Card: new CardDetails("forged_token", "Mallory", "****1111", "01/30", "VISA"));

        await new CardSetupWebhookHandler(db, NullLogger<CardSetupWebhookHandler>.Instance)
            .HandleAsync(webhook, "paypal", CancellationToken.None);

        var stored = Assert.Single(db.StoredCards);
        Assert.Equal("PENDING", stored.Status);
        Assert.Null(stored.CustomerToken);
    }
}
