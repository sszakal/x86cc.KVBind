using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace x86cc.KVBind.Core;

// Which types a field can hold. KVBind sees a field as one value and notices a change when it is assigned, so
// a type whose content can be changed in place would lose edits.
internal static class KVFieldTypes
{
    private static readonly HashSet<Type> SimpleTypes =
    [
        typeof(string), typeof(decimal), typeof(Guid), typeof(DateTime), typeof(DateTimeOffset),
        typeof(DateOnly), typeof(TimeOnly), typeof(TimeSpan), typeof(Half), typeof(Int128), typeof(UInt128),
    ];

    private static readonly Type[] ReadOnlyLists =
        [typeof(IReadOnlyList<>), typeof(IReadOnlyCollection<>), typeof(ImmutableArray<>), typeof(ImmutableList<>)];

    private static readonly ConcurrentDictionary<Type, bool> Simple = new();

    // Text, numbers, bool, dates and times, Guid and enums, nullable or not.
    internal static bool IsSimple(Type type) => Simple.GetOrAdd(type, static candidate =>
    {
        var actual = Nullable.GetUnderlyingType(candidate) ?? candidate;
        return actual.IsPrimitive || actual.IsEnum || SimpleTypes.Contains(actual);
    });

    internal static void EnsureAllowed(Type fieldType, string fieldName, bool hasAllowedValues, bool allowsValueObject)
    {
        // Allowed values are stored as their tokens, whatever type stands for them in the model.
        if (hasAllowedValues) return;

        var valueType = ElementTypeOf(fieldType) ?? fieldType;
        if (IsSimple(valueType)) return;

        var actual = Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (!IsValueObject(actual))
        {
            throw new InvalidOperationException(
                $"Field '{fieldName}' cannot hold '{fieldType}'. A field holds a simple value (text, number, bool, date, time, Guid, enum), an array or List<T> of them, " +
                "or a record or tuple declared with AllowValueObject(). Use a field group or a nested node for an object with members of its own.");
        }

        if (!allowsValueObject)
        {
            throw new InvalidOperationException(
                $"Field '{fieldName}' holds '{actual}' as one value: patches, changes and conflicts cover all of it. " +
                "Declare the field with AllowValueObject() if that is meant, or use a field group.");
        }

        if (FindChangeableMember(actual, actual.Name, []) is { } member)
        {
            throw new InvalidOperationException(
                $"Field '{fieldName}' cannot hold '{actual}': '{member}' can be changed in place, which KVBind would not notice. " +
                "Use init-only properties, and IReadOnlyList<T> for a list.");
        }
    }

    private static Type? ElementTypeOf(Type type)
    {
        if (type.IsSZArray) return type.GetElementType();
        return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) ? type.GetGenericArguments()[0] : null;
    }

    // A record, a record struct or other struct, or a tuple.
    private static bool IsValueObject(Type type) =>
        !type.IsAbstract
        && ((type.IsValueType && !IsReadOnlyList(type))
            || type.GetMethod("<Clone>$") is not null
            || typeof(ITuple).IsAssignableFrom(type));

    private static bool IsReadOnlyList(Type type) =>
        type.IsGenericType && Array.IndexOf(ReadOnlyLists, type.GetGenericTypeDefinition()) >= 0;

    private static string? FindChangeableMember(Type type, string path, HashSet<Type> visited)
    {
        if (!visited.Add(type)) return null;

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => property.GetIndexParameters().Length == 0))
        {
            var member = $"{path}.{property.Name}";

            // A struct is copied when it is read, so only what it refers to could be changed.
            if (!type.IsValueType && property.SetMethod is { IsPublic: true } setter && !IsInitOnly(setter)) return member;
            if (FindChangeableContent(property.PropertyType, member, visited) is { } found) return found;
        }

        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            var member = $"{path}.{field.Name}";
            if (!type.IsValueType && !field.IsInitOnly) return member;
            if (FindChangeableContent(field.FieldType, member, visited) is { } found) return found;
        }

        return null;
    }

    private static string? FindChangeableContent(Type type, string member, HashSet<Type> visited)
    {
        var content = IsReadOnlyList(type) ? type.GetGenericArguments()[0] : type;
        content = Nullable.GetUnderlyingType(content) ?? content;
        if (IsSimple(content)) return null;
        return IsValueObject(content) ? FindChangeableMember(content, member, visited) : member;
    }

    private static bool IsInitOnly(MethodInfo setter) =>
        setter.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit));
}
