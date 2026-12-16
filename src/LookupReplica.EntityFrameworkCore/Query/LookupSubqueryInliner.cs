using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;

namespace LookupReplica.Internal;

/// <summary>
/// Replaces a query captured by a lambda, such as <c>db.Regions</c> in
/// <c>db.Countries.Where(c =&gt; db.Regions.Any(r =&gt; r.Id == c.RegionId))</c>, with that query's own
/// expression, as EF Core does before it translates a query. A subquery on cached lookup tables can then
/// be answered from the cache. Only queries of the same context are inlined; anything else is left as it is.
/// </summary>
internal sealed class LookupSubqueryInliner : ExpressionVisitor
{
    private readonly IQueryProvider _provider;

    private LookupSubqueryInliner(IQueryProvider provider) => _provider = provider;

    /// <summary>Inlines captured queries of <paramref name="provider"/>, or returns <paramref name="query"/> unchanged.</summary>
    public static Expression Inline(Expression query, IQueryProvider provider)
    {
        try
        {
            return new LookupSubqueryInliner(provider).Visit(query);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            // The captured value was used as more than a query, for example a DbSet-only member.
            return query;
        }
    }

    protected override Expression VisitMember(MemberExpression node)
        => TryInline(node) ?? base.VisitMember(node);

    protected override Expression VisitMethodCall(MethodCallExpression node)
        => TryInline(node) ?? base.VisitMethodCall(node);

    private Expression? TryInline(Expression node)
    {
        if (!typeof(IQueryable).IsAssignableFrom(node.Type)
            || !TryEvaluate(node, out var value)
            || value is not IQueryable queryable
            || !ReferenceEquals(queryable.Provider, _provider))
        {
            return null;
        }

        // A captured query may itself capture queries.
        return Visit(queryable.Expression);
    }

    /// <summary>
    /// Reads a value captured by a closure: a chain of fields and properties that starts at a constant,
    /// optionally ending in <see cref="DbContext.Set{TEntity}()"/>. Nothing else is evaluated.
    /// </summary>
    private static bool TryEvaluate(Expression expression, out object? value)
    {
        value = null;
        try
        {
            switch (expression)
            {
                case ConstantExpression constant:
                    value = constant.Value;
                    return true;

                case MemberExpression member:
                    object? target = null;
                    if (member.Expression is not null
                        && (!TryEvaluate(member.Expression, out target) || target is null))
                    {
                        return false;
                    }

                    switch (member.Member)
                    {
                        case FieldInfo field:
                            value = field.GetValue(target);
                            return true;
                        case PropertyInfo property when property.GetIndexParameters().Length == 0:
                            value = property.GetValue(target);
                            return true;
                        default:
                            return false;
                    }

                case MethodCallExpression call
                    when call.Method.Name == nameof(DbContext.Set)
                        && call.Method.DeclaringType == typeof(DbContext)
                        && call.Arguments.Count == 0
                        && call.Object is not null:
                    if (!TryEvaluate(call.Object, out var context) || context is null)
                    {
                        return false;
                    }

                    value = call.Method.Invoke(context, null);
                    return true;

                default:
                    return false;
            }
        }
        catch (TargetInvocationException)
        {
            return false;
        }
    }
}
