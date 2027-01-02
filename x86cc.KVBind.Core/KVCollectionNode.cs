using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using x86cc.KVBind.Core.Abstractions;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core;

// Non-generic base exposes delta computation without requiring the type parameter.
public abstract class KVCollectionNodeBase : KVNodeBase, IKVCollectionNode
{
    // Concrete settable properties — subclass sets via protected set.
    public KVModel Model { get; protected set; } = null!;

    public KVCollectionDefinition Definition { get; protected set; } = null!;

    public KVNodeBase? Parent { get; protected set; }

    public abstract IReadOnlyList<string> GetActiveItemIds();

    public abstract void Bind(KVModel model, KVCollectionDefinition definition, KVNodeBase? parent = null);

    // IKVCollectionNode.GetById is explicitly implemented; subclasses provide GetByIdCore.
    KVNode? IKVCollectionNode.GetById(string itemId) => this.GetByIdCore(itemId);

    public abstract KVNode Create(string itemId, string? typeToken = null);

    public KVNode Create(Guid itemId, string? typeToken = null) => this.Create(KVCollectionItemIds.FromGuid(itemId), typeToken);

    public abstract bool RemoveById(string itemId);

    public abstract bool MoveById(string itemId, int toIndex);

    // Cuts the collection and its items off the stored data (see KVNode.DetachRuntime).
    internal abstract void DetachRuntime();

    internal abstract KVChangeDeltaGroup ComputeDeltas(string collectionPath, KVChangedPaths? changed);

    protected abstract KVNode? GetByIdCore(string itemId);

    protected abstract void Rebind();
}

public class KVCollectionNode<TItem> : KVCollectionNodeBase, IEnumerable<TItem>
    where TItem : KVCollectionItemNode, new()
{
    private readonly Dictionary<string, TItem> items = new(StringComparer.Ordinal);

    private readonly List<string> orderedItemIds = [];

    private bool isDetached;

    protected bool IsBound => this.Model is not null && this.Definition is not null;

    private KVCollectionDefinition AttachedDefinition
    {
        get
        {
            this.EnsureNotDetached();
            return this.Definition;
        }
    }

    private string ItemsPath => KVPath.Combine(this.Model.DataPath, KVItemList.Key);

    public override void Bind(KVModel model, KVCollectionDefinition definition, KVNodeBase? parent = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(definition);

        this.isDetached = false;
        this.Parent = parent;
        this.Model = model;
        this.Definition = definition;

        // An item that is still there after a rebind (Clear, Discard, Reset, ...) keeps its object, so a
        // reference to it stays valid; the objects of items that are gone or changed type are detached.
        var previous = this.items.Count == 0 ? null : new Dictionary<string, TItem>(this.items, StringComparer.Ordinal);
        this.items.Clear();
        this.orderedItemIds.Clear();

        foreach (var itemId in ResolveItemIds(model))
        {
            var itemModel = model.CreateChildModel(itemId);
            var itemDefinition = this.ResolveItemDefinition(itemModel, itemId);
            TItem item;
            if (previous is not null
                && previous.TryGetValue(itemId, out var existing)
                && ReferenceEquals(existing.Definition, itemDefinition.NodeDefinition)
                && previous.Remove(itemId))
            {
                item = existing;
            }
            else
            {
                item = (TItem)Activator.CreateInstance(itemDefinition.ModelType)!;
            }

            item.BindRuntime(itemModel, itemDefinition.NodeDefinition, this);

            this.items[itemId] = item;
            this.orderedItemIds.Add(itemId);
        }

        if (previous is null) return;
        foreach (var gone in previous.Values)
            gone.DetachRuntime();
    }

    public TItem Create() => this.Create(Guid.NewGuid());

    public TItem Create(Guid itemId) => this.Create(KVCollectionItemIds.FromGuid(itemId));

    public TItem Create(string itemId) => (TItem)this.CreateCore(this.AttachedDefinition.GetItemDefinition(typeof(TItem)), itemId);

    public TSubtype Create<TSubtype>()
        where TSubtype : TItem, new()
        => this.Create<TSubtype>(Guid.NewGuid());

    public TSubtype Create<TSubtype>(Guid itemId)
        where TSubtype : TItem, new()
        => this.Create<TSubtype>(KVCollectionItemIds.FromGuid(itemId));

    public TSubtype Create<TSubtype>(string itemId)
        where TSubtype : TItem, new()
        => (TSubtype)this.CreateCore(this.AttachedDefinition.GetItemDefinition(typeof(TSubtype)), itemId);

    public override KVNode Create(string itemId, string? typeToken = null)
    {
        this.EnsureNotDetached();
        var itemDefinition = string.IsNullOrWhiteSpace(typeToken) ? this.Definition.GetItemDefinition(typeof(TItem)) : this.Definition.GetItemDefinition(typeToken);
        return this.CreateCore(itemDefinition, itemId);
    }

    // Typed lookup for polymorphic collections: null when the id is absent, throws when the stored item is
    // a different subtype.
    public TSubtype? Get<TSubtype>(string itemId)
        where TSubtype : TItem
    {
        var item = this.GetById(itemId);
        return item switch
        {
            null => null,
            TSubtype typed => typed,
            _ => throw new InvalidOperationException($"Collection item '{itemId}' is '{item.GetType().FullName}', not '{typeof(TSubtype).FullName}'.")
        };
    }

    public TItem? GetById(string itemId)
    {
        this.EnsureNotDetached();
        if (string.IsNullOrWhiteSpace(itemId)) return null;
        var itemDataPath = KVPath.Combine(this.Model.DataPath, itemId);
        if (this.Model.Overlay.IsRemoved(itemDataPath)) return null;
        return this.items.GetValueOrDefault(itemId);
    }

    public string GetItemId(TItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        foreach (var pair in this.items)
        {
            if (ReferenceEquals(pair.Value, item))
            {
                return pair.Key;
            }
        }

        throw new InvalidOperationException("Item is not tracked by this collection.");
    }

    public override bool RemoveById(string itemId)
    {
        this.EnsureNotDetached();
        if (string.IsNullOrWhiteSpace(itemId)) return false;

        if (!this.items.TryGetValue(itemId, out var item)) return false;

        // The store first: it rejects the removal of an inherited item, which must then stay as it is.
        this.Model.Overlay.Remove(KVPath.Combine(this.Model.DataPath, itemId));
        this.items.Remove(itemId);
        this.orderedItemIds.Remove(itemId);
        this.WriteItemsKey();
        item.DetachRuntime();
        this.EmitCollectionChange(itemId, oldValue: itemId, newValue: null, KVChangeKind.Removed);
        return true;
    }

    public override bool MoveById(string itemId, int toIndex)
    {
        this.EnsureNotDetached();
        if (!this.items.ContainsKey(itemId)) return false;

        if (toIndex < 0 || toIndex >= this.orderedItemIds.Count)
            throw new ArgumentOutOfRangeException(nameof(toIndex));

        var currentIndex = this.orderedItemIds.IndexOf(itemId);
        if (currentIndex < 0 || currentIndex == toIndex) return currentIndex >= 0;

        // The store first: it rejects reordering inherited items, which must then keep their order.
        var reordered = this.orderedItemIds.ToList();
        reordered.RemoveAt(currentIndex);
        reordered.Insert(toIndex, itemId);
        this.Model.Overlay.Set(this.ItemsPath, new KVValue<string[]>(reordered.ToArray()));
        this.orderedItemIds.RemoveAt(currentIndex);
        this.orderedItemIds.Insert(toIndex, itemId);
        this.EmitCollectionChange(itemId, oldValue: currentIndex, newValue: toIndex, KVChangeKind.Moved);
        return true;
    }

    public override IReadOnlyList<string> GetActiveItemIds()
    {
        this.EnsureNotDetached();
        return this.orderedItemIds.AsReadOnly();
    }

    public virtual IEnumerator<TItem> GetEnumerator()
    {
        this.EnsureNotDetached();
        if (!this.IsBound) throw new InvalidOperationException("The collection is not bound: the aggregate it belongs to was not created or bound yet.");

        foreach (var itemId in this.orderedItemIds)
        {
            if (this.items.TryGetValue(itemId, out var collectionItem))
                yield return collectionItem;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

    internal override string GetCanonicalPath() => this.Model?.DataPath ?? string.Empty;

    internal override void DetachRuntime()
    {
        if (this.isDetached) return;
        foreach (var item in this.items.Values)
            item.DetachRuntime();

        this.items.Clear();
        this.orderedItemIds.Clear();
        this.isDetached = true;
        this.Parent = null;
        this.Model = null!;
        this.Definition = null!;
    }

    internal override KVChangeDeltaGroup ComputeDeltas(string collectionPath, KVChangedPaths? changed)
    {
        var deltas = new List<KVChangeDelta>();
        var children = new List<KVChangeDeltaGroup>();

        var snapIds = this.ReadSnapshotItemIds();
        var snapSet = new HashSet<string>(snapIds, StringComparer.Ordinal);
        var draftSet = new HashSet<string>(this.orderedItemIds, StringComparer.Ordinal);

        // Items in snapshot but not in draft → removed.
        foreach (var id in snapIds)
        {
            if (!draftSet.Contains(id))
                deltas.Add(new KVChangeDelta(KVPath.Combine(collectionPath, id), KVChangeDeltaType.Removed));
        }

        // Of the items in both, so that adding or removing one is not a new order of the others.
        if (!KVItemList.AreSame(snapIds, this.orderedItemIds)
            && !KVItemList.AreSame(snapIds.Where(draftSet.Contains), this.orderedItemIds.Where(snapSet.Contains)))
        {
            deltas.Add(new KVChangeDelta(collectionPath, KVChangeDeltaType.Reordered));
        }

        // Active items — pass isNew so new items short-circuit to Added.
        foreach (var (itemId, itemNode) in this.items)
        {
            var itemPath = KVPath.Combine(collectionPath, itemId);
            if (changed?.Reaches(itemPath) == false) continue;
            var isNew = !snapSet.Contains(itemId);
            var itemDeltas = itemNode.ComputeDeltas(itemPath, isCollectionItem: isNew, changed);
            if (itemDeltas.Deltas.Count > 0 || itemDeltas.Children.Count > 0)
                children.Add(itemDeltas);
        }

        return new KVChangeDeltaGroup(deltas, children);
    }

    protected override KVNode? GetByIdCore(string itemId) => this.GetById(itemId);

    protected override void Rebind() => this.Bind(this.Model, this.Definition, this.Parent);

    private static IEnumerable<string> ResolveItemIds(KVModel model)
    {
        var itemsPath = KVPath.Combine(model.DataPath, KVItemList.Key);
        if (model.Overlay.TryGet(itemsPath, out var val) && val?.Value is string[] ids)
            return ids;
        return [];
    }

    private string[] ReadSnapshotItemIds() =>
        this.Model.Overlay.Snapshot.TryGet(this.ItemsPath, out var snapVal) && snapVal?.Value is string[] ids ? ids : [];

    private void EnsureNotDetached()
    {
        if (this.isDetached) throw KVNode.DetachedException(this.GetType());
    }

    private KVNode CreateCore(KVCollectionItemDefinition itemDefinition, string itemId)
    {
        KVCollectionItemIds.EnsureValid(itemId);

        if (this.items.ContainsKey(itemId))
        {
            throw new InvalidOperationException($"Collection item id '{itemId}' already exists.");
        }

        var item = (TItem)Activator.CreateInstance(itemDefinition.ModelType)!;

        // Re-adding a previously removed id must yield a fresh item: lift the tombstone without letting the
        // old snapshot data underneath it resurface.
        var itemDataPath = KVPath.Combine(this.Model.DataPath, itemId);
        this.Model.Overlay.ReviveRemovedPath(itemDataPath);

        var childModel = this.Model.CreateChildModel(itemId);
        KVTypeToken.Write(childModel, itemDefinition.TypeToken);

        item.BindRuntime(childModel, itemDefinition.NodeDefinition, this);

        this.items[itemId] = item;
        this.orderedItemIds.Add(itemId);
        this.WriteItemsKey();

        // A new item is born here (code, ADD patch, seeding): materialize its declared defaults — field
        // defaults, default nested types, seeded sub-collections — before anyone observes it.
        if (this.Parent is KVNode parentNode) KVChangeReactionRuntime.RecordBirth(parentNode, itemDataPath, oldTypeToken: null);
        item.ApplyDefaultsRecursive();
        if (item.IsDetached) return item; // a reaction to a default removed it, and said so
        this.EmitCollectionChange(itemId, oldValue: null, newValue: item, KVChangeKind.Added);
        return item;
    }

    private KVCollectionItemDefinition ResolveItemDefinition(KVModel itemModel, string itemId)
    {
        var itemType = KVTypeToken.Read(itemModel);
        if (!string.IsNullOrWhiteSpace(itemType))
        {
            return this.Definition.GetItemDefinition(itemType);
        }

        if (this.Definition.ItemDefinitionsByType.Count == 1)
        {
            var definition = this.Definition.ItemDefinitionsByType.Values.First();
            KVTypeToken.Write(itemModel, definition.TypeToken);
            return definition;
        }

        throw new InvalidOperationException($"Collection item '{itemId}' does not declare an item type token.");
    }

    private void WriteItemsKey()
    {
        this.Model.Overlay.Set(this.ItemsPath, new KVValue<string[]>(this.orderedItemIds.ToArray()));
    }

    private void EmitCollectionChange(string itemId, object? oldValue, object? newValue, KVChangeKind kind)
    {
        if (this.Parent is not KVNode parentNode) return;
        parentNode.EmitChange(KVPath.Combine(this.Model.DataPath, itemId), oldValue, newValue, kind);
    }
}
