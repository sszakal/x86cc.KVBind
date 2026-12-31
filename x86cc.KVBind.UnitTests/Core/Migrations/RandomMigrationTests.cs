using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;
using x86cc.KVBind.UnitTests.Core.Drafts;

namespace x86cc.KVBind.UnitTests.Core.Migrations;

// Random migrations over random data. However the steps combine, the stored history must lead to the migrated
// snapshot, and an open draft must become what migrating the draft's own data would have given.
public class RandomMigrationTests
{
    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 150)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void MigrationCommits_ReplayToTheMigratedSnapshot_InAnyKeyOrder_AllAtOnceOrOneByOne(int seed)
    {
        var random = new Random(seed);
        var snapshot = RandomSnapshot(random);
        var migrations = RandomMigrations(random);
        var untouched = DraftScenarios.View(snapshot);

        var commits = KVMigrator.BuildCommits(snapshot, migrations);
        DraftScenarios.ShouldShow(DraftScenarios.View(snapshot), untouched, $"seed {seed}: building commits changes nothing");

        var migrated = snapshot.Clone();
        KVMigrator.Migrate(migrated, migrations);

        var replayed = snapshot.Clone();
        foreach (var commit in commits.Select(DraftScenarios.Stored))
        {
            commit.Changes = new KVDictionary(commit.Changes.Reverse());
            replayed.Apply(commit);
        }

        DraftScenarios.ShouldShow(DraftScenarios.View(replayed), DraftScenarios.View(migrated), $"seed {seed}: replayed history");

        var stepwise = snapshot.Clone();
        for (var version = 1; version <= migrations.Count; version++) KVMigrator.Migrate(stepwise, migrations.Take(version));
        DraftScenarios.ShouldShow(DraftScenarios.View(stepwise), DraftScenarios.View(migrated), $"seed {seed}: one release at a time");
        migrated.LastMigration.Should().Be(migrations[^1].Id);
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void ADraft_BecomesWhatMigratingItsOwnDataGives(int seed)
    {
        var random = new Random(seed);
        var committed = RandomSnapshot(random);
        var migrations = RandomMigrations(random);
        var root = KVRootNode.Create<ChangedRoot>(KVOverlay.Create(committed.Clone(), "bob"), ChangedPathsTests.Definition);
        for (var edits = 0; edits < 5; edits++) ChangedPathsTests.Edit(root, random);
        var draft = DraftScenarios.Reload(root.Model.Overlay);
        var expected = committed.Clone();
        expected.Apply(draft.ToCommit(DateTimeOffset.UtcNow));
        KVMigrator.Migrate(expected, migrations);
        var head = committed.Clone();
        KVMigrator.Migrate(head, migrations);

        var result = KVMigrator.RebaseDraft(draft, head, migrations);

        result.ResolvedConflicts.Should().BeEmpty("nobody else changed anything");
        draft.BaseCommitId.Should().Be(head.LastCommitId);
        DraftScenarios.ShouldShow(DraftScenarios.View(draft), DraftScenarios.View(expected), $"seed {seed}");
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void ADraft_MigratedPastOtherUsersCommits_StaysConsistent(int seed)
    {
        var random = new Random(seed);
        var committed = RandomSnapshot(random);
        var root = KVRootNode.Create<ChangedRoot>(KVOverlay.Create(committed.Clone(), "bob"), ChangedPathsTests.Definition);
        for (var edits = 0; edits < 5; edits++) ChangedPathsTests.Edit(root, random);
        var head = committed.Clone();
        var other = KVRootNode.Create<ChangedRoot>(KVOverlay.Create(committed.Clone(), "alice"), ChangedPathsTests.Definition);
        for (var edits = 0; edits < 5; edits++) ChangedPathsTests.Edit(other, random);
        head.Apply(other.Model.Overlay.ToCommit(DateTimeOffset.UtcNow));
        KVMigration[] migrations = [KVMigration.Define("v1", steps => steps.RenameField(Part().Seg("Name"), "Label").RenameNode(Part().Seg("Info"), "Header"))];
        KVMigrator.Migrate(head, migrations);
        var draft = root.Model.Overlay;

        KVMigrator.RebaseDraft(draft, head, migrations, random.Next(2) == 0 ? KVConflictResolution.Ours : KVConflictResolution.Theirs);

        var view = DraftScenarios.View(draft);
        DraftScenarios.ShouldListWhatItHolds(view, $"seed {seed}");
        view.Keys.Where(path => path.Count(c => c == '/') == 2 && (path.EndsWith("/Name", StringComparison.Ordinal) || path.Contains("/Info", StringComparison.Ordinal)))
            .Should().BeEmpty("the old layout is gone");
        head.Apply(draft.ToCommit(DateTimeOffset.UtcNow));
        DraftScenarios.ShouldShow(DraftScenarios.View(head), view, $"seed {seed}: the commit holds what the draft shows");
    }

    [Fact]
    public async Task DraftsAreMigratedInABatch_WithTheDefinitionsMigrations()
    {
        var builder = new KVBindBuilder<ChangedRoot>();
        builder.Field(x => x.Title);
        builder.Migration("v1", steps => steps.RenameField(KVTarget.Root.Seg("Heading"), "Title"));
        var definition = builder.Build();
        var committed = new KVSnapshot { LastCommitId = Guid.NewGuid() };
        committed.Data["Heading"] = "old";
        var head = committed.Clone();
        KVMigrator.Migrate(head, definition);
        var drafts = new[] { "first", "second" }.Select(text =>
        {
            var draft = KVOverlay.Create(committed.Clone(), text);
            draft.Set("Heading", text);
            return new KVDraftMigrationSubject { Key = text, Draft = draft, Head = head };
        }).ToList();

        var results = await KVMigrator.RebaseDraftsAsync(drafts, definition);

        results.Select(result => result.Key).Should().Equal("first", "second");
        drafts.Select(subject => DraftScenarios.View(subject.Draft)["Title"].Value).Should().Equal("first", "second");
        var behind = () => KVMigrator.RebaseDraftsAsync([new KVDraftMigrationSubject { Key = "x", Draft = drafts[0].Draft, Head = committed }], definition);
        await behind.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Migrate the snapshot first*");
    }

    private static KVTarget Part() => KVTarget.Root.Seg("Parts").AnyItem();

    private static KVSnapshot RandomSnapshot(Random random)
    {
        var root = ChangedPathsTests.CommittedTree();
        for (var edits = 0; edits < 4; edits++) ChangedPathsTests.Edit(root, random);
        var snapshot = root.Model.Overlay.Snapshot.Clone();
        snapshot.Apply(root.Model.Overlay.ToCommit(DateTimeOffset.UtcNow));
        return snapshot;
    }

    private static List<KVMigration> RandomMigrations(Random random) =>
        [.. Enumerable.Range(1, random.Next(1, 4)).Select(version => KVMigration.Define($"v{version}", steps => AddSteps(steps, random, version)))];

    private static void AddSteps(KVMigrationBuilder steps, Random random, int version)
    {
        for (var count = random.Next(1, 4); count > 0; count--) AddStep(steps, random.Next(10), version);
    }

    private static void AddStep(KVMigrationBuilder steps, int kind, int version)
    {
        switch (kind)
        {
            case 0: steps.RenameField(Part().Seg("Name"), $"Name{version}"); break;
            case 1: steps.RenameField(Part().Seg("Info").Seg("Code"), $"Code{version}"); break;
            case 2: steps.Remove(Part().Seg("Info")); break;
            case 3: steps.RenameSegment("Info", $"Info{version}"); break;
            case 4: steps.RenameNode(Part().Seg("Detail"), $"Detail{version}"); break;
            case 5: steps.Backfill(Part().Seg($"Added{version}"), view => $"for {view.Sibling("Name")}"); break;
            case 6: steps.ReplaceNestedType(Part().Seg("Detail").OfType("ASSEMBLY"), "LEAF", node => node.Drop("Parts").Set("Supplier", _ => "unknown")); break;
            case 7: steps.Remove(Part().Seg("Detail").Seg("Parts").AnyItem()); break;
            case 8: steps.RenameSegment("Parts", $"Parts{version}"); break;
            default: steps.Remove(KVTarget.Root.Seg("Title")); break;
        }
    }
}
