using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;

namespace x86cc.KVBind.Core;

public sealed class KVCollectionRuleBuilder<TModel>
    where TModel : KVCollectionItemNode, new()
{
    private readonly List<KVCollectionAggregateRule> aggregateRules = [];

    private bool notEmpty;

    private int? minCount;

    private int? maxCount;

    internal bool NotEmptyRule => this.notEmpty;

    internal int? MinCountValue => this.minCount;

    internal int? MaxCountValue => this.maxCount;

    internal IReadOnlyList<KVCollectionAggregateRule> AggregateRules => this.aggregateRules;

    public KVCollectionRuleBuilder<TModel> NotEmpty()
    {
        this.notEmpty = true;
        if (!this.minCount.HasValue || this.minCount.Value < 1)
        {
            this.minCount = 1;
        }

        return this;
    }

    public KVCollectionRuleBuilder<TModel> MinCount(int minCount)
    {
        if (minCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minCount), "MinCount cannot be negative.");
        }

        this.minCount = minCount;
        return this;
    }

    public KVCollectionRuleBuilder<TModel> MaxCount(int maxCount)
    {
        if (maxCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCount), "MaxCount cannot be negative.");
        }

        this.maxCount = maxCount;
        return this;
    }

    public KVCollectionAggregateRuleBuilder<TModel> AggregateSum(string fieldKey)
    {
        if (string.IsNullOrWhiteSpace(fieldKey))
        {
            throw new ArgumentException("Aggregate field key is required.", nameof(fieldKey));
        }

        return new KVCollectionAggregateRuleBuilder<TModel>(this, fieldKey);
    }

    public KVCollectionAggregateRuleBuilder<TModel> AggregateSum<TItem, TValue>(Expression<Func<TItem, TValue>> selector)
        where TItem : KVCollectionItemNode
    {
        ArgumentNullException.ThrowIfNull(selector);
        var body = selector.Body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary
            ? unary.Operand
            : selector.Body;
        if (body is not MemberExpression memberExpression || memberExpression.Member is not PropertyInfo property)
        {
            throw new ArgumentException("Aggregate selector must target a property.", nameof(selector));
        }

        // The stored key is the [KVBind] canonical key, which may differ from the C# property name.
        var fieldKey = property.GetCustomAttribute<KVBindAttribute>()?.CanonicalKey ?? property.Name;
        return new KVCollectionAggregateRuleBuilder<TModel>(this, fieldKey);
    }

    internal IReadOnlyList<KVCompiledValidationRule> BuildGlobalRules()
    {
        if (!this.notEmpty && !this.minCount.HasValue && !this.maxCount.HasValue && this.aggregateRules.Count == 0)
        {
            return [];
        }

        return
        [
            new KVCompiledValidationRule(
                _ => true,
                (node, path, currentCanonicalPath, errors) => this.Evaluate(path, node, currentCanonicalPath, errors))
        ];
    }

    internal void Evaluate(string path, KVNode node, string currentCanonicalPath, List<KVValidationError> errors)
    {
        var collectionKey = KVNode.ResolveStoragePathForCanonicalPath(path, currentCanonicalPath);
        var collectionDef = node.Definition.FindCollection(collectionKey);
        var collectionNode = collectionDef?.GetCollection(node);
        var children = collectionNode?.GetActiveItemIds() ?? [];
        var count = children.Count;

        KVValidationRuntime.AddCountErrors(path, count, this.notEmpty, this.minCount, this.maxCount, errors);

        foreach (var aggregateRule in this.aggregateRules)
        {
            KVValidationRuntime.ValidateAggregateRule(errors, path, collectionNode, children, aggregateRule);
        }
    }

    internal KVCollectionRuleBuilder<TModel> AddAggregateRule(KVCollectionAggregateRule rule)
    {
        this.aggregateRules.Add(rule);
        return this;
    }
}
