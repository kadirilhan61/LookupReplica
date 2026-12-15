using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace LookupReplica.Internal;

/// <summary>
/// Metrics and activities for queries and table loads. Instruments use the meter and activity source
/// names in <see cref="LookupReplicaDiagnostics"/>, so OpenTelemetry can collect them without a
/// LookupReplica-specific integration.
/// </summary>
internal static class LookupReplicaTelemetry
{
    internal static readonly Meter Meter = new(
        LookupReplicaDiagnostics.MeterName,
        typeof(LookupReplicaDiagnostics).Assembly.GetName().Version?.ToString());

    internal static readonly ActivitySource ActivitySource = new(LookupReplicaDiagnostics.ActivitySourceName);

    internal static readonly Counter<long> Queries = Meter.CreateCounter<long>(
        "lookupreplica.queries",
        unit: "{query}",
        description: "Queries on lookup tables, by outcome (cache or database).");

    internal static readonly Counter<long> QueryFallbacks = Meter.CreateCounter<long>(
        "lookupreplica.query.fallbacks",
        unit: "{query}",
        description: "Queries on lookup tables that were sent to the database, by reason.");

    internal static readonly Histogram<double> CacheQueryDuration = Meter.CreateHistogram<double>(
        "lookupreplica.cache.query.duration",
        unit: "s",
        description: "Time spent running a query against cached rows.");

    internal static readonly Counter<long> TableLoads = Meter.CreateCounter<long>(
        "lookupreplica.table.loads",
        unit: "{load}",
        description: "Lookup table load attempts, by outcome.");

    internal static readonly Histogram<double> TableLoadDuration = Meter.CreateHistogram<double>(
        "lookupreplica.table.load.duration",
        unit: "s",
        description: "Time spent loading a lookup table from the database.");

    internal static readonly Histogram<long> TableRowsLoaded = Meter.CreateHistogram<long>(
        "lookupreplica.table.rows",
        unit: "{row}",
        description: "Number of rows read when a lookup table was loaded.");

    public static Activity? StartQuery(bool cache, string tables, string? reason = null)
    {
        var activity = ActivitySource.StartActivity("lookupreplica.query", ActivityKind.Internal);
        if (activity is null)
        {
            return null;
        }

        activity.SetTag("lookupreplica.outcome", cache ? "cache" : "database");
        activity.SetTag("lookupreplica.tables", tables);
        if (reason is not null)
        {
            activity.SetTag("lookupreplica.reason", reason);
        }

        return activity;
    }

    public static Activity? StartTableLoad(string table)
    {
        var activity = ActivitySource.StartActivity("lookupreplica.load", ActivityKind.Internal);
        activity?.SetTag("lookupreplica.table", table);
        return activity;
    }

    public static void RecordCacheQuery(string tables, TimeSpan duration)
    {
        var tags = new TagList
        {
            { "lookupreplica.outcome", "cache" },
            { "lookupreplica.tables", tables },
        };
        Queries.Add(1, in tags);
        CacheQueryDuration.Record(duration.TotalSeconds, in tags);
    }

    public static void RecordDatabaseQuery(string tables, string reason)
    {
        var tags = new TagList
        {
            { "lookupreplica.outcome", "database" },
            { "lookupreplica.tables", tables },
        };
        Queries.Add(1, in tags);
        QueryFallbacks.Add(1, new KeyValuePair<string, object?>("lookupreplica.reason", reason));
    }

    public static void RecordTableLoad(string table, string outcome, int? rows, TimeSpan? duration)
    {
        var tags = new TagList
        {
            { "lookupreplica.table", table },
            { "lookupreplica.outcome", outcome },
        };
        TableLoads.Add(1, in tags);
        if (duration is { } elapsed)
        {
            TableLoadDuration.Record(elapsed.TotalSeconds, in tags);
        }

        if (rows is { } count)
        {
            TableRowsLoaded.Record(count, new KeyValuePair<string, object?>("lookupreplica.table", table));
        }
    }

    public static string JoinTables(IEnumerable<string> tables)
        => string.Join(",", tables.OrderBy(static name => name, StringComparer.Ordinal));

    public static void CompleteWhenFinished(Task task, Activity? activity)
    {
        if (activity is null)
        {
            return;
        }

        if (task.IsCompleted)
        {
            activity.Dispose();
            return;
        }

        _ = task.ContinueWith(
            static (_, state) => ((Activity)state!).Dispose(),
            activity,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
