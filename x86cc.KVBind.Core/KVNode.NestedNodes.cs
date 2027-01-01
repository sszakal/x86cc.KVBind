using System;
using System.Collections.Generic;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core;

public abstract partial class KVNode
{
    // The node in a slot as its stored type says; null when the slot is empty.
    internal KVNestedNode? GetActiveNestedNode(KVNestedNodeDefinition definition)
    {
        var key = definition.SubSegmentPath;
        var model = this.GetNestedNodeModel(key);
        var typeToken = KVTypeToken.Read(model);
        if (string.IsNullOrWhiteSpace(typeToken))
        {
            this.DetachActiveNestedNode(key);
            return null;
        }

        if (this.activeNestedNodes is not null
            && this.activeNestedNodes.TryGetValue(key, out var active)
            && ReferenceEquals(active.Model, model)
            && string.Equals(active.TypeToken, typeToken, StringComparison.Ordinal))
        {
            return active.Node;
        }

        this.DetachActiveNestedNode(key);
        var type = definition.GetTypeDefinition(typeToken);
        return this.Activate(key, type, CreateNode(type));
    }

    // The one way a nested node is born: assigned in code, as a default, and by INIT. What the slot held is gone.
    internal void FillNestedNode(KVNestedNodeDefinition definition, KVNestedNodeTypeDefinition type, KVNestedNode? node = null)
    {
        var key = definition.SubSegmentPath;
        var model = this.GetNestedNodeModel(key);
        var oldTypeToken = KVTypeToken.Read(model);

        // The store first: it rejects a change to an inherited node, which must then stay as it is.
        model.Overlay.ResetSubtree(model.DataPath);
        this.DetachActiveNestedNode(key);
        KVTypeToken.Write(model, type.TypeToken);
        node = this.Activate(key, type, node ?? CreateNode(type));

        this.RecordNestedNodeBirth(key, oldTypeToken);
        node.ApplyDefaultsRecursive();
        if (node.IsDetached) return; // a reaction to a default removed or replaced it, and said so
        this.EmitNestedNodeChange(key, oldTypeToken, node);
    }

    // The one way a nested node is dropped, in code and by DROP.
    internal void DropNestedNode(KVNestedNodeDefinition definition)
    {
        var key = definition.SubSegmentPath;
        var model = this.GetNestedNodeModel(key);
        var oldTypeToken = KVTypeToken.Read(model);

        model.Overlay.Remove(model.DataPath);
        this.DetachActiveNestedNode(key);
        this.EmitNestedNodeChange(key, oldTypeToken, newNode: null);
    }

    internal KVModel GetNestedNodeModel(string nestedNodeKey)
    {
        return this.nestedSlotModels is not null && this.nestedSlotModels.TryGetValue(nestedNodeKey, out var slotModel)
            ? slotModel
            : throw new InvalidOperationException($"Nested node slot '{nestedNodeKey}' is not initialized. Ensure the node is fully bound.");
    }

    protected TBase? GetNestedNode<TBase>(string nestedNodeKey)
        where TBase : KVNestedNode
    {
        this.EnsureBound();
        return (TBase?)this.GetActiveNestedNode(this.GetNestedNodeDefinition(nestedNodeKey));
    }

    protected void SetNestedNode<TBase>(string nestedNodeKey, TBase? value)
        where TBase : KVNestedNode
    {
        this.EnsureBound();
        var definition = this.GetNestedNodeDefinition(nestedNodeKey);
        if (value is null)
        {
            this.DropNestedNode(definition);
            return;
        }

        // Before anything is cleared: the node already in this slot stays as it is, and one that is in use
        // somewhere else is rejected.
        var type = definition.GetTypeDefinition(value.GetType());
        if (ReferenceEquals(value, this.GetActiveNestedNode(definition))) return;
        if (value is { IsDetached: false, IsBound: true }) throw BoundElsewhereException(value.GetType());

        this.FillNestedNode(definition, type, value);
    }

    private static KVNestedNode CreateNode(KVNestedNodeTypeDefinition type) => (KVNestedNode)Activator.CreateInstance(type.ModelType)!;

    private KVNestedNode Activate(string key, KVNestedNodeTypeDefinition type, KVNestedNode node)
    {
        var model = this.GetNestedNodeModel(key);
        node.BindRuntime(model, type.NodeDefinition, this);
        (this.activeNestedNodes ??= new(StringComparer.Ordinal))[key] = new ActiveNestedNode(node, type.TypeToken, model);
        return node;
    }

    private KVNestedNodeDefinition GetNestedNodeDefinition(string nestedNodeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nestedNodeKey);
        return this.Definition.FindNestedNode(nestedNodeKey)
               ?? throw new InvalidOperationException($"Nested node '{nestedNodeKey}' is not declared under '{this.Definition.SubSegmentPath}'.");
    }

    private void DetachActiveNestedNode(string nestedNodeKey)
    {
        if (this.activeNestedNodes is not null && this.activeNestedNodes.Remove(nestedNodeKey, out var activeNode))
            activeNode.Node.DetachRuntime();
    }
}
