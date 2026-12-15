using Microsoft.Extensions.DependencyInjection;

namespace LookupReplica;

/// <summary>
/// Returned by <see cref="LookupReplicaServiceCollectionExtensions.AddLookupReplica{TContext}"/>.
/// Cache provider packages (for example Redis) add their registration methods to this builder.
/// </summary>
public sealed class LookupReplicaBuilder
{
    internal LookupReplicaBuilder(IServiceCollection services, LookupReplicaOptions options)
    {
        Services = services;
        Options = options;
    }

    /// <summary>The service collection LookupReplica was registered in.</summary>
    public IServiceCollection Services { get; }

    /// <summary>The shared options instance.</summary>
    public LookupReplicaOptions Options { get; }
}
