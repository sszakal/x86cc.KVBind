using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Migrations;

// Covers every migration scenario from the design discussion against a model with a collection whose items
// each hold a polymorphic nested node (Animal base → Cat / Dog).
//
//   ShelterRoot
//     Owner            (root field)
//     LegacyFlag       (root field, slated for removal)
//     Contact          (field group) → Phone
//     Kennels          (collection)
//       {id}/Code      (item field)
//       {id}/Occupant  (nested node: AnimalNode → CatNode | DogNode)
//                        Name      — common to both types
//                        Whiskers  — Cat only
//                        Breed     — Dog only
public class MigrationScenarioTests
{
    private const string Cat = "CAT";

    private const string Dog = "DOG";

    // ── Scenario: field removed ───────────────────────────────────────────────
    [Fact]
    public void Field_removed()
    {
        var s = ShelterV1();

        var before = s.Clone();
        MigrateNow.Snapshot(s, new[] { KVMigration.Define("v2", m => m.Remove(KVTarget.Root.Seg("LegacyFlag"))) });

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            - LegacyFlag: "obsolete"
            """);
    }

    // ── Scenario: field added + backfill (a new field with no backfill needs no migration) ────
    [Fact]
    public void Field_added_with_backfill()
    {
        var s = ShelterV1();

        var before = s.Clone();
        MigrateNow.Snapshot(s, new[] { KVMigration.Define("v2", m => m.Backfill(KVTarget.Root.Seg("Region"), _ => "EU")) });

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            + Region: "EU"
            """);
    }

    // ── Scenario: field moved to a different parent (/Owner → /Org/Name) ──────
    [Fact]
    public void Field_moved_to_a_new_path()
    {
        var s = ShelterV1();

        var before = s.Clone();
        MigrateNow.Snapshot(s, new[] { KVMigration.Define("v2", m => m.RenameSegment("Owner", "Org/Name")) });

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            + Org/Name: "Acme"
            - Owner: "Acme"
            """);
    }

    // ── Scenario: field-group key renamed (Contact → ContactInfo) ─────────────
    [Fact]
    public void Field_group_key_renamed()
    {
        var s = ShelterV1();

        var before = s.Clone();
        MigrateNow.Snapshot(s, new[] { KVMigration.Define("v2", m => m.RenameSegment("Contact", "ContactInfo")) });

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            - Contact/Phone: "555-0100"
            + ContactInfo/Phone: "555-0100"
            """);
    }

    // ── Scenario: collection key renamed (Kennels → Cages), carrying $items + items + nested nodes ──
    [Fact]
    public void Collection_key_renamed()
    {
        var s = ShelterV1();

        var before = s.Clone();
        MigrateNow.Snapshot(s, new[] { KVMigration.Define("v2", m => m.RenameSegment("Kennels", "Cages")) });

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            + Cages/$items: ["k1","k2"]
            + Cages/k1/Code: "K1"
            + Cages/k1/Occupant/$type: "CAT"
            + Cages/k1/Occupant/Name: "Felix"
            + Cages/k1/Occupant/Whiskers: 12
            + Cages/k2/Code: "K2"
            + Cages/k2/Occupant/$type: "DOG"
            + Cages/k2/Occupant/Breed: "lab"
            + Cages/k2/Occupant/Name: "Rex"
            - Kennels/$items: ["k1","k2"]
            - Kennels/k1/Code: "K1"
            - Kennels/k1/Occupant/$type: "CAT"
            - Kennels/k1/Occupant/Name: "Felix"
            - Kennels/k1/Occupant/Whiskers: 12
            - Kennels/k2/Code: "K2"
            - Kennels/k2/Occupant/$type: "DOG"
            - Kennels/k2/Occupant/Breed: "lab"
            - Kennels/k2/Occupant/Name: "Rex"
            """);
    }

    // ── Scenario: nested-node key renamed under collection wildcards (Occupant → Pet, every item) ──
    [Fact]
    public void Nested_node_key_renamed_for_every_item()
    {
        var s = ShelterV1();

        var before = s.Clone();
        MigrateNow.Snapshot(s, new[]
        {
            KVMigration.Define("v2", m => m.RenameNode(KVTarget.Root.Seg("Kennels").AnyItem().Seg("Occupant"), "Pet")),
        });

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            - Kennels/k1/Occupant/$type: "CAT"
            - Kennels/k1/Occupant/Name: "Felix"
            - Kennels/k1/Occupant/Whiskers: 12
            + Kennels/k1/Pet/$type: "CAT"
            + Kennels/k1/Pet/Name: "Felix"
            + Kennels/k1/Pet/Whiskers: 12
            - Kennels/k2/Occupant/$type: "DOG"
            - Kennels/k2/Occupant/Breed: "lab"
            - Kennels/k2/Occupant/Name: "Rex"
            + Kennels/k2/Pet/$type: "DOG"
            + Kennels/k2/Pet/Breed: "lab"
            + Kennels/k2/Pet/Name: "Rex"
            """);
    }

    // ── Scenario: structural override / fix (rewrite an existing value across all items) ─────
    [Fact]
    public void Structural_value_override()
    {
        var s = ShelterV1();

        var before = s.Clone();
        MigrateNow.Snapshot(s, new[]
        {
            KVMigration.Define("v2", m => m.Backfill(
                KVTarget.Root.Seg("Kennels").AnyItem().Seg("Occupant").Seg("Name"),
                view => "Pet:" + view.Absolute(view.Path),
                overwrite: true)),
        });

        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/Name: "Felix" → "Pet:Felix"
            ~ Kennels/k2/Occupant/Name: "Rex" → "Pet:Rex"
            """);
    }

    // ── Scenario: polymorphic field rename — only one subtype (Cat's Whiskers → WhiskerCount) ──
    [Fact]
    public void Polymorphic_field_rename_targets_one_subtype_only()
    {
        var s = ShelterV1();

        var before = s.Clone();
        MigrateNow.Snapshot(s, new[]
        {
            KVMigration.Define("v2", m => m.RenameField(
                KVTarget.Root.Seg("Kennels").AnyItem().Seg("Occupant").OfType(Cat).Seg("Whiskers"),
                "WhiskerCount")),
        });

        // Only the Cat, k1: the Dog never had Whiskers.
        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            + Kennels/k1/Occupant/WhiskerCount: 12
            - Kennels/k1/Occupant/Whiskers: 12
            """);
    }

    // ── Scenario: replace a nested node TYPE (Cat → Dog) via the DSL, registered on the real model ──
    [Fact]
    public void Replace_nested_node_type_cat_to_dog()
    {
        // The migration DSL for the type swap, declared on the actual model definition:
        var builder = new KVBindBuilder<ShelterRoot>();
        builder.Collection(x => x.Kennels, collection =>
            collection.Item<KennelItem>(item =>
            {
                item.Field(x => x.Code);
                item.NestedNode(x => x.Occupant, nested =>
                {
                    nested.Bind<CatNode>(Cat, cat =>
                    {
                        cat.Field(x => x.Name);
                        cat.Field(x => x.Whiskers);
                    });
                    nested.Bind<DogNode>(Dog, dog =>
                    {
                        dog.Field(x => x.Name);
                        dog.Field(x => x.Breed);
                    });
                });
            }));

        builder.Migration("v2", m => m.ReplaceNestedType(
            KVTarget.Root.Seg("Kennels").AnyItem().Seg("Occupant").OfType(Cat),
            toType: Dog,
            reshape: r => r
                .Drop("Whiskers") // Cat-only field removed
                .Set("Breed", _ => "unknown")));  // Dog-only field added; Name (common) left untouched

        var definition = builder.Build();
        var s = ShelterV1();

        var before = s.Clone();
        MigrateNow.Snapshot(s, definition);

        // k1 keeps its Name, which both types have; k2 was already a Dog and is untouched.
        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v2
            ~ Kennels/k1/Occupant/$type: "CAT" → "DOG"
            + Kennels/k1/Occupant/Breed: "unknown"
            - Kennels/k1/Occupant/Whiskers: 12
            """);
    }

    // ── Scenario: several pending migrations chain, applied in one pass over the real definition ──
    [Fact]
    public void Multiple_registered_migrations_chain_in_order()
    {
        var builder = new KVBindBuilder<ShelterRoot>();
        builder.Collection(x => x.Kennels, collection =>
            collection.Item<KennelItem>(item => item.Field(x => x.Code)));
        builder.Migration("v2", m => m.Remove(KVTarget.Root.Seg("LegacyFlag")));
        builder.Migration("v3", m => m.RenameNode(KVTarget.Root.Seg("Kennels").AnyItem().Seg("Occupant"), "Pet"));
        builder.Migration("v4", m => m.Backfill(KVTarget.Root.Seg("Kennels").AnyItem().Seg("Pet").Seg("Vaccinated"), _ => true));
        var definition = builder.Build();

        var s = ShelterV1();
        var before = s.Clone();
        var commits = MigrateNow.Snapshot(s, definition);

        commits.Select(c => c.MigrationId).Should().Equal("v2", "v3", "v4");

        // v4 filled the path that v3 renamed: each migration sees the output of the one before.
        InlineSnapshot.Validate(MigrationText.Changes(before, s), """
            (none) → v4
            - Kennels/k1/Occupant/$type: "CAT"
            - Kennels/k1/Occupant/Name: "Felix"
            - Kennels/k1/Occupant/Whiskers: 12
            + Kennels/k1/Pet/$type: "CAT"
            + Kennels/k1/Pet/Name: "Felix"
            + Kennels/k1/Pet/Vaccinated: true
            + Kennels/k1/Pet/Whiskers: 12
            - Kennels/k2/Occupant/$type: "DOG"
            - Kennels/k2/Occupant/Breed: "lab"
            - Kennels/k2/Occupant/Name: "Rex"
            + Kennels/k2/Pet/$type: "DOG"
            + Kennels/k2/Pet/Breed: "lab"
            + Kennels/k2/Pet/Name: "Rex"
            + Kennels/k2/Pet/Vaccinated: true
            - LegacyFlag: "obsolete"
            """);
    }

    // A v1 shelter: kennel k1 holds a Cat, kennel k2 holds a Dog.
    private static KVSnapshot ShelterV1()
    {
        var snapshot = new KVSnapshot { LastCommitId = Guid.NewGuid() };
        snapshot.Data["Owner"] = "Acme";
        snapshot.Data["LegacyFlag"] = "obsolete";
        snapshot.Data["Contact/Phone"] = "555-0100";

        snapshot.Data["Kennels/$items"] = KVValue.FromObject(new[] { "k1", "k2" });

        snapshot.Data["Kennels/k1/Code"] = "K1";
        snapshot.Data["Kennels/k1/Occupant/$type"] = Cat;
        snapshot.Data["Kennels/k1/Occupant/Name"] = "Felix";
        snapshot.Data["Kennels/k1/Occupant/Whiskers"] = KVValue.FromObject(12);

        snapshot.Data["Kennels/k2/Code"] = "K2";
        snapshot.Data["Kennels/k2/Occupant/$type"] = Dog;
        snapshot.Data["Kennels/k2/Occupant/Name"] = "Rex";
        snapshot.Data["Kennels/k2/Occupant/Breed"] = "lab";
        return snapshot;
    }
}

// ── Test model (manual accessors — no source generator) ───────────────────────────────────────────
public sealed class ShelterRoot : KVRootNode
{
    public KVCollectionNode<KennelItem> Kennels { get; } = new();

    public string? Owner
    {
        get => this.GetField<string?>(nameof(this.Owner));
        set => this.SetField(nameof(this.Owner), value);
    }
}

public sealed class KennelItem : KVCollectionItemNode
{
    public string? Code
    {
        get => this.GetField<string?>(nameof(this.Code));
        set => this.SetField(nameof(this.Code), value);
    }

    public AnimalNode? Occupant
    {
        get => this.GetNestedNode<AnimalNode>(nameof(this.Occupant));
        set => this.SetNestedNode(nameof(this.Occupant), value);
    }
}

public abstract class AnimalNode : KVNestedNode
{
    public string? Name
    {
        get => this.GetField<string?>(nameof(this.Name));
        set => this.SetField(nameof(this.Name), value);
    }
}

public sealed class CatNode : AnimalNode
{
    public int Whiskers
    {
        get => this.GetField<int>(nameof(this.Whiskers));
        set => this.SetField(nameof(this.Whiskers), value);
    }
}

public sealed class DogNode : AnimalNode
{
    public string? Breed
    {
        get => this.GetField<string?>(nameof(this.Breed));
        set => this.SetField(nameof(this.Breed), value);
    }
}
