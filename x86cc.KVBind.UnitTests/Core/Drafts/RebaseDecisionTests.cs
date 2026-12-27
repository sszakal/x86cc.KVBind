using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Drafts;

// A rebase must give exactly what was chosen: under every review entry one side as a whole, elsewhere the
// draft's edits over upstream's data. Random edits by two users, on the recursive model of ChangedPathsTests.
public class RebaseDecisionTests
{
    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 400)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void AnyRebase_GivesTheChosenSideOfEveryEntry_AndLosesNothingElse(int seed)
    {
        var random = new Random(seed);
        var committed = ChangedPathsTests.CommittedTree().Model.Overlay.Snapshot;
        var target = committed.Clone();
        var commits = new List<KVCommit>();
        for (var i = random.Next(1, 4); i > 0; i--)
        {
            var upstream = Open(target);
            for (var edits = random.Next(1, 6); edits > 0; edits--) ChangedPathsTests.Edit(upstream, random);
            commits.Add(upstream.Model.Overlay.ToCommit(DateTimeOffset.UtcNow));
            target.Apply(commits[^1]);
        }

        var root = Open(committed);
        for (var edits = random.Next(1, 8); edits > 0; edits--) ChangedPathsTests.Edit(root, random);
        var draft = root.Model.Overlay;
        var result = RebaseScenarios.RebaseAndCheckEveryDecision(draft, committed, target, commits, random, seed);

        var after = draft.Snapshot.Clone();
        after.Apply(Open(draft).Model.Overlay.ToCommit(DateTimeOffset.UtcNow));
        DraftScenarios.ShouldShow(DraftScenarios.View(after), result, "the commit holds what the draft showed");
    }

    [Theory]
    [InlineData(KVConflictResolution.Ours)]
    [InlineData(KVConflictResolution.Theirs)]
    public void AnEditedItemUpstreamDeleted_IsKeptWhole_OrGone(KVConflictResolution choice)
    {
        var (draft, result) = Rebase(
            mine => mine.Patch(KVPatchOperation.Set("/Parts/a/Name", "edited")),
            upstream => upstream.Patch(KVPatchOperation.Remove("/Parts/a")),
            choice);

        draft.Should().Equal("DeleteEdit Parts/a");
        var part = result.Parts.GetById("a");
        if (choice == KVConflictResolution.Theirs)
        {
            part.Should().BeNull();
            return;
        }

        part!.Name.Should().Be("edited");
        part.Info.Code.Should().Be("a", "what the draft did not edit is part of the item it keeps");
        ((ChangedAssembly)part.Detail!).Parts.GetById("a1")!.Name.Should().Be("a1");
    }

    [Theory]
    [InlineData(KVConflictResolution.Ours)]
    [InlineData(KVConflictResolution.Theirs)]
    public void ANestedNodeUpstreamDropped_WhileTheDraftEditedInIt_IsKeptWhole_OrGone(KVConflictResolution choice)
    {
        var (draft, result) = Rebase(
            mine => mine.Patch(KVPatchOperation.Set("/Parts/a/Detail/Parts/a1/Name", "edited")),
            upstream => upstream.Patch(KVPatchOperation.Drop("/Parts/a/Detail")),
            choice);

        draft.Should().Equal("DeleteEdit Parts/a/Detail");
        var detail = (ChangedAssembly?)result.Parts.GetById("a")!.Detail;
        if (choice == KVConflictResolution.Theirs)
        {
            detail.Should().BeNull();
            return;
        }

        detail!.Parts.GetById("a1")!.Name.Should().Be("edited");
        detail.Parts.GetById("a2")!.Info.Code.Should().Be("a2");
    }

    [Theory]
    [InlineData(KVConflictResolution.Ours)]
    [InlineData(KVConflictResolution.Theirs)]
    public void ANestedNodeTheDraftDropped_WhileUpstreamAddedToIt_IsGone_OrRestoredWhole(KVConflictResolution choice)
    {
        var (draft, result) = Rebase(
            mine => mine.Patch(KVPatchOperation.Drop("/Parts/a/Detail")),
            upstream => upstream.Patch(KVPatchOperation.Add("/Parts/a/Detail/Parts", new KVAddPatchPayload("new"))),
            choice);

        draft.Should().Equal("DeleteEdit Parts/a/Detail");
        var detail = (ChangedAssembly?)result.Parts.GetById("a")!.Detail;
        if (choice == KVConflictResolution.Theirs)
        {
            detail!.Parts.GetActiveItemIds().Should().Equal("a1", "a2", "new");
        }
        else
        {
            detail.Should().BeNull();
            result.Model.Overlay.TryGet("Parts/a/Detail/Parts/new/$type", out _).Should().BeFalse("nothing is left behind");
        }
    }

    [Fact]
    public void RejectingARemovedItem_BringsItBackWithEverythingInIt()
    {
        var (draft, result) = Rebase(
            mine => mine.Patch(KVPatchOperation.Set("/Title", "mine")),
            upstream => upstream.Patch(KVPatchOperation.Remove("/Parts/a")),
            KVConflictResolution.Ours);

        draft.Should().Equal("IncomingItem Parts/a");
        ((ChangedAssembly)result.Parts.GetById("a")!.Detail!).Parts.GetActiveItemIds().Should().Equal("a1", "a2");
    }

    [Theory]
    [InlineData(KVConflictResolution.Ours)]
    [InlineData(KVConflictResolution.Theirs)]
    public void AnItemRemovedAndAddedAgain_WhileUpstreamDeletedIt_IsOneChoice(KVConflictResolution choice)
    {
        var (draft, result) = Rebase(
            mine => mine.Patch(KVPatchOperation.Remove("/Parts/a"), KVPatchOperation.Add("/Parts", new KVAddPatchPayload("a")), KVPatchOperation.Set("/Parts/a/Name", "again")),
            upstream => upstream.Patch(KVPatchOperation.Remove("/Parts/a")),
            choice);

        draft.Should().Equal("DeleteEdit Parts/a");
        result.Parts.GetById("a")?.Name.Should().Be("again");
        result.Parts.GetActiveItemIds().Should().HaveCount(choice == KVConflictResolution.Ours ? 3 : 2);
    }

    [Fact]
    public void AnItemUpstreamRemovedAndLaterAddedAgain_ArrivesAsTheNewItem()
    {
        var committed = ChangedPathsTests.CommittedTree().Model.Overlay.Snapshot;
        var target = committed.Clone();
        var commits = new List<KVCommit>();
        foreach (var operation in new[] { KVPatchOperation.Remove("/Parts/a"), KVPatchOperation.Add("/Parts", new KVAddPatchPayload("a")), KVPatchOperation.Set("/Parts/a/Name", "new") })
        {
            var upstream = Open(target);
            upstream.Patch(operation);
            commits.Add(upstream.Model.Overlay.ToCommit(DateTimeOffset.UtcNow));
            target.Apply(commits[^1]);
        }

        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("Title", "bob's");
        draft.BeginRebase(target, commits);
        draft.FinishRebase();

        var part = Open(draft).Parts.GetById("a")!;
        part.Name.Should().Be("new");
        part.Info.Code.Should().BeNull("the old item is gone");
        part.Detail.Should().BeNull();
    }

    [Fact]
    public void AnItemTheDraftAddedAndRemoved_DoesNotHideUpstreamsItemWithTheSameId()
    {
        var (draft, result) = Rebase(
            mine => mine.Patch(KVPatchOperation.Add("/Parts", new KVAddPatchPayload("x")), KVPatchOperation.Remove("/Parts/x")),
            upstream => upstream.Patch(KVPatchOperation.Add("/Parts", new KVAddPatchPayload("x")), KVPatchOperation.Set("/Parts/x/Name", "theirs")),
            KVConflictResolution.Theirs);

        draft.Should().Equal("IncomingItem Parts/x");
        result.Parts.GetById("x")!.Name.Should().Be("theirs");
    }

    // Two users edit the same committed tree; the draft is rebased with one choice for every entry.
    private static (string[] Entries, ChangedRoot Result) Rebase(Action<ChangedRoot> mine, Action<ChangedRoot> theirs, KVConflictResolution choice)
    {
        var committed = ChangedPathsTests.CommittedTree().Model.Overlay.Snapshot;
        var upstream = Open(committed);
        theirs(upstream);
        var commit = upstream.Model.Overlay.ToCommit(DateTimeOffset.UtcNow);
        var target = committed.Clone();
        target.Apply(commit);

        var root = Open(committed);
        mine(root);
        var draft = root.Model.Overlay;
        draft.BeginRebase(target, [commit]);
        var entries = draft.Conflicts.Select(entry => $"{entry.Kind} {entry.Path}").ToArray();
        foreach (var entry in draft.Conflicts.Where(entry => !entry.IsFixed).ToList()) draft.ResolveConflict(entry.Path, choice);
        draft.FinishRebase();
        return (entries, Open(draft));
    }

    private static ChangedRoot Open(KVSnapshot snapshot) => Open(KVOverlay.Create(snapshot.Clone(), "user"));

    private static ChangedRoot Open(KVOverlay overlay)
    {
        var root = KVRootNode.Create<ChangedRoot>(overlay, ChangedPathsTests.Definition);
        root.GetAllChanges();
        return root;
    }
}
