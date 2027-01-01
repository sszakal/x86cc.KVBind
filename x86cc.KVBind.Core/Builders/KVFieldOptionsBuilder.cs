using System;
using System.Collections.Generic;
using System.Linq;

namespace x86cc.KVBind.Core;

public class KVFieldOptionsBuilder<TValue>
{
    private readonly List<KVExplicitAllowedValue> explicitAllowedValues = [];
    private readonly List<IKVFieldValidationRuleFactory<TValue>> validationFactories = [];
    private readonly Dictionary<string, object?> annotations = new(StringComparer.Ordinal);

    internal KVAllowedValuesDefinition? AllowedValuesDefinition { get; private set; }

    internal bool IsRequired { get; private set; }

    internal KVValueConstraints? Constraints { get; private set; }

    internal string? DisplayNameValue { get; private set; }

    internal IReadOnlyDictionary<string, object?> Annotations => this.annotations;

    internal bool HasDefault { get; private set; }

    internal object? DefaultValue { get; private set; }

    internal bool IsInherited { get; private set; }

    internal bool IsPatchReadOnly { get; private set; }

    internal bool IsComputed { get; private set; }

    internal bool AllowsValueObject { get; private set; }

    public KVFieldOptionsBuilder<TValue> Required()
    {
        this.IsRequired = true;
        return this;
    }

    public KVFieldOptionsBuilder<TValue> MinLength(int minLength)
    {
        KVValueConstraints.EnsureTextField(typeof(TValue), nameof(this.MinLength));
        (this.Constraints ??= new()).SetMinLength(minLength);
        return this;
    }

    public KVFieldOptionsBuilder<TValue> MaxLength(int maxLength)
    {
        KVValueConstraints.EnsureTextField(typeof(TValue), nameof(this.MaxLength));
        (this.Constraints ??= new()).SetMaxLength(maxLength);
        return this;
    }

    // A regular expression the whole text must match.
    public KVFieldOptionsBuilder<TValue> Pattern(string pattern)
    {
        KVValueConstraints.EnsureTextField(typeof(TValue), nameof(this.Pattern));
        (this.Constraints ??= new()).SetPattern(pattern);
        return this;
    }

    // Inclusive lower bound; numbers, dates and other comparable values.
    public KVFieldOptionsBuilder<TValue> Min(TValue min)
    {
        (this.Constraints ??= new()).SetMin(min);
        return this;
    }

    // Inclusive upper bound; numbers, dates and other comparable values.
    public KVFieldOptionsBuilder<TValue> Max(TValue max)
    {
        (this.Constraints ??= new()).SetMax(max);
        return this;
    }

    public KVFieldOptionsBuilder<TValue> Range(TValue min, TValue max) => this.Min(min).Max(max);

    // Root-only: marks this field as inherited — read-only and sourced from the parent when the aggregate
    // is bound with a parent snapshot. Editable on a parentless master.
    public KVFieldOptionsBuilder<TValue> Inherited()
    {
        this.IsInherited = true;
        return this;
    }

    // Patches may not write this field; it only changes through application code. See KVDefinition.IsPatchReadOnly.
    public KVFieldOptionsBuilder<TValue> PatchReadOnly()
    {
        this.IsPatchReadOnly = true;
        return this;
    }

    // The value is recalculated from other values by a Computed(...) reaction, never entered: patch
    // read-only, and recalculated after a rebase instead of being reviewed. See KVFieldDefinition.IsComputed.
    public KVFieldOptionsBuilder<TValue> Computed()
    {
        this.IsComputed = true;
        this.IsPatchReadOnly = true;
        return this;
    }

    // Lets the field hold a record, struct or tuple (or a list of them). It is stored, compared, patched and
    // merged as one value, and must not be changeable in place. See KVFieldDefinition.AllowsValueObject.
    public KVFieldOptionsBuilder<TValue> AllowValueObject()
    {
        this.AllowsValueObject = true;
        return this;
    }

    // Create-time default, written into the overlay by ApplyDefaults when the field is unset.
    public KVFieldOptionsBuilder<TValue> Default(TValue value)
    {
        this.HasDefault = true;
        this.DefaultValue = value;
        return this;
    }

    public KVFieldOptionsBuilder<TValue> DisplayName(string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        this.DisplayNameValue = displayName;
        return this;
    }

    public KVFieldOptionsBuilder<TValue> Annotate(string key, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        this.annotations[key] = value;
        return this;
    }

    public KVFieldOptionsBuilder<TValue> AllowedValues(params TValue[] values)
    {
        return this.AllowedValues((IEnumerable<TValue>)values);
    }

    public KVFieldOptionsBuilder<TValue> AllowedValues(IEnumerable<TValue> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        this.AllowedValuesDefinition = KVAllowedValuesDefinition.Create(values.ToArray());
        return this;
    }

    public KVFieldOptionsBuilder<TValue> AllowedValues<TToken>(
        IEnumerable<TValue> values,
        Func<TValue, TToken> tokenSelector,
        Func<TValue, string>? labelSelector = null)
        where TToken : notnull
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(tokenSelector);

        this.AllowedValuesDefinition = KVAllowedValuesDefinition.Create(values.ToArray(), tokenSelector, labelSelector);
        return this;
    }

    public KVFieldOptionsBuilder<TValue> AllowedValue(TValue value, string id, string label)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Allowed value id is required.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(label))
        {
            throw new ArgumentException("Allowed value label is required.", nameof(label));
        }

        this.AddExplicitAllowedValue(new KVExplicitAllowedValue(id, label, value, Template: null, Placeholders: null));
        return this;
    }

    public KVFieldOptionsBuilder<TValue> AllowedValueComponent(
        TValue value,
        string id,
        string label,
        Action<KVAllowedValueComponentBuilder> configure)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Allowed value id is required.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(label))
        {
            throw new ArgumentException("Allowed value label is required.", nameof(label));
        }

        ArgumentNullException.ThrowIfNull(configure);

        var component = new KVAllowedValueComponentBuilder();
        configure(component);
        this.AddExplicitAllowedValue(new KVExplicitAllowedValue(id, label, value, component.TemplateValue, component.BuildPlaceholders()));
        return this;
    }

    public KVFieldOptionsBuilder<TValue> AllowedElementValues<TElement, TToken>(
        IEnumerable<TElement> values,
        Func<TElement, TToken> tokenSelector,
        Func<TElement, string>? labelSelector = null)
        where TToken : notnull
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(tokenSelector);

        this.AllowedValuesDefinition = KVAllowedValuesDefinition.CreateForElements(values.ToArray(), tokenSelector, labelSelector);
        return this;
    }

    public KVFieldOptionsBuilder<TValue> AllowedElementValue<TElement>(TElement value, string id, string label)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Allowed value id is required.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(label))
        {
            throw new ArgumentException("Allowed value label is required.", nameof(label));
        }

        this.AddExplicitAllowedElementValue<TElement>(new KVExplicitAllowedValue(id, label, value, Template: null, Placeholders: null));
        return this;
    }

    public KVFieldOptionsBuilder<TValue> AllowedElementValueComponent<TElement>(
        TElement value,
        string id,
        string label,
        Action<KVAllowedValueComponentBuilder> configure)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Allowed value id is required.", nameof(id));
        }

        if (string.IsNullOrWhiteSpace(label))
        {
            throw new ArgumentException("Allowed value label is required.", nameof(label));
        }

        ArgumentNullException.ThrowIfNull(configure);

        var component = new KVAllowedValueComponentBuilder();
        configure(component);
        this.AddExplicitAllowedElementValue<TElement>(new KVExplicitAllowedValue(id, label, value, component.TemplateValue, component.BuildPlaceholders()));
        return this;
    }

    public KVFieldOptionsBuilder<TValue> Validation(Action<KVFieldValidationProfileBuilder<TValue>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new KVFieldValidationProfileBuilder<TValue>();
        configure(builder);
        this.AddValidationFactory(builder);
        return this;
    }

    // A default that breaks the rules every value of the field must meet would make each new object invalid. Checked when
    // all options are known, as the rules may be declared after the default.
    internal void EnsureDefaultIsValid(string fieldPath)
    {
        if (this.DefaultValue is null) return;

        if (this.AllowedValuesDefinition?.IsAllowed(this.DefaultValue) == false)
            throw new InvalidOperationException($"Field '{fieldPath}' declares a default that is not one of its allowed values.");

        var errors = new List<KVValidationError>();
        this.Constraints?.Evaluate(fieldPath, this.DefaultValue, errors);
        if (errors.Count > 0)
            throw new InvalidOperationException($"Field '{fieldPath}' declares a default that breaks its own rules: {errors[0].Message}");
    }

    internal IReadOnlyList<KVCompiledValidationRule> BuildValidationRules()
    {
        if (this.validationFactories.Count == 0)
        {
            return [];
        }

        var compiled = new List<KVCompiledValidationRule>();
        foreach (var factory in this.validationFactories)
        {
            compiled.AddRange(factory.Build());
        }

        return compiled;
    }

    internal void AddValidationFactory(IKVFieldValidationRuleFactory<TValue> factory)
    {
        this.validationFactories.Add(factory);
    }

    private void AddExplicitAllowedValue(KVExplicitAllowedValue value)
    {
        if (this.explicitAllowedValues.Any(existing => string.Equals(existing.Id, value.Id, StringComparison.Ordinal)))
        {
            return;
        }

        this.explicitAllowedValues.Add(value);
        this.AllowedValuesDefinition = KVAllowedValuesDefinition.CreateExplicit(this.explicitAllowedValues.ToArray());
    }

    private void AddExplicitAllowedElementValue<TElement>(KVExplicitAllowedValue value)
    {
        if (this.explicitAllowedValues.Any(existing => string.Equals(existing.Id, value.Id, StringComparison.Ordinal)))
        {
            return;
        }

        this.explicitAllowedValues.Add(value);
        this.AllowedValuesDefinition = KVAllowedValuesDefinition.CreateExplicitForElements<TElement>(this.explicitAllowedValues.ToArray());
    }
}
