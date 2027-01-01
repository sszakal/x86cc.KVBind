using System;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.Core.Serialization;

/// <summary>
/// A document for one user's draft of an aggregate: the state holds the committed data it started from and the user's
/// changes, so it can be read without the aggregate. It is a type of its own, so drafts are never found among the
/// aggregates. An application can also use its own class with a state from <c>OpenDraft</c> in it.
/// </summary>
public class KVDraft<TState>
    where TState : KVRootNode, new()
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid AggregateId { get; set; }

    public string User { get; set; } = string.Empty;

    public TState State
    {
        get;
        set => field = value is null || value.GetOverlay().IsDraft
            ? value!
            : throw new ArgumentException("The state is the committed one; open a draft of it with OpenDraft(user).", nameof(value));
    }

= null!;
}
