using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;

namespace LookupReplica.Internal;

/// <summary>Runs a rewritten query against cached rows and shapes the result the way EF Core would.</summary>
internal static class InMemoryQueryExecutor
{
    private delegate object AsyncResultFactory(IQueryProvider provider, Expression query, CancellationToken cancellationToken);

    private static readonly ConcurrentDictionary<Type, AsyncResultFactory> AsyncFactories = new();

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

    public static TResult Execute<TResult>(IQueryProvider provider, Expression query)
        => provider.Execute<TResult>(query);

    public static TResult ExecuteAsync<TResult>(IQueryProvider provider, Expression query, CancellationToken cancellationToken)
        => (TResult)AsyncFactories.GetOrAdd(typeof(TResult), CreateAsyncFactory)(provider, query, cancellationToken);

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

    private static Task<T> CreateTask<T>(IQueryProvider provider, Expression query, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }

        try
        {
            return Task.FromResult(provider.Execute<T>(query));
        }
        catch (Exception exception)
        {
            // EF Core reports errors such as "Sequence contains no elements" through the task.
            return Task.FromException<T>(exception);
        }
    }

    private static IAsyncEnumerable<T> CreateAsyncEnumerable<T>(IQueryProvider provider, Expression query, CancellationToken cancellationToken)
        => new SynchronousAsyncEnumerable<T>(provider.Execute<IEnumerable<T>>(query));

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
