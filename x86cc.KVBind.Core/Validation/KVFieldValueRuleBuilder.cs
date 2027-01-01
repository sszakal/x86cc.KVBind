using System.Collections.Generic;
using System.Reflection;

namespace x86cc.KVBind.Core;

public sealed class KVFieldValueRuleBuilder<TValue>
{
    private readonly KVValueConstraints constraints = new();
    private bool required;

    public KVFieldValueRuleBuilder<TValue> Required()
    {
        this.required = true;
        return this;
    }

    public KVFieldValueRuleBuilder<TValue> MaxLength(int maxLength)
    {
        this.constraints.SetMaxLength(maxLength);
        return this;
    }

    public KVFieldValueRuleBuilder<TValue> MinLength(int minLength)
    {
        KVValueConstraints.EnsureTextField(typeof(TValue), nameof(this.MinLength));
        this.constraints.SetMinLength(minLength);
        return this;
    }

    // A regular expression the whole text must match.
    public KVFieldValueRuleBuilder<TValue> Pattern(string pattern)
    {
        KVValueConstraints.EnsureTextField(typeof(TValue), nameof(this.Pattern));
        this.constraints.SetPattern(pattern);
        return this;
    }

    // Inclusive lower bound; numbers, dates and other comparable values.
    public KVFieldValueRuleBuilder<TValue> Min(TValue min)
    {
        this.constraints.SetMin(min);
        return this;
    }

    // Inclusive upper bound; numbers, dates and other comparable values.
    public KVFieldValueRuleBuilder<TValue> Max(TValue max)
    {
        this.constraints.SetMax(max);
        return this;
    }

    public KVFieldValueRuleBuilder<TValue> Range(TValue min, TValue max) => this.Min(min).Max(max);

    internal void Evaluate(string path, object? value, List<KVValidationError> errors)
    {
        if (this.required && KVValues.IsUnset(value))
        {
            errors.Add(new KVValidationError(path, "required", $"'{path}' is required."));
            return;
        }

        this.constraints.Evaluate(path, value, errors);
    }
}
