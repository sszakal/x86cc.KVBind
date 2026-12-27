using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace x86cc.KVBind.Core.Model;

public sealed class KVValueJsonConverter : JsonConverter<KVValue>
{
    // The most type names ValueReaders holds; beyond it, names are resolved uncached.
    private const int MaxValueReaders = 1024;

    // Type names up to this length are looked up from the stack; longer ones take the tolerant path.
    private const int StackTypeNameLength = 512;

    // Values are written with the caller's options, so an enum arrives as its name when the host serializes
    // enums as strings (e.g. Marten with EnumStorage.AsString) and as a number otherwise; read both.
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    // Strips ", Version=X, Culture=neutral, PublicKeyToken=X" from assembly-qualified type names.
    // Works for generic types too since the same pattern repeats for each type argument.
    // "System.String, System.Private.CoreLib" is sufficient for Type.GetType() to resolve correctly.
    private static readonly Regex VersionSuffix = new(
        @", Version=[^,\[\]]+, Culture=[^,\[\]]+, PublicKeyToken=[^,\[\]]+",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    // Resolving an assembly-qualified name and building its reader are costly and every stored value carries a
    // name; there are few distinct value types, so each name is resolved once. Only names that resolve are cached:
    // a type whose assembly loads later still resolves then, and unknown names in incoming documents cannot
    // grow the cache.
    private static readonly ConcurrentDictionary<string, IValueReader> ValueReaders = new(StringComparer.Ordinal);

    // Creates the KVValue of one value type. Reflection builds the reader once per type, not once per value.
    private interface IValueReader
    {
        KVValue Read(ref Utf8JsonReader reader);

        KVValue Read(JsonElement element);

        KVValue Empty();
    }

    public override KVValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException($"KVValue must be a JSON object, got '{reader.TokenType}'.");

        // Loading a document reads thousands of values, all written as {"$type":...,"value":...} (jsonb keeps
        // that order), so that layout is read straight from the reader. Anything else (a tombstone, another
        // property order or casing, an unknown type) is read again from the start by the tolerant path.
        var start = reader;
        if (TryReadOrdered(ref reader, out var value))
            return value;

        reader = start;
        return ReadObject(ref reader);
    }

    public override void Write(Utf8JsonWriter writer, KVValue value, JsonSerializerOptions options)
    {
        if (value == KVValue.Tombstone)
        {
            writer.WriteStartObject();
            writer.WriteBoolean("$tombstone", true);
            writer.WriteEndObject();
            return;
        }

        var valueType = GetValueType(value);
        writer.WriteStartObject();
        writer.WriteString("$type", ShortTypeName(valueType));
        writer.WritePropertyName("value");
        if (value.Value is null)
            writer.WriteNullValue();
        else
            JsonSerializer.Serialize(writer, value.Value, valueType, options);
        writer.WriteEndObject();
    }

    // For tests: whether a type name is in the resolution cache.
    internal static bool IsCached(string typeName) => ValueReaders.ContainsKey(typeName);

    private static string ShortTypeName(Type type) =>
        VersionSuffix.Replace(type.AssemblyQualifiedName!, string.Empty);

    private static IValueReader? ResolveReader(string typeName)
    {
        if (ValueReaders.TryGetValue(typeName, out var cached))
        {
            return cached;
        }

        if (Type.GetType(typeName, throwOnError: false) is not { } type)
        {
            return null;
        }

        var created = CreateReader(type);
        if (ValueReaders.Count < MaxValueReaders)
        {
            ValueReaders.TryAdd(typeName, created);
        }

        return created;
    }

    private static IValueReader CreateReader(Type valueType) =>
        (IValueReader)Activator.CreateInstance(typeof(ValueReader<>).MakeGenericType(valueType))!;

    // Reads exactly {"$type":"<known type>","value":...} without allocating anything but the value. On false
    // the reader is somewhere inside the object and the caller starts over.
    private static bool TryReadOrdered(ref Utf8JsonReader reader, [NotNullWhen(true)] out KVValue? value)
    {
        value = null;
        if (!ReadPropertyName(ref reader, "$type"u8)
            || reader.TokenType != JsonTokenType.String
            || reader.HasValueSequence
            || reader.ValueSpan.Length > StackTypeNameLength)
        {
            return false;
        }

        Span<char> buffer = stackalloc char[StackTypeNameLength];
        ReadOnlySpan<char> typeName = buffer[..reader.CopyString(buffer)];
        if (!ValueReaders.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(typeName, out var valueReader))
        {
            valueReader = typeName.IsWhiteSpace() ? null : ResolveReader(typeName.ToString());
        }

        if (valueReader is null || !ReadPropertyName(ref reader, "value"u8))
        {
            return false;
        }

        value = valueReader.Read(ref reader);
        return reader.Read() && reader.TokenType == JsonTokenType.EndObject;
    }

    // Moves onto the value of the next property if that property has the given name.
    private static bool ReadPropertyName(ref Utf8JsonReader reader, ReadOnlySpan<byte> name) =>
        reader.Read()
        && reader.TokenType == JsonTokenType.PropertyName
        && reader.ValueTextEquals(name)
        && reader.Read();

    private static KVValue ReadObject(ref Utf8JsonReader reader)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;

        if (TryGetProperty(root, "$tombstone", out var tombstoneElement) && tombstoneElement.ValueKind == JsonValueKind.True)
            return KVValue.Tombstone;

        if (TryGetProperty(root, "$type", out var typeElement))
            return ReadTypedValue(root, typeElement);

        throw new JsonException("KVValue object must have '$tombstone' or '$type' property.");
    }

    private static KVValue ReadTypedValue(JsonElement root, JsonElement typeElement)
    {
        var typeName = typeElement.ValueKind == JsonValueKind.String ? typeElement.GetString() : null;
        var valueReader = !string.IsNullOrWhiteSpace(typeName)
            ? ResolveReader(typeName)
            : new ValueReader<object>();
        if (valueReader is null)
            throw new JsonException($"Unable to resolve KV value type '{typeName}'.");

        return TryGetProperty(root, "value", out var valueElement)
            ? valueReader.Read(valueElement)
            : valueReader.Empty();
    }

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static Type GetValueType(KVValue value)
    {
        var type = value.GetType();
        while (type is not null)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KVValue<>))
                return type.GetGenericArguments()[0];
            type = type.BaseType;
        }

        return value.Value?.GetType() ?? typeof(object);
    }

    private sealed class ValueReader<T> : IValueReader
    {
        public KVValue Read(ref Utf8JsonReader reader) =>
            reader.TokenType == JsonTokenType.Null
                ? this.Empty()
                : new KVValue<T>(JsonSerializer.Deserialize<T>(ref reader, JsonOptions));

        public KVValue Read(JsonElement element) =>
            element.ValueKind == JsonValueKind.Null
                ? this.Empty()
                : new KVValue<T>(element.Deserialize<T>(JsonOptions));

        public KVValue Empty() => new KVValue<T>(default);
    }
}
