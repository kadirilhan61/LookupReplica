using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace LookupReplica.Internal;

/// <summary>
/// Turns a query the analyzer accepted into a LINQ-to-Objects query: each table root becomes the
/// cached rows and EF-only operators that do not change the result (AsNoTracking, TagWith...) are dropped.
/// </summary>
internal sealed class LookupQueryRewriter : ExpressionVisitor
{
    private readonly IReadOnlyDictionary<IEntityType, IQueryable> _sources;

    public LookupQueryRewriter(IReadOnlyDictionary<IEntityType, IQueryable> sources) => _sources = sources;

    protected override Expression VisitExtension(Expression node)
        => node is EntityQueryRootExpression root
            ? Expression.Constant(_sources[root.EntityType], root.Type)
            : base.VisitExtension(node);

    protected override Expression VisitMethodCall(MethodCallExpression node)
        => node.Method.DeclaringType == typeof(EntityFrameworkQueryableExtensions)
            ? Visit(node.Arguments[0])
            : base.VisitMethodCall(node);
}
