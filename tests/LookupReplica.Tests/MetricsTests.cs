using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LookupReplica.Tests;

[LookupTable]
public class MetricItem
{
    public int Id { get; set; }

    public string Name { get; set; } = "";
}

public class MetricsContext(DbContextOptions<MetricsContext> options) : DbContext(options)
{
    public DbSet<MetricItem> Items => Set<MetricItem>();
}

public sealed class MetricsTests
{
    private static CancellationToken Ct => TestHost.Ct;

    [Fact]
    public async Task Queries_and_table_loads_emit_metrics_and_activities()
    {
        using var measurements = new MeasurementCollector();
        using var activities = new ActivityCollector();
        await using var host = await MetricsHost.CreateAsync();

        Assert.Contains(measurements.Values, m =>
            m.Instrument == "lookupreplica.table.loads"
            && m.Value == 1
            && Text(m.Tags, "lookupreplica.table") == "MetricItem"
            && Text(m.Tags, "lookupreplica.outcome") == "loaded");
        Assert.Contains(measurements.Values, m =>
            m.Instrument == "lookupreplica.table.rows"
            && m.Value == 2
            && Text(m.Tags, "lookupreplica.table") == "MetricItem");
        Assert.Contains(measurements.Values, m =>
            m.Instrument == "lookupreplica.table.load.duration" && m.Value >= 0);
        Assert.Contains(activities.Items, a =>
            a.Name == "lookupreplica.load"
            && Text(a.Tags, "lookupreplica.outcome") == "loaded"
            && Text(a.Tags, "lookupreplica.rows") == "2");

        measurements.Clear();
        activities.Clear();
        host.Commands.Clear();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetricsContext>();
            Assert.Equal("One", db.Items.Single(i => i.Id == 1).Name);
        }

        Assert.Equal(0, host.Commands.Count);
        Assert.Contains(measurements.Values, m =>
            m.Instrument == "lookupreplica.queries"
            && m.Value == 1
            && Text(m.Tags, "lookupreplica.outcome") == "cache"
            && Text(m.Tags, "lookupreplica.tables") == "MetricItem");
        Assert.Contains(measurements.Values, m =>
            m.Instrument == "lookupreplica.cache.query.duration" && m.Value >= 0);
        Assert.Contains(activities.Items, a =>
            a.Name == "lookupreplica.query"
            && Text(a.Tags, "lookupreplica.outcome") == "cache"
            && Text(a.Tags, "lookupreplica.tables") == "MetricItem");

        measurements.Clear();
        activities.Clear();
        host.Commands.Clear();

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetricsContext>();
            Assert.Equal(2, db.Items.BypassLookupCache().Count());
        }

        Assert.NotEqual(0, host.Commands.Count);
        Assert.Contains(measurements.Values, m =>
            m.Instrument == "lookupreplica.queries"
            && m.Value == 1
            && Text(m.Tags, "lookupreplica.outcome") == "database"
            && Text(m.Tags, "lookupreplica.tables") == "MetricItem");
        Assert.Contains(measurements.Values, m =>
            m.Instrument == "lookupreplica.query.fallbacks"
            && m.Value == 1
            && Text(m.Tags, "lookupreplica.reason") == "BypassLookupCache() was used");
        Assert.Contains(activities.Items, a =>
            a.Name == "lookupreplica.query"
            && Text(a.Tags, "lookupreplica.outcome") == "database"
            && Text(a.Tags, "lookupreplica.reason") == "BypassLookupCache() was used");
    }

    [Fact]
    public async Task A_table_over_the_row_limit_reports_the_too_large_outcome()
    {
        using var measurements = new MeasurementCollector();
        await using var host = await MetricsHost.CreateAsync(o => o.MaxRowCount = 1);

        Assert.Contains(measurements.Values, m =>
            m.Instrument == "lookupreplica.table.loads"
            && m.Value == 1
            && Text(m.Tags, "lookupreplica.table") == "MetricItem"
            && Text(m.Tags, "lookupreplica.outcome") == "too_large");
        measurements.Clear();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetricsContext>();
            Assert.Equal(2, db.Items.Count());
        }

        Assert.Contains(measurements.Values, m =>
            m.Instrument == "lookupreplica.queries"
            && Text(m.Tags, "lookupreplica.outcome") == "database");
        Assert.Contains(measurements.Values, m =>
            m.Instrument == "lookupreplica.query.fallbacks"
            && Text(m.Tags, "lookupreplica.reason")?.Contains("is not in the cache", StringComparison.Ordinal) == true);
    }

    private static string? Text(IReadOnlyDictionary<string, object?> tags, string key)
        => tags.TryGetValue(key, out var value) ? value?.ToString() : null;

    private static object? Tag(IReadOnlyDictionary<string, object?> tags, string key)
        => tags.TryGetValue(key, out var value) ? value : null;

    private static object? Tag(IReadOnlyList<KeyValuePair<string, object?>> tags, string key)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == key)
            {
                return tag.Value;
            }
        }

        return null;
    }

    private sealed class MetricsHost : IAsyncDisposable
    {
        private readonly SqliteConnection _keepAlive;
        private readonly ServiceProvider _services;

        private MetricsHost(SqliteConnection keepAlive, ServiceProvider services, CommandRecorder commands)
        {
            _keepAlive = keepAlive;
            _services = services;
            Commands = commands;
        }

        public IServiceProvider Services => _services;

        public CommandRecorder Commands { get; }

        public static async Task<MetricsHost> CreateAsync(Action<LookupReplicaOptions>? configure = null)
        {
            var connectionString = $"Data Source=file:metrics-{Guid.NewGuid():N}?mode=memory&cache=shared";
            var keepAlive = new SqliteConnection(connectionString);
            await keepAlive.OpenAsync(Ct);
            await using (var seed = new MetricsContext(new DbContextOptionsBuilder<MetricsContext>().UseSqlite(connectionString).Options))
            {
                await seed.Database.EnsureCreatedAsync(Ct);
                seed.Items.AddRange(new MetricItem { Id = 1, Name = "One" }, new MetricItem { Id = 2, Name = "Two" });
                await seed.SaveChangesAsync(Ct);
            }

            var commands = new CommandRecorder();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(commands);
            services.AddDbContext<MetricsContext>((sp, options) => options
                .UseSqlite(connectionString)
                .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
                .UseLookupReplica()
                .AddInterceptors(sp.GetRequiredService<CommandRecorder>()));
            services.AddLookupReplica<MetricsContext>(configure);
            var provider = services.BuildServiceProvider(validateScopes: true);
            await provider.GetRequiredService<LookupTableLoader>().LoadAllAsync<MetricsContext>(Ct);
            commands.Clear();
            return new MetricsHost(keepAlive, provider, commands);
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await _keepAlive.DisposeAsync();
        }
    }

    private sealed record Measurement(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags);

    private sealed class MeasurementCollector : IDisposable
    {
        private readonly MeterListener _listener;
        private readonly List<Measurement> _values = [];

        public MeasurementCollector()
        {
            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == LookupReplicaDiagnostics.MeterName)
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                },
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Add(instrument, value, tags));
            _listener.Start();
        }

        public IReadOnlyList<Measurement> Values
        {
            get
            {
                lock (_values)
                {
                    return _values.ToArray();
                }
            }
        }

        public void Clear()
        {
            lock (_values)
            {
                _values.Clear();
            }
        }

        public void Dispose() => _listener.Dispose();

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags)
            {
                copy[tag.Key] = tag.Value;
            }

            lock (_values)
            {
                _values.Add(new Measurement(instrument.Name, value, copy));
            }
        }
    }

    private sealed record ActivityRecord(string Name, IReadOnlyDictionary<string, object?> Tags);

    private sealed class ActivityCollector : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly ConcurrentQueue<ActivityRecord> _items = new();

        public ActivityCollector()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == LookupReplicaDiagnostics.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    var tags = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var tag in activity.TagObjects)
                    {
                        tags[tag.Key] = tag.Value;
                    }

                    _items.Enqueue(new ActivityRecord(activity.OperationName, tags));
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyList<ActivityRecord> Items => _items.ToArray();

        public void Clear()
        {
            while (_items.TryDequeue(out _))
            {
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
