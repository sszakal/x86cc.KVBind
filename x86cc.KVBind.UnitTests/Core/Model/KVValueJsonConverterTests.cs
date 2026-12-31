using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

public class KVValueJsonConverterTests
{
    [Flags]
    public enum Access
    {
        None = 0,
        Read = 1,
        Write = 2,
    }

    public enum Color
    {
        Red,
        Green,
    }

    [Fact]
    public void AnUnknownValueType_FailsEveryTime_AndIsNotCached()
    {
        var typeName = $"Nowhere.Type{Guid.NewGuid():N}, Nowhere.Assembly";
        var json = $$"""{"t":"{{typeName}}","v":1}""";

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var act = () => JsonSerializer.Deserialize<KVValue>(json);
            act.Should().Throw<JsonException>().WithMessage($"*'{typeName}'*");
        }

        KVValueJsonConverter.IsCached(typeName).Should().BeFalse("a type that loads later must still resolve then");
    }

    [Fact]
    public void AResolvedValueType_IsCached()
    {
        var json = JsonSerializer.Serialize<KVValue>(new KVValue<Color>(Color.Red));

        JsonSerializer.Deserialize<KVValue>(json)!.Value.Should().Be(Color.Red);

        using var document = JsonDocument.Parse(json);
        KVValueJsonConverter.IsCached(document.RootElement.GetProperty("t").GetString()!).Should().BeTrue();
    }

    [Fact]
    public void EnumsWrittenAsNames_ByAHostThatSerializesEnumsAsStrings_ReadBack()
    {
        // e.g. Marten with EnumStorage.AsString: the converter writes with the host's options.
        var hostOptions = new JsonSerializerOptions { Converters = { new KVValueJsonConverter(), new JsonStringEnumConverter() } };

        var json = JsonSerializer.Serialize<KVValue>(new KVValue<Color>(Color.Green), hostOptions);
        var flags = JsonSerializer.Serialize<KVValue>(new KVValue<Access>(Access.Read | Access.Write), hostOptions);

        json.Should().Contain("\"Green\"");
        JsonSerializer.Deserialize<KVValue>(json, hostOptions)!.Value.Should().Be(Color.Green);
        JsonSerializer.Deserialize<KVValue>(flags, hostOptions)!.Value.Should().Be(Access.Read | Access.Write);
    }

    [Fact]
    public void EnumsWrittenAsNumbers_StillReadBack()
    {
        var hostOptions = new JsonSerializerOptions { Converters = { new KVValueJsonConverter() } };

        var json = JsonSerializer.Serialize<KVValue>(new KVValue<Color>(Color.Green), hostOptions);

        JsonSerializer.Deserialize<KVValue>(json, hostOptions)!.Value.Should().Be(Color.Green);
    }

    [Theory]
    [InlineData("""{"t":"i","v":42}""")]
    [InlineData("""{"v":42,"t":"i"}""")]
    [InlineData("""{"t":"System.Int32, System.Private.CoreLib","v":42}""")]
    [InlineData("""{"t":"System.Int32\u002C System.Private.CoreLib","v":42}""")]
    [InlineData("""{"x":{"a":[1]},"t":"i","v":42}""")]
    [InlineData("""{"t":"i","x":{"a":[1]},"v":42}""")]
    [InlineData("""{"v":42,"x":{"a":[1]},"t":"i"}""")]
    [InlineData("""{"t":"i","v":42,"x":{"a":[1]}}""")]
    public void AnyPropertyOrder_ReadsTheSameValue_AndLeavesTheReaderAfterIt(string json)
    {
        // Two in a row: a reader left in the wrong place breaks the second value.
        var values = JsonSerializer.Deserialize<KVValue[]>($"[{json},{json}]")!;

        values.Should().HaveCount(2).And.AllSatisfy(value => value.Should().BeOfType<KVValue<int>>().Which.TypedValue.Should().Be(42));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADocumentStreamedInSmallPieces_ReadsInAnyOrder(bool typeFirst)
    {
        // A store streams documents, so values arrive split over several buffers.
        var array = """["alpha","beta","gamma"]""";
        var item = typeFirst ? $$"""{"t":"s[]","v":{{array}}}""" : $$"""{"v":{{array}},"t":"s[]"}""";
        var json = $"{{{string.Join(',', Enumerable.Range(0, 200).Select(i => $"\"Items/i{i}/Tags\":{item}"))}}}";
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));

        var data = await JsonSerializer.DeserializeAsync<KVDictionary>(stream, new JsonSerializerOptions { DefaultBufferSize = 16 });

        data.Should().HaveCount(200);
        data.Values.Should().AllSatisfy(value => value.Should().BeOfType<KVValue<string[]>>().Which.TypedValue.Should().Equal("alpha", "beta", "gamma"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"v":42}""")]
    [InlineData("""{"t":null,"v":42}""")]
    [InlineData("""{"t":"","v":42}""")]
    [InlineData("""{"$tombstone":false}""")]
    [InlineData("42")]
    public void AValueWithoutItsType_IsRejected(string json)
    {
        var act = () => JsonSerializer.Deserialize<KVValue>(json);
        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void Tombstones_ReadBackBetweenOtherValues()
    {
        KVDictionary data = new() { ["a"] = "x", ["b"] = KVValue.Tombstone, ["d"] = KVValue.Replaced, ["c"] = new KVValue<int>(1) };

        var read = JsonSerializer.Deserialize<KVDictionary>(JsonSerializer.Serialize(data))!;

        read["a"].Value.Should().Be("x");
        read["b"].Should().BeSameAs(KVValue.Tombstone);
        read["d"].Should().BeSameAs(KVValue.Replaced);
        read["c"].Value.Should().Be(1);
    }

    [Theory]
    [InlineData("""{"t":"s","v":null}""", null)]
    [InlineData("""{"t":"s"}""", null)]
    [InlineData("""{"v":null,"t":"s"}""", null)]
    [InlineData("""{"t":"i","v":null}""", 0)]
    [InlineData("""{"v":null,"t":"i"}""", 0)]
    public void AMissingOrNullValue_ReadsAsTheTypesDefault(string json, object? expected) =>
        JsonSerializer.Deserialize<KVValue>(json)!.Value.Should().Be(expected);

    [Fact]
    public void EveryKindOfValue_RoundTripsWithItsType()
    {
        KVValue[] values =
        [
            "text \"quoted\" é",
            new KVValue<bool>(true),
            new KVValue<decimal>(12.50m),
            new KVValue<DateOnly>(new DateOnly(2026, 12, 27)),
            new KVValue<Color>(Color.Green),
            new KVValue<string[]>(["a", "b"]),
            new KVValue<List<int>>([1, 2]),
            new KVValue<int?>(null),
        ];

        var read = JsonSerializer.Deserialize<KVValue[]>(JsonSerializer.Serialize(values))!;

        read.Select(value => value.GetType()).Should().Equal(values.Select(value => value.GetType()));
        read.Should().Equal(values);
    }

    [Theory]
    [InlineData("""{"t":"i","v":42}""")]
    [InlineData("""{"v":42,"t":"i"}""")]
    public void ReadingAStoredValue_AllocatesLittleMoreThanTheValue(string stored)
    {
        var json = System.Text.Encoding.UTF8.GetBytes(stored);
        for (var warmUp = 0; warmUp < 100; warmUp++)
        {
            JsonSerializer.Deserialize<KVValue>(json);
        }

        const int Reads = 1000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Reads; i++)
        {
            JsonSerializer.Deserialize<KVValue>(json);
        }

        // The value and its box take about 60 bytes; parsing a JsonDocument per value took several hundred.
        ((GC.GetAllocatedBytesForCurrentThread() - before) / Reads).Should().BeLessThan(150);
    }
}
