using System;
using System.Collections.Generic;
using System.Linq;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core;

// Finds what a canonical data path is in a definition, without a bound aggregate (a rebase or a migration
// works on overlays). Collection items and nested nodes are typed by their stored $type.
internal static class KVDefinitionPaths
{
    private const string TypeKey = "$type";

    // True when `path` is a field declared Computed(). `typeAt` returns the type token stored at a path (an
    // item's or a nested node's "$type"), or null when it is unknown; then every type the definition allows
    // there is considered.
    internal static bool IsComputedField(KVNodeDefinition root, string path, Func<string, string?> typeAt)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(typeAt);

        var segments = KVPath.Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length > 0 && IsComputedField(root, segments, 0, string.Empty, typeAt);
    }

    // True when a Computed() field is declared anywhere beneath the definition. Definitions can be recursive,
    // so each one is visited once.
    internal static bool ContainsComputed(KVNodeDefinition definition) =>
        ContainsComputed(definition, new HashSet<KVNodeDefinition>(ReferenceEqualityComparer.Instance));

    private static bool ContainsComputed(KVNodeDefinition definition, HashSet<KVNodeDefinition> visited)
    {
        if (!visited.Add(definition))
        {
            return false;
        }

        return definition.Fields.Any(static field => field.IsComputed)
            || definition.Nodes.Any(node => ContainsComputed(node, visited))
            || definition.Collections.Any(collection => collection.ItemDefinitionsByToken.Values.Any(item => ContainsComputed(item.NodeDefinition, visited)))
            || definition.NestedNodes.Any(nested => nested.TypeDefinitionsByToken.Values.Any(type => ContainsComputed(type.NodeDefinition, visited)));
    }

    private static bool IsComputedField(KVNodeDefinition node, string[] segments, int index, string prefix, Func<string, string?> typeAt)
    {
        var segment = segments[index];
        if (index == segments.Length - 1)
        {
            return node.FindField(segment) is { IsComputed: true };
        }

        var path = KVPath.Combine(prefix, segment);
        if (node.FindNode(segment) is { } group)
        {
            return IsComputedField(group, segments, index + 1, path, typeAt);
        }

        if (node.FindCollection(segment) is { } collection)
        {
            // Collection/<id>/<member...>: the item's own definition continues after the id.
            if (index + 2 >= segments.Length) return false;
            var itemPath = KVPath.Combine(path, segments[index + 1]);
            var items = Candidates(collection.ItemDefinitionsByToken, typeAt(KVPath.Combine(itemPath, TypeKey)));
            return items.Any(item => IsComputedField(item.NodeDefinition, segments, index + 2, itemPath, typeAt));
        }

        if (node.FindNestedNode(segment) is { } nested)
        {
            var types = Candidates(nested.TypeDefinitionsByToken, typeAt(KVPath.Combine(path, TypeKey)));
            return types.Any(type => IsComputedField(type.NodeDefinition, segments, index + 1, path, typeAt));
        }

        return false;
    }

    private static IEnumerable<T> Candidates<T>(IReadOnlyDictionary<string, T> byToken, string? token) =>
        token is not null && byToken.TryGetValue(token, out var known) ? [known] : byToken.Values;
}
