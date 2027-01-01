using System;
using System.Collections.Generic;
using System.Text.Json;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core;

// The built-in patch operations, and how an operation finds the one that applies to its target.
internal static class KVPatchOperationRegistry
{
    private static readonly IReadOnlyDictionary<string, KVPatchOperationDescriptor> BuiltInOperations =
        new Dictionary<string, KVPatchOperationDescriptor>(StringComparer.OrdinalIgnoreCase)
        {
            [KVPatchOperations.Set] = KVPatchOperationDescriptor.BuiltIn(KVPatchOperations.Set, KVPatchTargetKind.Field, ApplySet),
            [KVPatchOperations.Unset] = KVPatchOperationDescriptor.BuiltIn(KVPatchOperations.Unset, KVPatchTargetKind.Field, ApplyUnset),
            [KVPatchOperations.Add] = KVPatchOperationDescriptor.BuiltIn(KVPatchOperations.Add, KVPatchTargetKind.Collection, ApplyAdd),
            [KVPatchOperations.Remove] = KVPatchOperationDescriptor.BuiltIn(KVPatchOperations.Remove, KVPatchTargetKind.CollectionItem, ApplyRemove),
            [KVPatchOperations.Move] = KVPatchOperationDescriptor.BuiltIn(KVPatchOperations.Move, KVPatchTargetKind.CollectionItem, ApplyMove),
            [KVPatchOperations.Init] = KVPatchOperationDescriptor.BuiltIn(KVPatchOperations.Init, KVPatchTargetKind.NestedNode, ApplyInit),
            [KVPatchOperations.Drop] = KVPatchOperationDescriptor.BuiltIn(KVPatchOperations.Drop, KVPatchTargetKind.NestedNode, ApplyDrop),
            [KVPatchOperations.Discard] = KVPatchOperationDescriptor.BuiltIn(KVPatchOperations.Discard, KVPatchTargetKind.Path, ApplyDiscard),
            [KVPatchOperations.Reset] = KVPatchOperationDescriptor.BuiltIn(
                KVPatchOperations.Reset,
                KVPatchTargetKind.CollectionItem | KVPatchTargetKind.NestedNode | KVPatchTargetKind.Node,
                ApplyReset)
        };

    internal static void EnsureCustomOperation(string operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        if (KVPatchOperations.IsBuiltIn(operation))
        {
            throw new InvalidOperationException($"Patch operation '{operation}' is built in and cannot be overridden.");
        }
    }

    internal static void Apply(KVPatchTarget target, KVPatchOperation operation, KVPatchExecutionContext context)
    {
        var descriptor = Resolve(target, operation);
        var targetKind = GetTargetKind(target);
        if ((descriptor.TargetKind & targetKind) == KVPatchTargetKind.None)
        {
            throw Unsupported(target, operation);
        }

        EnsureCollectionOperationAllowed(target, operation, context);
        descriptor.Invoke(target, operation, context);
    }

    // The node a node-level custom operation runs on: the root or a field group, a collection item, or
    // the active subtype of a nested node slot (null when the slot is not initialized).
    internal static KVNode? TryGetTargetNode(KVPatchTarget target)
    {
        return target switch
        {
            KVNodePatchTarget nodeTarget => nodeTarget.Node,
            KVCollectionItemPatchTarget itemTarget => itemTarget.Item,
            KVNestedNodePatchTarget nestedTarget => nestedTarget.Owner.GetActiveNestedNode(nestedTarget.Definition),
            _ => null
        };
    }

    private static void EnsureCollectionOperationAllowed(KVPatchTarget target, KVPatchOperation operation, KVPatchExecutionContext context)
    {
        var collectionDefinition = target switch
        {
            KVCollectionPatchTarget collectionTarget => collectionTarget.Definition,

            // AllowOperations governs structural operations; a custom operation sent to an item is the
            // item's own behavior and is not subject to it.
            KVCollectionItemPatchTarget itemTarget when KVPatchOperations.IsBuiltIn(operation.OperationCode) => itemTarget.Definition,
            _ => null
        };

        if (collectionDefinition is not null)
        {
            if (!collectionDefinition.IsOperationAllowed(operation.OperationCode))
                throw KVPatchRuntime.Disallowed(operation.OperationCode, collectionDefinition, operation);
            return;
        }

        if (target is KVPathPatchTarget)
        {
            KVDiscardGuard.EnsureAllowed(context.Root, target.CanonicalPath, operation);
        }
    }

    private static KVPatchOperationDescriptor Resolve(KVPatchTarget target, KVPatchOperation operation)
    {
        if (BuiltInOperations.TryGetValue(operation.OperationCode, out var builtInOperation))
        {
            return builtInOperation;
        }

        if (target is KVCollectionPatchTarget collectionTarget
            && collectionTarget.Definition.PatchOperations.TryGetValue(operation.OperationCode, out var customOperation))
        {
            return customOperation;
        }

        if (TryGetTargetNode(target) is { } node
            && node.Definition.PatchOperations.TryGetValue(operation.OperationCode, out var nodeOperation))
        {
            return nodeOperation;
        }

        throw Unsupported(target, operation);
    }

    private static KVPatchTargetKind GetTargetKind(KVPatchTarget target)
    {
        return target switch
        {
            KVPathPatchTarget => KVPatchTargetKind.Path,
            KVFieldPatchTarget => KVPatchTargetKind.Field,
            KVCollectionPatchTarget => KVPatchTargetKind.Collection,
            KVCollectionItemPatchTarget => KVPatchTargetKind.CollectionItem,
            KVNestedNodePatchTarget => KVPatchTargetKind.NestedNode,
            KVNodePatchTarget => KVPatchTargetKind.Node,
            _ => throw new InvalidOperationException($"Unknown patch target type '{target.GetType().FullName}'.")
        };
    }

    private static InvalidOperationException Unsupported(KVPatchTarget target, KVPatchOperation operation)
    {
        return new InvalidOperationException($"Patch operation '{operation.OperationCode}' is not valid for path '{operation.Path}' resolved to '{target.CanonicalPath}'.");
    }

    private static void ApplySet(KVPatchTarget target, KVPatchOperation operation, KVPatchExecutionContext context)
    {
        var fieldTarget = (KVFieldPatchTarget)target;
        fieldTarget.Node.SetFieldForPatch(fieldTarget.FieldKey, ReadSetValue(fieldTarget, operation.Value));
    }

    // The value a SET stores: null (also a JSON null) clears; a field with allowed values has its definition
    // decide what the value stands for; any other field converts it to its declared type.
    private static object? ReadSetValue(KVFieldPatchTarget field, object? value)
    {
        if (value is null or JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
        {
            return null;
        }

        return field.Definition.AllowedValues switch
        {
            null => KVPatchValueConverter.ConvertToFieldType(value, field.Definition.ValueType, field.CanonicalPath),
            { IsElementWise: true } allowedValues => ResolveAllowedElements(allowedValues, value, field.CanonicalPath),
            var allowedValues => ResolveAllowedValue(allowedValues, value, field.CanonicalPath),
        };
    }

    // A sequence field whose elements must be allowed values: a JSON array arrives as its text and is matched
    // element by element; text that is no known sequence is kept so validation can report allowed_values.
    private static object? ResolveAllowedElements(KVAllowedValuesDefinition allowedValues, object value, string path)
    {
        if (value is JsonElement json)
        {
            value = ToAllowedValueToken(json)!;
        }

        if (value is not string token)
        {
            return allowedValues.IsAllowed(value) ? value : throw NotAllowed(path);
        }

        try
        {
            return allowedValues.DenormalizeFromStorage(token);
        }
        catch (InvalidOperationException)
        {
            return token;
        }
    }

    // A single-value field with allowed values: a client sends a typed value or a token, in JSON both as text
    // or numbers, so the definition decides which allowed value it stands for. An unknown value is kept for
    // validation only when tokens are text (it reads back as text); otherwise it is rejected.
    private static object ResolveAllowedValue(KVAllowedValuesDefinition allowedValues, object value, string path)
    {
        if (value is JsonElement json)
        {
            value = json.ValueKind is JsonValueKind.Array or JsonValueKind.Object
                ? throw new InvalidOperationException($"Field '{path}' takes a single value, not a JSON {json.ValueKind.ToString().ToLowerInvariant()}.")
                : ToAllowedValueToken(json)!;
        }

        if (allowedValues.TryResolve(value, out var resolved))
        {
            return resolved!;
        }

        return value is string && allowedValues.KeepsUnknownTokens ? value : throw NotAllowed(path);
    }

    private static InvalidOperationException NotAllowed(string path) =>
        new($"Value for field '{path}' is not part of configured allowed values.");

    private static object? ToAllowedValueToken(JsonElement json) => json.ValueKind switch
    {
        JsonValueKind.String => json.GetString(),
        JsonValueKind.Number => KVValues.ReadJsonNumber(json),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => json.GetRawText()
    };

    private static void ApplyUnset(KVPatchTarget target, KVPatchOperation operation, KVPatchExecutionContext context)
    {
        var fieldTarget = (KVFieldPatchTarget)target;
        fieldTarget.Node.RemoveFieldForPatch(fieldTarget.FieldKey);
    }

    private static void ApplyAdd(KVPatchTarget target, KVPatchOperation operation, KVPatchExecutionContext context)
    {
        var collectionTarget = (KVCollectionPatchTarget)target;
        var payload = operation.Value as KVAddPatchPayload
                      ?? throw new InvalidOperationException($"ADD patch for '{operation.Path}' requires a KVAddPatchPayload value.");
        collectionTarget.Collection.Create(payload.ItemId, payload.TypeToken);
    }

    private static void ApplyRemove(KVPatchTarget target, KVPatchOperation operation, KVPatchExecutionContext context)
    {
        var itemTarget = (KVCollectionItemPatchTarget)target;
        itemTarget.Collection.RemoveById(itemTarget.ItemId);
    }

    private static void ApplyMove(KVPatchTarget target, KVPatchOperation operation, KVPatchExecutionContext context)
    {
        var itemTarget = (KVCollectionItemPatchTarget)target;
        var payload = operation.Value switch
        {
            int toIndex => new KVMovePatchPayload(toIndex),
            KVMovePatchPayload movePayload => movePayload,
            _ => null
        };
        if (payload is null)
        {
            throw new InvalidOperationException($"MOVE patch for '{operation.Path}' requires an integer target index or KVMovePatchPayload value.");
        }

        if (!itemTarget.Collection.MoveById(itemTarget.ItemId, payload.ToIndex))
        {
            throw new InvalidOperationException($"Collection path '{operation.Path}' does not contain child '{itemTarget.ItemId}'.");
        }
    }

    private static void ApplyInit(KVPatchTarget target, KVPatchOperation operation, KVPatchExecutionContext context)
    {
        var nestedTarget = (KVNestedNodePatchTarget)target;
        if (operation.Value is not string typeToken || string.IsNullOrWhiteSpace(typeToken))
        {
            throw new InvalidOperationException($"INIT patch for '{operation.Path}' requires a nested node type token value.");
        }

        nestedTarget.Owner.FillNestedNode(nestedTarget.Definition, nestedTarget.Definition.GetTypeDefinition(typeToken));
    }

    private static void ApplyDrop(KVPatchTarget target, KVPatchOperation operation, KVPatchExecutionContext context)
    {
        var nestedTarget = (KVNestedNodePatchTarget)target;
        nestedTarget.Owner.DropNestedNode(nestedTarget.Definition);
    }

    private static void ApplyReset(KVPatchTarget target, KVPatchOperation operation, KVPatchExecutionContext context)
    {
        // A reset rewrites every value under the node, so it may not contain PatchReadOnly() members.
        void EnsureNoPatchReadOnly(KVNode node)
        {
            if (KVPatchRuntime.ContainsPatchReadOnly(node.Definition))
                throw new InvalidOperationException($"Patch operation '{operation.OperationCode}' for '{operation.Path}' is not allowed: '{target.CanonicalPath}' contains patch read-only members.");
        }

        switch (target)
        {
            case KVCollectionItemPatchTarget itemTarget:
                EnsureNoPatchReadOnly(itemTarget.Item);
                itemTarget.Item.Reset();
                break;
            case KVNestedNodePatchTarget nestedTarget:
                var nested = nestedTarget.Owner.GetActiveNestedNode(nestedTarget.Definition)
                             ?? throw new InvalidOperationException($"Nested node '{nestedTarget.CanonicalPath}' is not initialized and cannot be reset.");
                EnsureNoPatchReadOnly(nested);
                nested.Reset();
                break;
            case KVNodePatchTarget nodeTarget:
                if (nodeTarget.Definition.IsResettable != true)
                {
                    throw new InvalidOperationException($"Field group '{nodeTarget.CanonicalPath}' is not resettable; declare it with Resettable().");
                }

                EnsureNoPatchReadOnly(nodeTarget.Node);
                nodeTarget.Node.Reset();
                break;
        }
    }

    private static void ApplyDiscard(KVPatchTarget target, KVPatchOperation operation, KVPatchExecutionContext context)
    {
        if (string.IsNullOrWhiteSpace(target.CanonicalPath))
        {
            context.Root.Clear();
            return;
        }

        context.Root.Discard(target.CanonicalPath);
    }
}
