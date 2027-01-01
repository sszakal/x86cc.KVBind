using System;
using System.Collections.Generic;
using System.Linq;

namespace x86cc.KVBind.Core.Model;

public sealed class KVOverlay
{
    // A reserved root key persisting "this aggregate is a child of a parent" (value true). Its presence in
    // the effective state marks an aggregate as a child; the consumer holds the actual parent id and must
    // supply the parent snapshot at bind. Detach tombstones it. Not an inherited path, so reads/writes of it
    // are unaffected by the inheritance layer.
    internal const string ChildMarkKey = "$parent";

    // ── Inheritance (transient: injected at bind, never serialized or committed) ──────────────────────────
    // When a child aggregate is bound with its parent's snapshot, the inherited root members (and their whole
    // subtrees) read from the parent and reject writes. A parentless master has no inheritance — those same
    // members are then normal editable fields. The prefixes come from KVNodeDefinition.InheritedPrefixes.
    private KVSnapshot? inheritedSource;

    private string[] inheritedPrefixes = [];

    private KVRebase? rebase;

    // The parent link Detach() cut in this draft, for Clear() to put back.
    private (KVSnapshot Source, string[] Prefixes)? detachedFrom;

    public KVOverlay(KVSnapshot snapshot, string user)
    {
        this.Snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        this.User = user;
    }

    // The overlay's base (V1) is whatever snapshot it currently sits on — the commit chain anchors it.
    public Guid? BaseCommitId => this.Snapshot.LastCommitId;

    public string User
    {
        get;
        set => field = !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException("Overlay user cannot be empty.", nameof(value));
    }

= null!;

    public KVSnapshot Snapshot { get; private set; }

    // Single dictionary: regular KVValue = change, KVValue.Tombstone = deleted path (and its descendants),
    // KVValue.Replaced = an object that is exactly what the changes hold beneath it, nothing of the snapshot's.
    public KVDictionary Changes { get; set; } = new();

    public bool HasInheritance => this.inheritedSource is not null;

    // Effective presence of the child mark (Changes over Snapshot): true for a freshly-marked child (staged)
    // and a loaded child (committed); false once detached (tombstoned). Checked before inheritance is set.
    public bool IsMarkedChild => this.TryGet(ChildMarkKey, out _);

    // ── A rebase in progress (see KVRebase) ───────────────────────────────────────────────────────────────

    public bool IsRebasing => this.rebase is not null;

    /// <summary>The snapshot the draft is being rebased onto; frozen when the rebase began, so that decisions are made on a stable view.</summary>
    public KVSnapshot? RebaseTarget => this.rebase?.Target;

    /// <summary>The review list of the rebase in progress: conflicts and incoming changes.</summary>
    public List<KVConflict> Conflicts => this.rebase?.Conflicts ?? [];

    /// <summary>Only conflicts without a decision block finishing; incoming changes are accepted unless rejected.</summary>
    public bool HasUnresolvedConflicts => this.Conflicts.Any(c => c.RequiresResolution && !c.IsResolved);

    public bool HasChanges => this.Changes.Count > 0;

    internal KVSnapshot? InheritedSource => this.inheritedSource;

    // Opened as a draft document (see KVStateExtensions.OpenDraft): stored with its changes.
    internal bool IsDraft { get; set; }

    public static KVOverlay Create(KVSnapshot snapshot, string user) => new(snapshot, user);

    /// <summary>
    /// What a sequence of commits changed over <paramref name="baseSnapshot"/>, as one overlay on it. Changes that leave
    /// things as the base has them are left out, so commits that undo each other give an empty one.
    /// </summary>
    public static KVOverlay FromCommits(KVSnapshot baseSnapshot, IEnumerable<KVCommit> commits) => KVCommitFold.Fold(baseSnapshot, commits);

    public void MarkAsChild() => this.Set(ChildMarkKey, KVValue.FromObject(true));

    public void SetInheritance(KVSnapshot parentSource, IReadOnlyList<string> inheritedPrefixes)
    {
        ArgumentNullException.ThrowIfNull(parentSource);
        ArgumentNullException.ThrowIfNull(inheritedPrefixes);
        this.inheritedSource = parentSource;
        this.inheritedPrefixes = inheritedPrefixes as string[] ?? inheritedPrefixes.ToArray();
    }

    /// <summary>
    /// Severs the parent link: copies every inherited value from the parent into this overlay's draft
    /// <see cref="Changes"/> (so it becomes the child's own, editable data) and clears the inheritance.
    /// The copy is a normal draft edit — commit it via <see cref="ToCommit"/> to persist it into the child
    /// snapshot. No-op when not inheriting. After committing, stop supplying the parent at future binds.
    /// </summary>
    public void Detach()
    {
        var wasMarkedChild = this.IsMarkedChild;

        if (this.inheritedSource is not null)
        {
            var source = this.inheritedSource;
            var prefixes = this.inheritedPrefixes;

            this.detachedFrom = (source, prefixes);

            // Clear the link first so the copy writes are permitted (the guard no longer fires).
            this.inheritedSource = null;
            this.inheritedPrefixes = [];

            foreach (var (key, value) in source.Data)
            {
                foreach (var prefix in prefixes)
                {
                    if (KVPath.IsSameOrDescendant(key, prefix))
                    {
                        this.Changes[key] = value;
                        break;
                    }
                }
            }
        }

        // Remove the child mark in the same draft/commit so a later rebind no longer requires a parent.
        if (wasMarkedChild)
            this.Changes[ChildMarkKey] = KVValue.Tombstone;
    }

    public bool TryGet(string path, out KVValue? value)
    {
        if (this.inheritedSource is not null && this.IsInheritedPath(path)) return this.inheritedSource.TryGet(path, out value);
        return this.TryGet(path.AsSpan(), out value);
    }

    // Span overload: lets callers probe an assembled path without first allocating it as a string
    // (the field-read hot path builds the path in a stack buffer). Uses the dictionaries' Ordinal
    // alternate lookup, so it is allocation-free.
    public bool TryGet(ReadOnlySpan<char> path, out KVValue? value)
    {
        if (this.inheritedSource is not null && this.IsInheritedPath(path)) return this.inheritedSource.TryGet(path, out value);
        var cover = this.Changes.CoverOf(path);
        if (cover != KVDictionary.Cover.Deleted)
        {
            if (this.Changes.TryGetValue(path, out value) && value != KVValue.Replaced) return true;
            if (cover == KVDictionary.Cover.None) return this.Snapshot.TryGet(path, out value);
        }

        value = null;
        return false;
    }

    public bool TryGetSnapshotValue(string path, out KVValue? value) => this.Snapshot.TryGet(path, out value);

    public bool TryGetDraftValue(string path, out KVValue? value)
    {
        if (this.Changes.TryGetValue(path, out value) && value != KVValue.Tombstone && value != KVValue.Replaced) return true;
        value = null;
        return false;
    }

    // True if this exact path has a tombstone (not an ancestor).
    public bool HasRemovedPath(string path) =>
        this.Changes.TryGetValue(path, out var v) && v == KVValue.Tombstone;

    // True if the draft deleted what the path held: the path or an ancestor has a tombstone, or an ancestor was
    // replaced and the draft holds nothing here.
    public bool IsRemoved(string path) => this.IsRemoved(path.AsSpan());

    public bool IsRemoved(ReadOnlySpan<char> path) => this.Changes.CoverOf(path) switch
    {
        KVDictionary.Cover.Deleted => true,
        KVDictionary.Cover.Replaced => !this.Changes.ContainsUnder(path.ToString()),
        _ => false,
    };

    // Remove a direct tombstone at this path (un-delete without touching descendants).
    public void RestorePath(string path)
    {
        if (this.Changes.TryGetValue(path, out var v) && v == KVValue.Tombstone)
            this.Changes.Remove(path);
    }

    // Un-delete a tombstoned path as an empty object, so re-creating the path never resurrects old values.
    public void ReviveRemovedPath(string path)
    {
        if (!this.Changes.TryGetValue(path, out var v) || v != KVValue.Tombstone) return;

        this.Changes.Remove(path);
        this.MarkReplaced(path);
    }

    // Wipes an object back to "nothing stored", keeping `keepKey` (e.g. a $type discriminator): the draft's
    // entries under the path are dropped and what the snapshot holds there is marked as replaced. The path
    // itself stays live, so a fresh object can be written into it in place.
    public void ResetSubtree(string path, string? keepKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        this.GuardWritable(path);

        KVValue? kept = null;
        if (keepKey is not null) this.TryGet(keepKey, out kept);

        this.Changes.RemoveUnder(path);
        this.MarkReplaced(path);
        if (kept is not null) this.Changes[keepKey!] = kept;
    }

    public void Set(string path, KVValue value)
    {
        this.GuardWritable(path);
        this.Changes[path] = value;
    }

    public bool Remove(string path)
    {
        this.GuardWritable(path);
        var hadValue = this.Changes.ContainsUnder(path) || this.Snapshot.ContainsPathOrDescendant(path);

        this.Changes.RemoveUnder(path);
        if (!this.IsInReplaced(path)) this.Changes[path] = KVValue.Tombstone; // in a replaced object it is gone already
        return hadValue;
    }

    public void Clear()
    {
        this.Changes.Clear();

        // A detach that was not committed is dropped like any other change: the aggregate is a child again.
        if (this.detachedFrom is { } link && this.IsMarkedChild)
            (this.inheritedSource, this.inheritedPrefixes) = link;
        this.detachedFrom = null;
    }

    /// <summary>
    /// Drops the draft's changes at and beneath <paramref name="path"/>, so it reads as the snapshot again.
    /// On a collection item this includes its membership: an item the draft added disappears, an item the
    /// draft removed comes back at its committed position, and an item it only edited keeps its place.
    /// </summary>
    public void Discard(string path) => this.DiscardPath(path);

    public bool IsSnapshotBacked(string path) => this.Snapshot.ContainsPathOrDescendant(path);

    public bool HasDraftState(string path) => this.Changes.ContainsUnder(path);

    /// <summary>
    /// Starts a rebase of this draft over the upstream <paramref name="missingCommits"/> (the commits made
    /// since the draft's base). The diff is driven entirely by those commits; <paramref name="target"/>
    /// (the latest snapshot) supplies the identity stamped onto the draft's base when the rebase finishes.
    ///
    /// Always produces a review list — non-conflicting incoming changes (default: accept) and real conflicts
    /// (no default) — and enters the rebasing state; the caller finalizes with <see cref="FinishRebase"/>.
    /// Returns <see cref="KVRebaseOutcome.CanAutomerge"/> when nothing blocks (only incoming changes, even an
    /// empty list), or <see cref="KVRebaseOutcome.HasUnresolvedConflicts"/> when a manual decision is needed.
    /// </summary>
    public KVRebaseOutcome BeginRebase(KVSnapshot target, IReadOnlyList<KVCommit> missingCommits)
        => this.BeginRebase(target, missingCommits, definition: null);

    /// <summary>
    /// As <see cref="BeginRebase(KVSnapshot, IReadOnlyList{KVCommit})"/>, knowing the aggregate's definition: an
    /// entry on a computed field (<c>Computed()</c>) is not a choice but a fixed
    /// <see cref="KVConflictKind.Computed"/> entry, recalculated after the rebase on the bound draft
    /// (<see cref="KVRootNode.Recompute(KVRebaseResult)"/>).
    /// </summary>
    public KVRebaseOutcome BeginRebase(KVSnapshot target, IReadOnlyList<KVCommit> missingCommits, KVNodeDefinition? definition)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(missingCommits);
        if (this.IsRebasing)
            throw new InvalidOperationException("A rebase is already in progress. Finish or cancel it first.");

        if (missingCommits.Count == 0)
            return KVRebaseOutcome.AlreadyCurrent;

        this.rebase = KVRebase.Begin(this, target, missingCommits, definition);
        return this.HasUnresolvedConflicts ? KVRebaseOutcome.HasUnresolvedConflicts : KVRebaseOutcome.CanAutomerge;
    }

    public void ResolveConflict(string path, KVConflictResolution resolution) => this.RequireRebase().Resolve(path, resolution);

    /// <summary>
    /// Applies every conflict resolution to the draft, swaps the base to the frozen target and clears the
    /// rebase state. All conflicts must be resolved first. No change reaction runs: bind the draft and pass the
    /// result to <see cref="KVRootNode.Recompute(KVRebaseResult)"/> to recalculate its computed fields.
    /// </summary>
    public KVRebaseResult FinishRebase()
    {
        var result = this.RequireRebase().Finish();
        this.rebase = null;
        return result;
    }

    /// <summary>Aborts the rebase but keeps the draft changes — the overlay stays on its original (now stale) base.</summary>
    public void CancelRebase()
    {
        this.RequireRebase();
        this.rebase = null;
    }

    /// <summary>
    /// Discards all draft changes and resyncs the overlay onto <paramref name="target"/>. This is the
    /// "drop my changes" escape hatch from a rebase, and also the engine behind a general "start over".
    /// </summary>
    public void Reset(KVSnapshot target)
    {
        ArgumentNullException.ThrowIfNull(target);

        this.Changes.Clear();
        this.Snapshot = target.Clone();
        this.rebase = null;
    }

    /// <summary>
    /// Restores persisted rebase state when an in-progress rebase is reloaded from storage. A choice that no longer
    /// exists (the former Custom value, stored by an earlier version) comes back unresolved, to be chosen again.
    /// </summary>
    public void RestoreRebaseState(KVSnapshot target, IEnumerable<KVConflict> conflicts)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(conflicts);
        this.rebase = KVRebase.Restore(this, target, conflicts);
    }

    public KVCommit ToCommit(DateTimeOffset timestamp)
    {
        return new KVCommit
        {
            CommitId = Guid.NewGuid(),
            PreviousCommitId = this.BaseCommitId,
            User = this.User,
            Timestamp = timestamp,
            InitialMigration = this.Snapshot.InitialMigration,
            Changes = new KVDictionary(this.Changes)
        };
    }

    // Puts the draft on another snapshot, leaving its changes as they are.
    internal void MoveTo(KVSnapshot snapshot) => this.Snapshot = snapshot;

    // The value of one field under a parent path (empty for a root field): the same as TryGet on the joined
    // path, which reading a property would otherwise put together only for the store to split it again.
    internal bool TryGet(string parent, ReadOnlySpan<char> field, ref KVDictionary.Place? draftPlace, ref KVDictionary.Place? snapshotPlace, out KVValue? value)
    {
        if (this.inheritedSource is not null)
        {
            return this.TryGet(KVPath.Combine(parent, field.ToString()), out value);
        }

        if (this.Changes.Count > 0)
        {
            var cover = parent.Length > 0 ? this.Changes.CoverOf(parent, orSelf: true) : KVDictionary.Cover.None;
            if (cover != KVDictionary.Cover.Deleted && this.Changes.TryGetValue(parent, field, ref draftPlace, out value))
            {
                if (value != KVValue.Tombstone && value != KVValue.Replaced) return true;
                value = null;
                return false;
            }

            if (cover != KVDictionary.Cover.None)
            {
                value = null;
                return false;
            }
        }

        return this.Snapshot.Data.TryGetValue(parent, field, ref snapshotPlace, out value);
    }

    // Discard, telling the caller whether the item's membership was reverted: Removed when an item the draft
    // added disappeared, Added when an item it removed came back, null otherwise.
    internal KVChangeKind? DiscardPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var normalized = KVPath.Normalize(path);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            this.Clear();
            return null;
        }

        // What the snapshot has there belongs to an object that is gone, or has another type now: there is nothing to
        // bring back, only the draft's own changes to drop.
        var belongsToAnother = this.IsInReplaced(normalized) && !this.IsInTheSameObjects(normalized);
        if (belongsToAnother) this.Changes.RemoveUnder(normalized);
        else this.ShowThrough(normalized, this.Snapshot);

        return this.RevertItemMembership(normalized, belongsToAnother);
    }

    internal bool IsInReplaced(string path) => this.Changes.CoverOf(path) == KVDictionary.Cover.Replaced;

    // Drops the draft's changes at and beneath a path, so that it reads as the source, the snapshot under the draft
    // (or the one a rebase puts there). In a replaced object the source does not show through and is written instead.
    internal void ShowThrough(string path, KVSnapshot source)
    {
        this.Changes.RemoveUnder(path);
        if (!this.IsInReplaced(path)) return;

        foreach (var key in source.Data.KeysUnder(path))
            this.Changes[key] = source.Data[key];
    }

    // True when the path equals or sits under an inherited root member.
    private bool IsInheritedPath(ReadOnlySpan<char> path)
    {
        foreach (var prefix in this.inheritedPrefixes)
            if (KVPath.IsSameOrDescendant(path, prefix)) return true;
        return false;
    }

    private KVRebase RequireRebase() => this.rebase ?? throw new InvalidOperationException("No rebase is in progress.");

    private void GuardWritable(string path)
    {
        if (this.inheritedSource is not null && this.IsInheritedPath(path))
            throw new InvalidOperationException($"Path '{path}' is inherited from the parent and is read-only.");
    }

    // Whether every item and nested node the path lies in still is what it was in the snapshot.
    private bool IsInTheSameObjects(string path)
    {
        foreach (var ancestor in KVPath.Ancestors(path))
        {
            var typePath = KVPath.Combine(ancestor, "$type");
            if (!this.Snapshot.TryGet(typePath, out var before)) continue;
            if (!this.TryGet(typePath, out var now) || !KVMerge.ValueEquals(before, now)) return false;
        }

        return true;
    }

    // Marks an object the draft holds nothing in, so that nothing of the snapshot's shows there. Not needed where
    // the snapshot has nothing, nor in an object that is replaced itself.
    private void MarkReplaced(string path)
    {
        if (!this.IsInReplaced(path) && this.Snapshot.ContainsPathOrDescendant(path)) this.Changes[path] = KVValue.Replaced;
    }

    // When the path is a collection item (its parent holds an $items list naming it, in the draft or the
    // snapshot), brings the item's membership back to the snapshot's, leaving the rest of the list as the
    // draft has it. A list in an object that isNew has nothing to do with the snapshot's.
    private KVChangeKind? RevertItemMembership(string itemPath, bool isNew)
    {
        var itemId = KVPath.LastSegment(itemPath);
        if (itemId == itemPath || itemId.StartsWith('$')) return null; // a root member, or a reserved key ($items, $type)

        var listPath = KVItemList.PathFor(itemPath);
        var isInReplaced = this.IsInReplaced(listPath);
        if ((!this.Changes.TryGetValue(listPath, out var draftList) && !isInReplaced) || draftList == KVValue.Tombstone)
            return null; // the draft did not change which items there are

        var current = KVItemList.Read(draftList);
        var committed = !isNew && this.Snapshot.TryGet(listPath, out var snapshotList) ? KVItemList.Read(snapshotList) : [];
        var isCurrent = current.Contains(itemId, StringComparer.Ordinal);
        if (isCurrent == committed.Contains(itemId, StringComparer.Ordinal)) return null; // only edited: it keeps its place

        if (isCurrent) current.Remove(itemId);
        else KVItemList.Restore(current, committed, itemId);

        if (!isInReplaced && KVItemList.AreSame(current, committed)) this.Changes.Remove(listPath);
        else this.Changes[listPath] = KVItemList.ToValue(current);
        return isCurrent ? KVChangeKind.Removed : KVChangeKind.Added;
    }
}
