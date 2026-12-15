namespace LookupReplica;

/// <summary>A copy of every row of one lookup table, as read from the database at one moment.</summary>
public sealed class LookupSnapshot
{
    /// <summary>Creates a snapshot.</summary>
    /// <param name="entityType">The CLR type of the table's entity.</param>
    /// <param name="items">The rows: an array whose element type is exactly <paramref name="entityType"/>.</param>
    /// <param name="loadedAt">When the rows were read from the database.</param>
    public LookupSnapshot(Type entityType, Array items, DateTimeOffset loadedAt)
        : this(entityType, items, loadedAt, source: null)
    {
    }

    /// <summary>Creates a snapshot that remembers which database it was read from.</summary>
    /// <param name="entityType">The CLR type of the table's entity.</param>
    /// <param name="items">The rows: an array whose element type is exactly <paramref name="entityType"/>.</param>
    /// <param name="loadedAt">When the rows were read from the database.</param>
    /// <param name="source">Identifies the database the rows were read from; see <see cref="Source"/>.</param>
    public LookupSnapshot(Type entityType, Array items, DateTimeOffset loadedAt, string? source)
    {
        ArgumentNullException.ThrowIfNull(entityType);
        ArgumentNullException.ThrowIfNull(items);

        if (items.GetType().GetElementType() != entityType)
        {
            throw new ArgumentException(
                $"Expected an array of {entityType.FullName}, got {items.GetType().FullName}.",
                nameof(items));
        }

        EntityType = entityType;
        Items = items;
        LoadedAt = loadedAt;
        Source = source;
    }

    /// <summary>The CLR type of the table's entity.</summary>
    public Type EntityType { get; }

    /// <summary>The rows, as an array of <see cref="EntityType"/>.</summary>
    public Array Items { get; }

    /// <summary>The number of rows.</summary>
    public int Count => Items.Length;

    /// <summary>When the rows were read from the database.</summary>
    public DateTimeOffset LoadedAt { get; }

    /// <summary>
    /// Identifies the database the rows were read from (a hash of its connection string, without
    /// passwords), or <see langword="null"/> when the provider has no connection string. Cache keys
    /// include this value, so each database, for example each tenant's, has its own snapshots.
    /// </summary>
    public string? Source { get; }
}
