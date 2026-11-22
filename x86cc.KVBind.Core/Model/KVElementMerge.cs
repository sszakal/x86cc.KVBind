using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace x86cc.KVBind.Core.Model;

/// <summary>
/// Three-way merge of an array field (a multi-select) whose value both sides changed to different values. The
/// elements are compared as a set when that is safe: scalars, no duplicates, and the same collection type on
/// every side. Anything else stays an ordinary value conflict.
/// </summary>
internal static class KVElementMerge
{
    private static readonly IEqualityComparer<object> Comparer = new ElementComparer();

    /// <summary>
    /// Classifies a both-sides change of an array field: <see cref="KVConflictKind.ElementOrder"/> when the two
    /// sides hold the same elements in a different order, <see cref="KVConflictKind.ElementMerge"/> (with the
    /// combined value) when each side only added and removed elements, keeping the relative order of the ones it
    /// kept. Returns false when neither applies, so the change is a plain <see cref="KVConflictKind.Value"/>.
    /// </summary>
    public static bool TryClassify(KVValue? baseValue, KVValue ours, KVValue theirs, out KVConflictKind kind, out KVValue? merged)
    {
        kind = KVConflictKind.Value;
        merged = null;

        var collectionType = ours.Value?.GetType();
        if (collectionType is null || theirs.Value?.GetType() != collectionType) return false;
        if (baseValue?.Value is { } b && b.GetType() != collectionType) return false;
        if (ElementType(collectionType) is not { } elementType) return false;

        if (!TryElements(ours.Value, out var ourElements)
            || !TryElements(theirs.Value, out var theirElements)
            || !TryElements(baseValue?.Value, out var baseElements))
        {
            return false;
        }

        if (ourElements.ToHashSet(Comparer).SetEquals(theirElements))
        {
            kind = KVConflictKind.ElementOrder;
            return true;
        }

        if (!KeepsOrder(baseElements, ourElements) || !KeepsOrder(baseElements, theirElements)) return false;

        // The target's order, without what the overlay removed, then the overlay's additions in its order.
        var ourSet = ourElements.ToHashSet(Comparer);
        var baseSet = baseElements.ToHashSet(Comparer);
        var combined = theirElements.Where(e => ourSet.Contains(e) || !baseSet.Contains(e)).ToList();
        var combinedSet = combined.ToHashSet(Comparer);
        combined.AddRange(ourElements.Where(e => !baseSet.Contains(e) && combinedSet.Add(e)));

        if (Build(collectionType, elementType, combined) is not { } value) return false;
        kind = KVConflictKind.ElementMerge;
        merged = KVValue.FromObject(value);
        return true;
    }

    // Absent (null) reads as no elements. Fails for a non-collection, a nested collection, a null element or a duplicate.
    private static bool TryElements(object? value, out List<object> elements)
    {
        elements = [];
        if (value is null) return true;
        if (value is string || value is not IEnumerable sequence) return false;

        var seen = new HashSet<object>(Comparer);
        foreach (var element in sequence)
        {
            if (element is null || (element is IEnumerable && element is not string)) return false;
            if (!seen.Add(element)) return false;
            elements.Add(element);
        }

        return true;
    }

    // True when the side kept the base elements it still holds in their base order (it only added and removed).
    private static bool KeepsOrder(List<object> baseElements, List<object> side)
    {
        var sideSet = side.ToHashSet(Comparer);
        var baseSet = baseElements.ToHashSet(Comparer);
        return baseElements.Where(sideSet.Contains).SequenceEqual(side.Where(baseSet.Contains), Comparer);
    }

    private static Type? ElementType(Type collectionType)
    {
        if (collectionType.IsArray) return collectionType.GetElementType();
        if (!collectionType.IsGenericType || collectionType.GetGenericArguments().Length != 1) return null;
        if (!typeof(IList).IsAssignableFrom(collectionType) || collectionType.GetConstructor(Type.EmptyTypes) is null) return null;
        return collectionType.GetGenericArguments()[0];
    }

    // A new collection of the same runtime type as the sides, so the stored value keeps its shape.
    private static object? Build(Type collectionType, Type elementType, List<object> elements)
    {
        if (collectionType.IsArray)
        {
            var array = Array.CreateInstance(elementType, elements.Count);
            for (var i = 0; i < elements.Count; i++) array.SetValue(elements[i], i);
            return array;
        }

        if (Activator.CreateInstance(collectionType) is not IList list) return null;
        foreach (var element in elements) list.Add(element);
        return list;
    }

    // Elements are scalars (strings, numbers, enums, dates, Guids): equal when of the same type and value, as
    // KVValue compares the elements of a sequence.
    private sealed class ElementComparer : IEqualityComparer<object>
    {
        public new bool Equals(object? x, object? y) =>
            x is null || y is null ? x is null && y is null : x.GetType() == y.GetType() && x.Equals(y);

        public int GetHashCode(object obj) => HashCode.Combine(obj.GetType(), obj);
    }
}
