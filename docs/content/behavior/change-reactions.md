---
title: Change reactions
sidebar_position: 1
---

# Change reactions

Change reactions let a definition react to changes, whether they come from typed setters in code or from patches. There are two kinds:

- **`OnChange`**: any reaction. It may write any field, raise [domain events](/behavior/domain-events), add or remove items, reset or discard.
- **`Computed`**: a reaction that only recalculates **computed fields** (fields declared `Computed()`), such as totals and counts. Because it only recalculates, it is safe to run again, which is what a [rebase](/workflows/drafts-and-rebase) needs.

On edits both run the same way; they [differ after a rebase](#onchange-vs-computed).

```csharp
builder.OnChange(
    path => path.Collection(x => x.LineItems).Field(x => x.Amount),
    x => x.RecalculateSummary);
```

The reaction method lives on the node and receives a context:

```csharp
public void RecalculateSummary(KVChangeContext<Agreement> context)
{
    Summary = $"Changed: {context.ChangedPath}";
}
```

Reactions can be declared on the root, field groups, collection items and nested node subtypes, and bubble up through all of them.

## Computed fields

A computed field holds a value calculated from other values. Declare the field `Computed()` and the reaction that calculates it with `Computed(...)` instead of `OnChange(...)`; the path and the method look the same:

```csharp
builder.Field(x => x.Total, f => f.Computed());
builder.Collection(x => x.LineItems, items => items.Item<LineItem>(item =>
{
    item.Field(x => x.Quantity);
    item.Field(x => x.Price);
    item.Field(x => x.LineTotal, f => f.Computed());
    item.Computed(path => path.Field(x => x.Quantity), x => x.RecalculateLineTotal);
    item.Computed(path => path.Field(x => x.Price), x => x.RecalculateLineTotal);
}));
builder.Computed(path => path.Collection(x => x.LineItems).Field(x => x.LineTotal), x => x.RecalculateTotal);
builder.Computed(path => path.Collection(x => x.LineItems).Any(), x => x.RecalculateTotal);
```

```csharp
public void RecalculateTotal(KVChangeContext<Agreement> context)
    => Total = LineItems.Sum(item => item.LineTotal);
```

A computed field:

- is [patch read-only](/dsl/patch-read-only): a client cannot `SET` it; it is entered by no one;
- is not reset: a `RESET` or `DISCARD` of what holds it (or of the field itself) is allowed, and the field is recalculated afterwards instead of keeping its default or committed value;
- is the only kind of field a computed reaction may write;
- is never offered as a conflict in a rebase, and is recalculated after it (below);
- is reported in the [schema](/schema) with `IsComputed` (and `IsReadOnly`).

A computed reaction must only recalculate. It throws when it writes a field that is not `Computed()`, raises a domain event, adds, removes or moves an item, initializes or drops a nested node, or resets or discards anything; use `OnChange` for those. A reaction triggered by its writes runs under its own rules: an `OnChange` watching a computed field (say, to announce that a total crossed a limit) may raise events and write other fields.

Watch **every value the calculation reads**. A computed reaction only runs when one of its watched paths changes, on edits and after a rebase alike, so an input it reads but does not watch leaves the value stale.

## OnChange vs Computed

| | `OnChange` | `Computed` |
| --- | --- | --- |
| Purpose | anything: side effects, events, resets, writes to other fields | recalculate computed fields from other values |
| May write | any field | only `Computed()` fields |
| May raise events, add, remove, move, reset, discard | yes | no (throws) |
| On edits (code and patches) | runs | runs |
| `Reset`, `Discard`, `Clear`, `NotifyReplaced()` | runs (`Replaced`) if it watches the replaced data | runs (`Replaced`) if it watches the replaced data, then every computed reaction runs once more |
| During a rebase | does not run | does not run |
| After a rebase, `root.Recompute(rebase)` | does not run | runs if the incoming commits changed a value it watches |
| After a draft migration, `root.Recompute()` | does not run | runs |
| Its output in the rebase review | the written fields are ordinary fields: conflicts are a choice | a `Computed` entry, recalculated, never a choice |

Why `OnChange` does not run after a rebase: the incoming commits already hold what their reactions did, since they ran when the other user made those edits, and the draft holds what its own reactions did. Running them again would raise their events twice, or reset or clear something again, and the user would read it as a change the rebase made. What neither side has calculated is the **combination**: a total over one user's changed line and another user's new line. That is exactly what the computed reactions recalculate.

A side effect that depends on the combination (for example, both edits together exceed a limit) is not caught by reactions after a rebase. Express it as a [validation rule](/behavior/validation), which runs when the draft is committed, or raise the event in the application when it commits.

## Change kinds

Structural changes notify reactions too, at the path of the item or slot. `context.Kind` tells them apart:

| `Kind` | Raised by | `OldValue` | `NewValue` |
| --- | --- | --- | --- |
| `Value` | field set or unset | previous value | new value |
| `Added` | collection item created (`Create`, `ADD`, seeds) | `null` | the item |
| `Added` | nested node initialized (setter, `INIT`, default type) | replaced type token, or `null` | the active node |
| `Removed` | collection item removed | item id | `null` |
| `Removed` | nested node dropped (setter to `null`, `DROP`) | dropped type token | `null` |
| `Moved` | collection item reordered (`MoveById`, `MOVE`) | old index | new index |
| `Replaced` | data replaced wholesale (`Reset`, `Discard`, `Clear`, `NotifyReplaced`) | `null` | `null` |

Watch structural changes with `Any()`:

```csharp
builder.OnChange(path => path.NestedNode(x => x.Party).Any(), x => x.OnPartyChanged);
builder.OnChange(path => path.Collection(x => x.LineItems).Any(), x => x.OnLineItemsChanged);
```

A newly created item or initialized nested node is reported after its defaults are applied. Dropping an empty slot or moving an item to its current position raises nothing.

## Keeping derived values fresh

`Reset()`, `Discard(path)` and `Clear()` (and their `RESET` / `DISCARD` patches) change data without a notification per value. Instead they raise `Replaced` once for every reaction that watches the affected path or anything beneath it, innermost nodes first, so a reaction that maintains a derived value — a line total, a grand total — runs again and recomputes from the current state. `ChangedPath` is the replaced path (empty when the reacting node itself was replaced). When the model has computed fields, every computed reaction then runs once more: a computed field inside the replaced data may be calculated from values outside it (a summary group over the items), so it is recalculated rather than left at its default or committed value.

A rebase and migrations work on overlays and snapshots, without a bound aggregate, so no reaction runs during them. Finish a rebase on the bound draft, so its computed fields are recalculated:

```csharp
overlay.BeginRebase(latest, missingCommits, definition);   // computed fields are not offered as conflicts
// ... resolve the conflicts ...
var rebase = overlay.FinishRebase();                       // what the incoming commits changed
var agreement = KVRootNode.Create<Agreement>(overlay, definition);
var recalculated = agreement.Recompute(rebase);            // runs the affected computed reactions only
```

Bind the draft **after** `FinishRebase()`: while a rebase is in progress the overlay already holds the merged item lists, but not yet the data of items upstream added, so it is no consistent view to bind. A draft bound earlier is bound again by `Recompute(rebase)`.

After a draft migration (`KVMigrator.RebaseDraft`), bind the draft and call `agreement.Recompute()`: it runs every computed reaction (or those under a path, `Recompute("/LineItems")`) and no `OnChange`. Both `Recompute` overloads return the computed fields that changed, with old and new values, like a patch's [change set](/patching/operations#change-sets).

`NotifyReplaced()` still runs every reaction, `OnChange` included, for code that changed the overlay directly and wants all side effects to follow. Prefer `Recompute(...)` where the changes came from other users' commits.

## Execution

- Reaction execution state is scoped to the root aggregate, so separate edits start cleanly.
- Writes made by reactions during a patch are part of that patch's [change set](/patching/operations#change-sets).
- A change made by a reaction runs the reactions watching it at once, before the first reaction continues.
- A reaction can therefore run more than once per edit and see an unfinished state: when `A` sets `B` and then `C`, a reaction watching both runs after each. The last run sees the final values. Avoid raising a domain event in such a reaction, as it would be raised each time.
- KVBind detects active reaction cycles such as `A -> B -> A` and stops a chain of more than 16 reactions, to catch runaway non-repeating chains. A total that rolls up level by level through nested items uses one reaction per level, so it works down to 16 levels.
- A reaction may remove the object that is just being created or reset (a default value can trigger it). Nothing of the object is left then, and `Create(...)` returns it detached.
- **A reaction that throws does not undo the edit.** The exception reaches the code that made the edit; the edit, and whatever the reactions wrote before the error, stay in the in-memory draft. The reactions that had not run yet are skipped. As after a failed patch, do not save the draft then: load it again.
