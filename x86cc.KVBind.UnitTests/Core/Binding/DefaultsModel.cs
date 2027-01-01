using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

// Defaults of every kind, at every level: fields, a field group, a nested type, and predefined items with items of their own.
public partial class BornRoot : KVRootNode
{
    public static KVNodeDefinition Definition { get; } = Build();

    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Settings")]
    public BornSettings Settings { get; } = new();

    [KVBind("Items")]
    public KVCollectionNode<BornItem> Items { get; } = new();

    public static BornRoot New(KVSnapshot snapshot) => CreateNew<BornRoot>(KVOverlay.Create(snapshot, "author"), Definition);

    public static BornRoot Open(KVOverlay draft) => Create<BornRoot>(draft, Definition);

    public static void DefineItem(KVBindBuilder<BornItem> item)
    {
        item.Field(x => x.Name, f => f.Default("unnamed"));
        item.Field(x => x.Quantity, f => f.Default(1));
        item.Field(x => x.Note);
        item.NestedNode(x => x.Part, part => part
            .Bind<BornPart>("PART", b => b.Field(x => x.Grade, f => f.Default("A")))
            .Bind<BornOtherPart>("OTHER", b => b.Field(x => x.Grade, f => f.Default("B")))
            .DefaultType("PART"));
        item.Collection(x => x.Subs, subs => subs
            .Item<BornSub>("SUB", sub => sub.Field(x => x.Count, f => f.Default(7)))
            .Seed<BornSub>("s1"));
    }

    // Takes back what the defaults gave the item.
    public static void Strip(BornItem item)
    {
        item.Name = null;
        item.Part = null;
        item.Subs.RemoveById("s1");
    }

    private static KVNodeDefinition Build()
    {
        var builder = new KVBindBuilder<BornRoot>();
        builder.Field(x => x.Title, f => f.Default("Untitled"));
        builder.FieldGroup(x => x.Settings, settings => settings.Field(x => x.Theme, f => f.Default("dark")), group => group.Resettable());
        builder.Collection(x => x.Items, items => items
            .Item<BornItem>("ITEM", DefineItem)
            .Seed<BornItem>("plain")
            .Seed<BornItem>("bare", Strip));
        return builder.Build();
    }
}

public partial class BornSettings : KVFieldGroupNode
{
    [KVBind("Theme")]
    public partial string? Theme { get; set; }
}

public partial class BornItem : KVCollectionItemNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }

    [KVBind("Quantity")]
    public partial int? Quantity { get; set; }

    [KVBind("Note")]
    public partial string? Note { get; set; }

    [KVBind("Part")]
    public partial BornPart? Part { get; internal set; }

    [KVBind("Subs")]
    public KVCollectionNode<BornSub> Subs { get; } = new();
}

public partial class BornPart : KVNestedNode
{
    [KVBind("Grade")]
    public partial string? Grade { get; set; }
}

public partial class BornOtherPart : BornPart;

public partial class BornSub : KVCollectionItemNode
{
    [KVBind("Count")]
    public partial int? Count { get; set; }
}
