using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PaymentModule.Infrastructure.Persistence.Configurations;
using PaymentModule.Domain.Common;
using PaymentModule.Domain.Entities;

namespace PaymentModule.Infrastructure.Persistence.DbContext;

using PaymentModule.Application.Common.Interfaces;
using Microsoft.Extensions.Configuration;
using PaymentModule.Infrastructure.Persistence.Converters;

public class SecureDbContext : Microsoft.EntityFrameworkCore.DbContext, IApplicationDbContext
{
    private readonly MediatR.IPublisher _publisher;
    private readonly IOutboxTrigger _trigger;
    private readonly ICurrentUserService _currentUserService;
    private readonly IConfiguration _configuration;

    public SecureDbContext(
        DbContextOptions<SecureDbContext> options, 
        MediatR.IPublisher publisher,
        IOutboxTrigger trigger,
        ICurrentUserService currentUserService,
        IConfiguration configuration) : base(options) 
    {
        _publisher = publisher;
        _trigger = trigger;
        _currentUserService = currentUserService;
        _configuration = configuration;
    }

    public Microsoft.EntityFrameworkCore.DbSet<Transaction> Transactions => Set<Transaction>();
    public Microsoft.EntityFrameworkCore.DbSet<StoredCard> StoredCards => Set<StoredCard>();
    public Microsoft.EntityFrameworkCore.DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public Microsoft.EntityFrameworkCore.DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public Microsoft.EntityFrameworkCore.DbSet<Refund> Refunds => Set<Refund>();
    public Microsoft.EntityFrameworkCore.DbSet<FailedMessage> FailedMessages => Set<FailedMessage>();

    public async Task<Transaction?> FindTransactionForUpdateAsync(
        Guid? transactionId, string? orderId, CancellationToken cancellationToken)
    {
        EnsureWriteTransaction();

        if (transactionId is { } id)
        {
            var transaction = await LockPaymentAsync(Transactions.Where(t => t.Id == id), cancellationToken);
            if (transaction is not null) return transaction;
        }

        return string.IsNullOrEmpty(orderId)
            ? null
            : await LockPaymentAsync(Transactions.Where(t => t.OrderId == orderId), cancellationToken);
    }

    private static async Task<Transaction?> LockPaymentAsync(
        IQueryable<Transaction> payment, CancellationToken cancellationToken)
    {
        // Use an UPDATE to hold the existing payment row until commit, including against writers
        // that do not call this method. Leave the business fields and audit timestamp unchanged.
        var affected = await payment.ExecuteUpdateAsync(
            setters => setters.SetProperty(t => t.UpdatedAt, t => t.UpdatedAt), cancellationToken);

        return affected == 0 ? null : await payment.SingleAsync(cancellationToken);
    }

    public async Task<T> ExecuteStoredCardWriteAsync<T>(
        Func<CancellationToken, Task<T>> write, CancellationToken cancellationToken)
    {
        const int maxAttempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var transaction = await Database.BeginTransactionAsync(
                    IsolationLevel.Serializable, cancellationToken);
                var result = await write(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch (Exception error) when (attempt < maxAttempts && IsStoredCardWriteConflict(error))
            {
                // The transaction has rolled back. Read fresh rows and discard tracked changes
                // from any SaveChanges calls that ran before the conflict.
                foreach (var card in ChangeTracker.Entries<StoredCard>().ToList())
                    card.State = EntityState.Detached;
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(10, 35) * attempt), cancellationToken);
            }
        }
    }

    private static bool IsStoredCardWriteConflict(Exception error) => error.GetBaseException() switch
    {
        DbException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected } => true,
        // Simultaneous first activations may hit the default-card index before a serialization error.
        PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: StoredCardConfiguration.SingleDefaultIndexName
        } => true,
        _ => false
    };

    private void EnsureWriteTransaction()
    {
        if (Database.CurrentTransaction is null)
            throw new InvalidOperationException("A database transaction is required to lock payment or card writes.");
    }

    protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(SecureDbContext).Assembly);

        // --- Row-Level Security (Global Query Filter) ---
        // Only allow users to see their own cards
        // IMPORTANT: System processes (webhooks, etc.) must use .IgnoreQueryFilters()
        modelBuilder.Entity<StoredCard>().HasQueryFilter(x => x.CustomerRef == _currentUserService.CustomerRef);

        // --- Column Encryption ---
        var isEncryptionEnabled = _configuration.GetValue<bool>("Security:IsEncryptStoredData");
        
        if (isEncryptionEnabled)
        {
            var key = _configuration.GetValue<string>("Security:EncryptionKey");
            if (!string.IsNullOrEmpty(key))
            {
                var converter = new AesEncryptionConverter(key);

                modelBuilder.Entity<StoredCard>().Property(e => e.CustomerToken).HasConversion(converter);
                modelBuilder.Entity<StoredCard>().Property(e => e.CardHolderName).HasConversion(converter);
                modelBuilder.Entity<StoredCard>().Property(e => e.CardNo).HasConversion(converter);
                modelBuilder.Entity<StoredCard>().Property(e => e.CardType).HasConversion(converter);
            }
        }

        modelBuilder.Ignore<DomainEvent>();

        // Global query filter removed for Wallet (no longer exists)
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<PaymentModule.Infrastructure.Gateways.Adapters.PayPalReceipt>()
            .ToTable("PayPalReceipts").HasIndex(e => e.NextAttempt);
        modelBuilder.Entity<PaymentModule.Domain.Entities.Transaction>().HasIndex(t => t.ProviderOrderId);
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        // Dispatch Domain Events
        var domainEventEntities = ChangeTracker.Entries<BaseEntity>()
            .Where(x => x.Entity.DomainEvents.Any())
            .Select(x => x.Entity)
            .ToList();

        foreach (var entity in domainEventEntities)
        {
            var events = entity.DomainEvents.ToList();
            entity.ClearDomainEvents();
            
            foreach (var domainEvent in events)
            {
                await _publisher.Publish(domainEvent, cancellationToken);
            }
        }

        var entries = ChangeTracker.Entries<BaseEntity>();
        
        foreach (var entry in entries)
        {
            if (entry.State == EntityState.Added)
            {
                entry.Property(nameof(BaseEntity.CreatedAt)).CurrentValue = DateTime.UtcNow;
            }
            
            if (entry.State == EntityState.Modified)
            {
                entry.Property(nameof(BaseEntity.UpdatedAt)).CurrentValue = DateTime.UtcNow;
            }
        }
        
        var result = await base.SaveChangesAsync(cancellationToken);
        
        // Signal the outbox worker immediately
        _trigger?.Trigger();
        
        return result;
    }
}
