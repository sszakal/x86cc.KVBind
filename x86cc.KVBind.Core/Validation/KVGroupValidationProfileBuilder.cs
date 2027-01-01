using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;

namespace x86cc.KVBind.Core;

public sealed class KVGroupValidationProfileBuilder<TNode>
{
    private readonly Func<LambdaExpression, string> resolveFieldKey;
    private readonly List<KVCompiledValidationRule> rules = [];

    internal KVGroupValidationProfileBuilder(Func<LambdaExpression, string> resolveFieldKey)
    {
        this.resolveFieldKey = resolveFieldKey;
    }

    public KVGroupValidationProfileBuilder<TNode> For<TProfile>(Action<KVGroupRuleBuilder<TNode>> configure)
        where TProfile : KVValidationProfile
    {
        ArgumentNullException.ThrowIfNull(configure);

        var ruleBuilder = new KVGroupRuleBuilder<TNode>(this.resolveFieldKey);
        configure(ruleBuilder);
        this.rules.Add(new KVCompiledValidationRule(
            current => current is TProfile,
            (node, _, currentCanonicalPath, errors) => ruleBuilder.Evaluate(node, currentCanonicalPath, errors)));
        return this;
    }

    internal IReadOnlyList<KVCompiledValidationRule> Build()
    {
        return this.rules;
    }
}
