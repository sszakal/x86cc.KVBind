using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace x86cc.KVBind.Core.Serialization;

public static class KVJsonExtensions
{
    private const string StateProperty = "$state";

    /// <summary>
    /// Lets <typeparamref name="TState"/> be serialized as part of a document. Its <c>[KVBind]</c> properties are left
    /// out, as with <c>[JsonIgnore]</c>: their values are in the stored state (<c>$state</c>). Its other properties may
    /// not have a setter; they are written as copies to search by, and calculated again from the state when it is read.
    /// Reading binds the state, unless it waits for something (see <see cref="KVStateExtensions.GetStatus"/>).
    /// </summary>
    /// <param name="options">The options to extend.</param>
    /// <param name="definition">The state's definition.</param>
    /// <param name="draftsIncludeBase">
    /// Whether a draft is stored with the snapshot it is based on. Then it can be read by itself. With <c>false</c> it is
    /// stored with the id of that snapshot's commit only, so that drafts share one snapshot, which the application keeps
    /// (see <see cref="KVStateExtensions.TryAttachBase"/>): better for large aggregates, as every save of a draft writes
    /// all it holds. Drafts stored either way can be read.
    /// </param>
    /// <exception cref="InvalidOperationException">A node of the state has a settable property that would not be saved.</exception>
    public static JsonSerializerOptions AddKVState<TState>(this JsonSerializerOptions options, KVNodeDefinition definition, bool draftsIncludeBase = true)
        where TState : KVRootNode, new()
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(definition);
        RejectUnsavedProperties(typeof(TState), definition);

        options.TypeInfoResolver = (options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(info =>
        {
            if (info.Type == typeof(TState) && info.Kind == JsonTypeInfoKind.Object) Customize(info, definition, draftsIncludeBase);
        });
        return options;
    }

    private static void Customize(JsonTypeInfo info, KVNodeDefinition definition, bool draftsIncludeBase)
    {
        for (var i = info.Properties.Count - 1; i >= 0; i--)
        {
            if (info.Properties[i].AttributeProvider is not PropertyInfo property || !IsCopy(property)) info.Properties.RemoveAt(i);
            else SkipWhileRebasing(info.Properties[i]);
        }

        // First, so that a state that cannot be saved says so before its copies are calculated.
        var state = info.CreateJsonPropertyInfo(typeof(KVStoredState), StateProperty);
        state.Get = root => KVStateBinder.Store((KVRootNode)root, draftsIncludeBase);
        state.Set = (root, stored) => KVStateBinder.Load((KVRootNode)root, (KVStoredState)stored!, definition);
        info.Properties.Insert(0, state);
    }

    // While a rebase is in progress the draft's data is no consistent view to calculate from.
    private static void SkipWhileRebasing(JsonPropertyInfo copy)
    {
        var get = copy.Get;
        if (get is null) return;

        var shouldSerialize = copy.ShouldSerialize;
        var skipped = copy.PropertyType.IsValueType ? Activator.CreateInstance(copy.PropertyType) : null;
        copy.Get = root => KVStateBinder.IsRebasing((KVRootNode)root) ? skipped : get(root);
        copy.ShouldSerialize = (root, value) => !KVStateBinder.IsRebasing((KVRootNode)root) && shouldSerialize?.Invoke(root, value) != false;
    }

    // A property of the application's own that reads plain data: not KVBind's, not a field, not a view of a node.
    private static bool IsCopy(PropertyInfo property) =>
        IsOwn(property) && !property.IsDefined(typeof(KVBindAttribute)) && !typeof(KVNodeBase).IsAssignableFrom(property.PropertyType);

    private static bool IsOwn(PropertyInfo property) =>
        property.DeclaringType!.Assembly != typeof(KVNode).Assembly
        && property.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always };

    // A value set on such a property would be lost without a word when the document is read again.
    private static void RejectUnsavedProperties(Type state, KVNodeDefinition definition)
    {
        var seen = new HashSet<Type>();
        var unsaved = new List<string>();
        Visit(state);
        foreach (var type in NodeTypes(definition, [])) Visit(type);
        if (unsaved.Count == 0) return;

        throw new InvalidOperationException(
            $"The state '{state.Name}' has settable properties without [KVBind], which would not be saved: {string.Join(", ", unsaved)}. " +
            "Mark them [KVBind], move them to the document that holds the state, or mark them [JsonIgnore] if they need not be saved.");

        void Visit(Type type)
        {
            if (!seen.Add(type)) return;
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(IsOwn))
            {
                if (property.IsDefined(typeof(KVBindAttribute)))
                {
                    if (typeof(KVFieldGroupNode).IsAssignableFrom(property.PropertyType)) Visit(property.PropertyType);
                }
                else if (property.SetMethod is { IsPublic: true })
                {
                    unsaved.Add($"{type.Name}.{property.Name}");
                }
            }
        }
    }

    // The types of all items and nested nodes; a definition may contain itself.
    private static HashSet<Type> NodeTypes(KVNodeDefinition definition, HashSet<KVNodeDefinition> visited)
    {
        var types = new HashSet<Type>();
        if (!visited.Add(definition)) return types;

        foreach (var group in definition.Nodes) types.UnionWith(NodeTypes(group, visited));
        foreach (var item in definition.Collections.SelectMany(collection => collection.ItemDefinitionsByType.Values))
        {
            types.Add(item.ModelType);
            types.UnionWith(NodeTypes(item.NodeDefinition, visited));
        }

        foreach (var type in definition.NestedNodes.SelectMany(nested => nested.TypeDefinitionsByToken.Values))
        {
            types.Add(type.ModelType);
            types.UnionWith(NodeTypes(type.NodeDefinition, visited));
        }

        return types;
    }
}
