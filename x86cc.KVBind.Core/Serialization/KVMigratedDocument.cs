using System.Collections.Generic;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core.Serialization;

/// <summary>A document and the commits of the migrations it had; none when it was current. Save them together.</summary>
public readonly record struct KVMigratedDocument<TDocument>(TDocument Document, IReadOnlyList<KVCommit> Commits)
{
    /// <summary>The snapshot from before the migrations, for the drafts that are still based on it; null when there were none.</summary>
    public KVSnapshot? Replaced { get; init; }
}
