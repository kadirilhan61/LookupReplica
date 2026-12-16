using System.Runtime.CompilerServices;
using System.Transactions;
using Microsoft.EntityFrameworkCore;

namespace LookupReplica.Internal;

/// <summary>
/// Reloads cached lookup tables after they change through EF Core. Changes inside a transaction are
/// reloaded only once it commits, so the cache never holds rows that may still be rolled back.
/// </summary>
internal static class LookupChangeSynchronizer
{
    private static readonly ConditionalWeakTable<DbContext, State> States = new();

    /// <summary>Notes which cached tables have pending changes, before <c>SaveChanges</c> writes them.</summary>
    public static void CaptureSaving(DbContext context)
    {
        var lookups = LookupModelInfo.For(context.Model);
        if (!lookups.HasCacheableTables || LookupReplicaRuntime.From(context) is null)
        {
            return;
        }

        HashSet<string>? changed = null;
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
                && lookups.Find(entry.Metadata) is { IsCacheable: true } table)
            {
                (changed ??= new HashSet<string>(StringComparer.Ordinal)).Add(table.EntityType.Name);
            }
        }

        if (changed is not null)
        {
            States.GetOrCreateValue(context).Saving = changed;
        }
        else if (States.TryGetValue(context, out var state))
        {
            state.Saving = null;
        }
    }

    public static void SaveCompleted(DbContext context)
    {
        if (TakeSaving(context) is { } changed)
        {
            TablesChanged(context, changed);
        }
    }

    // The async reloads take no cancellation token: they run after the change was committed, and
    // stopping halfway would leave stale rows in the cache.
    public static Task SaveCompletedAsync(DbContext context)
        => TakeSaving(context) is { } changed
            ? TablesChangedAsync(context, changed)
            : Task.CompletedTask;

    public static void SaveFailed(DbContext context) => TakeSaving(context);

    public static void TablesChanged(DbContext context, IReadOnlyCollection<string> tables)
    {
        if (LookupReplicaRuntime.From(context) is { } runtime && !DeferUntilCommit(context, runtime, tables))
        {
            runtime.Loader.ReloadChanged(context, tables);
        }
    }

    public static Task TablesChangedAsync(DbContext context, IReadOnlyCollection<string> tables)
        => LookupReplicaRuntime.From(context) is { } runtime && !DeferUntilCommit(context, runtime, tables)
            ? runtime.Loader.ReloadChangedAsync(context, tables)
            : Task.CompletedTask;

    public static void TransactionCommitted(DbContext context)
    {
        if (TakePending(context) is { } pending && LookupReplicaRuntime.From(context) is { } runtime)
        {
            runtime.Loader.ReloadChanged(context, pending);
        }
    }

    public static Task TransactionCommittedAsync(DbContext context)
        => TakePending(context) is { } pending && LookupReplicaRuntime.From(context) is { } runtime
            ? runtime.Loader.ReloadChangedAsync(context, pending)
            : Task.CompletedTask;

    public static void TransactionRolledBack(DbContext context) => TakePending(context);

    private static bool DeferUntilCommit(DbContext context, LookupReplicaRuntime runtime, IReadOnlyCollection<string> tables)
    {
        if (context.Database.CurrentTransaction is not null)
        {
            var state = States.GetOrCreateValue(context);
            (state.PendingCommit ??= new HashSet<string>(StringComparer.Ordinal)).UnionWith(tables);
            return true;
        }

        if (Transaction.Current is { } ambient)
        {
            var changed = tables.ToHashSet(StringComparer.Ordinal);

            // Captured now: the scope usually completes after the context that saved, and its scope, were disposed.
            var target = DatabaseTarget.Capture(context) with { OpenFromNewScope = true };
            ambient.TransactionCompleted += (_, e) =>
            {
                if (e.Transaction?.TransactionInformation.Status != TransactionStatus.Committed)
                {
                    return;
                }

                // The reload must not enlist in the transaction that just completed.
                using var suppress = new TransactionScope(TransactionScopeOption.Suppress);
                runtime.Loader.ReloadChanged(target, changed);
            };
            return true;
        }

        return false;
    }

    private static HashSet<string>? TakeSaving(DbContext context)
    {
        if (!States.TryGetValue(context, out var state))
        {
            return null;
        }

        var changed = state.Saving;
        state.Saving = null;
        return changed;
    }

    private static HashSet<string>? TakePending(DbContext context)
    {
        if (!States.TryGetValue(context, out var state))
        {
            return null;
        }

        var pending = state.PendingCommit;
        state.PendingCommit = null;
        return pending;
    }

    private sealed class State
    {
        public HashSet<string>? Saving { get; set; }

        public HashSet<string>? PendingCommit { get; set; }
    }
}
