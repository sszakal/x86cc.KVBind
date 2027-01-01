using System;
using System.Collections.Generic;

namespace x86cc.KVBind.Core.Model;

internal static class KVPath
{
    public static string Normalize(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Trim('/');
    }

    public static string NormalizeRelative(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.TrimStart('/');
    }

    public static string Combine(string basePath, string segment)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return segment;
        }

        if (string.IsNullOrWhiteSpace(segment))
        {
            return basePath;
        }

        return basePath + "/" + segment;
    }

    // Scans call this once per stored key, so it must not allocate (building "ancestor/" here made every
    // scan allocate a string per key).
    public static bool IsSameOrDescendant(string path, string ancestorPath) => IsSameOrDescendant(path.AsSpan(), ancestorPath);

    // True when path equals the ancestor or sits beneath "ancestor/"; everything is beneath an empty ancestor.
    public static bool IsSameOrDescendant(ReadOnlySpan<char> path, string ancestorPath)
    {
        if (string.IsNullOrWhiteSpace(ancestorPath))
        {
            return true;
        }

        var ancestor = ancestorPath.AsSpan();
        if (path.Equals(ancestor, StringComparison.Ordinal))
        {
            return true;
        }

        return path.Length > ancestor.Length
               && path[ancestor.Length] == '/'
               && path[..ancestor.Length].Equals(ancestor, StringComparison.Ordinal);
    }

    public static string? RelativeTo(string path, string parentPath)
    {
        if (string.IsNullOrWhiteSpace(parentPath))
        {
            return path;
        }

        if (string.Equals(path, parentPath, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var prefix = parentPath + "/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        return path[prefix.Length..];
    }

    public static string ParentPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    public static string LastSegment(string path) => path[(path.LastIndexOf('/') + 1)..];

    // What a path lies in, from the outside in: "a" and "a/b" for "a/b/c".
    public static IEnumerable<string> Ancestors(string path)
    {
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
            yield return path[..slash];
    }
}
