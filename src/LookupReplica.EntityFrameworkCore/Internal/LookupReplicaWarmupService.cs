using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace LookupReplica.Internal;

/// <summary>Loads the lookup tables of <typeparamref name="TContext"/> while the host starts.</summary>
internal sealed class LookupReplicaWarmupService<TContext> : IHostedService
    where TContext : DbContext
{
    private readonly LookupTableLoader _loader;

    public LookupReplicaWarmupService(LookupTableLoader loader) => _loader = loader;

    public Task StartAsync(CancellationToken cancellationToken) => _loader.LoadAllAsync<TContext>(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
