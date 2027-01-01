using System.Text.Json;
using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;
using x86cc.KVBind.UnitTests.Core.Binding;

namespace x86cc.KVBind.UnitTests.Core.Drafts;

// An object that was reset, got another type, or was removed and added again is stored as one marker plus what it
// holds now; a dropped one as one deletion. What the commit held in it is never listed field by field.
public sealed class ReplacedObjectTests
{
    [Fact]
    public void AnotherType_IsOneMarkerAndTheNewContents()
    {
        var root = Open(Committed());

        root.Items.Get<GraphA>("x")!.SetDetail(new GraphLeaf { });
        ((GraphLeaf)root.Items.Get<GraphA>("x")!.Detail!).Text = "leaf";

        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            Items/x/Detail: (replaced)
            Items/x/Detail/$type: "LEAF"
            Items/x/Detail/Text: "leaf"
            """);
    }

    [Fact]
    public void AResetItem_IsOneMarkerAndItsType()
    {
        var root = Open(Committed());

        root.Items.GetById("x")!.Reset();

        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            Items/x: (replaced)
            Items/x/$type: "A"
            """);
    }

    [Fact]
    public void AnItemRemovedAndAddedAgain_IsOneMarkerAndTheNewContents()
    {
        var root = Open(Committed());

        root.Items.RemoveById("x");
        root.Items.Create<GraphB>("x").Name = "again";

        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            Items/$items: ["x"]
            Items/x: (replaced)
            Items/x/$type: "B"
            Items/x/Name: "again"
            """);
    }

    [Fact]
    public void ADroppedNode_IsOneDeletion_AlsoWhenItIsFilledAgain()
    {
        var root = Open(Committed());
        var x = root.Items.Get<GraphA>("x")!;

        x.SetDetail(null);
        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), "Items/x/Detail: (deleted)");

        x.SetDetail(new GraphBox());
        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            Items/x/Detail: (replaced)
            Items/x/Detail/$type: "BOX"
            """);
        ((GraphBox)x.Detail!).Things.Should().BeEmpty("the things it held were in the box that was dropped");
    }

    [Fact]
    public void DeletingInAReplacedObject_AddsNothing()
    {
        var root = Open(Committed());
        var x = root.Items.Get<GraphA>("x")!;
        x.Reset();
        x.Name = "new";

        x.Name = null;
        root.Patch(KVPatchOperation.Unset("/Items/x/Name"));

        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            Items/x: (replaced)
            Items/x/$type: "A"
            """);
    }

    [Fact]
    public void TheMarker_IsStoredAndAppliedWithTheCommit()
    {
        var committed = Committed();
        var root = Open(committed);
        root.Items.GetById("x")!.Reset();
        root.Items.GetById("x")!.Name = "new";

        var json = JsonSerializer.Serialize(root.CreateCommit(DateTimeOffset.UtcNow));
        json.Should().Contain("""
            "Items/x":{"$replaced":true}
            """);
        committed.Apply(JsonSerializer.Deserialize<KVCommit>(json)!);

        InlineSnapshot.Validate(KVText.Of(committed.Data), """
            Items/$items: ["x"]
            Items/x/$type: "A"
            Items/x/Name: "new"
            """);
    }

    // A commit that lists the deletions one by one means the same.
    [Fact]
    public void ACommitWithADeletionPerField_StillApplies()
    {
        var committed = Committed();
        var commit = new KVCommit { PreviousCommitId = committed.LastCommitId };
        foreach (var path in committed.Data.KeysUnder("Items/x/Detail")) commit.Changes[path] = KVValue.Tombstone;

        committed.Apply(commit);

        InlineSnapshot.Validate(KVText.Of(committed.Data), """
            Items/$items: ["x"]
            Items/x/$type: "A"
            Items/x/Name: "old"
            """);
    }

    [Fact]
    public void DiscardingAFieldInAResetItem_BringsTheCommittedValueBack()
    {
        var root = Open(Committed());
        root.Items.GetById("x")!.Reset();

        root.Discard("Items/x/Name");

        root.Items.GetById("x")!.Name.Should().Be("old");
        ((GraphA)root.Items.GetById("x")!).Detail.Should().BeNull("only the name was discarded");
        root.Discard("Items/x");
        root.Model.Overlay.Changes.Should().BeEmpty();
    }

    // The box the thing was in is not there any more, so there is no place to bring it back to.
    [Theory]
    [InlineData("Items/x/Detail/Things/t")]
    [InlineData("Items/x/Detail/Things/t/Text")]
    public void DiscardingSomethingInAnObjectThatIsGone_StoresNothing(string path)
    {
        var root = Open(Committed());
        root.Items.GetById("x")!.Reset();

        root.Discard(path);

        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            Items/x: (replaced)
            Items/x/$type: "A"
            """);
    }

    [Fact]
    public void DiscardingSomethingInAnObjectOfAnotherType_BringsNothingOfTheOldTypeBack()
    {
        var root = Open(Committed());
        root.Items.RemoveById("x");
        root.Items.Create<GraphB>("x").Name = "again";

        root.Discard("Items/x/Detail");
        root.Discard("Items/x/Name");

        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            Items/$items: ["x"]
            Items/x: (replaced)
            Items/x/$type: "B"
            """);
    }

    // The draft's box is another one than the committed: an item of it is an added one, whatever its id.
    [Fact]
    public void DiscardingAnItemInAReplacedNode_KeepsTheListAndTheItemsTogether()
    {
        var root = Open(Committed());
        var x = root.Items.Get<GraphA>("x")!;
        x.SetDetail(new GraphBox());
        ((GraphBox)x.Detail!).Things.Create("n").Text = "new";

        root.Discard("Items/x/Detail/Things/n");
        root.Discard("Items/x/Detail/Things/t");

        var things = ((GraphBox)Reopen(root.Model.Overlay).Items.Get<GraphA>("x")!.Detail!).Things;
        things.Select(thing => $"{thing.ItemId()} {thing.Text}").Should().Equal("t one");
    }

    // The draft emptied the box; upstream edited a thing in it. Taking upstream's side brings back that thing only,
    // in the box's list too.
    [Fact]
    public void Rebase_AnItemTakenBackIntoAReplacedNode_IsInItsList()
    {
        var committed = Committed();
        var draft = Open(committed);
        draft.Items.Get<GraphA>("x")!.SetDetail(new GraphBox());
        var (target, commit) = Upstream(committed, root => Thing(root, "t").Text = "theirs");

        var overlay = draft.Model.Overlay;
        InlineSnapshot.Validate(RebaseText.Review(overlay.BeginRebase(target, [commit]), overlay), """
            HasUnresolvedConflicts
            Items/x/Detail/Things/t: DeleteEdit (conflict, Unresolved)
              base:   "GraphThing"
              theirs: "GraphThing"
              mine:   (none)
            """);
        overlay.ResolveConflict("Items/x/Detail/Things/t", KVConflictResolution.Theirs);
        overlay.FinishRebase();

        var things = ((GraphBox)Reopen(overlay).Items.Get<GraphA>("x")!.Detail!).Things;
        things.Select(thing => $"{thing.ItemId()} {thing.Text}").Should().Equal("t theirs");
    }

    // The nested node is no item: taking upstream's side must not write a list next to it.
    [Fact]
    public void Rebase_ANestedNodeTakenBackIntoAResetItem_WritesNoList()
    {
        var committed = Committed();
        var draft = Open(committed);
        draft.Items.GetById("x")!.Reset();
        var (target, commit) = Upstream(committed, root => root.Items.Get<GraphA>("x")!.SetDetail(new GraphLeaf()));

        var overlay = draft.Model.Overlay;
        overlay.BeginRebase(target, [commit]);
        overlay.ResolveConflict("Items/x/Detail", KVConflictResolution.Theirs);
        overlay.FinishRebase();

        InlineSnapshot.Validate(RebaseText.Result(overlay), """
            Data:
              Items/$items: ["x"]
              Items/x/$type: "A"
              Items/x/Detail/$type: "LEAF"
            Draft:
              Items/x: (replaced)
              Items/x/$type: "A"
              Items/x/Detail/$type: "LEAF"
            """);
    }

    // Upstream put something into the item that the draft never saw. It is incoming, and accepted unless rejected.
    [Theory]
    [InlineData(KVConflictResolution.Theirs, 7)]
    [InlineData(KVConflictResolution.Ours, null)]
    public void Rebase_WhatUpstreamAddedToAResetItem_IsIncoming(KVConflictResolution choice, int? width)
    {
        var committed = Committed();
        var draft = Open(committed);
        draft.Items.GetById("x")!.Reset();
        var (target, commit) = Upstream(committed, root => root.Items.Get<GraphA>("x")!.Frame.Width = 7);

        var overlay = draft.Model.Overlay;
        overlay.BeginRebase(target, [commit]).Should().Be(KVRebaseOutcome.CanAutomerge);
        overlay.ResolveConflict("Items/x/Frame/Width", choice);
        overlay.FinishRebase();

        var x = Reopen(overlay).Items.Get<GraphA>("x")!;
        x.Frame.Width.Should().Be(width);
        x.Name.Should().BeNull("the reset stays");
    }

    private static GraphThing Thing(GraphRoot root, string id) => ((GraphBox)root.Items.Get<GraphA>("x")!.Detail!).Things.GetById(id)!;

    private static GraphRoot Open(KVSnapshot committed) => KVRootNode.Create<GraphRoot>(KVOverlay.Create(committed.Clone(), "ann"), GraphRoot.Definition);

    private static GraphRoot Reopen(KVOverlay overlay) => KVRootNode.Create<GraphRoot>(overlay, GraphRoot.Definition);

    private static (KVSnapshot Target, KVCommit Commit) Upstream(KVSnapshot committed, Action<GraphRoot> edit)
    {
        var root = Open(committed);
        edit(root);
        var commit = root.Model.Overlay.ToCommit(DateTimeOffset.UtcNow);
        var target = committed.Clone();
        target.Apply(commit);
        return (target, commit);
    }

    // One item "x" with a name and a box holding the things "t" and "u".
    private static KVSnapshot Committed()
    {
        var snapshot = new KVSnapshot();
        var root = KVRootNode.CreateNew<GraphRoot>(KVOverlay.Create(snapshot, "ann"), GraphRoot.Definition);
        var x = root.Items.Create<GraphA>("x");
        x.Name = "old";
        x.SetDetail(new GraphBox());
        var things = ((GraphBox)x.Detail!).Things;
        things.Create("t").Text = "one";
        things.Create("u").Text = "two";
        snapshot.Apply(root.Model.Overlay.ToCommit(DateTimeOffset.UtcNow));
        return snapshot;
    }
}
