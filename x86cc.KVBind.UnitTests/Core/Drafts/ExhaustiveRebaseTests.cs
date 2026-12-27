using System.Collections.Concurrent;
using System.Globalization;
using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Drafts;

// Not random: on a tiny model, every draft that a few edits can reach is rebased over every upstream change that a
// few edits can reach, with every combination of choices. The model has one of each thing a rebase treats
// differently: a value, a list, items of two types under two ids, a nested node of two types, a collection in it.
// A failure names the shortest edits that cause it. KVBIND_EXHAUSTIVE_EDITS=3 looks one edit further (minutes).
public class ExhaustiveRebaseTests
{
    // With more entries than this only "all mine", "all theirs" and the two alternations are tried.
    private const int EntriesInEveryCombination = 4;

    private static readonly KVNodeDefinition Definition = BuildDefinition();

    private static readonly int Edits = int.Parse(Environment.GetEnvironmentVariable("KVBIND_EXHAUSTIVE_EDITS") ?? "2", CultureInfo.InvariantCulture);

    public static TheoryData<string> Bases => ["full", "leaf", "empty"];

    [Theory]
    [MemberData(nameof(Bases))]
    public void EveryDraft_OverEveryUpstreamChange_WithEveryChoice_GivesWhatWasChosen(string start)
    {
        var committed = Committed(start);
        var before = DraftScenarios.View(committed);
        var drafts = Reachable(committed);
        var upstream = drafts.Select(state => Upstream(committed, state)).ToList();
        var failures = new ConcurrentBag<(int Edits, string Story)>();
        var rebases = 0L;

        Parallel.ForEach(drafts, draft =>
        {
            foreach (var (state, commit, target, theirs) in upstream)
            {
                var combinations = 1;
                for (var combination = 0; combination < combinations; combination++)
                {
                    var asked = 0;
                    var error = RebaseScenarios.Rebase(
                        Overlay(committed, draft.Changes), before, target, theirs, [commit], Ask, out var result);
                    KVConflictResolution Ask(KVConflict entry, int index)
                    {
                        asked = index;
                        return Choice(entry, index, combination);
                    }

                    if (combination == 0 && asked > 0) combinations = asked < EntriesInEveryCombination ? 1 << (asked + 1) : 4;
                    else if (combination == 0) combinations = 2;

                    error ??= MixedTypes(result);
                    Interlocked.Increment(ref rebases);
                    if (error is not null) failures.Add((draft.Edits.Length + state.Edits.Length, $"{error}\n  mine:   {string.Join(", ", draft.Edits)}\n  theirs: {string.Join(", ", state.Edits)}"));
                }
            }
        });

        Report(failures, $"{drafts.Count} drafts over {upstream.Count} upstream changes, {rebases} rebases");
    }

    // Who rebases over whom must not matter for the data: A over B keeping A is B over A taking theirs. Left out are
    // edits that enter the committed value again: in one's own draft that is an edit like any other (it is listed and
    // committed), while of upstream's commits only the difference they make counts.
    [Theory]
    [MemberData(nameof(Bases))]
    public void SwappingTheUsersAndTheirChoices_GivesTheSameData(string start)
    {
        var committed = Committed(start);
        var before = DraftScenarios.View(committed);
        var states = Reachable(committed)
            .Where(state => !state.Changes.Any(change => change.Value.Equals(before.GetValueOrDefault(change.Key))))
            .Select(state => Upstream(committed, state))
            .ToList();
        var failures = new ConcurrentBag<(int Edits, string Story)>();

        Parallel.For(0, states.Count, first =>
        {
            for (var second = 0; second < states.Count; second++)
            {
                var (a, b) = (states[first], states[second]);
                RebaseScenarios.Rebase(Overlay(committed, a.State.Changes), before, b.Target, b.View, [b.Commit], (entry, _) => entry.IsIncoming ? KVConflictResolution.Theirs : KVConflictResolution.Ours, out var kept);
                RebaseScenarios.Rebase(Overlay(committed, b.State.Changes), before, a.Target, a.View, [a.Commit], (_, _) => KVConflictResolution.Theirs, out var taken);
                if (Different(kept, taken) is { } path)
                {
                    failures.Add((a.State.Edits.Length + b.State.Edits.Length, $"{path} differs\n  A: {string.Join(", ", a.State.Edits)}\n  B: {string.Join(", ", b.State.Edits)}"));
                }
            }
        });

        Report(failures, $"{states.Count * states.Count} pairs");
    }

    // However upstream's edits are split over commits, together they are the difference to the target.
    [Theory]
    [MemberData(nameof(Bases))]
    public void EverySequenceOfCommits_FoldsIntoWhatTheTargetHolds(string start)
    {
        var committed = Committed(start);
        var failures = new ConcurrentBag<(int Edits, string Story)>();
        var sequences = 0L;

        void Extend(KVSnapshot target, KVCommit[] commits, string[] edits)
        {
            if (edits.Length > Edits) return;
            foreach (var (name, apply) in EditsFor(Open(target)))
            {
                var root = Open(target);
                apply(root);
                var commit = root.Model.Overlay.ToCommit(DateTimeOffset.UtcNow);
                var next = target.Clone();
                next.Apply(commit);
                KVCommit[] all = [.. commits, commit];
                string[] path = [.. edits, name];
                Interlocked.Increment(ref sequences);
                var folded = DraftScenarios.View(KVOverlay.FromCommits(committed, all));
                if (Different(folded, DraftScenarios.View(next)) is { } different) failures.Add((path.Length, $"{different} differs after {string.Join(", ", path)}"));
                else Extend(next, all, path);
            }
        }

        Extend(committed, [], []);
        Report(failures, $"{sequences} sequences of commits");
    }

    // A type change lists the whole new shape, also the values that both types share and that were entered again:
    // leaving them out would hide what the new node consists of.
    [Fact]
    public void AfterATypeChange_AValueEnteredAgain_IsListedInTheCommit()
    {
        var committed = Committed("full");
        var root = Open(committed);

        root.Patch(
            KVPatchOperation.Remove("/Items/y"),
            KVPatchOperation.Add("/Items", new KVAddPatchPayload("y", "A")),
            KVPatchOperation.Set("/Items/y/Name", "0"));

        committed.Data["Items/y/Name"].Value.Should().Be("0", "it is the name y already had");
        var commit = root.CreateCommit(DateTimeOffset.UtcNow);
        RebaseScenarios.Describe(commit.Changes).Should().Be("Items/$items=[x y], Items/y/$type=A, Items/y/Name=0, Items/y/Size=X");
    }

    // Every draft by itself: consistent, stored and read back unchanged, and committed as shown.
    [Theory]
    [MemberData(nameof(Bases))]
    public void EveryDraft_IsConsistent_StoredAndCommittedAsShown(string start)
    {
        var committed = Committed(start);
        var failures = new ConcurrentBag<(int Edits, string Story)>();
        var drafts = Reachable(committed);

        Parallel.ForEach(drafts, draft =>
        {
            var overlay = Overlay(committed, draft.Changes);
            var view = DraftScenarios.View(overlay);
            var after = committed.Clone();
            after.Apply(DraftScenarios.Stored(overlay.ToCommit(DateTimeOffset.UtcNow)));
            var root = KVRootNode.Create<TinyRoot>(Overlay(committed, draft.Changes), Definition);
            var error = RebaseScenarios.FindBrokenList(view) ?? MixedTypes(view);
            if (error is null && Different(DraftScenarios.View(after), view) is { } path) error = $"{path} is committed differently";
            if (error is null && Different(DraftScenarios.View(DraftScenarios.Reload(overlay)), view) is { } stored) error = $"{stored} is stored differently";
            if (error is null && !Changes(root.GetAllChanges().Changes).SequenceEqual(Changes(root.ComputeDeltas(string.Empty, isCollectionItem: false, changed: null).Flatten()), StringComparer.Ordinal)) error = "a change is not listed";
            if (error is not null) failures.Add((draft.Edits.Length, $"{error}: {string.Join(", ", draft.Edits)}"));
        });

        Report(failures, $"{drafts.Count} drafts");
    }

    private static IEnumerable<string> Changes(IEnumerable<KVChangeDelta> changes) => changes.Select(change => $"{change.ChangeType} {change.Path}");

    private static void Report(ConcurrentBag<(int Edits, string Story)> failures, string tried) =>
        failures.Count.Should().Be(0, "of {0}; the shortest:\n{1}", tried, string.Join("\n", failures.OrderBy(failure => failure.Edits).ThenBy(failure => failure.Story, StringComparer.Ordinal).Take(6).Select(failure => failure.Story)));

    private static KVConflictResolution Choice(KVConflict entry, int index, int combination)
    {
        var bit = index < EntriesInEveryCombination ? (combination >> index) & 1 : combination & 1;
        if (bit == 0) return KVConflictResolution.Ours;
        return entry.Kind == KVConflictKind.ElementMerge ? KVConflictResolution.Both : KVConflictResolution.Theirs;
    }

    // The first path that differs. The order of items and of merged lists is not data here, and a collection
    // without a list of items is an empty one.
    private static string? Different(Dictionary<string, KVValue> one, Dictionary<string, KVValue> other)
    {
        static bool SameElements(KVValue? a, KVValue? b) =>
            (a?.Value as string[] ?? []).Order(StringComparer.Ordinal).SequenceEqual((b?.Value as string[] ?? []).Order(StringComparer.Ordinal), StringComparer.Ordinal);

        return one.Keys.Union(other.Keys, StringComparer.Ordinal).FirstOrDefault(path =>
        {
            var (a, b) = (one.GetValueOrDefault(path), other.GetValueOrDefault(path));
            return path.EndsWith("$items", StringComparison.Ordinal) || (a?.Value is string[] && b?.Value is string[]) ? !SameElements(a, b) : !Equals(a, b);
        });
    }

    private static string? MixedTypes(Dictionary<string, KVValue> view)
    {
        foreach (var path in view.Keys)
        {
            var segments = path.Split('/');
            if (segments is not ["Items", _, _, ..]) continue;

            var item = $"{segments[0]}/{segments[1]}";
            var fits = view.GetValueOrDefault($"{item}/$type")?.Value switch
            {
                "A" => segments[2] is "$type" or "Name" || (segments[2] == "Detail" && view.GetValueOrDefault($"{item}/Detail/$type")?.Value switch
                {
                    "LEAF" => segments[3] is "$type" or "Text",
                    "BOX" => segments[3] is "$type" or "Things",
                    _ => false,
                }),
                "B" => segments[2] is "$type" or "Name" or "Size",
                _ => false,
            };
            if (!fits) return $"{path} does not belong to its type";
        }

        return null;
    }

    // Every distinct draft within the number of edits, with the shortest edits that lead to it.
    private static List<(KVDictionary Changes, string[] Edits)> Reachable(KVSnapshot committed)
    {
        var all = new List<(KVDictionary Changes, string[] Edits)> { (new KVDictionary(), []) };
        var known = new HashSet<string>(StringComparer.Ordinal) { string.Empty };
        for (var i = 0; i < all.Count && all[i].Edits.Length < Edits; i++)
        {
            foreach (var (name, apply) in EditsFor(KVRootNode.Create<TinyRoot>(Overlay(committed, all[i].Changes), Definition)))
            {
                var overlay = Overlay(committed, all[i].Changes);
                apply(KVRootNode.Create<TinyRoot>(overlay, Definition));
                if (known.Add(RebaseScenarios.Describe(overlay.Changes))) all.Add((new KVDictionary(overlay.Changes), [.. all[i].Edits, name]));
            }
        }

        return all;
    }

    private static List<(string Name, Action<TinyRoot> Apply)> EditsFor(TinyRoot root)
    {
        var edits = new List<(string Name, Action<TinyRoot> Apply)>();
        void Patch(KVPatchOperation operation, string name) => edits.Add((name, target => target.Patch(operation)));
        void Set(string path, object value) => Patch(KVPatchOperation.Set("/" + path, value), $"set {path} {(value is string[] list ? $"[{string.Join(' ', list)}]" : value)}");
        void On(string operation, string path) => Patch(new KVPatchOperation(operation, "/" + path), $"{operation} {path}");

        Set("Title", "1");
        Set("Title", "2");
        var tags = root.Tags ?? [];
        if (!tags.Contains("c", StringComparer.Ordinal)) Set("Tags", (string[])[.. tags, "c"]);
        if (!tags.Contains("d", StringComparer.Ordinal)) Set("Tags", (string[])["d", .. tags]);
        if (tags.Length > 0) Set("Tags", tags[1..]);
        if (tags.Length > 1) Set("Tags", (string[])[.. tags.Reverse()]);

        var ids = root.Items.GetActiveItemIds();
        foreach (var id in new[] { "x", "y" })
        {
            var path = $"Items/{id}";
            if (root.Items.GetById(id) is not { } item)
            {
                Patch(KVPatchOperation.Add("/Items", new KVAddPatchPayload(id, "A")), $"ADD {path} A");
                Patch(KVPatchOperation.Add("/Items", new KVAddPatchPayload(id, "B")), $"ADD {path} B");
                continue;
            }

            foreach (var operation in new[] { "REMOVE", "RESET", "DISCARD" }) On(operation, path);
            if (ids.Count > 1 && ids[0] != id) Patch(KVPatchOperation.Move("/" + path, 0), $"MOVE {path} first");
            Set($"{path}/Name", "1");
            Set($"{path}/Name", "2");
            if (item is TinyB) Set($"{path}/Size", 5);
            if (item is TinyA a) AddDetailEdits(a, $"{path}/Detail");
        }

        return edits;

        void AddDetailEdits(TinyA item, string path)
        {
            Patch(KVPatchOperation.Init("/" + path, "LEAF"), $"INIT {path} LEAF");
            Patch(KVPatchOperation.Init("/" + path, "BOX"), $"INIT {path} BOX");
            if (item.Detail is null) return;
            On("DROP", path);
            if (item.Detail is TinyLeaf) Set($"{path}/Text", "1");
            if (item.Detail is not TinyBox box) return;
            if (box.Things.GetById("z") is null)
            {
                Patch(KVPatchOperation.Add($"/{path}/Things", new KVAddPatchPayload("z")), $"ADD {path}/Things/z");
                return;
            }

            On("REMOVE", $"{path}/Things/z");
            Set($"{path}/Things/z/Text", "1");
        }
    }

    private static ((KVDictionary Changes, string[] Edits) State, KVCommit Commit, KVSnapshot Target, Dictionary<string, KVValue> View) Upstream(
        KVSnapshot committed, (KVDictionary Changes, string[] Edits) state)
    {
        var commit = Overlay(committed, state.Changes).ToCommit(DateTimeOffset.UtcNow);
        var target = committed.Clone();
        target.Apply(commit);
        return (state, commit, target, DraftScenarios.View(target));
    }

    private static KVOverlay Overlay(KVSnapshot committed, KVDictionary changes)
    {
        var overlay = KVOverlay.Create(committed, "user");
        overlay.Changes = new KVDictionary(changes);
        return overlay;
    }

    private static TinyRoot Open(KVSnapshot snapshot) => KVRootNode.Create<TinyRoot>(KVOverlay.Create(snapshot.Clone(), "user"), Definition);

    private static KVSnapshot Committed(string start)
    {
        var root = Open(new KVSnapshot());
        if (start != "empty")
        {
            root.Patch(
                KVPatchOperation.Set("/Title", "0"),
                KVPatchOperation.Set("/Tags", new[] { "a", "b" }),
                KVPatchOperation.Add("/Items", new KVAddPatchPayload("x", "A")),
                KVPatchOperation.Set("/Items/x/Name", "0"),
                KVPatchOperation.Init("/Items/x/Detail", start == "full" ? "BOX" : "LEAF"));
        }

        if (start == "leaf") root.Patch(KVPatchOperation.Set("/Items/x/Detail/Text", "0"));
        if (start == "full")
        {
            root.Patch(
                KVPatchOperation.Add("/Items/x/Detail/Things", new KVAddPatchPayload("z")),
                KVPatchOperation.Set("/Items/x/Detail/Things/z/Text", "0"),
                KVPatchOperation.Add("/Items", new KVAddPatchPayload("y", "B")),
                KVPatchOperation.Set("/Items/y/Name", "0"),
                KVPatchOperation.Set("/Items/y/Size", 0));
        }

        var snapshot = new KVSnapshot();
        snapshot.Apply(root.Model.Overlay.ToCommit(DateTimeOffset.UtcNow));
        return snapshot;
    }

    private static KVNodeDefinition BuildDefinition()
    {
        var root = new KVBindBuilder<TinyRoot>();
        root.Field(x => x.Title);
        root.Field(x => x.Tags);
        root.Collection(x => x.Items, items =>
        {
            items.Item<TinyA>("A", a =>
            {
                a.Field(x => x.Name);
                a.NestedNode(x => x.Detail, detail => detail
                    .Bind<TinyLeaf>("LEAF", leaf => leaf.Field(x => x.Text))
                    .Bind<TinyBox>("BOX", box => box.Collection(x => x.Things, things => things.Item<TinyThing>(thing => thing.Field(x => x.Text)))));
            });
            items.Item<TinyB>("B", b =>
            {
                b.Field(x => x.Name);
                b.Field(x => x.Size);
            });
        });
        return root.Build();
    }
}

public partial class TinyRoot : KVRootNode
{
    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Tags")]
    public partial string[]? Tags { get; set; }

    [KVBind("Items")]
    public KVCollectionNode<TinyItem> Items { get; } = new();
}

public partial class TinyItem : KVCollectionItemNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }
}

public partial class TinyA : TinyItem
{
    [KVBind("Detail")]
    public partial TinyDetail? Detail { get; private set; }
}

public partial class TinyB : TinyItem
{
    [KVBind("Size")]
    public partial int? Size { get; set; }
}

public abstract class TinyDetail : KVNestedNode;

public partial class TinyLeaf : TinyDetail
{
    [KVBind("Text")]
    public partial string? Text { get; set; }
}

public partial class TinyBox : TinyDetail
{
    [KVBind("Things")]
    public KVCollectionNode<TinyThing> Things { get; } = new();
}

public partial class TinyThing : KVCollectionItemNode
{
    [KVBind("Text")]
    public partial string? Text { get; set; }
}
