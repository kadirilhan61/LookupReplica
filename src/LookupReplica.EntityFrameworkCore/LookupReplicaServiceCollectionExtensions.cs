using LookupReplica.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace LookupReplica;

/// <summary>Registers LookupReplica services.</summary>
public static class LookupReplicaServiceCollectionExtensions
{
    /// <summary>
    /// Registers LookupReplica for <typeparamref name="TContext"/>. Register the context itself with
    /// <c>AddDbContext</c> and call <c>UseLookupReplica()</c> on its options. Calling this for several
    /// contexts is supported; they share one <see cref="LookupReplicaOptions"/> instance.
    /// </summary>
    /// <typeparam name="TContext">The context whose lookup tables are replicated.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the options.</param>
    /// <returns>A builder for further configuration.</returns>
    public static LookupReplicaBuilder AddLookupReplica<TContext>(
        this IServiceCollection services,
        Action<LookupReplicaOptions>? configure = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = services
            .FirstOrDefault(d => d.ServiceType == typeof(LookupReplicaOptions) && !d.IsKeyedService)
            ?.ImplementationInstance as LookupReplicaOptions;

        if (options is null)
        {
            options = new LookupReplicaOptions();
            services.AddSingleton(options);
        }

        configure?.Invoke(options);
        Validate(options);

        services.AddLogging();
        services.TryAddSingleton<ILookupCacheProvider, InMemoryLookupCacheProvider>();
        services.TryAddSingleton<LookupTableLoader>();
        services.TryAddSingleton<LookupReplicaRuntime>();

        if (options.LoadOnStartup)
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, LookupReplicaWarmupService<TContext>>());
        }

        if (options.RefreshInterval is not null)
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, LookupReplicaRefreshService<TContext>>());
        }

        return new LookupReplicaBuilder(services, options);
    }

    private static void Validate(LookupReplicaOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.KeyPrefix))
        {
            throw new ArgumentException("LookupReplicaOptions.KeyPrefix must not be empty.", nameof(options));
        }

        if (options.MaxRowCount <= 0)
        {
            throw new ArgumentException("LookupReplicaOptions.MaxRowCount must be greater than zero.", nameof(options));
        }

        if (!Enum.IsDefined(options.Mode))
        {
            throw new ArgumentException($"Unknown LookupCacheMode {options.Mode}.", nameof(options));
        }

        if (options.RefreshInterval is { } refreshInterval)
        {
            if (refreshInterval <= TimeSpan.Zero)
            {
                throw new ArgumentException(
                    "LookupReplicaOptions.RefreshInterval must be greater than zero.",
                    nameof(options));
            }

            // PeriodicTimer accepts at most uint.MaxValue - 1 milliseconds.
            if (refreshInterval > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            {
                throw new ArgumentException(
                    "LookupReplicaOptions.RefreshInterval is too large.",
                    nameof(options));
            }
        }
    }
}
