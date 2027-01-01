---
title: Schema migrations
sidebar_position: 3
---

# Schema migrations

As a layout evolves, persisted data has to move with it. Because KVBind stores values by canonical path rather than the serialized C# shape, **additive** changes — a new optional field, a new collection, a reordered UI — need no migration at all; old data simply reads through. Migrations are for changes that genuinely transform stored data: backfilling a value, removing a field, moving or renaming a path, or swapping a nested node's type.

A migration translates into a **migration commit** — the same replayable `KVCommit` as any edit, with `MigrationId` set — so a snapshot stays reconstructible from its commit chain. Migrations are registered on the root definition, and each has an id:

```csharp
builder.Migration("2026-02-10-status", m => m
    .Description("Every document got a status.")            // optional, shown in the history
    .Backfill(KVTarget.Root.Seg("Status"), _ => "draft")   // new field, backfilled
    .Remove(KVTarget.Root.Seg("LegacyCode")));             // dropped field

builder.Migration("2026-03-24-general-to-header", m => m
    .RenameSegment("General", "Header")                    // field-group key renamed
    .RenameField(KVTarget.Root.Seg("LineItems").AnyItem().Seg("Description"), "Details"));
```

The id is any permanent, unique text; a date and a short name read well. Ids are never compared or sorted: migrations run **in the order they are registered**, and a snapshot stores only the id of the last one it had (`LastMigration`). Everything registered after that one is pending.

- **Always add new migrations at the end.** One inserted before a migration that already ran, or moved, is never applied to the data that had it, and nothing reports that.
- **Never rename or remove a migration that has run.** Data that last had it is refused with an error, as is data stored by a newer release.
- Registering the same id twice throws.

`Description(...)` is optional. The migration commit gets the title `Migration: <id>` and that description, so the history explains itself.

## Operations

| Operation | Effect |
| --- | --- |
| `Backfill(target, value, overwrite: false)` | Writes `value(view)` at every matching field. By default only fields without a value are filled; `overwrite: true` replaces existing values. |
| `Remove(target)` | Deletes every matching field or subtree. |
| `RenameField(target, toSegment)` | Renames the last segment of every matching field, keeping its value. |
| `RenameNode(target, toSegment)` | Renames a group, collection or nested node slot, carrying its whole subtree. |
| `RenameSegment(fromPath, toPath)` | Moves everything under a fixed path to another path: a renamed root-level group or collection, or a field moved to another parent (`Section1/Field1` → `Section2/Field1`). |
| `ReplaceNestedType(target, toType, reshape)` | Switches a nested node's subtype and reshapes its fields (see below). |
| `Prepare(...)` | An async step that loads external data, once per batch (see [Preparing data](#preparing-data)). |

All steps of one migration read the same **pre-migration** data; the migrator applies the finished commit, so the next migration sees the result.

## Targeting with `KVTarget`

`KVTarget` is a structural selector, not a regex. It resolves against the data, expanding collection rows as wildcards and filtering polymorphic instances by their stored `$type` discriminator — something a single-key pattern cannot express:

```csharp
// Every collection row (any item id):
KVTarget.Root.Seg("LineItems").AnyItem().Seg("Description")

// Only rows whose $type is a given token:
KVTarget.Root.Seg("LineItems").AnyItem(ofType: "DiscountLine").Seg("Amount")

// A field on one nested-node subtype only, leaving the other untouched:
KVTarget.Root.Seg("Party").OfType("PERSON").Seg("FullName")
```

Wildcard-aware renames carry whole subtrees, including ids and nested nodes under collection rows:

```csharp
m.RenameNode(KVTarget.Root.Seg("Party"), "Counterparty");   // rename a nested-node slot everywhere it occurs
```

## Replacing a nested node type

Swapping a nested node from one type to another (here `PERSON` → `COMPANY`) flips the `$type` discriminator and reshapes the fields: drop the old type's unique fields, add the new type's, leave common fields untouched.

```csharp
builder.Migration("2026-04-15-person-to-company", m => m.ReplaceNestedType(
    KVTarget.Root.Seg("Party").OfType("PERSON"),
    toType: "COMPANY",
    reshape: r => r
        .Drop("FullName")                                          // PERSON-only field
        .Set("CompanyName", view => view.Sibling("FullName"))));   // COMPANY-only, seeded from the old value
```

- Reshape operations run in the order written, each seeing the result of the ones before it (a `Set(..., overwrite: false)` after a `Rename` keeps the renamed value).
- `Rename` moves a single field or a whole subtree, and throws if the destination already holds data — `Drop` the destination first to replace it.
- Value factories read the **pre-migration** data, so a new field can be seeded from an old one even after it was dropped.

## Reading data in a value factory

`Backfill` and the reshape `Set` take a factory that receives a `KVMigrationFieldView` for the field being written:

| Member | Returns |
| --- | --- |
| `Path` | the absolute path of the field being written, e.g. `LineItems/a1/Currency` |
| `Exists` | whether the field already holds a value |
| `Sibling("Name")` | a value next to this field (same parent), or `null` |
| `Absolute("General/Code")` | any value by absolute path, or `null` |
| `Context` | the batch context: `Key` / `KeyAs<T>()` and `Prepared` / `PreparedAs<T>()` |

```csharp
builder.Migration("2026-06-01-line-currency", m => m.Backfill(
    KVTarget.Root.Seg("LineItems").AnyItem().Seg("Currency"),
    view => view.Absolute("General/DefaultCurrency") ?? "EUR"));
```

## Applying migrations

```csharp
// Brings the snapshot up to the newest registered migration — one chained commit per pending migration.
var commits = await KVMigrator.MigrateAsync(id, snapshot, definition);
// persist the snapshot and append the commits to its history
```

Migrating is always asynchronous, because any migration may have a [`Prepare` phase](#preparing-data) that loads data; `id` is the aggregate's id, by which it finds that data. Your code need not know which migrations have one. If a migration fails, the snapshot is as it was before, also when earlier migrations had already run.

Only migrations registered after the snapshot's `LastMigration` run, each as its own commit; a snapshot that had the newest one does nothing. Applied migrations never re-run and the check is one lookup (`snapshot.HasPendingMigrations(definition)`), so the list stays cheap no matter how long it grows. A migration that changes no data still produces a commit, so it counts as done.

The commits are applied to the snapshot in place. To see first what migrations would do, run them on a copy: `KVMigrator.MigrateAsync(id, snapshot.Clone(), definition)`.

Every overload takes an optional `user` and `timestamp`. By default migration commits are authored by `KVMigrator.MigrationUser` (`"system:migration"`) and carry the `MigrationId`, so a history view can tell them apart from user edits.

For a [child aggregate](/workflows/inheritance), the definition-based overloads leave inherited members alone: they are always read from the parent, which migrates itself.

Migrations can also be defined outside a builder with `KVMigration.Define(id, m => ...)` and passed as a list to the `MigrateBatchAsync` overload that takes `IEnumerable<KVMigration>`.

Migrations run without a bound aggregate, so no change reactions run: write derived values explicitly as part of the migration.

## Drafts

A draft is its base snapshot plus pending changes, and those changes are in the base's layout. The base is a past commit, so it is never migrated in place. Instead, once the aggregate's snapshot has been migrated (and saved), `KVMigrator.RebaseDraftsAsync` moves its drafts onto it:

```csharp
await KVMigrator.MigrateAsync(id, snapshot, definition);      // the aggregate first; persist it and its commits
var subject = new KVDraftMigrationSubject { Key = id, Draft = draft, Head = snapshot };
var result = (await KVMigrator.RebaseDraftsAsync([subject], definition))[0];
root.Recompute();                                             // after binding the draft: no reactions ran
```

The draft's base and its view (base plus changes) are migrated as throwaway copies, the draft's changes are re-derived in the new layout, and they are merged with everything the snapshot holds that the base did not: other users' commits made before the migration as well as the migration commits. So a draft left open over a deployment catches up on both in one go, with no review.

- **Conflicts** (the draft and a committed change touched the same path) are resolved for the committed side by default; pass `KVConflictResolution.Ours` to keep the draft's value instead. They are listed in `result.ResolvedConflicts`, with the draft's value (`OursValue`) and the committed one (`MainValue`).
- **Draft edits a migration deleted** (for example a field `Remove(...)` dropped) are listed in `result.RemovedByMigration`. Renamed and moved edits are carried, not reported.
- Data the draft added — a new collection item, a nested node it initialized — is migrated like committed data, and value factories read the draft's values.
- A draft whose base had the same migrations as the snapshot is left alone (`AlreadyCurrent`): catching up on ordinary commits is the normal, interactive rebase. A rebase in progress from the old layout is abandoned and redone (`result.AbandonedRebase`).
- The snapshot must already be fully migrated, or `RebaseDraftsAsync` throws. KVBind never migrates or saves the snapshot for you.

When to run it is up to the application: when a draft is next read, or from a background runner. It takes any number of drafts, and each migration's prepare phase runs once over those that still need it. `Key` is the aggregate's id, so several drafts of one aggregate have the same key: a prepare phase should look up distinct keys. The prepare phase receives each draft's view as the subject's snapshot; the draft's base and its view share the prepared data.

Value factories run on the snapshot, the draft's base and the draft's view, so they must return the same value for the same input. A factory that returns a new `Guid` or the current time would show up as a conflict the user never caused; take such values from a prepare phase keyed by the aggregate instead.

Collection order follows the rebase's membership rule: when the committed side also changed a collection's membership (added or removed items), the merged order is the committed one, with the draft's additions appended. A reorder in the draft that this drops is reported in `result.ResolvedConflicts` as a `KVConflictKind.Order` entry, whose outcome is fixed whatever `onConflict` says.

## New aggregates

A brand-new aggregate is already in the newest layout, so mint its snapshot through the definition: it then counts as fully migrated. A plain `new KVSnapshot()` has no `LastMigration` and would get every migration:

```csharp
var snapshot = definition.NewSnapshot();   // LastMigration = the newest migration
```

A snapshot created some other way (for example imported data already in the current layout) can be marked with `snapshot.MarkAsMigrated(definition)`. Both are extension methods in `x86cc.KVBind.Core.Migrations`.

## Preparing data

A migration can have an async **prepare** phase that loads what it needs from elsewhere. To migrate many aggregates, for example in the background after a release, pass them to `KVMigrator.MigrateBatchAsync`: the phase runs once per migration, over only the aggregates that still need it, so the data is fetched in one round-trip instead of per aggregate:

```csharp
builder.Migration("2026-05-06-rates", m => m
    .Prepare((subset, ct) => LoadRatesAsync(subset.Select(s => s.Key).Distinct(), ct))   // one batch fetch
    .Backfill(KVTarget.Root.Seg("Rate"),
        view => view.Context.PreparedAs<IReadOnlyDictionary<object, decimal>>()[view.Context.Key]));

var subjects = aggregates.Select(a => new KVMigrationSubject { Key = a.Id, Snapshot = a.Snapshot }).ToList();
var results = await KVMigrator.MigrateBatchAsync(subjects, definition, cancellationToken: ct);
```

Each `KVMigrationResult` has the subject's `Key` and the `Commits` applied to its snapshot; persist both. Subjects without pending migrations contribute no commits and trigger no prepare, so re-running a partially completed migration over already-migrated data is a no-op.
