using System.Reflection;

namespace x86cc.KVBind.Core;

public sealed class KVCollectionAggregateRuleBuilder<TModel>
    where TModel : KVCollectionItemNode, new()
{
    private readonly KVCollectionRuleBuilder<TModel> owner;
    private readonly string fieldKey;

    internal KVCollectionAggregateRuleBuilder(KVCollectionRuleBuilder<TModel> owner, string fieldKey)
    {
        this.owner = owner;
        this.fieldKey = fieldKey;
    }

    public KVCollectionRuleBuilder<TModel> LessThan(decimal threshold)
        => this.Add(threshold, KVCollectionAggregateComparison.LessThan, "aggregate_less_than");

    public KVCollectionRuleBuilder<TModel> LessThanOrEqual(decimal threshold)
        => this.Add(threshold, KVCollectionAggregateComparison.LessThanOrEqual, "aggregate_less_than_or_equal");

    public KVCollectionRuleBuilder<TModel> GreaterThan(decimal threshold)
        => this.Add(threshold, KVCollectionAggregateComparison.GreaterThan, "aggregate_greater_than");

    public KVCollectionRuleBuilder<TModel> GreaterThanOrEqual(decimal threshold)
        => this.Add(threshold, KVCollectionAggregateComparison.GreaterThanOrEqual, "aggregate_greater_than_or_equal");

    private KVCollectionRuleBuilder<TModel> Add(decimal threshold, KVCollectionAggregateComparison comparison, string code)
    {
        return this.owner.AddAggregateRule(new KVCollectionAggregateRule(this.fieldKey, threshold, comparison, code));
    }
}
