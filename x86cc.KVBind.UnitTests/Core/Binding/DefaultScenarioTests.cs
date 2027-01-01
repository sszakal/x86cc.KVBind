using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

// When defaults are applied, and when they are not.
public class DefaultScenarioTests
{
    [Fact]
    public void NewAggregate_HasItsDefaults_ExceptWhereAPredefinedItemTakesThemBack()
    {
        var root = BornRoot.New(new KVSnapshot());

        InlineSnapshot.Validate(Shown(root), """
            Items/$items: ["plain","bare"]
            Items/bare/$type: "ITEM"
            Items/bare/Quantity: 1
            Items/bare/Subs/$items: []
            Items/plain/$type: "ITEM"
            Items/plain/Name: "unnamed"
            Items/plain/Part/$type: "PART"
            Items/plain/Part/Grade: "A"
            Items/plain/Quantity: 1
            Items/plain/Subs/$items: ["s1"]
            Items/plain/Subs/s1/$type: "SUB"
            Items/plain/Subs/s1/Count: 7
            Settings/Theme: "dark"
            Title: "Untitled"
            """);
    }

    [Fact]
    public void CollectionDefault_CanTakeBackTheDefaultsOfTheItemsItCreates()
    {
        var builder = new KVBindBuilder<BornRoot>();
        builder.Collection(x => x.Items, items => items
            .Item<BornItem>("ITEM", BornRoot.DefineItem)
            .Default(collection => BornRoot.Strip(collection.Create("made"))));

        var root = KVRootNode.CreateNew<BornRoot>(KVOverlay.Create(new KVSnapshot(), "author"), builder.Build());

        InlineSnapshot.Validate(Shown(root), """
            Items/$items: ["made"]
            Items/made/$type: "ITEM"
            Items/made/Quantity: 1
            Items/made/Subs/$items: []
            """);
    }

    [Fact]
    public void ADefaultTheUserCleared_StaysCleared()
    {
        var snapshot = new KVSnapshot();
        var root = BornRoot.New(snapshot);
        root.Patch(KVPatchOperation.Unset("/Title"), KVPatchOperation.Set("/Settings/Theme", null), KVPatchOperation.Drop("/Items/plain/Part"));
        Commit(root, snapshot);

        var opened = BornRoot.Open(KVOverlay.Create(DraftScenarios.Stored(snapshot), "reader"));
        opened.Items.Create("other");
        opened.Items.GetById("plain")!.Note = "edited";

        (opened.Title, opened.Settings.Theme, opened.Items.GetById("plain")!.Part).Should().Be((null, null, null));
    }

    [Fact]
    public void AnItemRemovedAndAddedAgain_HasDefaults_AndNothingOfTheOldOne()
    {
        var snapshot = Edited("a");
        var root = BornRoot.Open(KVOverlay.Create(snapshot, "author"));

        root.Patch(KVPatchOperation.Remove("/Items/a"), KVPatchOperation.Add("/Items", new KVAddPatchPayload("a")));
        Commit(root, snapshot);

        InlineSnapshot.Validate(Under(snapshot, "Items/a"), """
            Items/a/$type: "ITEM"
            Items/a/Name: "unnamed"
            Items/a/Part/$type: "PART"
            Items/a/Part/Grade: "A"
            Items/a/Quantity: 1
            Items/a/Subs/$items: ["s1"]
            Items/a/Subs/s1/$type: "SUB"
            Items/a/Subs/s1/Count: 7
            """);
    }

    // The configuration belongs to the birth of the collection; a reset makes the item like any other new one.
    [Fact]
    public void AResetPredefinedItem_HasTheDefaultsOfItsType()
    {
        var snapshot = new KVSnapshot();
        Commit(BornRoot.New(snapshot), snapshot);
        var root = BornRoot.Open(KVOverlay.Create(snapshot, "author"));

        root.Patch(KVPatchOperation.Reset("/Items/bare"));
        Commit(root, snapshot);

        InlineSnapshot.Validate(Under(snapshot, "Items/bare"), """
            Items/bare/$type: "ITEM"
            Items/bare/Name: "unnamed"
            Items/bare/Part/$type: "PART"
            Items/bare/Part/Grade: "A"
            Items/bare/Quantity: 1
            Items/bare/Subs/$items: ["s1"]
            Items/bare/Subs/s1/$type: "SUB"
            Items/bare/Subs/s1/Count: 7
            """);
    }

    [Fact]
    public void ANestedTypeChangedAndChangedBack_HasItsDefaultsAgain()
    {
        var root = BornRoot.Open(KVOverlay.Create(Edited("a"), "author"));

        root.Patch(KVPatchOperation.Init("/Items/a/Part", "OTHER"));
        root.Items.GetById("a")!.Part!.Grade.Should().Be("B");
        root.Patch(KVPatchOperation.Init("/Items/a/Part", "PART"));

        root.Items.GetById("a")!.Part!.Grade.Should().Be("A");
    }

    // Discard goes back to the last commit, and there is none yet. Reset goes back to the defaults.
    [Fact]
    public void Discard_BeforeTheFirstCommit_TakesTheDefaultsAwayToo()
    {
        var root = BornRoot.New(new KVSnapshot());
        root.Title = "typed";
        root.Settings.Theme = "typed";

        root.Patch(KVPatchOperation.Discard("/Title"), KVPatchOperation.Reset("/Settings"));
        root.Title.Should().BeNull();
        root.Settings.Theme.Should().Be("dark");

        root.Patch(KVPatchOperation.Discard("/"));
        DraftScenarios.View(root.Model.Overlay).Should().BeEmpty();
    }

    [Fact]
    public void ADefaultDeclaredLater_IsForNewObjects_AndExistingOnesNeedAMigration()
    {
        var before = new KVSnapshot { LastCommitId = Guid.NewGuid() };
        before.Data["Items/$items"] = KVValue.FromObject(new[] { "old" });
        before.Data["Items/old/$type"] = "ITEM";
        var migrated = before.Clone();

        var root = BornRoot.Open(KVOverlay.Create(before, "author"));
        root.Items.Create("new");
        MigrateNow.Snapshot(migrated, [KVMigration.Define("quantity", steps => steps.Backfill(KVTarget.Root.Seg("Items").AnyItem().Seg("Quantity"), _ => 1))]);

        (root.Title, root.Items.GetById("old")!.Quantity, root.Items.GetById("new")!.Quantity).Should().Be((null, null, 1));
        BornRoot.Open(KVOverlay.Create(migrated, "reader")).Items.GetById("old")!.Quantity.Should().Be(1);
    }

    [Fact]
    public void ADefaultThatBreaksTheFieldsOwnRules_IsRejectedWhenTheModelIsBuilt()
    {
        Rejects(x => x.Quantity, f => f.Max(5).Default(9), "Field 'Quantity' declares a default that breaks its own rules: *5*");
        Rejects(x => x.Quantity, f => f.Default(9).Max(5), "Field 'Quantity' declares a default*");
        Rejects(x => x.Name, f => f.MinLength(3).Default("ab"), "Field 'Name' declares a default*");
        Rejects(x => x.Name, f => f.Pattern("[a-z]+").Default("A1"), "Field 'Name' declares a default*");
        Rejects(x => x.Name, f => f.AllowedValues(new List<string?> { "red", "blue" }).Default("green"), "Field 'Name' declares a default that is not one of its allowed values.");
    }

    [Fact]
    public void ADefaultWithinTheFieldsRules_IsAccepted()
    {
        var builder = new KVBindBuilder<BornItem>();
        builder.Field(x => x.Quantity, f => f.Range(1, 5).Default(5));
        builder.Field(x => x.Name, f => f.AllowedValues(new List<string?> { "red", "blue" }).Default("blue"));
        builder.Field(x => x.Note, f => f.Required().MinLength(3).Default(null));

        builder.Build().Fields.Should().OnlyContain(field => field.HasDefault);
    }

    private static void Rejects<TValue>(System.Linq.Expressions.Expression<Func<BornItem, TValue>> field, Action<KVFieldOptionsBuilder<TValue>> options, string message)
    {
        var act = () => new KVBindBuilder<BornItem>().Field(field, options);
        act.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    // An aggregate with an item in which nothing is as the defaults made it.
    private static KVSnapshot Edited(string itemId)
    {
        var snapshot = new KVSnapshot();
        var root = BornRoot.New(snapshot);
        var item = root.Items.Create(itemId);
        (item.Name, item.Quantity, item.Note, item.Part!.Grade) = ("edited", 9, "edited", "Z");
        item.Subs.RemoveById("s1");
        item.Subs.Create("s2");
        Commit(root, snapshot);
        return snapshot;
    }

    private static void Commit(BornRoot root, KVSnapshot snapshot) => snapshot.Apply(root.Model.Overlay.ToCommit(DateTimeOffset.UnixEpoch));

    private static SnapshotText Shown(KVRootNode root) => Text(DraftScenarios.View(root.Model.Overlay));

    private static SnapshotText Under(KVSnapshot snapshot, string path) =>
        Text(DraftScenarios.View(snapshot).Where(entry => KVPath.IsSameOrDescendant(entry.Key, path)));

    private static SnapshotText Text(IEnumerable<KeyValuePair<string, KVValue>> entries) =>
        KVText.Of(new KVDictionary(entries.Where(entry => entry.Value.Value is not null)));
}
