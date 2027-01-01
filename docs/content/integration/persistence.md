---
title: Persistence
sidebar_position: 2
---

# Persistence

KVBind produces three kinds of data — snapshots, commits and drafts — and leaves storing them to your application. Identity, ownership, concurrency and the choice of database are yours. This page describes what to store and how the pieces fit together; the [sample application](/samples) is a complete implementation on PostgreSQL with Marten.

There are two ways to do it, and both store the same data:

| | You store | Choose it when |
| --- | --- | --- |
| **Snapshots** (the rest of this page) | `KVSnapshot`, `KVCommit` and a draft's changes, in classes of your own | You want full control, or the smallest drafts |
| **[Your own document with a state in it](#your-own-document-with-a-state-in-it)** | Your class, serialized as a whole | You want to search by field values, or keep data without a history next to the aggregate |

## What to store

| Data | Type | Lifetime |
| --- | --- | --- |
| The current committed state of an aggregate | `KVSnapshot` | one per aggregate, replaced on every commit |
| The history | `KVCommit` | appended on every commit (including [migration commits](/workflows/migrations)); never changed |
| A user's open draft | `KVOverlay.Changes` (a `KVDictionary`) plus the base commit id | one per user and aggregate, deleted on commit |
| A rebase in progress (optional) | `KVOverlay.RebaseTarget` and `KVOverlay.Conflicts` | while the user reviews the rebase |
| Pending [domain events](/behavior/domain-events) of an open draft (optional) | your event objects | until the draft is committed or discarded |

A snapshot can always be rebuilt from the aggregate's commits with `KVSnapshot.FromCommits(commits)`, so the commits are the source of truth and the snapshot is a cache of their result. Most applications still store the snapshot, because loading one document is cheaper than replaying a long history.

`FromCommits` takes all commits of one aggregate, in any order, and fails when one is missing. Do not replay them on `definition.NewSnapshot()` yourself: that counts as fully migrated, so a migration the data has not had yet would never run. Data that was stored without a commit (for example imported) is in no commit and cannot be rebuilt.

## JSON format

All KVBind data types serialize with `System.Text.Json` without extra configuration. Every value is stored as its type (`t`) and its value (`v`), so it reads back as the same type. A snapshot (abridged):

```json
{
  "LastCommitId": "43021928-35c5-4b25-8260-322609a3cb53",
  "LastCommitTimestamp": "2026-01-01T00:00:00+00:00",
  "LastMigration": "2026-08-31-application-number",
  "Data": {
    "Title":                     { "t": "s",   "v": "Services Agreement" },
    "LineItems/$items":          { "t": "s[]", "v": ["shipping", "handling"] },
    "LineItems/shipping/$type":  { "t": "s",   "v": "Line" },
    "LineItems/shipping/Amount": { "t": "d",   "v": 13 }
  }
}
```

A commit carries `CommitId`, `PreviousCommitId`, `User`, `Timestamp`, an optional `Title` and `Description` (a note for people reading the history, which your application sets before storing the commit), `MigrationId` (for migration commits) and its `Changes` in the same format. In a commit or a draft, a deleted path or subtree is a tombstone:

```json
"LineItems/handling": { "$tombstone": true }
```

An object that was reset, got another type, or was removed and added again has a marker at its path, followed by everything it holds now. What it held before is gone and not listed:

```json
"Claimant":             { "$replaced": true },
"Claimant/$type":       { "t": "s", "v": "COMPANY" },
"Claimant/CompanyName": { "t": "s", "v": "Acme" }
```

- `t` is a short [type code](#type-codes), or the full type name (`Namespace.Type, Assembly`, without a version, so values survive package upgrades) for a type without a code.
- The order of `t` and `v` does not matter when reading.
- Enums can be stored as names or numbers: values are written with your serializer options (for example Marten's `EnumStorage.AsString`) and both forms are read back.
- Any document database, a JSON column or a blob store works. For a relational schema, store snapshots, commits and drafts as JSON documents rather than mapping paths to columns.

### Type codes

Strings, booleans, numbers, dates, times and GUIDs have built-in codes. Give your enums and other value types a code at startup, before any document is read:

```csharp
KVValueTypes.Register<ContractStatus>("ContractStatus");
```

- The code also covers `ContractStatus?`, `ContractStatus[]` and `List<ContractStatus>`.
- Registering is optional: a type without a code is stored with its full name, which takes more space. Values stored that way still load after you register the type.
- **A code is permanent.** Documents hold only the code: never give it to another type, and keep it registered as long as any document may use it. Reading an unknown code fails with an error that names it.
- **Adding a code to an application that is already running:** instances that do not know the code yet cannot read documents that use it. Release `Register<ContractStatus>("ContractStatus", write: false)` first, which only reads the code, and remove `write: false` in the next release.
- **Renaming or moving a type:** documents stored under its full name need the old name to load: `Register<ContractStatus>("ContractStatus", formerNames: ["Contracts.Old.Status, Contracts"])`.

## Loading and saving a draft

Store a draft as its changes and the id of the commit it is based on. To load it, find that base snapshot, create an overlay over a copy of it, and put the changes back:

```csharp
// Save
draft.BaseCommitId = overlay.BaseCommitId;            // = overlay.Snapshot.LastCommitId
draft.Changes = new KVDictionary(overlay.Changes);
draft.IsRebasing = overlay.IsRebasing;
draft.RebaseTarget = overlay.RebaseTarget?.Clone();
draft.Conflicts = [.. overlay.Conflicts];

// Load
var overlay = KVOverlay.Create(baseSnapshot.Clone(), draft.User);
overlay.Changes = new KVDictionary(draft.Changes);
if (draft.IsRebasing && draft.RebaseTarget is not null)
    overlay.RestoreRebaseState(draft.RebaseTarget.Clone(), draft.Conflicts);

var agreement = KVRootNode.Create<Agreement>(overlay, definition);
```

While the draft is up to date, its base snapshot is simply the aggregate's current snapshot. Once someone else commits, the draft still needs the snapshot *as it was* at its base commit. Either keep a copy of the superseded snapshot keyed by commit id while drafts depend on it (what the sample does), or rebuild it: `KVSnapshot.FromCommits(commits, baseCommitId)`.

Copy dictionaries and snapshots (`new KVDictionary(...)`, `Clone()`) when moving them between your documents and an overlay, so that edits to one do not leak into a tracked document.

## Committing

A commit is valid only on top of the snapshot it was built from. `KVSnapshot.Apply(commit)` enforces this: it throws when `commit.PreviousCommitId` is not the snapshot's `LastCommitId`.

```csharp
if (draft.BaseCommitId != snapshot.LastCommitId)
    return Conflict("The draft is stale; rebase it first.");   // see Drafts and rebase

var agreement = KVRootNode.Create<Agreement>(overlay, definition);
var commit = agreement.CreateCommit(DateTimeOffset.UtcNow);    // throws KVChangeSetValidationException when invalid
var events = agreement.DequeueEvents();

snapshot.Apply(commit);
// In one transaction: save the snapshot, append the commit, delete the draft, publish or outbox the events.
```

Two users can pass the stale check at the same moment, so protect the snapshot write with your store's optimistic concurrency (a version column, an ETag, Marten's `UseOptimisticConcurrency`). The losing request then rebases and tries again.

## Your own document with a state in it

The aggregate root can be part of an ordinary class that you serialize as a whole. That class holds what KVBind should not track:

```csharp
public class Order : IKVDocument<Guid, OrderState>      // your key type
{
    public Guid Id { get; set; }
    public bool IsLocked { get; set; }          // no history, not in drafts
    public OrderState State { get; set; }
}

public partial class OrderState : KVRootNode
{
    [KVBind("Customer")] public OrderCustomer Customer { get; } = new();

    public string? CustomerName => this.Customer.Name;    // a copy to search by
}
```

Tell the serializer about the state once, where the application starts:

```csharp
options.AddKVState<OrderState>(definition);      // System.Text.Json

storeOptions.UseSystemTextJsonForSerialization(EnumStorage.AsString, Casing.CamelCase,                // Marten
    json => json.AddKVState<OrderState>(definition));
storeOptions.Schema.For<Order>().UseOptimisticConcurrency(true).Index(x => x.State.CustomerName);
```

From then on `[KVBind]` works like `[JsonIgnore]`: the values are written once, under `$state`. Properties of the state without a setter are written as copies, so `session.Query<Order>().Where(x => x.State.CustomerName == "Bob")` works. They are calculated again whenever the document is read, so they cannot contradict the data. A settable property in the state that is not `[KVBind]` would be lost; `AddKVState` rejects it.

**Which data goes where?** What describes the order is a `[KVBind]` field. What describes how your application handles the order (a lock, an id in another system, the time of the last import) is a plain property of the document. Plain properties have no history: commits rebuild the state, never the rest of the document, so the document is their only source.

### Drafts and commits

A draft is a document of its own, with your own class and keys, so that drafts never turn up among the orders:

```csharp
public class OrderDraft
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public OrderState State { get; set; }       // from OpenDraft
}

// Open: the draft holds the committed data it starts from, and the user's changes
var draft = new OrderDraft { Id = Guid.NewGuid(), OrderId = order.Id, State = order.State.OpenDraft("ann") };
draft.State.Customer.Name = "Dora";             // also what draft.State.CustomerName now says

// Commit, possibly days later
var commit = draft.State.CreateCommit(DateTimeOffset.UtcNow);
order.State.Apply(commit);                      // throws when someone else committed: rebase the draft first
// In one transaction: save the order, append the commit, delete the draft.
```

- The state knows that it is a draft, and whose. It is stored with the whole state it is based on, unless you let drafts [share it](#drafts-of-large-aggregates).
- Without a draft, edit `order.State` and call `order.State.Commit(user, timestamp)`. A document with uncommitted changes cannot be saved.
- Use optimistic concurrency: a lock and a commit that are saved at the same moment change the same document.

### Drafts of large aggregates

By default a draft includes the state it is based on. That is the simplest: it can be read by itself, also when others have committed since. But every draft then has its own copy, and every save of a draft writes it again. For large aggregates, store drafts without it:

```csharp
options.AddKVState<OrderState>(definition, draftsIncludeBase: false);
```

A draft is then stored as its changes and the id of the commit they are based on, and all drafts from the same commit share one snapshot. While nobody else has committed, that is the order itself. When a commit replaces it, keep the replaced snapshot for the drafts that still need it:

```csharp
public class OrderDraft
{
    // ...
    public Guid? BaseCommitId => this.State.GetBaseCommitId();      // to search by
}

public class OrderBase                              // the order as it was at one commit
{
    public Guid Id { get; set; }                    // that commit's id
    public Guid OrderId { get; set; }
    public KVSnapshot Snapshot { get; set; }
}

// Load a draft
if (!draft.State.TryAttachBase(order.State))        // false: others have committed since
    draft.State.AttachBase((await session.LoadAsync<OrderBase>(draft.BaseCommitId.Value)).Snapshot);

// Commit
var replaced = order.State.Apply(commit);           // null for the very first commit
session.Store(new OrderBase { Id = replaced.LastCommitId.Value, OrderId = order.Id, Snapshot = replaced });
// Then delete the order's other OrderBase documents whose id is the BaseCommitId of no open draft.
```

- KVBind hands out the replaced snapshot and checks that a draft gets the right one; storing and deleting it is up to you. Deleting on the next commit is enough: one snapshot that nobody uses may remain per order.
- Keep the replaced snapshot even when you see no draft that needs it. Someone may be opening one at that moment.
- `Commit(user, timestamp, out var replaced)` and the `Replaced` of `KVDocuments.MigrateAsync` give you the snapshot that a commit without a draft, or a migration, replaced.
- A snapshot that is missing can be rebuilt from the order's commits: `KVSnapshot.FromCommits(commits, draft.BaseCommitId)`.
- Drafts stored with and without their base can both be read, so you can change the setting at any time. `TryAttachBase` returns true for a draft that has its base.

### When reading cannot bind the state

Reading a document also binds its state, unless the state has to wait for something. The rest of the document can be used then, and using the state throws an error that says what to do:

| `state.GetStatus()` | Why | What to do |
| --- | --- | --- |
| `Bound` | | nothing |
| `NeedsMigration`, committed state | it was stored before the newest [migration](/workflows/migrations) | `KVDocuments.MigrateAsync`, and save the commits it returns |
| `NeedsMigration`, draft | it is based on the old layout | migrate the order, then `KVDocuments.MigrateDraftsAsync` |
| `NeedsBase` | a draft that [shares its base](#drafts-of-large-aggregates) | `TryAttachBase`, `AttachBase` |
| `ReadyToBind` | you migrated its snapshot yourself | `state.Bind()` |
| `FromNewerVersion` | a newer version of your application stored it, for example while you roll one out | leave it alone: this version can neither use nor save it |
| `NeedsParent` | a [child](/workflows/inheritance) reads from its parent | load the parent yourself, then [`state.Bind(parent.State)`](#children) |
| `Rebasing` | the draft was saved in the middle of a rebase | finish it on `state.GetOverlay()`, then `state.Bind().Recompute(rebase)` |

Migrating is never done while reading: it creates commits, and those belong in the history.

```csharp
if (order.State.GetStatus() == KVStateStatus.NeedsMigration)
{
    foreach (var (document, commits) in await KVDocuments.MigrateAsync([order]))
    {
        // In one transaction: save the document, append the commits.
    }
}
```

Pass as many as you like: each migration prepares once for all of them, and looks data up by the documents' ids (`IKVDocument`; implement its `Id` explicitly when your key has another name). A child is migrated together with its parent, and a draft after its aggregate:

```csharp
var migrated = await KVDocuments.MigrateAsync([parent, child]);
child.State.Bind(parent.State);

await KVDocuments.MigrateDraftsAsync(order, [draft.State]);
```

- When it fails, for example because a service that `Prepare` calls is down, no state has changed and you can try again.
- A `Prepare` phase sees only a child's own data. What the child inherits is in the parent.
- When two requests migrate the same aggregate at the same moment, optimistic concurrency lets only the first one save. Load it again in the other.
- Whoever opens the aggregate first waits for the migration. After a release, migrate all aggregates in the background and leave only the ones not reached yet to be migrated when they are loaded.

### Children

KVBind does not know which aggregate a [child](/workflows/inheritance)'s parent is, so store its id in the document. Inherited values are not stored with the child: bind it to its parent whenever you load it, or a draft of it.

```csharp
var child = new Order { Id = Guid.NewGuid(), ParentId = parent.Id, State = parent.State.CreateChild<OrderState>() };
child.State.Commit("ann", DateTimeOffset.UtcNow);

// Later
if (child.State.GetStatus() == KVStateStatus.NeedsParent)
{
    var parent = await session.LoadAsync<Order>(child.ParentId!.Value);
    child.State.Bind(parent.State);
}
```

The copies in the child's document are as old as the document. When an inherited value changes in the parent, the child shows the new one once it is bound, but a search still finds the child by the old one until it is saved again. Save the children after the parent changed, or search for the parent and then by `ParentId`.

## Migrating on read

Bring old aggregates up to the current schema when they are loaded, and persist the migration commits like any other commit:

```csharp
var migrationCommits = await KVMigrator.MigrateAsync(id, snapshot, definition);   // no-op when current
if (migrationCommits.Count > 0)
{
    // save the snapshot and append migrationCommits
}
```

Do this before opening drafts on the snapshot. See [Schema migrations](/workflows/migrations) for batch migration.

## Children of inheriting aggregates

A [child aggregate](/workflows/inheritance) must be bound with its parent's committed snapshot on every load until it is detached, so store the parent's id with the child.
