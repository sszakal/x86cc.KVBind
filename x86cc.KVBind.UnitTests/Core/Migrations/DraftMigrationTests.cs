using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;
using static x86cc.KVBind.UnitTests.Core.Migrations.DraftMigrationFixture;

namespace x86cc.KVBind.UnitTests.Core.Migrations;

// A draft is its base snapshot (immutable, a past commit) plus pending changes in that base's layout.
// KVMigrator.RebaseDraft moves it onto the aggregate's migrated head: the draft's changes are migrated and
// merged with whatever else the head holds (other users' commits and the migration commits), conflicts
// resolved with the requested side.
public class DraftMigrationTests
{
    private static readonly KVMigration RenameOwner = KVMigration.Define("v2", m => m.RenameSegment("Owner", "Org/Name"));

    // The user's decisions are in the draft; a service that is down for a moment must not cost them.
    [Fact]
    public async Task WhenAMigrationFails_TheDraftsRebaseGoesOn_AndItCanBeTriedAgain()
    {
        var isDown = true;
        var migration = KVMigration.Define("m1", m => m
            .Prepare((_, _) => isDown ? throw new TimeoutException() : Task.FromResult<object?>(null))
            .Backfill(KVTarget.Root.Seg("Added"), _ => "new"));
        var committed = new KVSnapshot { Data = new KVDictionary { ["Title"] = "base", ["Note"] = "base" } };
        var draft = KVOverlay.Create(committed.Clone(), "ann");
        draft.Set("Title", new KVValue<string>("mine"));
        draft.Set("Note", new KVValue<string>("mine"));
        var upstream = KVOverlay.Create(committed, "bob");
        upstream.Set("Title", new KVValue<string>("theirs"));
        upstream.Set("Note", new KVValue<string>("theirs"));
        var commit = upstream.ToCommit(DateTimeOffset.UtcNow);
        var head = committed.Clone();
        head.Apply(commit);
        draft.BeginRebase(head, [commit]);
        draft.ResolveConflict("Title", KVConflictResolution.Ours);
        isDown = false;
        MigrateNow.Snapshot(head, [migration]);
        isDown = true;

        await ((Func<Task>)(() => KVMigrator.RebaseDraftsAsync([new KVDraftMigrationSubject { Key = 1, Draft = draft, Head = head }], [migration]))).Should().ThrowAsync<TimeoutException>();

        draft.IsRebasing.Should().BeTrue();
        draft.Conflicts.Select(conflict => $"{conflict.Path} {conflict.Resolution}").Should().Equal("Note Unresolved", "Title Ours");
        draft.ResolveConflict("Note", KVConflictResolution.Theirs);

        isDown = false;
        var result = MigrateNow.Draft(draft, head, [migration]);
        result.AbandonedRebase.Should().BeTrue("the decisions were made in the old layout");
        draft.IsRebasing.Should().BeFalse();
        draft.TryGet("Added", out _).Should().BeTrue();
    }

    [Fact]
    public void A_draft_on_the_pre_migration_head_lands_on_the_migrated_head_with_its_edits_in_the_new_layout()
    {
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("Owner", "Bob's");
        draft.Set("Kennels/k1/Occupant/Name", "Tom");
        var migrations = new[]
        {
            KVMigration.Define("v2", m => m
                .RenameSegment("Owner", "Org/Name")
                .RenameNode(KVTarget.Root.Seg("Kennels").AnyItem().Seg("Occupant"), "Pet")),
        };
        var head = Migrated(committed, migrations);

        var result = MigrateNow.Draft(draft, head, migrations);

        draft.BaseCommitId.Should().Be(head.LastCommitId);

        // Renamed edits are carried, not reported as removed.
        InlineSnapshot.Validate(MigrationText.Draft(result, draft), """
            Rebased: (none) → v2
            Data:
              Contact/Phone: "555-0100"
              Kennels/$items: ["k1","k2"]
              Kennels/k1/Code: "K1"
              Kennels/k1/Pet/$type: "CAT"
              Kennels/k1/Pet/Name: "Tom"
              Kennels/k2/Code: "K2"
              Kennels/k2/Pet/$type: "DOG"
              Kennels/k2/Pet/Name: "Rex"
              LegacyFlag: "obsolete"
              Org/Name: "Bob's"
            Draft:
              Kennels/k1/Pet/Name: "Tom"
              Org/Name: "Bob's"
            """);
    }

    [Fact]
    public void The_draft_base_is_never_modified()
    {
        var committed = ShelterV1();
        var draftBase = committed.Clone();
        var draft = KVOverlay.Create(draftBase, "bob");
        draft.Set("Owner", "Bob's");
        var head = Migrated(committed, [RenameOwner]);

        MigrateNow.Draft(draft, head, [RenameOwner]);

        draftBase.LastMigration.Should().BeNull();
        draftBase.Data["Owner"].Value.Should().Be("Acme");
        draftBase.Data.Should().NotContainKey("Org/Name");
        head.Data["Org/Name"].Value.Should().Be("Acme", "the head is only read");
    }

    // User A and user B branch off the same snapshot; A commits, then a deployment migrates the aggregate.
    // B's draft is two commits behind (A's edit and the migration).
    [Fact]
    public void Another_users_commit_and_a_migration_are_merged_in_one_go_and_theirs_wins_conflicts()
    {
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("Owner", "Bob's");
        draft.Set("Kennels/k2/Code", "Bob's code");

        CommitAs(committed, "alice", a =>
        {
            a.Set("Owner", "Alice's");
            a.Set("Contact/Phone", "555-0199");
        });
        var head = Migrated(committed, [RenameOwner]);

        var result = MigrateNow.Draft(draft, head, [RenameOwner]);

        draft.BaseCommitId.Should().Be(head.LastCommitId);

        // The committed state takes precedence; edits that do not conflict survive.
        InlineSnapshot.Validate(MigrationText.Draft(result, draft), """
            Rebased: (none) → v2
            Org/Name: Value (conflict, Theirs)
              base:   "Acme"
              theirs: "Alice's"
              mine:   "Bob's"
            Data:
              Contact/Phone: "555-0199"
              Kennels/$items: ["k1","k2"]
              Kennels/k1/Code: "K1"
              Kennels/k1/Occupant/$type: "CAT"
              Kennels/k1/Occupant/Name: "Felix"
              Kennels/k2/Code: "Bob's code"
              Kennels/k2/Occupant/$type: "DOG"
              Kennels/k2/Occupant/Name: "Rex"
              LegacyFlag: "obsolete"
              Org/Name: "Alice's"
            Draft:
              Kennels/k2/Code: "Bob's code"
            """);
    }

    // Element changes to an array that combine cleanly keep both sides, whatever onConflict says, and are not
    // reported: nothing of the draft's edit is lost. Two identical edits are not reported either.
    [Theory]
    [InlineData(KVConflictResolution.Theirs)]
    [InlineData(KVConflictResolution.Ours)]
    public void Array_element_changes_that_combine_keep_both_sides_and_are_not_reported(KVConflictResolution onConflict)
    {
        var committed = ShelterV1();
        committed.Data["Tags"] = KVValue.FromObject(new[] { "a", "b" });
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("Tags", KVValue.FromObject(new[] { "b", "c" }));
        draft.Set("Contact/Phone", "555-0123");
        CommitAs(committed, "alice", a =>
        {
            a.Set("Tags", KVValue.FromObject(new[] { "a", "b", "d" }));
            a.Set("Contact/Phone", "555-0123");
        });
        var head = Migrated(committed, [RenameOwner]);

        var result = MigrateNow.Draft(draft, head, [RenameOwner], onConflict);

        Read(draft, "Tags").Should().BeEquivalentTo(new[] { "b", "d", "c" }, options => options.WithStrictOrdering());
        Read(draft, "Contact/Phone").Should().Be("555-0123");
        result.ResolvedConflicts.Should().BeEmpty();
    }

    [Fact]
    public void Conflicts_can_be_resolved_for_the_draft_instead()
    {
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("Owner", "Bob's");
        CommitAs(committed, "alice", a => a.Set("Owner", "Alice's"));
        var head = Migrated(committed, [RenameOwner]);

        var result = MigrateNow.Draft(draft, head, [RenameOwner], KVConflictResolution.Ours);

        InlineSnapshot.Validate(MigrationText.Draft(result, draft), """
            Rebased: (none) → v2
            Org/Name: Value (conflict, Ours)
              base:   "Acme"
              theirs: "Alice's"
              mine:   "Bob's"
            Data:
              Contact/Phone: "555-0100"
              Kennels/$items: ["k1","k2"]
              Kennels/k1/Code: "K1"
              Kennels/k1/Occupant/$type: "CAT"
              Kennels/k1/Occupant/Name: "Felix"
              Kennels/k2/Code: "K2"
              Kennels/k2/Occupant/$type: "DOG"
              Kennels/k2/Occupant/Name: "Rex"
              LegacyFlag: "obsolete"
              Org/Name: "Bob's"
            Draft:
              Org/Name: "Bob's"
            """);
    }

    // Replaying A's old-layout commit onto a migrated base would lose this deletion: the base no longer has
    // "Owner", and the migration found nothing to rename. Comparing against the head catches it.
    [Fact]
    public void Another_user_deleting_a_field_that_the_migration_renames_is_a_conflict()
    {
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("Owner", "Bob's");
        CommitAs(committed, "alice", a => a.Remove("Owner"));
        var head = Migrated(committed, [RenameOwner]);

        var result = MigrateNow.Draft(draft, head, [RenameOwner]);

        head.Data.Should().NotContainKey("Org/Name");

        // The head no longer holds the field, and the deletion was committed first.
        InlineSnapshot.Validate(MigrationText.Draft(result, draft), """
            Rebased: (none) → v2
            Org/Name: Value (conflict, Theirs)
              base:   "Acme"
              theirs: (none)
              mine:   "Bob's"
            Data:
              Contact/Phone: "555-0100"
              Kennels/$items: ["k1","k2"]
              Kennels/k1/Code: "K1"
              Kennels/k1/Occupant/$type: "CAT"
              Kennels/k1/Occupant/Name: "Felix"
              Kennels/k2/Code: "K2"
              Kennels/k2/Occupant/$type: "DOG"
              Kennels/k2/Occupant/Name: "Rex"
              LegacyFlag: "obsolete"
            Draft:
            """);
    }

    [Fact]
    public void A_draft_edit_that_a_migration_removes_is_reported()
    {
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("LegacyFlag", "mine");
        draft.Set("Owner", "Bob's");
        var migrations = new[] { KVMigration.Define("v2", m => m.Remove(KVTarget.Root.Seg("LegacyFlag"))) };
        var head = Migrated(committed, migrations);

        var result = MigrateNow.Draft(draft, head, migrations);

        InlineSnapshot.Validate(MigrationText.Draft(result, draft), """
            Rebased: (none) → v2
            Removed by v2: LegacyFlag: "mine"
            Data:
              Contact/Phone: "555-0100"
              Kennels/$items: ["k1","k2"]
              Kennels/k1/Code: "K1"
              Kennels/k1/Occupant/$type: "CAT"
              Kennels/k1/Occupant/Name: "Felix"
              Kennels/k2/Code: "K2"
              Kennels/k2/Occupant/$type: "DOG"
              Kennels/k2/Occupant/Name: "Rex"
              Owner: "Bob's"
            Draft:
              Owner: "Bob's"
            """);
    }

    [Fact]
    public void An_item_the_draft_added_is_migrated_too()
    {
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("Kennels/$items", KVValue.FromObject(new[] { "k1", "k2", "k3" }));
        draft.Set("Kennels/k3/Code", "K3");
        draft.Set("Kennels/k3/Occupant/$type", Dog);
        draft.Set("Kennels/k3/Occupant/Name", "Bolt");
        var migrations = new[]
        {
            KVMigration.Define("v2", m => m.Backfill(
                KVTarget.Root.Seg("Kennels").AnyItem().Seg("Occupant").Seg("Vaccinated"), _ => true)),
        };
        var head = Migrated(committed, migrations);

        var result = MigrateNow.Draft(draft, head, migrations);

        // Only the added item is in the draft: the head already holds the backfill for committed items.
        InlineSnapshot.Validate(MigrationText.Draft(result, draft), """
            Rebased: (none) → v2
            Data:
              Contact/Phone: "555-0100"
              Kennels/$items: ["k1","k2","k3"]
              Kennels/k1/Code: "K1"
              Kennels/k1/Occupant/$type: "CAT"
              Kennels/k1/Occupant/Name: "Felix"
              Kennels/k1/Occupant/Vaccinated: true
              Kennels/k2/Code: "K2"
              Kennels/k2/Occupant/$type: "DOG"
              Kennels/k2/Occupant/Name: "Rex"
              Kennels/k2/Occupant/Vaccinated: true
              Kennels/k3/Code: "K3"
              Kennels/k3/Occupant/$type: "DOG"
              Kennels/k3/Occupant/Name: "Bolt"
              Kennels/k3/Occupant/Vaccinated: true
              LegacyFlag: "obsolete"
              Owner: "Acme"
            Draft:
              Kennels/$items: ["k1","k2","k3"]
              Kennels/k3/Code: "K3"
              Kennels/k3/Occupant/$type: "DOG"
              Kennels/k3/Occupant/Name: "Bolt"
              Kennels/k3/Occupant/Vaccinated: true
            """);
    }

    [Fact]
    public void An_item_the_draft_removed_stays_removed_as_one_tombstone()
    {
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Remove("Kennels/k2");
        draft.Set("Kennels/$items", KVValue.FromObject(new[] { "k1" }));
        var migrations = new[]
        {
            KVMigration.Define("v2", m => m.RenameNode(KVTarget.Root.Seg("Kennels").AnyItem().Seg("Occupant"), "Pet")),
        };
        var head = Migrated(committed, migrations);

        var result = MigrateNow.Draft(draft, head, migrations);

        InlineSnapshot.Validate(MigrationText.Draft(result, draft), """
            Rebased: (none) → v2
            Data:
              Contact/Phone: "555-0100"
              Kennels/$items: ["k1"]
              Kennels/k1/Code: "K1"
              Kennels/k1/Pet/$type: "CAT"
              Kennels/k1/Pet/Name: "Felix"
              LegacyFlag: "obsolete"
              Owner: "Acme"
            Draft:
              Kennels/$items: ["k1"]
              Kennels/k2: (deleted)
            """);
    }

    [Fact]
    public void Chained_migrations_see_the_drafts_values_in_each_intermediate_layout()
    {
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("Owner", "Bob's");
        var migrations = new[]
        {
            RenameOwner,
            KVMigration.Define("v3", m => m.Backfill(
                KVTarget.Root.Seg("Org").Seg("Display"), view => view.Sibling("Name") + "!", overwrite: true)),
        };
        var head = Migrated(committed, migrations);

        var result = MigrateNow.Draft(draft, head, migrations);

        head.Data["Org/Display"].Value.Should().Be("Acme!");

        InlineSnapshot.Validate(MigrationText.Draft(result, draft), """
            Rebased: (none) → v3
            Data:
              Contact/Phone: "555-0100"
              Kennels/$items: ["k1","k2"]
              Kennels/k1/Code: "K1"
              Kennels/k1/Occupant/$type: "CAT"
              Kennels/k1/Occupant/Name: "Felix"
              Kennels/k2/Code: "K2"
              Kennels/k2/Occupant/$type: "DOG"
              Kennels/k2/Occupant/Name: "Rex"
              LegacyFlag: "obsolete"
              Org/Display: "Bob's!"
              Org/Name: "Bob's"
            Draft:
              Org/Display: "Bob's!"
              Org/Name: "Bob's"
            """);
    }

    [Fact]
    public void Committing_the_migrated_draft_continues_the_head()
    {
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("Owner", "Bob's");
        var head = Migrated(committed, [RenameOwner]);

        MigrateNow.Draft(draft, head, [RenameOwner]);
        head.Apply(draft.ToCommit(DateTimeOffset.UtcNow));

        head.Data["Org/Name"].Value.Should().Be("Bob's");
        head.Data.Should().NotContainKey("Owner");
    }

    [Fact]
    public void A_draft_already_at_the_heads_schema_version_is_left_alone()
    {
        var committed = ShelterV1();
        var head = Migrated(committed, [RenameOwner]);
        var draftBase = head.Clone();
        var draft = KVOverlay.Create(draftBase, "bob");
        draft.Set("Org/Name", "Bob's");
        CommitAs(head, "alice", a => a.Set("Contact/Phone", "555-0199"));

        var result = MigrateNow.Draft(draft, head, [RenameOwner]);

        result.Outcome.Should().Be(KVDraftMigrationOutcome.AlreadyCurrent);
        draft.Snapshot.Should().BeSameAs(draftBase, "catching up on ordinary commits is the interactive rebase");
        draft.Changes.Keys.Should().Equal("Org/Name");
    }

    [Fact]
    public void A_rebase_in_progress_from_the_old_layout_is_abandoned_and_redone()
    {
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("Owner", "Bob's");
        var aliceCommit = CommitAs(committed, "alice", a => a.Set("Owner", "Alice's"));
        draft.BeginRebase(committed, [aliceCommit]).Should().Be(KVRebaseOutcome.HasUnresolvedConflicts);
        var head = Migrated(committed, [RenameOwner]);

        var result = MigrateNow.Draft(draft, head, [RenameOwner]);

        draft.BaseCommitId.Should().Be(head.LastCommitId);

        InlineSnapshot.Validate(MigrationText.Draft(result, draft), """
            Rebased: (none) → v2
            Abandoned a rebase in progress
            Org/Name: Value (conflict, Theirs)
              base:   "Acme"
              theirs: "Alice's"
              mine:   "Bob's"
            Data:
              Contact/Phone: "555-0100"
              Kennels/$items: ["k1","k2"]
              Kennels/k1/Code: "K1"
              Kennels/k1/Occupant/$type: "CAT"
              Kennels/k1/Occupant/Name: "Felix"
              Kennels/k2/Code: "K2"
              Kennels/k2/Occupant/$type: "DOG"
              Kennels/k2/Occupant/Name: "Rex"
              LegacyFlag: "obsolete"
              Org/Name: "Alice's"
            Draft:
            """);
    }

    [Fact]
    public void The_head_must_be_migrated_first()
    {
        var definition = ShelterDefinition();
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");

        var act = () => MigrateNow.Draft(draft, committed, definition);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Migrate the snapshot first*");
    }

    [Fact]
    public void A_draft_newer_than_the_head_is_rejected()
    {
        var committed = ShelterV1();
        var draft = KVOverlay.Create(Migrated(committed, [RenameOwner]), "bob");

        var act = () => MigrateNow.Draft(draft, committed, [RenameOwner]);

        act.Should().Throw<InvalidOperationException>().WithMessage("*'v2'*head*has not had yet*");
    }

    [Fact]
    public void Only_ours_or_theirs_can_resolve_conflicts()
    {
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        var head = Migrated(committed, [RenameOwner]);

        var act = () => MigrateNow.Draft(draft, head, [RenameOwner], KVConflictResolution.Both);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void The_registered_migrations_are_used_with_a_definition()
    {
        var definition = ShelterDefinition();
        var committed = ShelterV1();
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("Owner", "Bob's");
        var head = committed.Clone();
        MigrateNow.Snapshot(head, definition);

        var result = MigrateNow.Draft(draft, head, definition);

        result.Outcome.Should().Be(KVDraftMigrationOutcome.Rebased);
        Read(draft, "Org/Name").Should().Be("Bob's");
    }

    [Fact]
    public async Task A_batch_runs_each_prepare_once_over_the_drafts_that_need_it()
    {
        var calls = new List<IReadOnlyList<object>>();
        var ownersSeen = new List<object?>();
        var migrations = new[]
        {
            KVMigration.Define("v2", m => m
                .Prepare((subset, _) =>
                {
                    calls.Add(subset.Select(subject => subject.Key).ToList());
                    ownersSeen.AddRange(subset.Select(subject => subject.Snapshot.Data["Owner"].Value));
                    return Task.FromResult<object?>(subset.ToDictionary(
                        subject => subject.Key,
                        subject => "Region of " + subject.Snapshot.Data["Owner"].Value));
                })
                .Backfill(KVTarget.Root.Seg("Region"), view => view.Context.PreparedAs<Dictionary<object, string>>()[view.Context.Key])),
        };

        var first = ShelterV1();
        var firstDraft = KVOverlay.Create(first.Clone(), "bob");
        firstDraft.Set("Owner", "Bob's");
        var second = ShelterV1();
        var secondDraft = KVOverlay.Create(second.Clone(), "carol");
        var current = MigratedWithContext(ShelterV1(), migrations, "current");
        var currentDraft = KVOverlay.Create(current.Clone(), "dave");

        var firstHead = MigratedWithContext(first, migrations, "first");
        var secondHead = MigratedWithContext(second, migrations, "second");
        calls.Clear(); // the heads' own migrations called it too
        ownersSeen.Clear();

        var results = await KVMigrator.RebaseDraftsAsync(
            [
                new KVDraftMigrationSubject { Key = "first", Draft = firstDraft, Head = firstHead },
                new KVDraftMigrationSubject { Key = "second", Draft = secondDraft, Head = secondHead },
                new KVDraftMigrationSubject { Key = "current", Draft = currentDraft, Head = current },
            ],
            migrations);

        calls.Should().ContainSingle().Which.Should().Equal("first", "second");
        results.Select(result => result.Key).Should().Equal("first", "second", "current");
        results[2].Outcome.Should().Be(KVDraftMigrationOutcome.AlreadyCurrent);
        ownersSeen.Should().Equal(["Bob's", "Acme"], "the prepare phase sees each draft's view");
        Read(firstDraft, "Region").Should().Be("Region of Acme", "base and draft share the prepared data, so the head's value stands");
        Read(secondDraft, "Region").Should().Be("Region of Acme");
        firstDraft.BaseCommitId.Should().Be(firstHead.LastCommitId);
    }

    [Fact]
    public void A_child_draft_never_migrates_its_inherited_members()
    {
        var builder = new KVBindBuilder<x86cc.KVBind.UnitTests.Core.Inheritance.Contract>();
        builder.Field(x => x.Reference);
        builder.Field(x => x.MasterTerms, f => f.Inherited());
        builder.Migration("v2", m => m
            .Backfill(KVTarget.Root.Seg("MasterTerms"), _ => "MIGRATED-TERMS")
            .Backfill(KVTarget.Root.Seg("Reference"), _ => "MIGRATED-REF"));
        var definition = builder.Build();

        var committed = new KVSnapshot { LastCommitId = Guid.NewGuid() };
        committed.Data["$parent"] = KVValue.FromObject(true);
        var draft = KVOverlay.Create(committed.Clone(), "bob");
        draft.Set("Reference", "Bob's");
        var head = committed.Clone();
        MigrateNow.Snapshot(head, definition);

        var result = MigrateNow.Draft(draft, head, definition);

        // The draft's own value is kept, not overwritten by a non-overwriting backfill.
        InlineSnapshot.Validate(MigrationText.Draft(result, draft), """
            Rebased: (none) → v2
            Data:
              $parent: true
              Reference: "Bob's"
            Draft:
              Reference: "Bob's"
            """);
    }

    [Fact]
    public void A_wildcard_never_matches_a_collections_reserved_items_key()
    {
        var snapshot = ShelterV1();

        var vaccinated = KVTarget.Root.Seg("Kennels").AnyItem().Seg("Occupant").Seg("Vaccinated");
        MigrateNow.Snapshot(snapshot, [KVMigration.Define("v2", m => m.Backfill(vaccinated, _ => true))]);

        snapshot.Data.Keys.Should().NotContain(key => key.StartsWith("Kennels/$items/"));
        snapshot.Data["Kennels/k1/Occupant/Vaccinated"].Value.Should().Be(true);
    }

    private static KVNodeDefinition ShelterDefinition()
    {
        var builder = new KVBindBuilder<ShelterRoot>();
        builder.Field(x => x.Owner);
        builder.Migration("v2", m => m.RenameSegment("Owner", "Org/Name"));
        return builder.Build();
    }
}
