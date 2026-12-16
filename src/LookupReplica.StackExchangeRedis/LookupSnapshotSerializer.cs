using System.Buffers;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LookupReplica.Internal;

/// <summary>
/// Writes lookup snapshots to JSON and reads them back field by field, private fields included, so that a
/// row comes back exactly as EF Core materialized it. Private setters, read-only fields, constructors
/// without a parameterless overload and the derived types of an inheritance hierarchy all round-trip.
/// </summary>
internal static class LookupSnapshotSerializer
{
    /// <summary>The payload format. A payload in any other format is treated as missing.</summary>
    internal const int Format = 2;

    // Versions before format 2 read their rows from "Items". A string there makes them log a warning and
    // send the query to the database, instead of reading rows whose values are all missing.
    private const string LegacyItemsMarker = "lookupreplica-format-2";

    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new FieldwiseConverterFactory() },
    };

    [ThreadStatic]
    private static HashSet<object>? _writePath;

    /// <summary>Serializes <paramref name="snapshot"/>.</summary>
    /// <exception cref="NotSupportedException">A row holds a value that cannot be stored faithfully.</exception>
    public static string Serialize(LookupSnapshot snapshot)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            var types = new List<Type>();
            var typeIndexes = new Dictionary<Type, int>();

            writer.WriteStartObject();
            writer.WriteNumber("Format", Format);
            writer.WriteString("EntityType", TypeName(snapshot.EntityType));
            writer.WriteString("LoadedAt", snapshot.LoadedAt);
            if (snapshot.Source is null)
            {
                writer.WriteNull("Source");
            }
            else
            {
                writer.WriteString("Source", snapshot.Source);
            }

            writer.WriteString("Items", LegacyItemsMarker);
            writer.WriteStartArray("Rows");
            foreach (var item in snapshot.Items)
            {
                var type = StoredType(item!.GetType());
                if (!typeIndexes.TryGetValue(type, out var index))
                {
                    index = types.Count;
                    typeIndexes.Add(type, index);
                    types.Add(type);
                }

                writer.WriteStartObject();
                writer.WriteNumber("t", index);
                writer.WritePropertyName("v");
                JsonSerializer.Serialize(writer, item, type, Options);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("Types");
            foreach (var type in types)
            {
                writer.WriteStringValue(TypeName(type));
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Reads a snapshot, or returns <see langword="null"/> with the reason in <paramref name="problem"/>
    /// when the payload cannot be read faithfully.
    /// </summary>
    public static LookupSnapshot? Deserialize(string json, out string? problem)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("Format", out var format)
                || format.ValueKind != JsonValueKind.Number
                || format.GetInt32() != Format)
            {
                problem = "it was written by another version of LookupReplica";
                return null;
            }

            var entityType = ResolveType(root.GetProperty("EntityType").GetString());
            if (entityType is null)
            {
                problem = "its entity type could not be resolved";
                return null;
            }

            var types = new List<Type>();
            foreach (var name in root.GetProperty("Types").EnumerateArray())
            {
                var type = ResolveType(name.GetString());
                if (type is null || !entityType.IsAssignableFrom(type))
                {
                    problem = $"its row type {name.GetString()} could not be resolved";
                    return null;
                }

                types.Add(type);
            }

            var rows = root.GetProperty("Rows");
            var items = Array.CreateInstance(entityType, rows.GetArrayLength());
            var i = 0;
            foreach (var row in rows.EnumerateArray())
            {
                var type = types[row.GetProperty("t").GetInt32()];
                var value = row.GetProperty("v").Deserialize(type, Options);
                if (value is null || value.GetType() != type)
                {
                    problem = "a row could not be read";
                    return null;
                }

                items.SetValue(value, i++);
            }

            var source = root.GetProperty("Source");
            problem = null;
            return new LookupSnapshot(
                entityType,
                items,
                root.GetProperty("LoadedAt").GetDateTimeOffset(),
                source.ValueKind == JsonValueKind.Null ? null : source.GetString());
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or ArgumentException
            or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException
            or MemberAccessException)
        {
            problem = exception.Message;
            return null;
        }
    }

    /// <summary>The type a row is stored as: a lazy-loading proxy is stored as the entity type it derives from.</summary>
    private static Type StoredType(Type type)
    {
        while (type.Assembly.IsDynamic && type.BaseType is { } baseType)
        {
            type = baseType;
        }

        return type;
    }

    private static string TypeName(Type type)
        => type.AssemblyQualifiedName
            ?? throw new NotSupportedException($"Lookup entity type {type} has no assembly-qualified name.");

    private static Type? ResolveType(string? name)
        => string.IsNullOrEmpty(name) ? null : Type.GetType(name, throwOnError: false);

    /// <summary>Whether values of <paramref name="type"/> are stored field by field rather than by System.Text.Json's defaults.</summary>
    private static bool IsStoredByFields(Type type)
        => !type.IsPrimitive
            && !type.IsEnum
            && !type.IsArray
            && !type.IsPointer
            && !type.IsByRef
            && !type.IsInterface
            && !type.IsAbstract
            && !type.ContainsGenericParameters
            && Nullable.GetUnderlyingType(type) is null
            && !typeof(Delegate).IsAssignableFrom(type)
            && !typeof(IEnumerable).IsAssignableFrom(type)
            && !IsFrameworkType(type);

    private static bool IsFrameworkType(Type type)
        => type.Namespace is { } name
            && (name is "System" or "Microsoft"
                || name.StartsWith("System.", StringComparison.Ordinal)
                || name.StartsWith("Microsoft.", StringComparison.Ordinal));

    private sealed class FieldwiseConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => IsStoredByFields(typeToConvert);

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
            => (JsonConverter)Activator.CreateInstance(typeof(FieldwiseConverter<>).MakeGenericType(typeToConvert))!;
    }

    /// <summary>Writes every instance field of <typeparamref name="T"/> and its base types, and sets them back without calling a constructor.</summary>
    private sealed class FieldwiseConverter<T> : JsonConverter<T>
    {
        private static readonly (string Name, FieldInfo Field)[] Fields = GetFields();
        private static readonly Dictionary<string, FieldInfo> FieldsByName =
            Fields.ToDictionary(static f => f.Name, static f => f.Field, StringComparer.Ordinal);

        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw new JsonException($"Expected an object for {typeof(T)}.");
            }

            // Boxed, so that the fields of a struct are set on one instance.
            var instance = RuntimeHelpers.GetUninitializedObject(typeof(T));
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    return (T)instance;
                }

                var name = reader.GetString()!;
                reader.Read();
                if (FieldsByName.TryGetValue(name, out var field))
                {
                    field.SetValue(instance, JsonSerializer.Deserialize(ref reader, field.FieldType, options));
                }
                else
                {
                    reader.Skip();
                }
            }

            throw new JsonException($"Unexpected end of a {typeof(T)} value.");
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            var runtimeType = value!.GetType();
            if (runtimeType != typeof(T) && StoredType(runtimeType) != typeof(T))
            {
                // Its own fields would be lost: refuse rather than store an incomplete copy.
                throw new NotSupportedException(
                    $"A {typeof(T)} field holds a {runtimeType}; only table rows may be of a derived type.");
            }

            var path = _writePath ??= new HashSet<object>(ReferenceEqualityComparer.Instance);
            var tracked = !typeof(T).IsValueType;
            if (tracked && !path.Add(value))
            {
                // A reference back to an object being written, such as an owned type's owner: like ReferenceHandler.IgnoreCycles.
                writer.WriteNullValue();
                return;
            }

            try
            {
                writer.WriteStartObject();
                foreach (var (name, field) in Fields)
                {
                    writer.WritePropertyName(name);
                    JsonSerializer.Serialize(writer, field.GetValue(value), field.FieldType, options);
                }

                writer.WriteEndObject();
            }
            finally
            {
                if (tracked)
                {
                    path.Remove(value);
                }
            }
        }

        private static (string Name, FieldInfo Field)[] GetFields()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var fields = new List<(string Name, FieldInfo Field)>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (var type = typeof(T); type is not null && type != typeof(object) && type != typeof(ValueType); type = type.BaseType)
            {
                foreach (var field in type.GetFields(flags))
                {
                    if (typeof(Delegate).IsAssignableFrom(field.FieldType)
                        || field.FieldType.Namespace?.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) == true)
                    {
                        // Event handlers and services EF Core injects, such as a lazy loader, are not row data.
                        continue;
                    }

                    var name = names.Add(field.Name) ? field.Name : $"{type.FullName}.{field.Name}";
                    names.Add(name);
                    fields.Add((name, field));
                }
            }

            return [.. fields];
        }
    }
}
