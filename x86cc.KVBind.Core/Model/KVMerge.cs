using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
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

    // What one side did to an object: a collection item, a nested node or a field group. The stored changes express
    // a deletion by a marker on the object or on one it is in, a missing $type, or an id gone from $items; only MineOf
    // and TheirsOf know them.
    private enum Did
    {
        Nothing,
        Edited, // something in it, it is still the same object
        Added,
        Removed,
        Replaced, // it has another type
    }

    private enum ObjectKind
    {
        Item, // listed in the $items of its collection
        Node, // has a $type of its own
        Group, // neither: it has no identity, only its fields count
    }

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

    // One merge: a single walk down the objects upstream changed. Where only upstream did something, that is
    // incoming; where both did, the object is one choice (Decide), unless both only edited it, or gave it the same
    // type: then the walk goes on inside. So nothing beneath an entry ever gets an entry of its own.
    private sealed class MergeRun
    {
        // Stands in an entry for an object without a type of its own; null means that a side does not have it.
        private static readonly KVValue Exists = KVValue.FromObject(true);

        private readonly KVSnapshot baseSnapshot;

        // The draft's changes ("ours").
        private readonly KVDictionary mine;

        // Upstream's changes over the base; its TryGet gives the value upstream ended up with.
        private readonly KVOverlay theirs;

        // The leaves upstream really changed, a deleted subtree expanded. The values are only a mark.
        private readonly KVDictionary changedByTheirs;

        private readonly List<KVConflict> entries = [];

        private readonly Dictionary<string, KVValue> mergedItemArrays = new(System.StringComparer.Ordinal);

        public MergeRun(
            KVSnapshot baseSnapshot,
            IReadOnlyDictionary<string, KVValue> theirs,
            IReadOnlyDictionary<string, KVValue> ours)
        {
            this.baseSnapshot = baseSnapshot;
            this.mine = ours as KVDictionary ?? new KVDictionary(ours);
            this.theirs = KVOverlay.Create(baseSnapshot, "upstream");
            this.theirs.Changes = new KVDictionary(theirs);
            this.changedByTheirs = ExpandChanges(baseSnapshot, this.theirs);
        }

        public KVMergeResult Run()
        {
            this.MergeInside(string.Empty);
            return new KVMergeResult([.. this.entries.OrderBy(entry => entry.Path, System.StringComparer.Ordinal)], this.mergedItemArrays);
        }

        // Upserts that differ from the base; deleted and replaced objects expanded to the base leaves that are gone.
        private static KVDictionary ExpandChanges(KVSnapshot baseSnapshot, KVOverlay theirs)
        {
            KVValue mark = new KVValue<bool>(true);
            var changed = new KVDictionary();
            foreach (var (path, value) in theirs.Changes)
            {
                if (value == KVValue.Tombstone)
                {
                    foreach (var removed in baseSnapshot.Data.KeysUnder(path))
                        changed[removed] = mark;
                }
                else if (value == KVValue.Replaced)
                {
                    foreach (var removed in baseSnapshot.Data.KeysUnder(path).Where(key => !theirs.TryGet(key, out _)))
                        changed[removed] = mark;
                }
                else if (!value.Equals(baseSnapshot.Data.GetValueOrDefault(path)))
                {
                    changed[path] = mark;
                }
            }

            return changed;
        }

        // For an item the list decides whether it is there; for a node its type does.
        private static Did DidToType(bool isItem, KVValue? before, KVValue? after)
        {
            if (ValueEquals(before, after)) return Did.Edited;
            if (before is null && !isItem) return Did.Added;
            return after is null && !isItem ? Did.Removed : Did.Replaced;
        }

        // True when the draft moved items (the ones it shares with the base are in another order) and the merged list
        // does not keep that order for the items it shares with the draft.
        private static bool LosesOrder(List<string> before, List<string> own, List<string> merged)
        {
            var moved = !Shared(own, before).SequenceEqual(Shared(before, own), System.StringComparer.Ordinal);
            return moved && !Shared(own, merged).SequenceEqual(Shared(merged, own), System.StringComparer.Ordinal);
        }

        // The ids of order that also appear in other, in order's order.
        private static List<string> Shared(List<string> order, List<string> other)
        {
            var lookup = other.ToHashSet(System.StringComparer.Ordinal);
            return order.Where(lookup.Contains).ToList();
        }

        // ── The walk ─────────────────────────────────────────────────────────────

        // An object both sides still have, and as the same thing: its fields, its items, the objects in it.
        private void MergeInside(string path)
        {
            var (fields, objects) = this.changedByTheirs.NamesIn(path);
            foreach (var field in fields)
            {
                if (field != ItemsSegment) this.MergeField(KVPath.Combine(path, field));
            }

            var items = this.ItemsOf(path);
            if (items is not null) this.MergeItemList(path, items);

            // An item can be added or removed without holding any data.
            foreach (var name in objects.Union(items?.ChangedByTheirs ?? [], System.StringComparer.Ordinal))
                this.MergeObject(KVPath.Combine(path, name), name, items);
        }

        private void MergeObject(string path, string name, ItemLists? items)
        {
            var typePath = KVPath.Combine(path, TypeSegment);
            var isItem = items is not null && items.Knows(name);
            if (!isItem && !this.changedByTheirs.ContainsKey(typePath) && !this.TryGetMine(typePath, out _) && !this.mine.HasTombstone(path))
            {
                // Neither side did anything to the object itself: the usual case on the way down to a change.
                this.MergeInside(path);
                return;
            }

            var types = this.TypesOf(typePath);
            var kind = types.IsTyped ? ObjectKind.Node : ObjectKind.Group;
            if (isItem) kind = ObjectKind.Item;
            if (kind == ObjectKind.Group)
            {
                this.MergeGroup(path);
                return;
            }

            var mineDid = this.MineOf(path, name, isItem ? items : null, types);
            var theirsDid = this.TheirsOf(path, name, isItem ? items : null, types);
            switch (mineDid, theirsDid)
            {
                case (_, Did.Nothing):
                case (Did.Removed, Did.Removed):
                    break;

                case (Did.Nothing, Did.Edited):
                    this.MergeInside(path);
                    break;

                case (Did.Nothing, _):
                    this.AddIncomingObject(path, kind, theirsDid, types);
                    break;

                case (Did.Removed, _):
                    this.AddDeleteEdit(path, types.Base ?? Exists, types.Theirs ?? Exists, mine: null);
                    break;

                case (Did.Replaced, Did.Removed) when kind == ObjectKind.Node:
                    this.AddStructural(path, types);
                    break;

                case (_, Did.Removed):
                    this.AddDeleteEdit(path, types.Base ?? Exists, theirs: null, types.Mine ?? Exists);
                    break;

                // Both edited, added or replaced it. With the same type its contents can be merged; with different
                // types that would mix the fields of both.
                default:
                    if (ValueEquals(types.Mine, types.Theirs)) this.MergeInside(path);
                    else this.AddStructural(path, types);
                    break;
            }
        }

        // A group has no identity: only the draft deleting it as a whole is one choice.
        private void MergeGroup(string path)
        {
            if (!this.mine.HasTombstone(path)) this.MergeInside(path);
            else if (this.TheirsHoldSomethingIn(path)) this.AddDeleteEdit(path, Exists, Exists, mine: null);
        }

        // ── What a side did to an item or node ───────────────────────────────────

        private Did MineOf(string path, string name, ItemLists? items, Types types)
        {
            if (this.mine.HasTombstone(path)) return Did.Removed;
            if (items is not null && items.IsInBase(name) != items.IsInMine(name)) return items.IsInBase(name) ? Did.Removed : Did.Added;
            if (!this.MineTouches(path)) return Did.Nothing;
            return DidToType(items is not null, types.Base, types.Mine);
        }

        private Did TheirsOf(string path, string name, ItemLists? items, Types types)
        {
            if (items is not null && items.IsInBase(name) != items.IsInTheirs(name)) return items.IsInBase(name) ? Did.Removed : Did.Added;
            if (!this.changedByTheirs.ContainsUnder(path)) return Did.Nothing;
            return DidToType(items is not null, types.Base, types.Theirs);
        }

        private Types TypesOf(string key)
        {
            var before = this.baseSnapshot.Data.GetValueOrDefault(key);
            this.theirs.TryGet(key, out var upstream);
            return new Types(before, this.MineAt(key, before), upstream);
        }

        // The draft's value of a leaf in an object it did not delete: null when it deleted the leaf.
        private KVValue? MineAt(string path, KVValue? before)
        {
            if (!this.TryGetMine(path, out var value)) return before;
            return value == KVValue.Tombstone ? null : value;
        }

        // The draft's change to a leaf: what it wrote there, or a deletion of what the base has. In a replaced object
        // that is every base leaf the draft does not write again.
        private bool TryGetMine(string path, [NotNullWhen(true)] out KVValue? value)
        {
            if (this.mine.TryGetValue(path, out value) && value != KVValue.Replaced) return true;
            value = this.IsInReplaced(path) && this.baseSnapshot.Data.ContainsKey(path) ? KVValue.Tombstone : null;
            return value is not null;
        }

        private bool MineTouches(string path) =>
            this.mine.ContainsUnder(path) || (this.IsInReplaced(path) && this.baseSnapshot.ContainsPathOrDescendant(path));

        private bool IsInReplaced(string path) => this.mine.CoverOf(path) == KVDictionary.Cover.Replaced;

        private bool TheirsHoldSomethingIn(string path) =>
            this.baseSnapshot.Data.KeysUnder(path).Concat(this.theirs.Changes.KeysUnder(path)).Any(key => this.theirs.TryGet(key, out _));

        // ── Fields ───────────────────────────────────────────────────────────────

        // A field upstream changed.
        private void MergeField(string path)
        {
            var baseValue = this.baseSnapshot.Data.GetValueOrDefault(path);
            this.theirs.TryGet(path, out var theirValue);
            if (!this.TryGetMine(path, out var myValue))
            {
                this.AddIncoming(path, KVConflictKind.Incoming, baseValue, theirValue);
                return;
            }

            if (myValue == KVValue.Tombstone)
            {
                if (theirValue is not null) this.AddDeleteEdit(path, baseValue, theirValue, mine: null);
                return;
            }

            // Both sides wrote the same value: two edits met on the same data, so it is reported, but with a fixed
            // outcome — there is nothing to choose, so it is neither accepted nor rejected.
            if (ValueEquals(myValue, theirValue))
            {
                this.entries.Add(new KVConflict
                {
                    Path = path, Kind = KVConflictKind.Converged,
                    BaseValue = baseValue, MainValue = theirValue, OursValue = myValue,
                    Resolution = KVConflictResolution.Theirs,
                });
                return;
            }

            // An array both sides changed: an order-only difference is its own conflict, and additions and removals
            // that combine cleanly default to keeping both. Anything else is a plain value.
            var kind = KVConflictKind.Value;
            KVValue? merged = null;
            if (theirValue is not null && KVElementMerge.TryClassify(baseValue, myValue, theirValue, out var elementKind, out var elementMerged))
            {
                kind = elementKind;
                merged = elementMerged;
            }

            this.entries.Add(new KVConflict
            {
                Path = path, Kind = kind,
                BaseValue = baseValue, MainValue = theirValue, OursValue = myValue, MergedValue = merged,
                Resolution = kind == KVConflictKind.ElementMerge ? KVConflictResolution.Both : KVConflictResolution.Unresolved,
            });
        }

        // ── The list of a collection's items ─────────────────────────────────────

        // Null when neither side touched which items the path holds: then no item came or went, and one that was
        // edited or got another type is told by its $type, like a nested node.
        private ItemLists? ItemsOf(string path)
        {
            var key = KVPath.Combine(path, ItemsSegment);
            var isMineTouched = this.TryGetMine(key, out var own);
            if (!isMineTouched && !this.changedByTheirs.ContainsKey(key)) return null;

            var before = this.baseSnapshot.Data.GetValueOrDefault(key);
            this.theirs.TryGet(key, out var upstream);
            return new ItemLists(ExtractItemIds(before), ExtractItemIds(isMineTouched ? own : before), ExtractItemIds(upstream), isMineTouched);
        }

        // Builds the list for the default choices: upstream's order without what the draft removed, then the draft's
        // additions, then the items upstream deleted but the draft edited (kept until that is decided). When
        // upstream left the list alone, the draft's stands as it is.
        private void MergeItemList(string path, ItemLists items)
        {
            var key = KVPath.Combine(path, ItemsSegment);
            var isUnchangedByTheirs = items.Theirs.SequenceEqual(items.Base, System.StringComparer.Ordinal);
            var merged = items.Mine;
            if (!isUnchangedByTheirs)
            {
                var kept = items.Theirs.Where(id => items.IsInMine(id) || !items.IsInBase(id));
                var added = items.Mine.Where(id => !items.IsInBase(id));
                var undecided = items.Base.Where(id => !items.IsInTheirs(id) && items.IsInMine(id) && this.MineTouches(KVPath.Combine(path, id)));
                merged = kept.Concat(added).Concat(undecided).Distinct(System.StringComparer.Ordinal).ToList();
            }

            this.TryGetMine(key, out var own);

            // A reorder in the draft that upstream's order overrides is lost. Report it.
            if (items.IsMineTouched && !isUnchangedByTheirs && LosesOrder(items.Base, items.Mine, merged))
            {
                this.theirs.TryGet(key, out var upstream);
                this.entries.Add(new KVConflict
                {
                    Path = path, Kind = KVConflictKind.Order,
                    BaseValue = this.baseSnapshot.Data.GetValueOrDefault(key), MainValue = upstream, OursValue = own,
                    Resolution = KVConflictResolution.Theirs,
                });
            }

            // A draft that edited the list gets the merged one instead. An untouched draft only gets it when it
            // differs from the target's, which otherwise shows through (but not in a replaced object). A deleted list that stays empty stays deleted.
            if (own == KVValue.Tombstone && merged.Count == 0) return;
            if (items.IsMineTouched || this.IsInReplaced(key) || !merged.SequenceEqual(items.Theirs, System.StringComparer.Ordinal))
                this.mergedItemArrays[key] = BuildItemsValue(merged);
        }

        // ── Entries ──────────────────────────────────────────────────────────────

        private void AddIncomingObject(string path, ObjectKind kind, Did did, Types types)
        {
            if (kind == ObjectKind.Item && did != Did.Replaced)
            {
                if (did == Did.Added) this.AddIncoming(path, KVConflictKind.IncomingItem, baseValue: null, Exists);
                else this.AddIncoming(path, KVConflictKind.IncomingItem, Exists, theirs: null);
                return;
            }

            this.AddIncoming(path, KVConflictKind.Incoming, types.Base, types.Theirs);
        }

        // Accepted unless the user rejects it.
        private void AddIncoming(string path, KVConflictKind kind, KVValue? baseValue, KVValue? theirs) =>
            this.entries.Add(new KVConflict { Path = path, Kind = kind, BaseValue = baseValue, MainValue = theirs, OursValue = null, Resolution = KVConflictResolution.Theirs });

        private void AddDeleteEdit(string path, KVValue? baseValue, KVValue? theirs, KVValue? mine) =>
            this.entries.Add(new KVConflict { Path = path, Kind = KVConflictKind.DeleteEdit, BaseValue = baseValue, MainValue = theirs, OursValue = mine });

        private void AddStructural(string path, Types types) =>
            this.entries.Add(new KVConflict { Path = path, Kind = KVConflictKind.Structural, BaseValue = types.Base, MainValue = types.Theirs, OursValue = types.Mine });

        // An object's $type on each side; null where it has none.
        private readonly record struct Types(KVValue? Base, KVValue? Mine, KVValue? Theirs)
        {
            public bool IsTyped => this.Base is not null || this.Mine is not null || this.Theirs is not null;
        }

        // The ids a collection lists on each side.
        private sealed class ItemLists(List<string> inBase, List<string> mine, List<string> theirs, bool isMineTouched)
        {
            private readonly HashSet<string> baseIds = inBase.ToHashSet(System.StringComparer.Ordinal);
            private readonly HashSet<string> myIds = mine.ToHashSet(System.StringComparer.Ordinal);
            private readonly HashSet<string> theirIds = theirs.ToHashSet(System.StringComparer.Ordinal);

            public List<string> Base { get; } = inBase;

            public List<string> Mine { get; } = mine;

            public List<string> Theirs { get; } = theirs;

            public bool IsMineTouched { get; } = isMineTouched;

            public IEnumerable<string> ChangedByTheirs => this.Base.Where(id => !this.IsInTheirs(id)).Concat(this.Theirs.Where(id => !this.IsInBase(id)));

            public bool IsInBase(string id) => this.baseIds.Contains(id);

            public bool IsInMine(string id) => this.myIds.Contains(id);

            public bool IsInTheirs(string id) => this.theirIds.Contains(id);

            public bool Knows(string id) => this.IsInBase(id) || this.IsInMine(id) || this.IsInTheirs(id);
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
