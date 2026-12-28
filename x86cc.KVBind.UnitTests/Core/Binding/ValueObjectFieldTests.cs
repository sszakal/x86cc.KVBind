using System.Text.Json;
using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Binding;

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
public readonly record struct VoPoint(int X, int Y);

// A field holds simple values and lists of them; a record or tuple only where the definition says so, and nothing
// that can be changed in place.
public class ValueObjectFieldTests
{
    private static readonly KVNodeDefinition Definition = BuildDefinition();

    [Fact]
    public void RecordsAndTuples_SurviveSavingAndLoading()
    {
        var root = Open(new KVSnapshot());
        root.Price = new VoMoney(10.5m, "EUR");
        root.Position = new VoPoint(1, 2);
        root.Range = (5, "days");
        root.Rates = [new VoMoney(1, "USD"), new VoMoney(2, "GBP")];
        root.Route = new VoRoute("north", ["a", "b"]);

        // Saved by an application whose own options say nothing about fields, as Marten's do.
        var stored = new KVSnapshot();
        stored.Apply(root.CreateCommit(DateTimeOffset.UnixEpoch));
        stored = JsonSerializer.Deserialize<KVSnapshot>(JsonSerializer.Serialize(stored))!;

        var loaded = Open(stored);
        loaded.Price.Should().Be(new VoMoney(10.5m, "EUR"));
        loaded.Position.Should().Be(new VoPoint(1, 2));
        loaded.Range.Should().Be((5, "days"));
        loaded.Rates.Should().Equal(new VoMoney(1, "USD"), new VoMoney(2, "GBP"));
        loaded.Route!.Stops.Should().Equal("a", "b");
        stored.Data.All(entry => entry.Value.Equals(root.Model.Overlay.Changes[entry.Key])).Should().BeTrue();
    }

    [Fact]
    public void AssigningAnEqualValue_IsNoEdit_AndAnotherOneIs()
    {
        var root = Open(new KVSnapshot());
        root.Price = new VoMoney(10, "EUR");
        root.Range = (5, "days");
        root.Route = new VoRoute("north", ["a", "b"]);
        var snapshot = new KVSnapshot();
        snapshot.Apply(root.CreateCommit(DateTimeOffset.UnixEpoch));
        root = Open(snapshot);

        root.Price = new VoMoney(10, "EUR");
        root.Range = (5, "days");
        root.Route = new VoRoute("north", ["a", "b"]);
        root.Model.Overlay.HasChanges.Should().BeFalse();

        root.Price = root.Price with { Amount = 11 };
        root.Range = (6, "days");
        InlineSnapshot.Validate(KVText.Of(root.GetAllChanges().Changes), """
            ~ Price
            ~ Range
            """);
    }

    [Fact]
    public void Patches_SetTheWholeValue()
    {
        var root = Open(new KVSnapshot());

        root.Patch(
            KVPatchOperation.Set("/Price", Json("""{ "amount": 7, "currency": "USD" }""")),
            KVPatchOperation.Set("/Range", Json("""{ "item1": 3, "item2": "weeks" }""")));

        root.Price.Should().Be(new VoMoney(7, "USD"));
        root.Range.Should().Be((3, "weeks"));
    }

    // Amount and currency belong together: as two fields, a rebase could combine one side's amount with the other's
    // currency.
    [Fact]
    public void Rebase_AsksOnce_ForTheWholeValue()
    {
        var root = Open(new KVSnapshot());
        root.Price = new VoMoney(100, "EUR");
        var latest = new KVSnapshot();
        latest.Apply(root.CreateCommit(DateTimeOffset.UnixEpoch));
        var mine = Open(latest.Clone());
        mine.Price = mine.Price! with { Amount = 120 };
        var theirs = Open(latest.Clone());
        theirs.Price = theirs.Price! with { Currency = "USD" };
        var commit = theirs.CreateCommit(DateTimeOffset.UnixEpoch);
        latest.Apply(commit);

        mine.Model.Overlay.BeginRebase(latest, [commit]).Should().Be(KVRebaseOutcome.HasUnresolvedConflicts);

        mine.Model.Overlay.Conflicts.Should().ContainSingle().Which.Path.Should().Be("Price");
    }

    [Fact]
    public void Definition_RejectsTypesAFieldCannotHold()
    {
        InlineSnapshot.Validate(new SnapshotText(Error(x => x.Changeable)), """
            Field 'Changeable' cannot hold 'x86cc.KVBind.UnitTests.Core.Binding.VoAddress'. A field holds a simple value (text, number, bool, date, time, Guid, enum), an array or List<T> of them, or a record or tuple declared with AllowValueObject(). Use a field group or a nested node for an object with members of its own.
            """);
        string[] others = [Error(x => x.Map), Error(x => x.Set), Error(x => x.Matrix), Error(x => x.ListOfChangeable)];
        InlineSnapshot.Validate(new SnapshotText(string.Join('\n', others.Select(error => error.Split(". A field")[0]))), """
            Field 'Map' cannot hold 'System.Collections.Generic.Dictionary`2[System.String,System.String]'
            Field 'Set' cannot hold 'System.Collections.Generic.HashSet`1[System.String]'
            Field 'Matrix' cannot hold 'System.Int32[][]'
            Field 'ListOfChangeable' cannot hold 'System.Collections.Generic.List`1[x86cc.KVBind.UnitTests.Core.Binding.VoAddress]'
            """);
        InlineSnapshot.Validate(new SnapshotText(Error(x => x.Price, allow: false)), """
            Field 'Price' holds 'x86cc.KVBind.UnitTests.Core.Binding.VoMoney' as one value: patches, changes and conflicts cover all of it. Declare the field with AllowValueObject() if that is meant, or use a field group.
            """);
        InlineSnapshot.Validate(new SnapshotText(string.Join('\n', Error(x => x.SettableRecord), Error(x => x.RecordWithList), Error(x => x.TupleWithList))), """
            Field 'SettableRecord' cannot hold 'x86cc.KVBind.UnitTests.Core.Binding.VoSettable': 'VoSettable.Count' can be changed in place, which KVBind would not notice. Use init-only properties, and IReadOnlyList<T> for a list.
            Field 'RecordWithList' cannot hold 'x86cc.KVBind.UnitTests.Core.Binding.VoWithList': 'VoWithList.Items' can be changed in place, which KVBind would not notice. Use init-only properties, and IReadOnlyList<T> for a list.
            Field 'TupleWithList' cannot hold 'System.ValueTuple`2[System.String,System.Collections.Generic.List`1[System.Int32]]': 'ValueTuple`2.Item2' can be changed in place, which KVBind would not notice. Use init-only properties, and IReadOnlyList<T> for a list.
            """);
    }

    [Fact]
    public void Definition_SaysThatAFieldHoldsAValueObject()
    {
        Definition.Fields.Single(field => field.SubSegmentPath == "Price").AllowsValueObject.Should().BeTrue();
        Definition.Fields.Single(field => field.SubSegmentPath == "Names").AllowsValueObject.Should().BeFalse();
    }

    private static string Error<TValue>(System.Linq.Expressions.Expression<Func<VoRejected, TValue>> field, bool allow = true)
    {
        try
        {
            new KVBindBuilder<VoRejected>().Field(field, options => _ = allow ? options.AllowValueObject() : options);
            return "accepted";
        }
        catch (InvalidOperationException exception)
        {
            return exception.Message;
        }
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static VoRoot Open(KVSnapshot snapshot) => KVRootNode.Create<VoRoot>(KVOverlay.Create(snapshot, "user"), Definition);

    private static KVNodeDefinition BuildDefinition()
    {
        var builder = new KVBindBuilder<VoRoot>();
        builder.Field(x => x.Names);
        builder.Field(x => x.Price, field => field.AllowValueObject());
        builder.Field(x => x.Position, field => field.AllowValueObject());
        builder.Field(x => x.Range, field => field.AllowValueObject());
        builder.Field(x => x.Rates, field => field.AllowValueObject());
        builder.Field(x => x.Route, field => field.AllowValueObject());
        return builder.Build();
    }
}

public sealed record VoMoney(decimal Amount, string Currency);

public sealed record VoRoute(string Name, IReadOnlyList<string> Stops);

public sealed record VoSettable(string Name)
{
    public int Count { get; set; }
}

public sealed record VoWithList(string Name, List<string> Items);

public sealed class VoAddress
{
    public string? Street { get; set; }
}

public partial class VoRoot : KVRootNode
{
    [KVBind("Names")]
    public partial List<string>? Names { get; set; }

    [KVBind("Price")]
    public partial VoMoney? Price { get; set; }

    [KVBind("Position")]
    public partial VoPoint? Position { get; set; }

    [KVBind("Range")]
    public partial (int Length, string Unit)? Range { get; set; }

    [KVBind("Rates")]
    public partial List<VoMoney>? Rates { get; set; }

    [KVBind("Route")]
    public partial VoRoute? Route { get; set; }
}

public partial class VoRejected : KVRootNode
{
    [KVBind("Changeable")]
    public partial VoAddress? Changeable { get; set; }

    [KVBind("Map")]
    public partial Dictionary<string, string>? Map { get; set; }

    [KVBind("Set")]
    public partial HashSet<string>? Set { get; set; }

    [KVBind("Matrix")]
    public partial int[][]? Matrix { get; set; }

    [KVBind("ListOfChangeable")]
    public partial List<VoAddress>? ListOfChangeable { get; set; }

    [KVBind("Price")]
    public partial VoMoney? Price { get; set; }

    [KVBind("SettableRecord")]
    public partial VoSettable? SettableRecord { get; set; }

    [KVBind("RecordWithList")]
    public partial VoWithList? RecordWithList { get; set; }

    [KVBind("TupleWithList")]
    public partial (string Name, List<int> Items)? TupleWithList { get; set; }
}
