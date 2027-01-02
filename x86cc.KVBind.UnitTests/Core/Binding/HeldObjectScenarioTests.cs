using System.Globalization;
using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Binding;

// Code keeps objects and lists it once read and goes on using them while the graph changes. At random, every object
// ever seen is used again, and after each use:
//   - an object that is still in the graph works, one that is not throws;
//   - an edit changes the path it is for, and nothing else;
//   - an edit that throws changes nothing;
//   - the loaded snapshot does not change;
//   - what a child inherits is always what its parent has, and never enters its draft;
//   - the commit holds exactly what the graph shows, and the reopened draft shows the same.
public class HeldObjectScenarioTests
{
    private const int Steps = 60;

    private static readonly string[] Ids = ["x", "y", "z"];

    private static readonly int Runs = int.Parse(Environment.GetEnvironmentVariable("KVBIND_SCENARIO_RUNS") ?? "40", CultureInfo.InvariantCulture);

    public static TheoryData<int, string> Blocks
    {
        get
        {
            var blocks = new TheoryData<int, string>();
            foreach (var inherited in new[] { "nothing", "values", "items", "nothing, with reactions" })
            {
                for (var block = 0; block < 5; block++) blocks.Add(block, inherited);
            }

            return blocks;
        }
    }

    [Theory]
    [MemberData(nameof(Blocks))]
    public void ObjectsHeldWhileTheGraphChanges_WorkOrThrow_AndNeverDamageData(int block, string inherited)
    {
        for (var run = 0; run < Runs; run++)
        {
            var seed = (block * 100_000) + run;
            new Scenario(seed, inherited).Run().Should().BeNull("seed {0}, inheriting {1}, must keep the rules", seed, inherited);
        }
    }

    // What an edit is: the object it uses, the paths it may change, whether it may be rejected although the object is
    // in the graph, and what must be true afterwards.
    private sealed record Edit(string Name, object Target, string[] Paths, Action Apply, bool MayThrow = false, Func<bool>? Took = null);

    private sealed class Scenario(int seed, string inherited)
    {
        private readonly KVNodeDefinition definition = inherited switch
        {
            "values" => GraphRoot.InheritingValues,
            "items" => GraphRoot.InheritingItems,
            "nothing, with reactions" => GraphRoot.Reacting,
            _ => GraphRoot.Definition,
        };

        private readonly string[] inheritedPaths = inherited switch
        {
            "values" => ["Tags", "Frame"],
            "items" => ["Items"],
            _ => [],
        };

        private readonly Random random = new(seed);
        private readonly List<object> held = [];
        private readonly List<string> story = [];
        private readonly KVSnapshot snapshot = new();
        private GraphRoot root = null!;
        private KVSnapshot parent = new();
        private string parentText = string.Empty;
        private SortedDictionary<string, string> parentShown = [];
        private int counter;

        // The loaded snapshot as text: its copies share their values with it, so they would change along with it.
        private string loaded = string.Empty;
        private string[] givenTags = [];
        private List<int> givenSizes = [];

        // They change more than the edit itself, and may undo it; every other rule holds.
        private bool HasReactions => ReferenceEquals(this.definition, GraphRoot.Reacting);

        private bool IsChild => this.root.Model.Overlay.IsMarkedChild;

        public string? Run()
        {
            if (this.inheritedPaths.Length > 0)
            {
                this.ChangeParent();
                var marked = KVOverlay.Create(new KVSnapshot(), "user");
                marked.MarkAsChild();
                this.snapshot.Apply(marked.ToCommit(DateTimeOffset.UnixEpoch));
            }

            this.Open();
            for (var step = 0; step < Steps; step++)
            {
                if (this.random.Next(15) == 0) this.Commit();
                if ((this.ChangeHeldLists() ?? this.Step()) is { } error)
                    return $"{error}\n  {string.Join("\n  ", this.story)}";
            }

            return null;
        }

        private void Open()
        {
            this.root = this.Bind(KVOverlay.Create(this.snapshot.Clone(), "user"));
            this.held.Clear();
            this.loaded = KVText.Of(this.snapshot.Data).ToString();
        }

        private GraphRoot Bind(KVOverlay overlay) =>
            KVRootNode.Create<GraphRoot>(overlay, this.definition, overlay.IsMarkedChild ? this.parent : null);

        // The next version of the parent: another value everywhere, and other items.
        private void ChangeParent()
        {
            var version = this.counter++;
            var source = KVRootNode.Create<GraphRoot>(KVOverlay.Create(new KVSnapshot(), "parent"), GraphRoot.Definition);
            source.Tags = [$"parent {version}", "b"];
            source.Frame.Width = 1000 + version;
            var x = source.Items.Create<GraphA>("x");
            x.Name = $"parent {version}";
            x.SetDetail(new GraphBox());
            ((GraphBox)x.Detail!).Things.Create("z").Text = $"parent {version}";
            if (this.random.Next(2) == 0) source.Items.Create<GraphB>("y").Count = version;
            this.parent = new KVSnapshot();
            this.parent.Apply(source.CommitAnything(DateTimeOffset.UnixEpoch));
            this.parentText = KVText.Of(this.parent.Data).ToString();
            this.parentShown = this.InheritedPart(GraphView.Shown(source));
        }

        private bool IsInherited(string path) => this.inheritedPaths.Any(inheritedPath => KVPath.IsSameOrDescendant(path, inheritedPath));

        private SortedDictionary<string, string> InheritedPart(SortedDictionary<string, string> shown) =>
            new(shown.Where(entry => this.IsInherited(entry.Key)).ToDictionary(StringComparer.Ordinal), StringComparer.Ordinal);

        private void Commit()
        {
            this.snapshot.Apply(this.root.CommitAnything(DateTimeOffset.UnixEpoch));
            if (this.inheritedPaths.Length > 0 && this.random.Next(2) == 0) this.ChangeParent();
            this.Open();
            this.story.Add("commit, open again");
        }

        private string? Step()
        {
            var live = GraphView.Live(this.root);
            foreach (var item in live.Keys.Where(item => !this.held.Contains(item, ReferenceEqualityComparer.Instance))) this.held.Add(item);

            var edit = this.EditFor(this.held[this.random.Next(this.held.Count)], live);
            var isLive = live.ContainsKey(edit.Target);
            var isReadOnly = this.IsChild && edit.Paths.Any(this.IsInherited);
            this.story.Add($"{edit.Name} on {(isLive ? live[edit.Target] : "an object that is gone")}");

            var before = GraphView.Shown(this.root);
            var draft = KVText.Of(this.root.Model.Overlay.Changes).ToString();
            Exception? thrown = null;
            try
            {
                edit.Apply();
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
            {
                thrown = exception;
            }

            var after = GraphView.Shown(this.root);
            if (!isLive && thrown is null) return "an object that is gone was used without an error";
            if (isLive && thrown is not null && !edit.MayThrow && !isReadOnly) return $"a valid edit threw: {thrown.Message}";
            if (thrown is not null && KVText.Of(this.root.Model.Overlay.Changes).ToString() != draft) return $"a rejected edit changed the draft ({thrown.Message})";

            var changed = before.Keys.Union(after.Keys, StringComparer.Ordinal)
                .Where(path => !string.Equals(before.GetValueOrDefault(path), after.GetValueOrDefault(path), StringComparison.Ordinal)).ToList();
            if (thrown is not null && changed.Count > 0) return $"a rejected edit changed {string.Join(", ", changed)} ({thrown.Message})";
            if (!this.HasReactions && changed.Find(path => !edit.Paths.Any(allowed => KVPath.IsSameOrDescendant(path, allowed))) is { } stray) return $"the edit also changed {stray}";
            if (thrown is null && !isReadOnly && !this.HasReactions && edit.Took?.Invoke() == false) return "the edit had no effect";

            return this.CheckStored(after);
        }

        private string? CheckStored(SortedDictionary<string, string> shown)
        {
            var overlay = this.root.Model.Overlay;
            if (this.IsChild)
            {
                if (KVText.Of(this.parent.Data).ToString() != this.parentText) return "the parent changed";
                if (!this.InheritedPart(shown).SequenceEqual(this.parentShown)) return "the child does not show what its parent has";
                if (overlay.Changes.Keys.FirstOrDefault(this.IsInherited) is { } own) return $"the draft holds inherited data at {own}";
                if (this.root.GetAllChanges().Changes.FirstOrDefault(change => this.IsInherited(change.Path)) is { } reported) return $"{reported.Path} is inherited, but reported as a change";
            }

            if (KVText.Of(overlay.Snapshot.Data).ToString() != this.loaded) return "the loaded snapshot changed";

            var reopened = KVOverlay.Create(this.snapshot.Clone(), "user");
            reopened.Changes = new KVDictionary(overlay.Changes);
            if (!GraphView.Shown(this.Bind(reopened)).SequenceEqual(shown)) return "the reopened draft shows something else";

            var target = this.snapshot.Clone();
            target.Apply(this.root.CommitAnything(DateTimeOffset.UnixEpoch));
            var stored = target.Data.Where(entry => entry.Key[0] != '$' && entry.Value.Value is not null and not string[] { Length: 0 }).Select(entry => entry.Key).Order(StringComparer.Ordinal).ToList();
            var expected = shown.Keys.Where(path => !this.IsChild || !this.IsInherited(path)).ToList();
            return stored.SequenceEqual(expected, StringComparer.Ordinal)
                ? null
                : $"the commit does not hold what the graph shows; only stored: {string.Join(", ", stored.Except(expected, StringComparer.Ordinal))}; only shown: {string.Join(", ", expected.Except(stored, StringComparer.Ordinal))}";
        }

        // Lists a field returned or was given belong to the caller: changing them must reach nothing.
        private string? ChangeHeldLists()
        {
            var before = GraphView.Shown(this.root);
            if (this.root.Tags is { Length: > 0 } tags) tags[0] = "not assigned";
            if (this.givenTags.Length > 0) this.givenTags[0] = "changed later";
            this.root.Sizes?.Add(-1);
            this.givenSizes.Add(-2);
            return GraphView.Shown(this.root).SequenceEqual(before) ? null : "changing a list that was read or assigned changed the draft";
        }

        private Edit EditFor(object target, Dictionary<object, string> live)
        {
            var path = live.GetValueOrDefault(target, "?");
            string At(string name) => KVPath.Combine(path, name);
            var text = this.random.Next(6) == 0 ? null : $"v{this.counter++}";
            var number = this.random.Next(6) == 0 ? (int?)null : this.counter++;
            switch (target)
            {
                case GraphRoot node: return this.RootEdit(node, text);
                case GraphFrame node: return new Edit($"Width = {number}", node, [At("Width")], () => node.Width = number, Took: () => node.Width == number);
                case GraphThing node:
                    return this.random.Next(4) == 0
                        ? new Edit("Reset", node, [path], node.Reset, Took: () => node.Text is null)
                        : new Edit($"Text = {text}", node, [At("Text")], () => node.Text = text, Took: () => node.Text == text);
                case GraphLeaf node:
                    return this.random.Next(4) == 0
                        ? new Edit("Reset", node, [path], node.Reset, Took: () => node.Text is null)
                        : new Edit($"Text = {text}", node, [At("Text")], () => node.Text = text, Took: () => node.Text == text);
                case GraphBox node: return new Edit("Reset", node, [path], node.Reset, Took: () => !node.Things.Any());
                case KVCollectionNode<GraphThing> things: return this.CollectionEdit(things, path, live, id => things.Create(id));
                case KVCollectionNode<GraphItem> items:
                    return this.CollectionEdit(items, path, live, id => items.Create(id, this.random.Next(3) == 0 ? "B" : "A"));
                case GraphA node when this.random.Next(2) == 0: return this.DetailEdit(node, path, live);
                case GraphB node when this.random.Next(2) == 0:
                    return new Edit($"Count = {number}", node, [At("Count")], () => node.Count = number, Took: () => node.Count == number);
                case GraphItem node:
                    return this.random.Next(5) == 0
                        ? new Edit("Reset", node, [path], node.Reset, Took: () => node.Name is null)
                        : new Edit($"Name = {text}", node, [At("Name")], () => node.Name = text, Took: () => node.Name == text);
                default: throw new InvalidOperationException(target.GetType().Name);
            }
        }

        private Edit RootEdit(GraphRoot node, string? text)
        {
            var id = Ids[this.random.Next(Ids.Length)];
            if (this.IsChild && this.random.Next(10) == 0) return new Edit("Detach", node, [], node.Detach, Took: () => !this.IsChild);

            switch (this.random.Next(7))
            {
                case 0: return new Edit("Clear", node, [string.Empty], node.Clear, Took: () => !node.Model.Overlay.HasChanges);
                case 1: return new Edit($"Discard {id}", node, [$"Items/{id}", "Items/$items"], () => node.Discard($"Items/{id}"));
                case 2:
                    var tags = node.Tags ?? [];
                    string[] expected = [text ?? "t", .. tags];
                    return new Edit($"Tags with {expected[0]} first", node, ["Tags"], () => node.Tags = this.givenTags = expected, Took: () => node.Tags!.SequenceEqual(expected));
                case 3:
                    // The usual way to edit a list: read it, change it, assign it.
                    var sizes = node.Sizes ?? [];
                    sizes.Add(this.counter++);
                    return new Edit("Sizes changed in place and assigned", node, ["Sizes"], () => node.Sizes = this.givenSizes = sizes, Took: () => node.Sizes!.SequenceEqual(sizes));
                default: return new Edit($"Title = {text}", node, ["Title"], () => node.Title = text, Took: () => node.Title == text);
            }
        }

        private Edit CollectionEdit(KVCollectionNodeBase items, string path, Dictionary<object, string> live, Action<string> create)
        {
            var id = Ids[this.random.Next(Ids.Length)];
            var ids = live.ContainsKey(items) ? items.GetActiveItemIds().ToList() : [];
            var exists = ids.Contains(id, StringComparer.Ordinal);
            var order = KVPath.Combine(path, "$items");
            var own = KVPath.Combine(path, id);
            switch (this.random.Next(4))
            {
                case 0: return new Edit($"RemoveById {id}", items, [own, order], () => items.RemoveById(id), Took: () => !items.GetActiveItemIds().Contains(id, StringComparer.Ordinal));
                case 1:
                    var index = this.random.Next(-1, 3);
                    var valid = index >= 0 && index < ids.Count;
                    return new Edit($"MoveById {id} to {index}", items, [order], () => items.MoveById(id, index), MayThrow: exists && !valid, Took: () => !exists || items.GetActiveItemIds()[index] == id);
                default: return new Edit($"Create {id}", items, [own, order], () => create(id), MayThrow: exists, Took: () => items.GetActiveItemIds()[^1] == id);
            }
        }

        private Edit DetailEdit(GraphA node, string path, Dictionary<object, string> live)
        {
            var slot = KVPath.Combine(path, "Detail");
            switch (this.random.Next(5))
            {
                case 0: return new Edit("Detail = null", node, [slot], () => node.SetDetail(null), Took: () => node.Detail is null);
                case 1: return new Edit("Detail = new box", node, [slot], () => node.SetDetail(new GraphBox()), Took: () => node.Detail is GraphBox box && !box.Things.Any());
                default:
                    // One seen before: its own (no change), one of another item (rejected), or one that is gone (used as new).
                    var details = this.held.OfType<GraphDetail>().ToList();
                    if (this.random.Next(3) == 0 || details.Count == 0)
                        return new Edit("Detail = new leaf", node, [slot], () => node.SetDetail(new GraphLeaf()), Took: () => node.Detail is GraphLeaf { Text: null });

                    var detail = details[this.random.Next(details.Count)];
                    var where = live.GetValueOrDefault(detail);
                    return new Edit(
                        $"Detail = the one {(where is null ? "that is gone" : $"at {where}")}",
                        node,
                        where == slot ? [] : [slot],
                        () => node.SetDetail(detail),
                        MayThrow: where is not null && where != slot,
                        Took: () => ReferenceEquals(node.Detail, detail));
            }
        }
    }
}
