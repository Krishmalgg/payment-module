using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using PaymentModule.Domain.Entities;

namespace PaymentModule.Application.Common.Interfaces;

public interface IApplicationDbContext
{
    DbSet<Transaction> Transactions { get; }
    DbSet<StoredCard> StoredCards { get; }
    DbSet<OutboxMessage> OutboxMessages { get; }
    DbSet<Refund> Refunds { get; }
    DbSet<FailedMessage> FailedMessages { get; }
    DatabaseFacade Database { get; }

    /// <summary>
    /// Loads a payment and locks its row until the current database transaction ends. Looks up by
    /// <paramref name="transactionId"/> first, then by <paramref name="orderId"/>. Must be called
    /// inside <see cref="DatabaseFacade.BeginTransactionAsync(CancellationToken)"/>.
    /// </summary>
    Task<Transaction?> FindTransactionForUpdateAsync(Guid? transactionId, string? orderId, CancellationToken cancellationToken);

    /// <summary>
    /// Locks every stored card of <paramref name="customerRef"/> until the current database transaction
    /// ends, so changes to one customer's cards (default switch, delete, duplicate replacement) run one
    /// at a time. Must be called inside <see cref="DatabaseFacade.BeginTransactionAsync(CancellationToken)"/>,
    /// before the cards are loaded.
    /// </summary>
    Task LockStoredCardsForUpdateAsync(string customerRef, CancellationToken cancellationToken);

    Task<int> SaveChangesAsync(CancellationToken cancellationToken);
}
