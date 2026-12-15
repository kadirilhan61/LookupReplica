using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace LookupReplica.Internal;

/// <summary>One marked root entity type and whether it can be cached.</summary>
internal sealed class LookupTableInfo
{
    public LookupTableInfo(IEntityType entityType, string? notCacheableReason)
    {
        EntityType = entityType;
        NotCacheableReason = notCacheableReason;
    }

    public IEntityType EntityType { get; }

    public Type ClrType => EntityType.ClrType;

    public string? NotCacheableReason { get; }

    public bool IsCacheable => NotCacheableReason is null;
}

/// <summary>The lookup tables of one EF Core model, computed once per model.</summary>
internal sealed class LookupModelInfo
{
    private static readonly ConditionalWeakTable<IModel, LookupModelInfo> Cache = new();

    private readonly Dictionary<IEntityType, LookupTableInfo> _tables = [];

    private LookupModelInfo(IModel model)
    {
        foreach (var entityType in model.GetEntityTypes())
        {
            if (entityType.BaseType is not null || !entityType.IsLookupTable())
            {
                continue;
            }

            var table = new LookupTableInfo(entityType, GetNotCacheableReason(entityType));
            _tables.Add(entityType, table);
            HasCacheableTables |= table.IsCacheable;
        }
    }

    public IReadOnlyCollection<LookupTableInfo> Tables => _tables.Values;

    public bool HasCacheableTables { get; }

    public static LookupModelInfo For(IModel model) => Cache.GetValue(model, static m => new LookupModelInfo(m));

    /// <summary>Finds the lookup table an entity type belongs to: its own, its base type's or its owner's.</summary>
    public LookupTableInfo? Find(IEntityType entityType)
    {
        var current = entityType;
        while (current.IsOwned() && current.FindOwnership() is { } ownership)
        {
            current = ownership.PrincipalEntityType;
        }

        return _tables.GetValueOrDefault(current.GetRootType());
    }

    private static string? GetNotCacheableReason(IEntityType entityType)
    {
        if (entityType.IsOwned())
        {
            return "owned entity types are cached with their owner";
        }

        if (entityType.HasSharedClrType)
        {
            return "shared-type entity types are not supported";
        }

        if (HasQueryFilter(entityType))
        {
            return "entity types with a global query filter are not supported yet";
        }

        return null;
    }

    private static bool HasQueryFilter(IEntityType entityType)
    {
#if NET10_0_OR_GREATER
        return entityType.GetDeclaredQueryFilters().Count > 0;
#else
        return entityType.GetQueryFilter() is not null;
#endif
    }
}
