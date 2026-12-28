using System;
using System.Collections.Generic;
using x86cc.KVBind.Core.Abstractions;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core;

internal readonly record struct KVReactionFrame(
    string NodeCanonicalPath,
    string ChangedPath,
    KVChangeReactionDescriptor Reaction);

internal static class KVChangeReactionRuntime
{
    private const int MaxReactionChainLength = 16;

    // Notes in the running patch's change set that something is being added, before its defaults are applied: a
    // reaction to a default may remove it again, and the two then cancel out. Emit reports it once it is complete.
    internal static void RecordBirth(KVNode source, string canonicalPath, object? oldTypeToken) =>
        ResolveRoot(source).ReactionExecutionState.Recorder?.Record(canonicalPath, oldTypeToken, newValue: null, KVChangeKind.Added);

    internal static void Emit(KVNode source, string canonicalPath, object? oldValue, object? newValue, KVChangeKind kind)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(canonicalPath);

        var root = ResolveRoot(source);
        var state = root.ReactionExecutionState;
        EnsureComputedWrite(state, source, canonicalPath, kind);
        state.Recorder?.Record(canonicalPath, oldValue, newValue, kind);
        var isTopLevel = state.EnterScope();

        try
        {
            // Walk ancestors manually (no iterator allocation) and only compute the relative path
            // (a substring) for ancestors that actually declare change reactions.
            KVNode? ancestor = source;
            Queue<KVNode>? above = null;
            while (ancestor is not null)
            {
                if (!ancestor.IsDetached && ancestor.Definition.ChangeReactions.Count > 0)
                {
                    var ancestorPath = ancestor.GetCanonicalPath();
                    var relativePath = KVPath.RelativeTo(canonicalPath, ancestorPath);
                    if (relativePath is not null)
                    {
                        foreach (var reaction in ancestor.Definition.ChangeReactions)
                        {
                            if (state.ComputedOnly && !reaction.IsComputed) continue;
                            if (ancestor.IsDetached) break;
                            if (reaction.Pattern.Matches(relativePath))
                            {
                                // A reaction may remove the item it runs for, which cuts the item off its
                                // parents: remember them, as their reactions still have to run.
                                above ??= AncestorsOf(ancestor);
                                InvokeReaction(state, ancestor, ancestorPath, reaction, relativePath, oldValue, newValue, kind);
                            }
                        }
                    }
                }

                if (above is null) ancestor = ParentNode(ancestor);
                else above.TryDequeue(out ancestor);
            }
        }
        finally
        {
            state.ExitScope(isTopLevel);
        }
    }

    // The data at `replacedPath` changed wholesale without per-value notifications. Runs, once each, every
    // reaction that watches that path or anything beneath it — innermost nodes first, so a derived value
    // on an item is fresh before a total over the items is recomputed.
    internal static void EmitReplaced(KVNode source, string replacedPath)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(replacedPath);

        var root = ResolveRoot(source);
        var state = root.ReactionExecutionState;
        if (state.CurrentComputedReaction is { } computed)
        {
            throw new InvalidOperationException(
                $"Computed reaction '{computed.Name}' replaced the data at '{replacedPath}' (Reset, Discard or Clear). A computed reaction only recalculates computed fields; use OnChange for a reaction that resets or discards.");
        }

        state.Recorder?.Record(replacedPath, oldValue: null, newValue: null, KVChangeKind.Replaced);
        var isTopLevel = state.EnterScope();

        try
        {
            NotifyReplaced(state, root, KVPath.Normalize(replacedPath));

            // A computed field inside the replaced data may be calculated from values outside it (a summary
            // group over the items), which the reactions above did not see change: recalculate them all. They
            // only recalculate, so running one again changes nothing that was current.
            if (root.Definition.ContainsComputed)
            {
                RecomputeAll(state, root);
            }
        }
        finally
        {
            state.ExitScope(isTopLevel);
        }
    }

    // Runs the computed reactions (Computed(...)) again, innermost nodes first, each once per node: those
    // watching one of `changedPaths` or something beneath it, and every one on a node inside a changed path.
    // No OnChange reaction runs, also not for the computed fields this writes. After a rebase the changed
    // paths are what the incoming commits touched: the draft's own edits already ran their reactions.
    internal static void Recompute(KVRootNode root, IReadOnlyList<string> changedPaths)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(changedPaths);
        if (changedPaths.Count == 0) return;

        var state = root.ReactionExecutionState;
        var isTopLevel = state.EnterScope();
        try
        {
            RecomputeComputedOnly(state, root, changedPaths);
        }
        finally
        {
            state.ExitScope(isTopLevel);
        }
    }

    // Raise(...) calls this: a computed reaction may not announce anything, since it runs again after a rebase.
    internal static void EnsureNotComputing(KVRootNode root, object domainEvent)
    {
        if (root.ReactionExecutionState.CurrentComputedReaction is { } computed)
        {
            throw new InvalidOperationException(
                $"Computed reaction '{computed.Name}' raised '{domainEvent.GetType().Name}'. A computed reaction only recalculates computed fields and runs again after a rebase, so it cannot raise domain events; use OnChange.");
        }
    }

    internal static KVRootNode ResolveRoot(KVNode source)
    {
        KVNode? current = source;
        while (current is not null)
        {
            if (current is KVRootNode root)
            {
                return root;
            }

            current = ParentNode(current);
        }

        throw new InvalidOperationException($"'{source.GetType().Name}' is not bound under a root aggregate.");
    }

    private static void RecomputeAll(KVReactionExecutionState state, KVRootNode root) =>
        RecomputeComputedOnly(state, root, [string.Empty]);

    private static void RecomputeComputedOnly(KVReactionExecutionState state, KVRootNode root, IReadOnlyList<string> changedPaths)
    {
        var wasComputedOnly = state.ComputedOnly;
        state.ComputedOnly = true;
        try
        {
            Recompute(state, root, changedPaths);
        }
        finally
        {
            state.ComputedOnly = wasComputedOnly;
        }
    }

    // A computed reaction writes computed fields only: no other field, no structural change.
    private static void EnsureComputedWrite(KVReactionExecutionState state, KVNode source, string canonicalPath, KVChangeKind kind)
    {
        if (state.CurrentComputedReaction is not { } computed) return;

        if (kind != KVChangeKind.Value)
        {
            throw new InvalidOperationException(
                $"Computed reaction '{computed.Name}' made a structural change ({kind}) at '{canonicalPath}'. A computed reaction only recalculates computed fields; use OnChange for a reaction that adds, removes or moves.");
        }

        var fieldKey = KVPath.RelativeTo(canonicalPath, source.GetCanonicalPath()) ?? canonicalPath;
        if (source.Definition.FindField(fieldKey) is not { IsComputed: true })
        {
            throw new InvalidOperationException(
                $"Computed reaction '{computed.Name}' wrote '{canonicalPath}', which is not a computed field. A computed reaction may only write fields declared Computed(); use OnChange for a reaction that changes other values.");
        }
    }

    private static void Recompute(KVReactionExecutionState state, KVNode node, IReadOnlyList<string> changedPaths)
    {
        foreach (var child in ChildNodes(node))
        {
            Recompute(state, child, changedPaths);
        }

        var reactions = node.Definition.ChangeReactions;
        if (reactions.Count == 0) return;

        var nodePath = node.GetCanonicalPath();
        foreach (var reaction in reactions)
        {
            if (reaction.IsComputed && TryMatchChanged(reaction, nodePath, changedPaths, out var changedPath))
            {
                InvokeReaction(state, node, nodePath, reaction, changedPath, oldValue: null, newValue: null, KVChangeKind.Replaced);
            }
        }
    }

    // Finds the first changed path the reaction watches, or that holds something the reaction watches, as a
    // path relative to the node. It is empty when the whole node lies inside a changed path.
    private static bool TryMatchChanged(KVChangeReactionDescriptor reaction, string nodePath, IReadOnlyList<string> changedPaths, out string changedPath)
    {
        foreach (var path in changedPaths)
        {
            var relativePath = KVPath.RelativeTo(path, nodePath);
            if (relativePath is not null)
            {
                if (reaction.Pattern.MatchesAtOrUnder(relativePath))
                {
                    changedPath = relativePath;
                    return true;
                }
            }
            else if (KVPath.IsSameOrDescendant(nodePath, path))
            {
                changedPath = string.Empty;
                return true;
            }
        }

        changedPath = string.Empty;
        return false;
    }

    // Field groups, then collection items, then active nested nodes.
    private static IEnumerable<KVNode> ChildNodes(KVNode node)
    {
        foreach (var nodeDefinition in node.Definition.Nodes)
        {
            yield return nodeDefinition.GetChildNode(node);
        }

        foreach (var collectionDefinition in node.Definition.Collections)
        {
            var collection = collectionDefinition.GetCollection(node);
            foreach (var itemId in collection.GetActiveItemIds())
            {
                if (collection.GetById(itemId) is { } item)
                {
                    yield return item;
                }
            }
        }

        foreach (var nestedDefinition in node.Definition.NestedNodes)
        {
            var nestedModel = node.GetNestedNodeModel(nestedDefinition.SubSegmentPath);
            if (node.GetActiveNestedNode(nestedDefinition, nestedModel) is { } nestedNode)
            {
                yield return nestedNode;
            }
        }
    }

    private static void NotifyReplaced(KVReactionExecutionState state, KVNode node, string replacedPath)
    {
        var nodePath = node.GetCanonicalPath();
        var relativePath = KVPath.RelativeTo(replacedPath, nodePath);

        // Neither inside the replaced subtree nor on the way to it.
        if (relativePath is null && !KVPath.IsSameOrDescendant(nodePath, replacedPath)) return;

        NotifyReplacedDescendants(state, node, replacedPath);
        if (node.IsDetached) return;

        // A node inside the replaced subtree was replaced as a whole: every one of its reactions applies.
        var changedPath = relativePath ?? string.Empty;
        foreach (var reaction in node.Definition.ChangeReactions)
        {
            if (node.IsDetached) break;
            if (reaction.Pattern.MatchesAtOrUnder(changedPath))
            {
                InvokeReaction(state, node, nodePath, reaction, changedPath, oldValue: null, newValue: null, KVChangeKind.Replaced);
            }
        }
    }

    // Field groups, then collection items, then active nested nodes.
    private static void NotifyReplacedDescendants(KVReactionExecutionState state, KVNode node, string replacedPath)
    {
        foreach (var nodeDefinition in node.Definition.Nodes)
        {
            NotifyReplaced(state, nodeDefinition.GetChildNode(node), replacedPath);
        }

        foreach (var collectionDefinition in node.Definition.Collections)
        {
            NotifyReplacedItems(state, collectionDefinition.GetCollection(node), replacedPath);
        }

        foreach (var nestedDefinition in node.Definition.NestedNodes)
        {
            var nestedModel = node.GetNestedNodeModel(nestedDefinition.SubSegmentPath);
            if (node.GetActiveNestedNode(nestedDefinition, nestedModel) is { } nestedNode)
            {
                NotifyReplaced(state, nestedNode, replacedPath);
            }
        }
    }

    private static void NotifyReplacedItems(KVReactionExecutionState state, IKVCollectionNode collection, string replacedPath)
    {
        foreach (var itemId in collection.GetActiveItemIds())
        {
            if (collection.GetById(itemId) is { } item)
            {
                NotifyReplaced(state, item, replacedPath);
            }
        }
    }

    private static Queue<KVNode> AncestorsOf(KVNode node)
    {
        var ancestors = new Queue<KVNode>();
        for (var parent = ParentNode(node); parent is not null; parent = ParentNode(parent))
            ancestors.Enqueue(parent);
        return ancestors;
    }

    private static KVNode? ParentNode(KVNode node) => node.Parent switch
    {
        KVNode parentNode => parentNode,
        IKVCollectionNode { Parent: KVNode collectionParent } => collectionParent,
        _ => null
    };

    private static void InvokeReaction(
        KVReactionExecutionState state,
        KVNode node,
        string nodeCanonicalPath,
        KVChangeReactionDescriptor reaction,
        string changedPath,
        object? oldValue,
        object? newValue,
        KVChangeKind kind)
    {
        if (state.Stack.Count >= MaxReactionChainLength)
        {
            throw new InvalidOperationException($"Change reaction chain exceeded {MaxReactionChainLength} frames. Check for runaway change reactions involving '{changedPath}'.");
        }

        var frame = new KVReactionFrame(nodeCanonicalPath, changedPath, reaction);
        if (!state.ActiveFrames.Add(frame))
        {
            throw new InvalidOperationException($"Cyclic change reaction detected for '{changedPath}' on '{nodeCanonicalPath}'.");
        }

        state.Stack.Push(frame);
        try
        {
            reaction.Invoke(node, changedPath, oldValue, newValue, kind);
        }
        finally
        {
            state.Stack.Pop();
            state.ActiveFrames.Remove(frame);
        }
    }
}

internal sealed class KVReactionExecutionState
{
    private int scopeDepth;

    internal Stack<KVReactionFrame> Stack { get; } = [];

    internal HashSet<KVReactionFrame> ActiveFrames { get; } = [];

    // Set while KVRootNode.Patch runs: collects the patch's changes, including those its reactions make.
    internal KVPatchChangeRecorder? Recorder { get; set; }

    // Set while computed reactions run again (after a rebase, Recompute): OnChange reactions are skipped.
    internal bool ComputedOnly { get; set; }

    // The computed reaction whose code is running now (the innermost frame), if it is one: its writes are
    // checked. A reaction it triggers runs in its own frame, under its own rules.
    internal KVChangeReactionDescriptor? CurrentComputedReaction =>
        this.Stack.TryPeek(out var frame) && frame.Reaction.IsComputed ? frame.Reaction : null;

    internal bool EnterScope()
    {
        return this.scopeDepth++ == 0;
    }

    internal void ExitScope(bool isTopLevel)
    {
        this.scopeDepth--;
        if (isTopLevel)
        {
            this.Stack.Clear();
            this.ActiveFrames.Clear();
            this.scopeDepth = 0;
            this.ComputedOnly = false;
        }
    }
}
