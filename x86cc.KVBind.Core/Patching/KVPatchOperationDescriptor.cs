using System;
using System.Linq.Expressions;
using System.Text.Json;

namespace x86cc.KVBind.Core;

// One patch operation: what it can be sent to, what it takes, and what it does.
internal sealed class KVPatchOperationDescriptor
{
    private const KVPatchTargetKind NodeTargetKinds = KVPatchTargetKind.Node | KVPatchTargetKind.CollectionItem | KVPatchTargetKind.NestedNode;

    // Payloads usually arrive from web clients: camelCase names, and numbers that may be sent as strings.
    private static readonly JsonSerializerOptions ArgumentJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly Action<KVPatchTarget, KVPatchOperation, KVPatchExecutionContext> invoke;

    private KVPatchOperationDescriptor(
        string operation,
        KVPatchTargetKind targetKind,
        Type argumentType,
        Action<KVPatchTarget, KVPatchOperation, KVPatchExecutionContext> invoke)
    {
        this.Operation = operation;
        this.TargetKind = targetKind;
        this.ArgumentType = argumentType;
        this.invoke = invoke;
    }

    public string Operation { get; }

    public KVPatchTargetKind TargetKind { get; }

    public Type ArgumentType { get; }

    internal static KVPatchOperationDescriptor BuiltIn(
        string operation,
        KVPatchTargetKind targetKind,
        Action<KVPatchTarget, KVPatchOperation, KVPatchExecutionContext> invoke)
    {
        return new KVPatchOperationDescriptor(operation, targetKind, typeof(KVPatchOperation), invoke);
    }

    internal static KVPatchOperationDescriptor CustomCollection<TParent, TArgument>(string operation, Expression<Func<TParent, Action<TArgument>>> methodSelector)
        where TParent : KVNode
    {
        KVPatchOperationRegistry.EnsureCustomOperation(operation);
        ArgumentNullException.ThrowIfNull(methodSelector);

        var method = KVMethodSelector.MethodOf(methodSelector, "Patch operation");
        if (method.ReturnType != typeof(void))
        {
            throw new InvalidOperationException($"Patch operation method '{method.Name}' must return void.");
        }

        var parameters = method.GetParameters();
        if (parameters.Length != 1 || parameters[0].ParameterType != typeof(TArgument))
        {
            throw new InvalidOperationException($"Patch operation method '{method.Name}' must accept exactly one '{typeof(TArgument).FullName}' argument.");
        }

        var selector = methodSelector.Compile();
        return new KVPatchOperationDescriptor(
            operation.ToUpperInvariant(),
            KVPatchTargetKind.Collection,
            typeof(TArgument),
            (target, patchOperation, context) =>
            {
                var collectionTarget = (KVCollectionPatchTarget)target;
                var argument = CoerceArgument(patchOperation.Value, typeof(TArgument), patchOperation.OperationCode, patchOperation.Path);
                selector((TParent)collectionTarget.Owner)((TArgument)argument!);
            });
    }

    // A custom operation declared on a node (KVBindBuilder.Operation): the patch targets the node itself.
    internal static KVPatchOperationDescriptor CustomNode<TNode, TArgument>(string operation, Expression<Func<TNode, Action<TArgument>>> methodSelector)
        where TNode : KVNode
    {
        KVPatchOperationRegistry.EnsureCustomOperation(operation);
        ArgumentNullException.ThrowIfNull(methodSelector);
        _ = KVMethodSelector.MethodOf(methodSelector, "Patch operation");

        var selector = methodSelector.Compile();
        return new KVPatchOperationDescriptor(
            operation.ToUpperInvariant(),
            NodeTargetKinds,
            typeof(TArgument),
            (target, patchOperation, context) =>
            {
                var argument = CoerceArgument(patchOperation.Value, typeof(TArgument), patchOperation.OperationCode, patchOperation.Path);
                selector((TNode)KVPatchOperationRegistry.TryGetTargetNode(target)!)((TArgument)argument!);
            });
    }

    internal static KVPatchOperationDescriptor CustomNode<TNode>(string operation, Expression<Func<TNode, Action>> methodSelector)
        where TNode : KVNode
    {
        KVPatchOperationRegistry.EnsureCustomOperation(operation);
        ArgumentNullException.ThrowIfNull(methodSelector);
        _ = KVMethodSelector.MethodOf(methodSelector, "Patch operation");

        var selector = methodSelector.Compile();
        return new KVPatchOperationDescriptor(
            operation.ToUpperInvariant(),
            NodeTargetKinds,
            typeof(void),
            (target, patchOperation, context) =>
            {
                if (patchOperation.Value is not null)
                {
                    throw new InvalidOperationException($"Patch operation '{patchOperation.OperationCode}' for '{patchOperation.Path}' does not accept a value.");
                }

                selector((TNode)KVPatchOperationRegistry.TryGetTargetNode(target)!)();
            });
    }

    internal static string GetMethodName(LambdaExpression methodSelector)
    {
        ArgumentNullException.ThrowIfNull(methodSelector);
        return KVMethodSelector.MethodOf(methodSelector, "Patch operation").Name;
    }

    internal void Invoke(KVPatchTarget target, KVPatchOperation operation, KVPatchExecutionContext context)
    {
        this.invoke(target, operation, context);
    }

    private static object? CoerceArgument(object? value, Type argumentType, string operation, string path)
    {
        if (value is null)
        {
            if (!argumentType.IsValueType || Nullable.GetUnderlyingType(argumentType) is not null)
            {
                return null;
            }

            throw new InvalidOperationException($"Patch operation '{operation}' for '{path}' requires a '{argumentType.FullName}' payload.");
        }

        if (argumentType.IsInstanceOfType(value))
        {
            return value;
        }

        try
        {
            return value is JsonElement jsonElement
                ? jsonElement.Deserialize(argumentType, ArgumentJsonOptions)
                : JsonSerializer.Deserialize(JsonSerializer.Serialize(value, ArgumentJsonOptions), argumentType, ArgumentJsonOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"Patch operation '{operation}' for '{path}' payload cannot be converted to '{argumentType.FullName}'.", exception);
        }
    }
}
