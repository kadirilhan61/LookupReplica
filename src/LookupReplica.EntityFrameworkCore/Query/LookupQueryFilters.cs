using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace LookupReplica.Internal;

/// <summary>
/// Applies EF Core global query filters to cached rows. The rows are loaded unfiltered; when a query
/// is answered from the cache, each filter that applies to the queried entity type is combined into a
/// predicate evaluated against the current context. Filters that need the database (navigations,
/// EF.Functions, subqueries...) are reported as unsupported so the query goes to the database.
/// </summary>
internal static class LookupQueryFilters
{
    private const string EntityFrameworkNamespace = "Microsoft.EntityFrameworkCore";

    /// <summary>
    /// Builds the predicate EF Core would apply to a query on <paramref name="entityType"/>: the
    /// filters declared on the type and its base types, minus those ignored by the query.
    /// Returns <see langword="null"/> when no filter applies.
    /// </summary>
    public static LambdaExpression? Build(
        IEntityType entityType,
        DbContext context,
        IModel model,
        bool ignoreAll,
        IReadOnlyCollection<string> ignoredKeys,
        out string? unsupportedReason)
    {
        unsupportedReason = null;
        if (ignoreAll)
        {
            return null;
        }

        var parameter = Expression.Parameter(entityType.ClrType, "entity");
        Expression? body = null;
        foreach (var filter in GetFilters(entityType))
        {
            if (ignoredKeys.Contains(filter.Key))
            {
                continue;
            }

            var reason = FilterValidator.Validate(filter.Expression, model);
            if (reason is not null)
            {
                unsupportedReason = reason;
                return null;
            }

            var expression = BuildPart(filter.Expression, parameter, context, out reason);
            if (reason is not null)
            {
                unsupportedReason = reason;
                return null;
            }

            body = body is null ? expression! : Expression.AndAlso(body, expression!);
        }

        if (body is null)
        {
            return null;
        }

        var delegateType = typeof(Func<,>).MakeGenericType(entityType.ClrType, typeof(bool));
        return Expression.Lambda(delegateType, body, parameter);
    }

    private static IEnumerable<(string Key, LambdaExpression Expression)> GetFilters(IEntityType entityType)
    {
#if NET10_0_OR_GREATER
        for (var current = entityType; current is not null; current = current.BaseType)
        {
            foreach (var filter in current.GetDeclaredQueryFilters())
            {
                if (filter.Expression is LambdaExpression expression)
                {
                    yield return (filter.Key ?? string.Empty, expression);
                }
            }
        }
#else
        // On EF Core 8 and 9, GetQueryFilter may return an inherited filter; keep each expression once.
        var seen = new HashSet<LambdaExpression>();
        for (var current = entityType; current is not null; current = current.BaseType)
        {
#pragma warning disable CS0618 // GetQueryFilter is the only API on EF Core 8 and 9.
            var expression = current.GetQueryFilter();
#pragma warning restore CS0618
            if (expression is not null && seen.Add(expression))
            {
                yield return (string.Empty, expression);
            }
        }
#endif
    }

    private static Expression? BuildPart(
        LambdaExpression filter,
        ParameterExpression entityParameter,
        DbContext context,
        out string? unsupportedReason)
    {
        unsupportedReason = null;
        if (filter.Parameters.Count != 1)
        {
            unsupportedReason = "the global query filter has an unsupported shape";
            return null;
        }

        var partParameter = filter.Parameters[0];
        Expression entity = entityParameter.Type == partParameter.Type
            ? entityParameter
            : Expression.Convert(entityParameter, partParameter.Type);
        var rewriter = new FilterBodyRewriter(partParameter, entity, context);
        var body = rewriter.Visit(filter.Body);
        if (rewriter.UnsupportedReason is not null)
        {
            unsupportedReason = rewriter.UnsupportedReason;
            return null;
        }

        if (body is null || body.Type != typeof(bool))
        {
            unsupportedReason = "the global query filter does not return a bool";
            return null;
        }

        return body;
    }

    private sealed class FilterBodyRewriter(
        ParameterExpression filterParameter,
        Expression entity,
        DbContext context) : ExpressionVisitor
    {
        public string? UnsupportedReason { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
            => ReferenceEquals(node, filterParameter) ? entity : node;

        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (node.Value is DbContext)
            {
                if (!node.Type.IsInstanceOfType(context))
                {
                    UnsupportedReason ??= "the global query filter captures a different DbContext type";
                    return node;
                }

                return Expression.Constant(context, node.Type);
            }

            return node;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            // A closure field or property can hold the context instead of the filter referencing it directly.
            if (node.Expression is ConstantExpression { Value: not null } closure
                && typeof(DbContext).IsAssignableFrom(node.Type))
            {
                try
                {
                    var value = node.Member switch
                    {
                        FieldInfo field => field.GetValue(closure.Value),
                        PropertyInfo property => property.GetValue(closure.Value),
                        _ => null,
                    };

                    if (value is DbContext && node.Type.IsInstanceOfType(context))
                    {
                        return Expression.Constant(context, node.Type);
                    }
                }
                catch (Exception)
                {
                    // A member that cannot be read here is left to validation, which sends the query to the database.
                }
            }

            return base.VisitMember(node);
        }
    }

    private sealed class FilterValidator(IModel model) : ExpressionVisitor
    {
        public string? UnsupportedReason { get; private set; }

        public static string? Validate(LambdaExpression filter, IModel model)
        {
            var validator = new FilterValidator(model);
            validator.Visit(filter);
            return validator.UnsupportedReason;
        }

        protected override Expression VisitExtension(Expression node)
        {
            Reject("the global query filter contains a query expression");
            return node;
        }

        protected override Expression VisitConstant(ConstantExpression node)
        {
            if (node.Value is IQueryable)
            {
                Reject("the global query filter embeds another query");
            }

            return node;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var method = node.Method;
            if (method.DeclaringType?.Namespace?.StartsWith(EntityFrameworkNamespace, StringComparison.Ordinal) == true
                || model.FindDbFunction(method) is not null)
            {
                Reject($"the global query filter uses {method.Name}, which needs the database");
            }
            else if (typeof(IQueryable).IsAssignableFrom(method.ReturnType))
            {
                Reject("the global query filter embeds another query");
            }

            return base.VisitMethodCall(node);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (typeof(IQueryable).IsAssignableFrom(node.Type))
            {
                Reject("the global query filter uses a query as a subquery");
            }
            else if (node.Expression is not null && model.FindEntityType(node.Expression.Type) is { } entityType)
            {
                var navigation = entityType.FindNavigation(node.Member);
                if ((navigation is not null && !navigation.TargetEntityType.IsOwned())
                    || entityType.FindSkipNavigation(node.Member) is not null)
                {
                    Reject($"the global query filter uses navigation {entityType.DisplayName()}.{node.Member.Name}, which is not loaded in the cache");
                }
            }

            return base.VisitMember(node);
        }

        private void Reject(string reason) => UnsupportedReason ??= reason;
    }
}
