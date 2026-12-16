using System.Collections;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace LookupReplica.Internal;

/// <summary>The cached rows a query root reads, and the query filter to apply to them.</summary>
/// <param name="Rows">An <c>IEnumerable&lt;T&gt;</c> of the root's CLR type.</param>
/// <param name="ClrType">The CLR type of the rows.</param>
/// <param name="Filter">The entity type's query filter, or <see langword="null"/>.</param>
internal readonly record struct LookupQuerySource(IEnumerable Rows, Type ClrType, LambdaExpression? Filter);

/// <summary>
/// Runs a query against cached rows through a compiled delegate that is reused by every query of the
/// same shape. Compiling an expression tree is the slowest part of running a query in memory, so the
/// query is turned into a shape first: every constant and captured variable becomes a parameter, each
/// table root becomes a parameter holding the cached rows, and <see cref="Queryable"/> operators become
/// their <see cref="Enumerable"/> counterparts. Two queries that differ only in their values share one delegate.
/// </summary>
internal sealed class CompiledLookupQuery
{
    /// <summary>
    /// Bounds the number of compiled shapes. Applications build a fixed set of query shapes in code;
    /// queries assembled at run time can produce new shapes without end, and those run uncached past the limit.
    /// </summary>
    internal const int MaxCachedShapes = 2048;

    private static readonly ConcurrentDictionary<Expression, Func<object?[], object?>> Cache =
        new(ExpressionEqualityComparer.Instance);

    private static readonly ConcurrentDictionary<MethodInfo, MethodInfo?> EnumerableEquivalents = new();

    private static readonly ILookup<string, MethodInfo> EnumerableMethods = typeof(Enumerable)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .ToLookup(m => m.Name, StringComparer.Ordinal);

    private static readonly MethodInfo EnumerableWhere = typeof(Enumerable).GetMethods()
        .Single(m => m.Name == nameof(Enumerable.Where)
            && m.GetParameters()[1].ParameterType.GetGenericArguments().Length == 2);

    private readonly Func<object?[], object?> _run;
    private readonly object?[] _arguments;

    private CompiledLookupQuery(Func<object?[], object?> run, object?[] arguments)
    {
        _run = run;
        _arguments = arguments;
    }

    /// <summary>The number of compiled shapes in the cache.</summary>
    internal static int CachedShapes => Cache.Count;

    /// <summary>
    /// Prepares <paramref name="query"/> to run against <paramref name="sources"/>, or returns
    /// <see langword="null"/> when it uses something that has no in-memory counterpart here.
    /// </summary>
    public static CompiledLookupQuery? Create(Expression query, IReadOnlyDictionary<IEntityType, LookupQuerySource> sources)
    {
        var shaper = new Shaper(sources);
        Expression shape;
        try
        {
            shape = shaper.Visit(query);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            // An operand changed from IQueryable to IEnumerable somewhere it must stay IQueryable.
            return null;
        }

        if (shaper.Failed)
        {
            return null;
        }

        if (!Cache.TryGetValue(shape, out var run))
        {
            run = Compile(shape, shaper.Parameters);
            if (Cache.Count < MaxCachedShapes)
            {
                run = Cache.GetOrAdd(shape, run);
            }
        }

        return new CompiledLookupQuery(run, [.. shaper.Values]);
    }

    /// <summary>The compiled delegate, shared by every query of this shape.</summary>
    internal Func<object?[], object?> Delegate => _run;

    /// <summary>Runs the query. Sequences are returned unevaluated, like LINQ to Objects does.</summary>
    public object? Run() => _run(_arguments);

    private static Func<object?[], object?> Compile(Expression shape, IReadOnlyList<ParameterExpression> parameters)
    {
        var arguments = Expression.Parameter(typeof(object[]), "arguments");
        var body = new List<Expression>(parameters.Count + 1);
        for (var i = 0; i < parameters.Count; i++)
        {
            body.Add(Expression.Assign(
                parameters[i],
                Expression.Convert(Expression.ArrayIndex(arguments, Expression.Constant(i)), parameters[i].Type)));
        }

        body.Add(Expression.Convert(shape, typeof(object)));
        return Expression
            .Lambda<Func<object?[], object?>>(Expression.Block(parameters, body), arguments)
            .Compile();
    }

    /// <summary>Finds the <see cref="Enumerable"/> method that does what a <see cref="Queryable"/> method does.</summary>
    private static MethodInfo? FindEnumerableEquivalent(MethodInfo queryableMethod)
    {
        var definition = queryableMethod.IsGenericMethod ? queryableMethod.GetGenericMethodDefinition() : queryableMethod;
        var equivalent = EnumerableEquivalents.GetOrAdd(definition, static definition =>
        {
            var wanted = definition.GetParameters().Select(p => Describe(p.ParameterType, toEnumerable: true)).ToArray();
            var arity = definition.IsGenericMethodDefinition ? definition.GetGenericArguments().Length : 0;
            return EnumerableMethods[definition.Name].FirstOrDefault(candidate =>
                (candidate.IsGenericMethodDefinition ? candidate.GetGenericArguments().Length : 0) == arity
                && candidate.GetParameters().Select(p => Describe(p.ParameterType, toEnumerable: false)).SequenceEqual(wanted));
        });

        return equivalent is not null && equivalent.IsGenericMethodDefinition
            ? equivalent.MakeGenericMethod(queryableMethod.GetGenericArguments())
            : equivalent;
    }

    /// <summary>
    /// Describes a parameter type of a method definition, with generic parameters by position. With
    /// <paramref name="toEnumerable"/>, a <see cref="Queryable"/> type is described as its
    /// <see cref="Enumerable"/> counterpart: IQueryable as IEnumerable and Expression&lt;F&gt; as F.
    /// </summary>
    private static string Describe(Type type, bool toEnumerable)
    {
        if (type.IsGenericParameter)
        {
            return "!!" + type.GenericParameterPosition;
        }

        if (type.IsArray)
        {
            return Describe(type.GetElementType()!, toEnumerable) + "[]";
        }

        if (!type.IsGenericType)
        {
            // Cast and OfType take a non-generic IQueryable.
            return (toEnumerable && type == typeof(IQueryable) ? typeof(IEnumerable) : type).FullName ?? type.Name;
        }

        var definition = type.GetGenericTypeDefinition();
        var arguments = type.GetGenericArguments();
        if (toEnumerable)
        {
            if (definition == typeof(Expression<>))
            {
                return Describe(arguments[0], toEnumerable);
            }

            if (definition == typeof(IQueryable<>))
            {
                definition = typeof(IEnumerable<>);
            }
            else if (definition == typeof(IOrderedQueryable<>))
            {
                definition = typeof(IOrderedEnumerable<>);
            }
        }

        return $"{definition.FullName}[{string.Join(",", arguments.Select(a => Describe(a, toEnumerable)))}]";
    }

    /// <summary>
    /// Rewrites a query into its shape and collects the values the shape leaves out, in the order a
    /// visit meets them, so that two queries of one shape list their values in the same order.
    /// </summary>
    private sealed class Shaper : ExpressionVisitor
    {
        private readonly IReadOnlyDictionary<IEntityType, LookupQuerySource> _sources;

        public Shaper(IReadOnlyDictionary<IEntityType, LookupQuerySource> sources) => _sources = sources;

        public List<ParameterExpression> Parameters { get; } = [];

        public List<object?> Values { get; } = [];

        public bool Failed { get; private set; }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is not EntityQueryRootExpression root || !_sources.TryGetValue(root.EntityType, out var source))
            {
                Failed = true;
                return node;
            }

            var rows = Parameter(typeof(IEnumerable<>).MakeGenericType(source.ClrType), source.Rows);
            return source.Filter is null
                ? rows
                : Expression.Call(EnumerableWhere.MakeGenericMethod(source.ClrType), rows, Visit(source.Filter));
        }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (node.Value is IQueryable)
            {
                Failed = true;
                return node;
            }

            return Parameter(node.Type, node.Value);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var method = node.Method;
            if (method.DeclaringType == typeof(EntityFrameworkQueryableExtensions))
            {
                // AsNoTracking, TagWith, IgnoreQueryFilters...: the analyzer let only those through that do
                // not change the rows, and the query filters were already applied to the source.
                return Visit(node.Arguments[0]);
            }

            if (CultureInvariant.Rewrite(node) is { } invariant)
            {
                return base.VisitMethodCall(invariant);
            }

            if (method.DeclaringType != typeof(Queryable))
            {
                return base.VisitMethodCall(node);
            }

            if (method.Name == nameof(Queryable.AsQueryable))
            {
                return Visit(node.Arguments[0]);
            }

            var equivalent = FindEnumerableEquivalent(method);
            if (equivalent is null)
            {
                Failed = true;
                return node;
            }

            var arguments = new Expression[node.Arguments.Count];
            for (var i = 0; i < arguments.Length; i++)
            {
                var argument = node.Arguments[i];
                arguments[i] = Visit(argument is UnaryExpression { NodeType: ExpressionType.Quote } quote ? quote.Operand : argument);
            }

            return Expression.Call(equivalent, arguments);
        }

        private ParameterExpression Parameter(Type type, object? value)
        {
            // Shapes are compared by parameter name: a name no lambda in application code uses keeps
            // the values apart from the lambdas' own parameters.
            var parameter = Expression.Parameter(type, "__lookupreplica_" + Parameters.Count);
            Parameters.Add(parameter);
            Values.Add(value);
            return parameter;
        }
    }

    /// <summary>
    /// Replaces string and char methods that depend on the current culture with their invariant or
    /// ordinal counterparts. A database applies the same rules whatever the server's culture, so for
    /// example <c>Name.ToUpper()</c> on a server running with tr-TR must not turn "i" into "İ" in memory
    /// when the database turns it into "I".
    /// </summary>
    private static class CultureInvariant
    {
        private static readonly Dictionary<MethodInfo, MethodInfo> Instance = new()
        {
            [typeof(string).GetMethod(nameof(string.ToUpper), Type.EmptyTypes)!] = typeof(string).GetMethod(nameof(string.ToUpperInvariant), Type.EmptyTypes)!,
            [typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!] = typeof(string).GetMethod(nameof(string.ToLowerInvariant), Type.EmptyTypes)!,
        };

        private static readonly Dictionary<MethodInfo, MethodInfo> Static = new()
        {
            [typeof(char).GetMethod(nameof(char.ToUpper), [typeof(char)])!] = typeof(char).GetMethod(nameof(char.ToUpperInvariant), [typeof(char)])!,
            [typeof(char).GetMethod(nameof(char.ToLower), [typeof(char)])!] = typeof(char).GetMethod(nameof(char.ToLowerInvariant), [typeof(char)])!,
            [typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!] = typeof(string).GetMethod(nameof(string.CompareOrdinal), [typeof(string), typeof(string)])!,
        };

        // Culture-sensitive overloads that gain a StringComparison.Ordinal argument.
        private static readonly Dictionary<MethodInfo, MethodInfo> Ordinal = new()
        {
            [typeof(string).GetMethod(nameof(string.StartsWith), [typeof(string)])!] = typeof(string).GetMethod(nameof(string.StartsWith), [typeof(string), typeof(StringComparison)])!,
            [typeof(string).GetMethod(nameof(string.EndsWith), [typeof(string)])!] = typeof(string).GetMethod(nameof(string.EndsWith), [typeof(string), typeof(StringComparison)])!,
            [typeof(string).GetMethod(nameof(string.IndexOf), [typeof(string)])!] = typeof(string).GetMethod(nameof(string.IndexOf), [typeof(string), typeof(StringComparison)])!,
            [typeof(string).GetMethod(nameof(string.IndexOf), [typeof(string), typeof(int)])!] = typeof(string).GetMethod(nameof(string.IndexOf), [typeof(string), typeof(int), typeof(StringComparison)])!,
        };

        private static readonly MethodInfo CompareTo = typeof(string).GetMethod(nameof(string.CompareTo), [typeof(string)])!;

        public static MethodCallExpression? Rewrite(MethodCallExpression node)
        {
            var method = node.Method;
            if (method.DeclaringType != typeof(string) && method.DeclaringType != typeof(char))
            {
                return null;
            }

            if (Instance.TryGetValue(method, out var replacement))
            {
                return Expression.Call(node.Object, replacement);
            }

            if (Static.TryGetValue(method, out replacement))
            {
                return Expression.Call(replacement, node.Arguments);
            }

            if (Ordinal.TryGetValue(method, out replacement))
            {
                return Expression.Call(node.Object, replacement, [.. node.Arguments, Expression.Constant(StringComparison.Ordinal)]);
            }

            if (method == CompareTo)
            {
                return Expression.Call(Static[typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!], node.Object!, node.Arguments[0]);
            }

            return null;
        }
    }
}
