using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LookupReplica.Internal;

/// <summary>
/// Reloads the lookup tables of <typeparamref name="TContext"/> periodically so that changes made
/// outside EF Core reach the cache without calling <see cref="LookupTableLoader.ReloadAsync(Type, IEnumerable{Type}, CancellationToken)"/>.
/// </summary>
internal sealed class LookupReplicaRefreshService<TContext> : BackgroundService
    where TContext : DbContext
{
    private readonly LookupTableLoader _loader;
    private readonly LookupReplicaOptions _options;
    private readonly ILogger<LookupReplicaRefreshService<TContext>> _logger;

    public LookupReplicaRefreshService(
        LookupTableLoader loader,
        LookupReplicaOptions options,
        ILogger<LookupReplicaRefreshService<TContext>> logger)
    {
        _loader = loader;
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = _options.RefreshInterval;
        if (interval is null)
        {
            return;
        }

        using var timer = new PeriodicTimer(interval.Value);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await _loader.LoadAllAsync<TContext>(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    // A failed refresh must not stop the background loop; the next tick tries again.
                    _logger.LogError(
                        exception,
                        "Could not refresh the lookup tables of {Context}; the next refresh will try again.",
                        typeof(TContext).Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is shutting down.
        }
    }
}
