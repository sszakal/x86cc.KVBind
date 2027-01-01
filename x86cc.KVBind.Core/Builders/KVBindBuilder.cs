using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using x86cc.KVBind.Core.Definitions;
using x86cc.KVBind.Core.Migrations;

namespace x86cc.KVBind.Core;

public sealed class KVBindBuilder<TEntity>
    where TEntity : KVNode
{
    private readonly KVNodeDefinition definition;

    private bool isBuilt;

    public KVBindBuilder()
        : this(
            string.Empty,
            _ => throw new NotSupportedException("Root node definition cannot be resolved from a parent."))
    {
    }

    private KVBindBuilder(string subSegmentPath, Func<KVNode, KVNode> getNode)
    {
        this.definition = new KVNodeDefinition
        {
            SubSegmentPath = subSegmentPath,
            GetChildNode = getNode
        };
    }

    // Forward reference to the definition being built — use for self-referential or
    // mutually-recursive nested node declarations. Call Build() after all declarations
    // are complete; SelfReference exposes the same object without locking the builder.
    public KVNodeDefinition SelfReference => this.definition;

    public KVNodeDefinition Build()
    {
        if (this.isBuilt)
        {
            return this.definition;
        }

        this.isBuilt = true;
        return this.definition;
    }

    public void Field<TValue>(Expression<Func<TEntity, TValue>> selector)
    {
        this.Field(selector, configure: null);
    }

    public void Field<TValue>(Expression<Func<TEntity, TValue>> selector, Action<KVFieldOptionsBuilder<TValue>>? configure)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (typeof(KVNestedNode).IsAssignableFrom(typeof(TValue)))
        {
            throw new InvalidOperationException($"Nested node type '{typeof(TValue).FullName}' cannot be declared as a field. Use NestedNode(...).");
        }

        var propertyName = ResolveSelectorKey(selector);
        var options = new KVFieldOptionsBuilder<TValue>();
        configure?.Invoke(options);
        this.EnsureInheritedAllowed(options.IsInherited, propertyName);
        KVFieldTypes.EnsureAllowed(typeof(TValue), propertyName, options.AllowedValuesDefinition is not null, options.AllowsValueObject);
        options.EnsureDefaultIsValid(propertyName);

        // Inherited + default is valid: the default applies only when the aggregate is created WITHOUT a
        // parent (a master). With a parent (a child) the value is inherited and the default is skipped
        // (see KVNode.Defaults.ApplyDefaultsRecursive). After Detach() the field becomes the child's own.
        var validationRules = options.BuildValidationRules();

        this.definition.Fields.RemoveAll(field => string.Equals(field.SubSegmentPath, propertyName, StringComparison.Ordinal));
        var fieldDefinition = new KVFieldDefinition
        {
            SubSegmentPath = propertyName,
            IsRequired = options.IsRequired,
            Constraints = options.Constraints,
            ValueType = typeof(TValue),
            IsInherited = options.IsInherited,
            IsPatchReadOnly = options.IsPatchReadOnly,
            IsComputed = options.IsComputed,
            AllowsValueObject = options.AllowsValueObject,
            AllowedValues = options.AllowedValuesDefinition,
            HasDefault = options.HasDefault,
            DefaultValue = options.DefaultValue,

            // DSL DisplayName(...) wins; otherwise fall back to [KVBind(DisplayName = "...")] on the property.
            DisplayName = options.DisplayNameValue ?? ResolveDisplayName(selector)
        };
        fieldDefinition.ValidationRules.AddRange(validationRules);
        fieldDefinition.AddAnnotations(options.Annotations);

        this.definition.Fields.Add(fieldDefinition);
    }

    // Self-describing field group: the group type carries its own definition via IKVNodeDefinition, so no
    // inline lambda is needed. The interface constraint enforces this at compile time.
    public void FieldGroup<TGroup>(Expression<Func<TEntity, TGroup>> selector)
        where TGroup : KVFieldGroupNode, IKVNodeDefinition
    {
        this.AddStaticFieldGroup<TGroup>(selector, configure: null);
    }

    public void FieldGroup<TGroup>(Expression<Func<TEntity, TGroup>> selector, Action<KVFieldGroupOptionsBuilder> configure)
        where TGroup : KVFieldGroupNode, IKVNodeDefinition
    {
        ArgumentNullException.ThrowIfNull(configure);
        this.AddStaticFieldGroup<TGroup>(selector, configure);
    }

    public void FieldGroup<TGroup>(
        Expression<Func<TEntity, TGroup>> selector,
        Action<KVBindBuilder<TGroup>> define,
        Action<KVFieldGroupOptionsBuilder>? configure = null)
        where TGroup : KVFieldGroupNode
    {
        ArgumentNullException.ThrowIfNull(define);
        this.AddFieldGroup(selector, define, configure);
    }

    // Self-describing single-type collection: the item type carries its own definition via
    // IKVNodeDefinition, so no inline item declaration is needed (enforced at compile time).
    public void Collection<TModel>(Expression<Func<TEntity, KVCollectionNode<TModel>>> selector)
        where TModel : KVCollectionItemNode, IKVNodeDefinition, new()
    {
        ArgumentNullException.ThrowIfNull(selector);

        var propertyName = ResolveSelectorKey(selector);
        var getter = selector.Compile();

        this.definition.Collections.RemoveAll(collection => string.Equals(collection.SubSegmentPath, propertyName, StringComparison.Ordinal));

        var collectionDefinition = new KVCollectionDefinition
        {
            SubSegmentPath = propertyName,
            GetCollection = owner => getter((TEntity)owner),
            DisplayName = ResolveDisplayName(selector)
        };
        collectionDefinition.AddItemDefinition(typeof(TModel), typeof(TModel).Name, TModel.Definition);

        this.definition.Collections.Add(collectionDefinition);
    }

    public void Collection<TModel>(
        Expression<Func<TEntity, KVCollectionNode<TModel>>> selector,
        Action<KVCollectionOptionsBuilder<TEntity, TModel>> configure)
        where TModel : KVCollectionItemNode, new()
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(configure);
        if (typeof(KVRootNode).IsAssignableFrom(typeof(TModel)))
        {
            throw new InvalidOperationException($"Collection item base type '{typeof(TModel).FullName}' cannot inherit KVRootNode.");
        }

        var propertyName = ResolveSelectorKey(selector);
        var getter = selector.Compile();
        var options = new KVCollectionOptionsBuilder<TEntity, TModel>(ResolveSelectorKey);
        configure(options);
        options.BuildValidationRules();

        if (options.ItemDefinitions.Count == 0)
        {
            throw new InvalidOperationException($"Collection '{propertyName}' must declare at least one item type with Item<TItem>(...).");
        }

        this.definition.Collections.RemoveAll(collection => string.Equals(collection.SubSegmentPath, propertyName, StringComparison.Ordinal));

        var collectionDefinition = new KVCollectionDefinition
        {
            SubSegmentPath = propertyName,
            GetCollection = owner => getter((TEntity)owner),
            DisplayName = options.DisplayNameValue ?? ResolveDisplayName(selector)
        };

        foreach (var itemDefinition in options.ItemDefinitions)
        {
            collectionDefinition.AddItemDefinition(itemDefinition.ModelType, itemDefinition.TypeToken, itemDefinition.NodeDefinition);
        }

        this.EnsureInheritedAllowed(options.IsInherited, collectionDefinition.SubSegmentPath);
        collectionDefinition.IsInherited = options.IsInherited;
        collectionDefinition.IsPatchReadOnly = options.IsPatchReadOnly;
        collectionDefinition.NotEmpty = options.NotEmptyRule;
        collectionDefinition.MinCount = options.MinCountValue;
        collectionDefinition.MaxCount = options.MaxCountValue;
        collectionDefinition.AggregateRules.AddRange(options.AggregateRules);
        collectionDefinition.ValidationRules.AddRange(options.ValidationRules);
        foreach (var operation in options.PatchOperations)
        {
            collectionDefinition.AddPatchOperation(operation);
        }

        collectionDefinition.AddAnnotations(options.Annotations);
        collectionDefinition.DefaultSeed = options.DefaultSeedAction;
        collectionDefinition.Seeds = options.BuildSeeds(propertyName);
        options.ValidateAllowedOperations(propertyName);
        collectionDefinition.AllowedOperations = options.AllowedOperationsValue is null
            ? null
            : new HashSet<string>(options.AllowedOperationsValue, StringComparer.OrdinalIgnoreCase);
        this.definition.Collections.Add(collectionDefinition);
    }

    public void NestedNode<TBase>(
        Expression<Func<TEntity, TBase?>> selector,
        Action<KVNestedNodeOptionsBuilder<TBase>> configure)
        where TBase : KVNestedNode
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(configure);

        if (typeof(KVRootNode).IsAssignableFrom(typeof(TBase)))
        {
            throw new InvalidOperationException($"Nested node base type '{typeof(TBase).FullName}' cannot inherit KVRootNode.");
        }

        var propertyName = ResolveSelectorKey(selector);
        var options = new KVNestedNodeOptionsBuilder<TBase>();
        configure(options);

        if (options.TypeDefinitions.Count == 0)
        {
            throw new InvalidOperationException($"Nested node '{propertyName}' must declare at least one subtype with Bind<TSubtype>(...).");
        }

        this.definition.NestedNodes.RemoveAll(nestedNode => string.Equals(nestedNode.SubSegmentPath, propertyName, StringComparison.Ordinal));

        var nestedNodeDefinition = new KVNestedNodeDefinition
        {
            SubSegmentPath = propertyName,
            DisplayName = options.DisplayNameValue ?? ResolveDisplayName(selector)
        };

        foreach (var typeDefinition in options.TypeDefinitions)
        {
            nestedNodeDefinition.AddTypeDefinition(typeDefinition.ModelType, typeDefinition.TypeToken, typeDefinition.NodeDefinition);
        }

        this.EnsureInheritedAllowed(options.IsInherited, nestedNodeDefinition.SubSegmentPath);
        nestedNodeDefinition.AddAnnotations(options.Annotations);
        nestedNodeDefinition.IsInherited = options.IsInherited;
        nestedNodeDefinition.IsPatchReadOnly = options.IsPatchReadOnly;
        nestedNodeDefinition.DefaultTypeToken = options.ResolveDefaultTypeToken(propertyName);
        nestedNodeDefinition.IsRequired = options.IsRequired;
        this.definition.NestedNodes.Add(nestedNodeDefinition);
    }

    /// <summary>
    /// Registers a schema migration for persisted data. Migrations run in the order they are registered, and stored
    /// data remembers only the id of the last one it had, so <b>always add new migrations at the end</b>: one inserted
    /// before a migration that already ran is never applied to the data that had it. Each migration translates into
    /// one migration commit (see <see cref="KVMigrator"/>). Only valid on the root definition.
    /// </summary>
    /// <param name="id">A permanent, unique name in any convention, for example <c>2026-12-27-rename-applicant</c>.</param>
    /// <param name="configure">The migration's steps, and its description.</param>
    public void Migration(string id, Action<KVMigrationBuilder> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(configure);
        if (!string.IsNullOrEmpty(this.definition.SubSegmentPath))
        {
            throw new InvalidOperationException("Migrations can only be declared on the root definition.");
        }

        if (this.definition.Migrations.Exists(migration => string.Equals(migration.Id, id, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"A migration with the id '{id}' is already registered.");
        }

        this.definition.Migrations.Add(KVMigration.Define(id, configure));
    }

    public void Validation(Action<KVGroupRuleBuilder<TEntity>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        this.EnsureValidationScope();
        var builder = new KVGroupRuleBuilder<TEntity>(ResolveSelectorKey);
        configure(builder);
        this.RegisterValidationRules(builder.BuildGlobalRules());
    }

    public void Validation(Action<KVGroupValidationProfileBuilder<TEntity>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        this.EnsureValidationScope();
        var builder = new KVGroupValidationProfileBuilder<TEntity>(ResolveSelectorKey);
        configure(builder);
        this.RegisterValidationRules(builder.Build());
    }

    /// <summary>
    /// Maps a custom patch operation to a method of this node, so a patch can invoke domain behavior instead
    /// of writing values: <c>builder.Operation("SUBMIT", x =&gt; x.Submit)</c> lets a client send
    /// <c>SUBMIT /</c>. The patch path addresses the node the operation is declared on — the root (<c>/</c>),
    /// a field group, a collection item or an initialized nested node. The name defaults to the method name
    /// (upper case) and cannot be a built-in operation. A custom operation is application code, so it may
    /// be sent to — and may change — <c>PatchReadOnly()</c> members.
    /// </summary>
    public void Operation(Expression<Func<TEntity, Action>> methodSelector)
    {
        this.Operation(KVPatchOperationDescriptor.GetMethodName(methodSelector).ToUpperInvariant(), methodSelector);
    }

    public void Operation(string operation, Expression<Func<TEntity, Action>> methodSelector)
    {
        this.definition.AddPatchOperation(KVPatchOperationDescriptor.CustomNode(operation, methodSelector));
    }

    // As above, for a method taking one argument: the patch value is converted to TArgument.
    public void Operation<TArgument>(Expression<Func<TEntity, Action<TArgument>>> methodSelector)
    {
        this.Operation(KVPatchOperationDescriptor.GetMethodName(methodSelector).ToUpperInvariant(), methodSelector);
    }

    public void Operation<TArgument>(string operation, Expression<Func<TEntity, Action<TArgument>>> methodSelector)
    {
        this.definition.AddPatchOperation(KVPatchOperationDescriptor.CustomNode(operation, methodSelector));
    }

    public void OnChange(
        Func<KVChangePathBuilder<TEntity>, KVChangePath> path,
        Expression<Func<TEntity, Action<KVChangeContext<TEntity>>>> action)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(action);

        var builder = new KVChangePathBuilder<TEntity>(ResolveSelectorKey);
        var changePath = path(builder);
        this.definition.ChangeReactions.Add(KVChangeReactionDescriptor.Create(changePath, action, isComputed: false));
    }

    /// <summary>
    /// A change reaction that recalculates computed fields (<c>Computed()</c> on the field) from other values.
    /// It runs whenever an <see cref="OnChange"/> reaction on the same path would, and it may only write
    /// computed fields: it cannot write other fields, raise domain events, or add, remove, move, reset or
    /// discard anything (each throws). Because it only recalculates, it is safe to run again: after a rebase,
    /// <see cref="KVRootNode.Recompute(Model.KVRebaseResult)"/> runs the computed reactions whose watched values the
    /// incoming commits changed, and no <see cref="OnChange"/> reaction (their effects are already in those commits
    /// and in the draft).
    /// </summary>
    public void Computed(
        Func<KVChangePathBuilder<TEntity>, KVChangePath> path,
        Expression<Func<TEntity, Action<KVChangeContext<TEntity>>>> action)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(action);

        var builder = new KVChangePathBuilder<TEntity>(ResolveSelectorKey);
        var changePath = path(builder);
        this.definition.ChangeReactions.Add(KVChangeReactionDescriptor.Create(changePath, action, isComputed: true));
    }

    private static KVNodeDefinition RehomeFieldGroup(KVNodeDefinition source, string subSegmentPath, Func<KVNode, KVNode> getChildNode)
    {
        var rehomed = new KVNodeDefinition
        {
            SubSegmentPath = subSegmentPath,
            GetChildNode = getChildNode
        };

        // Child definitions are immutable at bind time, so they can be shared by reference.
        rehomed.Fields.AddRange(source.Fields);
        rehomed.Nodes.AddRange(source.Nodes);
        rehomed.Collections.AddRange(source.Collections);
        rehomed.NestedNodes.AddRange(source.NestedNodes);
        rehomed.ValidationRegistrations.AddRange(source.ValidationRegistrations);
        rehomed.ChangeReactions.AddRange(source.ChangeReactions);
        foreach (var operation in source.PatchOperations.Values)
            rehomed.AddPatchOperation(operation);
        rehomed.AddAnnotations(source.Annotations);

        return rehomed;
    }

    private static string ResolveSelectorKey(LambdaExpression selector)
    {
        var body = selector.Body;
        if (body is UnaryExpression unaryExpression
            && (unaryExpression.NodeType == ExpressionType.Convert || unaryExpression.NodeType == ExpressionType.ConvertChecked))
        {
            body = unaryExpression.Operand;
        }

        if (body is not MemberExpression memberExpression)
        {
            throw new ArgumentException("Selector must target a property.", nameof(selector));
        }

        // Prefer the canonical key declared in [KVBind("key")] over the C# property name.
        // This is the same key the source generator uses for GetField/SetField calls.
        var kvBind = memberExpression.Member.GetCustomAttribute<KVBindAttribute>();
        return kvBind?.CanonicalKey ?? memberExpression.Member.Name;
    }

    // Reads an optional [KVBind(DisplayName = "...")] from the selected property. Null when absent.
    private static string? ResolveDisplayName(LambdaExpression selector)
    {
        var body = selector.Body;
        if (body is UnaryExpression unaryExpression
            && (unaryExpression.NodeType == ExpressionType.Convert || unaryExpression.NodeType == ExpressionType.ConvertChecked))
        {
            body = unaryExpression.Operand;
        }

        return body is MemberExpression memberExpression
            ? memberExpression.Member.GetCustomAttribute<KVBindAttribute>()?.DisplayName
            : null;
    }

    private void AddStaticFieldGroup<TGroup>(
        Expression<Func<TEntity, TGroup>> selector,
        Action<KVFieldGroupOptionsBuilder>? configure)
        where TGroup : KVFieldGroupNode, IKVNodeDefinition
    {
        ArgumentNullException.ThrowIfNull(selector);

        var propertyName = ResolveSelectorKey(selector);
        var getter = selector.Compile();
        var options = new KVFieldGroupOptionsBuilder();
        configure?.Invoke(options);

        this.definition.Nodes.RemoveAll(node => string.Equals(node.SubSegmentPath, propertyName, StringComparison.Ordinal));

        // The type's static Definition describes only its internal structure (SubSegmentPath = "" and a
        // throwing GetChildNode), so re-home it under this property with the parent's getter.
        var nodeDefinition = RehomeFieldGroup(TGroup.Definition, propertyName, owner => getter((TEntity)owner));

        nodeDefinition.AddAnnotations(options.Annotations);
        this.EnsureInheritedAllowed(options.IsInherited, nodeDefinition.SubSegmentPath);
        nodeDefinition.IsResettable = options.IsResettable;
        nodeDefinition.IsInherited = options.IsInherited;
        nodeDefinition.IsPatchReadOnly = options.IsPatchReadOnly;
        nodeDefinition.DisplayName = options.DisplayNameValue ?? ResolveDisplayName(selector);
        this.definition.Nodes.Add(nodeDefinition);
    }

    private void AddFieldGroup<TGroup>(
        Expression<Func<TEntity, TGroup>> selector,
        Action<KVBindBuilder<TGroup>>? define,
        Action<KVFieldGroupOptionsBuilder>? configure)
        where TGroup : KVFieldGroupNode
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (typeof(KVRootNode).IsAssignableFrom(typeof(TGroup)))
        {
            throw new InvalidOperationException($"Field group type '{typeof(TGroup).FullName}' cannot inherit KVRootNode.");
        }

        if (typeof(KVNestedNode).IsAssignableFrom(typeof(TGroup)))
        {
            throw new InvalidOperationException($"Nested node type '{typeof(TGroup).FullName}' cannot be declared as a field group. Use NestedNode(...).");
        }

        var propertyName = ResolveSelectorKey(selector);
        var getter = selector.Compile();
        var options = new KVFieldGroupOptionsBuilder();
        configure?.Invoke(options);

        this.definition.Nodes.RemoveAll(node => string.Equals(node.SubSegmentPath, propertyName, StringComparison.Ordinal));
        var childBuilder = new KVBindBuilder<TGroup>(
            propertyName,
            owner => getter((TEntity)owner));
        define?.Invoke(childBuilder);
        var nodeDefinition = childBuilder.Build();

        nodeDefinition.AddAnnotations(options.Annotations);
        this.EnsureInheritedAllowed(options.IsInherited, nodeDefinition.SubSegmentPath);
        nodeDefinition.IsResettable = options.IsResettable;
        nodeDefinition.IsInherited = options.IsInherited;
        nodeDefinition.IsPatchReadOnly = options.IsPatchReadOnly;
        nodeDefinition.DisplayName = options.DisplayNameValue ?? ResolveDisplayName(selector);
        this.definition.Nodes.Add(nodeDefinition);
    }

    // Inherited members are a root concept: a child inherits root members from its parent's snapshot.
    private void EnsureInheritedAllowed(bool isInherited, string member)
    {
        if (isInherited && !string.IsNullOrEmpty(this.definition.SubSegmentPath))
        {
            throw new InvalidOperationException($"Inherited members can only be declared on the root definition ('{member}').");
        }
    }

    private void RegisterValidationRules(IReadOnlyList<KVCompiledValidationRule> rules)
    {
        if (rules.Count == 0)
        {
            return;
        }

        // Group rules evaluate against the whole node, so they are registered once for the definition
        // (empty scope). One registration per member would run every rule once per member.
        this.definition.ValidationRegistrations.Add(new KVValidationRegistration(string.Empty, false, rules));
    }

    private void EnsureValidationScope()
    {
        if (this.definition.Fields.Count == 0
            && this.definition.Nodes.Count == 0
            && this.definition.Collections.Count == 0
            && this.definition.NestedNodes.Count == 0)
        {
            throw new InvalidOperationException("Validation requires at least one field or collection declared in the same definition.");
        }
    }
}
