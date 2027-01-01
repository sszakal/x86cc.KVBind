using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;

namespace x86cc.KVBind.Core;

public sealed class KVGroupRuleBuilder<TNode>
{
    private readonly Func<LambdaExpression, string> resolveFieldKey;
    private readonly List<Action<KVGroupValueAccessor<TNode>, List<KVValidationError>>> steps = [];

    internal KVGroupRuleBuilder(Func<LambdaExpression, string> resolveFieldKey)
    {
        this.resolveFieldKey = resolveFieldKey;
    }

    public KVGroupRuleBuilder<TNode> Required<TValue>(Expression<Func<TNode, TValue>> fieldSelector)
    {
        ArgumentNullException.ThrowIfNull(fieldSelector);

        var fieldKey = this.resolveFieldKey(fieldSelector);
        this.steps.Add((accessor, errors) =>
        {
            // A nested node slot is "set" when a subtype is initialized; a field when it holds a value.
            var missing = accessor.TryGetNestedNodeInitialized(fieldKey, out var initialized)
                ? !initialized
                : KVValues.IsUnset(accessor.GetRaw(fieldKey));
            if (missing)
            {
                var path = accessor.ResolveCanonicalPath(fieldKey);
                errors.Add(new KVValidationError(path, "required", $"'{path}' is required."));
            }
        });

        return this;
    }

    public KVGroupRuleBuilder<TNode> MinLength(Expression<Func<TNode, string?>> fieldSelector, int minLength)
    {
        var constraints = new KVValueConstraints();
        constraints.SetMinLength(minLength);
        return this.AddConstraints(fieldSelector, constraints);
    }

    // A regular expression the whole text must match.
    public KVGroupRuleBuilder<TNode> Pattern(Expression<Func<TNode, string?>> fieldSelector, string pattern)
    {
        var constraints = new KVValueConstraints();
        constraints.SetPattern(pattern);
        return this.AddConstraints(fieldSelector, constraints);
    }

    // Inclusive lower bound; numbers, dates and other comparable values.
    public KVGroupRuleBuilder<TNode> Min<TValue>(Expression<Func<TNode, TValue>> fieldSelector, TValue min)
    {
        var constraints = new KVValueConstraints();
        constraints.SetMin(min);
        return this.AddConstraints(fieldSelector, constraints);
    }

    // Inclusive upper bound; numbers, dates and other comparable values.
    public KVGroupRuleBuilder<TNode> Max<TValue>(Expression<Func<TNode, TValue>> fieldSelector, TValue max)
    {
        var constraints = new KVValueConstraints();
        constraints.SetMax(max);
        return this.AddConstraints(fieldSelector, constraints);
    }

    public KVGroupRuleBuilder<TNode> Range<TValue>(Expression<Func<TNode, TValue>> fieldSelector, TValue min, TValue max)
    {
        var constraints = new KVValueConstraints();
        constraints.SetMin(min);
        constraints.SetMax(max);
        return this.AddConstraints(fieldSelector, constraints);
    }

    public KVGroupRuleBuilder<TNode> MaxLength(Expression<Func<TNode, string?>> fieldSelector, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(fieldSelector);
        if (maxLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLength), "MaxLength must be greater than zero.");
        }

        var fieldKey = this.resolveFieldKey(fieldSelector);
        this.steps.Add((accessor, errors) =>
        {
            var value = accessor.GetRaw(fieldKey);
            if (value is string text && text.Length > maxLength)
            {
                var path = accessor.ResolveCanonicalPath(fieldKey);
                errors.Add(new KVValidationError(path, "max_length", $"'{path}' must be at most {maxLength} characters."));
            }
        });

        return this;
    }

    public KVGroupRuleBuilder<TNode> When(
        Func<KVGroupValueAccessor<TNode>, bool> condition,
        Action<KVGroupRuleBuilder<TNode>> configure)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(configure);

        var nested = new KVGroupRuleBuilder<TNode>(this.resolveFieldKey);
        configure(nested);
        this.steps.Add((accessor, errors) =>
        {
            if (condition(accessor))
            {
                nested.Evaluate(accessor, errors);
            }
        });

        return this;
    }

    public KVGroupRuleBuilder<TNode> Custom(Action<KVGroupValueAccessor<TNode>, List<KVValidationError>> validate)
    {
        ArgumentNullException.ThrowIfNull(validate);
        this.steps.Add(validate);
        return this;
    }

    internal IReadOnlyList<KVCompiledValidationRule> BuildGlobalRules()
    {
        if (this.steps.Count == 0)
        {
            return [];
        }

        return
        [
            new KVCompiledValidationRule(
                _ => true,
                (node, _, currentCanonicalPath, errors) => this.Evaluate(node, currentCanonicalPath, errors))
        ];
    }

    internal void Evaluate(KVNode node, string currentCanonicalPath, List<KVValidationError> errors)
    {
        var accessor = new KVGroupValueAccessor<TNode>(node, currentCanonicalPath, this.resolveFieldKey);
        this.Evaluate(accessor, errors);
    }

    private void Evaluate(KVGroupValueAccessor<TNode> accessor, List<KVValidationError> errors)
    {
        foreach (var step in this.steps)
        {
            step(accessor, errors);
        }
    }

    private KVGroupRuleBuilder<TNode> AddConstraints(LambdaExpression fieldSelector, KVValueConstraints constraints)
    {
        ArgumentNullException.ThrowIfNull(fieldSelector);

        var fieldKey = this.resolveFieldKey(fieldSelector);
        this.steps.Add((accessor, errors) =>
            constraints.Evaluate(accessor.ResolveCanonicalPath(fieldKey), accessor.GetRaw(fieldKey), errors));
        return this;
    }
}
