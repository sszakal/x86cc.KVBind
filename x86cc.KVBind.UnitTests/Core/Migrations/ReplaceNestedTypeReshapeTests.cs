using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Migrations;

public class ReplaceNestedTypeReshapeTests
{
    private const string Cat = "CAT";
    private const string Dog = "DOG";

    private static readonly KVTarget CatOccupant = KVTarget.Root.Seg("Kennels").AnyItem().Seg("Occupant").OfType(Cat);

    [Fact]
    public void Rename_carries_the_value_to_the_new_field_and_removes_the_old_one()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r.Rename("Whiskers", "Fur"));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            + Kennels/k1/Occupant/Fur: 12
            - Kennels/k1/Occupant/Whiskers: 12
            """);
    }

    [Fact]
    public void Rename_of_an_absent_field_changes_nothing_but_the_type()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r.Rename("Missing", "Fur"));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            """);
    }

    [Fact]
    public void Rename_of_a_subtree_moves_every_leaf_beneath_it()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r.Rename("Tags", "Labels"));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            + Kennels/k1/Occupant/Labels/First: "indoor"
            + Kennels/k1/Occupant/Labels/Second: "shy"
            - Kennels/k1/Occupant/Tags/First: "indoor"
            - Kennels/k1/Occupant/Tags/Second: "shy"
            """);
    }

    [Fact]
    public void Rename_does_not_touch_a_field_that_merely_shares_the_prefix()
    {
        var s = Shelter();
        s.Data["Kennels/k1/Occupant/TagsCount"] = KVValue.FromObject(2);

        var before = s.Clone();
        Reshape(s, r => r.Rename("Tags", "Labels"));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            + Kennels/k1/Occupant/Labels/First: "indoor"
            + Kennels/k1/Occupant/Labels/Second: "shy"
            - Kennels/k1/Occupant/Tags/First: "indoor"
            - Kennels/k1/Occupant/Tags/Second: "shy"
            """);
    }

    [Fact]
    public void Rename_onto_a_field_that_already_holds_data_throws()
    {
        var s = Shelter();

        var act = () => Reshape(s, r => r.Rename("Whiskers", "Name"));

        act.Should().Throw<InvalidOperationException>().WithMessage("*destination already holds data*");
        V(s, "Kennels/k1/Occupant/$type").Should().Be(Cat);
        V(s, "Kennels/k1/Occupant/Name").Should().Be("Felix");
    }

    [Fact]
    public void Rename_onto_a_dropped_destination_succeeds()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r
            .Drop("Name")
            .Rename("Whiskers", "Name"));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            ~ Kennels/k1/Occupant/Name: "Felix" → 12
            - Kennels/k1/Occupant/Whiskers: 12
            """);
    }

    [Fact]
    public void Rename_to_the_same_name_changes_nothing()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r.Rename("Name", "Name"));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            """);
    }

    [Fact]
    public void Drop_of_a_subtree_removes_every_leaf_beneath_it()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r.Drop("Tags"));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            - Kennels/k1/Occupant/Tags/First: "indoor"
            - Kennels/k1/Occupant/Tags/Second: "shy"
            """);
    }

    [Fact]
    public void Drop_of_an_absent_path_writes_nothing()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r.Drop("Missing"));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            """);
    }

    [Fact]
    public void Set_without_overwrite_keeps_an_existing_value_and_fills_an_absent_one()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r
            .Set("Name", _ => "Renamed", overwrite: false)
            .Set("Breed", _ => "unknown", overwrite: false));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            + Kennels/k1/Occupant/Breed: "unknown"
            """);
    }

    [Fact]
    public void Set_with_overwrite_replaces_the_value_and_null_removes_it()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r
            .Set("Name", _ => "Rex")
            .Set("Whiskers", _ => null));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            ~ Kennels/k1/Occupant/Name: "Felix" → "Rex"
            - Kennels/k1/Occupant/Whiskers: 12
            """);
    }

    [Fact]
    public void Set_with_overwrite_to_the_identical_value_leaves_it_in_place()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r.Set("Name", _ => "Felix"));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            """);
    }

    [Fact]
    public void Set_without_overwrite_after_a_rename_keeps_the_renamed_value()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r
            .Rename("Whiskers", "Fur")
            .Set("Fur", _ => 0, overwrite: false));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            + Kennels/k1/Occupant/Fur: 12
            - Kennels/k1/Occupant/Whiskers: 12
            """);
    }

    [Fact]
    public void Rename_after_a_set_carries_the_newly_set_value()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r
            .Set("Name", _ => "Rex")
            .Rename("Name", "Alias"));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            + Kennels/k1/Occupant/Alias: "Rex"
            - Kennels/k1/Occupant/Name: "Felix"
            """);
    }

    [Fact]
    public void Set_after_a_drop_of_its_parent_recreates_only_that_leaf()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r
            .Drop("Tags")
            .Set("Tags/First", _ => "outdoor", overwrite: false));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            ~ Kennels/k1/Occupant/Tags/First: "indoor" → "outdoor"
            - Kennels/k1/Occupant/Tags/Second: "shy"
            """);
    }

    [Fact]
    public void Drop_after_a_set_removes_the_newly_set_value()
    {
        var s = Shelter();

        var before = s.Clone();
        Reshape(s, r => r
            .Set("Breed", _ => "unknown")
            .Drop("Breed"));

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            """);
    }

    private static void Reshape(KVSnapshot snapshot, Action<KVNodeReshapeBuilder> reshape)
        => MigrateNow.Snapshot(snapshot, new[] { KVMigration.Define("v2", m => m.ReplaceNestedType(CatOccupant, Dog, reshape)) });

    private static KVSnapshot Shelter()
    {
        var snapshot = new KVSnapshot { LastCommitId = Guid.NewGuid() };
        snapshot.Data["Kennels/$items"] = KVValue.FromObject(new[] { "k1" });
        snapshot.Data["Kennels/k1/Occupant/$type"] = Cat;
        snapshot.Data["Kennels/k1/Occupant/Name"] = "Felix";
        snapshot.Data["Kennels/k1/Occupant/Whiskers"] = KVValue.FromObject(12);
        snapshot.Data["Kennels/k1/Occupant/Tags/First"] = "indoor";
        snapshot.Data["Kennels/k1/Occupant/Tags/Second"] = "shy";
        return snapshot;
    }

    private static object? V(KVSnapshot s, string path) => s.Data.TryGetValue(path, out var v) ? v?.Value : null;
}
