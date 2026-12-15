using System.Collections.Concurrent;
using System.Reflection;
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
    private readonly Type[] _entityClrTypes;
    private readonly ConcurrentDictionary<Type, bool> _returnsEntities = new();

    private LookupModelInfo(IModel model)
    {
        _entityClrTypes = model.GetEntityTypes().Select(e => e.ClrType).Distinct().ToArray();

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

    /// <summary>
    /// Whether a query result of this type can hold entity instances, which a tracking query would
    /// track. Projections to scalars or to classes without entities never do.
    /// </summary>
    public bool ReturnsEntities(Type resultType)
        => _returnsEntities.GetOrAdd(resultType, type => ContainsEntity(type, []));

    private bool ContainsEntity(Type type, HashSet<Type> visited)
    {
        if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || !visited.Add(type))
        {
            return false;
        }

        // object, interfaces and base classes may hold an entity at run time: treat them as entities.
        if (_entityClrTypes.Any(clrType => type.IsAssignableFrom(clrType) || clrType.IsAssignableFrom(type)))
        {
            return true;
        }

        if (type.HasElementType)
        {
            return ContainsEntity(type.GetElementType()!, visited);
        }

        if (type.IsGenericType && type.GetGenericArguments().Any(argument => ContainsEntity(argument, visited)))
        {
            return true;
        }

        if (type.Namespace?.StartsWith("System", StringComparison.Ordinal) == true)
        {
            return false;
        }

        // Anonymous types and DTOs: an entity in any member is tracked too.
        const BindingFlags members = BindingFlags.Public | BindingFlags.Instance;
        return type.GetProperties(members).Any(property => ContainsEntity(property.PropertyType, visited))
            || type.GetFields(members).Any(field => ContainsEntity(field.FieldType, visited));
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
