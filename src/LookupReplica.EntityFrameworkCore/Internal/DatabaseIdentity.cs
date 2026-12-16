using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace LookupReplica.Internal;

/// <summary>
/// Tells databases apart, so that rows loaded from one database never answer a query sent to another,
/// for example when each tenant has its own database but the same context type.
/// </summary>
internal sealed record DatabaseTarget(
    Type ContextType,
    IDbContextOptions Options,
    string? Source,
    string? ConnectionString)
{
    /// <summary>
    /// Open the context to load with from a new dependency injection scope rather than from
    /// <see cref="Options"/>. Set for reloads that run after the saving context's scope may have been
    /// disposed: its options can still reference that scope's services.
    /// </summary>
    public bool OpenFromNewScope { get; init; }

    /// <summary>
    /// Captures what is needed to open a fresh context against the same database: the context's
    /// options (which include its provider and connection string) and its database identity.
    /// </summary>
    public static DatabaseTarget Capture(DbContext context)
    {
        var options = context.GetService<IDbContextOptions>();
        var source = DatabaseIdentity.Of(context);
        string? connectionString = null;
        if (source is not null && context.Database.IsRelational())
        {
            // The configured string keeps the password even after a driver drops it from an open connection.
            connectionString = options.FindExtension<RelationalOptionsExtension>()?.ConnectionString
                ?? context.Database.GetConnectionString();
        }

        return new DatabaseTarget(context.GetType(), options, source, connectionString);
    }
}

internal static class DatabaseIdentity
{
    // Keyed by value: an application that builds each tenant's connection string per context would miss
    // a cache keyed by string instance and parse and hash it on every query. Bounded, because the set of
    // connection strings an application uses could grow without end.
    private const int MaxCachedHashes = 4096;
    private static readonly ConcurrentDictionary<string, string> Hashes = new(StringComparer.Ordinal);

    /// <summary>Whether the identity of a connection string equal to <paramref name="connectionString"/> is cached.</summary>
    internal static bool IsCached(string connectionString) => Hashes.ContainsKey(connectionString);

    // The EF Core InMemory provider is found by its options rather than referenced, so that LookupReplica
    // does not depend on it: a database there is named by StoreName within a DatabaseRoot.
    private static readonly ConcurrentDictionary<Type, (PropertyInfo Name, PropertyInfo? Root)?> InMemoryProperties = new();
    private static readonly ConditionalWeakTable<object, Root> InMemoryRoots = new();
    private static readonly Root DefaultInMemoryRoot = new("default");

    /// <summary>
    /// A hash of the context's connection string without passwords; for the EF Core InMemory provider, of
    /// its database name and root. <see langword="null"/> when the provider names no database.
    /// </summary>
    public static string? Of(DbContext context)
    {
        if (!context.Database.IsRelational())
        {
            return OfNonRelational(context);
        }

        var connectionString = context.Database.GetConnectionString();
        if (string.IsNullOrEmpty(connectionString))
        {
            return null;
        }

        if (Hashes.TryGetValue(connectionString, out var hash))
        {
            return hash;
        }

        hash = Hash(connectionString);
        if (Hashes.Count >= MaxCachedHashes)
        {
            Hashes.Clear();
        }

        Hashes[connectionString] = hash;
        return hash;
    }

    private static string? OfNonRelational(DbContext context)
    {
        foreach (var extension in context.GetService<IDbContextOptions>().Extensions)
        {
            if (InMemoryProperties.GetOrAdd(extension.GetType(), FindInMemoryProperties) is not { } properties
                || properties.Name.GetValue(extension) is not string name)
            {
                continue;
            }

            // Databases with the same name in different roots are different databases.
            var root = properties.Root?.GetValue(extension) is { } value
                ? InMemoryRoots.GetValue(value, static _ => new Root(Guid.NewGuid().ToString("N")))
                : DefaultInMemoryRoot;
            return root.Hashes.GetOrAdd(name, static (database, id) => HashText($"inmemory|{id}|{database}"), root.Id);
        }

        return null;
    }

    private static (PropertyInfo Name, PropertyInfo? Root)? FindInMemoryProperties(Type extensionType)
    {
        if (extensionType.FullName != "Microsoft.EntityFrameworkCore.InMemory.Infrastructure.Internal.InMemoryOptionsExtension"
            || extensionType.GetProperty("StoreName") is not { } name
            || name.PropertyType != typeof(string))
        {
            return null;
        }

        return (name, extensionType.GetProperty("DatabaseRoot"));
    }

    private static string Hash(string connectionString)
    {
        // Some drivers drop the password from the connection string once the connection is open, so
        // passwords are left out: the same database must give the same identity either way.
        string normalized;
        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            foreach (var key in builder.Keys.Cast<string>().ToArray())
            {
                if (key.Contains("password", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("pwd", StringComparison.OrdinalIgnoreCase))
                {
                    builder.Remove(key);
                }
            }

            normalized = builder.ConnectionString;
        }
        catch (ArgumentException)
        {
            normalized = connectionString;
        }

        return HashText(normalized);
    }

    private static string HashText(string text)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>An InMemory database root: an id that tells it apart, and the identities of its databases.</summary>
    private sealed record Root(string Id)
    {
        public ConcurrentDictionary<string, string> Hashes { get; } = new();
    }
}
