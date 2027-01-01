using System;
using System.Collections.Generic;
using System.Linq;

namespace x86cc.KVBind.Core.Model;

// A rebase of a draft in progress: the snapshot it moves onto and the review list, until the decisions are applied to
// the draft. The target is frozen when the rebase begins; when others commit meanwhile, another rebase follows.
internal sealed class KVRebase
{
    private readonly KVOverlay draft;

    private KVRebase(KVOverlay draft, KVSnapshot target, List<KVConflict> conflicts)
    {
        this.draft = draft;
        this.Target = target;
        this.Conflicts = conflicts;
    }

    public KVSnapshot Target { get; }

    public List<KVConflict> Conflicts { get; }

    public static KVRebase Begin(KVOverlay draft, KVSnapshot target, IReadOnlyList<KVCommit> missingCommits, KVNodeDefinition? definition)
    {
        DropDeletionsOfNothing(draft);
        var theirs = KVCommitFold.Fold(draft.Snapshot, missingCommits);
        var result = KVMerge.Merge(draft.Snapshot, theirs.Changes, draft.Changes);

        // The merged lists of items, for the case that everything is accepted: with both sides' additions and
        // deletions. Rejecting an incoming item changes them later.
        foreach (var (path, value) in result.MergedItemArrays)
            draft.Changes[path] = value;

        var rebase = new KVRebase(draft, target.Clone(), result.Conflicts.ToList());
        if (definition is not null) rebase.MarkComputedEntries(definition, theirs);
        return rebase;
    }

    // One that was stored in the middle. A choice that no longer exists comes back unresolved, to be made again.
    public static KVRebase Restore(KVOverlay draft, KVSnapshot target, IEnumerable<KVConflict> conflicts)
    {
        var rebase = new KVRebase(draft, target, conflicts.ToList());
        foreach (var conflict in rebase.Conflicts.Where(conflict => !Enum.IsDefined(conflict.Resolution)))
            conflict.Resolution = KVConflictResolution.Unresolved;
        return rebase;
    }

    public void Resolve(string path, KVConflictResolution resolution)
    {
        var conflict = this.Conflicts.Find(c => string.Equals(c.Path, path, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"No conflict at path '{path}'.");

        conflict.Resolve(resolution);
    }

    // Applies every decision to the draft and puts it on the target.
    public KVRebaseResult Finish()
    {
        if (this.draft.HasUnresolvedConflicts)
            throw new InvalidOperationException("Cannot finish a rebase while conflicts are unresolved.");

        // Every path the incoming commits touched has a review entry (a collection's for its membership), except what
        // both sides removed. A $type stands for its object, which both sides added, and $items for its collection.
        var incoming = this.Conflicts.Select(conflict => conflict.Path).Concat(this.RemovedByBoth())
            .Select(path => KVPath.LastSegment(path).StartsWith('$') ? KVPath.ParentPath(path) : path)
            .Distinct(StringComparer.Ordinal).ToArray();
        foreach (var conflict in this.Conflicts)
            this.ApplyResolution(conflict);

        this.draft.MoveTo(this.Target);
        DropDeletionsOfNothing(this.draft);
        this.DropUnchangedItemLists();
        return new KVRebaseResult(incoming);
    }

    // Deleting something the base does not have (an item this draft added itself, or one that upstream deleted too)
    // is no change, and in a rebase it would hide what upstream put at the same path. The same goes for replacing it.
    private static void DropDeletionsOfNothing(KVOverlay draft)
    {
        foreach (var path in draft.Changes.Where(change => (change.Value == KVValue.Tombstone || change.Value == KVValue.Replaced) && !draft.Snapshot.ContainsPathOrDescendant(change.Key)).Select(change => change.Key).ToList())
            draft.Changes.Remove(path);
    }

    // There is nothing to decide about these, so the review does not list them; but the computed fields that the incoming
    // commits brought along only count what upstream removed, so they have to be recalculated here too.
    private IEnumerable<string> RemovedByBoth()
    {
        var before = this.draft.Snapshot;
        return this.draft.Changes
            .Where(change => change.Value == KVValue.Tombstone || change.Value == KVValue.Replaced)
            .SelectMany(change => before.Data.KeysUnder(change.Key))
            .Where(path => !this.Target.Data.ContainsKey(path) && !this.draft.TryGet(path, out _))
            .ToList();
    }

    // Entries on computed fields are recalculated, not chosen. A field is found through the $type of the
    // collection items and nested nodes on its path, as the draft or else the target holds it.
    private void MarkComputedEntries(KVNodeDefinition definition, KVOverlay theirs)
    {
        string? TypeAt(string path)
        {
            if (this.draft.TryGet(path, out var mine) && mine?.Value is string token)
                return token;
            return theirs.TryGet(path, out var upstream) && upstream?.Value is string upstreamToken ? upstreamToken : null;
        }

        foreach (var conflict in this.Conflicts)
        {
            if (conflict.Kind is KVConflictKind.Order or KVConflictKind.IncomingItem or KVConflictKind.Structural)
                continue; // collections and nodes, never a field

            if (!KVDefinitionPaths.IsComputedField(definition, conflict.Path, TypeAt))
                continue;

            conflict.Kind = KVConflictKind.Computed;
            conflict.Resolution = KVConflictResolution.Theirs;
            conflict.MergedValue = null;
        }
    }

    // The merge writes a collection's merged $items into a draft that touched the list. Where it came out as the
    // new base's, it is no change, and the draft would look edited for nothing. In an object the draft deleted
    // or gave a type, the list stays: there the draft states the whole object.
    private void DropUnchangedItemLists()
    {
        foreach (var path in this.draft.Changes.Keys.Where(path => path.EndsWith("/" + KVItemList.Key, StringComparison.Ordinal)).ToList())
        {
            if (this.draft.Changes[path] is { } list && list != KVValue.Tombstone
                && this.draft.Snapshot.TryGet(path, out var baseList)
                && KVItemList.AreSame(KVItemList.Read(list), KVItemList.Read(baseList))
                && !this.IsInReplacedObject(path))
            {
                this.draft.Changes.Remove(path);
            }
        }
    }

    private bool IsInReplacedObject(string path) =>
        this.draft.IsInReplaced(path)
        || KVPath.Ancestors(path).Any(ancestor => this.draft.Changes.ContainsKey(KVTypeToken.PathFor(ancestor)) || this.draft.Changes.HasTombstone(ancestor));

    private void ApplyResolution(KVConflict conflict)
    {
        if (conflict.Kind is KVConflictKind.Converged or KVConflictKind.Computed)
        {
            // Converged: the target already holds the value both sides wrote, so the draft's copy is redundant.
            // Computed: the target's value shows through until the bound draft recalculates it.
            this.draft.ShowThrough(conflict.Path, this.Target);
            return;
        }

        if (conflict.IsFixed)
            return; // the merged $items is already in the draft; nothing to apply

        if (conflict.IsIncoming)
            this.ApplyIncomingResolution(conflict);
        else
            this.ApplyConflictResolution(conflict);
    }

    // ── Incoming (non-conflicting) changes ───────────────────────────────────
    private void ApplyIncomingResolution(KVConflict conflict)
    {
        switch (conflict.Resolution)
        {
            case KVConflictResolution.Theirs: // accept — let the target show through after the swap.
                this.draft.ShowThrough(conflict.Path, this.Target);
                break;

            case KVConflictResolution.Ours: // reject — pin the pre-rebase (base) state as a counter-edit.
                this.PinBaseSubtree(conflict.Path, keepDraft: false);
                if (conflict.Kind == KVConflictKind.IncomingItem)
                    this.SetMembership(conflict.Path, this.IsInBase(conflict.Path));
                break;

            default:
                throw new InvalidOperationException($"Incoming change at '{conflict.Path}' is unresolved.");
        }
    }

    // ── Real conflicts ───────────────────────────────────────────────────────
    private void ApplyConflictResolution(KVConflict conflict)
    {
        switch (conflict.Resolution)
        {
            case KVConflictResolution.Ours:
                // Keep the draft as-is. The new base may lack what the draft did not edit (upstream switched or
                // deleted the node or item) or hold what the draft does not have (it switched or deleted it), so
                // the whole subtree is written.
                if (conflict.Kind is KVConflictKind.Structural or KVConflictKind.DeleteEdit)
                    this.PinBaseSubtree(conflict.Path, keepDraft: true);
                break;

            case KVConflictResolution.Theirs:
                // Drop the draft's change(s) under this path so the target value shows through after the swap.
                this.draft.ShowThrough(conflict.Path, this.Target);

                // An item the draft had deleted is back, one that upstream deleted is gone.
                if (conflict.Kind == KVConflictKind.DeleteEdit)
                    this.SetMembership(conflict.Path, isMember: conflict.OursValue is null);
                break;

            case KVConflictResolution.Both:
                // Ours + theirs: the array with both sides' added and removed elements.
                this.draft.Changes[conflict.Path] = conflict.MergedValue
                    ?? throw new InvalidOperationException($"The combined value of '{conflict.Path}' is missing.");
                break;

            default:
                throw new InvalidOperationException($"Conflict at '{conflict.Path}' is unresolved.");
        }
    }

    // Keeps a subtree as it was before the rebase, now that the draft moves onto the target: writes what the base has
    // where the target differs, and deletes what only the target has. With keepDraft, the draft's own changes stay and
    // win: the values it set, and what it deleted itself or with something around it. Without, they are dropped first.
    private void PinBaseSubtree(string path, bool keepDraft)
    {
        if (!keepDraft)
        {
            this.draft.Changes.RemoveUnder(path);
        }

        var isInReplaced = this.draft.IsInReplaced(path); // the target will not show there either
        bool DraftDecided(string key) => keepDraft && (this.draft.Changes.ContainsKey(key) || this.draft.IsRemoved(key));

        foreach (var key in this.draft.Snapshot.Data.KeysUnder(path).Where(k => !DraftDecided(k)).ToList())
        {
            this.Target.Data.TryGetValue(key, out var targetValue);
            if (isInReplaced || !KVMerge.ValueEquals(this.draft.Snapshot.Data[key], targetValue))
                this.draft.Changes[key] = this.draft.Snapshot.Data[key]; // differs from target — pin base value.
        }

        if (isInReplaced) return;
        foreach (var key in this.Target.Data.KeysUnder(path).Where(k => !this.draft.Snapshot.Data.ContainsKey(k) && !DraftDecided(k)).ToList())
        {
            this.draft.Changes[key] = KVValue.Tombstone; // target-only leaf — remove it so base (absence) wins.
        }
    }

    // Brings an item's place in its collection's list in line with a decision. The draft's list is the merged one; without
    // it the target's shows through, or nothing does in a replaced object. Does nothing for a path that is no item.
    private void SetMembership(string itemPath, bool isMember)
    {
        var listPath = KVItemList.PathFor(itemPath);
        var itemId = KVPath.LastSegment(itemPath);
        var targetList = this.Target.Data.GetValueOrDefault(listPath);
        var isItem = KVItemList.Read(targetList).Contains(itemId, StringComparer.Ordinal)
                     || KVItemList.Read(this.draft.Snapshot.Data.GetValueOrDefault(listPath)).Contains(itemId, StringComparer.Ordinal);
        if (!isItem) return;

        if (!this.draft.Changes.TryGetValue(listPath, out var list) && !this.draft.IsInReplaced(listPath)) list = targetList;
        var ids = KVItemList.Read(list);
        if (ids.Contains(itemId, StringComparer.Ordinal) == isMember) return;

        if (isMember) ids.Add(itemId);
        else ids.Remove(itemId);
        this.draft.Changes[listPath] = KVItemList.ToValue(ids);
    }

    private bool IsInBase(string itemPath) =>
        KVItemList.Read(this.draft.Snapshot.Data.GetValueOrDefault(KVItemList.PathFor(itemPath))).Contains(KVPath.LastSegment(itemPath), StringComparer.Ordinal);
}
