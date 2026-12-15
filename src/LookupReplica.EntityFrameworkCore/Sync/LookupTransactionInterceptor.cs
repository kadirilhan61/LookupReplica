using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace LookupReplica.Internal;

/// <summary>Reloads lookup tables changed inside a transaction once it commits, and forgets them if it rolls back.</summary>
internal sealed class LookupTransactionInterceptor : DbTransactionInterceptor
{
    private LookupTransactionInterceptor()
    {
    }

    public static LookupTransactionInterceptor Instance { get; } = new();

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        if (eventData.Context is { } context)
        {
            LookupChangeSynchronizer.TransactionCommitted(context);
        }
    }

    public override Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
        => eventData.Context is { } context
            ? LookupChangeSynchronizer.TransactionCommittedAsync(context, cancellationToken)
            : Task.CompletedTask;

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
    {
        if (eventData.Context is { } context)
        {
            LookupChangeSynchronizer.TransactionRolledBack(context);
        }
    }

    public override Task TransactionRolledBackAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        TransactionRolledBack(transaction, eventData);
        return Task.CompletedTask;
    }
}
