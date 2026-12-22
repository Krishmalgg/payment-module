using Microsoft.EntityFrameworkCore;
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

    /// <summary>
    /// SELECT ... FOR UPDATE (PostgreSQL). The row stays locked until the surrounding
    /// transaction commits or rolls back, so concurrent refunds on one payment queue up.
    /// </summary>
    public async Task<Transaction?> FindTransactionForUpdateAsync(Guid? transactionId, string? orderId, CancellationToken cancellationToken)
    {
        if (transactionId is { } id)
        {
            var byId = await Transactions
                .FromSqlInterpolated($"SELECT * FROM transactions WHERE id = {id} FOR UPDATE")
                .FirstOrDefaultAsync(cancellationToken);

            if (byId != null)
            {
                return byId;
            }
        }

        if (!string.IsNullOrEmpty(orderId))
        {
            return await Transactions
                .FromSqlInterpolated($"SELECT * FROM transactions WHERE order_id = {orderId} FOR UPDATE")
                .FirstOrDefaultAsync(cancellationToken);
        }

        return null;
    }

    /// <summary>
    /// SELECT ... FOR UPDATE on the customer's StoredCards rows (PostgreSQL). A second request for
    /// the same customer waits here until the first one commits, then reads the committed state.
    /// </summary>
    public async Task LockStoredCardsForUpdateAsync(string customerRef, CancellationToken cancellationToken)
    {
        // Serialize creation too, when there are no card rows to lock yet.
        await Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({customerRef}, 0))", cancellationToken);
        await Database.ExecuteSqlInterpolatedAsync(
            $@"SELECT 1 FROM ""StoredCards"" WHERE ""CustomerRef"" = {customerRef} FOR UPDATE",
            cancellationToken);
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
