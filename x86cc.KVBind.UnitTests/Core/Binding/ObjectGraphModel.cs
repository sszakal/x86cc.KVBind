using x86cc.KVBind.Core;

namespace x86cc.KVBind.UnitTests.Core.Binding;

// One of each thing code can edit: values, lists, field groups, a collection of two types, a nested node of two
// types, and a collection inside it.
public partial class GraphRoot : KVRootNode
{
    public static KVNodeDefinition Definition { get; } = Build();

    // For a child whose values, or whose items, come from its parent.
    public static KVNodeDefinition InheritingValues { get; } = Build(inheritValues: true);

    public static KVNodeDefinition InheritingItems { get; } = Build(inheritItems: true);

    // With reactions that remove, reset, replace, add and clear while the edit that triggered them is still running.
    public static KVNodeDefinition Reacting { get; } = Build(react: true);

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

    // The last digit of a title decides what the reaction does; likewise below.
    public void ReactToTitle(KVChangeContext<GraphRoot> change)
    {
        if (change.Kind != KVChangeKind.Value) return;
        if (this.Title?.EndsWith('3') == true) this.Clear();
        else if (this.Title?.EndsWith('5') == true && this.Items.FirstOrDefault() is { } first) this.Items.RemoveById(first.ItemId()!);
        else if (this.Title?.EndsWith('7') == true && this.Items.GetById("z") is null) this.Items.Create<GraphA>("z");
        else if (this.Title?.EndsWith('9') == true) this.Discard("Items/x");
    }

    private static KVNodeDefinition Build(bool inheritValues = false, bool inheritItems = false, bool react = false)
    {
        var root = new KVBindBuilder<GraphRoot>();
        if (react) root.OnChange(path => path.Field(x => x.Title), x => x.ReactToTitle);

        root.Field(x => x.Title);
        root.Field(x => x.Tags, field => DeclareIf(inheritValues, () => field.Inherited()));
        root.Field(x => x.Sizes);
        root.FieldGroup(x => x.Frame, frame => frame.Field(x => x.Width), options => DeclareIf(inheritValues, () => options.Inherited()));
        root.Collection(x => x.Items, items =>
        {
            DeclareIf(inheritItems, () => items.Inherited());
            items.Item<GraphA>("A", a =>
            {
                a.Field(x => x.Name);
                if (react) a.OnChange(path => path.Field(x => x.Name), x => x.ReactToName);
                a.FieldGroup(x => x.Frame, frame => frame.Field(x => x.Width));
                a.NestedNode(x => x.Detail, detail => detail
                    .Bind<GraphLeaf>("LEAF", leaf =>
                    {
                        if (react) leaf.OnChange(path => path.Field(x => x.Text), x => x.ReactToText);
                        leaf.Field(x => x.Text, field => DeclareIf(react, () => field.Default("born")));
                    })
                    .Bind<GraphBox>("BOX", box => box.Collection(x => x.Things, things => things.Item<GraphThing>(thing => thing.Field(x => x.Text)))));
            });
            items.Item<GraphB>("B", b =>
            {
                b.Field(x => x.Name);
                if (react) b.OnChange(path => path.Field(x => x.Count), x => x.ReactToCount);
                b.Field(x => x.Count, field => DeclareIf(react, () => field.Default(1)));
            });
        });
        return root.Build();

        static void DeclareIf(bool condition, Action declare)
        {
            if (condition) declare();
        }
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

    public void ReactToName(KVChangeContext<GraphA> change)
    {
        if (change.Kind != KVChangeKind.Value) return;
        if (this.Name?.EndsWith('1') == true) ((KVCollectionNodeBase)this.Parent!).RemoveById(this.ItemId()!);
        else if (this.Name?.EndsWith('2') == true) this.Reset();
        else if (this.Name?.EndsWith('3') == true) this.Detail = null;
        else if (this.Name?.EndsWith('4') == true) this.Detail = new GraphLeaf();
    }
}

public partial class GraphB : GraphItem
{
    [KVBind("Count")]
    public partial int? Count { get; set; }

    // Count has a default, so this also runs while the item is being created or reset.
    public void ReactToCount(KVChangeContext<GraphB> change)
    {
        var items = (KVCollectionNodeBase)this.Parent!;
        var root = (GraphRoot)items.Parent!;
        if (change.Kind != KVChangeKind.Value) return;
        if (root.Title?.EndsWith('1') == true) items.RemoveById(this.ItemId()!);
        else if (root.Title?.EndsWith('2') == true) root.Clear();
    }
}

public abstract class GraphDetail : KVNestedNode;

public partial class GraphLeaf : GraphDetail
{
    [KVBind("Text")]
    public partial string? Text { get; set; }

    // Text has a default, so this also runs while the leaf is being put into its slot.
    public void ReactToText(KVChangeContext<GraphLeaf> change)
    {
        if (change.Kind == KVChangeKind.Value && this.Parent is GraphA { Name: { } name } item && name.EndsWith('6')) item.SetDetail(null);
    }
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
