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
        return KVStateBinder.StatusOf(state);
    }

    /// <summary>The state's overlay, also before the state is bound.</summary>
    public static KVOverlay GetOverlay(this KVRootNode state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return KVStateBinder.OverlayOf(state);
    }

    /// <summary>The id of the commit a state is based on; also of a draft whose base is not attached yet.</summary>
    public static Guid? GetBaseCommitId(this KVRootNode state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.LoadedDraft is { } draft ? draft.Stored.BaseCommitId : KVStateBinder.OverlayOf(state).BaseCommitId;
    }

    /// <summary>
    /// Gives a draft that was stored without its base the committed state it is based on, and binds it when nothing else
    /// is missing. Does nothing for a draft that has its base. Returns false when others have committed since: then attach the snapshot kept from before their commits
    /// (see <see cref="Apply"/>), or one rebuilt from the commits.
    /// </summary>
    public static bool TryAttachBase<TState>(this TState draft, TState committed)
        where TState : KVRootNode
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (draft.GetStatus() != KVStateStatus.NeedsBase) return true;

        var snapshot = KVStateBinder.RequireCommitted(committed).Snapshot;
        if (snapshot.LastCommitId != draft.GetBaseCommitId()) return false;

        KVStateBinder.AttachBase(draft, snapshot);
        return true;
    }

    /// <summary>
    /// Gives a draft that was stored without its base the snapshot it is based on, and binds it when nothing else is
    /// missing. Does nothing for a draft that has its base.
    /// </summary>
    /// <exception cref="ArgumentException">The snapshot is from another commit.</exception>
    public static void AttachBase(this KVRootNode draft, KVSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (draft.GetStatus() != KVStateStatus.NeedsBase) return;
        if (snapshot.LastCommitId != draft.GetBaseCommitId())
            throw new ArgumentException($"The draft is based on the commit '{draft.GetBaseCommitId()}', the snapshot is from '{snapshot.LastCommitId}'.", nameof(snapshot));

        KVStateBinder.AttachBase(draft, snapshot);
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
        if (status != KVStateStatus.ReadyToBind) throw KVStateBinder.NotUsable(state, status);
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
        return state.Bind(KVStateBinder.RequireCommitted(parent).Snapshot.Clone());
    }

    /// <summary>
    /// A draft of the committed state for one user, independent of it. It is saved with its changes and what
    /// they are based on. Put it in a document class of the application's own, so that drafts are not found among the aggregates.
    /// </summary>
    public static TState OpenDraft<TState>(this TState state, string user)
        where TState : KVRootNode, new()
    {
        var overlay = KVStateBinder.RequireCommitted(state);
        if (overlay.HasChanges) throw new InvalidOperationException($"'{typeof(TState).Name}' has changes that are not committed; a draft starts from committed data.");

        var draft = KVOverlay.Create(overlay.Snapshot.Clone(), user);
        draft.IsDraft = true;
        return KVRootNode.Create<TState>(draft, state.Definition, overlay.InheritedSource);
    }

    /// <summary>
    /// Applies a commit, for example a draft's (<see cref="KVRootNode.CreateCommit"/>), to the committed state. Returns the
    /// snapshot it replaced, for the drafts that are still based on it; null when this was the first commit.
    /// </summary>
    /// <exception cref="InvalidOperationException">The commit is not based on the state's last commit: rebase the draft first.</exception>
    public static KVSnapshot? Apply<TState>(this TState state, KVCommit commit)
        where TState : KVRootNode
    {
        ArgumentNullException.ThrowIfNull(commit);
        var overlay = KVStateBinder.RequireCommitted(state);
        if (overlay.HasChanges) throw new InvalidOperationException($"'{typeof(TState).Name}' has changes of its own that are not committed.");

        var replaced = Replaceable(overlay.Snapshot);
        overlay.Snapshot.Apply(commit);
        state.RebindCurrentContextForPatch();
        return replaced;
    }

    /// <summary>
    /// Commits the changes <paramref name="user"/> made directly on the state, without a draft: validates them, applies them
    /// and returns the commit to save. Use it for a new aggregate, or where no draft is needed.
    /// </summary>
    /// <exception cref="KVChangeSetValidationException">The state is not valid.</exception>
    public static KVCommit Commit<TState>(this TState state, string user, DateTimeOffset timestamp)
        where TState : KVRootNode
        => state.Commit(user, timestamp, out _);

    /// <inheritdoc cref="Commit{TState}(TState, string, DateTimeOffset)"/>
    /// <param name="state">The committed state with the changes.</param>
    /// <param name="user">The author of the commit.</param>
    /// <param name="timestamp">The commit's time.</param>
    /// <param name="replaced">The snapshot the commit replaced, for the drafts that are still based on it; null for the first commit.</param>
    public static KVCommit Commit<TState>(this TState state, string user, DateTimeOffset timestamp, out KVSnapshot? replaced)
        where TState : KVRootNode
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        var overlay = KVStateBinder.RequireCommitted(state);
        var commit = state.CreateCommit(timestamp);
        commit.User = user; // the overlay does not know it: a state read from JSON belongs to nobody
        replaced = Replaceable(overlay.Snapshot);
        overlay.Snapshot.Apply(commit);
        overlay.Clear();
        state.RebindCurrentContextForPatch();
        return commit;
    }

    // No draft can be based on what was there before the first commit.
    internal static KVSnapshot? Replaceable(KVSnapshot snapshot) => snapshot.LastCommitId is null ? null : snapshot.Clone();
}
