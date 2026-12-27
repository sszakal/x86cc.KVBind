using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace x86cc.KVBind.Core.Model;

/// <summary>
/// The short codes that stand for value types in stored JSON (<c>s</c> for <see cref="string"/> instead of <c>System.String, System.Private.CoreLib</c>). The common
/// .NET types have built-in codes; an application adds its enums and other types with <see cref="Register{T}"/>,
/// once at startup, before any document is read. A type without a code is stored with its full .NET name.
/// </summary>
/// <remarks>
/// A code is permanent: documents hold only the code, so it must mean the same type for as long as any document
/// uses it. The codes are process-wide for the same reason.
/// </remarks>
public static class KVValueTypes
{
    private static readonly Regex CodePattern = new("^[A-Za-z0-9_.-]+$", RegexOptions.None, TimeSpan.FromSeconds(1));

    private static readonly Lock Gate = new();

    // Codes and former full names, to the type they stand for.
    private static readonly ConcurrentDictionary<string, Type> TypesByName = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<Type, TypeCode> CodesByType = new();

    // Stored in documents: codes may be added here, but never changed or reused.
    private static readonly (string Code, Type Type)[] BuiltIn =
    [
        ("s", typeof(string)),
        ("b", typeof(bool)),
        ("i", typeof(int)),
        ("l", typeof(long)),
        ("d", typeof(decimal)),
        ("byte", typeof(byte)),
        ("short", typeof(short)),
        ("float", typeof(float)),
        ("double", typeof(double)),
        ("char", typeof(char)),
        ("guid", typeof(Guid)),
        ("date", typeof(DateOnly)),
        ("time", typeof(TimeOnly)),
        ("datetime", typeof(DateTime)),
        ("datetimeoffset", typeof(DateTimeOffset)),
        ("timespan", typeof(TimeSpan)),
        ("json", typeof(JsonElement)),
        ("o", typeof(object)),
    ];

    static KVValueTypes()
    {
        foreach (var (code, type) in BuiltIn)
        {
            Add(type, code, write: true, formerNames: []);
        }
    }

    /// <summary>
    /// Gives <typeparamref name="T"/> a short code. It also covers <c>T?</c> (for a value type), <c>T[]</c> and
    /// <c>List&lt;T&gt;</c>. Registering the same type and code again is allowed and updates
    /// <paramref name="write"/>.
    /// </summary>
    /// <param name="code">The permanent code: letters, digits, <c>_</c>, <c>-</c> and <c>.</c>.</param>
    /// <param name="write">
    /// False to only read the code and keep writing the full name. Release that first when older instances of
    /// the application still read the same documents, and turn writing on once every instance knows the code.
    /// </param>
    /// <param name="formerNames">
    /// Full names (<c>Namespace.Type, Assembly</c>) the type had before it was renamed or moved, so documents
    /// stored under them still load.
    /// </param>
    public static void Register<T>(string code, bool write = true, IEnumerable<string>? formerNames = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (!CodePattern.IsMatch(code))
            throw new ArgumentException($"Value type code '{code}' may only contain letters, digits, '_', '-' and '.'.", nameof(code));

        var type = typeof(T);
        if (Nullable.GetUnderlyingType(type) is not null || type.IsArray || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)))
            throw new InvalidOperationException($"Register the element type of '{type}'; its nullable, array and List<> forms are covered by its code.");

        var names = (formerNames ?? []).Select(KVValueJsonConverter.WithoutVersion).ToArray();
        if (Array.Find(names, name => !name.Contains(',', StringComparison.Ordinal)) is { } incomplete)
            throw new ArgumentException($"Former name '{incomplete}' must include the assembly: 'Namespace.Type, Assembly'.", nameof(formerNames));

        Add(type, code, write, names);
    }

    // The type a code or a former name stands for.
    internal static Type? Find(string name) => TypesByName.GetValueOrDefault(name);

    // The code to write for a type; null when it has none or is registered for reading only.
    internal static string? CodeToWrite(Type type) =>
        CodesByType.TryGetValue(type, out var code) && code.Write ? code.Code : null;

    private static void Add(Type type, string code, bool write, string[] formerNames)
    {
        var forms = Forms(type, code, formerNames).ToArray();
        lock (Gate)
        {
            // Check everything first, so a rejected registration leaves nothing behind.
            foreach (var form in forms)
            {
                if (CodesByType.TryGetValue(form.Type, out var current) && current.Code != form.Code)
                    throw new InvalidOperationException($"Value type '{form.Type}' already has the code '{current.Code}'; a code is permanent.");

                foreach (var name in form.FormerNames.Prepend(form.Code))
                {
                    if (TypesByName.TryGetValue(name, out var other) && other != form.Type)
                        throw new InvalidOperationException($"'{name}' already stands for value type '{other}', so it cannot stand for '{form.Type}'.");
                }
            }

            foreach (var form in forms)
            {
                foreach (var name in form.FormerNames.Prepend(form.Code))
                {
                    TypesByName[name] = form.Type;
                }

                CodesByType[form.Type] = new TypeCode(form.Code, write);
            }
        }
    }

    // The type itself and the forms fields commonly have: optional, array and list.
    private static IEnumerable<Form> Forms(Type type, string code, string[] formerNames)
    {
        yield return new Form(type, code, formerNames);
        yield return new Form(type.MakeArrayType(), $"{code}[]", [.. formerNames.Select(ArrayName)]);
        yield return new Form(typeof(List<>).MakeGenericType(type), $"list:{code}", [.. formerNames.Select(name => GenericName(typeof(List<>), name))]);
        if (type.IsValueType)
        {
            yield return new Form(typeof(Nullable<>).MakeGenericType(type), $"{code}?", [.. formerNames.Select(name => GenericName(typeof(Nullable<>), name))]);
        }
    }

    // "Namespace.Type, Assembly" as "Namespace.Type[], Assembly": the first comma outside brackets ends the type.
    private static string ArrayName(string name)
    {
        var depth = 0;
        for (var i = 0; i < name.Length; i++)
        {
            switch (name[i])
            {
                case '[': depth++; break;
                case ']': depth--; break;
                case ',' when depth == 0: return $"{name[..i]}[]{name[i..]}";
            }
        }

        throw new ArgumentException($"Former name '{name}' must include the assembly: 'Namespace.Type, Assembly'.", nameof(name));
    }

    private static string GenericName(Type generic, string argument) =>
        $"{generic.FullName}[[{argument}]], {generic.Assembly.GetName().Name}";

    private readonly record struct TypeCode(string Code, bool Write);

    private readonly record struct Form(Type Type, string Code, string[] FormerNames);
}
