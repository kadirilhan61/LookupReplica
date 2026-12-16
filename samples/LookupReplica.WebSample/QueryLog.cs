using System.Collections.Concurrent;

namespace LookupReplica.WebSample;

public sealed record LogEntry(DateTimeOffset Time, string Message);

/// <summary>
/// Keeps LookupReplica's log lines: the most recent ones for the log panel, and the ones written
/// during the current HTTP request so that each API response can list them.
/// </summary>
public sealed class QueryLog
{
    private const int Capacity = 200;
    private static readonly AsyncLocal<List<string>?> CurrentRequest = new();
    private static readonly AsyncLocal<bool> Inspecting = new();
    private readonly ConcurrentQueue<LogEntry> _recent = new();

    public static void BeginRequest() => CurrentRequest.Value = [];

    /// <summary>
    /// Leaves out the lines written until the returned scope is disposed. The page's own checks
    /// (comparing each table in the database with the cache) use it, so they do not crowd the log.
    /// </summary>
    public static IDisposable Quiet()
    {
        Inspecting.Value = true;
        return new QuietScope();
    }

    private sealed class QuietScope : IDisposable
    {
        public void Dispose() => Inspecting.Value = false;
    }

    public static IReadOnlyList<string> RequestEntries()
    {
        var entries = CurrentRequest.Value;
        if (entries is null)
        {
            return [];
        }

        lock (entries)
        {
            return entries.ToArray();
        }
    }

    public IReadOnlyCollection<LogEntry> Recent => _recent.Reverse().ToArray();

    public void Add(string message)
    {
        if (Inspecting.Value)
        {
            return;
        }

        _recent.Enqueue(new LogEntry(DateTimeOffset.Now, message));
        while (_recent.Count > Capacity)
        {
            _recent.TryDequeue(out _);
        }

        if (CurrentRequest.Value is { } entries)
        {
            lock (entries)
            {
                entries.Add(message);
            }
        }
    }
}

/// <summary>Feeds the LookupReplica log categories into <see cref="QueryLog"/>.</summary>
public sealed class QueryLogProvider(QueryLog log) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new QueryLogger(log, categoryName);

    public void Dispose()
    {
    }

    private sealed class QueryLogger(QueryLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => category.StartsWith("LookupReplica", StringComparison.Ordinal);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                log.Add(formatter(state, exception));
            }
        }
    }
}
