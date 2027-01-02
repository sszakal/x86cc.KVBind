---
title: Drafts and rebase
sidebar_position: 1
---

# Drafts and rebase

Each user edits in their own **overlay** — a draft over the snapshot it was opened from. Several users can hold drafts of the same aggregate at once. When another draft is committed first, a stale draft is **rebased** onto the new latest commit, with a review of what changed upstream and what conflicts with the user's own edits.

```mermaid
sequenceDiagram
    participant A as Alice's draft
    participant S as Snapshot (main)
    participant B as Bob's draft
    A->>S: opened at commit 1
    B->>S: opened at commit 1
    B->>S: commit 2
    Note over A: base is stale (commit 1)
    A->>A: BeginRebase(latest, [commit 2])
    A->>A: ResolveConflict(...) for each conflict
    A->>A: FinishRebase() — base is now commit 2
    A->>S: commit 3
```

## Working with a draft

```csharp
var overlay = KVOverlay.Create(snapshot, user: "alice");
var agreement = KVRootNode.Create<Agreement>(overlay, definition);

agreement.Patch(KVPatchOperation.Set("/Title", "Renewed agreement"));

overlay.HasChanges;        // true
overlay.BaseCommitId;      // the snapshot's LastCommitId when the draft was opened
```

A draft can be persisted as just its `Changes` plus its `BaseCommitId`, and rebuilt later from the base snapshot; see [Persistence](/integration/persistence#loading-and-saving-a-draft). `KVOverlay.FromCommits(baseSnapshot, commits)` reconstructs an overlay from a sequence of commits.

Ways to drop work:

| Call | Effect |
| --- | --- |
| `root.Discard(path)` / `DISCARD` patch | Reverts one path (and everything beneath it) to the last commit. |
| `root.Clear()` | Drops every draft change (and pending domain events). |
| `overlay.Reset(target)` | Drops every change and re-bases the overlay onto `target` — "start over". |

## Committing

```csharp
var commit = agreement.CreateCommit(DateTimeOffset.UtcNow);   // validates first, throws on errors
snapshot.Apply(commit);
```

`CreateCommit` throws `KVNothingToCommitException` when the draft changes nothing, because an empty commit would add a version without a change and make every other open draft stale. Ask `agreement.HasChangesToCommit()` first. It is also `false` when

- a value was set back, or an item was added and removed again;
- someone else committed the same changes, and a rebase has taken them in.

The second is a normal outcome of a rebase: tell the user that there is nothing left to commit, and delete the draft. The first commit of an aggregate may be empty, and so may the commits of migrations.

The commit carries `PreviousCommitId = overlay.BaseCommitId`. Before applying it, an application checks that the snapshot's `LastCommitId` still equals that base — if not, the draft is stale and needs a rebase (the sample API answers such a commit with `409 Conflict`). `snapshot.Apply(commit)` enforces the same rule and throws on a commit that does not continue the snapshot's chain.

## Rebasing

`BeginRebase` takes the latest snapshot and the commits made since the draft's base, oldest first:

```csharp
var outcome = overlay.BeginRebase(latestSnapshot, missingCommits, definition);

switch (outcome)
{
    case KVRebaseOutcome.AlreadyCurrent:          // nothing to do, no rebase started
        break;
    case KVRebaseOutcome.CanAutomerge:            // only incoming changes; review is optional
        Finish(overlay);
        break;
    case KVRebaseOutcome.HasUnresolvedConflicts:  // a decision is required
        foreach (var conflict in overlay.Conflicts.Where(c => c.RequiresResolution))
            overlay.ResolveConflict(conflict.Path, KVConflictResolution.Ours);
        Finish(overlay);
        break;
}
```

`Finish` finishes the rebase, binds the draft and recalculates its computed fields (see [After a rebase](#after-a-rebase)). Passing the `definition` to `BeginRebase` keeps computed fields out of the decisions.

`overlay.Conflicts` is the review list. Each `KVConflict` has a `Path`, a `Kind`, and the `BaseValue`, `MainValue` (upstream) and `OursValue` (draft); `null` means the path was absent on that side.

### Review entries

| `KVConflictKind` | Requires a decision | Meaning |
| --- | --- | --- |
| `Value` | yes | Both sides changed the same field to different values. |
| `DeleteEdit` | yes | One side deleted a field, collection item or nested node the other modified. For an item or node it is one choice for the whole of it: `Ours` / `Theirs` keeps that side's version complete, including the fields neither side edited, or keeps it deleted. |
| `Structural` | yes | Both sides switched a polymorphic node's `$type` to different types; resolved as a whole (Ours or Theirs). When a node and a node inside it were both switched, the outer node is the one choice: it covers the inner one, so each side keeps its whole branch. |
| `ElementOrder` | yes | Both sides set an array field (a multi-select) to the same elements in a different order. Ours or Theirs keeps that side's order. |
| `ElementMerge` | yes, with a default | Both sides changed an array field by adding and removing elements without reordering the ones they kept. One entry for the whole array, resolved by default as `Both`: `MergedValue` holds upstream's order without the elements the draft removed, followed by the draft's additions, so it never blocks finishing. Ours or Theirs can be chosen instead. A reorder on either side, or a list with repeated elements, is a plain `Value` conflict. |
| `Incoming` | no | Upstream changed something the draft did not touch. Defaults to accept. |
| `IncomingItem` | no | Upstream added or removed a collection item the draft did not touch, with everything in it. Defaults to accept. |
| `Order` | no — fixed | The draft reordered a collection whose membership upstream also changed. The merged order is upstream's, with the draft's new items appended; the entry reports the draft's lost order (`Path` is the collection, the values are the `$items` lists). Always `Theirs`; `ResolveConflict` throws (`IsFixed`). |
| `Computed` | no — fixed | A computed field (`Computed()`) that upstream changed, alone or together with the draft. Its value is recalculated, not chosen: upstream's value is taken and `root.Recompute(rebase)` recalculates it against the merged data. `ResolveConflict` throws (`IsFixed`). Only produced when `BeginRebase` is given the definition; without it, both sides changing a total is an ordinary `Value` conflict. |
| `Converged` | no — fixed | Both sides changed the same field to the same value (for example both initialized a nested node, or added the same named item, with the same data: one entry per field, `$type` included). Reported because two edits met on the same data, but there is nothing to choose: it is neither accepted nor rejected, and `ResolveConflict` throws (`IsFixed`). The draft's redundant copy is dropped when the rebase finishes. To make it a choice, cancel the rebase, edit the value so the two sides differ, and rebase again. |

Collection order: when upstream left a collection's membership as it was, the draft's list (its additions, removals and order) stands. When both sides changed it, the merged list is framed by upstream's order, and a reorder in the draft is reported as an `Order` entry.

### How an entry comes about

The merge walks down the aggregate once. For every collection item and nested node it asks what each side did to it:

| Draft ↓ / upstream → | Nothing | Edited | Added | Removed | Replaced (other type) |
| --- | --- | --- | --- | --- | --- |
| **Nothing** | – | go deeper | incoming | incoming | incoming |
| **Edited** | – | go deeper | – | conflict | conflict |
| **Added** | – | – | go deeper ¹ | – | – |
| **Removed** | – | conflict | – | – | conflict |
| **Replaced** | – | conflict | – | conflict | go deeper ¹ |

¹ When both sides gave it the same type; with different types it is a conflict.

A draft that reset, re-typed or re-added an object states everything the object holds. A field in it whose reset was discarded therefore counts as the draft's own value: if upstream changed that field too, it is a `Value` conflict, not an incoming change.

"Go deeper" merges its fields and the objects in it, by the same table. Everything else is one entry for the whole object, so entries never overlap. An item removed and added again under the same id with the same type counts as edited.

### Resolutions

| `KVConflictResolution` | For a conflict | For an incoming change |
| --- | --- | --- |
| `Ours` | keep the draft's value | reject — pin the pre-rebase value as a counter-edit |
| `Theirs` | take upstream's value | accept (the default) |
| `Both` | ours + theirs: the combined array in `MergedValue` (`ElementMerge` only, its default) | — |

A rebase only chooses between the sides; it never takes a value of its own. To end up with a value neither side has, pick a side, finish the rebase and edit the draft as usual (a patch, with its reactions and validation), or cancel the rebase, edit, and rebase again.

`overlay.FinishRebase()` applies every resolution, swaps the overlay's base to the target and clears the rebase state; it throws while a conflict is unresolved. It returns a `KVRebaseResult` (`IncomingPaths`: what the incoming commits changed) for the recalculation below. `CancelRebase()` aborts but keeps the draft on its original, stale base. A rebase in progress can be persisted and later restored with `RestoreRebaseState(target, conflicts)`.

### After a rebase

A rebase works on overlays without a bound aggregate, so no change reaction runs during it. What a merge can make stale is a value calculated from both sides' data: a total over one user's changed line and another user's new line. Finish the rebase on the bound draft:

```csharp
void Finish(KVOverlay overlay)
{
    KVRebaseResult rebase = overlay.FinishRebase();
    var agreement = KVRootNode.Create<Agreement>(overlay, definition);   // bind after finishing
    KVPatchResult recalculated = agreement.Recompute(rebase);
}
```

Bind the draft after `FinishRebase()`: during a rebase the overlay already holds the merged item lists but not the data of items upstream added, so it is no consistent view (a draft bound earlier is bound again by `Recompute`).

It runs the [computed reactions](/behavior/change-reactions#computed-fields) (`Computed(...)`) that watch a value the incoming commits changed, innermost first, and returns the computed fields that changed (old and new value), so a UI can show "recalculated: Total 300 → 350" apart from the merged data. A computed reaction whose inputs upstream did not touch does not run: the draft's own value already counts the draft's edits.

**No `OnChange` reaction runs.** The incoming commits already hold what their reactions did (they ran when the other user made those edits), and the draft holds what its own reactions did. Running them again would raise their domain events twice, or reset or clear data again, and the user would take it for a change the rebase made. See [OnChange vs Computed](/behavior/change-reactions#onchange-vs-computed).

`root.NotifyReplaced()` still exists for code that wants every reaction, side effects included, to run against the merged data.
