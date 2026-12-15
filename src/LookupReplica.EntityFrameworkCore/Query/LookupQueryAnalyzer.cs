using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace LookupReplica.Internal;

/// <summary>
/// Decides whether a LINQ query can be answered from cached lookup tables. A query qualifies when
/// every table it reads is a cached lookup table and it uses nothing that only the database can do:
/// no navigation properties (they are not loaded in the cache), no Include, no tracking, no EF.Functions,
/// no raw SQL. Anything unknown sends the query to the database.
/// </summary>
internal sealed class LookupQueryAnalyzer : ExpressionVisitor
{
    private const string EntityFrameworkNamespace = "Microsoft.EntityFrameworkCore";

    /// <summary>EF Core operators that change nothing about the rows a cached query returns.</summary>
    private static readonly HashSet<string> IgnorableOperators =
    [
        nameof(EntityFrameworkQueryableExtensions.TagWith),
        nameof(EntityFrameworkQueryableExtensions.TagWithCallSite),
        nameof(EntityFrameworkQueryableExtensions.AsNoTracking),
        nameof(EntityFrameworkQueryableExtensions.AsNoTrackingWithIdentityResolution),
        nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters),
        nameof(EntityFrameworkQueryableExtensions.IgnoreAutoIncludes),
    ];

    private readonly IModel _model;
    private readonly LookupModelInfo _lookups;

    private LookupQueryAnalyzer(IModel model, LookupModelInfo lookups)
    {
        _model = model;
        _lookups = lookups;
    }

    /// <summary>The lookup tables the query reads, by the entity type it asks for.</summary>
    public Dictionary<IEntityType, LookupTableInfo> Roots { get; } = [];

    /// <summary>Why the query cannot run against the cache, or <see langword="null"/> when it can.</summary>
    public string? UnsupportedReason { get; private set; }

    /// <summary>The query uses something that cannot run against the cache.</summary>
    public bool Unsupported => UnsupportedReason is not null;

    /// <summary>The query was tagged with <see cref="LookupReplicaQueryableExtensions.BypassLookupCache{T}"/>.</summary>
    public bool Bypass { get; private set; }

    /// <summary>The query has <c>AsNoTracking()</c> or <c>AsNoTrackingWithIdentityResolution()</c>.</summary>
    public bool NoTracking { get; private set; }

    /// <summary>The query is LookupReplica's own load of a table.</summary>
    public bool IsLoad { get; private set; }

    /// <summary>The query is an <c>ExecuteUpdate</c> or <c>ExecuteDelete</c>.</summary>
    public bool IsBulkMutation { get; private set; }

    /// <summary>The query calls <c>IgnoreQueryFilters()</c> without filter keys.</summary>
    public bool IgnoreAllQueryFilters { get; private set; }

    /// <summary>The named query filters the query ignores through <c>IgnoreQueryFilters(keys)</c>.</summary>
    public HashSet<string> IgnoredQueryFilterKeys { get; } = new(StringComparer.Ordinal);

    public static LookupQueryAnalyzer Analyze(Expression query, IModel model, LookupModelInfo lookups)
    {
        var analyzer = new LookupQueryAnalyzer(model, lookups);
        analyzer.Visit(query);
        return analyzer;
    }

    public IReadOnlyCollection<string> CacheableTableNames()
        => Roots.Values.Where(t => t.IsCacheable).Select(t => t.EntityType.Name).ToHashSet(StringComparer.Ordinal);

    protected override Expression VisitExtension(Expression node)
    {
        if (node is EntityQueryRootExpression root)
        {
            var name = root.EntityType.DisplayName();
            var table = _lookups.Find(root.EntityType);
            if (table is null)
            {
                Reject($"{name} is not a lookup table");
            }
            else
            {
                Roots[root.EntityType] = table;
                if (!table.IsCacheable)
                {
                    Reject($"{name} is not cached: {table.NotCacheableReason}");
                }
                else if (root.GetType() != typeof(EntityQueryRootExpression))
                {
                    // FromSql, temporal and other derived roots read something other than the plain table.
                    Reject($"{name} is read through {root.GetType().Name}");
                }
            }

            return node;
        }

        Reject($"unsupported expression {node.GetType().Name}");
        return node;
    }

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        var method = node.Method;
        var declaringType = method.DeclaringType;

        if (declaringType == typeof(EntityFrameworkQueryableExtensions) && IgnorableOperators.Contains(method.Name))
        {
            if (method.Name == nameof(EntityFrameworkQueryableExtensions.TagWith)
                && node.Arguments[1] is ConstantExpression { Value: string tag })
            {
                Bypass |= tag is LookupReplicaQueryableExtensions.BypassTag or LookupReplicaQueryableExtensions.LoadTag;
                IsLoad |= tag is LookupReplicaQueryableExtensions.LoadTag;
            }

            NoTracking |= method.Name is nameof(EntityFrameworkQueryableExtensions.AsNoTracking)
                or nameof(EntityFrameworkQueryableExtensions.AsNoTrackingWithIdentityResolution);

            if (method.Name == nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters))
            {
                ReadIgnoredQueryFilters(node);
            }
        }
        else if (declaringType != typeof(Queryable) && declaringType != typeof(Enumerable) && IsEntityFrameworkMethod(method))
        {
            if (method.Name is "ExecuteDelete" or "ExecuteUpdate")
            {
                IsBulkMutation = true;
            }

            Reject($"{method.Name} needs the database");
        }

        return base.VisitMethodCall(node);
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        if (typeof(IQueryable).IsAssignableFrom(node.Type))
        {
            Reject($"the query uses {node.Member.Name} as a subquery");
        }
        else if (node.Expression is not null && _model.FindEntityType(node.Expression.Type) is { } entityType)
        {
            // Cached rows have no navigations loaded, except owned types, which load with their owner.
            var navigation = entityType.FindNavigation(node.Member);
            if ((navigation is not null && !navigation.TargetEntityType.IsOwned())
                || entityType.FindSkipNavigation(node.Member) is not null)
            {
                Reject($"navigation {entityType.DisplayName()}.{node.Member.Name} is not loaded in the cache");
            }
        }

        return base.VisitMember(node);
    }

    protected override Expression VisitConstant(ConstantExpression node)
    {
        if (node.Value is IQueryable)
        {
            Reject("the query embeds another query");
        }

        return node;
    }

    private void ReadIgnoredQueryFilters(MethodCallExpression node)
    {
        if (node.Arguments.Count == 1)
        {
            IgnoreAllQueryFilters = true;
            return;
        }

        if (node.Arguments.Count != 2)
        {
            Reject("IgnoreQueryFilters has an unsupported shape");
            return;
        }

        try
        {
            var keys = Expression
                .Lambda<Func<IReadOnlyCollection<string>>>(
                    Expression.Convert(node.Arguments[1], typeof(IReadOnlyCollection<string>)))
                .Compile()();
            foreach (var key in keys)
            {
                IgnoredQueryFilterKeys.Add(key);
            }
        }
        catch (Exception)
        {
            Reject("IgnoreQueryFilters filter keys could not be evaluated");
        }
    }

    private void Reject(string reason) => UnsupportedReason ??= reason;

    private bool IsEntityFrameworkMethod(MethodInfo method)
        => method.DeclaringType?.Namespace?.StartsWith(EntityFrameworkNamespace, StringComparison.Ordinal) == true
            || _model.FindDbFunction(method) is not null;
}
