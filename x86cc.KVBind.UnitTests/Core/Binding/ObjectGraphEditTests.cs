using System.Globalization;
using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Binding;

// Editing through the objects: root.Title = ..., root.Items.Create(...), item.Detail = ...
public class ObjectGraphEditTests
{
    private static readonly string[] Ids = ["x", "y"];

    // How many edits in a row; one more takes about four times as long.
    private static readonly int Edits = int.Parse(Environment.GetEnvironmentVariable("KVBIND_EXHAUSTIVE_EDITS") ?? "3", CultureInfo.InvariantCulture);

    [Fact]
    public void AnEditingSession_StoresAndReportsEveryEdit()
    {
        var root = Open(Committed());

        root.Title = "new title";
        root.Tags = ["b", "c"];
        root.Frame.Width = 10;
        var x = (GraphA)root.Items.GetById("x")!;
        x.Name = "renamed";
        x.Frame.Width = null;
        var box = (GraphBox)x.Detail!;
        box.Things.GetById("z")!.Text = "edited";
        box.Things.Create("new").Text = "added";
        root.Items.RemoveById("y");
        var added = root.Items.Create<GraphA>("a");
        added.SetDetail(new GraphLeaf());
        ((GraphLeaf)added.Detail!).Text = "leaf";
        root.Items.MoveById("a", 0);

        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            Frame/Width: 10
            Items/$items: ["a","x"]
            Items/a/$type: "A"
            Items/a/Detail/$type: "LEAF"
            Items/a/Detail/Text: "leaf"
            Items/x/Detail/Things/$items: ["z","new"]
            Items/x/Detail/Things/new/$type: "GraphThing"
            Items/x/Detail/Things/new/Text: "added"
            Items/x/Detail/Things/z/Text: "edited"
            Items/x/Frame/Width: null
            Items/x/Name: "renamed"
            Items/y: (deleted)
            Tags: ["b","c"]
            Title: "new title"
            """);
        InlineSnapshot.Validate(KVText.Of(root.GetAllChanges().Changes), """
            + Frame/Width
            + Items/a
            + Items/x/Detail/Things/new
            ~ Items/x/Detail/Things/z/Text
            ~ Items/x/Frame/Width
            ~ Items/x/Name
            - Items/y
            ~ Tags
            ~ Title
            """);
    }

    [Fact]
    public void AssigningItsOwnNestedNodeAgain_IsNoEdit()
    {
        var root = Open(Committed());
        var x = (GraphA)root.Items.GetById("x")!;
        var detail = x.Detail;

        x.SetDetail(detail);

        x.Detail.Should().BeSameAs(detail);
        root.Model.Overlay.HasChanges.Should().BeFalse();
    }

    [Fact]
    public void AssigningTheNestedNodeOfAnotherItem_IsRejected_AndBothKeepTheirs()
    {
        var root = Open(Committed());
        var x = (GraphA)root.Items.GetById("x")!;
        var other = root.Items.Create<GraphA>("other");
        other.SetDetail(new GraphLeaf());
        ((GraphLeaf)other.Detail!).Text = "kept";
        var before = KVText.Of(root.Model.Overlay.Changes).ToString();

        var act = () => other.SetDetail(x.Detail);

        act.Should().Throw<InvalidOperationException>().WithMessage("'GraphBox' is already bound to a different context. *");
        KVText.Of(root.Model.Overlay.Changes).ToString().Should().Be(before);
        ((GraphLeaf)other.Detail).Text.Should().Be("kept");
    }

    [Fact]
    public void MovingItems_ReordersThem_OrChangesNothing()
    {
        var root = Open(new KVSnapshot());
        foreach (var id in new[] { "a", "b", "c", "d" }) root.Items.Create<GraphB>(id);
        var log = new List<string>();
        void Move(string id, int index)
        {
            string result;
            try
            {
                result = root.Items.MoveById(id, index).ToString();
            }
            catch (ArgumentOutOfRangeException)
            {
                result = "out of range";
            }

            log.Add($"{id} to {index}: {result} | {string.Join(' ', root.Items.GetActiveItemIds())} | {string.Join(' ', root.Items.Select(item => item.ItemId()))}");
        }

        Move("d", 0);
        Move("d", 3);
        Move("b", 2);
        Move("b", 2);
        Move("missing", 0);
        Move("a", -1);
        Move("a", 4);

        InlineSnapshot.Validate(new SnapshotText(string.Join('\n', log)), """
            d to 0: True | d a b c | d a b c
            d to 3: True | a b c d | a b c d
            b to 2: True | a c b d | a c b d
            b to 2: True | a c b d | a c b d
            missing to 0: False | a c b d | a c b d
            a to -1: out of range | a c b d | a c b d
            a to 4: out of range | a c b d | a c b d
            """);
    }

    // Not random: every edit, in every state that a few edits can reach, made through the objects and as a patch.
    [Fact]
    public void EveryEditThroughObjects_StoresAndReportsWhatItsPatchDoes()
    {
        var committed = Committed();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        List<(KVDictionary Changes, string Story)> states = [(new KVDictionary(), string.Empty)];
        var differences = new List<string>();
        for (var depth = 0; depth < Edits; depth++)
        {
            var next = new List<(KVDictionary Changes, string Story)>();
            foreach (var (changes, story) in states)
            {
                foreach (var (name, code, patch) in EditsFor(Open(committed, changes)))
                {
                    var edited = Open(committed, changes);
                    code(edited);
                    var patched = Open(committed, changes);
                    patched.Patch(patch);
                    var result = Describe(edited);
                    if (result != Describe(patched)) differences.Add($"{story}{name}\n--- objects\n{result}\n--- patch\n{Describe(patched)}");
                    if (seen.Add(result)) next.Add((edited.Model.Overlay.Changes, $"{story}{name}, "));
                }
            }

            states = next;
        }

        differences.Should().BeEmpty();
        seen.Count.Should().BeGreaterThan(100);
    }

    private static string Describe(GraphRoot root) =>
        $"{KVText.Of(root.Model.Overlay.Changes)}\n{KVText.Of(root.GetAllChanges().Changes)}\n{string.Join('\n', GraphView.Shown(root))}";

    private static List<(string Name, Action<GraphRoot> Code, KVPatchOperation Patch)> EditsFor(GraphRoot root)
    {
        var edits = new List<(string Name, Action<GraphRoot> Code, KVPatchOperation Patch)>();
        void Add(string name, Action<GraphRoot> code, KVPatchOperation patch) => edits.Add((name, code, patch));

        Add("Title = 1", x => x.Title = "1", KVPatchOperation.Set("/Title", "1"));
        Add("Title = as committed", x => x.Title = "0", KVPatchOperation.Set("/Title", "0"));
        Add("Title = null", x => x.Title = null, KVPatchOperation.Set("/Title", null));
        Add("Tags = b c", x => x.Tags = ["b", "c"], KVPatchOperation.Set("/Tags", new[] { "b", "c" }));
        Add("Tags = as committed", x => x.Tags = ["a", "b"], KVPatchOperation.Set("/Tags", new[] { "a", "b" }));
        Add("Width = 5", x => x.Frame.Width = 5, KVPatchOperation.Set("/Frame/Width", 5));
        foreach (var id in Ids)
        {
            var path = $"/Items/{id}";
            if (root.Items.GetById(id) is not { } item)
            {
                Add($"create A {id}", x => x.Items.Create<GraphA>(id), KVPatchOperation.Add("/Items", new KVAddPatchPayload(id, "A")));
                Add($"create B {id}", x => x.Items.Create<GraphB>(id), KVPatchOperation.Add("/Items", new KVAddPatchPayload(id, "B")));
                continue;
            }

            Add($"remove {id}", x => x.Items.RemoveById(id), KVPatchOperation.Remove(path));
            Add($"move {id}", x => x.Items.MoveById(id, 0), KVPatchOperation.Move(path, 0));
            Add($"reset {id}", x => x.Items.GetById(id)!.Reset(), KVPatchOperation.Reset(path));
            Add($"discard {id}", x => x.Discard(path), KVPatchOperation.Discard(path));
            Add($"name {id}", x => x.Items.GetById(id)!.Name = "1", KVPatchOperation.Set($"{path}/Name", "1"));
            if (item is GraphB) Add($"count {id}", x => ((GraphB)x.Items.GetById(id)!).Count = 5, KVPatchOperation.Set($"{path}/Count", 5));
            if (item is GraphA a) AddDetailEdits(a, id, $"{path}/Detail");
        }

        return edits;

        void AddDetailEdits(GraphA item, string id, string path)
        {
            GraphA In(GraphRoot x) => (GraphA)x.Items.GetById(id)!;
            Add($"width {id}", x => In(x).Frame.Width = 5, KVPatchOperation.Set($"/Items/{id}/Frame/Width", 5));
            Add($"new leaf {id}", x => In(x).SetDetail(new GraphLeaf()), KVPatchOperation.Init(path, "LEAF"));
            Add($"new box {id}", x => In(x).SetDetail(new GraphBox()), KVPatchOperation.Init(path, "BOX"));
            if (item.Detail is null) return;
            Add($"drop {id}", x => In(x).SetDetail(null), KVPatchOperation.Drop(path));
            if (item.Detail is GraphLeaf) Add($"text {id}", x => ((GraphLeaf)In(x).Detail!).Text = "1", KVPatchOperation.Set($"{path}/Text", "1"));
            if (item.Detail is not GraphBox box) return;
            KVCollectionNode<GraphThing> Things(GraphRoot x) => ((GraphBox)In(x).Detail!).Things;
            if (box.Things.GetById("z") is null)
            {
                Add($"create {id} z", x => Things(x).Create("z"), KVPatchOperation.Add($"{path}/Things", new KVAddPatchPayload("z")));
                return;
            }

            Add($"remove {id} z", x => Things(x).RemoveById("z"), KVPatchOperation.Remove($"{path}/Things/z"));
            Add($"text {id} z", x => Things(x).GetById("z")!.Text = "1", KVPatchOperation.Set($"{path}/Things/z/Text", "1"));
        }
    }

    private static GraphRoot Open(KVSnapshot snapshot, KVDictionary? changes = null)
    {
        var overlay = KVOverlay.Create(snapshot.Clone(), "user");
        if (changes is not null) overlay.Changes = new KVDictionary(changes);
        return KVRootNode.Create<GraphRoot>(overlay, GraphRoot.Definition);
    }

    private static KVSnapshot Committed()
    {
        var root = Open(new KVSnapshot());
        root.Title = "0";
        root.Tags = ["a", "b"];
        var x = root.Items.Create<GraphA>("x");
        x.Name = "0";
        x.Frame.Width = 1;
        x.SetDetail(new GraphBox());
        ((GraphBox)x.Detail!).Things.Create("z").Text = "0";
        var y = root.Items.Create<GraphB>("y");
        y.Name = "0";
        y.Count = 0;
        var snapshot = new KVSnapshot();
        snapshot.Apply(root.CreateCommit(DateTimeOffset.UnixEpoch));
        return snapshot;
    }
}
