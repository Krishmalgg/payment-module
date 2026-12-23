using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using PaymentModule.Application.Common.Interfaces;
using PaymentModule.Application.Features.Payments.Webhooks;
using PaymentModule.Domain.Enums;
using PaymentModule.Domain.Ports;
using PaymentModule.Domain.ValueObjects;
using PaymentModule.Domain.Entities;
using PaymentModule.Infrastructure.Persistence.DbContext;

namespace PaymentModule.SecurityTests;

public sealed class PersistenceLockingTests
{
    private const string TestConnectionVariable = "PAYMENT_LOCK_TEST_DB";

    [LockDatabaseFact]
    public async Task Concurrent_first_card_setup_retries_and_creates_one_reservation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var customer = Guid.NewGuid().ToString();
        var order = "card-" + Guid.NewGuid().ToString("N");
        var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var emptyReads = 0;
        var attempts = 0;

        await using var first = CreateContext();
        await first.Database.MigrateAsync(ct);
        await using var second = CreateContext();
        var results = await Task.WhenAll(
            first.ExecuteStoredCardWriteAsync(token => Reserve(first, token), ct),
            second.ExecuteStoredCardWriteAsync(token => Reserve(second, token), ct));

        Assert.Single(results, created => created);
        Assert.True(attempts >= 3);
        Assert.Equal(1, await first.StoredCards.IgnoreQueryFilters()
            .CountAsync(card => card.CustomerRef == customer && card.OrderId == order, ct));

        async Task<bool> Reserve(SecureDbContext db, CancellationToken token)
        {
            Interlocked.Increment(ref attempts);
            var exists = await db.StoredCards.IgnoreQueryFilters().AnyAsync(
                card => card.CustomerRef == customer && card.OrderId == order, token);
            if (exists) return false;

            if (Interlocked.Increment(ref emptyReads) == 2) bothRead.SetResult();
            await bothRead.Task.WaitAsync(token);
            db.StoredCards.Add(new StoredCard(Guid.NewGuid(), customer, order, "payhere"));
            await db.SaveChangesAsync(token);
            return true;
        }
    }

    [LockDatabaseFact]
    public async Task Concurrent_card_activations_leave_one_default()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var customer = Guid.NewGuid().ToString();
        var firstOrder = "card-" + Guid.NewGuid().ToString("N");
        var secondOrder = "card-" + Guid.NewGuid().ToString("N");

        await using var first = CreateContext();
        await first.Database.MigrateAsync(ct);
        first.StoredCards.AddRange(
            new StoredCard(Guid.NewGuid(), customer, firstOrder, "payhere"),
            new StoredCard(Guid.NewGuid(), customer, secondOrder, "payhere"));
        await first.SaveChangesAsync(ct);
        first.ChangeTracker.Clear();

        await using var second = CreateContext();
        await Task.WhenAll(
            Activate(first, firstOrder, "test-token-one", "************4242"),
            Activate(second, secondOrder, "test-token-two", "************5555"));

        var active = await first.StoredCards.IgnoreQueryFilters().AsNoTracking()
            .Where(card => card.CustomerRef == customer && card.Status == StoredCardStatus.Active)
            .ToListAsync(ct);
        Assert.Equal(2, active.Count);
        Assert.Single(active, card => card.IsDefault);

        Task<object> Activate(SecureDbContext db, string order, string token, string masked) =>
            new CardSetupWebhookHandler(db, NullLogger<CardSetupWebhookHandler>.Instance).HandleAsync(
                new WebhookResult(SignatureValid: true, EventType: WebhookEventType.CardSetup,
                    Status: PaymentStatus.Completed, OrderId: order,
                    Card: new CardDetails(token, "Test Customer", masked, "12/30", "VISA")),
                "payhere", ct);
    }

    [LockDatabaseFact]
    public async Task Refund_read_waits_for_the_payment_write_and_reads_the_committed_state()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var payment = new Transaction(Guid.NewGuid(), "order-" + Guid.NewGuid().ToString("N"),
            Guid.NewGuid().ToString(), 100m, "LKR", "payhere", "Test Customer");

        await using var first = CreateContext();
        await first.Database.MigrateAsync(ct);
        first.Transactions.Add(payment);
        await first.SaveChangesAsync(ct);
        first.ChangeTracker.Clear();

        await using var second = CreateContext();
        await using var firstTransaction = await first.Database.BeginTransactionAsync(ct);
        var locked = await first.FindTransactionForUpdateAsync(Guid.NewGuid(), payment.OrderId, ct);
        Assert.NotNull(locked);
        Assert.Null(locked.UpdatedAt);

        await using var secondTransaction = await second.Database.BeginTransactionAsync(ct);
        var lockAttempt = second.FindTransactionForUpdateAsync(payment.Id, null, ct);
        var acquiredBeforeCommit = await Task.WhenAny(lockAttempt, Task.Delay(200, ct)) == lockAttempt;
        locked.MarkAsCompleted("test-provider-ref", 100m, "LKR");
        await first.SaveChangesAsync(ct);

        await firstTransaction.CommitAsync(ct);
        var read = await lockAttempt;
        Assert.False(acquiredBeforeCommit);
        Assert.NotNull(read);
        Assert.Equal("COMPLETED", read.Status);
        Assert.Equal(100m, read.ChargedAmount);
        Assert.Equal(locked.UpdatedAt!.Value.Ticks / 10, read.UpdatedAt!.Value.Ticks / 10);
        await secondTransaction.CommitAsync(ct);
    }

    private static SecureDbContext CreateContext()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(TestConnectionVariable));
        if (connection.Database?.StartsWith("paymodule_lock_tests_", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Use a dedicated paymodule_lock_tests_* database.");

        return new SecureDbContext(new DbContextOptionsBuilder<SecureDbContext>()
            .UseNpgsql(connection.ConnectionString).Options,
            new NoNotifications(), new OutboxSignal(), new AnonymousCustomer(), new ConfigurationBuilder().Build());
    }

    private sealed class LockDatabaseFactAttribute : FactAttribute
    {
        public LockDatabaseFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(TestConnectionVariable)))
                Skip = $"Set {TestConnectionVariable} to run against a dedicated PostgreSQL test database.";
        }
    }

    private sealed class NoNotifications : IPublisher
    {
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class OutboxSignal : IOutboxTrigger
    {
        public Task WaitForTriggerAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Trigger() { }
    }

    private sealed class AnonymousCustomer : ICurrentUserService
    {
        public string? CustomerRef => null;
    }
}
