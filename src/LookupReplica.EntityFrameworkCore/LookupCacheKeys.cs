using LookupReplica.Internal;
using Microsoft.EntityFrameworkCore;

namespace LookupReplica;

/// <summary>Builds the cache keys under which lookup table snapshots are stored.</summary>
public static class LookupCacheKeys
{
    /// <summary>
    /// Returns the key of one lookup table without a database suffix:
    /// <c>{prefix}:{context type}:{entity type name}</c>. Used when the provider has no connection
    /// string (for example the EF Core InMemory provider).
    /// </summary>
    /// <param name="prefix">The configured <see cref="LookupReplicaOptions.KeyPrefix"/>.</param>
    /// <param name="contextType">The <c>DbContext</c> type that maps the table.</param>
    /// <param name="entityTypeName">The EF Core name of the table's root entity type.</param>
    /// <returns>The cache key.</returns>
    public static string For(string prefix, Type contextType, string entityTypeName)
        => For(prefix, contextType, entityTypeName, database: null);

    /// <summary>
    /// Returns the key of one lookup table for a specific database:
    /// <c>{prefix}:{context type}:{entity type name}@{database}</c>, or the key without the database
    /// suffix when <paramref name="database"/> is <see langword="null"/>.
    /// </summary>
    /// <param name="prefix">The configured <see cref="LookupReplicaOptions.KeyPrefix"/>.</param>
    /// <param name="contextType">The <c>DbContext</c> type that maps the table.</param>
    /// <param name="entityTypeName">The EF Core name of the table's root entity type.</param>
    /// <param name="database">The database identity, or <see langword="null"/> when the provider has no connection string.</param>
    /// <returns>The cache key.</returns>
    public static string For(string prefix, Type contextType, string entityTypeName, string? database)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(contextType);
        ArgumentNullException.ThrowIfNull(entityTypeName);
        if (database is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(database);
        }

        var key = $"{prefix}:{contextType.FullName}:{entityTypeName}";
        return database is null ? key : $"{key}@{database}";
    }

    /// <summary>
    /// Returns the cache key of one lookup table for the database <paramref name="context"/> connects
    /// to. Each database, for example each tenant's, has its own key.
    /// </summary>
    /// <param name="prefix">The configured <see cref="LookupReplicaOptions.KeyPrefix"/>.</param>
    /// <param name="context">The context whose database the key is for.</param>
    /// <param name="entityTypeName">The EF Core name of the table's root entity type.</param>
    /// <returns>The cache key.</returns>
    public static string For(string prefix, DbContext context, string entityTypeName)
    {
        ArgumentNullException.ThrowIfNull(context);
        return For(prefix, context.GetType(), entityTypeName, DatabaseIdentity.Of(context));
    }
}
