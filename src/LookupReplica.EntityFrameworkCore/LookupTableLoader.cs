using System.Collections.Concurrent;
using System.Diagnostics;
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
    private static readonly TimeSpan LoadLockLease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LoadLockWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LoadLockPollInterval = TimeSpan.FromMilliseconds(50);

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

    /// <summary>Loads every lookup table of <typeparamref name="TContext"/> from its default database.</summary>
    /// <typeparam name="TContext">The context type, as registered with <c>AddDbContext</c>.</typeparam>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>A task that completes when every table was loaded or skipped.</returns>
    public Task LoadAllAsync<TContext>(CancellationToken cancellationToken = default)
        where TContext : DbContext
        => LoadAllAsync(typeof(TContext), cancellationToken);

    /// <summary>Loads every lookup table of <paramref name="contextType"/> from its default database.</summary>
    /// <param name="contextType">The context type, as registered with <c>AddDbContext</c>.</param>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>A task that completes when every table was loaded or skipped.</returns>
    public Task LoadAllAsync(Type contextType, CancellationToken cancellationToken = default)
        => LoadInScopeAsync(contextType, filter: null, _options.ThrowOnLoadFailure, sync: false, skipIfLoadedByOther: true, cancellationToken);

    /// <summary>
    /// Loads every lookup table from the database <paramref name="context"/> connects to. Use this
    /// overload to load one database when different tenants use different connections; each database
    /// has its own cache entries. The context is not disposed.
    /// </summary>
    /// <param name="context">A context connected to the database whose lookup tables should be loaded.</param>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>A task that completes when every table was loaded or skipped.</returns>
    public Task LoadAllAsync(DbContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return LoadForTargetAsync(DatabaseTarget.Capture(context), filter: null, _options.ThrowOnLoadFailure, sync: false, skipIfLoadedByOther: true, cancellationToken);
    }

    /// <summary>Reloads the given lookup tables of <paramref name="contextType"/> from its default database.</summary>
    /// <param name="contextType">The context type, as registered with <c>AddDbContext</c>.</param>
    /// <param name="entityTypes">The CLR types of the tables' root entities.</param>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>A task that completes when the tables were reloaded or skipped.</returns>
    public Task ReloadAsync(Type contextType, IEnumerable<Type> entityTypes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entityTypes);
        var wanted = entityTypes.ToHashSet();
        return LoadInScopeAsync(contextType, table => wanted.Contains(table.ClrType), _options.ThrowOnLoadFailure, sync: false, skipIfLoadedByOther: false, cancellationToken);
    }

    /// <summary>
    /// Reloads the given lookup tables from the database <paramref name="context"/> connects to. Use
    /// this overload for a tenant database or after an external change on a database other than the
    /// context's default. The context is not disposed.
    /// </summary>
    /// <param name="context">A context connected to the database whose lookup tables should be reloaded.</param>
    /// <param name="entityTypes">The CLR types of the tables' root entities.</param>
    /// <param name="cancellationToken">Cancels the load.</param>
    /// <returns>A task that completes when the tables were reloaded or skipped.</returns>
    public Task ReloadAsync(DbContext context, IEnumerable<Type> entityTypes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entityTypes);
        var wanted = entityTypes.ToHashSet();
        var target = DatabaseTarget.Capture(context);
        return LoadForTargetAsync(target, table => wanted.Contains(table.ClrType), _options.ThrowOnLoadFailure, sync: false, skipIfLoadedByOther: false, cancellationToken);
    }

    /// <summary>Reloads the given lookup tables of <paramref name="contextType"/> from its default database.</summary>
    /// <param name="contextType">The context type, as registered with <c>AddDbContext</c>.</param>
    /// <param name="entityTypes">The CLR types of the tables' root entities.</param>
    public void Reload(Type contextType, IEnumerable<Type> entityTypes)
    {
        ArgumentNullException.ThrowIfNull(entityTypes);
        var wanted = entityTypes.ToHashSet();
        LoadInScopeAsync(contextType, table => wanted.Contains(table.ClrType), _options.ThrowOnLoadFailure, sync: true, skipIfLoadedByOther: false, default)
            .GetAwaiter().GetResult();
    }

    /// <summary>
    /// Reloads the given lookup tables from the database <paramref name="context"/> connects to. The
    /// context is not disposed.
    /// </summary>
    /// <param name="context">A context connected to the database whose lookup tables should be reloaded.</param>
    /// <param name="entityTypes">The CLR types of the tables' root entities.</param>
    public void Reload(DbContext context, IEnumerable<Type> entityTypes)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entityTypes);
        var wanted = entityTypes.ToHashSet();
        var target = DatabaseTarget.Capture(context);
        LoadForTargetAsync(target, table => wanted.Contains(table.ClrType), _options.ThrowOnLoadFailure, sync: true, skipIfLoadedByOther: false, default)
            .GetAwaiter().GetResult();
    }

    /// <summary>
    /// Reloads tables after a change. Never throws and cannot be canceled: the change is already
    /// committed, so stopping halfway would leave stale rows in the cache. A table that cannot be
    /// reloaded is dropped from the cache.
    /// </summary>
    internal Task ReloadChangedAsync(DbContext context, IReadOnlyCollection<string> tableNames)
    {
        var target = DatabaseTarget.Capture(context);
        return SafelyAsync(
            () => LoadForTargetAsync(target, table => tableNames.Contains(table.EntityType.Name), throwOnFailure: false, sync: false, skipIfLoadedByOther: false, CancellationToken.None),
            target.ContextType);
    }

    /// <summary>Reloads tables after a change. Never throws: a table that cannot be reloaded is dropped from the cache.</summary>
    internal void ReloadChanged(DbContext context, IReadOnlyCollection<string> tableNames)
        => ReloadChanged(DatabaseTarget.Capture(context), tableNames);

    /// <summary>
    /// Reloads tables of <paramref name="target"/> after a change. Takes the target rather than the context
    /// for reloads that run after the context may have been disposed, such as when a <c>TransactionScope</c> completes.
    /// Never throws: a table that cannot be reloaded is dropped from the cache.
    /// </summary>
    internal void ReloadChanged(DatabaseTarget target, IReadOnlyCollection<string> tableNames)
    {
        try
        {
            LoadForTargetAsync(target, table => tableNames.Contains(table.EntityType.Name), throwOnFailure: false, sync: true, skipIfLoadedByOther: false, default)
                .GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Could not reload changed lookup tables of {Context}.", target.ContextType.Name);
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

    private async Task LoadInScopeAsync(
        Type contextType,
        Func<LookupTableInfo, bool>? filter,
        bool throwOnFailure,
        bool sync,
        bool skipIfLoadedByOther,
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
            await LoadTablesAsync(context, filter, throwOnFailure, sync, skipIfLoadedByOther, cancellationToken).ConfigureAwait(false);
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

    private async Task LoadForTargetAsync(
        DatabaseTarget target,
        Func<LookupTableInfo, bool>? filter,
        bool throwOnFailure,
        bool sync,
        bool skipIfLoadedByOther,
        CancellationToken cancellationToken)
    {
        EnsureProviderMatchesMode();

        DbContext? owned = null;
        AsyncServiceScope? scope = null;
        try
        {
            var context = target.OpenFromNewScope ? null : owned = TryCreateContext(target);
            if (context is null)
            {
                scope = _scopeFactory.CreateAsyncScope();
                context = (DbContext?)scope.Value.ServiceProvider.GetService(target.ContextType);
                if (context is null && target.OpenFromNewScope)
                {
                    // Not registered for dependency injection: the captured options are all there is.
                    context = owned = TryCreateContext(target);
                }

                if (context is null)
                {
                    throw new InvalidOperationException(
                        $"Could not create a context of type {target.ContextType.Name}: register it with AddDbContext.");
                }

                if (owned is null)
                {
                    ApplyConnectionString(context, target);
                }
            }

            if (target.Source is not null && DatabaseIdentity.Of(context) != target.Source)
            {
                throw new InvalidOperationException(
                    $"Could not open a context of type {target.ContextType.Name} for the target database.");
            }

            await LoadTablesAsync(context, filter, throwOnFailure, sync, skipIfLoadedByOther, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (sync)
            {
                owned?.Dispose();
                scope?.Dispose();
            }
            else
            {
                if (owned is not null)
                {
                    await owned.DisposeAsync().ConfigureAwait(false);
                }

                if (scope is not null)
                {
                    await scope.Value.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private static DbContext? TryCreateContext(DatabaseTarget target)
    {
        foreach (var constructor in target.ContextType.GetConstructors())
        {
            var parameters = constructor.GetParameters();
            if (parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(target.Options))
            {
                return (DbContext)constructor.Invoke([target.Options]);
            }
        }

        return null;
    }

    private static void ApplyConnectionString(DbContext context, DatabaseTarget target)
    {
        if (target.Source is null
            || target.ConnectionString is null
            || !context.Database.IsRelational()
            || DatabaseIdentity.Of(context) == target.Source)
        {
            return;
        }

        context.Database.GetDbConnection().ConnectionString = target.ConnectionString;
    }

    private async Task LoadTablesAsync(
        DbContext context,
        Func<LookupTableInfo, bool>? filter,
        bool throwOnFailure,
        bool sync,
        bool skipIfLoadedByOther,
        CancellationToken cancellationToken)
    {
        EnsureProviderMatchesMode();
        var source = DatabaseIdentity.Of(context);
        foreach (var table in LookupModelInfo.For(context.Model).Tables)
        {
            if (filter is null || filter(table))
            {
                await LoadTableAsync(context, source, table, throwOnFailure, sync, skipIfLoadedByOther, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task LoadTableAsync(
        DbContext context,
        string? source,
        LookupTableInfo table,
        bool throwOnFailure,
        bool sync,
        bool skipIfLoadedByOther,
        CancellationToken cancellationToken)
    {
        var name = table.EntityType.DisplayName();
        if (!table.IsCacheable)
        {
            _logger.LogWarning("Lookup table {Table} is not cached: {Reason}.", name, table.NotCacheableReason);
            return;
        }

        var key = LookupCacheKeys.For(_options.KeyPrefix, context.GetType(), table.EntityType.Name, source);

        if (sync)
        {
            IDisposable? lease = null;
            var waited = false;
            if (_cache is ILookupLoadLockProvider lockProvider)
            {
                (lease, waited) = AcquireLoadLock(lockProvider, key, name);
            }

            using (lease)
            {
                if (waited && skipIfLoadedByOther)
                {
                    SkipLoad(key, name);
                    return;
                }

                await LoadTableCoreAsync(context, source, table, key, name, throwOnFailure, sync, keepCachedOnCancel: skipIfLoadedByOther, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        IAsyncDisposable? asyncLease = null;
        var asyncWaited = false;
        if (_cache is ILookupLoadLockProvider asyncLockProvider)
        {
            (asyncLease, asyncWaited) = await AcquireLoadLockAsync(asyncLockProvider, key, name, cancellationToken).ConfigureAwait(false);
        }

        await using (asyncLease)
        {
            if (asyncWaited && skipIfLoadedByOther)
            {
                await SkipLoadAsync(key, name, cancellationToken).ConfigureAwait(false);
                return;
            }

            await LoadTableCoreAsync(context, source, table, key, name, throwOnFailure, sync, keepCachedOnCancel: skipIfLoadedByOther, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task LoadTableCoreAsync(
        DbContext context,
        string? source,
        LookupTableInfo table,
        string key,
        string name,
        bool throwOnFailure,
        bool sync,
        bool keepCachedOnCancel,
        CancellationToken cancellationToken)
    {
        // A load that starts later reads newer rows, so only it may replace what an earlier load stored.
        var generation = Interlocked.Increment(ref _sequence);
        using var activity = LookupReplicaTelemetry.StartTableLoad(name);
        var stopwatch = Stopwatch.StartNew();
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
                RecordLoad(activity, name, "too_large", rows: null, stopwatch.Elapsed);
                return;
            }

            var snapshot = new LookupSnapshot(table.ClrType, rows, DateTimeOffset.UtcNow, source);
            if (await StoreAsync(key, generation, snapshot, sync).ConfigureAwait(false))
            {
                _logger.LogDebug("Loaded {Count} rows of lookup table {Table}.", rows.Length, name);
                RecordLoad(activity, name, "loaded", rows.Length, stopwatch.Elapsed);
            }
            else
            {
                _logger.LogDebug("Skipped an older load of lookup table {Table}: a newer one is already cached.", name);
                RecordLoad(activity, name, "skipped", rows: null, stopwatch.Elapsed);
            }
        }
        catch (OperationCanceledException) when (keepCachedOnCancel)
        {
            // Loading every table, at startup or for a periodic refresh, was canceled, for example because
            // the host is stopping. Nothing says the cached rows are stale, so they stay.
            RecordLoad(activity, name, "canceled", rows: null, stopwatch.Elapsed);
            throw;
        }
        catch (Exception exception)
        {
            // A stale snapshot would serve wrong data; without one, queries go to the database.
            try
            {
                await StoreAsync(key, generation, snapshot: null, sync).ConfigureAwait(false);
            }
            catch (Exception removeException)
            {
                // The cache itself failed, for example Redis is down. Report the load's own error below;
                // the Redis provider answers this key from the database until it can remove it.
                _logger.LogWarning(removeException, "Could not remove lookup table {Table} from the cache after its load failed.", name);
            }

            var outcome = exception is OperationCanceledException ? "canceled" : "failed";
            RecordLoad(activity, name, outcome, rows: null, stopwatch.Elapsed);
            if (throwOnFailure || exception is OperationCanceledException)
            {
                throw;
            }

            _logger.LogError(exception, "Could not load lookup table {Table}; its queries go to the database.", name);
        }
    }

    private static void RecordLoad(Activity? activity, string table, string outcome, int? rows, TimeSpan duration)
    {
        if (activity is not null)
        {
            activity.SetTag("lookupreplica.outcome", outcome);
            if (rows is { } count)
            {
                activity.SetTag("lookupreplica.rows", count);
            }

            if (outcome is "failed" or "canceled")
            {
                activity.SetStatus(ActivityStatusCode.Error, outcome);
            }
        }

        LookupReplicaTelemetry.RecordTableLoad(table, outcome, rows, duration);
    }

    private (IDisposable? Lease, bool Waited) AcquireLoadLock(ILookupLoadLockProvider provider, string key, string tableName)
    {
        var deadline = DateTime.UtcNow + LoadLockWait;
        var waited = false;
        while (true)
        {
            IDisposable? lease;
            try
            {
                lease = provider.TryAcquireLoadLock(key, LoadLockLease);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "Could not acquire the load lock for lookup table {Table}; loading without a lock.", tableName);
                return (null, false);
            }

            if (lease is not null)
            {
                return (lease, waited);
            }

            waited = true;
            if (DateTime.UtcNow >= deadline)
            {
                _logger.LogWarning("Timed out waiting for the load lock of lookup table {Table}.", tableName);
                return (null, true);
            }

            Thread.Sleep(LoadLockPollInterval);
        }
    }

    private async Task<(IAsyncDisposable? Lease, bool Waited)> AcquireLoadLockAsync(
        ILookupLoadLockProvider provider,
        string key,
        string tableName,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + LoadLockWait;
        var waited = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IAsyncDisposable? lease;
            try
            {
                lease = await provider.TryAcquireLoadLockAsync(key, LoadLockLease, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "Could not acquire the load lock for lookup table {Table}; loading without a lock.", tableName);
                return (null, false);
            }

            if (lease is not null)
            {
                return (lease, waited);
            }

            waited = true;
            if (DateTime.UtcNow >= deadline)
            {
                _logger.LogWarning("Timed out waiting for the load lock of lookup table {Table}.", tableName);
                return (null, true);
            }

            await Task.Delay(LoadLockPollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private void SkipLoad(string key, string name)
    {
        if (_cache.Get(key) is not null)
        {
            _logger.LogDebug("Lookup table {Table} was loaded by another instance.", name);
            LookupReplicaTelemetry.RecordTableLoad(name, "loaded_by_other", rows: null, duration: null);
        }
        else
        {
            _logger.LogWarning("Lookup table {Table} was not cached by the instance that loaded it; its queries go to the database.", name);
            LookupReplicaTelemetry.RecordTableLoad(name, "missing_after_load", rows: null, duration: null);
        }
    }

    private async Task SkipLoadAsync(string key, string name, CancellationToken cancellationToken)
    {
        if (await _cache.GetAsync(key, cancellationToken).ConfigureAwait(false) is not null)
        {
            _logger.LogDebug("Lookup table {Table} was loaded by another instance.", name);
            LookupReplicaTelemetry.RecordTableLoad(name, "loaded_by_other", rows: null, duration: null);
        }
        else
        {
            _logger.LogWarning("Lookup table {Table} was not cached by the instance that loaded it; its queries go to the database.", name);
            LookupReplicaTelemetry.RecordTableLoad(name, "missing_after_load", rows: null, duration: null);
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
        // Query filters are applied to cached rows per query, so the snapshot holds the whole table.
        var query = context.Set<TEntity>().AsNoTracking().IgnoreQueryFilters().TagWith(LookupReplicaQueryableExtensions.LoadTag);

        var count = sync ? query.Count() : await query.CountAsync(cancellationToken).ConfigureAwait(false);
        if (count > maxRowCount)
        {
            return null;
        }

        // Rows added between the count and the read must not lift the table over the limit, nor make this
        // read the whole of a table that grew meanwhile: reading stops at the first row past the limit.
        var rows = new List<TEntity>(count);
        if (sync)
        {
            foreach (var row in query)
            {
                if (rows.Count == maxRowCount)
                {
                    return null;
                }

                rows.Add(row);
            }
        }
        else
        {
            await foreach (var row in query.AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (rows.Count == maxRowCount)
                {
                    return null;
                }

                rows.Add(row);
            }
        }

        return rows.ToArray();
    }

    private sealed class KeyState
    {
        /// <summary>Lets one load at a time write a table's key.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>The generation of the load whose result the cache holds.</summary>
        public long Stored { get; set; }
    }
}
