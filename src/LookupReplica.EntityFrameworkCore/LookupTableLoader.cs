using System.Collections.Concurrent;
using System.Reflection;
using LookupReplica.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LookupReplica;

/// <summary>
/// Reads lookup tables from the database into the cache. Runs at startup and after changes; call it
/// yourself to load without a host or to reload after the database was changed outside EF Core.
/// </summary>
public sealed class LookupTableLoader
{
    private delegate Task<Array?> RowLoader(DbContext context, bool sync, int maxRowCount, CancellationToken cancellationToken);

    private static readonly MethodInfo LoadRowsMethod =
        typeof(LookupTableLoader).GetMethod(nameof(LoadRowsAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly ConcurrentDictionary<Type, RowLoader> RowLoaders = new();

    private readonly ConcurrentDictionary<string, KeyState> _keys = new(StringComparer.Ordinal);
    private long _sequence;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILookupCacheProvider _cache;
    private readonly LookupReplicaOptions _options;
    private readonly ILogger<LookupTableLoader> _logger;

    /// <summary>Creates the loader. Resolve it from dependency injection instead of calling this.</summary>
    /// <param name="scopeFactory">Creates the scope a fresh context is resolved from.</param>
    /// <param name="cache">The cache the tables are written to.</param>
    /// <param name="options">The LookupReplica options.</param>
    /// <param name="logger">The logger.</param>
    public LookupTableLoader(
        IServiceScopeFactory scopeFactory,
        ILookupCacheProvider cache,
        LookupReplicaOptions options,
        ILogger<LookupTableLoader> logger)
    {
        _scopeFactory = scopeFactory;
        _cache = cache;
        _options = options;
        _logger = logger;
    }

    /// <summary>Loads every lookup table of <typeparamref name="TContext"/>.</summary>
    /// <typeparam name="TContext">The context type, as registered with <c>AddDbContext</c>.</typeparam>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>A task that completes when every table was loaded or skipped.</returns>
    public Task LoadAllAsync<TContext>(CancellationToken cancellationToken = default)
        where TContext : DbContext
        => LoadAllAsync(typeof(TContext), cancellationToken);

    /// <summary>Loads every lookup table of <paramref name="contextType"/>.</summary>
    /// <param name="contextType">The context type, as registered with <c>AddDbContext</c>.</param>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>A task that completes when every table was loaded or skipped.</returns>
    public Task LoadAllAsync(Type contextType, CancellationToken cancellationToken = default)
        => LoadAsync(contextType, filter: null, _options.ThrowOnLoadFailure, sync: false, cancellationToken);

    /// <summary>Reloads the given lookup tables of <paramref name="contextType"/>.</summary>
    /// <param name="contextType">The context type, as registered with <c>AddDbContext</c>.</param>
    /// <param name="entityTypes">The CLR types of the tables' root entities.</param>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>A task that completes when the tables were reloaded or skipped.</returns>
    public Task ReloadAsync(Type contextType, IEnumerable<Type> entityTypes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entityTypes);
        var wanted = entityTypes.ToHashSet();
        return LoadAsync(contextType, table => wanted.Contains(table.ClrType), _options.ThrowOnLoadFailure, sync: false, cancellationToken);
    }

    /// <summary>Reloads the given lookup tables of <paramref name="contextType"/>.</summary>
    /// <param name="contextType">The context type, as registered with <c>AddDbContext</c>.</param>
    /// <param name="entityTypes">The CLR types of the tables' root entities.</param>
    public void Reload(Type contextType, IEnumerable<Type> entityTypes)
    {
        ArgumentNullException.ThrowIfNull(entityTypes);
        var wanted = entityTypes.ToHashSet();
        LoadAsync(contextType, table => wanted.Contains(table.ClrType), _options.ThrowOnLoadFailure, sync: true, default)
            .GetAwaiter().GetResult();
    }

    /// <summary>
    /// Reloads tables after a change. Never throws and cannot be canceled: the change is already
    /// committed, so stopping halfway would leave stale rows in the cache. A table that cannot be
    /// reloaded is dropped from the cache.
    /// </summary>
    internal Task ReloadChangedAsync(Type contextType, IReadOnlyCollection<string> tableNames)
        => SafelyAsync(() => LoadAsync(contextType, table => tableNames.Contains(table.EntityType.Name), throwOnFailure: false, sync: false, CancellationToken.None), contextType);

    /// <summary>Reloads tables after a change. Never throws: a table that cannot be reloaded is dropped from the cache.</summary>
    internal void ReloadChanged(Type contextType, IReadOnlyCollection<string> tableNames)
    {
        try
        {
            LoadAsync(contextType, table => tableNames.Contains(table.EntityType.Name), throwOnFailure: false, sync: true, default)
                .GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Could not reload changed lookup tables of {Context}.", contextType.Name);
        }
    }

    private async Task SafelyAsync(Func<Task> load, Type contextType)
    {
        try
        {
            await load().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Could not reload changed lookup tables of {Context}.", contextType.Name);
        }
    }

    private async Task LoadAsync(
        Type contextType,
        Func<LookupTableInfo, bool>? filter,
        bool throwOnFailure,
        bool sync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contextType);
        if (!typeof(DbContext).IsAssignableFrom(contextType))
        {
            throw new ArgumentException($"{contextType.FullName} is not a DbContext.", nameof(contextType));
        }

        EnsureProviderMatchesMode();

        var scope = _scopeFactory.CreateAsyncScope();
        try
        {
            var context = (DbContext)scope.ServiceProvider.GetRequiredService(contextType);
            foreach (var table in LookupModelInfo.For(context.Model).Tables)
            {
                if (filter is null || filter(table))
                {
                    await LoadTableAsync(context, table, throwOnFailure, sync, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (sync)
            {
                scope.Dispose();
            }
            else
            {
                await scope.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task LoadTableAsync(
        DbContext context,
        LookupTableInfo table,
        bool throwOnFailure,
        bool sync,
        CancellationToken cancellationToken)
    {
        var name = table.EntityType.DisplayName();
        if (!table.IsCacheable)
        {
            _logger.LogWarning("Lookup table {Table} is not cached: {Reason}.", name, table.NotCacheableReason);
            return;
        }

        var key = LookupCacheKeys.For(_options.KeyPrefix, context.GetType(), table.EntityType.Name);

        // A load that starts later reads newer rows, so only it may replace what an earlier load stored.
        var generation = Interlocked.Increment(ref _sequence);
        try
        {
            var loadRows = RowLoaders.GetOrAdd(table.ClrType, CreateRowLoader);
            var rows = await loadRows(context, sync, _options.MaxRowCount, cancellationToken).ConfigureAwait(false);
            if (rows is null)
            {
                _logger.LogWarning(
                    "Lookup table {Table} has more than {MaxRowCount} rows and is not cached; its queries go to the database.",
                    name,
                    _options.MaxRowCount);
                await StoreAsync(key, generation, snapshot: null, sync).ConfigureAwait(false);
                return;
            }

            var snapshot = new LookupSnapshot(table.ClrType, rows, DateTimeOffset.UtcNow, DatabaseIdentity.Of(context));
            if (await StoreAsync(key, generation, snapshot, sync).ConfigureAwait(false))
            {
                _logger.LogDebug("Loaded {Count} rows of lookup table {Table}.", rows.Length, name);
            }
            else
            {
                _logger.LogDebug("Skipped an older load of lookup table {Table}: a newer one is already cached.", name);
            }
        }
        catch (Exception exception)
        {
            // A stale snapshot would serve wrong data; without one, queries go to the database.
            await StoreAsync(key, generation, snapshot: null, sync).ConfigureAwait(false);
            if (throwOnFailure || exception is OperationCanceledException)
            {
                throw;
            }

            _logger.LogError(exception, "Could not load lookup table {Table}; its queries go to the database.", name);
        }
    }

    /// <summary>
    /// Stores <paramref name="snapshot"/>, or removes the table when it is <see langword="null"/>, unless a
    /// load that started later already stored its result. Returns whether the cache was changed.
    /// </summary>
    private async Task<bool> StoreAsync(string key, long generation, LookupSnapshot? snapshot, bool sync)
    {
        var state = _keys.GetOrAdd(key, static _ => new KeyState());
        if (sync)
        {
            state.Gate.Wait();
        }
        else
        {
            await state.Gate.WaitAsync().ConfigureAwait(false);
        }

        try
        {
            if (generation < state.Stored)
            {
                return false;
            }

            state.Stored = generation;
            if (snapshot is null)
            {
                if (sync)
                {
                    _cache.Remove(key);
                }
                else
                {
                    await _cache.RemoveAsync(key).ConfigureAwait(false);
                }
            }
            else if (sync)
            {
                _cache.Set(key, snapshot);
            }
            else
            {
                await _cache.SetAsync(key, snapshot).ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private void EnsureProviderMatchesMode()
    {
        if (_options.Mode != LookupCacheMode.InMemory && _cache is InMemoryLookupCacheProvider)
        {
            throw new InvalidOperationException(
                $"LookupReplica is configured for {_options.Mode} mode, but no distributed ILookupCacheProvider is registered. " +
                $"Register one, or use {nameof(LookupCacheMode)}.{nameof(LookupCacheMode.InMemory)}.");
        }
    }

    private static RowLoader CreateRowLoader(Type clrType)
        => LoadRowsMethod.MakeGenericMethod(clrType).CreateDelegate<RowLoader>();

    private static async Task<Array?> LoadRowsAsync<TEntity>(
        DbContext context,
        bool sync,
        int maxRowCount,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        var query = context.Set<TEntity>().AsNoTracking().TagWith(LookupReplicaQueryableExtensions.LoadTag);

        var count = sync ? query.Count() : await query.CountAsync(cancellationToken).ConfigureAwait(false);
        if (count > maxRowCount)
        {
            return null;
        }

        // Rows added between the count and the read must not lift the table over the limit.
        var rows = sync ? query.ToArray() : await query.ToArrayAsync(cancellationToken).ConfigureAwait(false);
        return rows.Length > maxRowCount ? null : rows;
    }

    private sealed class KeyState
    {
        /// <summary>Lets one load at a time write a table's key.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>The generation of the load whose result the cache holds.</summary>
        public long Stored { get; set; }
    }
}
