using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.EntityFrameworkCore.Metadata;

namespace LookupReplica.Internal;

/// <summary>
/// Copies cached entities for callers when <see cref="LookupReplicaOptions.CloneReturnedEntities"/> is on.
/// Scalar fields are copied with <see cref="object.MemberwiseClone"/>; owned objects and collections
/// are cloned recursively so that changing a returned entity cannot change the cache.
/// </summary>
internal static class LookupEntityCloner
{
    private static readonly ConcurrentDictionary<Type, Func<object, object>> ShallowCloners = new();
    private static readonly MethodInfo MemberwiseCloneMethod =
        typeof(object).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic)!;

    public static object Clone(object source, IEntityType? entityType, IModel model)
    {
        var clones = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
        return CloneCore(source, entityType, model, clones);
    }

    private static object CloneCore(
        object source,
        IEntityType? entityType,
        IModel model,
        Dictionary<object, object> clones)
    {
        if (clones.TryGetValue(source, out var existing))
        {
            return existing;
        }

        var type = source.GetType();
        var clone = ShallowCloners.GetOrAdd(type, CreateShallowCloner)(source);
        clones[source] = clone;

        var metadata = model.FindEntityType(type) ?? entityType;
        if (metadata is null)
        {
            return clone;
        }

        foreach (var navigation in metadata.GetNavigations())
        {
            if (!navigation.TargetEntityType.IsOwned())
            {
                continue;
            }

            var value = GetMemberValue(source, navigation);
            if (value is null)
            {
                continue;
            }

            var clonedValue = navigation.IsCollection
                ? CloneOwnedCollection(value, navigation, model, clones)
                : CloneCore(value, navigation.TargetEntityType, model, clones);
            SetMemberValue(clone, navigation, clonedValue);
        }

        return clone;
    }

    private static object CloneOwnedCollection(
        object source,
        INavigation navigation,
        IModel model,
        Dictionary<object, object> clones)
    {
        if (source is not IEnumerable enumerable)
        {
            return source;
        }

        var items = new List<object?>();
        foreach (var item in enumerable)
        {
            items.Add(item is null ? null : CloneCore(item, navigation.TargetEntityType, model, clones));
        }

        var declaredType = navigation.PropertyInfo?.PropertyType ?? navigation.FieldInfo?.FieldType ?? typeof(object);
        var itemType = navigation.TargetEntityType.ClrType;
        if (declaredType.IsArray)
        {
            var array = Array.CreateInstance(itemType, items.Count);
            for (var i = 0; i < items.Count; i++)
            {
                array.SetValue(items[i], i);
            }

            return array;
        }

        var listType = typeof(List<>).MakeGenericType(itemType);
        if (declaredType.IsAssignableFrom(listType))
        {
            var list = (IList)Activator.CreateInstance(listType)!;
            foreach (var item in items)
            {
                list.Add(item);
            }

            return list;
        }

        if (declaredType.IsAbstract || declaredType.GetConstructor(Type.EmptyTypes) is null)
        {
            return source;
        }

        var collection = Activator.CreateInstance(declaredType);
        var add = declaredType.GetMethod("Add", [itemType]);
        if (collection is null || add is null)
        {
            return source;
        }

        foreach (var item in items)
        {
            add.Invoke(collection, [item]);
        }

        return collection;
    }

    private static object? GetMemberValue(object source, INavigation navigation)
    {
        if (navigation.PropertyInfo?.GetMethod is not null)
        {
            return navigation.PropertyInfo.GetValue(source);
        }

        return navigation.FieldInfo?.GetValue(source);
    }

    private static void SetMemberValue(object target, INavigation navigation, object value)
    {
        if (navigation.PropertyInfo?.SetMethod is not null)
        {
            navigation.PropertyInfo.SetValue(target, value);
            return;
        }

        navigation.FieldInfo?.SetValue(target, value);
    }

    private static Func<object, object> CreateShallowCloner(Type type)
    {
        var method = new DynamicMethod(
            $"LookupReplica_Clone_{type.Name}",
            typeof(object),
            [typeof(object)],
            typeof(LookupEntityCloner).Module,
            skipVisibility: true);
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, type);
        il.Emit(OpCodes.Call, MemberwiseCloneMethod);
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<Func<object, object>>();
    }
}
