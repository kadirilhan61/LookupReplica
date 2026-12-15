using Microsoft.EntityFrameworkCore;

namespace LookupReplica;

/// <summary>LINQ extensions for LookupReplica.</summary>
public static class LookupReplicaQueryableExtensions
{
    /// <summary>The query tag that sends a query to the database even when it could be answered from the cache.</summary>
    public const string BypassTag = "LookupReplica:Bypass";

    /// <summary>Tags the loader's own queries: they go to the database and are not logged.</summary>
    internal const string LoadTag = "LookupReplica:Load";

    /// <summary>
    /// Sends this query to the database even when it targets a cached lookup table.
    /// The SQL carries the comment <c>-- LookupReplica:Bypass</c>.
    /// </summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="source">The query.</param>
    /// <returns>The tagged query.</returns>
    public static IQueryable<T> BypassLookupCache<T>(this IQueryable<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.TagWith(BypassTag);
    }
}
