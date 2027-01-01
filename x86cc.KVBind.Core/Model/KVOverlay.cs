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

    // ── Rebase state ──────────────────────────────────────────────────────────
    // While a rebase is in progress the overlay holds a frozen copy of the target snapshot (V2) and the
    // list of conflicts. The target is frozen at BeginRebase so the user resolves against a stable view
    // even if "latest" advances again; a later advance just triggers another rebase after this one finishes.

    public bool IsRebasing { get; private set; }

    public KVSnapshot? RebaseTarget { get; private set; }

    public List<KVConflict> Conflicts { get; private set; } = [];

    // Only real conflicts block finishing. Incoming changes carry a default (accept) and never block.
    public bool HasUnresolvedConflicts => this.Conflicts.Any(c => c.RequiresResolution && !c.IsResolved);

    public bool HasChanges => this.Changes.Count > 0;

    internal KVSnapshot? InheritedSource => this.inheritedSource;

    // Opened as a draft document (see KVStateExtensions.OpenDraft): stored with its changes.
    internal bool IsDraft { get; set; }

    public static KVOverlay Create(KVSnapshot snapshot, string user) => new(snapshot, user);

    // ── Rebase operations ─────────────────────────────────────────────────────

    /// <summary>
    /// Folds a sequence of commits into a "theirs" overlay over <paramref name="baseSnapshot"/> by replaying
    /// each commit's changes through the overlay's own <see cref="Set"/> / <see cref="Remove"/> (so
    /// last-write-wins and prefix-tombstone semantics fall out for free), then normalizes against the base
    /// — dropping entries equal to the base value and tombstones for paths the base never had. The result
    /// is the upstream change-set as another overlay sharing the same base; a full undo collapses to empty.
    /// </summary>
    public static KVOverlay FromCommits(KVSnapshot baseSnapshot, IEnumerable<KVCommit> commits)
    {
        ArgumentNullException.ThrowIfNull(baseSnapshot);
        ArgumentNullException.ThrowIfNull(commits);

        var overlay = Create(baseSnapshot, "upstream");
        foreach (var commit in commits)
        {
            foreach (var (path, value) in commit.Changes)
            {
                if (value == KVValue.Tombstone)
                {
                    overlay.Remove(path);
                }
                else if (value == KVValue.Replaced)
                {
                    overlay.ReviveDeletedAncestor(path);
                    overlay.ResetSubtree(path);
                }
                else
                {
                    overlay.ReviveDeletedAncestor(path);
                    overlay.Set(path, value);
                }
            }
        }

        overlay.NormalizeAgainstBase();
        return overlay;
    }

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

        this.DropDeletionsOfNothing();

        var theirs = FromCommits(this.Snapshot, missingCommits);
        var result = KVMerge.Merge(this.Snapshot, theirs.Changes, this.Changes);

        // Pre-seed the default (accept-all) merged $items arrays so collection membership reflects both
        // sides' additions and clean deletions. Rejecting an incoming item later edits these.
        foreach (var (path, value) in result.MergedItemArrays)
            this.Changes[path] = value;

        this.RebaseTarget = target.Clone();
        this.Conflicts = result.Conflicts.ToList();
        this.IsRebasing = true;
        if (definition is not null)
            this.MarkComputedEntries(definition, theirs);
        return this.HasUnresolvedConflicts ? KVRebaseOutcome.HasUnresolvedConflicts : KVRebaseOutcome.CanAutomerge;
    }

    public void ResolveConflict(string path, KVConflictResolution resolution)
    {
        if (!this.IsRebasing)
            throw new InvalidOperationException("No rebase is in progress.");

        var conflict = this.Conflicts.FirstOrDefault(c => string.Equals(c.Path, path, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"No conflict at path '{path}'.");

        conflict.Resolve(resolution);
    }

    /// <summary>
    /// Applies every conflict resolution to the draft, swaps the base to the frozen target and clears the
    /// rebase state. All conflicts must be resolved first. No change reaction runs: bind the draft and pass the
    /// result to <see cref="KVRootNode.Recompute(KVRebaseResult)"/> to recalculate its computed fields.
    /// </summary>
    public KVRebaseResult FinishRebase()
    {
        if (!this.IsRebasing)
            throw new InvalidOperationException("No rebase is in progress.");
        if (this.RebaseTarget is null)
            throw new InvalidOperationException("Rebase target is missing.");
        if (this.HasUnresolvedConflicts)
            throw new InvalidOperationException("Cannot finish a rebase while conflicts are unresolved.");

        foreach (var conflict in this.Conflicts)
            this.ApplyResolution(conflict);

        // Every path the incoming commits touched has a review entry (a collection's for its membership).
        var incoming = this.Conflicts.Select(conflict => conflict.Path).Distinct(StringComparer.Ordinal).ToArray();
        this.Snapshot = this.RebaseTarget;
        this.RebaseTarget = null;
        this.Conflicts = [];
        this.IsRebasing = false;
        this.DropDeletionsOfNothing();
        this.DropUnchangedItemLists();
        return new KVRebaseResult(incoming);
    }

    /// <summary>Aborts the rebase but keeps the draft changes — the overlay stays on its original (now stale) base.</summary>
    public void CancelRebase()
    {
        if (!this.IsRebasing)
            throw new InvalidOperationException("No rebase is in progress.");

        this.RebaseTarget = null;
        this.Conflicts = [];
        this.IsRebasing = false;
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
        this.RebaseTarget = null;
        this.Conflicts = [];
        this.IsRebasing = false;
    }

    /// <summary>
    /// Restores persisted rebase state when an in-progress rebase is reloaded from storage. A choice that no longer
    /// exists (the former Custom value, stored by an earlier version) comes back unresolved, to be chosen again.
    /// </summary>
    public void RestoreRebaseState(KVSnapshot target, IEnumerable<KVConflict> conflicts)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(conflicts);
        this.RebaseTarget = target;
        this.Conflicts = conflicts.ToList();
        foreach (var conflict in this.Conflicts.Where(conflict => !Enum.IsDefined(conflict.Resolution)))
            conflict.Resolution = KVConflictResolution.Unresolved;
        this.IsRebasing = true;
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

    // True when the path equals or sits under an inherited root member.
    private bool IsInheritedPath(ReadOnlySpan<char> path)
    {
        foreach (var prefix in this.inheritedPrefixes)
            if (KVPath.IsSameOrDescendant(path, prefix)) return true;
        return false;
    }

    private void GuardWritable(string path)
    {
        if (this.inheritedSource is not null && this.IsInheritedPath(path))
            throw new InvalidOperationException($"Path '{path}' is inherited from the parent and is read-only.");
    }

    // An item one commit deleted and a later one added again under the same id: the deletion would go on hiding the
    // new item, so it becomes the deletion of what the base held there.
    private void ReviveDeletedAncestor(string path)
    {
        if (!this.IsRemoved(path)) return;

        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
            this.ReviveRemovedPath(path[..slash]);
    }

    // Whether every item and nested node the path lies in still is what it was in the snapshot.
    private bool IsInTheSameObjects(string path)
    {
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
        {
            var typePath = KVPath.Combine(path[..slash], "$type");
            if (!this.Snapshot.TryGet(typePath, out var before)) continue;
            if (!this.TryGet(typePath, out var now) || !KVMerge.ValueEquals(before, now)) return false;
        }

        return true;
    }

    private bool IsInReplaced(string path) => this.Changes.CoverOf(path) == KVDictionary.Cover.Replaced;

    // Marks an object the draft holds nothing in, so that nothing of the snapshot's shows there. Not needed where
    // the snapshot has nothing, nor in an object that is replaced itself.
    private void MarkReplaced(string path)
    {
        if (!this.IsInReplaced(path) && this.Snapshot.ContainsPathOrDescendant(path)) this.Changes[path] = KVValue.Replaced;
    }

    // Drops the draft's changes at and beneath a path, so that it reads as the source, the snapshot under the draft
    // (or the one a rebase puts there). In a replaced object the source does not show through and is written instead.
    private void ShowThrough(string path, KVSnapshot source)
    {
        this.Changes.RemoveUnder(path);
        if (!this.IsInReplaced(path)) return;

        foreach (var key in source.Data.KeysUnder(path))
            this.Changes[key] = source.Data[key];
    }

    // Entries on computed fields are recalculated, not chosen. A field is found through the $type of the
    // collection items and nested nodes on its path, as the draft or else the target holds it.
    private void MarkComputedEntries(KVNodeDefinition definition, KVOverlay theirs)
    {
        string? TypeAt(string path)
        {
            if (this.TryGet(path, out var mine) && mine?.Value is string token)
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

    // Drops change entries that don't actually differ from the base: redundant upserts (equal value) and
    // tombstones for paths the base has nothing at or under. Makes a net-zero fold canonical (empty).
    private void NormalizeAgainstBase()
    {
        // A replaced object that writes every path the base had there hides nothing.
        foreach (var path in this.Changes.Where(change => change.Value == KVValue.Replaced).Select(change => change.Key).ToList())
        {
            if (this.Snapshot.Data.KeysUnder(path).All(this.Changes.ContainsKey)) this.Changes.Remove(path);
        }

        foreach (var key in this.Changes.Keys.ToList())
        {
            var value = this.Changes[key];
            if (value == KVValue.Replaced || this.IsInReplaced(key)) continue; // states the whole object

            if (value == KVValue.Tombstone)
            {
                if (!this.Snapshot.ContainsPathOrDescendant(key))
                    this.Changes.Remove(key);
            }
            else
            {
                this.Snapshot.TryGet(key, out var baseValue);
                if (KVMerge.ValueEquals(value, baseValue))
                    this.Changes.Remove(key);
            }
        }
    }

    // Deleting something the base does not have (an item this draft added itself, or one that upstream deleted too)
    // is no change, and in a rebase it would hide what upstream put at the same path. The same goes for replacing it.
    private void DropDeletionsOfNothing()
    {
        foreach (var path in this.Changes.Where(change => (change.Value == KVValue.Tombstone || change.Value == KVValue.Replaced) && !this.Snapshot.ContainsPathOrDescendant(change.Key)).Select(change => change.Key).ToList())
            this.Changes.Remove(path);
    }

    // The merge writes a collection's merged $items into a draft that touched the list. Where it came out as the
    // new base's, it is no change, and the draft would look edited for nothing. In an object the draft deleted
    // or gave a type, the list stays: there the draft states the whole object.
    private void DropUnchangedItemLists()
    {
        foreach (var path in this.Changes.Keys.Where(path => path.EndsWith("/$items", StringComparison.Ordinal)).ToList())
        {
            if (this.Changes[path] is { } list && list != KVValue.Tombstone
                && this.Snapshot.TryGet(path, out var baseList)
                && KVMerge.ExtractItemIds(list).SequenceEqual(KVMerge.ExtractItemIds(baseList), StringComparer.Ordinal)
                && !this.IsInReplacedObject(path))
            {
                this.Changes.Remove(path);
            }
        }
    }

    private bool IsInReplacedObject(string path)
    {
        if (this.IsInReplaced(path)) return true;

        for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
        {
            var parent = path[..slash];
            if (this.Changes.ContainsKey(KVPath.Combine(parent, "$type"))
                || (this.Changes.TryGetValue(parent, out var value) && value == KVValue.Tombstone))
            {
                return true;
            }
        }

        return false;
    }

    private void ApplyResolution(KVConflict conflict)
    {
        if (conflict.Kind is KVConflictKind.Converged or KVConflictKind.Computed)
        {
            // Converged: the target already holds the value both sides wrote, so the draft's copy is redundant.
            // Computed: the target's value shows through until the bound draft recalculates it.
            this.ShowThrough(conflict.Path, this.RebaseTarget!);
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
                this.ShowThrough(conflict.Path, this.RebaseTarget!);
                break;

            case KVConflictResolution.Ours: // reject — pin the pre-rebase (base) state as a counter-edit.
                this.ForceBaseSubtree(conflict.Path);
                if (conflict.Kind == KVConflictKind.IncomingItem)
                    this.SyncItemsArrayForIncomingReject(conflict);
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
                    this.KeepDraftSubtree(conflict.Path);
                break;

            case KVConflictResolution.Theirs:
                // Drop the draft's change(s) under this path so the target value shows through after the swap.
                this.ShowThrough(conflict.Path, this.RebaseTarget!);

                // For item-level DeleteEdit, also sync the $items membership array.
                if (conflict.Kind == KVConflictKind.DeleteEdit)
                    this.SyncItemsArrayForResolution(conflict);
                break;

            case KVConflictResolution.Both:
                // Ours + theirs: the array with both sides' added and removed elements.
                this.Changes[conflict.Path] = conflict.MergedValue
                    ?? throw new InvalidOperationException($"The combined value of '{conflict.Path}' is missing.");
                break;

            default:
                throw new InvalidOperationException($"Conflict at '{conflict.Path}' is unresolved.");
        }
    }

    // When the path is a collection item (its parent holds an $items list naming it, in the draft or the
    // snapshot), brings the item's membership back to the snapshot's, leaving the rest of the list as the
    // draft has it. A list in an object that isNew has nothing to do with the snapshot's.
    private KVChangeKind? RevertItemMembership(string itemPath, bool isNew)
    {
        var slash = itemPath.LastIndexOf('/');
        if (slash <= 0)
        {
            return null;
        }

        var itemsPath = KVPath.Combine(itemPath[..slash], "$items");
        var isInReplaced = this.IsInReplaced(itemsPath);
        if ((!this.Changes.TryGetValue(itemsPath, out var draftItems) && !isInReplaced) || draftItems == KVValue.Tombstone)
        {
            return null; // the draft did not change this collection's membership
        }

        var itemId = itemPath[(slash + 1)..];
        if (itemId.StartsWith('$'))
        {
            return null; // a reserved key ($items, $type), not an item
        }

        var current = KVMerge.ExtractItemIds(draftItems);
        var committed = !isNew && this.Snapshot.TryGet(itemsPath, out var snapshotItems) ? KVMerge.ExtractItemIds(snapshotItems) : [];
        var isCurrent = current.Contains(itemId, StringComparer.Ordinal);
        var isCommitted = committed.Contains(itemId, StringComparer.Ordinal);

        KVChangeKind? reverted;
        if (isCurrent && !isCommitted)
        {
            current.Remove(itemId);
            reverted = KVChangeKind.Removed;
        }
        else if (!isCurrent && isCommitted)
        {
            // Back after the nearest committed predecessor that is still a member, else at the start.
            var index = 0;
            for (var i = committed.IndexOf(itemId) - 1; i >= 0; i--)
            {
                var at = current.IndexOf(committed[i]);
                if (at >= 0)
                {
                    index = at + 1;
                    break;
                }
            }

            current.Insert(index, itemId);
            reverted = KVChangeKind.Added;
        }
        else
        {
            return null; // only edited: it keeps its place
        }

        if (!isInReplaced && current.SequenceEqual(committed, StringComparer.Ordinal))
            this.Changes.Remove(itemsPath);
        else
            this.Changes[itemsPath] = KVMerge.BuildItemsValue(current);

        return reverted;
    }

    // Replace the whole subtree with ours, i.e. with the draft's pre-rebase view of it: the draft's own
    // changes stay, base leaves the draft left untouched are pinned where the target differs, and any
    // target-only leaf is tombstoned, so the other type's fields (or dropped collection items) don't bleed
    // through once the base swaps to the target.
    private void KeepDraftSubtree(string path) => this.PinBaseSubtree(path, keepDraft: true);

    // Pins the pre-rebase (base = current Snapshot) state over a subtree as a counter-edit, so that after
    // the base swaps to the target the effective value under <paramref name="path"/> stays at base — i.e.
    // the incoming change is rejected. Only actual base↔target differences are written, keeping the draft clean.
    private void ForceBaseSubtree(string path) => this.PinBaseSubtree(path, keepDraft: false);

    // Writes the base over the target under a subtree: base leaves that differ from the target are pinned,
    // target-only leaves tombstoned. Without keepDraft the draft's changes there are dropped first. With it
    // they stay, and every leaf the draft decided is skipped: one it set, or one it deleted (itself or through
    // a deleted or replaced ancestor, whose marker already covers it).
    private void PinBaseSubtree(string path, bool keepDraft)
    {
        if (!keepDraft)
        {
            this.Changes.RemoveUnder(path);
        }

        var isInReplaced = this.IsInReplaced(path); // the target will not show there either
        bool DraftDecided(string key) => keepDraft && (this.Changes.ContainsKey(key) || this.IsRemoved(key));

        foreach (var key in this.Snapshot.Data.KeysUnder(path).Where(k => !DraftDecided(k)).ToList())
        {
            this.RebaseTarget!.Data.TryGetValue(key, out var targetValue);
            if (isInReplaced || !KVMerge.ValueEquals(this.Snapshot.Data[key], targetValue))
                this.Changes[key] = this.Snapshot.Data[key]; // differs from target — pin base value.
        }

        if (isInReplaced) return;
        foreach (var key in this.RebaseTarget!.Data.KeysUnder(path).Where(k => !this.Snapshot.Data.ContainsKey(k) && !DraftDecided(k)).ToList())
        {
            this.Changes[key] = KVValue.Tombstone; // target-only leaf — remove it so base (absence) wins.
        }
    }

    // $items fixup when an incoming collection-membership change is rejected.
    //   Incoming add  (base empty under item path): reject → remove the id from our merged $items.
    //   Incoming remove (base present under item path): reject → add the id back to our merged $items.
    private void SyncItemsArrayForIncomingReject(KVConflict conflict)
    {
        var parentPath = KVPath.ParentPath(conflict.Path);
        var itemsPath = KVPath.Combine(parentPath, "$items");
        var itemId = KVMerge.LastSegment(conflict.Path);

        // No draft entry means the merge left membership to the target, so start the repair from the target's. In a
        // replaced object it means an empty list.
        if (!this.Changes.TryGetValue(itemsPath, out var currentItems) && !this.IsInReplaced(itemsPath))
            this.RebaseTarget!.Data.TryGetValue(itemsPath, out currentItems);
        var ids = KVMerge.ExtractItemIds(currentItems);

        // Decided by base membership rather than by data under the item path: an item can have no fields.
        this.Snapshot.Data.TryGetValue(itemsPath, out var baseItems);
        var wasIncomingAdd = !KVMerge.ExtractItemIds(baseItems).Contains(itemId, System.StringComparer.Ordinal);

        if (wasIncomingAdd)
            ids.Remove(itemId);
        else if (!ids.Contains(itemId, System.StringComparer.Ordinal))
            ids.Add(itemId);

        this.Changes[itemsPath] = KVMerge.BuildItemsValue(ids);
    }

    // Keeps the $items membership array consistent when a Theirs resolution is applied to an
    // item-level DeleteEdit conflict.
    //
    // Case A (OursValue == null — we tombstoned the item, target edited it):
    //   Theirs = restore the item. The Theirs branch already removed our tombstone. We also
    //   need to add the item back into our $items array so the collection shows it.
    //
    // Case B (OursValue != null — target deleted the item, we edited it):
    //   Theirs = accept the deletion. The Theirs branch removed our field edits. We also need
    //   to remove the item from our $items array so the collection no longer shows it.
    private void SyncItemsArrayForResolution(KVConflict conflict)
    {
        var parentPath = KVPath.ParentPath(conflict.Path);
        var itemsPath = KVPath.Combine(parentPath, "$items");
        var itemId = KVMerge.LastSegment(conflict.Path);

        // Without a draft entry the target's list shows through, or the path is no item at all. In a replaced object
        // it means that the list the snapshot had is empty.
        if (!this.Changes.TryGetValue(itemsPath, out var currentItems) && !(this.IsInReplaced(itemsPath) && this.Snapshot.Data.ContainsKey(itemsPath)))
            return;

        var ids = KVMerge.ExtractItemIds(currentItems);

        if (conflict.OursValue is null)
        {
            // Case A Theirs: add the item back.
            if (!ids.Contains(itemId, System.StringComparer.Ordinal))
                ids.Add(itemId);
        }
        else
        {
            // Case B Theirs: remove the item.
            ids.Remove(itemId);
        }

        this.Changes[itemsPath] = KVMerge.BuildItemsValue(ids);
    }
}
