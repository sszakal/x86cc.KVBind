using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;
using x86cc.KVBind.Sample.Api.Diagnostics;

namespace x86cc.KVBind.Sample.Api.Aggregates;

/// <summary>
/// An aggregate's data in a response. It is written (<see cref="AggregateDataProjector"/>) while the response
/// is serialized, so the overlay must not change after the response is created. The time it takes joins the
/// request's <c>project</c> stage when <paramref name="timings"/> is given.
/// </summary>
[JsonConverter(typeof(Converter))]
public sealed class AggregateData(KVOverlay overlay, KVNodeDefinition definition, RequestTimings? timings = null)
{
    public void WriteTo(Utf8JsonWriter writer)
    {
        using var stage = timings?.Measure("project");
        AggregateDataProjector.Write(writer, overlay, definition);
    }

    /// <summary>The same JSON as a tree, for code that inspects it (tests); a response never builds it.</summary>
    public JsonObject ToJsonObject() => JsonSerializer.SerializeToNode(this)!.AsObject();

    private sealed class Converter : JsonConverter<AggregateData>
    {
        public override AggregateData Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("Aggregate data is only written.");

        public override void Write(Utf8JsonWriter writer, AggregateData value, JsonSerializerOptions options) => value.WriteTo(writer);
    }
}
