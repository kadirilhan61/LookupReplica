using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LookupReplica.Internal;

/// <summary>
/// The application-level services LookupReplica needs inside EF Core. EF Core resolves its own
/// services from an internal provider, so they are reached through the context's application service provider.
/// </summary>
internal sealed class LookupReplicaRuntime
{
    public LookupReplicaRuntime(
        ILookupCacheProvider cache,
        LookupReplicaOptions options,
        LookupTableLoader loader,
        ILoggerFactory loggerFactory)
    {
        Cache = cache;
        Options = options;
        Loader = loader;
        QueryLogger = loggerFactory.CreateLogger("LookupReplica.Query");
    }

    /// <summary>Logs, at Debug level, whether each query was answered from the cache or why it went to the database.</summary>
    public ILogger QueryLogger { get; }

    public ILookupCacheProvider Cache { get; }

    public LookupReplicaOptions Options { get; }

    public LookupTableLoader Loader { get; }

    public string GetKey(Type contextType, IReadOnlyEntityType entityType, string? database)
        => LookupCacheKeys.For(Options.KeyPrefix, contextType, entityType.Name, database);

    /// <summary>Returns the runtime, or <see langword="null"/> when <c>AddLookupReplica</c> was not called.</summary>
    public static LookupReplicaRuntime? From(DbContext context)
        => context.GetService<IDbContextOptions>()
            .FindExtension<CoreOptionsExtension>()
            ?.ApplicationServiceProvider
            ?.GetService<LookupReplicaRuntime>();
}
