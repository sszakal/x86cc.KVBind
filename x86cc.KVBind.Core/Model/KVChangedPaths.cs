using System;
using System.Collections.Generic;

namespace x86cc.KVBind.Core.Model;

/// <summary>
/// The paths a draft changed plus all of their ancestors, so a walk over the aggregate can skip every subtree
/// the draft did not touch: its cost then follows the size of the draft, not of the aggregate.
/// </summary>
internal sealed class KVChangedPaths
{
    private readonly KVOverlay overlay;
    private readonly HashSet<string> paths = new(StringComparer.Ordinal);

    public KVChangedPaths(KVOverlay overlay)
    {
        this.overlay = overlay;
        var lookup = this.paths.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var key in overlay.Changes.Keys)
        {
            // Upwards until an ancestor is already known: its own ancestors are then known too.
            var path = key.AsSpan();
            while (lookup.Add(path) && path.LastIndexOf('/') is var slash and >= 0)
            {
                path = path[..slash];
            }
        }
    }

    // Also true beneath a deleted path: the tombstone sits on the ancestor, but what it held is gone.
    public bool Reaches(string path) => this.paths.Contains(path) || this.overlay.IsRemoved(path);
}
