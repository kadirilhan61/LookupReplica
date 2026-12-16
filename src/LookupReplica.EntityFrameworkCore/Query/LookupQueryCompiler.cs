using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LookupReplica.Internal;

/// <summary>
/// Decorates EF Core's query compiler. Every LINQ query passes through it: a query that only reads
/// cached lookup tables with supported operators runs in memory against the cached rows; every
/// other query goes to EF Core's own compiler and the database.
/// </summary>
internal sealed class LookupQueryCompiler : IQueryCompiler
{
    private static readonly MethodInfo OfTypeMethod = typeof(Enumerable).GetMethod(nameof(Enumerable.OfType))!;
    private static readonly MethodInfo CloneRowsMethod =
        typeof(LookupQueryCompiler).GetMethod(nameof(CloneRows), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly ConcurrentDictionary<Type, MethodInfo> WhereMethods = new();

    private static readonly MethodInfo WhereMethod = typeof(Queryable).GetMethods()
        .Single(m => m.Name == nameof(Queryable.Where)
            && m.GetParameters().Length == 2
            && m.GetParameters()[1].ParameterType.IsGenericType
            && m.GetParameters()[1].ParameterType.GetGenericTypeDefinition() == typeof(Expression<>)
            && m.GetParameters()[1].ParameterType.GetGenericArguments()[0].GetGenericArguments().Length == 2);

    private const string NullValueReason =
        "the query read a null value, which SQL and LINQ to Objects treat differently";

    private readonly IQueryCompiler _inner;
    private readonly ICurrentDbContext _currentContext;
    private LookupReplicaRuntime? _runtime;
    private IAsyncQueryProvider? _queryProvider;
    private bool _runtimeResolved;

    public LookupQueryCompiler(IServiceProvider services, ICurrentDbContext currentContext)
    {
        // Built from EF Core's own service provider so that the constructor signature, which
        // changes between EF Core versions, never has to be known here.
        _inner = ActivatorUtilities.CreateInstance<QueryCompiler>(services);
        _currentContext = currentContext;
    }

    private LookupReplicaRuntime? Runtime
    {
        get
        {
            if (!_runtimeResolved)
            {
                _runtime = LookupReplicaRuntime.From(_currentContext.Context);
                _runtimeResolved = true;
            }

            return _runtime;
        }
    }

    public TResult Execute<TResult>(Expression query)
    {
        var plan = Plan(query, typeof(TResult), async: false);
        Activity? activity = null;
        if (plan.CacheQuery is not null)
        {
            activity = LookupReplicaTelemetry.StartQuery(cache: true, plan.QueryTables!);
            try
            {
                if (TryRunCached(plan, activity, static run => InMemoryQueryExecutor.Execute<TResult>(run), out var cached))
                {
                    activity?.Dispose();
                    return cached;
                }
            }
            catch
            {
                activity?.Dispose();
                throw;
            }

            plan = FallBackFromCache(plan, activity);
        }

        if (plan.FallbackReason is not null)
        {
            activity ??= LookupReplicaTelemetry.StartQuery(cache: false, plan.QueryTables!, plan.FallbackReason);
            using (activity)
            {
                try
                {
                    var fromDatabase = _inner.Execute<TResult>(query);
                    LookupReplicaTelemetry.RecordDatabaseQuery(plan.QueryTables!, plan.FallbackReason);
                    return fromDatabase;
                }
                catch (Exception exception)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
                    LookupReplicaTelemetry.RecordDatabaseQuery(plan.QueryTables!, plan.FallbackReason);
                    throw;
                }
            }
        }

        var result = _inner.Execute<TResult>(query);
        if (plan.MutatedTables is not null && result is int and > 0)
        {
            LookupChangeSynchronizer.TablesChanged(_currentContext.Context, plan.MutatedTables);
        }

        return result;
    }

    public TResult ExecuteAsync<TResult>(Expression query, CancellationToken cancellationToken)
    {
        var plan = Plan(query, typeof(TResult), async: true);
        Activity? activity = null;
        if (plan.CacheQuery is not null)
        {
            activity = LookupReplicaTelemetry.StartQuery(cache: true, plan.QueryTables!);
            try
            {
                if (TryRunCached(plan, activity, run => InMemoryQueryExecutor.ExecuteAsync<TResult>(run, cancellationToken), out var cached))
                {
                    activity?.Dispose();
                    return cached;
                }
            }
            catch
            {
                activity?.Dispose();
                throw;
            }

            plan = FallBackFromCache(plan, activity);
        }

        if (plan.FallbackReason is not null)
        {
            activity ??= LookupReplicaTelemetry.StartQuery(cache: false, plan.QueryTables!, plan.FallbackReason);
            try
            {
                var fromDatabase = _inner.ExecuteAsync<TResult>(query, cancellationToken);
                LookupReplicaTelemetry.RecordDatabaseQuery(plan.QueryTables!, plan.FallbackReason);
                if (fromDatabase is Task task)
                {
                    LookupReplicaTelemetry.CompleteWhenFinished(task, activity);
                }
                else
                {
                    activity?.Dispose();
                }

                return fromDatabase;
            }
            catch (Exception exception)
            {
                activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
                LookupReplicaTelemetry.RecordDatabaseQuery(plan.QueryTables!, plan.FallbackReason);
                activity?.Dispose();
                throw;
            }
        }

        var result = _inner.ExecuteAsync<TResult>(query, cancellationToken);
        if (plan.MutatedTables is not null && result is Task<int> affectedRows)
        {
            return (TResult)(object)SyncAfterBulkChangeAsync(affectedRows, plan.MutatedTables);
        }

        return result;
    }

    public Func<QueryContext, TResult> CreateCompiledQuery<TResult>(Expression query)
        => _inner.CreateCompiledQuery<TResult>(query);

    public Func<QueryContext, TResult> CreateCompiledAsyncQuery<TResult>(Expression query)
        => _inner.CreateCompiledAsyncQuery<TResult>(query);

#if NET9_0_OR_GREATER
    public Expression<Func<QueryContext, TResult>> PrecompileQuery<TResult>(Expression query, bool async)
        => _inner.PrecompileQuery<TResult>(query, async);
#endif

    private async Task<int> SyncAfterBulkChangeAsync(Task<int> affectedRows, IReadOnlyCollection<string> tables)
    {
        var count = await affectedRows.ConfigureAwait(false);
        if (count > 0)
        {
            await LookupChangeSynchronizer.TablesChangedAsync(_currentContext.Context, tables).ConfigureAwait(false);
        }

        return count;
    }

    /// <summary>
    /// Runs the query against the cached rows. Returns <see langword="false"/> when it met a null value
    /// that LINQ to Objects cannot read but SQL can, for example a method called on a null string; the
    /// database then answers the query, so the result is the one the database would give.
    /// </summary>
    private bool TryRunCached<TResult>(
        QueryPlan plan,
        Activity? activity,
        Func<Func<object?>, TResult> execute,
        out TResult result)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            result = execute(plan.CacheQuery!);
        }
        catch (Exception exception) when (InMemoryQueryExecutor.NeedsDatabase(exception))
        {
            result = default!;
            return false;
        }
        catch (Exception exception)
        {
            activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
            LookupReplicaTelemetry.RecordCacheQuery(plan.QueryTables!, stopwatch.Elapsed);
            throw;
        }

        LookupReplicaTelemetry.RecordCacheQuery(plan.QueryTables!, stopwatch.Elapsed);
        if (Runtime is { } runtime && runtime.QueryLogger.IsEnabled(LogLevel.Debug))
        {
            runtime.QueryLogger.LogDebug("Answered from cache: {Tables}", plan.LogTables);
        }

        return true;
    }

    private QueryPlan FallBackFromCache(QueryPlan plan, Activity? activity)
    {
        activity?.SetTag("lookupreplica.outcome", "database");
        activity?.SetTag("lookupreplica.reason", NullValueReason);
        if (Runtime is { } runtime)
        {
            LogDatabase(runtime, NullValueReason);
        }

        return plan with { CacheQuery = null, FallbackReason = NullValueReason };
    }

    private QueryPlan Plan(Expression query, Type resultType, bool async)
    {
        var runtime = Runtime;
        if (runtime is null)
        {
            return default;
        }

        var context = _currentContext.Context;
        var lookups = LookupModelInfo.For(context.Model);
        if (!lookups.HasCacheableTables)
        {
            return default;
        }

        // EF Core evaluates queries a lambda captures, such as db.Regions in a subquery, before translating;
        // inlining them the same way lets a subquery on lookup tables run against the cache.
        query = LookupSubqueryInliner.Inline(query, _queryProvider ??= context.GetService<IAsyncQueryProvider>());
        var analysis = LookupQueryAnalyzer.Analyze(query, context.Model, lookups);
        if (analysis.IsBulkMutation)
        {
            var mutated = analysis.CacheableTableNames();
            LogDatabase(runtime, analysis.UnsupportedReason!);
            return new QueryPlan(null, mutated.Count > 0 ? mutated : null);
        }

        if (analysis.IsLoad)
        {
            return default;
        }

        var reason = analysis.Bypass ? "BypassLookupCache() was used"
            : analysis.UnsupportedReason
            ?? (analysis.Roots.Count == 0 ? "the query reads no table" : null)
            ?? (async && !InMemoryQueryExecutor.SupportsAsyncResult(resultType) ? $"async result {resultType.Name} is not supported" : null)
            ?? (IsTracking(context, analysis) && lookups.ReturnsEntities(resultType)
                ? "a tracking query returns entities, which the cache cannot track; add AsNoTracking() to read them from the cache"
                : null);
        if (reason is not null)
        {
            LogDatabase(runtime, reason);
            return analysis.Roots.Count == 0 ? default : Fallback(analysis, reason);
        }

        var sources = new Dictionary<IEntityType, LookupQuerySource>(analysis.Roots.Count);
        var database = DatabaseIdentity.Of(context);
        var clone = runtime.Options.CloneReturnedEntities && lookups.ReturnsEntities(resultType);
        foreach (var (entityType, table) in analysis.Roots)
        {
            var snapshot = runtime.Cache.Get(runtime.GetKey(context.GetType(), table.EntityType, database));
            if (snapshot is null)
            {
                // Not loaded yet, too large, or failed to load: the database answers.
                var why = $"{table.EntityType.DisplayName()} is not in the cache";
                LogDatabase(runtime, why);
                return Fallback(analysis, why);
            }

            if (snapshot.Source != database)
            {
                // For example one database per tenant: the cached rows belong to another tenant.
                var why = $"{table.EntityType.DisplayName()} was cached from another database";
                LogDatabase(runtime, why);
                return Fallback(analysis, why);
            }

            var rows = CreateRows(snapshot, entityType, clone ? context.Model : null);
            var filter = LookupQueryFilters.Build(
                entityType,
                context,
                context.Model,
                analysis.IgnoreAllQueryFilters,
                analysis.IgnoredQueryFilterKeys,
                out var filterReason);
            if (filterReason is not null)
            {
                LogDatabase(runtime, filterReason);
                return Fallback(analysis, filterReason);
            }

            sources[entityType] = new LookupQuerySource(rows, entityType.ClrType, filter);
        }

        return new QueryPlan(
            Prepare(query, sources),
            null,
            QueryTables: LookupReplicaTelemetry.JoinTables(analysis.Roots.Keys.Select(static e => e.DisplayName())),
            LogTables: string.Join(", ", analysis.Roots.Keys.Select(static e => e.DisplayName())));
    }

    private static QueryPlan Fallback(LookupQueryAnalyzer analysis, string reason)
        => new(
            null,
            null,
            reason,
            LookupReplicaTelemetry.JoinTables(analysis.Roots.Keys.Select(static e => e.DisplayName())));

    /// <summary>Whether EF Core would track the entities this query returns.</summary>
    private static bool IsTracking(DbContext context, LookupQueryAnalyzer analysis)
        => !analysis.NoTracking && context.ChangeTracker.QueryTrackingBehavior == QueryTrackingBehavior.TrackAll;

    private static void LogDatabase(LookupReplicaRuntime runtime, string reason)
    {
        if (runtime.QueryLogger.IsEnabled(LogLevel.Debug))
        {
            runtime.QueryLogger.LogDebug("Sent to database: {Reason}", reason);
        }
    }

    /// <summary>
    /// Prepares the query to run against the cached rows. A query whose shape was seen before reuses its
    /// compiled delegate; one that uses something the compiled path does not handle runs through LINQ to
    /// Objects' own query provider, which compiles it on every run.
    /// </summary>
    private static Func<object?> Prepare(Expression query, Dictionary<IEntityType, LookupQuerySource> sources)
    {
        if (CompiledLookupQuery.Create(query, sources) is { } compiled)
        {
            return compiled.Run;
        }

        var queryables = new Dictionary<IEntityType, IQueryable>(sources.Count);
        foreach (var (entityType, source) in sources)
        {
            var queryable = Queryable.AsQueryable(source.Rows);
            queryables[entityType] = source.Filter is null ? queryable : ApplyFilter(queryable, source.ClrType, source.Filter);
        }

        var rewritten = new LookupQueryRewriter(queryables).Visit(query);
        var provider = queryables.Values.First().Provider;
        return () => provider.Execute(rewritten);
    }

    private static IQueryable ApplyFilter(IQueryable source, Type clrType, LambdaExpression filter)
    {
        var method = WhereMethods.GetOrAdd(clrType, static type => WhereMethod.MakeGenericMethod(type));
        return (IQueryable)method.Invoke(null, [source, filter])!;
    }

    private static IEnumerable CreateRows(LookupSnapshot snapshot, IEntityType entityType, IModel? cloneModel)
    {
        var clrType = entityType.ClrType;
        // A query on a derived type of a cached hierarchy reads the root type's rows.
        var rows = snapshot.EntityType == clrType
            ? snapshot.Items
            : (IEnumerable)OfTypeMethod.MakeGenericMethod(clrType).Invoke(null, [snapshot.Items])!;

        return cloneModel is null
            ? rows
            : (IEnumerable)CloneRowsMethod.MakeGenericMethod(clrType).Invoke(null, [rows, entityType, cloneModel])!;
    }

    private static IEnumerable<T> CloneRows<T>(IEnumerable<T> rows, IEntityType entityType, IModel model)
        where T : class
        => rows.Select(row => (T)LookupEntityCloner.Clone(row, entityType, model));

    private readonly record struct QueryPlan(
        Func<object?>? CacheQuery,
        IReadOnlyCollection<string>? MutatedTables,
        string? FallbackReason = null,
        string? QueryTables = null,
        string? LogTables = null);
}
