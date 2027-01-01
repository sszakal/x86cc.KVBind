using System;
using System.Collections.Generic;

namespace x86cc.KVBind.Core.Model;

/// <summary>
/// What a finished rebase (<see cref="KVOverlay.FinishRebase"/>) brought in. Pass it to
/// <see cref="KVRootNode.Recompute(KVRebaseResult)"/> on the draft bound after the rebase, so the computed fields the
/// incoming commits made stale are recalculated.
/// </summary>
public sealed class KVRebaseResult
{
    internal KVRebaseResult(IReadOnlyList<string> incomingPaths)
    {
        ArgumentNullException.ThrowIfNull(incomingPaths);
        this.IncomingPaths = incomingPaths;
    }

    /// <summary>
    /// Every path the incoming commits changed: the paths of the rebase's review entries (a collection's path for
    /// its membership and order), whatever their resolution, and what the draft and the commits both removed.
    /// </summary>
    public IReadOnlyList<string> IncomingPaths { get; }
}
