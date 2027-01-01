using System;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core;

public abstract partial class KVNode
{
    internal static InvalidOperationException DetachedException(Type type) => new(
        $"'{type.Name}' has been detached: it was removed or replaced, or its parent was rebound " +
        "(e.g., after Clear() or Discard()). " +
        "Re-read it from its parent to get the current bound instance.");

    internal void BindRuntime(KVModel model, KVNodeDefinition definition, KVNodeBase? parent = null)
    {
        this.Bind(model, definition, parent);
    }

    internal void RebindCurrentContextForPatch() => this.Bind(this.Model, this.Definition, this.Parent);

    // Cuts the node, and everything inside it, off the stored data: it was removed or replaced, so a later use
    // of a reference someone still holds must fail instead of writing data for an object that is gone.
    internal void DetachRuntime()
    {
        if (this.isDetached) return;
        this.DetachActiveNestedNodes();
        this.nestedSlotModels?.Clear();

        if (this.IsBound)
        {
            foreach (var nodeDefinition in this.Definition.Nodes)
                nodeDefinition.GetChildNode(this).DetachRuntime();

            foreach (var collectionDefinition in this.Definition.Collections)
                (collectionDefinition.GetCollection(this) as KVCollectionNodeBase)?.DetachRuntime();
        }

        this.isDetached = true;
        this.Parent = null;
        this.Model = null!;
        this.Definition = null!;
    }

    internal virtual InvalidOperationException NotBoundException() => new InvalidOperationException(
        $"'{this.GetType().Name}' is not bound. " +
        "Do not instantiate KVNode subclasses directly with 'new'. " +
        "Use KVRootNode.Create<T>() for root nodes or collection.Create() for items.");

    protected virtual void Bind(KVModel model, KVNodeDefinition definition, KVNodeBase? parent = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(definition);

        this.EnsureNotBoundElsewhere(definition, parent);

        this.DetachActiveNestedNodes();
        this.nestedSlotModels?.Clear();

        this.isDetached = false;
        this.Parent = parent;
        this.Model = model;
        this.Definition = definition;

        this.BindFieldGroups(model, definition);
        this.BindCollections(model, definition);
        this.CreateNestedSlotModels(model, definition);
    }

    private protected void EnsureNotDetached()
    {
        if (this.isDetached) throw DetachedException(this.GetType());
    }

    private static InvalidOperationException BoundElsewhereException(Type type) => new(
        $"'{type.Name}' is already bound to a different context. " +
        "Each KVNode instance is tied to exactly one parent context.");

    private void EnsureNotBoundElsewhere(KVNodeDefinition definition, KVNodeBase? parent)
    {
        if (!this.isDetached && this.IsBound && (!ReferenceEquals(this.Parent, parent) || !ReferenceEquals(this.Definition, definition)))
        {
            throw BoundElsewhereException(this.GetType());
        }
    }

    private void BindFieldGroups(KVModel model, KVNodeDefinition definition)
    {
        foreach (var nodeDefinition in definition.Nodes)
        {
            var childNode = nodeDefinition.GetChildNode(this)
                            ?? throw new InvalidOperationException($"Node '{nodeDefinition.SubSegmentPath}' resolved to null.");
            childNode.Bind(model.CreateChildModel(nodeDefinition.SubSegmentPath), nodeDefinition, this);
        }
    }

    private void BindCollections(KVModel model, KVNodeDefinition definition)
    {
        foreach (var collectionDefinition in definition.Collections)
        {
            if (string.IsNullOrWhiteSpace(collectionDefinition.SubSegmentPath))
                throw new InvalidOperationException("Collection definitions must define SubSegmentPath.");

            var collectionNode = collectionDefinition.GetCollection(this)
                                 ?? throw new InvalidOperationException($"Collection '{collectionDefinition.SubSegmentPath}' resolved to null.");
            var collectionModel = model.CreateChildModel(collectionDefinition.SubSegmentPath);
            collectionModel.Overlay.RestorePath(collectionModel.DataPath);
            collectionNode.Bind(collectionModel, collectionDefinition, this);
        }
    }

    private void CreateNestedSlotModels(KVModel model, KVNodeDefinition definition)
    {
        foreach (var nestedNodeDefinition in definition.NestedNodes)
        {
            if (string.IsNullOrWhiteSpace(nestedNodeDefinition.SubSegmentPath))
                throw new InvalidOperationException("Nested node definitions must define SubSegmentPath.");
            (this.nestedSlotModels ??= new(StringComparer.Ordinal))[nestedNodeDefinition.SubSegmentPath] = model.CreateChildModel(nestedNodeDefinition.SubSegmentPath);
        }
    }

    private void EnsureBound()
    {
        this.EnsureNotDetached();

        if (!this.IsBound) throw this.NotBoundException();
    }

    private void DetachActiveNestedNodes()
    {
        if (this.activeNestedNodes is null) return;
        foreach (var activeNode in this.activeNestedNodes.Values)
            activeNode.Node.DetachRuntime();
        this.activeNestedNodes.Clear();
    }
}
