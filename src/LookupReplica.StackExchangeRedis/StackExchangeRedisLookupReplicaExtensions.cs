using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace LookupReplica;

/// <summary>Registers the StackExchange.Redis cache provider for LookupReplica.</summary>
public static class StackExchangeRedisLookupReplicaExtensions
{
    /// <summary>
    /// Uses an existing Redis connection as the cache provider. The caller keeps ownership of
    /// <paramref name="connection"/> and is responsible for disposing it.
    /// </summary>
    /// <param name="builder">The builder returned by <c>AddLookupReplica</c>.</param>
    /// <param name="connection">The Redis connection.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static LookupReplicaBuilder UseStackExchangeRedis(this LookupReplicaBuilder builder, IConnectionMultiplexer connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return Register(builder, _ => (connection, OwnsConnection: false));
    }

    /// <summary>
    /// Connects to Redis with <paramref name="configuration"/> and uses it as the cache provider.
    /// The connection is created and disposed by LookupReplica.
    /// </summary>
    /// <param name="builder">The builder returned by <c>AddLookupReplica</c>.</param>
    /// <param name="configuration">A StackExchange.Redis configuration string, for example <c>localhost:6379</c>.</param>
    /// <param name="configure">Optional callback to adjust the parsed configuration.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static LookupReplicaBuilder UseStackExchangeRedis(
        this LookupReplicaBuilder builder,
        string configuration,
        Action<ConfigurationOptions>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);

        var options = ConfigurationOptions.Parse(configuration);
        configure?.Invoke(options);
        return UseStackExchangeRedis(builder, options);
    }

    /// <summary>
    /// Connects to Redis with <paramref name="configuration"/> and uses it as the cache provider.
    /// The connection is created and disposed by LookupReplica. It is opened with
    /// <see cref="ConfigurationOptions.AbortOnConnectFail"/> off and, unless another backlog policy is set,
    /// <see cref="BacklogPolicy.FailFast"/>: the application starts while Redis is down, and queries go to
    /// the database at once instead of waiting for Redis.
    /// </summary>
    /// <param name="builder">The builder returned by <c>AddLookupReplica</c>.</param>
    /// <param name="configuration">The Redis connection options. A copy is changed, never this instance.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static LookupReplicaBuilder UseStackExchangeRedis(this LookupReplicaBuilder builder, ConfigurationOptions configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = configuration.Clone();
        options.AbortOnConnectFail = false;
        if (ReferenceEquals(options.BacklogPolicy, BacklogPolicy.Default))
        {
            options.BacklogPolicy = BacklogPolicy.FailFast;
        }

        return Register(builder, _ => (ConnectionMultiplexer.Connect(options), OwnsConnection: true));
    }

    private static LookupReplicaBuilder Register(
        LookupReplicaBuilder builder,
        Func<IServiceProvider, (IConnectionMultiplexer Connection, bool OwnsConnection)> connectionFactory)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.Options.Mode is not (LookupCacheMode.Distributed or LookupCacheMode.Hybrid))
        {
            throw new InvalidOperationException(
                $"UseStackExchangeRedis requires {nameof(LookupReplicaOptions.Mode)} to be " +
                $"{nameof(LookupCacheMode)}.{nameof(LookupCacheMode.Distributed)} or " +
                $"{nameof(LookupCacheMode)}.{nameof(LookupCacheMode.Hybrid)}. " +
                $"Set it when calling AddLookupReplica; the current mode is {builder.Options.Mode}.");
        }

        builder.Services.RemoveAll<ILookupCacheProvider>();
        builder.Services.AddSingleton<ILookupCacheProvider>(services =>
        {
            var (connection, ownsConnection) = connectionFactory(services);
            return new StackExchangeRedisLookupCacheProvider(
                connection,
                builder.Options,
                services.GetService<ILogger<StackExchangeRedisLookupCacheProvider>>(),
                ownsConnection);
        });

        return builder;
    }
}
