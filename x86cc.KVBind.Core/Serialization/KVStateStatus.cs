namespace x86cc.KVBind.Core.Serialization;

/// <summary>Whether a state read from JSON can be used, and if not, what it waits for.</summary>
public enum KVStateStatus
{
    /// <summary>Bound to its data: it can be read, edited and saved.</summary>
    Bound,

    /// <summary>
    /// Migrations are pending: run them with <see cref="KVStateExtensions.Migrate"/>, or move a draft onto the migrated
    /// aggregate with <see cref="KVStateExtensions.MigrateDraft"/>.
    /// </summary>
    NeedsMigration,

    /// <summary>It inherits from a parent: bind it with the parent (<c>state.Bind(parent)</c>).</summary>
    NeedsParent,

    /// <summary>A draft whose rebase is in progress: finish the rebase on its overlay, then bind it.</summary>
    Rebasing,

    /// <summary>It holds no data: it was neither created with <c>KVRootNode.CreateNew</c> nor read from JSON.</summary>
    Empty,
}
