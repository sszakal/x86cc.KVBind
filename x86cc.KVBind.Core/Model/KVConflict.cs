using System;
using System.Collections.Generic;

namespace x86cc.KVBind.Core.Model;

/// <summary>The state of a started rebase — describes the review list, not whether it was finalized.</summary>
public enum KVRebaseOutcome
{
    /// <summary>The draft base is already at the latest commit — nothing to do, no rebase started.</summary>
    AlreadyCurrent = 0,

    /// <summary>
    /// Every entry can be merged automatically: there are no blocking conflicts, only incoming changes
    /// (each defaulting to accept) and entries with a fixed outcome (see <see cref="KVConflict.IsFixed"/>). The rebase can be finalized as-is with <see cref="KVOverlay.FinishRebase"/>.
    /// Whether to surface the incoming changes for review first is up to the caller (UI vs. automated handler).
    /// </summary>
    CanAutomerge = 1,

    /// <summary>
    /// At least one real conflict needs a manual decision. The overlay stays in the rebasing state and
    /// <see cref="KVOverlay.FinishRebase"/> will throw until every conflict is resolved.
    /// </summary>
    HasUnresolvedConflicts = 2,
}

/// <summary>How a review entry may be resolved during a rebase.</summary>
public enum KVConflictResolution
{
    /// <summary>No decision yet. A real conflict cannot be finished while unresolved; incoming changes default to <see cref="Theirs"/>.</summary>
    Unresolved = 0,

    /// <summary>Keep the overlay's (draft) value. For an incoming change this means "reject" — pin the pre-rebase value.</summary>
    Ours = 1,

    /// <summary>Take the target snapshot's (main) value. For an incoming change this means "accept".</summary>
    Theirs = 2,

    // The number three is left unused. It was the removed Custom choice, which supplied a value during the
    // rebase; a rebase now only chooses between the sides, and any other value is an edit made after it.

    /// <summary>
    /// Ours + theirs: keep both sides' element changes to an array field, combined in
    /// <see cref="KVConflict.MergedValue"/>. Only valid for <see cref="KVConflictKind.ElementMerge"/>, where it is
    /// the default.
    /// </summary>
    Both = 4,
}

/// <summary>The shape of a review entry.</summary>
public enum KVConflictKind
{
    /// <summary>Conflict: both sides changed the same leaf to different values.</summary>
    Value = 0,

    /// <summary>Conflict: the overlay deleted a path (or subtree) that the target also modified (or vice versa).</summary>
    DeleteEdit = 1,

    /// <summary>
    /// Conflict: a whole-subtree clash that cannot be merged leaf-by-leaf — resolved entirely as Ours or Theirs.
    /// Produced when both sides changed a polymorphic node's discriminator (<c>$type</c>) to different types.
    /// </summary>
    Structural = 2,

    /// <summary>
    /// Incoming (non-conflicting): the target changed a path or subtree the overlay did not touch. Defaults to
    /// <see cref="KVConflictResolution.Theirs"/> (accept). Rejecting it (<see cref="KVConflictResolution.Ours"/>)
    /// pins the pre-rebase (base) value as a counter-edit on the draft.
    /// </summary>
    Incoming = 3,

    /// <summary>
    /// Incoming (non-conflicting) collection membership change: the target added or removed a collection item
    /// the overlay did not touch. Accepting keeps the merged membership; rejecting reverses just this item.
    /// </summary>
    IncomingItem = 4,

    /// <summary>
    /// Conflict with a fixed outcome: the overlay reordered a collection whose membership the target also
    /// changed, so the merged order is the target's (with the overlay's additions appended) and the overlay's
    /// order is lost. Reported so it is not lost silently; always <see cref="KVConflictResolution.Theirs"/>,
    /// it cannot be resolved and never blocks finishing. <see cref="KVConflict.Path"/> is the collection;
    /// the values are the base's, the target's and the overlay's <c>$items</c> lists.
    /// </summary>
    Order = 5,

    /// <summary>
    /// Conflict with a fixed outcome: both sides changed the same leaf to the same value. Two edits met on the
    /// same data, so it is reported, but there is nothing to choose: the merged value is the one both sides
    /// wrote. It cannot be resolved (it is neither accepted nor rejected) and never blocks finishing. To make
    /// it a real choice, edit the draft so the values differ and rebase again.
    /// </summary>
    Converged = 6,

    /// <summary>
    /// Conflict: both sides changed an array field to the same elements in a different order. The order is the
    /// only difference, so it needs a decision: Ours or Theirs keeps that side's order.
    /// </summary>
    ElementOrder = 7,

    /// <summary>
    /// Conflict that can be merged automatically: both sides changed an array field by adding and removing
    /// elements without reordering the ones they kept. It is reported as one entry for the whole array, resolved
    /// by default as <see cref="KVConflictResolution.Both"/> with the combined elements in
    /// <see cref="KVConflict.MergedValue"/> (the target's order, without the elements the overlay removed,
    /// followed by the elements the overlay added, in its order). Ours or Theirs can be chosen instead.
    /// </summary>
    ElementMerge = 8,

    /// <summary>
    /// An entry with a fixed outcome on a computed field (<c>Computed()</c>): the target changed it (alone or
    /// together with the draft), but its value is recalculated, not chosen. When the rebase finishes the target's
    /// value is taken and <see cref="KVRootNode.Recompute(KVRebaseResult)"/> recalculates it against the merged data. It
    /// cannot be resolved and never blocks finishing. Only produced when the definition is passed to
    /// <see cref="KVOverlay.BeginRebase(KVSnapshot, IReadOnlyList{KVCommit}, KVNodeDefinition)"/>.
    /// </summary>
    Computed = 9,
}

/// <summary>
/// A single entry in a rebase review — either a real conflict that requires a decision, or a non-conflicting
/// incoming change that the user may accept (default) or reject. Values are nullable: <c>null</c> means the
/// path was absent on that side.
/// </summary>
public sealed class KVConflict
{
    public string Path { get; set; } = string.Empty;

    public KVConflictKind Kind { get; set; }

    /// <summary>Value at the common base (V1) — what the draft started from. <c>null</c> if absent.</summary>
    public KVValue? BaseValue { get; set; }

    /// <summary>Value in the rebase target (V2 / main). <c>null</c> if absent.</summary>
    public KVValue? MainValue { get; set; }

    /// <summary>The overlay's (draft) value. <c>null</c> if the overlay deleted the path or never touched it.</summary>
    public KVValue? OursValue { get; set; }

    public KVConflictResolution Resolution { get; set; } = KVConflictResolution.Unresolved;

    /// <summary>
    /// The combined value of an <see cref="KVConflictKind.ElementMerge"/> entry, applied when it is resolved as
    /// <see cref="KVConflictResolution.Both"/>; <c>null</c> for every other kind.
    /// </summary>
    public KVValue? MergedValue { get; set; }

    /// <summary>
    /// True for real conflicts: the outcome is the user's choice, and <see cref="KVOverlay.FinishRebase"/> is blocked
    /// while one is unresolved. An <see cref="KVConflictKind.ElementMerge"/> entry starts resolved
    /// (<see cref="KVConflictResolution.Both"/>), so it never blocks unless the caller chooses otherwise.
    /// </summary>
    public bool RequiresResolution => this.Kind is KVConflictKind.Value or KVConflictKind.DeleteEdit or KVConflictKind.Structural
        or KVConflictKind.ElementOrder or KVConflictKind.ElementMerge;

    /// <summary>True for non-conflicting incoming changes (default-accepted, individually rejectable).</summary>
    public bool IsIncoming => this.Kind is KVConflictKind.Incoming or KVConflictKind.IncomingItem;

    /// <summary>
    /// True for entries with a fixed outcome (<see cref="KVConflictKind.Order"/>, <see cref="KVConflictKind.Converged"/>,
    /// <see cref="KVConflictKind.Computed"/>): reported, never resolvable.
    /// </summary>
    public bool IsFixed => this.Kind is KVConflictKind.Order or KVConflictKind.Converged or KVConflictKind.Computed;

    public bool IsResolved => this.Resolution != KVConflictResolution.Unresolved;

    public void Resolve(KVConflictResolution resolution)
    {
        if (resolution == KVConflictResolution.Unresolved)
            throw new ArgumentException("Cannot resolve an entry back to Unresolved.", nameof(resolution));
        if (!Enum.IsDefined(resolution))
        {
            throw new ArgumentOutOfRangeException(
                nameof(resolution), resolution, "A rebase chooses Ours, Theirs or (for a combinable array) Both; edit the draft after the rebase for any other value.");
        }

        if (this.Kind == KVConflictKind.Converged)
        {
            throw new InvalidOperationException(
                $"'{this.Path}' cannot be chosen: both sides made the same change, so there is nothing to choose between.");
        }

        if (this.Kind == KVConflictKind.Computed)
        {
            throw new InvalidOperationException(
                $"'{this.Path}' cannot be chosen: it is a computed field, recalculated from the merged data when the rebase finishes.");
        }

        if (this.IsFixed)
        {
            throw new InvalidOperationException(
                $"The order of '{this.Path}' cannot be chosen: when both sides changed the membership, the merged order is the target's.");
        }

        if (resolution == KVConflictResolution.Both && this.Kind != KVConflictKind.ElementMerge)
        {
            throw new InvalidOperationException(
                $"Both is only valid where both sides' element changes to an array combine (ElementMerge), not for the {this.Kind} entry at '{this.Path}'.");
        }

        this.Resolution = resolution;
    }
}
