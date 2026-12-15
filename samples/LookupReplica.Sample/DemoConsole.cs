using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LookupReplica.Sample;

/// <summary>Console output for the walkthrough.</summary>
public static class DemoConsole
{
    private static readonly object Gate = new();

    public static void Step(string title)
    {
        lock (Gate)
        {
            Console.WriteLine();
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"▶ {title}");
            Console.ResetColor();
        }
    }

    public static void Row(object? value)
    {
        lock (Gate)
        {
            Console.WriteLine($"    {value}");
        }
    }

    public static void Info(string text)
    {
        lock (Gate)
        {
            Console.ForegroundColor = ConsoleColor.DarkGray;
            Console.WriteLine($"    {text}");
            Console.ResetColor();
        }
    }

    /// <summary>Runs one step with a fresh context from a new scope, like one web request.</summary>
    public static async Task RunAsync(IHost host, string title, Func<SampleDbContext, Task> step)
    {
        Step(title);
        await using var scope = host.Services.CreateAsyncScope();
        await step(scope.ServiceProvider.GetRequiredService<SampleDbContext>());
    }

    internal static void Log(string message)
    {
        var color = message.StartsWith("Answered from cache", StringComparison.Ordinal) ? ConsoleColor.Green
            : message.StartsWith("Sent to database", StringComparison.Ordinal) ? ConsoleColor.Yellow
            : ConsoleColor.Magenta;

        lock (Gate)
        {
            Console.ForegroundColor = color;
            Console.WriteLine($"    ↳ {message}");
            Console.ResetColor();
        }
    }
}

/// <summary>
/// Writes log lines synchronously, so that they appear between the step titles and results
/// (the built-in console logger writes from a background queue).
/// </summary>
public sealed class DemoLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new DemoLogger();

    public void Dispose()
    {
    }

    private sealed class DemoLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        // Level filtering is done by the logging configuration in Program.cs.
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => DemoConsole.Log(formatter(state, exception));
    }
}
