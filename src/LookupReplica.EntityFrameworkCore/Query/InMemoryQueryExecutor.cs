using System.Collections.Concurrent;
using System.Reflection;

namespace LookupReplica.Internal;

/// <summary>Runs a rewritten query against cached rows and shapes the result the way EF Core would.</summary>
internal static class InMemoryQueryExecutor
{
    private delegate object AsyncResultFactory(Func<object?> run, CancellationToken cancellationToken);

    private static readonly ConcurrentDictionary<Type, AsyncResultFactory> AsyncFactories = new();
    private static readonly ConcurrentDictionary<Type, Func<object, object>> Materializers = new();

    /// <summary>The message of the exception thrown when a null <see cref="Nullable{T}"/> is read.</summary>
    private static readonly string NoValueMessage = GetNoValueMessage();

    /// <summary>
    /// EF Core asks for <c>Task&lt;T&gt;</c> for async scalar operators (FirstOrDefaultAsync, CountAsync...)
    /// and <c>IAsyncEnumerable&lt;T&gt;</c> for async enumeration (ToListAsync, AsAsyncEnumerable...).
    /// </summary>
    public static bool SupportsAsyncResult(Type resultType)
    {
        if (!resultType.IsGenericType)
        {
            return false;
        }

        var definition = resultType.GetGenericTypeDefinition();
        return definition == typeof(Task<>) || definition == typeof(IAsyncEnumerable<>);
    }

    /// <summary>
    /// Whether <paramref name="exception"/>, thrown while running a query against cached rows, means that the
    /// query met a null value: SQL propagates nulls where LINQ to Objects throws, so the database must answer.
    /// </summary>
    public static bool NeedsDatabase(Exception exception)
    {
        while (exception is TargetInvocationException { InnerException: { } inner })
        {
            exception = inner;
        }

        return exception is NullReferenceException
            || (exception is InvalidOperationException && exception.Message == NoValueMessage);
    }

    /// <summary>
    /// Runs the query. A sequence is read to the end here, as EF Core calls this when enumeration starts,
    /// so that an error in the middle of it is seen before any row reaches the caller.
    /// </summary>
    public static TResult Execute<TResult>(Func<object?> run)
    {
        var result = run();
        var resultType = typeof(TResult);
        return result is not null && resultType.IsGenericType && resultType.GetGenericTypeDefinition() == typeof(IEnumerable<>)
            ? (TResult)Materializers.GetOrAdd(resultType.GetGenericArguments()[0], CreateMaterializer)(result)
            : (TResult)result!;
    }

    public static TResult ExecuteAsync<TResult>(Func<object?> run, CancellationToken cancellationToken)
        => (TResult)AsyncFactories.GetOrAdd(typeof(TResult), CreateAsyncFactory)(run, cancellationToken);

    private static AsyncResultFactory CreateAsyncFactory(Type resultType)
    {
        var name = resultType.GetGenericTypeDefinition() == typeof(Task<>)
            ? nameof(CreateTask)
            : nameof(CreateAsyncEnumerable);

        return typeof(InMemoryQueryExecutor)
            .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(resultType.GetGenericArguments()[0])
            .CreateDelegate<AsyncResultFactory>();
    }

    private static Task<T> CreateTask<T>(Func<object?> run, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        try
        {
            return Task.FromResult((T)run()!);
        }
        catch (Exception exception) when (!NeedsDatabase(exception))
        {
            // EF Core reports errors such as "Sequence contains no elements" through the task.
            return Task.FromException<T>(exception);
        }
    }

    private static IAsyncEnumerable<T> CreateAsyncEnumerable<T>(Func<object?> run, CancellationToken cancellationToken)
        => new SynchronousAsyncEnumerable<T>(((IEnumerable<T>)run()!).ToArray());

    private static Func<object, object> CreateMaterializer(Type elementType)
        => typeof(InMemoryQueryExecutor)
            .GetMethod(nameof(Materialize), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(elementType)
            .CreateDelegate<Func<object, object>>();

    private static object Materialize<T>(object source) => ((IEnumerable<T>)source).ToArray();

    private static string GetNoValueMessage()
    {
        try
        {
#pragma warning disable CS8629 // Reading the null value is the point: it gives the runtime's message.
            _ = ((int?)null).Value;
#pragma warning restore CS8629
            return string.Empty;
        }
        catch (InvalidOperationException exception)
        {
            return exception.Message;
        }
    }

    /// <summary>Exposes an in-memory sequence through the async enumeration API EF Core's async operators use.</summary>
    private sealed class SynchronousAsyncEnumerable<T> : IAsyncEnumerable<T>
    {
        private readonly IEnumerable<T> _source;

        public SynchronousAsyncEnumerable(IEnumerable<T> source) => _source = source;

        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => new Enumerator(_source.GetEnumerator(), cancellationToken);

        private sealed class Enumerator : IAsyncEnumerator<T>
        {
            private readonly IEnumerator<T> _inner;
            private readonly CancellationToken _cancellationToken;

            public Enumerator(IEnumerator<T> inner, CancellationToken cancellationToken)
            {
                _inner = inner;
                _cancellationToken = cancellationToken;
            }

            public T Current => _inner.Current;

            public ValueTask<bool> MoveNextAsync()
            {
                _cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.FromResult(_inner.MoveNext());
            }

            public ValueTask DisposeAsync()
            {
                _inner.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
