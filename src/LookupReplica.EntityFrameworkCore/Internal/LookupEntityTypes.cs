using System.Collections.Concurrent;

namespace LookupReplica.Internal;

/// <summary>
/// The CLR types of the lookup tables of every model LookupReplica has seen, and of the rows each table
/// may hold (the root type and its derived types). A cache that reads snapshots back from an outside
/// store, such as Redis, resolves type names only against these types: a payload can never make it
/// create an instance of any other type.
/// </summary>
internal static class LookupEntityTypes
{
    private static readonly ConcurrentDictionary<string, Table> Tables = new(StringComparer.Ordinal);

    /// <summary>Registers a lookup table's root type and the row types it may hold.</summary>
    public static void Register(Type rootType, IEnumerable<Type> rowTypes)
    {
        var table = Tables.GetOrAdd(NameOf(rootType), static (_, root) => new Table(root), rootType);
        foreach (var rowType in rowTypes)
        {
            if (rootType.IsAssignableFrom(rowType) && !rowType.IsAbstract)
            {
                table.RowTypes.TryAdd(NameOf(rowType), rowType);
            }
        }
    }

    /// <summary>Finds a registered lookup table's root type by its assembly-qualified name.</summary>
    public static Type? FindRoot(string? name)
        => name is not null && Tables.TryGetValue(Normalize(name), out var table) ? table.RootType : null;

    /// <summary>Finds a row type registered for <paramref name="rootType"/> by its assembly-qualified name.</summary>
    public static Type? FindRow(Type rootType, string? name)
        => name is not null
            && Tables.TryGetValue(NameOf(rootType), out var table)
            && table.RowTypes.TryGetValue(Normalize(name), out var rowType)
                ? rowType
                : null;

    /// <summary>
    /// A type's name and its assembly's simple name, without version, culture or public key token, so
    /// that a snapshot written by another build of the same application still resolves.
    /// </summary>
    private static string NameOf(Type type)
        => Normalize(type.AssemblyQualifiedName ?? throw new NotSupportedException($"Lookup entity type {type} has no assembly-qualified name."));

    private static string Normalize(string assemblyQualifiedName)
    {
        // "Namespace.Type[[Generic, Assembly, Version=...]], Assembly, Version=..., Culture=..., PublicKeyToken=..."
        var depth = 0;
        for (var i = 0; i < assemblyQualifiedName.Length; i++)
        {
            switch (assemblyQualifiedName[i])
            {
                case '[':
                    depth++;
                    break;
                case ']':
                    depth--;
                    break;
                case ',' when depth == 0:
                    var typeName = assemblyQualifiedName[..i].Trim();
                    var rest = assemblyQualifiedName[(i + 1)..];
                    var end = rest.IndexOf(',');
                    var assemblyName = (end < 0 ? rest : rest[..end]).Trim();
                    return $"{typeName}, {assemblyName}";
            }
        }

        return assemblyQualifiedName.Trim();
    }

    private sealed class Table(Type rootType)
    {
        public Type RootType { get; } = rootType;

        public ConcurrentDictionary<string, Type> RowTypes { get; } = new(StringComparer.Ordinal);
    }
}
