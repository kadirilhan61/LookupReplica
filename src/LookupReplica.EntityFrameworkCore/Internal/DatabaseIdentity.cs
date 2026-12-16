using System.Data.Common;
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
        if (source is not null)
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
    private static readonly ConditionalWeakTable<string, string> Hashes = new();

    /// <summary>
    /// A hash of the context's connection string without passwords, or <see langword="null"/> when the
    /// provider has no connection string (for example the EF Core InMemory provider).
    /// </summary>
    public static string? Of(DbContext context)
    {
        if (!context.Database.IsRelational())
        {
            return null;
        }

        var connectionString = context.Database.GetConnectionString();
        return string.IsNullOrEmpty(connectionString)
            ? null
            : Hashes.GetValue(connectionString, static value => Hash(value));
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

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }
}
