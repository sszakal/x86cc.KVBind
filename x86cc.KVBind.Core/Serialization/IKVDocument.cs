using System.Diagnostics.CodeAnalysis;

namespace x86cc.KVBind.Core.Serialization;

/// <summary>A document with a state in it. Implement <see cref="IKVDocument{TKey, TState}"/>.</summary>
public interface IKVDocument
{
    object Key { get; }

    KVRootNode State { get; }
}

/// <summary>
/// An application's own document that holds the committed state of one aggregate. A class with an <c>Id</c> and a
/// <c>State</c> only has to name the interface. The id is the one a migration's <c>Prepare</c> phase looks data up by.
/// </summary>
[SuppressMessage("StyleCop.CSharp.MaintainabilityRules", "SA1402:File may only contain a single type", Justification = "The same interface, with and without its types.")]
public interface IKVDocument<out TKey, out TState> : IKVDocument
    where TKey : notnull
    where TState : KVRootNode
{
    TKey Id { get; }

    new TState State { get; }

    object IKVDocument.Key => this.Id;

    KVRootNode IKVDocument.State => this.State;
}
