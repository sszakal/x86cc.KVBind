---
name: author-migration
description: Guide for writing KVBind schema migrations with KVTarget selectors, backfill/remove/rename/replace operations, migration ids, and batch prepare. Use when persisted data must transform as the schema evolves.
---

# Authoring a schema migration

KVBind stores values by canonical path, so **additive** changes (new optional field, new collection, reordered UI) need no migration — old data reads through. Write a migration only when stored data must actually move: backfill, remove, rename/move a path, or swap a nested-node type.

Each migration becomes a replayable `KVCommit`, so a snapshot stays reconstructible from its commit chain.

## Register with an id, always at the end

```csharp
builder.Migration("2026-02-10-status", m => m
    .Backfill(KVTarget.Root.Seg("Status"), _ => "draft")
    .Remove(KVTarget.Root.Seg("LegacyCode")));

builder.Migration("2026-03-24-general-to-header", m => m
    .RenameSegment("General", "Header")
    .RenameField(KVTarget.Root.Seg("LineItems").AnyItem().Seg("Description"), "Details"));
```

Migrations run in the order they are registered; ids are never compared. A snapshot stores only the id of the last one it had (`LastMigration`), and everything registered after it runs, each as its own commit. So always add new migrations at the end, and never reorder, rename or remove one that has run. Add a `.Description(...)`: it becomes the description of the migration commit.

## KVTarget — structural selector, not regex

It resolves against the data: expands collection rows as wildcards and filters polymorphic instances by their stored `$type`.

```csharp
KVTarget.Root.Seg("LineItems").AnyItem().Seg("Description")              // every row
KVTarget.Root.Seg("LineItems").AnyItem(ofType: "DiscountLine").Seg("Amount")  // rows of one $type
KVTarget.Root.Seg("Party").OfType("PERSON").Seg("FullName")             // one nested subtype only
m.RenameNode(KVTarget.Root.Seg("Party"), "Counterparty");              // carries the whole subtree
```

## Replacing a nested-node type

Flip the `$type`, reshape fields, seed new from old. Reshape ops run in the order written and see earlier ops; value factories (`view.Sibling(...)`) still read pre-migration data:

```csharp
builder.Migration("2026-04-15-person-to-company", m => m.ReplaceNestedType(
    KVTarget.Root.Seg("Party").OfType("PERSON"),
    toType: "COMPANY",
    reshape: r => r
        .Drop("FullName")
        .Set("CompanyName", view => view.Sibling("FullName"))));
```

## Applying

```csharp
var commits = await KVMigrator.MigrateAsync(id, snapshot, definition);   // one chained commit per pending migration
```

## Drafts

A draft's base is a past commit and is never migrated in place. After migrating (and saving) the aggregate's snapshot, move each draft onto it:

```csharp
var subject = new KVDraftMigrationSubject { Key = id, Draft = draft, Head = migratedSnapshot };
var result = (await KVMigrator.RebaseDraftsAsync([subject], definition))[0];   // conflicts → committed side by default
// result.ResolvedConflicts / result.RemovedByMigration: what the draft lost; show them to the user
root.Recompute();                                                              // after binding: no reactions ran
```

Each prepare runs once over all drafts passed. There is no synchronous way to migrate, so no migration can run without its `Prepare`. Value factories run on the snapshot, the draft's base and its view, so keep them deterministic (no `Guid.NewGuid()` / now — they surface as conflicts; take those from `Prepare`, keyed by aggregate). Test drafts in `Core/Migrations/DraftMigrationTests`.

## Two correctness traps

1. **Stamp new aggregates.** Mint via `definition.NewSnapshot()` so it counts as fully migrated. A raw `new KVSnapshot()` has no `LastMigration` and gets every migration as if it were legacy data.
2. **Batch prepare for external lookups.** For large data sets use `KVMigrator.MigrateBatchAsync` with a `.Prepare(...)` phase — it fetches external data once per batch over only the subset still needing migration, instead of per aggregate. Already-current subjects produce no commits and trigger no prepare, so re-running a partial batch is a no-op.

## Always

Add migration tests under `Core/Migrations` (model after `MigrationScenarioTests` / `MigrationCommitTests`) and verify the no-op and re-run cases, then run the `run-tests` skill.
