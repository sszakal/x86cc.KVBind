using System;
using System.Collections.Generic;
using System.Linq;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core;

// What a DISCARD patch may not revert: a change application code made to a PatchReadOnly() member, and the items of a
// collection whose AllowOperations() does not include the operation that the revert amounts to.
internal static class KVDiscardGuard
{
    public static void EnsureAllowed(KVRootNode root, string discardPath, KVPatchOperation operation)
    {
        EnsureKeepsRestrictedMembership(root, discardPath, operation);
        EnsureKeepsPatchReadOnly(root, discardPath, operation);
    }

    // ── PatchReadOnly() ──────────────────────────────────────────────────────────────────────────────────

    private static void EnsureKeepsPatchReadOnly(KVRootNode root, string discardPath, KVPatchOperation operation)
    {
        var changes = root.Model.Overlay.Changes;
        foreach (var memberPath in PatchReadOnlyPaths(root, discardPath))
        {
            // The part of the member that the discard reaches, if any.
            var reached = IsUnder(memberPath, discardPath) ? memberPath : discardPath;
            if (IsUnder(reached, memberPath) && changes.ContainsUnder(reached))
                throw KVPatchRuntime.PatchReadOnly(operation, memberPath);
        }
    }

    // The data paths of the read-only members of the bound nodes. A computed field is none of them: it is recalculated
    // after the discard. Objects born in the draft that the discard removes take their members with them.
    private static IEnumerable<string> PatchReadOnlyPaths(KVNode node, string discardPath)
    {
        var definition = node.Definition;
        var readOnly = definition.Fields.Where(field => !field.IsComputed && !IsNewbornDefault(node, field))
            .Concat<KVDefinition>(definition.Nodes).Concat(definition.Collections).Concat(definition.NestedNodes)
            .Where(member => member.IsPatchReadOnly)
            .Select(member => KVPath.Combine(node.Model.DataPath, member.SubSegmentPath));
        return readOnly.Concat(node.Children(member => !member.IsPatchReadOnly)
            .Where(child => !(IsUnder(child.Model.DataPath, discardPath) && IsBornInDraft(child)))
            .SelectMany(child => PatchReadOnlyPaths(child, discardPath)));
    }

    // A collection item or nested node the snapshot does not have, or has with another type.
    private static bool IsBornInDraft(KVNode node)
    {
        if (node is not (KVCollectionItemNode or KVNestedNode)) return false;
        var overlay = node.Model.Overlay;
        var typePath = KVTypeToken.PathFor(node.Model.DataPath);
        return overlay.TryGetDraftValue(typePath, out var type) && !KVMerge.ValueEquals(type, overlay.Snapshot.Data.GetValueOrDefault(typePath));
    }

    // An object of the same type may have been reset by code, or created anew by the client (INIT, or REMOVE and ADD);
    // the draft cannot tell. A read-only field that only has its default again was not set by code.
    private static bool IsNewbornDefault(KVNode node, KVFieldDefinition field)
    {
        var path = KVPath.Combine(node.Model.DataPath, field.SubSegmentPath);
        if (!field.HasDefault || !node.Model.Overlay.IsInReplaced(path) || !node.Model.Overlay.TryGetDraftValue(path, out var value)) return false;
        var stored = field.AllowedValues is null || field.DefaultValue is null ? field.DefaultValue : field.AllowedValues.NormalizeForStorage(field.DefaultValue);
        return KVListValue.SameValue(value!.Value, stored);
    }

    // ── AllowOperations() ────────────────────────────────────────────────────────────────────────────────

    // A discard takes a collection's list of items back to the snapshot's, which can add, remove and move items.
    private static void EnsureKeepsRestrictedMembership(KVRootNode root, string discardPath, KVPatchOperation operation)
    {
        foreach (var collection in Collections(root, discardPath).Where(collection => collection.Definition.AllowedOperations is not null))
        {
            var path = collection.Model.DataPath;
            var discarded = KVPath.LastSegment(discardPath);
            if (string.Equals(KVPath.ParentPath(discardPath), path, StringComparison.Ordinal) && !discarded.StartsWith('$'))
                EnsureItemRevertAllowed(collection, discarded, operation);
            else if (IsUnder(KVPath.Combine(path, KVItemList.Key), discardPath))
                EnsureListRevertAllowed(collection, operation);
        }
    }

    // Discarding one item: one the draft added disappears, one it removed comes back.
    private static void EnsureItemRevertAllowed(KVCollectionNodeBase collection, string itemId, KVPatchOperation operation)
    {
        var isCurrent = collection.GetActiveItemIds().Contains(itemId, StringComparer.Ordinal);
        var isCommitted = CommittedItemIds(collection).Contains(itemId, StringComparer.Ordinal);
        if (isCurrent != isCommitted) Require(collection, isCurrent ? KVPatchOperations.Remove : KVPatchOperations.Add, operation);
    }

    private static void EnsureListRevertAllowed(KVCollectionNodeBase collection, KVPatchOperation operation)
    {
        var current = collection.GetActiveItemIds();
        var committed = CommittedItemIds(collection);
        var currentSet = current.ToHashSet(StringComparer.Ordinal);
        var committedSet = committed.ToHashSet(StringComparer.Ordinal);

        if (!committedSet.IsSubsetOf(currentSet)) Require(collection, KVPatchOperations.Add, operation);
        if (!currentSet.IsSubsetOf(committedSet)) Require(collection, KVPatchOperations.Remove, operation);
        if (!KVItemList.AreSame(current.Where(committedSet.Contains), committed.Where(currentSet.Contains))) Require(collection, KVPatchOperations.Move, operation);
    }

    private static List<string> CommittedItemIds(KVCollectionNodeBase collection) =>
        KVItemList.Read(collection.Model.Overlay.Snapshot.Data.GetValueOrDefault(KVPath.Combine(collection.Model.DataPath, KVItemList.Key)));

    // The bound collections the discard may reach. An item that is only in the draft and that the discard removes takes
    // the collections in it along.
    private static IEnumerable<KVCollectionNodeBase> Collections(KVNode node, string discardPath)
    {
        var own = node.Definition.Collections.Select(definition => definition.GetCollection(node)).OfType<KVCollectionNodeBase>();
        return own.Concat(node.Children()
            .Where(child => !(child is KVCollectionItemNode && IsUnder(child.Model.DataPath, discardPath) && !child.Model.Overlay.Snapshot.ContainsPathOrDescendant(child.Model.DataPath)))
            .SelectMany(child => Collections(child, discardPath)));
    }

    private static void Require(KVCollectionNodeBase collection, string needed, KVPatchOperation operation)
    {
        if (!collection.Definition.IsOperationAllowed(needed))
            throw KVPatchRuntime.Disallowed(needed, collection.Definition, operation);
    }

    // Everything lies under the root, whose path is empty.
    private static bool IsUnder(string path, string ancestor) => KVPath.IsSameOrDescendant(path, ancestor);
}
