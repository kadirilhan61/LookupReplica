using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.EntityFrameworkCore.Metadata;

namespace LookupReplica.Internal;

/// <summary>
/// Copies cached entities for callers when <see cref="LookupReplicaOptions.CloneReturnedEntities"/> is on.
/// Fields are copied with <see cref="object.MemberwiseClone"/>; then everything a caller could change in
/// place is copied too: owned objects and collections, complex type values, arrays, primitive collections
/// and other mutable property values. Changing a returned entity can then never change the cache.
/// </summary>
internal static class LookupEntityCloner
{
    private static readonly ConcurrentDictionary<Type, Func<object, object>> ShallowCloners = new();
    private static readonly ConcurrentDictionary<Type, bool> MutableTypes = new();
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

        CopyMembers(source, clone, metadata, clones);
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

    /// <summary>
    /// Replaces, in <paramref name="clone"/>, the values of <paramref name="type"/>'s properties and complex
    /// properties that a caller could change in place with copies of them.
    /// </summary>
    private static void CopyMembers(object source, object clone, ITypeBase type, Dictionary<object, object> clones)
    {
        foreach (var property in type.GetProperties())
        {
            if (GetMemberValue(source, property) is { } value && IsMutable(value))
            {
                SetMemberValue(clone, property, CopyValue(value, clones));
            }
        }

        foreach (var complexProperty in type.GetComplexProperties())
        {
            if (GetMemberValue(source, complexProperty) is not { } value)
            {
                continue;
            }

            object copy;
            if (complexProperty.IsCollection && value is IEnumerable items and not string)
            {
                var copies = new List<object?>();
                foreach (var item in items)
                {
                    copies.Add(item is null ? null : CopyComplex(item, complexProperty.ComplexType, clones));
                }

                copy = CreateCollection(value, MemberType(complexProperty), complexProperty.ComplexType.ClrType, copies) ?? value;
            }
            else
            {
                // A struct was copied with its owner already; its own mutable members still need copies.
                copy = CopyComplex(value, complexProperty.ComplexType, clones);
            }

            SetMemberValue(clone, complexProperty, copy);
        }
    }

    private static object CopyComplex(object source, IComplexType complexType, Dictionary<object, object> clones)
    {
        if (!source.GetType().IsValueType && clones.TryGetValue(source, out var existing))
        {
            return existing;
        }

        var copy = ShallowClone(source);
        if (!source.GetType().IsValueType)
        {
            clones[source] = copy;
        }

        CopyMembers(source, copy, complexType, clones);
        return copy;
    }

    /// <summary>Whether a property value can be changed in place: anything but strings and plain values.</summary>
    private static bool IsMutable(object value) => MutableTypes.GetOrAdd(value.GetType(), IsMutableType);

    private static bool IsMutableType(Type type)
        => type != typeof(string)
            && !type.IsPrimitive
            && !type.IsEnum
            && type != typeof(decimal) && type != typeof(DateTime) && type != typeof(DateTimeOffset)
            && type != typeof(TimeSpan) && type != typeof(DateOnly) && type != typeof(TimeOnly) && type != typeof(Guid)
            && (!type.IsValueType || ContainsReferences(type, []));

    private static bool ContainsReferences(Type valueType, HashSet<Type> visited)
        => visited.Add(valueType)
            && valueType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(field => !field.FieldType.IsValueType || ContainsReferences(field.FieldType, visited));

    /// <summary>
    /// Copies a property value: arrays and collections (a primitive collection, or a value converted to a
    /// column) with their mutable elements, and any other object with <see cref="object.MemberwiseClone"/>.
    /// </summary>
    private static object CopyValue(object value, Dictionary<object, object> clones)
    {
        if (!IsMutable(value))
        {
            return value;
        }

        var type = value.GetType();
        if (!type.IsValueType && clones.TryGetValue(value, out var existing))
        {
            return existing;
        }

        object copy;
        if (value is Array array)
        {
            var arrayCopy = (Array)array.Clone();
            if (array.Rank == 1)
            {
                for (var i = 0; i < arrayCopy.Length; i++)
                {
                    if (arrayCopy.GetValue(i) is { } element && IsMutable(element))
                    {
                        arrayCopy.SetValue(CopyValue(element, clones), i);
                    }
                }
            }

            copy = arrayCopy;
        }
        else if (value is IEnumerable items && ElementType(type) is { } elementType)
        {
            var copies = new List<object?>();
            foreach (var item in items)
            {
                copies.Add(item is null ? null : CopyValue(item, clones));
            }

            copy = CreateCollection(value, type, elementType, copies) ?? ShallowClone(value);
        }
        else
        {
            copy = ShallowClone(value);
        }

        if (!type.IsValueType)
        {
            clones[value] = copy;
        }

        return copy;
    }

    private static Type? ElementType(Type collectionType)
        => collectionType.GetInterfaces()
            .Append(collectionType)
            .FirstOrDefault(static i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            ?.GetGenericArguments()[0];

    /// <summary>
    /// Creates a collection of <paramref name="declaredType"/> (or of the source's own type) holding
    /// <paramref name="items"/>, or returns <see langword="null"/> when none can be created.
    /// </summary>
    private static object? CreateCollection(object source, Type declaredType, Type itemType, List<object?> items)
    {
        if (declaredType.IsArray || source is Array)
        {
            var array = Array.CreateInstance(itemType, items.Count);
            for (var i = 0; i < items.Count; i++)
            {
                array.SetValue(items[i], i);
            }

            return array;
        }

        // The source's own type keeps a HashSet a HashSet; a declared interface falls back to List<T>.
        foreach (var candidate in new[] { source.GetType(), typeof(List<>).MakeGenericType(itemType) })
        {
            if (!declaredType.IsAssignableFrom(candidate)
                || candidate.IsAbstract
                || candidate.GetConstructor(Type.EmptyTypes) is null
                || candidate.GetMethod("Add", [itemType]) is not { } add)
            {
                continue;
            }

            var collection = Activator.CreateInstance(candidate)!;
            foreach (var item in items)
            {
                add.Invoke(collection, [item]);
            }

            return collection;
        }

        return null;
    }

    private static object ShallowClone(object value)
        => ShallowCloners.GetOrAdd(value.GetType(), CreateShallowCloner)(value);

    private static Type MemberType(IPropertyBase member)
        => member.PropertyInfo?.PropertyType ?? member.FieldInfo?.FieldType ?? member.ClrType;

    private static object? GetMemberValue(object source, IPropertyBase member)
    {
        if (member.IsShadowProperty() || member.IsIndexerProperty())
        {
            return null;
        }

        if (member.PropertyInfo?.GetMethod is not null)
        {
            return member.PropertyInfo.GetValue(source);
        }

        return member.FieldInfo?.GetValue(source);
    }

    private static void SetMemberValue(object target, IPropertyBase member, object value)
    {
        // The backing field first, as EF Core does: a property setter may validate or ignore the value,
        // and reflection can set a read-only field.
        if (member.FieldInfo is not null)
        {
            member.FieldInfo.SetValue(target, value);
            return;
        }

        member.PropertyInfo?.SetMethod?.Invoke(target, [value]);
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
