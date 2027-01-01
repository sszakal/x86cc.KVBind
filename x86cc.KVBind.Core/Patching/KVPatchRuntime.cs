using System;
using System.Collections.Generic;
using System.Linq;

namespace x86cc.KVBind.Core;

internal static class KVPatchRuntime
{
    internal static void Apply(KVRootNode root, IEnumerable<KVPatchOperation> operations)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(operations);

        var context = new KVPatchExecutionContext
        {
            Root = root
        };

        foreach (var operation in operations)
        {
            ArgumentNullException.ThrowIfNull(operation, nameof(operations));
            var target = KVPatchTargetResolver.Resolve(root, operation);
            KVPatchOperationRegistry.Apply(target, operation, context);
        }
    }

    internal static InvalidOperationException PatchReadOnly(KVPatchOperation operation, string memberPath)
    {
        return new InvalidOperationException($"Patch operation '{operation.OperationCode}' for '{operation.Path}' is not allowed: '{memberPath}' is patch read-only.");
    }

    internal static InvalidOperationException Disallowed(string disallowed, KVCollectionDefinition definition, KVPatchOperation operation)
    {
        return new InvalidOperationException($"Patch operation '{operation.OperationCode}' for '{operation.Path}' is not allowed: collection '{definition.SubSegmentPath}' does not allow '{disallowed}'.");
    }

    // True when the definition declares a PatchReadOnly() member anywhere beneath it. A computed field does not count: a
    // reset or discard around it is recalculated, not blocked.
    internal static bool ContainsPatchReadOnly(KVNodeDefinition definition) =>
        definition.SelfAndDescendants().Any(node =>
            node.Fields.Exists(field => field.IsPatchReadOnly && !field.IsComputed)
            || node.Nodes.Exists(group => group.IsPatchReadOnly)
            || node.Collections.Exists(collection => collection.IsPatchReadOnly)
            || node.NestedNodes.Exists(nested => nested.IsPatchReadOnly));
}
