using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Migrations;

public class MigrationCommitTests
{
    // The steps' order decides, not the order in which a store returns the commit's keys.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RemovingASubtree_AlsoRemovesWhatEarlierStepsWroteIntoIt(bool removeLast, bool expectRenamed)
    {
        var snapshot = new KVSnapshot { LastCommitId = Guid.NewGuid() };
        snapshot.Data["Title"] = "kept";
        snapshot.Data["Contact/Phone"] = "555";
        var before = snapshot.Clone();
        var contact = KVTarget.Root.Seg("Contact");
        var migration = KVMigration.Define("v2", steps =>
        {
            if (!removeLast) steps.Remove(contact);
            steps.RenameField(KVTarget.Root.Seg("Contact").Seg("Phone"), "Mobile");
            if (removeLast) steps.Remove(contact);
        });

        var commit = MigrateNow.Snapshot(snapshot, [migration]).Single();

        snapshot.Data.ContainsKey("Contact/Mobile").Should().Be(expectRenamed);
        snapshot.Data.ContainsKey("Contact/Phone").Should().BeFalse();
        snapshot.Data.Should().ContainKey("Title");

        // Replayed from a store that returns the keys in reverse, the history gives the same data.
        commit.Changes = new KVDictionary(commit.Changes.Reverse());
        before.Apply(commit);
        before.Data.Should().BeEquivalentTo(snapshot.Data);
    }

    // Created before "late" was registered, then edited: rebuilding must not count "late" as done.
    [Fact]
    public void ARebuiltSnapshot_StillNeedsTheMigrationsTheDataHasNotHad()
    {
        var early = KVMigration.Define("early", m => m.Backfill(KVTarget.Root.Seg("A"), _ => "a"));
        var late = KVMigration.Define("late", m => m.Backfill(KVTarget.Root.Seg("B"), _ => "b"));
        var old = Registered(early);
        var current = Registered(early, late);
        var (snapshot, commits) = Created(old);

        var rebuilt = KVSnapshot.FromCommits(Stored(commits));

        rebuilt.LastMigration.Should().Be("early");
        rebuilt.HasPendingMigrations(current).Should().BeTrue();
        commits.AddRange(MigrateNow.Snapshot(snapshot, current));
        rebuilt = KVSnapshot.FromCommits(Stored(commits));
        rebuilt.HasPendingMigrations(current).Should().BeFalse();
        rebuilt.Data.Should().BeEquivalentTo(snapshot.Data);
        (rebuilt.LastCommitId, rebuilt.Created, rebuilt.CreatedBy).Should().Be((snapshot.LastCommitId, commits[0].Timestamp, "ann"));
    }

    [Fact]
    public void ASnapshot_IsRebuiltAsItWasAtACommit_AndBeforeAnyMigrationExisted()
    {
        var (snapshot, commits) = Created(Registered());
        var then = snapshot.Clone();
        var current = Registered(KVMigration.Define("first", m => m.Backfill(KVTarget.Root.Seg("Title"), _ => "migrated", overwrite: true)));
        commits.AddRange(MigrateNow.Snapshot(snapshot, current));

        var rebuilt = KVSnapshot.FromCommits(Stored(commits), then.LastCommitId);

        rebuilt.Data.Should().BeEquivalentTo(then.Data);
        rebuilt.LastMigration.Should().BeNull();
        rebuilt.HasPendingMigrations(current).Should().BeTrue();
    }

    [Fact]
    public void AnIncompleteHistory_IsNotRebuilt()
    {
        var (snapshot, commits) = Created(Registered());
        var withoutCommits = new KVSnapshot { Data = new KVDictionary { ["Title"] = "imported" } };
        var migration = MigrateNow.Snapshot(withoutCommits, Registered(KVMigration.Define("first", _ => { })));

        ((Action)(() => KVSnapshot.FromCommits([commits[0], commits[2]]))).Should().Throw<InvalidOperationException>().WithMessage("*missing*");
        ((Action)(() => KVSnapshot.FromCommits(commits.Take(2), snapshot.LastCommitId))).Should().Throw<InvalidOperationException>().WithMessage("*missing*");
        ((Action)(() => KVSnapshot.FromCommits([]))).Should().Throw<InvalidOperationException>();
        ((Action)(() => KVSnapshot.FromCommits([.. commits, .. Created(Registered()).Commits]))).Should().Throw<InvalidOperationException>().WithMessage("*not one aggregate's history*");
        ((Action)(() => KVSnapshot.FromCommits(migration))).Should().Throw<InvalidOperationException>().WithMessage("*in no commit*");
    }

    [Fact]
    public async Task WhenAMigrationFails_TheSnapshotsAreAsBefore()
    {
        var migrations = new[]
        {
            KVMigration.Define("first", m => m.Backfill(KVTarget.Root.Seg("A"), _ => "a")),
            KVMigration.Define("second", m => m.Prepare((_, _) => throw new TimeoutException())),
        };
        var subjects = Enumerable.Range(1, 2).Select(id => new KVMigrationSubject { Key = id, Snapshot = new KVSnapshot { ModifiedBy = "ann", Data = new KVDictionary { ["Title"] = "T" } } }).ToList();

        await ((Func<Task>)(() => KVMigrator.MigrateBatchAsync(subjects, migrations))).Should().ThrowAsync<TimeoutException>();

        foreach (var snapshot in subjects.Select(subject => subject.Snapshot))
        {
            snapshot.Data.Keys.Should().Equal("Title");
            (snapshot.LastMigration, snapshot.LastCommitId, snapshot.ModifiedBy).Should().Be((null, null, "ann"));
        }
    }

    [Fact]
    public async Task Batch_runs_prepare_once_over_only_the_subset_that_needs_each_migration()
    {
        // A had no migration yet, B had v2, C had both.
        var a = new KVMigrationSubject { Key = "A", Snapshot = new KVSnapshot() };
        var b = new KVMigrationSubject { Key = "B", Snapshot = new KVSnapshot { LastMigration = "v2" } };
        var c = new KVMigrationSubject { Key = "C", Snapshot = new KVSnapshot { LastMigration = "v3" } };

        var prepareV2Subsets = new List<string[]>();
        var prepareV3Subsets = new List<string[]>();

        var migrations = new[]
        {
            KVMigration.Define("v2", m => m

                // Batch-fetch a per-aggregate amount, then map it into each aggregate.
                .Prepare((subset, _) =>
                {
                    prepareV2Subsets.Add(subset.Select(s => (string)s.Key).ToArray());
                    var data = subset.ToDictionary(s => (string)s.Key, s => (object?)((string)s.Key + "-amount"), StringComparer.Ordinal);
                    return Task.FromResult<object?>(data);
                })
                .Backfill(
                    KVTarget.Root.Seg("Amount"),
                    view => view.Context.PreparedAs<Dictionary<string, object?>>()[view.Context.KeyAs<string>()])),
            KVMigration.Define("v3", m => m
                .Prepare((subset, _) =>
                {
                    prepareV3Subsets.Add(subset.Select(s => (string)s.Key).ToArray());
                    return Task.FromResult<object?>(null);
                })
                .Backfill(KVTarget.Root.Seg("Reviewed"), _ => true)),
        };

        var results = await KVMigrator.MigrateBatchAsync(new[] { a, b, c }, migrations);

        // Prepare for v2 saw only A (B already v2, C already v3). Prepare for v3 saw A and B (not C).
        prepareV2Subsets.Should().ContainSingle().Which.Should().BeEquivalentTo(new[] { "A" });
        prepareV3Subsets.Should().ContainSingle().Which.Should().BeEquivalentTo(new[] { "A", "B" });

        // Commit counts per aggregate: A -> [2,3], B -> [3], C -> none.
        Commits(results, "A").Select(x => x.MigrationId).Should().Equal("v2", "v3");
        Commits(results, "B").Select(x => x.MigrationId).Should().Equal("v3");
        Commits(results, "C").Should().BeEmpty();

        // Snapshots advanced in place; prepared data was mapped per aggregate.
        a.Snapshot.LastMigration.Should().Be("v3");
        a.Snapshot.Data["Amount"].Value.Should().Be("A-amount");
        a.Snapshot.Data["Reviewed"].Value.Should().Be(true);
        b.Snapshot.LastMigration.Should().Be("v3");
        b.Snapshot.Data.Should().NotContainKey("Amount"); // B skipped migration 2
        c.Snapshot.LastMigration.Should().Be("v3");

        static IReadOnlyList<KVCommit> Commits(IReadOnlyList<KVMigrationResult> results, string key)
            => results.Single(r => (string)r.Key == key).Commits;
    }

    [Fact]
    public void Builder_registers_migrations_on_the_root_definition()
    {
        var builder = new KVBindBuilder<MigrationRootNode>();
        builder.Field(x => x.Title);
        builder.Migration("v2", m => m.Backfill(KVTarget.Root.Seg("Status"), _ => "draft"));
        builder.Migration("v3", m => m.Remove(KVTarget.Root.Seg("Legacy")));
        var definition = builder.Build();

        definition.Migrations.Should().HaveCount(2);
        definition.LastMigration.Should().Be("v3");

        var snapshot = new KVSnapshot();
        snapshot.Data["Legacy"] = "x";

        var commits = MigrateNow.Snapshot(snapshot.Clone(), definition);

        commits.Select(commit => commit.MigrationId).Should().Equal("v2", "v3");
    }

    [Fact]
    public void Builder_rejects_the_same_id_twice()
    {
        var builder = new KVBindBuilder<MigrationRootNode>();
        builder.Migration("v2", _ => { });

        var act = () => builder.Migration("v2", _ => { });

        act.Should().Throw<InvalidOperationException>().WithMessage("A migration with the id 'v2' is already registered.");
    }

    [Fact]
    public void A_new_aggregate_counts_as_migrated()
    {
        var builder = new KVBindBuilder<MigrationRootNode>();
        builder.Field(x => x.Title);
        builder.Migration("v2", m => m.Backfill(KVTarget.Root.Seg("A"), _ => "a"));
        builder.Migration("v3", m => m.Backfill(KVTarget.Root.Seg("B"), _ => "b"));
        var definition = builder.Build();

        // A brand-new aggregate, minted via the definition factory, counts as fully migrated.
        var fresh = definition.NewSnapshot();
        fresh.LastMigration.Should().Be("v3");

        // It is already current → no migration commits, and the backfills never touch its data.
        MigrateNow.Snapshot(fresh.Clone(), definition).Should().BeEmpty();
        MigrateNow.Snapshot(fresh, definition).Should().BeEmpty();
        fresh.Data.Should().NotContainKey("A");
        fresh.Data.Should().NotContainKey("B");

        // Contrast / footgun: any other new snapshot is taken for data from before the first migration, so every
        // migration would run on it.
        var unstamped = new KVSnapshot();
        MigrateNow.Snapshot(unstamped.Clone(), definition)
            .Select(commit => commit.MigrationId).Should().Equal("v2", "v3");
    }

    [Fact]
    public void Marking_an_existing_snapshot_as_migrated_keeps_its_data()
    {
        var builder = new KVBindBuilder<MigrationRootNode>();
        builder.Field(x => x.Title);
        builder.Migration("v2", m => m.Backfill(KVTarget.Root.Seg("A"), _ => "a"));
        builder.Migration("v3", m => m.Backfill(KVTarget.Root.Seg("B"), _ => "b"));
        var definition = builder.Build();
        var snapshot = new KVSnapshot();
        snapshot.Data["Title"] = "kept";

        var stamped = snapshot.MarkAsMigrated(definition);

        stamped.Should().BeSameAs(snapshot);
        stamped.LastMigration.Should().Be("v3");
        stamped.Data.Should().ContainKey("Title");
        MigrateNow.Snapshot(stamped.Clone(), definition).Should().BeEmpty();
    }

    [Fact]
    public void Marking_as_migrated_without_migrations_leaves_none()
    {
        var builder = new KVBindBuilder<MigrationRootNode>();
        builder.Field(x => x.Title);
        var definition = builder.Build();

        var stamped = new KVSnapshot { LastMigration = "v5" }.MarkAsMigrated(definition);

        stamped.LastMigration.Should().BeNull();
    }

    [Fact]
    public void Marking_as_migrated_rejects_null_arguments()
    {
        var builder = new KVBindBuilder<MigrationRootNode>();
        builder.Field(x => x.Title);
        var definition = builder.Build();

        var nullSnapshot = () => ((KVSnapshot)null!).MarkAsMigrated(definition);
        var nullDefinition = () => new KVSnapshot().MarkAsMigrated(null!);

        nullSnapshot.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("snapshot");
        nullDefinition.Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("definition");
    }

    // Only the order of registration counts; the ids would sort the other way round.
    [Fact]
    public void Migrations_run_in_the_order_they_are_registered_whatever_their_ids()
    {
        KVMigration[] migrations =
        [
            KVMigration.Define("zebra", m => m.Backfill(KVTarget.Root.Seg("Trace"), _ => "1")),
            KVMigration.Define("10", m => m.Backfill(KVTarget.Root.Seg("Trace"), view => view.Absolute("Trace") + "2", overwrite: true)),
            KVMigration.Define("9 with spaces/and-slash", m => m.Backfill(KVTarget.Root.Seg("Trace"), view => view.Absolute("Trace") + "3", overwrite: true)),
        ];
        var all = new KVSnapshot();
        var hadFirst = new KVSnapshot { LastMigration = "zebra" };

        MigrateNow.Snapshot(all, migrations).Select(commit => commit.MigrationId).Should().Equal("zebra", "10", "9 with spaces/and-slash");
        MigrateNow.Snapshot(hadFirst, migrations).Select(commit => commit.MigrationId).Should().Equal("10", "9 with spaces/and-slash");

        all.Data["Trace"].Value.Should().Be("123");
        hadFirst.LastMigration.Should().Be("9 with spaces/and-slash");
        MigrateNow.Snapshot(all, migrations).Should().BeEmpty("nothing is registered after the last one it had");
    }

    // Two teams release in turn: whoever comes second registers at the end, and the data that had the first gets it.
    [Fact]
    public void A_migration_added_at_the_end_runs_on_data_that_had_all_the_others()
    {
        KVMigration[] released = [KVMigration.Define("b", m => m.Backfill(KVTarget.Root.Seg("B"), _ => "b"))];
        var snapshot = new KVSnapshot();
        MigrateNow.Snapshot(snapshot, released);

        var commits = MigrateNow.Snapshot(snapshot, [.. released, KVMigration.Define("a", m => m.Backfill(KVTarget.Root.Seg("A"), _ => "a"))]);

        commits.Select(commit => commit.MigrationId).Should().Equal("a");
        snapshot.Data.Keys.Should().BeEquivalentTo("A", "B");
    }

    [Fact]
    public async Task Data_whose_last_migration_is_not_registered_is_refused_and_left_alone()
    {
        var builder = new KVBindBuilder<MigrationRootNode>();
        builder.Field(x => x.Title);
        builder.Migration("known", m => m.Remove(KVTarget.Root.Seg("Title")));
        var definition = builder.Build();
        var newer = new KVSnapshot { LastMigration = "from-a-newer-release" };
        newer.Data["Title"] = "kept";

        foreach (var act in new Action[]
                 {
                     () => MigrateNow.Snapshot(newer, definition),
                     () => MigrateNow.Snapshot(newer, []),
                     () => newer.HasPendingMigrations(definition),
                     () => MigrateNow.Draft(KVOverlay.Create(newer.Clone(), "bob"), definition.NewSnapshot(), definition),
                 })
        {
            act.Should().Throw<InvalidOperationException>().WithMessage("*'from-a-newer-release'*not registered*");
        }

        var batch = () => KVMigrator.MigrateBatchAsync([new KVMigrationSubject { Key = "x", Snapshot = newer }], definition);
        await batch.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not registered*");
        newer.Data["Title"].Value.Should().Be("kept");
    }

    [Fact]
    public void The_same_id_twice_in_a_list_is_rejected_instead_of_skipping_the_second()
    {
        KVMigration[] migrations = [KVMigration.Define("same", _ => { }), KVMigration.Define("same", _ => { })];

        var act = () => MigrateNow.Snapshot(new KVSnapshot(), migrations);

        act.Should().Throw<InvalidOperationException>().WithMessage("*'same' is already registered*");
        FluentActions.Invoking(() => KVMigration.Define(" ", _ => { })).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void HasPendingMigrations_tells_what_migrating_would_do()
    {
        var builder = new KVBindBuilder<MigrationRootNode>();
        builder.Field(x => x.Title);
        builder.Migration("first", _ => { });
        builder.Migration("second", _ => { });
        var definition = builder.Build();

        new KVSnapshot().HasPendingMigrations(definition).Should().BeTrue();
        new KVSnapshot { LastMigration = "first" }.HasPendingMigrations(definition).Should().BeTrue();
        new KVSnapshot { LastMigration = "second" }.HasPendingMigrations(definition).Should().BeFalse();
        definition.NewSnapshot().HasPendingMigrations(definition).Should().BeFalse();
    }

    [Fact]
    public void A_migration_commit_says_what_it_did()
    {
        var snapshot = new KVSnapshot();

        KVMigration[] migrations =
        [
            KVMigration.Define("2026-12-27-rename-applicant", m => m.Description("InsuredName became ApplicantName.")),
            KVMigration.Define("no-description", _ => { }),
        ];

        var commits = MigrateNow.Snapshot(snapshot, migrations);

        commits.Select(commit => commit.Title).Should().Equal("Migration: 2026-12-27-rename-applicant", "Migration: no-description");
        commits.Select(commit => commit.Description).Should().Equal("InsuredName became ApplicantName.", null);
        snapshot.LastMigration.Should().Be("no-description");
    }

    [Fact]
    public void Up_to_date_snapshot_produces_no_commits_without_running_migrations()
    {
        var builder = new KVBindBuilder<MigrationRootNode>();

        // An already-applied migration whose step would throw if it were ever executed again.
        builder.Migration("v2", m => m.Backfill(
            KVTarget.Root.Seg("X"),
            _ => throw new InvalidOperationException("applied migration must not run")));
        builder.Migration("v3", m => m.Backfill(KVTarget.Root.Seg("Y"), _ => "y"));
        var definition = builder.Build();

        // Snapshot already at the newest version: the fast path returns empty and never touches the list.
        var current = new KVSnapshot { LastMigration = "v3" };
        MigrateNow.Snapshot(current.Clone(), definition).Should().BeEmpty();

        // Snapshot one behind: only the v3 tail runs; the applied v2 step is never invoked (no throw).
        var behind = new KVSnapshot { LastMigration = "v2" };
        var commits = MigrateNow.Snapshot(behind, definition);

        commits.Select(commit => commit.MigrationId).Should().Equal("v3");
        behind.Data["Y"].Value.Should().Be("y");
        behind.LastMigration.Should().Be("v3");
    }

    [Fact]
    public void Each_pending_migration_becomes_its_own_chained_commit()
    {
        var snapshot = V1Snapshot();

        var migrations = new[]
        {
            KVMigration.Define("v2", m => m

                // Rename Category -> DamageCategory, but ONLY for DamagedItem-typed items (not VehicleItem).
                .RenameField(
                    KVTarget.Root.Seg("DamagedItems").AnyItem(ofType: "DamagedItem").Seg("Category"),
                    "DamageCategory")),
            KVMigration.Define("v3", m => m

                // A removed field, a backfilled new field, and a nested-node-subtype field rename.
                .Remove(KVTarget.Root.Seg("DamagedItems").AnyItem().Seg("LegacyNote"))
                .Backfill(KVTarget.Root.Seg("Policy").Seg("Deductible"), _ => 500m)
                .RenameField(KVTarget.Root.Seg("Claimant").OfType("PERSON").Seg("Name"), "FullName")),
        };

        var commits = MigrateNow.Snapshot(snapshot.Clone(), migrations);

        commits.Should().HaveCount(2);
        commits[0].MigrationId.Should().Be("v2");
        commits[1].MigrationId.Should().Be("v3");

        // Chained: the second continues the first.
        commits[1].PreviousCommitId.Should().Be(commits[0].CommitId);
        commits[0].PreviousCommitId.Should().Be(snapshot.LastCommitId);

        // Source snapshot is untouched until we apply.
        snapshot.LastMigration.Should().BeNull();

        var before = snapshot.Clone();
        foreach (var commit in commits)
            snapshot.Apply(commit);

        // The rename of Category hit only g1, a DamagedItem; g2 is a VehicleItem.
        InlineSnapshot.Validate(MigrationText.Changes(before, snapshot), """
            (none) → v3
            + Claimant/FullName: "Alice"
            - Claimant/Name: "Alice"
            - DamagedItems/g1/Category: "structural"
            + DamagedItems/g1/DamageCategory: "structural"
            - DamagedItems/g1/LegacyNote: "old"
            + Policy/Deductible: 500 (Decimal)
            """);
    }

    [Fact]
    public void RenameSegment_rewrites_the_whole_subtree_carrying_item_ids()
    {
        var snapshot = V1Snapshot();

        var migration = KVMigration.Define("v2", m => m.RenameSegment("DamagedItems", "Damages"));

        MigrateNow.Snapshot(snapshot, new[] { migration });

        InlineSnapshot.Validate(MigrationText.Changes(V1Snapshot(), snapshot), """
            (none) → v2
            - DamagedItems/$items: ["g1","g2"]
            - DamagedItems/g1/$type: "DamagedItem"
            - DamagedItems/g1/Category: "structural"
            - DamagedItems/g1/LegacyNote: "old"
            - DamagedItems/g2/$type: "VehicleItem"
            - DamagedItems/g2/Category: "mechanical"
            + Damages/$items: ["g1","g2"]
            + Damages/g1/$type: "DamagedItem"
            + Damages/g1/Category: "structural"
            + Damages/g1/LegacyNote: "old"
            + Damages/g2/$type: "VehicleItem"
            + Damages/g2/Category: "mechanical"
            """);
    }

    [Fact]
    public void A_noop_backfill_still_produces_a_commit_so_it_counts_as_done()
    {
        var snapshot = V1Snapshot();

        // Status is already "draft" and we don't overwrite, so the delta is empty — but it must not run again.
        var migration = KVMigration.Define("v2", m => m
            .Backfill(KVTarget.Root.Seg("Status"), _ => "draft"));

        var commits = MigrateNow.Snapshot(snapshot.Clone(), new[] { migration });

        commits.Should().HaveCount(1);
        commits[0].Changes.Should().BeEmpty();
        commits[0].MigrationId.Should().Be("v2");

        snapshot.Apply(commits[0]);
        snapshot.LastMigration.Should().Be("v2");
    }

    [Fact]
    public void Already_applied_migrations_are_skipped()
    {
        var snapshot = V1Snapshot();
        snapshot.LastMigration = "v1";

        var migrations = new[]
        {
            KVMigration.Define("v1", m => m.Remove(KVTarget.Root.Seg("ClaimNumber"))), // already applied
            KVMigration.Define("v2", m => m.Backfill(KVTarget.Root.Seg("Priority"), _ => "medium")),
        };

        var commits = MigrateNow.Snapshot(snapshot.Clone(), migrations);

        commits.Should().HaveCount(1);
        commits[0].MigrationId.Should().Be("v2");
    }

    // A v1-shaped claim: a polymorphic damaged-items collection and a polymorphic Claimant nested node.
    private static KVSnapshot V1Snapshot()
    {
        var snapshot = new KVSnapshot { LastCommitId = Guid.NewGuid() };
        snapshot.Data["ClaimNumber"] = "C-1";
        snapshot.Data["Status"] = "draft";
        snapshot.Data["DamagedItems/$items"] = KVValue.FromObject(new[] { "g1", "g2" });
        snapshot.Data["DamagedItems/g1/$type"] = "DamagedItem";
        snapshot.Data["DamagedItems/g1/Category"] = "structural";
        snapshot.Data["DamagedItems/g1/LegacyNote"] = "old";
        snapshot.Data["DamagedItems/g2/$type"] = "VehicleItem";
        snapshot.Data["DamagedItems/g2/Category"] = "mechanical";
        snapshot.Data["Claimant/$type"] = "PERSON";
        snapshot.Data["Claimant/Name"] = "Alice";
        return snapshot;
    }

    private static KVNodeDefinition Registered(params KVMigration[] migrations)
    {
        var definition = new KVNodeDefinition { SubSegmentPath = string.Empty };
        definition.Migrations.AddRange(migrations);
        return definition;
    }

    // Three commits: the first creates the aggregate.
    private static (KVSnapshot Snapshot, List<KVCommit> Commits) Created(KVNodeDefinition definition)
    {
        var snapshot = definition.NewSnapshot();
        var commits = new List<KVCommit>();
        for (var i = 1; i <= 3; i++)
        {
            var overlay = KVOverlay.Create(snapshot, i == 1 ? "ann" : "bob");
            overlay.Set("Title", new KVValue<string>($"v{i}"));
            commits.Add(overlay.ToCommit(new DateTimeOffset(2027, 1, i, 0, 0, 0, TimeSpan.Zero)));
            snapshot.Apply(commits[^1]);
        }

        return (snapshot, commits);
    }

    // As a database returns them: from JSON, and in any order.
    private static IEnumerable<KVCommit> Stored(IEnumerable<KVCommit> commits) =>
        commits.Reverse().Select(commit => System.Text.Json.JsonSerializer.Deserialize<KVCommit>(System.Text.Json.JsonSerializer.Serialize(commit))!);

    private sealed class MigrationRootNode : KVRootNode
    {
        public string? Title
        {
            get => this.GetField<string?>("Title");
            set => this.SetField("Title", value);
        }
    }
}
