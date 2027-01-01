using System;
using System.Collections.Generic;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core.Serialization;

/// <summary>Working with a state that is stored inside a document (see <see cref="KVJsonExtensions.AddKVState{TState}"/>).</summary>
public static class KVStateExtensions
{
    /// <summary>Whether the state can be used, or what it waits for.</summary>
    public static KVStateStatus GetStatus(this KVRootNode state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.IsBound || state.Loaded is not null ? KVStateBinder.StatusOf(state) : KVStateStatus.Empty;
    }

    /// <summary>The state's overlay, also before the state is bound.</summary>
    public static KVOverlay GetOverlay(this KVRootNode state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return KVStateBinder.OverlayOf(state);
    }

    /// <summary>
    /// Binds a state that could not be bound when it was read, once what it waited for is done. A child of an
    /// inheriting aggregate needs <paramref name="parentSnapshot"/>. Does nothing when the state is bound already.
    /// </summary>
    public static TState Bind<TState>(this TState state, KVSnapshot? parentSnapshot = null)
        where TState : KVRootNode
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.IsBound) return state;

        var overlay = KVStateBinder.OverlayOf(state);
        if (parentSnapshot is not null) KVRootNode.ApplyInheritance(overlay, KVStateBinder.DefinitionOf(state), parentSnapshot);

        var status = KVStateBinder.StatusOf(state);
        if (status != KVStateStatus.Bound) throw KVStateBinder.NotUsable(state, status);
        KVStateBinder.BindNow(state);
        return state;
    }

    /// <summary>
    /// Binds a child to its parent, whose committed data it inherits. The parent must be bound itself, and may not be
    /// a draft. Does nothing when the child is bound already.
    /// </summary>
    public static TState Bind<TState>(this TState state, TState parent)
        where TState : KVRootNode
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.Bind(RequireCommitted(parent).Snapshot.Clone());
    }

    /// <summary>
    /// Runs the pending migrations of a committed state and binds it (a child still needs its parent). Returns their
    /// commits, to be saved together with the document; empty when the state is current.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The state is a draft (<see cref="MigrateDraft"/>), or a migration prepares data asynchronously: run
    /// <c>KVMigrator.MigrateBatchAsync</c> on <c>GetOverlay().Snapshot</c>, then <c>Bind()</c>.
    /// </exception>
    public static IReadOnlyList<KVCommit> Migrate(this KVRootNode state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var status = state.GetStatus();
        if (status == KVStateStatus.Empty) throw KVStateBinder.NotUsable(state, status);
        if (status != KVStateStatus.NeedsMigration) return [];

        var overlay = state.GetOverlay();
        if (overlay.IsDraft) throw KVStateBinder.NotUsable(state, status);

        var definition = KVStateBinder.DefinitionOf(state);
        if (KVStateBinder.HasPendingPrepare(overlay.Snapshot, definition))
        {
            throw new InvalidOperationException(
                $"A pending migration of '{state.GetType().Name}' prepares data asynchronously. Run KVMigrator.MigrateBatchAsync on GetOverlay().Snapshot, then call Bind().");
        }

        var commits = KVMigrator.Migrate(overlay.Snapshot, definition);
        if (state.GetStatus() == KVStateStatus.Bound) KVStateBinder.BindNow(state);
        return commits;
    }

    /// <summary>
    /// A draft of the committed state for one user, independent of it. It is saved with the state it is based on and
    /// its changes. Put it in a document class of the application's own, so that drafts are not found among the aggregates.
    /// </summary>
    public static TState OpenDraft<TState>(this TState state, string user)
        where TState : KVRootNode, new()
    {
        var overlay = RequireCommitted(state);
        if (overlay.HasChanges) throw new InvalidOperationException($"'{typeof(TState).Name}' has changes that are not committed; a draft starts from committed data.");

        var draft = KVOverlay.Create(overlay.Snapshot.Clone(), user);
        draft.IsDraft = true;
        return KVRootNode.Create<TState>(draft, state.Definition, overlay.InheritedSource);
    }

    /// <summary>Applies a commit, for example a draft's (<see cref="KVRootNode.CreateCommit"/>), to the committed state.</summary>
    /// <exception cref="InvalidOperationException">The commit is not based on the state's last commit: rebase the draft first.</exception>
    public static void Apply<TState>(this TState state, KVCommit commit)
        where TState : KVRootNode
    {
        ArgumentNullException.ThrowIfNull(commit);
        var overlay = RequireCommitted(state);
        if (overlay.HasChanges) throw new InvalidOperationException($"'{typeof(TState).Name}' has changes of its own that are not committed.");

        overlay.Snapshot.Apply(commit);
        state.RebindCurrentContextForPatch();
    }

    /// <summary>
    /// Commits the changes made directly on the state, without a draft: validates them, applies them and returns the
    /// commit to save. Use it for a new aggregate, or where no draft is needed.
    /// </summary>
    /// <exception cref="KVChangeSetValidationException">The state is not valid.</exception>
    public static KVCommit Commit<TState>(this TState state, DateTimeOffset timestamp)
        where TState : KVRootNode
    {
        var overlay = RequireCommitted(state);
        var commit = state.CreateCommit(timestamp);
        overlay.Snapshot.Apply(commit);
        overlay.Clear();
        state.RebindCurrentContextForPatch();
        return commit;
    }

    /// <summary>
    /// Moves a draft that was stored before the newest migrations onto the migrated aggregate, and binds it. Conflicts
    /// with what was committed meanwhile are resolved with <paramref name="onConflict"/> and listed in the result (see
    /// <see cref="KVMigrator.RebaseDraft(KVOverlay, KVSnapshot, KVNodeDefinition, KVConflictResolution)"/>).
    /// </summary>
    public static KVDraftMigrationResult MigrateDraft<TState>(this TState draft, TState committed, KVConflictResolution onConflict = KVConflictResolution.Theirs)
        where TState : KVRootNode
    {
        ArgumentNullException.ThrowIfNull(draft);
        var overlay = KVStateBinder.OverlayOf(draft);
        if (!overlay.IsDraft) throw new InvalidOperationException($"'{typeof(TState).Name}' is no draft.");

        var head = RequireCommitted(committed);
        var result = KVMigrator.RebaseDraft(overlay, head.Snapshot, committed.Definition, onConflict);
        if (draft.GetStatus() is KVStateStatus.Bound or KVStateStatus.NeedsParent)
        {
            draft.Bind(head.InheritedSource);
            if (result.Outcome == KVDraftMigrationOutcome.Rebased) draft.Recompute();
        }

        return result;
    }

    private static KVOverlay RequireCommitted(KVRootNode state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var status = state.GetStatus();
        if (status != KVStateStatus.Bound || !state.IsBound) throw KVStateBinder.NotUsable(state, status);

        var overlay = state.Model.Overlay;
        if (overlay.IsDraft) throw new InvalidOperationException($"This '{state.GetType().Name}' is a draft; the committed state is needed.");
        return overlay;
    }
}
