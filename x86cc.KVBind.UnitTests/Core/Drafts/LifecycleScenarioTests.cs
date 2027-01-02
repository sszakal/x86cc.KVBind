using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Drafts;

// Several users work on one aggregate for a while, in random order: every step loads its data from JSON, drafts
// go stale, rebases are stored half-decided while others commit, and are followed by another rebase. Whatever
// happens, a commit holds what its author saw and the history leads to the stored snapshot.
public class LifecycleScenarioTests
{
    private const int Users = 3;

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 60)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void WhateverUsersDo_ACommitHoldsWhatItsAuthorSaw_AndTheHistoryReplaysToTheSnapshot(int seed)
    {
        var random = new Random(seed);
        var head = ChangedPathsTests.CommittedTree().Model.Overlay.Snapshot;
        var start = head.Clone();
        var history = new List<KVCommit>();
        var drafts = new KVOverlay?[Users];
        var rebases = 0;

        for (var step = 0; step < 60; step++)
        {
            var because = $"seed {seed}, step {step}";
            var user = random.Next(Users);
            var draft = drafts[user] ?? KVOverlay.Create(head.Clone(), $"user{user}");
            var seen = DraftScenarios.View(draft);
            draft = drafts[user] = DraftScenarios.Reload(draft);
            DraftScenarios.ShouldShow(DraftScenarios.View(draft), seen, $"{because}: storing a draft does not change it");

            if (draft.IsRebasing)
            {
                DecideOne(draft, random);
                if (draft.HasUnresolvedConflicts) continue;
                draft.FinishRebase();
                rebases++;
                DraftScenarios.ShouldListWhatItHolds(DraftScenarios.View(draft), because);
                continue;
            }

            if (random.Next(3) > 0)
            {
                var root = KVRootNode.Create<ChangedRoot>(draft, ChangedPathsTests.Definition);
                for (var edits = random.Next(1, 4); edits > 0; edits--) ChangedPathsTests.Edit(root, random);
                continue;
            }

            if (draft.BaseCommitId != head.LastCommitId)
            {
                var missing = history.SkipWhile(commit => commit.PreviousCommitId != draft.BaseCommitId).Select(DraftScenarios.Stored).ToList();
                missing.Should().NotBeEmpty(because);
                draft.BeginRebase(DraftScenarios.Stored(head), missing);
                continue;
            }

            var shown = DraftScenarios.View(draft);
            var commit = DraftScenarios.Stored(KVRootNode.Create<ChangedRoot>(draft, ChangedPathsTests.Definition).CommitAnything(DateTimeOffset.UtcNow));
            head.Apply(commit);
            history.Add(commit);
            drafts[user] = null;
            DraftScenarios.ShouldShow(DraftScenarios.View(head), shown, $"{because}: the commit holds what the draft showed");
        }

        history.Should().NotBeEmpty();
        start.Apply(history.Select(DraftScenarios.Stored));
        DraftScenarios.ShouldShow(DraftScenarios.View(start), DraftScenarios.View(head), $"seed {seed}: the history replays to the snapshot after {rebases} rebases");
    }

    [Fact]
    public void ADraftIsRebasedAgain_WhenSomeoneCommittedWhileItsRebaseWasOpen()
    {
        var head = ChangedPathsTests.CommittedTree().Model.Overlay.Snapshot;
        var draft = KVOverlay.Create(head.Clone(), "bob");
        draft.Set("Title", "bob's");
        var first = CommitTo(head, "Parts/a/Name", "first");
        draft.BeginRebase(head.Clone(), [first]);
        draft = DraftScenarios.Reload(draft);
        var second = CommitTo(head, "Parts/b/Name", "second");

        draft.FinishRebase();
        draft.BaseCommitId.Should().Be(first.CommitId, "the rebase resolves against the commit it was started on");
        draft.BeginRebase(head.Clone(), [second]);
        draft.FinishRebase();

        draft.BaseCommitId.Should().Be(second.CommitId);
        draft.Changes.Keys.Should().Equal("Title");
        var view = DraftScenarios.View(draft);
        view["Title"].Value.Should().Be("bob's");
        view["Parts/a/Name"].Value.Should().Be("first");
        view["Parts/b/Name"].Value.Should().Be("second");
    }

    [Fact]
    public void CancellingARebase_LeavesTheDraftAsItWas_AndItCanBeRebasedLater()
    {
        var head = ChangedPathsTests.CommittedTree().Model.Overlay.Snapshot;
        var draft = KVOverlay.Create(head.Clone(), "bob");
        draft.Set("Parts/a/Name", "bob's");
        var before = DraftScenarios.View(draft);
        var commit = CommitTo(head, "Parts/a/Name", "theirs");

        draft.BeginRebase(head.Clone(), [commit]);
        draft.CancelRebase();
        DraftScenarios.ShouldShow(DraftScenarios.View(draft), before, "a cancelled rebase changes nothing");

        draft.BeginRebase(head.Clone(), [commit]);
        draft.ResolveConflict("Parts/a/Name", KVConflictResolution.Ours);
        draft.FinishRebase();
        DraftScenarios.View(draft)["Parts/a/Name"].Value.Should().Be("bob's");
    }

    // Only the committed data is stored, so a patch that fails must not be saved: what ran before it stays in
    // the overlay.
    [Fact]
    public void APatchThatFails_KeepsTheOperationsBeforeIt_InTheOverlayOnly()
    {
        var root = ChangedPathsTests.CommittedTree();
        var stored = DraftScenarios.Stored(root.Model.Overlay.Changes);

        var act = () => root.Patch(KVPatchOperation.Set("/Title", "applied"), KVPatchOperation.Set("/Nowhere", "fails"), KVPatchOperation.Set("/Info/Code", "never"));

        act.Should().Throw<InvalidOperationException>();
        root.Title.Should().Be("applied");
        root.Info.Code.Should().Be("code");
        stored.Should().BeEmpty("the caller goes on with the draft it stored before");
        root.Model.Overlay.Snapshot.Data["Title"].Value.Should().Be("title");
    }

    private static void DecideOne(KVOverlay draft, Random random)
    {
        var open = draft.Conflicts.Where(conflict => !conflict.IsFixed && (!conflict.IsResolved || random.Next(4) == 0)).ToList();
        if (open.Count == 0) return;
        draft.ResolveConflict(open[random.Next(open.Count)].Path, random.Next(2) == 0 ? KVConflictResolution.Ours : KVConflictResolution.Theirs);
    }

    private static KVCommit CommitTo(KVSnapshot head, string path, string value)
    {
        var overlay = KVOverlay.Create(head.Clone(), "alice");
        overlay.Set(path, value);
        var commit = overlay.ToCommit(DateTimeOffset.UtcNow);
        head.Apply(commit);
        return commit;
    }
}
