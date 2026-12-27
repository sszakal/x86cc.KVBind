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
    private static readonly ConcurrentDictionary<Type, ListCopier?> ListCopiers = new();

    internal static TValue Copy<TValue>(TValue value)
    {
        if (typeof(TValue).IsValueType || value is null or string) return value;
        if (value is Array array) return (TValue)array.Clone();
        if (value is not IList) return value;

        var copier = ListCopiers.GetOrAdd(value.GetType(), CreateListCopier);
        return copier is null ? value : (TValue)copier.Copy(value);
    }

    // Equal, where two lists of the same type are equal when their elements are.
    internal static bool SameValue(object? a, object? b)
    {
        if (Equals(a, b)) return true;
        return a is IList && b is IList && a.GetType() == b.GetType() && KVValue.StructuralEquals(a, b);
    }

    private static ListCopier? CreateListCopier(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)
            ? (ListCopier)Activator.CreateInstance(typeof(ListCopier<>).MakeGenericType(type.GetGenericArguments()))!
            : null;

    private abstract class ListCopier
    {
        public abstract object Copy(object list);
    }

    private sealed class ListCopier<TElement> : ListCopier
    {
        public override object Copy(object list) => new List<TElement>((List<TElement>)list);
    }
}
