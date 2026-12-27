using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace x86cc.KVBind.Core.Model;

/// <summary>
/// Three-way merge of two change-sets over a common base snapshot: the draft (<c>ours</c>) and the
/// folded upstream commits (<c>theirs</c>). Both are <see cref="KVOverlay.Changes"/>-shaped maps over
/// the same base, so a rebase is the symmetric merge of two overlays sharing a base. Produces a review
/// list — real conflicts and non-conflicting incoming changes.
/// </summary>
/// <remarks>
/// The diff is driven entirely by the change-sets, bounded to the paths either side touched; the only
/// place the full base is consulted is to expand a prefix tombstone (e.g. <c>Remove("Claimant")</c>)
/// into the concrete leaves it deletes.
///
/// The review list has two classes of entry:
/// <list type="bullet">
///   <item><b>Conflicts</b> (Value / DeleteEdit / Structural / ElementOrder): both sides changed the same thing. No default — the user must choose.
///   ElementMerge (array elements added and removed on both sides) is a conflict too, but defaults to keeping both.</item>
///   <item><b>Incoming</b> (Incoming / IncomingItem): upstream changed something the draft did not touch. Defaults to accept; rejectable.</item>
///   <item><b>Fixed</b> (Order / Converged): reported with an outcome that cannot be chosen, e.g. both sides wrote the same value.</item>
/// </list>
/// </remarks>
public static class KVMerge
{
    private const string TypeSegment = "$type";

    private const string ItemsSegment = "$items";

    public static KVMergeResult Merge(
        KVSnapshot baseSnapshot,
        IReadOnlyDictionary<string, KVValue> theirs,
        IReadOnlyDictionary<string, KVValue> ours)
        => new MergeRun(baseSnapshot, theirs, ours).Run();

    // ── Helpers ──────────────────────────────────────────────────────────────────

    // Membership ids in array order, first occurrence wins. Order is part of the value: the merge
    // rebuilds $items from these lists, so a set here would make collection order depend on hashing.
    internal static List<string> ExtractItemIds(KVValue? value)
    {
        if (value is null || value == KVValue.Tombstone) return [];
        IEnumerable<string> ids = value.Value switch
        {
            string[] arr => arr,
            object[] arr => arr.OfType<string>(),
            JsonElement je when je.ValueKind == JsonValueKind.Array =>
                je.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(s => s.Length > 0),
            _ => []
        };
        return ids.Distinct(System.StringComparer.Ordinal).ToList();
    }

    internal static KVValue BuildItemsValue(IEnumerable<string> ids) => KVValue.FromObject(ids.ToArray());

    internal static string LastSegment(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }

    internal static bool ValueEquals(KVValue? a, KVValue? b)
    {
        if (a is null || b is null) return a is null && b is null;
        return a.Equals(b);
    }

    // One merge invocation: the shared state of the passes, which run in a fixed order (see Run).
    private sealed class MergeRun
    {
        private readonly KVSnapshot baseSnapshot;

        // The upstream change-set.
        private readonly KVDictionary theirs;

        // The draft change-set ("ours").
        private readonly KVDictionary changes;

        // "Theirs" resolved against the base: an overlay whose TryGet/IsRemoved give the upstream-effective
        // value at any path (their override, or the base value, or absent when they deleted it).
        private readonly KVOverlay theirsOverlay;

        // The leaf paths upstream actually changed vs base, as a store for its subtree lookups; the values are
        // only a mark.
        private readonly KVDictionary mainChanged;

        // Tracks every mainChanged path already represented by some entry (conflict or grouped incoming),
        // so the trailing scalar-incoming pass doesn't double-report.
        private readonly HashSet<string> consumed = new(System.StringComparer.Ordinal);

        private readonly List<KVConflict> conflicts = [];

        private readonly List<KVConflict> incoming = [];

        private readonly Dictionary<string, KVValue> mergedItemArrays = new(System.StringComparer.Ordinal);

        // Nodes and items one entry decides as a whole. Nothing beneath them gets an entry of its own: its
        // resolution would undo part of the outer one.
        private readonly HashSet<string> decided = new(System.StringComparer.Ordinal);

        public MergeRun(
            KVSnapshot baseSnapshot,
            IReadOnlyDictionary<string, KVValue> theirs,
            IReadOnlyDictionary<string, KVValue> ours)
        {
            this.baseSnapshot = baseSnapshot;
            this.theirs = new KVDictionary(theirs);
            this.changes = ours as KVDictionary ?? new KVDictionary(ours);
            this.theirsOverlay = KVOverlay.Create(baseSnapshot, "upstream");
            this.theirsOverlay.Changes = this.theirs;
            this.mainChanged = ComputeMainChanged(baseSnapshot, this.theirs);
        }

        public KVMergeResult Run()
        {
            this.DetectTypeChanges();
            this.MergeCollectionMemberships();
            this.DetectTombstoneConflicts();
            this.DetectValueConflicts();
            this.CollectRemainingIncoming();

            // Incoming entries default to "accept".
            foreach (var entry in this.incoming)
                entry.Resolution = KVConflictResolution.Theirs;

            var all = this.conflicts.Concat(this.incoming)
                .OrderBy(c => c.Path, System.StringComparer.Ordinal)
                .ToList();

            return new KVMergeResult(all, this.mergedItemArrays);
        }

        // Upserts that differ from base; prefix tombstones expanded against the base leaves they remove.
        private static KVDictionary ComputeMainChanged(KVSnapshot baseSnapshot, KVDictionary theirs)
        {
            KVValue mark = new KVValue<bool>(true);
            var changed = new KVDictionary();
            foreach (var (k, v) in theirs)
            {
                if (v == KVValue.Tombstone)
                {
                    foreach (var removed in baseSnapshot.Data.KeysUnder(k))
                        changed[removed] = mark;
                }
                else
                {
                    baseSnapshot.Data.TryGetValue(k, out var bv);
                    if (!ValueEquals(v, bv)) changed[k] = mark;
                }
            }

            return changed;
        }

        // Build the default (accept-all) merged membership array:
        //   target order, minus items ours cleanly deleted, then ours' additions in ours' order, then Case B
        //   items (tentative) in base order.
        private static List<string> BuildMergedIds(
            List<string> targetIds,
            HashSet<string> removedByOurs,
            List<string> addedByOurs,
            List<string> caseBConflicted)
        {
            var mergedIds = new List<string>();
            var mergedSet = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (var id in targetIds)
            {
                if (removedByOurs.Contains(id) && !caseBConflicted.Contains(id, System.StringComparer.Ordinal)) continue;
                if (mergedSet.Add(id)) mergedIds.Add(id);
            }

            foreach (var id in addedByOurs.Concat(caseBConflicted))
            {
                if (mergedSet.Add(id)) mergedIds.Add(id);
            }

            return mergedIds;
        }

        // True when ours moved items (the relative order of the items it shares with the base differs) and the
        // merged list does not keep that order for the items it shares with ours.
        private static bool LosesOrder(List<string> baseIds, List<string> ourIds, List<string> mergedIds)
        {
            var moved = !Shared(ourIds, baseIds).SequenceEqual(Shared(baseIds, ourIds), System.StringComparer.Ordinal);
            return moved && !Shared(ourIds, mergedIds).SequenceEqual(Shared(mergedIds, ourIds), System.StringComparer.Ordinal);
        }

        // The ids of order that also appear in other, in order's order.
        private static List<string> Shared(List<string> order, List<string> other)
        {
            var lookup = other.ToHashSet(System.StringComparer.Ordinal);
            return order.Where(lookup.Contains).ToList();
        }

        private static bool IsReservedLeaf(string key, string segment) =>
            string.Equals(key, segment, System.StringComparison.Ordinal)
            || key.EndsWith("/" + segment, System.StringComparison.Ordinal);

        private static string ParentPath(string key)
        {
            var slash = key.LastIndexOf('/');
            return slash < 0 ? string.Empty : key[..slash];
        }

        // Upstream-effective value at a path (false when upstream deleted it).
        private bool TheirsGet(string path, out KVValue? value) => this.theirsOverlay.TryGet(path, out value);

        private bool OverlayTouchedUnder(string path) => this.changes.ContainsUnder(path);

        private bool UpstreamHoldsUnder(string path) =>
            this.baseSnapshot.Data.KeysUnder(path).Concat(this.theirs.KeysUnder(path)).Any(key => this.TheirsGet(key, out _));

        private bool DraftDeletedAtOrAbove(string path) => this.changes.IsDeleted(path);

        private bool IsDecided(string path)
        {
            if (this.decided.Count == 0) return false;

            var lookup = this.decided.GetAlternateLookup<ReadOnlySpan<char>>();
            var ancestor = path.AsSpan();
            while (!lookup.Contains(ancestor))
            {
                var slash = ancestor.LastIndexOf('/');
                if (slash < 0) return false;
                ancestor = ancestor[..slash];
            }

            return true;
        }

        private void DecideAsAWhole(string path)
        {
            this.decided.Add(path);
            this.consumed.UnionWith(this.mainChanged.KeysUnder(path));
        }

        // True when the path is in a collection item that is not on both sides: one upstream removed, one it added
        // and the draft does not have, or one the draft removed. The membership pass decides those.
        private bool IsInItemAddedOrRemoved(string path)
        {
            for (var end = path.Length; end > 0; end = path.LastIndexOf('/', end - 1))
            {
                var slash = path.LastIndexOf('/', end - 1);
                if (slash < 0) return false;

                var itemsPath = KVPath.Combine(path[..slash], ItemsSegment);
                var draftChangedItems = this.changes.TryGetValue(itemsPath, out var ourItems);
                if (!draftChangedItems && !this.mainChanged.ContainsKey(itemsPath)) continue;

                var id = path[(slash + 1)..end];
                bool Lists(KVValue? items) => ExtractItemIds(items).Contains(id, System.StringComparer.Ordinal);

                this.TheirsGet(itemsPath, out var theirItems);
                var inBase = Lists(this.baseSnapshot.Data.GetValueOrDefault(itemsPath));
                if (inBase && draftChangedItems && !Lists(ourItems)) return true;
                if (inBase != Lists(theirItems) && (inBase || !this.OverlayTouchedUnder(path[..end]))) return true;
            }

            return false;
        }

        // ── Pass 0 — $type changes upstream made: conflicts and incoming node switches ──
        // Outermost nodes first (then by path, so the result never depends on the order the upstream commits
        // list their keys in). A switched node is decided as a whole and consumes everything beneath it, so a
        // nested node switched too (by upstream, or by both sides) is covered by the outer entry instead of
        // raising an overlapping one, whose resolution could undo part of the outer one.
        private void DetectTypeChanges()
        {
            var typeKeys = this.mainChanged.Keys
                .Concat(this.changes.Keys)
                .Where(k => IsReservedLeaf(k, TypeSegment))
                .Distinct(System.StringComparer.Ordinal)
                .OrderBy(k => k.Count(c => c == '/'))
                .ThenBy(k => k, System.StringComparer.Ordinal)
                .ToList();
            foreach (var key in typeKeys)
            {
                var nodePath = ParentPath(key);
                if (string.IsNullOrEmpty(nodePath)) continue;
                if (this.IsDecided(nodePath) || this.DraftDeletedAtOrAbove(nodePath) || this.IsInItemAddedOrRemoved(nodePath)) continue;

                if (this.DecideNodeTheDraftDroppedOrSwitched(key, nodePath) || !this.mainChanged.ContainsKey(key)) continue;

                this.baseSnapshot.Data.TryGetValue(key, out var baseType);
                var upstreamKeepsNode = this.TheirsGet(key, out var mainType);

                // Both sides switched the node, to different types: one whole-node choice.
                if (this.changes.TryGetValue(key, out var oursType) && oursType != KVValue.Tombstone)
                {
                    if (ValueEquals(oursType, mainType)) continue; // same type: merged leaf by leaf

                    this.AddStructural(nodePath, baseType, mainType, oursType);
                    continue;
                }

                if (this.OverlayTouchedUnder(nodePath))
                {
                    // Upstream dropped a node the draft edited beneath: keep the edited node, or drop it.
                    if (!upstreamKeepsNode)
                    {
                        this.AddDeletedUpstream(nodePath);
                        continue;
                    }

                    // Upstream switched the type of a node the draft edited beneath (its fields, or a nested
                    // node's type). Merging leaf by leaf would mix the two types' fields, so the whole node is
                    // one structural conflict.
                    this.AddStructural(nodePath, baseType, mainType, baseType);
                    continue;
                }

                this.incoming.Add(new KVConflict
                {
                    Path = nodePath, Kind = KVConflictKind.Incoming,
                    BaseValue = baseType, MainValue = mainType, OursValue = null,
                });
                this.DecideAsAWhole(nodePath);
            }
        }

        // A node the draft dropped, or switched to another type, while upstream changed something in it. The draft
        // records either leaf by leaf, so what upstream added there would otherwise end up in a node that is gone
        // or has another type. (Upstream switching the type too is handled with its other type changes.)
        private bool DecideNodeTheDraftDroppedOrSwitched(string key, string nodePath)
        {
            if (!this.changes.TryGetValue(key, out var oursType)
                || !this.baseSnapshot.Data.TryGetValue(key, out var baseType)
                || ValueEquals(oursType, baseType)
                || !this.mainChanged.ContainsUnder(nodePath))
            {
                return false;
            }

            var dropped = oursType == KVValue.Tombstone;
            var upstreamKeepsNode = this.TheirsGet(key, out var mainType);
            if (!dropped)
            {
                if (this.mainChanged.ContainsKey(key)) return false;
                this.AddStructural(nodePath, baseType, mainType, oursType);
                return true;
            }

            if (upstreamKeepsNode)
            {
                this.conflicts.Add(new KVConflict
                {
                    Path = nodePath, Kind = KVConflictKind.DeleteEdit,
                    BaseValue = baseType, MainValue = mainType, OursValue = null,
                });
            }

            this.DecideAsAWhole(nodePath); // with nothing to choose when both sides dropped it
            return true;
        }

        private void AddStructural(string nodePath, KVValue? baseType, KVValue? mainType, KVValue? oursType)
        {
            this.conflicts.Add(new KVConflict
            {
                Path = nodePath, Kind = KVConflictKind.Structural,
                BaseValue = baseType, MainValue = mainType, OursValue = oursType,
            });
            this.DecideAsAWhole(nodePath);
        }

        // Upstream deleted an item or nested node the draft edited.
        private void AddDeletedUpstream(string path)
        {
            this.conflicts.Add(new KVConflict
            {
                Path = path, Kind = KVConflictKind.DeleteEdit,
                BaseValue = null, MainValue = null, OursValue = KVValue.FromObject(true),
            });
            this.DecideAsAWhole(path);
        }

        // ── Pass 1 — collection membership ($items) ──────────────────────────────────
        // Only collections a side touched can differ: by their own $items, or because upstream deleted something
        // above them, which mainChanged lists. A membership neither side touched merges to itself.
        private void MergeCollectionMemberships()
        {
            var itemsKeys = this.mainChanged.Keys
                .Concat(this.theirs.Keys)
                .Concat(this.changes.Keys)
                .Where(k => IsReservedLeaf(k, ItemsSegment))
                .Distinct(System.StringComparer.Ordinal)
                .OrderBy(k => k.Count(c => c == '/')) // outer items first: they decide the collections inside them
                .ToList();

            foreach (var key in itemsKeys)
                this.MergeMembership(key);
        }

        private void MergeMembership(string key)
        {
            if (this.IsDecided(key)) return;
            if (this.DraftDeletedAtOrAbove(ParentPath(key))) return; // the tombstone pass decides what the draft deleted

            var collectionPath = ParentPath(key);
            this.TheirsGet(key, out var theirsItemsValue);
            var baseIds = ExtractItemIds(this.baseSnapshot.Data.GetValueOrDefault(key));
            var targetIds = ExtractItemIds(theirsItemsValue);

            // A draft that never touched this membership still has the base items, not an empty collection.
            var oursTouchedItems = this.changes.TryGetValue(key, out var oursItemsValue);
            var ourIds = oursTouchedItems ? ExtractItemIds(oursItemsValue) : baseIds;

            // Except keeps the order of its first sequence, so these lists carry array order; the sets are lookups only.
            var addedByOurs = ourIds.Except(baseIds, System.StringComparer.Ordinal).ToList();
            var removedByTarget = baseIds.Except(targetIds, System.StringComparer.Ordinal).ToList();
            var addedByTarget = targetIds.Except(baseIds, System.StringComparer.Ordinal);
            var addedByOursSet = addedByOurs.ToHashSet(System.StringComparer.Ordinal);
            var removedByOurs = baseIds.Except(ourIds, System.StringComparer.Ordinal).ToHashSet(System.StringComparer.Ordinal);

            this.AddItemsTheDraftRemovedInPlace(collectionPath, targetIds, removedByOurs);
            var caseBConflicted = this.AddDeletedItemConflicts(collectionPath, removedByTarget, removedByOurs);
            this.AddIncomingItemAdditions(collectionPath, addedByTarget, addedByOursSet);
            this.AddIncomingItemRemovals(collectionPath, removedByTarget, removedByOurs, caseBConflicted);

            // Upstream left the membership exactly as it was: the draft's list (its additions, removals and
            // order) stands as is. Otherwise the target's order is the frame, as built below.
            var targetUnchanged = targetIds.SequenceEqual(baseIds, System.StringComparer.Ordinal);
            var mergedIds = targetUnchanged
                ? ourIds
                : BuildMergedIds(targetIds, removedByOurs, addedByOurs, caseBConflicted);

            // The merged list is framed by the target's order: a reorder in the draft is lost. Report it.
            if (oursTouchedItems && !targetUnchanged && LosesOrder(baseIds, ourIds, mergedIds))
            {
                this.conflicts.Add(new KVConflict
                {
                    Path = collectionPath,
                    Kind = KVConflictKind.Order,
                    BaseValue = this.baseSnapshot.Data.GetValueOrDefault(key),
                    MainValue = theirsItemsValue,
                    OursValue = oursItemsValue,
                    Resolution = KVConflictResolution.Theirs
                });
            }

            this.consumed.Add(key);

            // A draft that edited $items always gets the merged array (it replaces the draft's own). An
            // untouched one is only seeded when the merge differs from the target; otherwise the target
            // shows through after the base swap and the draft stays free of a redundant $items entry.
            // A list the draft deleted and that stays empty stays deleted.
            if (oursItemsValue == KVValue.Tombstone && mergedIds.Count == 0) return;
            if (oursTouchedItems || !mergedIds.SequenceEqual(targetIds, System.StringComparer.Ordinal))
                this.mergedItemArrays[key] = BuildItemsValue(mergedIds);
        }

        // Conflict: ours removed an item upstream edited, with a node initialized again, which deletes leaf by leaf.
        // (An item removed by itself has its own tombstone, for the tombstone pass.)
        private void AddItemsTheDraftRemovedInPlace(string collectionPath, List<string> targetIds, HashSet<string> removedByOurs)
        {
            foreach (var id in targetIds.Where(removedByOurs.Contains))
            {
                var itemPath = KVPath.Combine(collectionPath, id);
                if (this.changes.ContainsKey(itemPath) || !this.mainChanged.ContainsUnder(itemPath)) continue;

                this.conflicts.Add(new KVConflict
                {
                    Path = itemPath, Kind = KVConflictKind.DeleteEdit,
                    BaseValue = KVValue.FromObject(true), MainValue = KVValue.FromObject(true), OursValue = null,
                });
                this.DecideAsAWhole(itemPath);
            }
        }

        // Conflict: target deleted an item ours edited (Case B). Returns the conflicted item ids.
        private List<string> AddDeletedItemConflicts(
            string collectionPath,
            List<string> removedByTarget,
            HashSet<string> removedByOurs)
        {
            var caseBConflicted = new List<string>();
            foreach (var id in removedByTarget)
            {
                if (removedByOurs.Contains(id))
                {
                    this.DecideAsAWhole(KVPath.Combine(collectionPath, id)); // both deleted: nothing to choose
                    continue;
                }

                if (!this.OverlayTouchedUnder(KVPath.Combine(collectionPath, id))) continue; // target deleted, ours untouched — incoming remove.

                caseBConflicted.Add(id);
                var itemPath = KVPath.Combine(collectionPath, id);
                this.AddDeletedUpstream(itemPath);
            }

            return caseBConflicted;
        }

        // Incoming: target added an item ours did not.
        private void AddIncomingItemAdditions(string collectionPath, IEnumerable<string> addedByTarget, HashSet<string> addedByOursSet)
        {
            foreach (var id in addedByTarget)
            {
                if (addedByOursSet.Contains(id)) continue;        // both added the same id — degenerate, treat as ours.
                var itemPath = KVPath.Combine(collectionPath, id);
                if (this.OverlayTouchedUnder(itemPath)) continue; // ours also touched — not a clean incoming add.

                this.incoming.Add(new KVConflict
                {
                    Path = itemPath, Kind = KVConflictKind.IncomingItem,
                    BaseValue = null, MainValue = KVValue.FromObject(true), OursValue = null,
                });
                this.DecideAsAWhole(itemPath);
            }
        }

        // Incoming: target removed an item ours did not touch.
        private void AddIncomingItemRemovals(
            string collectionPath,
            List<string> removedByTarget,
            HashSet<string> removedByOurs,
            List<string> caseBConflicted)
        {
            foreach (var id in removedByTarget)
            {
                if (removedByOurs.Contains(id)) continue;
                if (caseBConflicted.Contains(id, System.StringComparer.Ordinal)) continue;
                var itemPath = KVPath.Combine(collectionPath, id);

                this.incoming.Add(new KVConflict
                {
                    Path = itemPath, Kind = KVConflictKind.IncomingItem,
                    BaseValue = KVValue.FromObject(true), MainValue = null, OursValue = null,
                });
                this.DecideAsAWhole(itemPath);
            }
        }

        // ── Pass 2 — tombstone (delete/edit) conflicts ───────────────────────────────
        private void DetectTombstoneConflicts()
        {
            var tombstones = this.changes.Where(p => p.Value == KVValue.Tombstone).Select(p => p.Key).ToList();
            foreach (var tombstone in tombstones)
            {
                if (this.IsDecided(tombstone) || IsReservedLeaf(tombstone, ItemsSegment)) continue;

                var mainUnder = this.mainChanged.KeysUnder(tombstone).ToList();
                this.consumed.UnionWith(mainUnder);

                // A conflict when upstream changed something in what we deleted and still has it, even if all it did
                // was delete a part. If nothing is left there upstream, both sides deleted the same thing.
                if (mainUnder.Count == 0 || !this.UpstreamHoldsUnder(tombstone)) continue;

                this.baseSnapshot.Data.TryGetValue(tombstone, out var baseLeaf);
                this.TheirsGet(tombstone, out var mainLeaf);
                this.conflicts.Add(new KVConflict
                {
                    Path = tombstone, Kind = KVConflictKind.DeleteEdit,
                    BaseValue = baseLeaf, MainValue = mainLeaf, OursValue = null,
                });
            }
        }

        // ── Pass 3 — leaf value conflicts & convergent resyncs ───────────────────────
        private void DetectValueConflicts()
        {
            foreach (var path in this.mainChanged.Keys)
            {
                if (this.consumed.Contains(path)) continue;
                if (this.IsDecided(path)) continue;
                if (!this.changes.TryGetValue(path, out var oursValue) || oursValue == KVValue.Tombstone)
                    continue; // overlay didn't set this leaf — handled by the incoming pass below.

                this.TheirsGet(path, out var mainValue);
                this.baseSnapshot.Data.TryGetValue(path, out var baseValue);

                // Both sides wrote the same value: two edits met on the same data, so it is reported, but with a
                // fixed outcome — there is nothing to choose, so it is neither accepted nor rejected.
                if (ValueEquals(oursValue, mainValue))
                {
                    this.conflicts.Add(new KVConflict
                    {
                        Path = path, Kind = KVConflictKind.Converged,
                        BaseValue = baseValue, MainValue = mainValue, OursValue = oursValue,
                        Resolution = KVConflictResolution.Theirs,
                    });
                }
                else
                {
                    // An array both sides changed: an order-only difference is its own conflict, and additions
                    // and removals that combine cleanly default to keeping both. Anything else is a plain value.
                    var kind = KVConflictKind.Value;
                    KVValue? merged = null;
                    if (mainValue is not null && KVElementMerge.TryClassify(baseValue, oursValue, mainValue, out var elementKind, out var elementMerged))
                    {
                        kind = elementKind;
                        merged = elementMerged;
                    }

                    this.conflicts.Add(new KVConflict
                    {
                        Path = path, Kind = kind,
                        BaseValue = baseValue, MainValue = mainValue, OursValue = oursValue, MergedValue = merged,
                        Resolution = kind == KVConflictKind.ElementMerge ? KVConflictResolution.Both : KVConflictResolution.Unresolved,
                    });
                }

                this.consumed.Add(path);
            }
        }

        // ── Pass 4 — remaining incoming scalar changes (target changed, draft untouched) ──
        private void CollectRemainingIncoming()
        {
            foreach (var path in this.mainChanged.Keys)
            {
                if (this.consumed.Contains(path)) continue;
                if (this.changes.ContainsKey(path)) continue; // overlay touched it — already handled above.

                this.baseSnapshot.Data.TryGetValue(path, out var baseValue);
                this.TheirsGet(path, out var mainValue);
                this.incoming.Add(new KVConflict
                {
                    Path = path, Kind = KVConflictKind.Incoming,
                    BaseValue = baseValue, MainValue = mainValue, OursValue = null,
                });
            }
        }
    }
}

/// <summary>The result of <see cref="KVMerge.Merge"/>.</summary>
public sealed class KVMergeResult(
    IReadOnlyList<KVConflict> conflicts,
    IReadOnlyDictionary<string, KVValue> mergedItemArrays)
{
    /// <summary>The full review list — conflicts (need a decision) and incoming changes (default-accepted).</summary>
    public IReadOnlyList<KVConflict> Conflicts { get; } = conflicts;

    /// <summary>Auto-computed default (accept-all) membership arrays keyed by their $items path.</summary>
    public IReadOnlyDictionary<string, KVValue> MergedItemArrays { get; } = mergedItemArrays;
}
