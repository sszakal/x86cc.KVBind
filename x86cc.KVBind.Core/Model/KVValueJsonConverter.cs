using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace x86cc.KVBind.Core.Model;

/// <summary>
/// Stores a value with its type, so it reads back as the same type: <c>{"t":"s","v":"text"}</c>, where <c>t</c>
/// is the type's code from <see cref="KVValueTypes"/>, or its full .NET name when it has none. A deleted path is
/// <c>{"$tombstone":true}</c>.
/// </summary>
public sealed class KVValueJsonConverter : JsonConverter<KVValue>
{
    // The most type names ValueReaders holds; beyond it, names are resolved uncached.
    private const int MaxValueReaders = 1024;

    // Type names up to this length are looked up without creating a string.
    private const int StackTypeNameLength = 512;

    // Values are written with the caller's options, so an enum arrives as its name when the host serializes
    // enums as strings (e.g. Marten with EnumStorage.AsString) and as a number otherwise; read both.
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        IncludeFields = true, // the items of a tuple
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> OptionsWithFields = [];

    // Strips ", Version=X, Culture=neutral, PublicKeyToken=X" from assembly-qualified type names.
    // Works for generic types too since the same pattern repeats for each type argument.
    // "System.String, System.Private.CoreLib" is sufficient for Type.GetType() to resolve correctly.
    private static readonly Regex VersionSuffix = new(
        @", Version=[^,\[\]]+, Culture=[^,\[\]]+, PublicKeyToken=[^,\[\]]+",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    // Resolving a type name and building its reader are costly and every stored value carries a name; there are
    // few distinct value types, so each name is resolved once. Only names that resolve are cached: a type whose
    // assembly loads later still resolves then, and unknown names in incoming documents cannot grow the cache.
    private static readonly ConcurrentDictionary<string, IValueReader> ValueReaders = new(StringComparer.Ordinal);

    // The full name written for each type without a code.
    private static readonly ConcurrentDictionary<Type, string> FullNames = new();

    // Creates the KVValue of one value type. Reflection builds the reader once per type, not once per value.
    private interface IValueReader
    {
        KVValue Read(ref Utf8JsonReader reader);

        KVValue Empty();
    }

    // Loading a document reads thousands of values, so this allocates nothing but the value. The properties may
    // come in any order: a value that precedes its type is skipped and read once the type is known.
    public override KVValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException($"KVValue must be a JSON object, got '{reader.TokenType}'.");

        IValueReader? valueReader = null;
        KVValue? value = null;
        Utf8JsonReader skippedValue = default;
        var hasSkippedValue = false;
        KVValue? marker = null;

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("t"u8))
            {
                reader.Read();
                valueReader = ReadType(ref reader);
            }
            else if (reader.ValueTextEquals("v"u8))
            {
                reader.Read();
                if (valueReader is not null)
                {
                    value = valueReader.Read(ref reader);
                }
                else
                {
                    skippedValue = reader;
                    hasSkippedValue = true;
                    SkipValue(ref reader);
                }
            }
            else
            {
                KVValue? named = null;
                if (reader.ValueTextEquals("$tombstone"u8)) named = KVValue.Tombstone;
                else if (reader.ValueTextEquals("$replaced"u8)) named = KVValue.Replaced;
                reader.Read();
                if (named is not null && reader.TokenType == JsonTokenType.True) marker = named;
                SkipValue(ref reader);
            }
        }

        if (marker is not null)
            return marker;

        if (valueReader is null)
            throw new JsonException("KVValue object must have a 't', '$tombstone' or '$replaced' property.");

        return value ?? (hasSkippedValue ? valueReader.Read(ref skippedValue) : valueReader.Empty());
    }

    public override void Write(Utf8JsonWriter writer, KVValue value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value == KVValue.Tombstone || value == KVValue.Replaced)
        {
            writer.WriteBoolean(value == KVValue.Tombstone ? "$tombstone"u8 : "$replaced"u8, true);
            writer.WriteEndObject();
            return;
        }

        // The type goes first (and jsonb keeps "t" before "v"), so reading takes one pass.
        var valueType = GetValueType(value);
        writer.WriteString("t"u8, KVValueTypes.CodeToWrite(valueType) ?? FullName(valueType));
        writer.WritePropertyName("v"u8);
        if (value.Value is null)
            writer.WriteNullValue();
        else
            JsonSerializer.Serialize(writer, value.Value, valueType, KVFieldTypes.IsSimple(valueType) ? options : WithFields(options));
        writer.WriteEndObject();
    }

    // For tests: whether a type name is in the resolution cache.
    internal static bool IsCached(string typeName) => ValueReaders.ContainsKey(typeName);

    // An assembly-qualified name as it is stored.
    internal static string WithoutVersion(string assemblyQualifiedName) => VersionSuffix.Replace(assemblyQualifiedName, string.Empty);

    // The items of a tuple are fields, which are left out unless the caller's options include them.
    private static JsonSerializerOptions WithFields(JsonSerializerOptions options) =>
        options.IncludeFields ? options : OptionsWithFields.GetValue(options, static original => new JsonSerializerOptions(original) { IncludeFields = true });

    private static string FullName(Type type) =>
        FullNames.GetOrAdd(type, static written => WithoutVersion(written.AssemblyQualifiedName!));

    private static IValueReader ReadType(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"The type of a KVValue must be a string, got '{reader.TokenType}'.");

        if (reader.HasValueSequence || reader.ValueSpan.Length > StackTypeNameLength)
            return ResolveReader(reader.GetString()!);

        Span<char> buffer = stackalloc char[StackTypeNameLength];
        ReadOnlySpan<char> typeName = buffer[..reader.CopyString(buffer)];
        return ValueReaders.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(typeName, out var cached)
            ? cached
            : ResolveReader(typeName.ToString());
    }

    private static IValueReader ResolveReader(string typeName)
    {
        if (ValueReaders.TryGetValue(typeName, out var cached))
        {
            return cached;
        }

        var type = KVValueTypes.Find(typeName) ?? Type.GetType(typeName, throwOnError: false);
        if (type is null)
        {
            throw new JsonException(typeName.Contains(',', StringComparison.Ordinal)
                ? $"Unable to resolve KV value type '{typeName}'. If the type was renamed or moved, register it with KVValueTypes.Register and this name as a former name."
                : $"Unable to resolve KV value type code '{typeName}'. Register its type with KVValueTypes.Register before reading documents that use it.");
        }

        var created = (IValueReader)Activator.CreateInstance(typeof(ValueReader<>).MakeGenericType(type))!;
        if (ValueReaders.Count < MaxValueReaders)
        {
            ValueReaders.TryAdd(typeName, created);
        }

        return created;
    }

    // Skip() refuses a reader over a partly received stream; the serializer has buffered this whole object, so
    // TrySkip always succeeds.
    private static void SkipValue(ref Utf8JsonReader reader)
    {
        if (!reader.TrySkip())
            throw new JsonException("Incomplete KVValue object.");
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

        public KVValue Empty() => new KVValue<T>(default);
    }
}
