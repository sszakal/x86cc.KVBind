using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Binding;

// Code can hold on to an object after it left the graph. Using it must fail: a write would otherwise store data
// for an item that does not exist, or land in another item that took over its id.
public class DetachedNodeTests
{
    private static readonly KVNodeDefinition Definition = BuildDefinition();

    public static TheoryData<string, Action<HeldRoot>> WaysToLoseItemX => new()
    {
        { "RemoveById", root => root.Items.RemoveById("x") },
        { "REMOVE patch", root => root.Patch(KVPatchOperation.Remove("/Items/x")) },
        { "removed, then added again", RemoveAndAddAgain<HeldBox> },
        { "removed, then added again as another type", RemoveAndAddAgain<HeldNote> }
    };

    [Theory]
    [MemberData(nameof(WaysToLoseItemX))]
    public void RemovedItem_RejectsEveryUse_AlsoOfWhatIsInsideIt(string way, Action<HeldRoot> lose)
    {
        var root = Open();
        var box = root.Items.Get<HeldBox>("x")!;
        var size = box.Size;
        var parts = box.Parts;
        var part = parts.GetById("p")!;
        var lid = (HeldLid)box.Lid!;

        lose(root);

        var expected = Changes(root).ToString();
        AssertDetached(
            () => box.Name = "ghost",
            () => _ = box.Name,
            () => box.Cover(new HeldLid()),
            () => box.Reset(),
            () => box.ItemId(),
            () => box.ItemType(),
            () => size.Width = 9,
            () => part.Name = "ghost",
            () => lid.Color = "ghost",
            () => lid.ItemType(),
            () => parts.Create("ghost"),
            () => parts.Create("ghost", typeToken: null),
            () => parts.RemoveById("p"),
            () => parts.MoveById("p", 0),
            () => parts.GetById("p"),
            () => parts.GetActiveItemIds(),
            () => _ = parts.ToList());
        Changes(root).ToString().Should().Be(expected, "nothing may be written after: {0}", way);
    }

    [Fact]
    public void ItemsInsideAReplacedNestedNode_RejectWrites_AndWriteNothing()
    {
        var root = Open();
        var box = root.Items.Get<HeldBox>("x")!;
        var screws = ((HeldLid)box.Lid!).Screws;
        var screw = screws.GetById("s")!;

        box.Cover(null);

        AssertDetached(() => screw.Name = "ghost", () => screws.Create("ghost"));
        InlineSnapshot.Validate(Changes(root), """
            Items/x/Lid/$type: (deleted)
            Items/x/Lid/Color: (deleted)
            Items/x/Lid/Screws/$items: (deleted)
            Items/x/Lid/Screws/s/$type: (deleted)
            Items/x/Lid/Screws/s/Name: (deleted)
            """);
    }

    [Fact]
    public void ClearAndDiscard_KeepTheObjectsOfItemsThatAreStillThere()
    {
        var root = Open();
        var x = root.Items.Get<HeldBox>("x")!;
        var part = x.Parts.GetById("p")!;
        x.Name = "draft";

        root.Clear();
        root.Items.GetById("x").Should().BeSameAs(x);
        x.Name.Should().Be("box");

        root.Discard("Items/y");
        x.Parts.GetById("p").Should().BeSameAs(part);
        part.Name = "edited";

        InlineSnapshot.Validate(Changes(root), """
            Items/x/PartNameChanges: 2
            Items/x/Parts/p/Name: "edited"
            """);
    }

    [Fact]
    public void Clear_DetachesAnItemTheDraftAdded()
    {
        var root = Open();
        var added = root.Items.Create<HeldNote>("n");

        root.Clear();

        AssertDetached(() => added.Name = "ghost");
        root.Model.Overlay.HasChanges.Should().BeFalse();
    }

    [Fact]
    public void Discard_BringsBackARemovedItem_AsANewObject()
    {
        var root = Open();
        var old = root.Items.GetById("x")!;
        root.Items.RemoveById("x");

        root.Discard("Items/x");

        AssertDetached(() => old.Name = "ghost");
        root.Items.GetById("x")!.Name.Should().Be("box");
    }

    [Fact]
    public void Clear_DetachesAnItemThatHasAnotherTypeAgain()
    {
        var root = Open();
        root.Items.RemoveById("x");
        var note = root.Items.Create<HeldNote>("x");

        root.Clear();

        AssertDetached(() => note.Name = "ghost");
        root.Items.GetById("x").Should().BeOfType<HeldBox>();
    }

    [Fact]
    public void Reset_DetachesTheItemsItRemoved_ButNotTheItemItself()
    {
        var root = Open();
        var box = root.Items.Get<HeldBox>("x")!;
        var part = box.Parts.GetById("p")!;

        box.Reset();

        AssertDetached(() => part.Name = "ghost");
        box.Name = "still usable";
        root.Items.GetById("x")!.Name.Should().Be("still usable");
    }

    // "Quantity 0 removes the line": the item is cut off while its own change is still on its way up.
    [Fact]
    public void ReactionThatRemovesTheChangedItem_LetsTheReactionsAboveItRun()
    {
        var root = Open();
        var part = root.Items.Get<HeldBox>("x")!.Parts.GetById("p")!;

        part.Name = "remove me";

        InlineSnapshot.Validate(Changes(root), """
            Items/x/PartNameChanges: 2
            Items/x/Parts/$items: []
            Items/x/Parts/p: (deleted)
            """);
    }

    // Count gets its default while the item is created or reset, and the reaction to it removes the item.
    [Fact]
    public void ReactionThatRemovesAnItemWhileItIsBorn_LeavesNothingOfIt()
    {
        var root = KVRootNode.Create<GraphRoot>(KVOverlay.Create(new KVSnapshot(), "user"), GraphRoot.Reacting);
        root.Items.Create<GraphB>("kept");
        root.Title = "removes 1";

        var created = root.Items.Create<GraphB>("created");
        var patch = root.Patch(KVPatchOperation.Add("/Items", new KVAddPatchPayload("patched", "B")));
        root.Items.GetById("kept")!.Name = "still here";
        InlineSnapshot.Validate(GraphShown(root), """
            Items/$items: kept
            Items/kept/$type: B
            Items/kept/Count: 1
            Items/kept/Name: still here
            Title: removes 1
            """);

        root.Items.GetById("kept")!.Reset();

        created.Invoking(item => item.Name = "ghost").Should().Throw<InvalidOperationException>().WithMessage("*has been detached*");
        InlineSnapshot.Validate(KVText.Of(patch.Changes), "(nothing)");
        InlineSnapshot.Validate(GraphShown(root), "Title: removes 1");
    }

    private static SnapshotText GraphShown(GraphRoot root) =>
        new(string.Join('\n', GraphView.Shown(root).Select(entry => $"{entry.Key}: {entry.Value}")));

    private static void RemoveAndAddAgain<TItem>(HeldRoot root)
        where TItem : HeldItem, new()
    {
        root.Items.RemoveById("x");
        root.Items.Create<TItem>("x");
    }

    private static void AssertDetached(params Action[] uses)
    {
        for (var i = 0; i < uses.Length; i++)
            uses[i].Should().Throw<InvalidOperationException>("use {0} is of an object that is gone", i).WithMessage("*has been detached*");
    }

    private static SnapshotText Changes(HeldRoot root) => KVText.Of(root.Model.Overlay.Changes);

    private static HeldRoot Open()
    {
        var root = KVRootNode.Create<HeldRoot>(KVOverlay.Create(new KVSnapshot(), "user"), Definition);
        var box = root.Items.Create<HeldBox>("x");
        box.Name = "box";
        box.Size.Width = 1;
        box.Parts.Create("p").Name = "part";
        var lid = new HeldLid();
        box.Cover(lid);
        lid.Color = "red";
        lid.Screws.Create("s").Name = "screw";
        root.Items.Create<HeldNote>("y").Name = "note";

        var snapshot = new KVSnapshot();
        snapshot.Apply(root.CreateCommit(DateTimeOffset.UnixEpoch));
        return KVRootNode.Create<HeldRoot>(KVOverlay.Create(snapshot, "user"), Definition);
    }

    private static KVNodeDefinition BuildDefinition()
    {
        var builder = new KVBindBuilder<HeldRoot>();
        builder.Collection(x => x.Items, items =>
        {
            items.Item<HeldNote>("NOTE", note => note.Field(x => x.Name));
            items.Item<HeldBox>("BOX", box =>
            {
                box.Field(x => x.Name);
                box.Field(x => x.PartNameChanges);
                box.FieldGroup(x => x.Size, size => size.Field(x => x.Width));
                box.Collection(x => x.Parts, parts => parts.Item<HeldPart>(part =>
                {
                    part.Field(x => x.Name);
                    part.OnChange(path => path.Field(x => x.Name), x => x.RemoveWhenAsked);
                }));
                box.OnChange(path => path.Collection(x => x.Parts).Field(x => x.Name), x => x.CountPartName);
                box.NestedNode(x => x.Lid, lid => lid.Bind<HeldLid>("LID", options =>
                {
                    options.Field(x => x.Color);
                    options.Collection(x => x.Screws, screws => screws.Item<HeldPart>(screw => screw.Field(x => x.Name)));
                }));
            });
        });
        return builder.Build();
    }
}

public partial class HeldRoot : KVRootNode
{
    [KVBind("Items")]
    public KVCollectionNode<HeldItem> Items { get; } = new();
}

public partial class HeldItem : KVCollectionItemNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }
}

public partial class HeldNote : HeldItem;

public partial class HeldBox : HeldItem
{
    [KVBind("PartNameChanges")]
    public partial int? PartNameChanges { get; set; }

    [KVBind("Size")]
    public HeldSize Size { get; } = new();

    [KVBind("Parts")]
    public KVCollectionNode<HeldPart> Parts { get; } = new();

    [KVBind("Lid")]
    public partial HeldCover? Lid { get; private set; }

    public void CountPartName(KVChangeContext<HeldBox> change)
    {
        if (change.Kind == KVChangeKind.Value) this.PartNameChanges = (this.PartNameChanges ?? 0) + 1;
    }

    public void Cover(HeldCover? lid) => this.Lid = lid;
}

public partial class HeldSize : KVFieldGroupNode
{
    [KVBind("Width")]
    public partial int? Width { get; set; }
}

public partial class HeldPart : KVCollectionItemNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }

    public void RemoveWhenAsked(KVChangeContext<HeldPart> change)
    {
        if (this.Name == "remove me") ((KVCollectionNodeBase)this.Parent!).RemoveById(this.ItemId()!);
    }
}

public abstract class HeldCover : KVNestedNode;

public partial class HeldLid : HeldCover
{
    [KVBind("Color")]
    public partial string? Color { get; set; }

    [KVBind("Screws")]
    public KVCollectionNode<HeldPart> Screws { get; } = new();
}
