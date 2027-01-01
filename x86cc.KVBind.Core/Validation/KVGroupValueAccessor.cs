using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core;

public sealed class KVGroupValueAccessor<TNode>
{
    private readonly KVNode node;

    private readonly string currentCanonicalPath;

    private readonly Func<LambdaExpression, string> resolveFieldKey;

    internal KVGroupValueAccessor(KVNode node, string currentCanonicalPath, Func<LambdaExpression, string> resolveFieldKey)
    {
        this.node = node;
        this.currentCanonicalPath = currentCanonicalPath;
        this.resolveFieldKey = resolveFieldKey;
    }

    public TValue? Get<TValue>(Expression<Func<TNode, TValue>> fieldSelector)
    {
        ArgumentNullException.ThrowIfNull(fieldSelector);
        var fieldKey = this.resolveFieldKey(fieldSelector);
        var storagePath = this.ResolveStoragePath(fieldKey);
        var raw = this.node.Model.Get<object?>(storagePath);
        if (raw is null)
        {
            return default;
        }

        if (raw is TValue typed)
        {
            return typed;
        }

        throw new InvalidOperationException($"Field '{this.ResolveCanonicalPath(fieldKey)}' contains value type '{raw.GetType().FullName}', which cannot be cast to '{typeof(TValue).FullName}'.");
    }

    public object? Get(string fieldKey)
    {
        if (string.IsNullOrWhiteSpace(fieldKey))
        {
            throw new ArgumentException("Field key is required.", nameof(fieldKey));
        }

        return this.GetRaw(fieldKey);
    }

    public bool HasValue<TValue>(Expression<Func<TNode, TValue>> fieldSelector)
    {
        ArgumentNullException.ThrowIfNull(fieldSelector);
        if (this.TryGetNestedNodeInitialized(this.resolveFieldKey(fieldSelector), out var initialized))
        {
            return initialized;
        }

        var value = this.Get(fieldSelector);
        return value switch
        {
            null => false,
            string text => !string.IsNullOrWhiteSpace(text),
            _ => true
        };
    }

    public IReadOnlyList<string> GetCollectionChildIds(string collectionPath)
    {
        if (string.IsNullOrWhiteSpace(collectionPath))
        {
            throw new ArgumentException("Collection path is required.", nameof(collectionPath));
        }

        var collectionKey = this.ResolveStoragePath(collectionPath);
        var collectionDef = this.node.Definition.FindCollection(collectionKey);
        if (collectionDef is null) return [];

        var collectionNode = collectionDef.GetCollection(this.node);
        return collectionNode?.GetActiveItemIds() ?? [];
    }

    // True when the key names a nested node slot of this node; 'initialized' then tells whether a subtype
    // is active in it.
    internal bool TryGetNestedNodeInitialized(string key, out bool initialized)
    {
        initialized = false;
        if (this.node.Definition.FindNestedNode(key) is null)
        {
            return false;
        }

        initialized = !string.IsNullOrWhiteSpace(KVTypeToken.Read(this.node.GetNestedNodeModel(key)));
        return true;
    }

    internal object? GetRaw(string fieldKey)
    {
        var storagePath = this.ResolveStoragePath(fieldKey);
        return this.node.Model.Get<object?>(storagePath);
    }

    internal string ResolveCanonicalPath(string fieldKey)
    {
        var normalizedFieldKey = KVPath.NormalizeRelative(fieldKey);

        if (string.IsNullOrWhiteSpace(this.currentCanonicalPath))
        {
            return normalizedFieldKey;
        }

        if (string.Equals(normalizedFieldKey, this.currentCanonicalPath, StringComparison.Ordinal)
            || KVPath.IsSameOrDescendant(normalizedFieldKey, this.currentCanonicalPath))
        {
            return normalizedFieldKey;
        }

        return KVPath.Combine(this.currentCanonicalPath, normalizedFieldKey);
    }

    private string ResolveStoragePath(string fieldKey)
    {
        return KVNode.ResolveStoragePathForCanonicalPath(this.ResolveCanonicalPath(fieldKey), this.currentCanonicalPath);
    }
}
