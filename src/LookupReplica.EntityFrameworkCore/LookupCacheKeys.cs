namespace LookupReplica;

/// <summary>Builds the cache keys under which lookup table snapshots are stored.</summary>
public static class LookupCacheKeys
{
    /// <summary>Returns the key of one lookup table: <c>{prefix}:{context type}:{entity type name}</c>.</summary>
    /// <param name="prefix">The configured <see cref="LookupReplicaOptions.KeyPrefix"/>.</param>
    /// <param name="contextType">The <c>DbContext</c> type that maps the table.</param>
    /// <param name="entityTypeName">The EF Core name of the table's root entity type.</param>
    /// <returns>The cache key.</returns>
    public static string For(string prefix, Type contextType, string entityTypeName)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(contextType);
        ArgumentNullException.ThrowIfNull(entityTypeName);
        return $"{prefix}:{contextType.FullName}:{entityTypeName}";
    }
}
