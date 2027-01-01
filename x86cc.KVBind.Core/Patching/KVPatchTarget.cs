using System;
using x86cc.KVBind.Core.Abstractions;

namespace x86cc.KVBind.Core;

[Flags]
internal enum KVPatchTargetKind
{
    None = 0,
    Path = 1,
    Field = 2,
    Collection = 4,
    CollectionItem = 8,
    NestedNode = 16,
    Node = 32
}

// What the path of a patch operation leads to.
internal abstract class KVPatchTarget
{
    public required string CanonicalPath { get; init; }
}

internal sealed class KVPathPatchTarget : KVPatchTarget;

internal sealed class KVFieldPatchTarget : KVPatchTarget
{
    public required KVNode Node { get; init; }

    public required KVFieldDefinition Definition { get; init; }

    public required string FieldKey { get; init; }
}

internal sealed class KVCollectionPatchTarget : KVPatchTarget
{
    public required KVNode Owner { get; init; }

    public required IKVCollectionNode Collection { get; init; }

    public required KVCollectionDefinition Definition { get; init; }
}

internal sealed class KVCollectionItemPatchTarget : KVPatchTarget
{
    public required KVNode Owner { get; init; }

    public required IKVCollectionNode Collection { get; init; }

    public required KVCollectionDefinition Definition { get; init; }

    public required KVNode Item { get; init; }

    public required string ItemId { get; init; }
}

// A field group (KVFieldGroupNode) addressed as a whole — currently only by RESET.
internal sealed class KVNodePatchTarget : KVPatchTarget
{
    public required KVNode Node { get; init; }

    public required KVNodeDefinition Definition { get; init; }
}

internal sealed class KVNestedNodePatchTarget : KVPatchTarget
{
    public required KVNode Owner { get; init; }

    public required KVNestedNodeDefinition Definition { get; init; }
}

internal sealed class KVPatchExecutionContext
{
    public required KVRootNode Root { get; init; }
}
