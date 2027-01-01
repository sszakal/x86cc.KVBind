using System.Collections.Generic;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core;

public abstract partial class KVNode : KVNodeBase
{
    // Lazily allocated — most nodes (collection items, groups without nested nodes) never declare nested
    // nodes, so these stay null and avoid two empty dictionaries per node.
    private Dictionary<string, ActiveNestedNode>? activeNestedNodes;
    private Dictionary<string, KVModel>? nestedSlotModels;
    private bool isDetached;

    public KVNodeBase? Parent { get; private set; }

    public KVModel Model { get; private set; } = null!;

    public KVNodeDefinition Definition { get; protected set; } = null!;

    // True once this node was removed or replaced, or lies inside something that was.
    internal bool IsDetached => this.isDetached;

    internal bool IsBound => this.Model is not null && this.Definition is not null;

    internal override string GetCanonicalPath() => this.Model?.DataPath ?? string.Empty;

    // changed limits the walk to what the draft touched; null walks everything, with the same result.
    internal KVChangeDeltaGroup ComputeDeltas(string nodePath, bool isCollectionItem, KVChangedPaths? changed)
        => KVDeltaComputer.Compute(this, nodePath, isCollectionItem, changed);

    internal void EmitChange(string canonicalPath, object? oldValue, object? newValue, KVChangeKind kind = KVChangeKind.Value)
        => KVChangeReactionRuntime.Emit(this, canonicalPath, oldValue, newValue, kind);

    // Notifies reactions that a nested node slot was initialized (newNode set; oldTypeToken is the type it
    // replaced, if any) or dropped (newNode null). The change path is the slot itself.
    internal void EmitNestedNodeChange(string nestedNodeKey, string? oldTypeToken, KVNestedNode? newNode)
    {
        if (string.IsNullOrWhiteSpace(oldTypeToken)) oldTypeToken = null;
        if (oldTypeToken is null && newNode is null) return;

        this.EmitChange(
            KVPath.Combine(this.GetCanonicalPath(), nestedNodeKey),
            oldTypeToken,
            newNode,
            newNode is null ? KVChangeKind.Removed : KVChangeKind.Added);
    }

    internal void RecordNestedNodeBirth(string nestedNodeKey, string? oldTypeToken) =>
        KVChangeReactionRuntime.RecordBirth(
            this,
            KVPath.Combine(this.GetCanonicalPath(), nestedNodeKey),
            string.IsNullOrWhiteSpace(oldTypeToken) ? null : oldTypeToken);

    private sealed record ActiveNestedNode(KVNestedNode Node, string TypeToken, KVModel Model);
}
