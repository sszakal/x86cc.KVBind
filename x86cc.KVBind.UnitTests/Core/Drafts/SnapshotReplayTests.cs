using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

public class SnapshotReplayTests : DeepGraphTestBase
{
    [Fact]
    public void SnapshotReplay_WhenCommitListIsEmpty_DoesNotChangeSnapshot()
    {
        var snapshot = new KVSnapshot
        {
            LastCommitId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            LastCommitTimestamp = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero),
            ModifiedBy = "editor"
        };
        snapshot.Data["Title"] = "Existing";
        var timestamp = snapshot.Timestamp;

        snapshot.Apply(Array.Empty<KVCommit>());

        InlineSnapshot.Validate(KVText.Of(snapshot.Data), """
            Title: "Existing"
            """);
        snapshot.LastCommitId.Should().Be(Guid.Parse("22222222-2222-2222-2222-222222222222"));
        snapshot.LastCommitTimestamp.Should().Be(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        snapshot.ModifiedBy.Should().Be("editor");
        snapshot.Timestamp.Should().Be(timestamp);
    }

    [Fact]
    public void SnapshotReplay_WhenCommitsAreAppliedToExistingBaseSnapshot_AppliesOnlyLaterChanges()
    {
        var baseSnapshot = new KVSnapshot
        {
            LastCommitId = Guid.Parse("22222222-2222-2222-2222-222222222222")
        };
        baseSnapshot.Data["Title"] = "Base";
        baseSnapshot.Data["Items/old/Name"] = "Remove me";
        var first = new KVCommit
        {
            CommitId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            PreviousCommitId = baseSnapshot.LastCommitId,
            User = "editor",
            Timestamp = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero),
            Changes = new KVDictionary { ["Title"] = "Changed" }
        };
        var second = new KVCommit
        {
            CommitId = Guid.Parse("44444444-4444-4444-4444-444444444444"),
            PreviousCommitId = first.CommitId,
            User = "editor",
            Timestamp = new DateTimeOffset(2026, 6, 1, 12, 1, 0, TimeSpan.Zero),
            Changes = new KVDictionary { ["Items/old"] = KVValue.Tombstone, ["Items/new/Name"] = "New" }
        };

        baseSnapshot.Apply([first, second]);

        InlineSnapshot.Validate(KVText.Of(baseSnapshot.Data), """
            Items/new/Name: "New"
            Title: "Changed"
            """);
        baseSnapshot.LastCommitId.Should().Be(second.CommitId);
        baseSnapshot.LastCommitTimestamp.Should().Be(second.Timestamp);
        baseSnapshot.ModifiedBy.Should().Be("editor");
    }

    [Fact]
    public void SnapshotReplay_WhenLaterCommitInBatchFails_KeepsEarlierAppliedCommits()
    {
        var snapshot = new KVSnapshot();
        var first = new KVCommit
        {
            CommitId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            User = "editor",
            Timestamp = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero),
            Changes = new KVDictionary { ["Title"] = "Changed" }
        };
        var brokenSecond = new KVCommit
        {
            CommitId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            PreviousCommitId = Guid.Parse("44444444-4444-4444-4444-444444444444"),
            User = "editor",
            Timestamp = new DateTimeOffset(2026, 6, 1, 12, 1, 0, TimeSpan.Zero),
            Changes = new KVDictionary { ["Other"] = "Should not apply" }
        };

        var act = () => snapshot.Apply([first, brokenSecond]);

        act.Should().Throw<InvalidOperationException>().WithMessage("*commit chain*");
        InlineSnapshot.Validate(KVText.Of(snapshot.Data), """
            Title: "Changed"
            """);
        snapshot.LastCommitId.Should().Be(first.CommitId);
    }

    [Fact]
    public void SnapshotReplay_WhenDeepGraphCommitsAreReplayed_MatchesCurrentSnapshot()
    {
        var commits = new List<KVCommit>();
        var model = new KVModelRoot();
        var root = this.CreateRoot<DeepNestedCollectionRoot>(model);
        var leafPath = CreateDeepLeaf(root, out var leaf);

        leaf.LeafField = "leaf-1";
        root.Patch(KVPatchOperation.Init($"/{leafPath}/Animal", "DOG"));
        root.Patch(KVPatchOperation.Set($"/{leafPath}/Animal/DogName", "Rex"));
        this.CommitAndContinue(root, model, commits);

        leaf = GetDeepLeaf(root);
        leaf.LeafField = "leaf-2";
        this.CommitAndContinue(root, model, commits);

        root.Patch(KVPatchOperation.Init($"/{leafPath}/Animal", "CAT"));
        root.Patch(KVPatchOperation.Set($"/{leafPath}/Animal/CatName", "Mittens"));
        this.CommitAndContinue(root, model, commits);

        var sibling = GetLevel3(root).Level4Collection.Create(Guid.Parse("55555555-5555-5555-5555-555555555555"));
        sibling.LeafField = "sibling";
        this.CommitAndContinue(root, model, commits);

        var replayed = new KVSnapshot();
        replayed.Apply(commits);

        replayed.Data.Should().BeEquivalentTo(model.Snapshot.Data);
        replayed.LastCommitId.Should().Be(model.Snapshot.LastCommitId);
        replayed.LastCommitTimestamp.Should().Be(model.Snapshot.LastCommitTimestamp);
        replayed.ModifiedBy.Should().Be(model.Snapshot.ModifiedBy);
        InlineSnapshot.Validate(KVText.Of(replayed.Data), """
            Level1Collection/$items: ["11111111-1111-1111-1111-111111111111"]
            Level1Collection/11111111-1111-1111-1111-111111111111/$type: "DeepLevel1Item"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/$items: ["22222222-2222-2222-2222-222222222222"]
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/$type: "DeepLevel2Item"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/$items: ["33333333-3333-3333-3333-333333333333"]
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/$type: "DeepLevel3Item"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/$items: ["44444444-4444-4444-4444-444444444444","55555555-5555-5555-5555-555555555555"]
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/44444444-4444-4444-4444-444444444444/$type: "DeepLevel4Item"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/44444444-4444-4444-4444-444444444444/Animal/$type: "CAT"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/44444444-4444-4444-4444-444444444444/Animal/CatName: "Mittens"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/44444444-4444-4444-4444-444444444444/LeafField: "leaf-2"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/55555555-5555-5555-5555-555555555555/$type: "DeepLevel4Item"
            Level1Collection/11111111-1111-1111-1111-111111111111/Level2Collection/22222222-2222-2222-2222-222222222222/Level3Collection/33333333-3333-3333-3333-333333333333/Level4Collection/55555555-5555-5555-5555-555555555555/LeafField: "sibling"
            """);
    }

    [Fact]
    public void SnapshotReplay_WhenCommitChainIsBroken_Throws()
    {
        var commits = new List<KVCommit>();
        var model = new KVModelRoot();
        var root = this.CreateRoot<DeepNestedCollectionRoot>(model);
        CreateDeepLeaf(root, out var leaf);

        leaf.LeafField = "leaf-1";
        this.CommitAndContinue(root, model, commits);

        leaf = GetDeepLeaf(root);
        leaf.LeafField = "leaf-2";
        this.CommitAndContinue(root, model, commits);

        var replayed = new KVSnapshot();
        var act = () => replayed.Apply(commits.Skip(1));

        act.Should().Throw<InvalidOperationException>().WithMessage("*commit chain*");
    }
}
