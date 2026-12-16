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
/// Type names in a payload are resolved only against the lookup tables of the EF Core models in this
/// process (<see cref="LookupEntityTypes"/>), never with <see cref="Type.GetType(string)"/>: whoever can
/// write to Redis cannot make the application create instances of other types.
/// </summary>
internal static class LookupSnapshotSerializer
{
    /// <summary>The payload format. A payload in any other format is treated as missing.</summary>
    internal const int Format = 2;

    // Versions before format 2 read their rows from "Items". A string there makes them log a warning and
    // send the query to the database, instead of reading rows whose values are all missing.
    private const string LegacyItemsMarker = "lookupreplica-format-2";

    // A payload starts with {"Version":"<32 hex digits>", so that a reader can fetch its version with a
    // GETRANGE of a few bytes and keep using its local copy while the version is unchanged.
    private const string VersionPrefix = "{\"Version\":\"";

    /// <summary>The length of a payload version: a GUID in "N" format.</summary>
    internal const int VersionLength = 32;

    /// <summary>The offset of the version in a payload.</summary>
    internal static int VersionOffset => VersionPrefix.Length;

    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new FieldwiseConverterFactory() },
    };

    [ThreadStatic]
    private static HashSet<object>? _writePath;

    /// <summary>Creates a new payload version.</summary>
    public static string NewVersion() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// Reads the version at the start of a payload, or of the few bytes a GETRANGE returned from
    /// <see cref="VersionOffset"/>; <see langword="null"/> when it has none, for example when an older
    /// version of LookupReplica wrote it.
    /// </summary>
    public static string? ReadVersion(string? payload, bool isRange = false)
    {
        if (payload is null)
        {
            return null;
        }

        if (!isRange)
        {
            if (!payload.StartsWith(VersionPrefix, StringComparison.Ordinal) || payload.Length < VersionOffset + VersionLength)
            {
                return null;
            }

            payload = payload.Substring(VersionOffset, VersionLength);
        }

        return payload.Length == VersionLength && payload.All(char.IsAsciiHexDigitLower) ? payload : null;
    }

    /// <summary>Serializes <paramref name="snapshot"/> under <paramref name="version"/>.</summary>
    /// <exception cref="NotSupportedException">A row holds a value that cannot be stored faithfully.</exception>
    public static string Serialize(LookupSnapshot snapshot, string version)
    {
        if (ReadVersion(version, isRange: true) is null)
        {
            throw new ArgumentException("A payload version is 32 lowercase hex digits.", nameof(version));
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            var types = new List<Type>();
            var typeIndexes = new Dictionary<Type, int>();

            writer.WriteStartObject();
            writer.WriteString("Version", version);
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

            var entityTypeName = root.GetProperty("EntityType").GetString();
            var entityType = LookupEntityTypes.FindRoot(entityTypeName);
            if (entityType is null)
            {
                problem = $"its entity type {entityTypeName} is not a lookup table of this application";
                return null;
            }

            var types = new List<Type>();
            foreach (var name in root.GetProperty("Types").EnumerateArray())
            {
                var type = LookupEntityTypes.FindRow(entityType, name.GetString());
                if (type is null)
                {
                    problem = $"its row type {name.GetString()} is not a row type of lookup table {entityType}";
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
