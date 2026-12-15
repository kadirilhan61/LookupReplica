namespace LookupReplica;

/// <summary>A copy of every row of one lookup table, as read from the database at one moment.</summary>
public sealed class LookupSnapshot
{
    /// <summary>Creates a snapshot.</summary>
    /// <param name="entityType">The CLR type of the table's entity.</param>
    /// <param name="items">The rows: an array whose element type is exactly <paramref name="entityType"/>.</param>
    /// <param name="loadedAt">When the rows were read from the database.</param>
    public LookupSnapshot(Type entityType, Array items, DateTimeOffset loadedAt)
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
    }

    /// <summary>The CLR type of the table's entity.</summary>
    public Type EntityType { get; }

    /// <summary>The rows, as an array of <see cref="EntityType"/>.</summary>
    public Array Items { get; }

    /// <summary>The number of rows.</summary>
    public int Count => Items.Length;

    /// <summary>When the rows were read from the database.</summary>
    public DateTimeOffset LoadedAt { get; }
}
