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
    /// Runs a saved-card write and its reads in one transaction, retrying concurrency conflicts.
    /// The delegate can run more than once, so keep gateway calls and other external effects outside it.
    /// </summary>
    Task<T> ExecuteStoredCardWriteAsync<T>(Func<CancellationToken, Task<T>> write, CancellationToken cancellationToken);

    Task<int> SaveChangesAsync(CancellationToken cancellationToken);
}
