using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace x86cc.KVBind.Core.Model;

// Stored values are shared: by the draft, the commit, the snapshot and every copy of it. A field that holds an
// array or a List<T> therefore hands out a copy and stores a copy, so that changing a list in place never changes
// stored data. The elements themselves are not copied.
internal static class KVListValue
{
    private static readonly ConcurrentDictionary<Type, IListCopier?> ListCopiers = new();

    private interface IListCopier
    {
        object CopyOf(object list);
    }

    internal static TValue Copy<TValue>(TValue value)
    {
        if (typeof(TValue).IsValueType || value is null or string or ValueType) return value;
        if (value is Array array) return (TValue)array.Clone();
        if (value is not IList) return value;

        var copier = ListCopiers.GetOrAdd(value.GetType(), CreateListCopier);
        return copier is null ? value : (TValue)copier.CopyOf(value);
    }

    // Equal, where two lists of the same type are equal when their elements are, and two records when their members are.
    internal static bool SameValue(object? a, object? b)
    {
        if (Equals(a, b)) return true;
        return a is not null && b is not null && a.GetType() == b.GetType() && !KVFieldTypes.IsSimple(a.GetType()) && KVValue.StructuralEquals(a, b);
    }

    private static IListCopier? CreateListCopier(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)
            ? (IListCopier)Activator.CreateInstance(typeof(ListCopier<>).MakeGenericType(type.GetGenericArguments()))!
            : null;

    private sealed class ListCopier<TElement> : IListCopier
    {
        public object CopyOf(object list) => new List<TElement>((List<TElement>)list);
    }
}
