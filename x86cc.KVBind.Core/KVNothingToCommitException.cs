using System;

namespace x86cc.KVBind.Core;

/// <summary>A draft was committed that changes nothing; see <see cref="KVRootNode.HasChangesToCommit"/>.</summary>
public sealed class KVNothingToCommitException()
    : InvalidOperationException("There is nothing to commit: the draft does not change anything.");
