using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

// The registry is process-wide, so every test registers types and codes of its own.
public class KVValueTypesTests
{
    private static readonly JsonSerializerOptions EnumNames = new() { Converters = { new JsonStringEnumConverter() } };

    public enum Plain
    {
        A,
        B,
    }

    public enum Coded
    {
        A,
        B,
    }

    public enum ReadOnlyFirst
    {
        A,
        B,
    }

    public enum Renamed
    {
        A,
        B,
    }

    public enum Repeated
    {
        A,
        B,
    }

    public enum Taken
    {
        A,
        B,
    }

    public enum Rejected
    {
        A,
        B,
    }

    // Documents hold only these codes. A failure here means stored data would change its meaning: add new
    // codes, but never change or remove one.
    [Theory]
    [InlineData("s", typeof(string))]
    [InlineData("b", typeof(bool))]
    [InlineData("i", typeof(int))]
    [InlineData("l", typeof(long))]
    [InlineData("d", typeof(decimal))]
    [InlineData("byte", typeof(byte))]
    [InlineData("short", typeof(short))]
    [InlineData("float", typeof(float))]
    [InlineData("double", typeof(double))]
    [InlineData("char", typeof(char))]
    [InlineData("guid", typeof(Guid))]
    [InlineData("date", typeof(DateOnly))]
    [InlineData("time", typeof(TimeOnly))]
    [InlineData("datetime", typeof(DateTime))]
    [InlineData("datetimeoffset", typeof(DateTimeOffset))]
    [InlineData("timespan", typeof(TimeSpan))]
    [InlineData("json", typeof(JsonElement))]
    [InlineData("o", typeof(object))]
    [InlineData("s[]", typeof(string[]))]
    [InlineData("list:s", typeof(List<string>))]
    [InlineData("i?", typeof(int?))]
    [InlineData("i[]", typeof(int[]))]
    [InlineData("list:i", typeof(List<int>))]
    public void BuiltInCodes_ArePermanent(string code, Type type)
    {
        KVValueTypes.CodeToWrite(type).Should().Be(code);
        KVValueTypes.Find(code).Should().Be(type);
    }

    [Fact]
    public void Values_AreWrittenWithTheirCode() =>
        JsonSerializer.Serialize(new KVValue[] { "text", new KVValue<string>(null), new KVValue<decimal>(12.50m), new KVValue<int?>(7), KVValue.Tombstone })
            .Should().Be("""[{"t":"s","v":"text"},{"t":"s","v":null},{"t":"d","v":12.50},{"t":"i?","v":7},{"$tombstone":true}]""");

    [Fact]
    public void ATypeWithoutACode_IsWrittenWithItsFullName()
    {
        var json = JsonSerializer.Serialize<KVValue>(new KVValue<Plain>(Plain.B), EnumNames);

        json.Should().Contain("KVValueTypesTests").And.Contain("x86cc.KVBind.UnitTests").And.EndWith("""
            ","v":"B"}
            """.Trim());
        JsonSerializer.Deserialize<KVValue>(json)!.Value.Should().Be(Plain.B);
    }

    [Fact]
    public void ARegisteredType_IsWrittenWithItsCode_AndItsFullNameStillReads()
    {
        var before = JsonSerializer.Serialize<KVValue>(new KVValue<Coded>(Coded.B), EnumNames);

        KVValueTypes.Register<Coded>("test.coded");

        JsonSerializer.Serialize<KVValue>(new KVValue<Coded>(Coded.B), EnumNames).Should().Be("""{"t":"test.coded","v":"B"}""");
        JsonSerializer.Serialize<KVValue>(new KVValue<Coded[]>([Coded.A]), EnumNames).Should().Be("""{"t":"test.coded[]","v":["A"]}""");
        JsonSerializer.Deserialize<KVValue>("""{"t":"list:test.coded","v":["A","B"]}""").Should().BeOfType<KVValue<List<Coded>>>();
        JsonSerializer.Deserialize<KVValue>("""{"t":"test.coded?","v":null}""").Should().BeOfType<KVValue<Coded?>>();
        before.Should().Contain("KVValueTypesTests");
        JsonSerializer.Deserialize<KVValue>(before)!.Value.Should().Be(Coded.B);
    }

    [Fact]
    public void ATypeRegisteredForReading_KeepsItsFullName_UntilWritingIsTurnedOn()
    {
        KVValueTypes.Register<ReadOnlyFirst>("test.read-first", write: false);

        JsonSerializer.Serialize<KVValue>(new KVValue<ReadOnlyFirst>(ReadOnlyFirst.B), EnumNames).Should().Contain("KVValueTypesTests");
        JsonSerializer.Deserialize<KVValue>("""{"t":"test.read-first","v":"B"}""")!.Value.Should().Be(ReadOnlyFirst.B);

        KVValueTypes.Register<ReadOnlyFirst>("test.read-first");

        JsonSerializer.Serialize<KVValue>(new KVValue<ReadOnlyFirst>(ReadOnlyFirst.B), EnumNames).Should().Be("""{"t":"test.read-first","v":"B"}""");
    }

    [Theory]
    [InlineData("""{"t":"Old.Place.Status, Old.Assembly","v":"B"}""", typeof(KVValue<Renamed>))]
    [InlineData("""{"t":"Old.Place.Status[], Old.Assembly","v":["B"]}""", typeof(KVValue<Renamed[]>))]
    [InlineData("""{"t":"System.Collections.Generic.List`1[[Old.Place.Status, Old.Assembly]], System.Private.CoreLib","v":["B"]}""", typeof(KVValue<List<Renamed>>))]
    [InlineData("""{"t":"System.Nullable`1[[Old.Place.Status, Old.Assembly]], System.Private.CoreLib","v":"B"}""", typeof(KVValue<Renamed?>))]
    public void ValuesStoredUnderAFormerName_StillRead(string json, Type expected)
    {
        KVValueTypes.Register<Renamed>("test.renamed", formerNames: ["Old.Place.Status, Old.Assembly, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null"]);

        JsonSerializer.Deserialize<KVValue>(json).Should().BeOfType(expected);
    }

    // The names built for former types must be the ones .NET, and so the stored documents, use.
    [Fact]
    public void FormerNamesOfArraysAndLists_FollowTheStoredNames()
    {
        foreach (var value in new KVValue[] { new KVValue<Plain[]>([]), new KVValue<List<Plain>>([]), new KVValue<Plain?>(null) })
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(value));
            var stored = document.RootElement.GetProperty("t").GetString()!;
            stored.Should().BeOneOf(
                "x86cc.KVBind.UnitTests.Core.KVValueTypesTests+Plain[], x86cc.KVBind.UnitTests",
                "System.Collections.Generic.List`1[[x86cc.KVBind.UnitTests.Core.KVValueTypesTests+Plain, x86cc.KVBind.UnitTests]], System.Private.CoreLib",
                "System.Nullable`1[[x86cc.KVBind.UnitTests.Core.KVValueTypesTests+Plain, x86cc.KVBind.UnitTests]], System.Private.CoreLib");
        }
    }

    [Fact]
    public void AnUnknownCode_FailsWithTheCode_AndReadsOnceRegistered()
    {
        const string Json = """{"t":"test.late","v":"B"}""";
        var act = () => JsonSerializer.Deserialize<KVValue>(Json);
        act.Should().Throw<JsonException>().WithMessage("*code 'test.late'*KVValueTypes.Register*");

        KVValueTypes.Register<Repeated>("test.late");

        act().Should().BeOfType<KVValue<Repeated>>();
    }

    [Fact]
    public void ACodeOrTypeInUse_CannotBeRegisteredDifferently()
    {
        KVValueTypes.Register<Taken>("test.taken");
        KVValueTypes.Register<Taken>("test.taken"); // the same again, e.g. two hosts in one process

        var reuseCode = () => KVValueTypes.Register<Rejected>("test.taken");
        var reuseBuiltIn = () => KVValueTypes.Register<Rejected>("s");
        var secondCode = () => KVValueTypes.Register<Taken>("test.other");
        var builtInType = () => KVValueTypes.Register<string>("text");

        reuseCode.Should().Throw<InvalidOperationException>().WithMessage("*'test.taken'*");
        reuseBuiltIn.Should().Throw<InvalidOperationException>();
        secondCode.Should().Throw<InvalidOperationException>().WithMessage("*permanent*");
        builtInType.Should().Throw<InvalidOperationException>();
        KVValueTypes.CodeToWrite(typeof(Rejected)).Should().BeNull("a rejected registration leaves nothing behind");
        KVValueTypes.Find("test.other").Should().BeNull();
    }

    [Fact]
    public void InvalidRegistrations_AreRejected()
    {
        FluentAction(() => KVValueTypes.Register<Rejected>("a,b")).Should().Throw<ArgumentException>();
        FluentAction(() => KVValueTypes.Register<Rejected>("a[]")).Should().Throw<ArgumentException>();
        FluentAction(() => KVValueTypes.Register<Rejected>(" ")).Should().Throw<ArgumentException>();
        FluentAction(() => KVValueTypes.Register<Rejected?>("test.nullable")).Should().Throw<InvalidOperationException>();
        FluentAction(() => KVValueTypes.Register<Rejected[]>("test.array")).Should().Throw<InvalidOperationException>();
        FluentAction(() => KVValueTypes.Register<Rejected>("test.former", formerNames: ["No.Assembly"])).Should().Throw<ArgumentException>();
    }

    private static Action FluentAction(Action action) => action;
}
