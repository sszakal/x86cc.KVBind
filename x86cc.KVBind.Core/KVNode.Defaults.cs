using System.Linq;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core;

public abstract partial class KVNode
{
    // Materializes declared defaults into the overlay for any element still unset, recursing as it goes so
    // interdependent defaults resolve (a default nested type pulls in its own field defaults; a seeded
    // collection item pulls in its field defaults). Fill-blanks-only: never overwrites a set value, so it is
    // safe — though only intended — for a newly born subgraph. Driven from KVRootNode.ApplyDefaults() (via
    // CreateNew) and whenever a collection item is created or a nested node is initialized (Create/ADD/INIT).
    internal void ApplyDefaultsRecursive()
    {
        this.EnsureBound();

        // When inheritance is active (a child bound with a parent), inherited root members are read-only and
        // owned by the parent — skip them so we never try to write a default into a read-only path. On a
        // parentless master (no inheritance) the same members are editable and default normally.
        var hasInheritance = this.Model.Overlay.HasInheritance;

        // A default is a write, so a change reaction may answer it by removing or replacing this very node (or by
        // clearing the draft). There is nothing left to fill in then.
        var definition = this.Definition;
        this.ApplyFieldDefaults(definition, hasInheritance);
        this.ApplyFieldGroupDefaults(definition, hasInheritance);

        foreach (var collDef in definition.Collections)
        {
            if (this.isDetached) return;
            if (hasInheritance && collDef.IsInherited) continue;
            this.ApplyCollectionDefaults(collDef);
        }

        foreach (var nestedDef in definition.NestedNodes)
        {
            if (this.isDetached) return;
            if (hasInheritance && nestedDef.IsInherited) continue;
            this.ApplyNestedNodeDefault(nestedDef);
        }
    }

    private void ApplyFieldDefaults(KVNodeDefinition definition, bool hasInheritance)
    {
        foreach (var field in definition.Fields)
        {
            if (this.isDetached) return;
            if (hasInheritance && field.IsInherited) continue;
            if (field.HasDefault && !this.IsFieldSet(field.SubSegmentPath))
                this.SetFieldForPatch(field.SubSegmentPath, field.DefaultValue);
        }
    }

    private void ApplyFieldGroupDefaults(KVNodeDefinition definition, bool hasInheritance)
    {
        foreach (var nodeDef in definition.Nodes)
        {
            if (this.isDetached) return;
            if (hasInheritance && nodeDef.IsInherited) continue;
            nodeDef.GetChildNode(this).ApplyDefaultsRecursive();
        }
    }

    private void ApplyCollectionDefaults(KVCollectionDefinition collDef)
    {
        var collection = collDef.GetCollection(this);

        // Seeding belongs to the collection's birth, i.e. while it is still empty: a collection that
        // already holds items (an existing aggregate, or one whose seeded items were later removed and
        // committed) is never re-seeded. Each seeded item gets its own defaults when it is created.
        if (collection.GetActiveItemIds().Count == 0)
        {
            collDef.DefaultSeed?.Invoke(collection);
            foreach (var seed in collDef.Seeds)
            {
                if (this.isDetached) return;
                var item = (KVCollectionItemNode)collection.Create(seed.ItemId, seed.ItemDefinition.TypeToken);
                if (!item.IsDetached) seed.Configure?.Invoke(item);
            }
        }

        if (this.isDetached) return;
        foreach (var itemId in collection.GetActiveItemIds().ToArray())
        {
            if (this.isDetached) return;
            if (collection.GetById(itemId) is { } item)
                item.ApplyDefaultsRecursive();
        }
    }

    private void ApplyNestedNodeDefault(KVNestedNodeDefinition nestedDef)
    {
        if (string.IsNullOrEmpty(nestedDef.DefaultTypeToken))
            return;

        var slotModel = this.GetNestedNodeModel(nestedDef.SubSegmentPath);
        if (!string.IsNullOrWhiteSpace(KVTypeToken.Read(slotModel)))
            return; // already initialized — leave it be

        var nested = this.InitNestedNodeToToken(nestedDef.SubSegmentPath, nestedDef.DefaultTypeToken);
        this.RecordNestedNodeBirth(nestedDef.SubSegmentPath, oldTypeToken: null);
        nested.ApplyDefaultsRecursive();
        if (nested.IsDetached) return;
        this.EmitNestedNodeChange(nestedDef.SubSegmentPath, oldTypeToken: null, nested);
    }

    private bool IsFieldSet(string fieldKey)
        => this.Model.TryGetValue(fieldKey, out var value) && value?.Value is not null;
}
