# KVBind performance on large and deep forms

Two kinds of form (see [README.md](README.md)):

- **Large, flat:** the generated `large-{N}` forms at 100, 500, 1000 and 2000 section fields: 25-field sections
  cycling through ten field kinds with their rules, plus 50 line items with a reaction-maintained total.
- **Deep, recursive:** `deep`, a component tree that can grow without limit, with about 1,000 field values at
  depth 1, 2, 3 and 4, and with about 10,000 and 20,000 values at depth 4.

Everything was measured on one machine, an Apple M3 Max (14 cores) on mains power with .NET 10.0.11 and Postgres 18
in a local container, on 27 December 2026, with Release builds. Earlier versions of this document used another
machine, so its times cannot be compared with these. In-process times are BenchmarkDotNet short runs (three
iterations).

**In short:** KVBind's own work stays small. At 2000 fields a request spends **7.8 µs** binding, **9.0 µs** binding
and patching one field, **155 µs** validating, and **1.36 ms** applying 2000 field changes. At 20,000 values, binding and
patching one field takes **41.4 µs** and validating **1.21 ms**. A loaded aggregate takes about 130 to 160 bytes per
value. The rest of a request is storage I/O (Marten/Postgres) and the JSON for the client.

## 1. Large forms: in-process stages (BenchmarkDotNet)

`dotnet run -c Release --project x86cc.KVBind.Benchmarks -- --filter "*LargeForm*"`. The aggregate is
committed with every field set plus 50 lines. "100 changes" means a draft with 100 changed fields. Mean
time per operation, with allocation in parentheses.

| Stage | 100 fields | 500 | 1000 | 2000 |
|---|---:|---:|---:|---:|
| bind (load → typed root) | 5.0 µs (17 KB) | 5.6 µs (19 KB) | 6.2 µs (21 KB) | 7.8 µs (26 KB) |
| bind + patch 1 field | 5.6 µs (18 KB) | 6.4 µs (20 KB) | 7.0 µs (23 KB) | 9.0 µs (27 KB) |
| bind + patch 100 fields | 66.6 µs (121 KB) | 67.5 µs (123 KB) | 69.5 µs (125 KB) | 71.3 µs (130 KB) |
| bind + patch every field | 67.5 µs (121 KB) | 330 µs (556 KB) | 660 µs (1.0 MB) | 1.36 ms (2.0 MB) |
| validate (100 changes) | 28.7 µs (55 KB) | 55.7 µs (86 KB) | 87.6 µs (125 KB) | 155 µs (203 KB) |
| compute deltas (100 changes) | 16.4 µs (36 KB) | 17.6 µs (36 KB) | 17.4 µs (36 KB) | 18.1 µs (36 KB) |
| commit (validate + build, 100 changes) | 30.1 µs (55 KB) | 56.0 µs (86 KB) | 88.6 µs (131 KB) | 154 µs (203 KB) |
| rebase with 100 conflicts | 47.1 µs (113 KB) | 50.3 µs (113 KB) | 49.4 µs (113 KB) | 49.2 µs (113 KB) |
| write all fields as JSON (sample) | 41.1 µs (13 KB) | 78.8 µs (21 KB) | 117 µs (31 KB) | 195 µs (51 KB) |

- Binding is cheap because it is lazy: values are read when accessed, and the snapshot is shared, not copied.
  Patching costs about 0.6 µs per changed field, including type conversion, allowed values, `PatchReadOnly`,
  reactions and recording the patch's change set (`KVPatchResult.Changes`).
- Validation is a full evaluation, so it grows with the size of the form, not with the number of changes.
- Listing changes and rebasing depend on the number of changes and conflicts, not on the form's size.

Against plain C# objects (`--filter "*InitializeBenchmark*" "*GetBenchmark*" "*SetBenchmark*"`), for 134,752 values in
8,422 components:

| | plain objects | KVBind |
|---|---:|---:|
| build | 802 µs (3.2 MB) | 77 ms (135.6 MB) |
| read every property | 477 µs (647 KB) | 5.61 ms (656 KB) |
| write every property | 1.58 ms (3.2 MB) | 66 ms (95.7 MB) |

That is about 40 ns to read a property and 0.5 µs to write one: the price of tracking every change.

## 2. Large forms: end to end over HTTP

`dotnet run -c Release --project x86cc.KVBind.Benchmarks -- load http://localhost:5101 5 report.md`
runs requests one after another against the sample. Each round runs the full draft workflow for one aggregate. The
table shows the p50 round trip, the API's own total and the stages it reports in `Server-Timing` (the ⏱ panel in the
UI shows the same per request).

| 2000 fields | p50 | server | biggest stages (p50 ms) | response |
|---|---:|---:|---|---:|
| create | 4.9 ms | 4.6 | persist 2.1, project 1.29, bind 0.45, **patch 0.02**, **commit 0.42** | 32 KB |
| patch all 2000 fields | 24.8 ms | 22.7 | project 10.9, **patch 4.14**, persist 3.86 | 231 KB |
| patch 1 field (after 2000 + 50 lines) | 24.7 ms | 22.5 | project 13.3, load 4.65, persist 4.2, **patch 0.03** | 271 KB |
| get draft | 20.2 ms | 18.3 | project 13.5, load 4.59, bind 0.06 | 271 KB |
| validate | 6.2 ms | 5.9 | load 4.95, **validate 0.97**, bind 0.06 | — |
| commit | 31.9 ms | 31.6 | persist 13.5, project 10.3, load 5.86, **commit 1.01** | 52 KB |
| get snapshot | 5.3 ms | 5.0 | load 4.08, project 0.86, bind 0.06 | 51 KB |

The KVBind stages are in bold. The rest is:

- **persist:** Marten writes whole documents. A draft document holds the draft's changes (here every field
  was changed, so that is the whole form); a commit writes the new snapshot, the change set, and a copy of
  the snapshot it replaced (see section 7).
- **load:** reading those documents back.
- **project:** the data as JSON plus, for a draft, a labelled change row per changed path. At 2000 changed fields that
  is about 2,350 rows, and they are most of this stage.

## 3. Deep, recursive forms

`deep` is a tree that can grow without limit: components (collection items) with their own `Measurements`
collection and an empty `Detail` slot; an `ASSEMBLY` in that slot holds components again, a `PURCHASED` part
ends the branch. Costs roll up through every level by change reactions (each assembly's `Subtotal`, the root's
`TotalCost`). The benchmark shapes have about 1,000 field values and the same 45 components (42 at depth 3)
at every depth, so only the depth changes: 45 flat (1,084 values), 15 × 3 (1,069), 6 × 7 (994) and 3 × 15
(1,063). Most values sit in the deepest level.

`dotnet run -c Release --project x86cc.KVBind.Benchmarks -- --filter "*DeepFormBenchmarks*"`

| Stage | depth 1 | 2 | 3 | 4 |
|---|---:|---:|---:|---:|
| bind | 25.3 µs (89 KB) | 8.7 µs (30 KB) | 3.3 µs (13 KB) | 1.7 µs (7 KB) |
| write the whole tree as JSON (sample) | 103 µs (27 KB) | 138 µs (27 KB) | 145 µs (26 KB) | 178 µs (28 KB) |
| build the tree from empty | 1.81 ms (2.1 MB) | 1.79 ms (2.8 MB) | 2.05 ms (3.6 MB) | 2.75 ms (5.3 MB) |
| bind + patch 1 field at the deepest level | 26.5 µs (91 KB) | 12.2 µs (38 KB) | 8.4 µs (28 KB) | 9.1 µs (31 KB) |
| bind + patch 1 deepest price (updates every level above) | 28.3 µs (94 KB) | 15.9 µs (42 KB) | 13.1 µs (35 KB) | 15.8 µs (41 KB) |
| bind + patch every leaf's unit cost | 89.3 µs (185 KB) | 126 µs (239 KB) | 149 µs (285 KB) | 203 µs (392 KB) |
| bind + patch every field | 989 µs (1.5 MB) | 1.39 ms (2.2 MB) | 1.67 ms (2.8 MB) | 2.30 ms (4.3 MB) |
| bind + drop the first top-level subtree | 43.1 µs (113 KB) | 52.3 µs (128 KB) | 39.4 µs (97 KB) | 67.4 µs (162 KB) |
| validate (100 changes) | 56.0 µs (146 KB) | 59.2 µs (191 KB) | 56.6 µs (229 KB) | 62.2 µs (310 KB) |
| compute deltas (100 changes) | 81.9 µs (184 KB) | 135 µs (275 KB) | 139 µs (331 KB) | 178 µs (428 KB) |
| commit (validate + build, 100 changes) | 56.5 µs (146 KB) | 59.3 µs (191 KB) | 56.8 µs (229 KB) | 63.7 µs (310 KB) |
| rebase with 100 conflicts | 94.3 µs (206 KB) | 139 µs (283 KB) | 139 µs (307 KB) | 165 µs (376 KB) |

- **Depth costs little.** Validating and committing take the same time at every depth, and binding gets cheaper,
  because only the top level is bound until something deeper is read.
- **A change four levels down is cheap to propagate.** Setting the deepest price updates three assembly
  subtotals and the root total through cascading reactions for about 7 µs more than a plain write.
- **Writes get dearer with depth** (patch every field 1.0 → 2.3 ms): each write notifies more ancestors, and a cost
  change cascades through more levels.

End to end over HTTP (`-- load … deep`), depth 4, p50:

| deep, depth 4 | p50 | server | biggest stages (p50 ms) | response |
|---|---:|---:|---|---:|
| build the tree (1,239 operations) | 12.0 ms | 11.7 | project 3.98, **patch 3.51**, persist 2.78 | 186 KB |
| patch 1 deepest price | 10.0 ms | 9.4 | project 4, persist 3.13, load 2.15, **patch 0.07** | 186 KB |
| get draft | 6.5 ms | 6.1 | project 3.99, load 1.99, bind 0.01 | 186 KB |
| validate | 2.6 ms | 2.4 | load 2.09, **validate 0.2**, bind 0.01 | — |
| commit | 16.2 ms | 15.9 | persist 8.22, project 4.32, load 2.94, **commit 0.18** | 27 KB |

## 4. A long history on the deep form

`dotnet run -c Release --project x86cc.KVBind.Benchmarks -- history http://localhost:5101 1000 3 report.md`
builds the depth-4 tree through the API, a few edits per commit (open draft → patch 3 operations → commit),
then keeps re-editing every field until the aggregate has 1,000 commits; the tree is complete after 384.
Meanwhile four other users open drafts that end up 1, 10, 100 and 1,000 commits behind; each edits fields
the later commits change too and adds a component of its own. At the end they rebase, resolve, and commit.

Each commit as the history grows (p50 ms, round trip):

| Commits | open draft | patch | commit | commit's biggest stages |
|---|---:|---:|---:|---|
| 1–10 | 1.3 | 1.4 | 2.2 | load 1.09, persist 0.78, commit 0.01 |
| 11–100 | 1.5 | 1.6 | 3.1 | persist 1.36, load 1.24, commit 0.04 |
| 101–500 | 2.6 | 2.7 | 6.6 | persist 3.59, load 2.11, commit 0.13 |
| 501–1,000 | 3.3 | 3.3 | 8.6 | persist 4.47, load 2.63, commit 0.2 |

**The history's length costs nothing per request.** The growth follows the tree filling up (load and persist
carry the whole aggregate); the tree is complete after commit 384, so the last bucket is the steady state.

Reading at the end: the snapshot 2.8 ms (27 KB); a page of history (`?offset=&limit=50`) 3.3–3.9 ms (33–37 KB)
from either end; the largest page, 500 commits, 6.6 ms (334 KB).

Rebasing the drafts left behind, over HTTP. "Reviewed" counts the entries of the review list; an item or nested node
that was added, removed or replaced is one entry, with everything in it:

| Behind by | reviewed | conflicts (derived, auto-resolved) | begin rebase | resolve one | finish | commit |
|---:|---:|---:|---:|---:|---:|---:|
| 1 | 7 | 3 (0) | 20.5 ms | 8.2 ms | 9.5 ms | 7.9 ms |
| 10 | 31 | 14 (1) | 10.7 ms | 7.7 ms | 7.0 ms | 8.1 ms |
| 100 | 257 | 9 (0) | 12.5 ms | 10.1 ms | 9.4 ms | 8.3 ms |
| 1,000 | 8 | 0 (0) | 15.5 ms | — | 5.8 ms | 8.0 ms |

The same in process (`--filter "*DeepHistory*"`): a draft branched off the complete tree with 20
conflicting edits and its own component, rebased over `Behind` commits of 3 edits.

| Behind by | begin rebase | begin + resolve + finish + recompute + commit | replay the commits onto the base |
|---:|---:|---:|---:|
| 1 | 4.1 µs (12 KB) | 329 µs (732 KB) | 0.4 µs (2 KB) |
| 10 | 19.7 µs (45 KB) | 348 µs (767 KB) | 3.9 µs (10 KB) |
| 100 | 308 µs (541 KB) | 712 µs (1.3 MB) | 76.8 µs (207 KB) |
| 1,000 | 1.62 ms (3.1 MB) | 2.12 ms (3.8 MB) | 661 µs (2.0 MB) |

Folding 1,000 commits (3,000 changes) into a rebase takes under 2 ms. This is the one place where the tree of path
segments costs more than the flat dictionary it replaced: a commit's changes are read back as full paths, so folding
and replaying long histories allocate more than before (3.1 MB and 2.0 MB for 1,000 commits).

## 5. Memory

`dotnet run -c Release --project x86cc.KVBind.Benchmarks -- memory report.md`. **Retained** is what stays
alive, measured on the live heap after full collections and averaged over 24 instances, each loaded from its
stored JSON as a request would load it. (The tables above show what each stage *allocates* in passing.)
"Field values" counts the 50 lines of the large forms too.

| Form | field values | loaded snapshot | + bound root | + every node visited | + after patching 100 fields | bytes per field value | stored as JSON | draft with 100 changes, as JSON |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| large-100 | 453 | 56 KB | 14 KB | 14 KB | 10 KB | 127 | 21 KB | 4 KB |
| large-500 | 853 | 107 KB | 16 KB | 17 KB | 10 KB | 128 | 36 KB | 4 KB |
| large-1000 | 1,353 | 171 KB | 18 KB | 20 KB | 10 KB | 129 | 56 KB | 4 KB |
| large-2000 | 2,353 | 295 KB | 23 KB | 26 KB | 10 KB | 128 | 95 KB | 4 KB |
| deep, depth 1 | 1,084 | 162 KB | 80 KB | 96 KB | 31 KB | 153 | 74 KB | 4 KB |
| deep, depth 2 | 1,069 | 163 KB | 27 KB | 109 KB | 106 KB | 155 | 94 KB | 6 KB |
| deep, depth 3 | 994 | 153 KB | 11 KB | 113 KB | 121 KB | 157 | 110 KB | 8 KB |
| deep, depth 4 | 1,063 | 165 KB | 6 KB | 134 KB | 152 KB | 158 | 147 KB | 9 KB |
| deep, depth 4 | 9,888 | 1.5 MB | 50 KB | 1.2 MB | 896 KB | 158 | 1.4 MB | 11 KB |
| deep, depth 4 | 20,125 | 3.1 MB | 101 KB | 2.5 MB | 1.2 MB | 158 | 2.8 MB | 11 KB |

- **Memory per value is constant:** about 130 bytes on a flat form and 155–158 on a deep one, whatever the size and
  the depth. An object's fields are stored under one node of a tree, so neither its path nor its id is repeated.
- **Declared names are shared by the whole process.** Two aggregates of a model share the names of their fields and
  collections, but not their item ids, values or trees, also when the same document is loaded twice. A *copy* of a
  loaded snapshot shares everything until it is written to: 200 copies of a 10,000-value snapshot take no measurable
  memory, 200 separate loads take 340 MB.
- **Real ids cost little.** These shapes have short ids (`c1-2`). With GUID ids 9,888 values take 1.7 MB instead of
  1.5 MB (6.6 MB when every value was stored under its full path).
- **The model on top is small.** Field groups are plain objects, and nodes are created on demand: a deep tree binds for
  6 KB at 1,000 values, and visiting every node of 45 components adds about 130 KB.

### Capacity: completely filled forms

`dotnet run -c Release --project x86cc.KVBind.Benchmarks -- capacity report.md`. **Held** is what one request
keeps alive while it works on the aggregate (loaded from its stored JSON, bound, every node visited); **per
request** is everything one draft edit allocates (load, bind, patch one field, write the JSON response), garbage
included.

| Form | stored keys | stored JSON | held in memory | allocated per request | 100 held | 1,000 held |
|---|---:|---:|---:|---:|---:|---:|
| flat, 1000 fields + 50 lines | 1405 | 56 KB | 191 KB | 289 KB | 19 MB | 186 MB |
| flat, 2000 fields + 50 lines | 2405 | 95 KB | 321 KB | 479 KB | 31 MB | 314 MB |
| depth 4, 1063 values (45 components) | 1355 | 147 KB | 298 KB | 303 KB | 29 MB | 291 MB |
| depth 4, 2122 values (90 components) | 2705 | 294 KB | 595 KB | 569 KB | 58 MB | 581 MB |

- **Requests per second are not aggregates in memory.** What is held at once is requests per second ×
  request time: at about 20 ms per request, 1,000 requests/s hold about 20. Keeping 100 or 1,000 aggregates loaded, as
  a cache would, costs the "held" columns.
- **The pressure is allocation, not residence:** 1,000 requests/s on the 2,000-field forms allocate about 0.5 GB of
  short-lived objects per second in KVBind and the JSON around it.

A steady rate against the API (`-- rate <apiUrl> <apiPid> <requests/s>`; the deep form with 2,122 values, 60% read a
draft, 30% patch a field, 10% read the snapshot; Linux only, so the API and the client ran in one container beside
Postgres):

| requests/s | API RAM, p50 / max | latency p50 / p99 | failed |
|---:|---:|---:|---:|
| 100 | 237 MB / 257 MB | 3.8 / 6.4 ms | 0 |
| 300 | 240 MB / 262 MB | 2.8 / 4.2 ms | 0 |

## 6. Hot spots found, and what was done

Before → after figures are from the run in which each change was made: the first nine rows from an AMD Ryzen 9
9950X, the rest from the machine of this document.

| Found | Where | Change | Effect |
|---|---|---|---|
| `Patch` computed the whole draft's deltas on every call, even when the caller never reads them | KVBind `KVRootNode.Patch` | `KVPatchResult.Changes` is the patch's own change set, recorded from the change notifications as it runs; the whole draft's changes are `GetAllChanges()` | patch 1 field at 2000 fields **95.5 → 27 µs**, 381 → 100 KB |
| Every stored value resolved its assembly-qualified type name again when read | KVBind `KVValueJsonConverter` | resolved types are cached by name | draft `load` stage 5.9 → about 4.3 ms at 2000 fields |
| Dropping (or re-initializing) a nested slot removed its keys one by one, and every removal rescanned all the draft's keys: quadratic in the subtree size | KVBind `KVNode.ClearNestedNodeModel` | one pass over the keys (`KVOverlay.ResetSubtree`) | drop a 15-component subtree **2.2 ms / 37.5 MB → 61 µs / 235 KB** |
| Every write checks each reaction's path pattern at every ancestor, and each check split the path into a new array | KVBind `KVPathPattern.Matches` | compares segments in place, no allocation | patch every field at depth 4: 4.31 → 2.86 ms, 10.1 → 4.0 MB |
| Change rows looked for a path's descendants by scanning every key, per change | sample `AggregateService` | field paths skip the check; other paths use a sorted key index | draft `project` 14 → 5 ms after a full patch at 2000 fields |
| Rebase read the whole history to find the commits since the draft's base | sample `AggregateService` | reads only the change sets since the base's timestamp | begin-rebase `load` about 10.5 → 6–7.5 ms with 1,000 commits |
| The history endpoint returned every change set (712 KB for 1,001) | sample API and UI | paged: `?offset=&limit=`, 50 by default, "Load more" in the UI | a page is 2.4–2.8 ms and 33–37 KB |
| Each quantity or cost change recomputed its level's whole total over all siblings | sample `DeepForm` reactions | a value change adjusts the total by the difference (the reaction's old and new value); only structural changes recount | patch every leaf's unit cost at depth 1: **792 → 101 µs**; patch every field 2.98 → 1.09 ms |
| A draft document stored a full copy of its base snapshot, written on every patch and read on every request | sample `AggregateDraftDocument` | a draft stores its changes and its base commit id (section 7) | draft document with 100 changes: 219 → 8 KB at 2000 fields; history run: patch 10.0 → 7.5 ms, commit 10.4 → 12.7 ms |
| Every stored value was parsed into its own `JsonDocument` and created by reflection | KVBind `KVValueJsonConverter` | values are read straight from the JSON, with one reader per type | load 9,888 values 8.2 → 3.3 ms, 12.3 → 4.3 MB |
| Each stored value carried its full .NET type name | KVBind `KVValueTypes` | short type codes (`{"t":"s","v":…}`) | stored JSON about 29% smaller |
| Listing a draft's changes walked the whole aggregate | KVBind `GetAllChanges` | only enters what the draft touched | 1 change in 9,888 values: 6.4 → 0.01 MB |
| Every value was stored under its full path, so item ids and field names were repeated in every key | KVBind `KVDictionary` | a tree of path segments; declared names are shared by all aggregates, copies share the tree until one writes | 9,888 values with GUID item ids: **6.6 → 1.7 MB** in memory; copy a snapshot 0.7 ms → under 1 µs; build the tree from empty 59 → 28 ms |
| Reading a property assembled its path and looked it up from the root | KVBind `KVModel` | each object remembers its place in the tree | read a property 82 → 29 ns |
| Rebase looked at every collection of the aggregate | KVBind `KVMerge` | only at what a side changed | 100 conflicts in 9,888 values: 1.8 → 0.4 ms |
| A response built a tree of JSON objects and then wrote it | sample `AggregateDataProjector` | writes the JSON directly | 9,888 values: 6.3 → 0.25 MB |

## 7. How drafts are stored

A draft document holds the draft's changes and the id of the commit they are based on. Its base snapshot is
the aggregate's own document while the draft is up to date. When a commit replaces that snapshot, the
replaced one is kept as a separate document, because another draft may still be based on it; it is deleted
by a later commit once no draft refers to it. So a single writer has at most one kept copy, and a draft left
behind keeps exactly the snapshot it needs until it rebases.

The trade: every patch and every draft read gets cheaper (the draft document is as small as its changes),
and every commit writes one more document. When this was introduced, a patch in the history run went from 10.0 to 7.5 ms and a commit
from 10.4 to 12.7 ms; a save-every-three-edits cycle (open, patch, commit) costs about the same as before,
and anything with more than one patch per commit comes out ahead.

## 8. Hot spots that remain

- **Draft responses carry everything:** the data and a row per change, 270 KB at 2000 fields and 3.5 MB at 20,000
  values when everything was changed. A production client would ask for one section at a time and fetch changes on
  demand. This is the largest part of most requests (`project`), and most of it is the change rows.
- **Every request loads the whole aggregate from Postgres.** Copies of a loaded snapshot are free now, so caching
  committed snapshots by commit id would spare most of it.
- **Working on full paths** (folding many commits, migrations, reading a value by its path) creates or takes apart path
  strings that the tree no longer holds. Reading properties does not.
- **Validate re-evaluates every rule.** Fine at these sizes; a very large form could validate the changed scope only.

## 9. The UI at 2000 fields

The editor renders one level at a time: section cards, then a section's 25 fields. So a 2000-field form
renders no more inputs than a 100-field one. Field edits are batched into one patch (on navigation,
"Save now", or every 10 s). Collections are paged 50 items at a time. Whether a field changed is checked
against a set built once per response, not by scanning every changed path per field.

## 10. Growing to 10,000 and 20,000 values

The depth-4 tree of section 3 with more top-level components, so only the size changes: 3, 28 and 57 of them
(45, 420 and 855 components in all). The values come from many items, not from a schema that declares that many
fields.

`dotnet run -c Release --project x86cc.KVBind.Benchmarks -- --filter "*DeepFormSize*"`. Mean time per operation,
with allocation in parentheses.

| Stage | 1,063 values | 9,888 | 20,125 |
|---|---:|---:|---:|
| bind | 1.6 µs (7 KB) | 15.6 µs (55 KB) | 32.1 µs (111 KB) |
| write the whole tree as JSON (sample) | 179 µs (28 KB) | 1.76 ms (252 KB) | 3.52 ms (512 KB) |
| build the tree from empty | 2.73 ms (5.3 MB) | 36 ms (50.8 MB) | 75 ms (104.1 MB) |
| bind + patch 1 field at the deepest level | 9.3 µs (31 KB) | 24.7 µs (79 KB) | 41.4 µs (135 KB) |
| bind + patch 1 deepest price (updates every level above) | 15.8 µs (41 KB) | 31.9 µs (90 KB) | 48.1 µs (146 KB) |
| bind + patch every leaf's unit cost | 201 µs (392 KB) | 2.22 ms (3.6 MB) | 5.02 ms (7.4 MB) |
| bind + patch every field | 2.29 ms (4.3 MB) | 29 ms (40.7 MB) | 58 ms (83.2 MB) |
| bind + drop the first top-level subtree | 68.7 µs (162 KB) | 144 µs (352 KB) | 229 µs (573 KB) |
| validate (100 changes) | 63.8 µs (310 KB) | 577 µs (2.9 MB) | 1.21 ms (5.9 MB) |
| compute deltas (100 changes) | 180 µs (428 KB) | 519 µs (1.2 MB) | 622 µs (1.5 MB) |
| commit (validate + build, 100 changes) | 63.7 µs (310 KB) | 585 µs (2.9 MB) | 1.17 ms (5.9 MB) |
| rebase with 100 conflicts | 162 µs (376 KB) | 393 µs (924 KB) | 457 µs (1.1 MB) |

- **Work on the whole aggregate is linear** in its size: building, writing the JSON and patching every field take about
  2× as long at 20,125 values as at 9,888.
- **Small edits hardly depend on it.** Patching one field at 20,125 values takes about 41 µs, and rebasing with 100
  conflicts 0.4 ms: only what is touched is looked at.

End to end over HTTP (`-- load http://localhost:5101 5 report.md "deep d4"`), p50 of 5 rounds, one request after
another:

| | 9,888 values | 20,125 | biggest stages at 20,125 (p50 ms) | response at 20,125 |
|---|---:|---:|---|---:|
| build the tree (11,564 / 23,541 operations) | 103 ms | 208 ms | project 79.9, **patch 56.01**, persist 53.2 | 3.5 MB |
| patch 1 deepest price | 85 ms | 167 ms | project 77.9, persist 48.5, load 31.7, **patch 0.07** | 3.5 MB |
| get draft | 57 ms | 113 ms | project 77.2, load 29.1, bind 0.06 | 3.5 MB |
| validate | 16 ms | 33 ms | load 30.2, **validate 2.56**, bind 0.05 | — |
| commit | 128 ms | 253 ms | persist 129, project 84.3, load 31.2, **commit 2.93** | 512 KB |
| get snapshot | 17 ms | 36 ms | load 29, project 6.26, bind 0.06 | 511 KB |

- **Every request is storage and JSON.** After a full build each draft response carries the whole tree and all its
  change rows, even for a one-field patch. Building is the one request where KVBind is a large stage, about a quarter.

## 11. Many users at once

`users` simulates people editing: 20 documents of 9,888 values, a draft per user, and one request per user about
every 10 s (80% patch three fields, 15% read the draft, 5% validate; nobody commits). A user waits for the answer
before the next request, so past the limit the queue grows rather than the throughput. 30 s measured per row after
a 15 s warm-up, one run each, a fresh API process per row. The API, Postgres and the simulated users share the machine,
so these are limits of that setup, not of a server.

The API on macOS, Postgres in Docker:

| Users | requests/s wanted → done | patch p50 / p95 | API CPU (cores) | API RAM, max | failed |
|---:|---:|---:|---:|---:|---:|
| 10 | 1 → 1 | 49 ms / 58 ms | 0.1 | 0.3 GB | 0 |
| 100 | 10 → 10 | 42 ms / 59 ms | 0.3 | 0.7 GB | 0 |
| 1,000 | 100 → 101 | 25 ms / 42 ms | 1.7 | 1.8 GB | 0 |
| 1,500 | 150 → 150 | 41 ms / 119 ms | 2.5 | 3.9 GB | 0 |
| 2,000 | 200 → 176 | 1.6 s / 2.9 s | 3.3 | 7.4 GB | 0 |
| 3,000 | 300 → 172 | 8.6 s / 13.7 s | 3.6 | 13.0 GB | 0 |
| 10,000 | 1,000 → 169 | 24.9 s / 34.6 s | 3.8 | 14.4 GB | 4,947 |

The API in a container next to Postgres (a Docker VM with 12 cores; RAM is the container's, so not quite the same
measure as above):

| Users | requests/s wanted → done | patch p50 / p95 | API CPU (cores) | API RAM, max | failed |
|---:|---:|---:|---:|---:|---:|
| 1,000 | 100 → 101 | 16 ms / 24 ms | 1.3 | 0.5 GB | 0 |
| 1,500 | 150 → 152 | 17 ms / 41 ms | 2.1 | 0.7 GB | 0 |
| 2,000 | 200 → 201 | 18 ms / 41 ms | 2.8 | 3.7 GB | 0 |
| 3,000 | 300 → 311 | 22 ms / 7.8 s | 4.1 | 5.3 GB | 0 |
| 4,000 | 400 → 400 | 41 ms / 11.6 s | 5.7 | 8.9 GB | 0 |

- **The limit is requests per second, not users:** about 170/s with the API on macOS, and beside Postgres 200/s with
  short response times. There 300 and 400/s are still served, but some requests wait for seconds.
- **On macOS the way to the container is the bottleneck.** The throughput stops growing while the API uses under 4 of
  14 cores: every request fetches the whole document through Docker's port forwarding.
- **Compared with the same run before the changes of section 6** (same machine): the limit rose from about 100 to
  170 requests/s on macOS. Beside Postgres 1,500 users went from a p95 of 8.7 s to 41 ms, and 2,000 users now fit. A request
  costs about 14 ms of CPU there instead of 55.
- **RAM follows the queue.** Past the limit every waiting request holds memory, so a server should cap concurrent
  requests and turn the rest away early instead of letting them time out.
