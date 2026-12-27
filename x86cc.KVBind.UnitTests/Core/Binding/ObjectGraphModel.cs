using x86cc.KVBind.Core;

namespace x86cc.KVBind.UnitTests.Core.Binding;

// One of each thing code can edit: values, lists, field groups, a collection of two types, a nested node of two
// types, and a collection inside it.
public partial class GraphRoot : KVRootNode
{
    public static KVNodeDefinition Definition { get; } = Build();

    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Tags")]
    public partial string[]? Tags { get; set; }

    [KVBind("Sizes")]
    public partial List<int>? Sizes { get; set; }

    [KVBind("Frame")]
    public GraphFrame Frame { get; } = new();

    [KVBind("Items")]
    public KVCollectionNode<GraphItem> Items { get; } = new();

    private static KVNodeDefinition Build()
    {
        var root = new KVBindBuilder<GraphRoot>();
        root.Field(x => x.Title);
        root.Field(x => x.Tags);
        root.Field(x => x.Sizes);
        root.FieldGroup(x => x.Frame, frame => frame.Field(x => x.Width));
        root.Collection(x => x.Items, items =>
        {
            items.Item<GraphA>("A", a =>
            {
                a.Field(x => x.Name);
                a.FieldGroup(x => x.Frame, frame => frame.Field(x => x.Width));
                a.NestedNode(x => x.Detail, detail => detail
                    .Bind<GraphLeaf>("LEAF", leaf => leaf.Field(x => x.Text))
                    .Bind<GraphBox>("BOX", box => box.Collection(x => x.Things, things => things.Item<GraphThing>(thing => thing.Field(x => x.Text)))));
            });
            items.Item<GraphB>("B", b =>
            {
                b.Field(x => x.Name);
                b.Field(x => x.Count);
            });
        });
        return root.Build();
    }
}

public partial class GraphFrame : KVFieldGroupNode
{
    [KVBind("Width")]
    public partial int? Width { get; set; }
}

public partial class GraphItem : KVCollectionItemNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }
}

public partial class GraphA : GraphItem
{
    [KVBind("Frame")]
    public GraphFrame Frame { get; } = new();

    [KVBind("Detail")]
    public partial GraphDetail? Detail { get; private set; }

    public void SetDetail(GraphDetail? detail) => this.Detail = detail;
}

public partial class GraphB : GraphItem
{
    [KVBind("Count")]
    public partial int? Count { get; set; }
}

public abstract class GraphDetail : KVNestedNode;

public partial class GraphLeaf : GraphDetail
{
    [KVBind("Text")]
    public partial string? Text { get; set; }
}

public partial class GraphBox : GraphDetail
{
    [KVBind("Things")]
    public KVCollectionNode<GraphThing> Things { get; } = new();
}

public partial class GraphThing : KVCollectionItemNode
{
    [KVBind("Text")]
    public partial string? Text { get; set; }
}
