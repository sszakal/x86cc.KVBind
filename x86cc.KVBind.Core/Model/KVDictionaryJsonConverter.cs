using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace x86cc.KVBind.Core.Model;

/// <summary>Stores a <see cref="KVDictionary"/> as one flat object: full path to value.</summary>
internal sealed class KVDictionaryJsonConverter : JsonConverter<KVDictionary>
{
    private const int StackPathLength = 512;

    public override KVDictionary Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException($"Stored values must be a JSON object, got '{reader.TokenType}'.");

        var values = (JsonConverter<KVValue>)options.GetConverter(typeof(KVValue));
        var result = new KVDictionary();
        Span<char> buffer = stackalloc char[StackPathLength];
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            // Split into parent and field straight from the buffer: the full path never becomes a string.
            var path = reader.HasValueSequence || reader.ValueSpan.Length > StackPathLength
                ? reader.GetString().AsSpan()
                : buffer[..reader.CopyString(buffer)];
            reader.Read();
            result.Set(path, values.Read(ref reader, typeof(KVValue), options)!);
        }

        return result;
    }

    public override void Write(Utf8JsonWriter writer, KVDictionary value, JsonSerializerOptions options) =>
        value.WriteTo(writer, (JsonConverter<KVValue>)options.GetConverter(typeof(KVValue)), options);
}
