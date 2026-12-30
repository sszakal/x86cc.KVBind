# KVBind performance on large and deep forms

Two kinds of form (see [README.md](README.md)):

- **Large, flat:** the generated `large-{N}` forms at 100, 500, 1000 and 2000 section fields: 25-field sections
  cycling through ten field kinds with their rules, plus 50 line items with a reaction-maintained total.
- **Deep, recursive:** `deep`, a component tree that can grow without limit, with about 1,000 field values at
  depth 1, 2, 3 and 4, and with about 10,000 and 20,000 values at depth 4.

Everything was measured on one machine, an Apple M3 Max (14 cores) on mains power with .NET 10.0.11 and Postgres 18
in a local container, between 28 and 30 December 2026, with Release builds. The runs over HTTP and those of
sections 4, 5 and 11 were made just before the last change of section 6, which mainly affects validation. Earlier
versions of this document used another machine, so its times cannot be compared with these. In-process times are
BenchmarkDotNet short runs (three iterations).

**In short:** KVBind's own work stays small. At 2000 fields a request spends **7.7 µs** binding, **9.0 µs** binding
and patching one field, **163 µs** validating, and **1.42 ms** applying 2000 field changes. At 20,000 values, binding and
patching one field takes **42.6 µs** and validating **1.27 ms**. A loaded aggregate takes about 130 to 160 bytes per
value. The rest of a request is storage I/O (Marten/Postgres) and the JSON for the client.

## 1. Large forms: in-process stages (BenchmarkDotNet)

`dotnet run -c Release --project x86cc.KVBind.Benchmarks -- --filter "*LargeForm*"`. The aggregate is
committed with every field set plus 50 lines. "100 changes" means a draft with 100 changed fields. Mean
time per operation, with allocation in parentheses.

| Stage | 100 fields | 500 | 1000 | 2000 |
|---|---:|---:|---:|---:|
| bind (load → typed root) | 5.0 µs (17 KB) | 5.8 µs (19 KB) | 6.2 µs (21 KB) | 7.7 µs (26 KB) |
| bind + patch 1 field | 5.8 µs (18 KB) | 6.4 µs (20 KB) | 7.1 µs (23 KB) | 9.0 µs (27 KB) |
| bind + patch 100 fields | 69.9 µs (124 KB) | 70.8 µs (126 KB) | 72.9 µs (128 KB) | 73.4 µs (133 KB) |
| bind + patch every field | 69.4 µs (124 KB) | 338 µs (566 KB) | 693 µs (1.0 MB) | 1.42 ms (2.1 MB) |
| validate (100 changes) | 30.3 µs (56 KB) | 59.9 µs (91 KB) | 92.9 µs (135 KB) | 163 µs (223 KB) |
| compute deltas (100 changes) | 16.8 µs (36 KB) | 18.2 µs (36 KB) | 17.8 µs (36 KB) | 18.1 µs (36 KB) |
| commit (validate + build, 100 changes) | 31.1 µs (56 KB) | 59.7 µs (91 KB) | 93.2 µs (135 KB) | 163 µs (223 KB) |
| rebase with 100 conflicts | 48.6 µs (113 KB) | 51.4 µs (113 KB) | 51.1 µs (113 KB) | 51.4 µs (113 KB) |
| write all fields as JSON (sample) | 42.1 µs (13 KB) | 80.6 µs (21 KB) | 121 µs (31 KB) | 208 µs (51 KB) |

- Binding is cheap because it is lazy: values are read when accessed, and the snapshot is shared, not copied.
  Patching costs about 0.6 µs per changed field, including type conversion, allowed values, `PatchReadOnly`,
  reactions and recording the patch's change set (`KVPatchResult.Changes`).
- Validation is a full evaluation, so it grows with the size of the form, not with the number of changes.
- Listing changes and rebasing depend on the number of changes and conflicts, not on the form's size.

Against plain C# objects (`--filter "*InitializeBenchmark*" "*GetBenchmark*" "*SetBenchmark*"`), for 134,752 values in
8,422 components:

| | plain objects | KVBind |
|---|---:|---:|
| build | 802 µs (3.2 MB) | 76 ms (136.4 MB) |
| read every property | 609 µs (647 KB) | 5.23 ms (1.5 MB) |
| write every property | 1.61 ms (3.2 MB) | 68 ms (99.6 MB) |

That is about 40 ns to read a property and 0.5 µs to write one: the price of tracking every change.

## 2. Large forms: end to end over HTTP

`dotnet run -c Release --project x86cc.KVBind.Benchmarks -- load http://localhost:5101 5 report.md`
runs requests one after another against the sample. Each round runs the full draft workflow for one aggregate. The
table shows the p50 round trip, the API's own total and the stages it reports in `Server-Timing` (the ⏱ panel in the
UI shows the same per request).

| 2000 fields | p50 | server | biggest stages (p50 ms) | response |
|---|---:|---:|---|---:|
| create | 4.3 ms | 4.1 | persist 1.94, project 1.01, bind 0.43, **commit 0.43**, **patch 0.02** | 32 KB |
| patch all 2000 fields | 21.5 ms | 19.9 | project 7.89, **patch 5.18**, persist 3.23 | 231 KB |
| patch 1 field (after 2000 + 50 lines) | 20.0 ms | 18.4 | project 10.02, load 4.37, persist 3.92, **patch 0.03** | 271 KB |
| get draft | 15.7 ms | 14.3 | project 9.88, load 4.44, bind 0.07 | 271 KB |
| validate | 6.1 ms | 5.8 | load 4.4, **validate 1.22**, bind 0.06 | — |
| commit | 28.7 ms | 28.4 | persist 11.34, project 7.77, load 5.39, **commit 1.07** | 52 KB |
| get snapshot | 5.0 ms | 4.7 | load 3.78, project 0.86, bind 0.05 | 51 KB |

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
| bind | 26.1 µs (89 KB) | 9.3 µs (30 KB) | 3.4 µs (13 KB) | 1.7 µs (7 KB) |
| write the whole tree as JSON (sample) | 107 µs (27 KB) | 141 µs (27 KB) | 142 µs (26 KB) | 176 µs (28 KB) |
| build the tree from empty | 1.81 ms (2.2 MB) | 1.85 ms (2.8 MB) | 2.08 ms (3.6 MB) | 2.82 ms (5.4 MB) |
| bind + patch 1 field at the deepest level | 28.8 µs (91 KB) | 12.3 µs (38 KB) | 8.5 µs (28 KB) | 9.7 µs (31 KB) |
| bind + patch 1 deepest price (updates every level above) | 29.3 µs (94 KB) | 15.7 µs (43 KB) | 13.6 µs (36 KB) | 16.2 µs (42 KB) |
| bind + patch every leaf's unit cost | 88.4 µs (187 KB) | 127 µs (244 KB) | 153 µs (291 KB) | 213 µs (402 KB) |
| bind + patch every field | 1.04 ms (1.6 MB) | 1.40 ms (2.2 MB) | 1.67 ms (2.9 MB) | 2.30 ms (4.3 MB) |
| bind + drop the first top-level subtree | 45.8 µs (113 KB) | 54.5 µs (129 KB) | 39.5 µs (97 KB) | 68.2 µs (162 KB) |
| validate (100 changes) | 58.2 µs (150 KB) | 63.1 µs (196 KB) | 59.3 µs (233 KB) | 66.4 µs (314 KB) |
| compute deltas (100 changes) | 82.3 µs (184 KB) | 132 µs (275 KB) | 138 µs (331 KB) | 177 µs (428 KB) |
| commit (validate + build, 100 changes) | 59.2 µs (150 KB) | 63.8 µs (196 KB) | 60.4 µs (233 KB) | 67.1 µs (315 KB) |
| rebase with 100 conflicts | 92.7 µs (206 KB) | 143 µs (283 KB) | 135 µs (307 KB) | 171 µs (376 KB) |

- **Depth costs little.** Validating and committing take the same time at every depth, and binding gets cheaper,
  because only the top level is bound until something deeper is read.
- **A change four levels down is cheap to propagate.** Setting the deepest price updates three assembly
  subtotals and the root total through cascading reactions for about 7 µs more than a plain write.
- **Writes get dearer with depth** (patch every field 1.0 → 2.3 ms): each write notifies more ancestors, and a cost
  change cascades through more levels.

End to end over HTTP (`-- load … deep`), depth 4, p50:

| deep, depth 4 | p50 | server | biggest stages (p50 ms) | response |
|---|---:|---:|---|---:|
| build the tree (1,239 operations) | 15.7 ms | 15.3 | **patch 6.59**, project 3.9, persist 2.93 | 186 KB |
| patch 1 deepest price | 9.6 ms | 9.2 | project 3.9, persist 3.02, load 2.08, **patch 0.08** | 186 KB |
| get draft | 6.4 ms | 5.9 | project 3.91, load 1.94, bind 0.01 | 186 KB |
| validate | 2.4 ms | 2.2 | load 1.97, **validate 0.22**, bind 0.01 | — |
| commit | 15.8 ms | 15.6 | persist 7.96, project 4.29, load 2.84, **commit 0.2** | 27 KB |

## 4. A long history on the deep form

`dotnet run -c Release --project x86cc.KVBind.Benchmarks -- history http://localhost:5101 1000 3 report.md`
builds the depth-4 tree through the API, a few edits per commit (open draft → patch 3 operations → commit),
then keeps re-editing every field until the aggregate has 1,000 commits; the tree is complete after 384.
Meanwhile four other users open drafts that end up 1, 10, 100 and 1,000 commits behind; each edits fields
the later commits change too and adds a component of its own. At the end they rebase, resolve, and commit.

Each commit as the history grows (p50 ms, round trip):

| Commits | open draft | patch | commit | commit's biggest stages |
|---|---:|---:|---:|---|
| 1–10 | 1.3 | 1.3 | 2.2 | load 1.08, persist 0.81, commit 0.01 |
| 11–100 | 1.4 | 1.6 | 2.9 | persist 1.33, load 1.19, commit 0.04 |
| 101–500 | 2.5 | 2.8 | 6.4 | persist 3.49, load 2.07, commit 0.14 |
| 501–1,000 | 4.0 | 4.2 | 9.9 | persist 4.8, load 3.18, commit 0.37 |

**The history's length costs nothing per request.** The growth follows the tree filling up (load and persist
carry the whole aggregate); the tree is complete after commit 384, so the last bucket is the steady state.

Reading at the end: the snapshot 2.5 ms (27 KB); a page of history (`?offset=&limit=50`) 3.1–3.6 ms (35–38 KB)
from either end; the largest page, 500 commits, 6.5 ms (346 KB).

Rebasing the drafts left behind, over HTTP. "Reviewed" counts the entries of the review list; an item or nested node
that was added, removed or replaced is one entry, with everything in it:

| Behind by | reviewed | conflicts (derived, auto-resolved) | begin rebase | resolve one | finish | commit |
|---:|---:|---:|---:|---:|---:|---:|
| 1 | 7 | 3 (0) | 20.3 ms | 10.1 ms | 10.2 ms | 8.2 ms |
| 10 | 31 | 14 (1) | 10.1 ms | 8.0 ms | 7.5 ms | 8.3 ms |
| 100 | 257 | 9 (0) | 12.3 ms | 10.5 ms | 9.5 ms | 8.1 ms |
| 1,000 | 8 | 0 (0) | 15.1 ms | — | 6.0 ms | 8.1 ms |

The same in process (`--filter "*DeepHistory*"`): a draft branched off the complete tree with 20
conflicting edits and its own component, rebased over `Behind` commits of 3 edits.

| Behind by | begin rebase | begin + resolve + finish + recompute + commit | replay the commits onto the base |
|---:|---:|---:|---:|
| 1 | 3.9 µs (12 KB) | 334 µs (741 KB) | 0.4 µs (2 KB) |
| 10 | 20.2 µs (45 KB) | 354 µs (780 KB) | 3.4 µs (10 KB) |
| 100 | 315 µs (541 KB) | 709 µs (1.3 MB) | 76.4 µs (207 KB) |
| 1,000 | 1.61 ms (3.1 MB) | 2.15 ms (3.8 MB) | 654 µs (2.0 MB) |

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
| deep, depth 1 | 1,084 | 162 KB | 81 KB | 97 KB | 31 KB | 153 | 74 KB | 4 KB |
| deep, depth 2 | 1,069 | 163 KB | 27 KB | 110 KB | 106 KB | 155 | 94 KB | 6 KB |
| deep, depth 3 | 994 | 153 KB | 11 KB | 113 KB | 121 KB | 157 | 110 KB | 8 KB |
| deep, depth 4 | 1,063 | 165 KB | 6 KB | 134 KB | 153 KB | 158 | 147 KB | 9 KB |
| deep, depth 4 | 9,888 | 1.5 MB | 50 KB | 1.2 MB | 900 KB | 158 | 1.4 MB | 11 KB |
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
| depth 4, 1063 values (45 components) | 1355 | 147 KB | 299 KB | 304 KB | 29 MB | 292 MB |
| depth 4, 2122 values (90 components) | 2705 | 294 KB | 596 KB | 570 KB | 58 MB | 582 MB |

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
| 100 | 225 MB / 235 MB | 3.8 / 5.9 ms | 0 |
| 300 | 236 MB / 256 MB | 2.8 / 4.1 ms | 0 |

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
| Every value read went through the check that copies lists, also numbers and dates that validation reads as `object` | KVBind `KVListValue` | such values skip it | validate 4,500 values 215 → 185 µs |

Protecting stored data has a price too. A list is copied each time its field is read or assigned, so reading a
five-element list takes about 45 ns instead of 18. Removing an item detaches everything inside it: 66 µs for an item
with 2,000 items in it, about 1.4 µs for a small one.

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
| bind | 1.7 µs (7 KB) | 17.2 µs (55 KB) | 32.9 µs (112 KB) |
| write the whole tree as JSON (sample) | 180 µs (28 KB) | 1.75 ms (252 KB) | 3.47 ms (512 KB) |
| build the tree from empty | 2.72 ms (5.4 MB) | 37 ms (51.4 MB) | 73 ms (105.2 MB) |
| bind + patch 1 field at the deepest level | 9.4 µs (31 KB) | 26.0 µs (80 KB) | 42.6 µs (136 KB) |
| bind + patch 1 deepest price (updates every level above) | 16.1 µs (42 KB) | 33.4 µs (90 KB) | 49.4 µs (147 KB) |
| bind + patch every leaf's unit cost | 207 µs (402 KB) | 2.31 ms (3.7 MB) | 5.13 ms (7.5 MB) |
| bind + patch every field | 2.30 ms (4.3 MB) | 30 ms (41.1 MB) | 60 ms (84.1 MB) |
| bind + drop the first top-level subtree | 68.3 µs (162 KB) | 154 µs (353 KB) | 231 µs (575 KB) |
| validate (100 changes) | 66.0 µs (314 KB) | 619 µs (2.9 MB) | 1.27 ms (6.0 MB) |
| compute deltas (100 changes) | 181 µs (428 KB) | 521 µs (1.2 MB) | 632 µs (1.5 MB) |
| commit (validate + build, 100 changes) | 66.4 µs (315 KB) | 612 µs (2.9 MB) | 1.21 ms (6.0 MB) |
| rebase with 100 conflicts | 166 µs (376 KB) | 387 µs (924 KB) | 441 µs (1.1 MB) |

- **Work on the whole aggregate is linear** in its size: building, writing the JSON and patching every field take about
  2× as long at 20,125 values as at 9,888.
- **Small edits hardly depend on it.** Patching one field at 20,125 values takes about 43 µs, and rebasing with 100
  conflicts 0.4 ms: only what is touched is looked at.

End to end over HTTP (`-- load http://localhost:5101 5 report.md "deep d4"`), p50 of 5 rounds, one request after
another:

| | 9,888 values | 20,125 | biggest stages at 20,125 (p50 ms) | response at 20,125 |
|---|---:|---:|---|---:|
| build the tree (11,564 / 23,541 operations) | 103 ms | 207 ms | project 81.97, **patch 55.64**, persist 53.12 | 3.5 MB |
| patch 1 deepest price | 85 ms | 166 ms | project 77.8, persist 48.4, load 31.47, **patch 0.08** | 3.5 MB |
| get draft | 54 ms | 111 ms | project 74.8, load 29.66, bind 0.06 | 3.5 MB |
| validate | 15 ms | 33 ms | load 29.61, **validate 2.73**, bind 0.06 | — |
| commit | 124 ms | 244 ms | persist 125.05, project 81.45, load 30.69, **commit 2.71** | 512 KB |
| get snapshot | 17 ms | 37 ms | load 29.47, project 6.21, bind 0.06 | 511 KB |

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
| 10 | 1 → 1 | 50 ms / 61 ms | 0.1 | 0.3 GB | 0 |
| 100 | 10 → 10 | 44 ms / 58 ms | 0.4 | 0.7 GB | 0 |
| 1,000 | 100 → 101 | 27 ms / 45 ms | 1.7 | 2.0 GB | 0 |
| 1,500 | 150 → 149 | 40 ms / 91 ms | 2.5 | 3.9 GB | 0 |
| 2,000 | 200 → 176 | 1.8 s / 5.4 s | 3.3 | 7.4 GB | 0 |
| 3,000 | 300 → 171 | 9.0 s / 13.6 s | 3.5 | 13.2 GB | 0 |
| 10,000 | 1,000 → 164 | 25.9 s / 34.7 s | 3.9 | 14.3 GB | 5,050 |

The API in a container next to Postgres (a Docker VM with 12 cores; RAM is the container's, so not quite the same
measure as above):

| Users | requests/s wanted → done | patch p50 / p95 | API CPU (cores) | API RAM, max | failed |
|---:|---:|---:|---:|---:|---:|
| 1,000 | 100 → 101 | 16 ms / 41 ms | 1.3 | 0.4 GB | 0 |
| 1,500 | 150 → 152 | 17 ms / 29 ms | 2.0 | 0.8 GB | 0 |
| 2,000 | 200 → 197 | 17 ms / 37 ms | 2.7 | 2.6 GB | 0 |
| 3,000 | 300 → 301 | 21 ms / 5.5 s | 4.0 | 5.7 GB | 0 |
| 4,000 | 400 → 400 | 52 ms / 10.6 s | 5.8 | 8.6 GB | 0 |

- **The limit is requests per second, not users:** about 170/s with the API on macOS, and beside Postgres 200/s with
  short response times. There 300 and 400/s are still served, but some requests wait for seconds.
- **On macOS the way to the container is the bottleneck.** The throughput stops growing while the API uses under 4 of
  14 cores: every request fetches the whole document through Docker's port forwarding.
- **Compared with the same run before the changes of section 6** (same machine): the limit rose from about 100 to
  170 requests/s on macOS. Beside Postgres 1,500 users went from a p95 of 8.7 s to 29 ms, and 2,000 users now fit. A
  request costs about 14 ms of CPU there instead of 55.
- **RAM follows the queue.** Past the limit every waiting request holds memory, so a server should cap concurrent
  requests and turn the rest away early instead of letting them time out.
