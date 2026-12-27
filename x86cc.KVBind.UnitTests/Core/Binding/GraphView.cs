using System.Globalization;
using x86cc.KVBind.Core;

namespace x86cc.KVBind.UnitTests.Core.Binding;

// The model of ObjectGraphModel.cs as its objects show it.
internal static class GraphView
{
    // Every object of the graph, with its path.
    public static Dictionary<object, string> Live(GraphRoot root)
    {
        var live = new Dictionary<object, string>(ReferenceEqualityComparer.Instance) { [root] = string.Empty, [root.Frame] = "Frame", [root.Items] = "Items" };
        foreach (var item in root.Items)
        {
            var path = $"Items/{item.ItemId()}";
            live[item] = path;
            if (item is not GraphA a) continue;
            live[a.Frame] = $"{path}/Frame";
            if (a.Detail is null) continue;
            live[a.Detail] = $"{path}/Detail";
            if (a.Detail is not GraphBox box) continue;
            live[box.Things] = $"{path}/Detail/Things";
            foreach (var thing in box.Things) live[thing] = $"{path}/Detail/Things/{thing.ItemId()}";
        }

        return live;
    }

    // What the objects show, by path, without what is empty.
    public static SortedDictionary<string, string> Shown(GraphRoot root)
    {
        var shown = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Add(string path, object? value)
        {
            if (value is not null) shown[path] = Convert.ToString(value, CultureInfo.InvariantCulture)!;
        }

        void AddIds(string path, IReadOnlyList<string> ids) => Add($"{path}/$items", ids.Count == 0 ? null : string.Join(',', ids));

        foreach (var (node, path) in Live(root))
        {
            switch (node)
            {
                case GraphRoot x:
                    Add("Title", x.Title);
                    Add("Tags", x.Tags is null ? null : string.Join(',', x.Tags));
                    Add("Sizes", x.Sizes is null ? null : string.Join(',', x.Sizes));
                    break;
                case GraphFrame x: Add($"{path}/Width", x.Width); break;
                case KVCollectionNodeBase x: AddIds(path, x.GetActiveItemIds()); break;
                case GraphItem x:
                    Add($"{path}/$type", x.ItemType());
                    Add($"{path}/Name", x.Name);
                    if (x is GraphB b) Add($"{path}/Count", b.Count);
                    break;
                case GraphThing x:
                    Add($"{path}/$type", x.ItemType());
                    Add($"{path}/Text", x.Text);
                    break;
                case GraphDetail x:
                    Add($"{path}/$type", x.ItemType());
                    if (x is GraphLeaf leaf) Add($"{path}/Text", leaf.Text);
                    break;
            }
        }

        return shown;
    }
}
