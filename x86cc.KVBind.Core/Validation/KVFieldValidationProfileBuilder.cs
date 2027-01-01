using System;
using System.Collections.Generic;
using System.Reflection;

namespace x86cc.KVBind.Core;

public sealed class KVFieldValidationProfileBuilder<TValue> : IKVFieldValidationRuleFactory<TValue>
{
    private readonly List<KVCompiledValidationRule> rules = [];

    public KVFieldValidationProfileBuilder<TValue> For<TProfile>(Action<KVFieldValueRuleBuilder<TValue>> configure)
        where TProfile : KVValidationProfile
    {
        ArgumentNullException.ThrowIfNull(configure);

        var ruleBuilder = new KVFieldValueRuleBuilder<TValue>();
        configure(ruleBuilder);
        this.rules.Add(new KVCompiledValidationRule(
            current => current is TProfile,
            (node, path, currentCanonicalPath, errors) =>
            {
                var storagePath = KVNode.ResolveStoragePathForCanonicalPath(path, currentCanonicalPath);
                var value = node.Model.Get<object?>(storagePath);
                ruleBuilder.Evaluate(path, value, errors);
            }));
        return this;
    }

    IReadOnlyList<KVCompiledValidationRule> IKVFieldValidationRuleFactory<TValue>.Build()
    {
        return this.rules;
    }
}
