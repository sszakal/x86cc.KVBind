using System;
using System.Collections.Generic;
using System.Reflection;

namespace x86cc.KVBind.Core;

public sealed class IkvCollectionValidationProfileBuilder<TModel> : IKVCollectionValidationRuleFactory
    where TModel : KVCollectionItemNode, new()
{
    private readonly List<KVCompiledValidationRule> rules = [];

    public IkvCollectionValidationProfileBuilder<TModel> For<TProfile>(Action<KVCollectionRuleBuilder<TModel>> configure)
        where TProfile : KVValidationProfile
    {
        ArgumentNullException.ThrowIfNull(configure);

        var ruleBuilder = new KVCollectionRuleBuilder<TModel>();
        configure(ruleBuilder);
        this.rules.Add(new KVCompiledValidationRule(
            current => current is TProfile,
            (node, path, currentCanonicalPath, errors) => ruleBuilder.Evaluate(path, node, currentCanonicalPath, errors)));
        return this;
    }

    IReadOnlyList<KVCompiledValidationRule> IKVCollectionValidationRuleFactory.Build()
    {
        return this.rules;
    }
}
