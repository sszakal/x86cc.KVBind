using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Sample.Api.Aggregates;

/// <summary>
/// Writes an aggregate's data as JSON by walking its definition, so any model can be sent to a client
/// without per-model DTOs. Fields become properties, field groups objects, collections arrays of items
/// (each with <c>$id</c> and <c>$type</c>), and nested nodes an object with <c>$type</c> (or null).
/// It reads the overlay directly rather than the typed properties, so values a typed getter would reject
/// (an unknown allowed-value token kept for validation) still show. Values go straight to the writer: for
/// thousands of fields, a tree of JSON nodes built first would cost far more than the data itself.
/// </summary>
public static class AggregateDataProjector
{
    public const string IdKey = "$id";
    public const string TypeKey = "$type";
    private const string ItemsKey = "$items";

    private static readonly JsonSerializerOptions ValueJsonOptions = CreateValueJsonOptions();

    public static void Write(Utf8JsonWriter writer, KVOverlay overlay, KVNodeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(definition);
        WriteNode(writer, overlay, definition, new PathBuffer(), itemId: null, typeToken: null);
    }

    /// <summary>The value a path holds, as the client sees it: a scalar, or null when unset.</summary>
    public static JsonNode? ToJson(object? value) =>
        value is null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), ValueJsonOptions);

    private static void WriteNode(Utf8JsonWriter writer, KVOverlay overlay, KVNodeDefinition definition, PathBuffer path, string? itemId, string? typeToken)
    {
        writer.WriteStartObject();
        if (itemId is not null)
        {
            writer.WriteString(IdKey, itemId);
        }

        if (typeToken is not null)
        {
            writer.WriteString(TypeKey, typeToken);
        }

        foreach (var field in definition.Fields)
        {
            writer.WritePropertyName(field.SubSegmentPath);
            WriteValue(writer, Read(overlay, path, field.SubSegmentPath));
        }

        foreach (var group in definition.Nodes)
        {
            writer.WritePropertyName(group.SubSegmentPath);
            var parent = path.Push(group.SubSegmentPath);
            WriteNode(writer, overlay, group, path, itemId: null, typeToken: null);
            path.PopTo(parent);
        }

        foreach (var collection in definition.Collections)
        {
            writer.WritePropertyName(collection.SubSegmentPath);
            var parent = path.Push(collection.SubSegmentPath);
            WriteItems(writer, overlay, collection, path);
            path.PopTo(parent);
        }

        foreach (var nested in definition.NestedNodes)
        {
            writer.WritePropertyName(nested.SubSegmentPath);
            var parent = path.Push(nested.SubSegmentPath);
            if (ReadType(overlay, path) is { } token && nested.TypeDefinitionsByToken.TryGetValue(token, out var typeDefinition))
            {
                WriteNode(writer, overlay, typeDefinition.NodeDefinition, path, itemId: null, token);
            }
            else
            {
                writer.WriteNullValue();
            }

            path.PopTo(parent);
        }

        writer.WriteEndObject();
    }

    private static void WriteItems(Utf8JsonWriter writer, KVOverlay overlay, KVCollectionDefinition collection, PathBuffer path)
    {
        writer.WriteStartArray();
        foreach (var itemId in Read(overlay, path, ItemsKey) as string[] ?? [])
        {
            var parent = path.Push(itemId);
            var token = ReadType(overlay, path)
                        ?? (collection.ItemDefinitionsByToken.Count == 1 ? collection.ItemDefinitionsByToken.Keys.First() : null);
            if (token is not null && collection.ItemDefinitionsByToken.TryGetValue(token, out var itemDefinition))
            {
                WriteNode(writer, overlay, itemDefinition.NodeDefinition, path, itemId, token);
            }

            path.PopTo(parent);
        }

        writer.WriteEndArray();
    }

    // The common value types are written directly; the rest (enums, dates, lists) through the serializer.
    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case int number:
                writer.WriteNumberValue(number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            default:
                JsonSerializer.Serialize(writer, value, value.GetType(), ValueJsonOptions);
                break;
        }
    }

    private static object? Read(KVOverlay overlay, PathBuffer path, string segment)
    {
        var parent = path.Push(segment);
        var found = overlay.TryGet(path.Span, out var value);
        path.PopTo(parent);
        return found ? value?.Value : null;
    }

    private static string? ReadType(KVOverlay overlay, PathBuffer path) =>
        Read(overlay, path, TypeKey) is string { Length: > 0 } token ? token : null;

    private static JsonSerializerOptions CreateValueJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    // The path of the node being written, extended and cut back in place, so no path string is created.
    private sealed class PathBuffer
    {
        private char[] chars = new char[64];
        private int length;

        public ReadOnlySpan<char> Span => this.chars.AsSpan(0, this.length);

        /// <summary>Appends a segment and returns the length to give <see cref="PopTo"/>.</summary>
        public int Push(string segment)
        {
            var parent = this.length;
            var needed = parent + 1 + segment.Length;
            if (needed > this.chars.Length)
            {
                Array.Resize(ref this.chars, Math.Max(needed, this.chars.Length * 2));
            }

            if (parent > 0)
            {
                this.chars[this.length++] = '/';
            }

            segment.CopyTo(this.chars.AsSpan(this.length));
            this.length += segment.Length;
            return parent;
        }

        public void PopTo(int parent) => this.length = parent;
    }
}
