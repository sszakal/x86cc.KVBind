using System.Globalization;
using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

// Random edits of a model full of defaults, next to a list of what each path must hold that the test keeps itself.
// A default may appear where an object is born or reset, and nowhere else: not by loading, editing something else,
// committing, rebasing or migrating.
public class RandomDefaultsTests
{
    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 120)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void DefaultsAppear_OnlyWhereAnObjectIsBornOrReset(int seed)
    {
        var random = new Random(seed);
        var snapshot = new KVSnapshot();
        var root = BornRoot.New(snapshot);
        var expected = Expected.NewAggregate();
        var committed = new Expected();
        ShouldHold(root.Model.Overlay, expected, $"seed {seed}: a new aggregate");

        for (var step = 0; step < 50; step++)
        {
            var did = Edit(root, expected, random, "v" + step);
            switch (random.Next(8))
            {
                case 0:
                    snapshot = DraftScenarios.Stored(root.Model.Overlay.Snapshot);
                    snapshot.Apply(DraftScenarios.Stored(root.Model.Overlay.ToCommit(DateTimeOffset.UnixEpoch)));
                    root = BornRoot.Open(KVOverlay.Create(snapshot, "author"));
                    committed = expected.Copy();
                    did += ", commit";
                    break;
                case 1:
                    root = BornRoot.Open(DraftScenarios.Reload(root.Model.Overlay));
                    did += ", reload";
                    break;
                case 2 when random.Next(3) == 0:
                    root.Clear();
                    expected = committed.Copy();
                    did += ", clear";
                    break;
            }

            ShouldHold(root.Model.Overlay, expected, $"seed {seed}, step {step}: {did}");
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void ARebase_BringsNoDefaultOfItsOwn(int seed)
    {
        var random = new Random(seed);
        var (head, _) = Committed(random);
        var mine = BornRoot.Open(KVOverlay.Create(head.Clone(), "bob"));
        var theirs = BornRoot.Open(KVOverlay.Create(head.Clone(), "alice"));
        var start = Expected.Of(head);
        for (var (edits, a, b) = (0, start.Copy(), start.Copy()); edits < 6; edits++)
        {
            Edit(mine, a, random, "bob" + edits);
            Edit(theirs, b, random, "alice" + edits);
        }

        var commit = theirs.Model.Overlay.ToCommit(DateTimeOffset.UnixEpoch);
        head.Apply(commit);
        var draft = mine.Model.Overlay;
        var (ours, upstream) = (Expected.Of(draft), Expected.Of(head));
        draft.BeginRebase(head.Clone(), [commit]);
        foreach (var conflict in draft.Conflicts.Where(conflict => !conflict.IsFixed).ToList())
            draft.ResolveConflict(conflict.Path, random.Next(2) == 0 ? KVConflictResolution.Ours : KVConflictResolution.Theirs);
        draft.FinishRebase();

        var result = Expected.Of(draft);
        result.Where(entry => !entry.Key.EndsWith("$items", StringComparison.Ordinal) && !ours.Contains(entry) && !upstream.Contains(entry))
            .Should().BeEmpty("seed {0}: every value is one of the two sides'", seed);
        DraftScenarios.ShouldListWhatItHolds(DraftScenarios.View(draft), $"seed {seed}");
        BornRoot.Open(draft).Validate();
        ShouldHold(draft, result, $"seed {seed}: binding the draft changes nothing");
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void AMigration_BringsNoDefaultOfItsOwn(int seed)
    {
        var random = new Random(seed);
        var (head, expected) = Committed(random);
        var root = BornRoot.Open(KVOverlay.Create(head.Clone(), "bob"));
        var expectedDraft = expected.Copy();
        for (var edits = 0; edits < 6; edits++) Edit(root, expectedDraft, random, "bob" + edits);
        var migration = KVMigration.Define("v1", steps => steps
            .RenameField(ItemMember("Name"), "Note")
            .Remove(ItemMember("Quantity"))
            .Remove(ItemMember("Part")));

        MigrateNow.Snapshot(head, [migration]);
        MigrateNow.Draft(root.Model.Overlay, head, [migration]);

        ShouldHold(KVOverlay.Create(head, "reader"), expected.Migrated(), $"seed {seed}: the snapshot");
        ShouldHold(root.Model.Overlay, expectedDraft.Migrated(), $"seed {seed}: the draft");
        ShouldHold(BornRoot.Open(DraftScenarios.Reload(root.Model.Overlay)).Model.Overlay, expectedDraft.Migrated(), $"seed {seed}: the draft, bound again");
    }

    private static KVTarget ItemMember(string name) => KVTarget.Root.Seg("Items").AnyItem().Seg(name);

    private static (KVSnapshot Head, Expected Expected) Committed(Random random)
    {
        var head = new KVSnapshot();
        var root = BornRoot.New(head);
        var expected = Expected.NewAggregate();
        for (var edits = 0; edits < 6; edits++) Edit(root, expected, random, "old" + edits);
        head.Apply(root.Model.Overlay.ToCommit(DateTimeOffset.UnixEpoch));
        return (head, expected);
    }

    // One edit of the aggregate, and what it must do to the values; from code or by a patch.
    private static string Edit(BornRoot root, Expected expected, Random random, string text)
    {
        var value = random.Next(3) == 0 ? null : text;
        var byPatch = random.Next(2) == 0;
        var ids = root.Items.GetActiveItemIds();
        if (ids.Count == 0 || random.Next(5) == 0) return EditRoot(root, expected, random.Next(3), value, byPatch, random.Next(3));

        var id = ids[random.Next(ids.Count)];
        var path = "Items/" + id;
        var item = root.Items.GetById(id)!;
        switch (random.Next(8))
        {
            case 0:
                if (byPatch) root.Patch(KVPatchOperation.Remove("/" + path));
                else root.Items.RemoveById(id);
                expected.RemoveItem(path);
                return "remove " + path;
            case 1:
                if (byPatch) root.Patch(KVPatchOperation.Reset("/" + path));
                else item.Reset();
                expected.Clear(path);
                expected.Item(path);
                return "reset " + path;
            case 2:
                var other = random.Next(2) == 0;
                if (byPatch) root.Patch(KVPatchOperation.Init($"/{path}/Part", other ? "OTHER" : "PART"));
                else item.Part = other ? new BornOtherPart() : new BornPart();
                expected.Clear(path + "/Part");
                expected.Part(path, other);
                return "init part of " + path;
            case 3:
                item.Part = null;
                expected.Clear(path + "/Part");
                return "drop part of " + path;
            case 4 when item.Part is { } part:
                part.Grade = value;
                expected.Put(path + "/Part/Grade", value);
                return "grade of " + path;
            case 5:
                return EditSubs(item, expected, path, random.Next(2) == 0 ? "s1" : "s2");
            case 6:
                item.Quantity = value is null ? null : 100 + text.Length;
                expected.Put(path + "/Quantity", value is null ? null : (100 + text.Length).ToString(CultureInfo.InvariantCulture));
                return "quantity of " + path;
            default:
                item.Name = value;
                expected.Put(path + "/Name", value);
                return "name of " + path;
        }
    }

    private static string EditRoot(BornRoot root, Expected expected, int kind, string? value, bool byPatch, int pick)
    {
        string[] addable = ["a", "b", "plain"];
        var id = addable[pick];
        switch (kind)
        {
            case 0:
                root.Title = value;
                expected.Put("Title", value);
                return "title";
            case 1 when byPatch:
                root.Patch(KVPatchOperation.Reset("/Settings"));
                expected.Put("Settings/Theme", "dark");
                return "reset settings";
            case 2 when root.Items.GetById(id) is null:
                if (byPatch) root.Patch(KVPatchOperation.Add("/Items", new KVAddPatchPayload(id)));
                else root.Items.Create(id);
                expected.List("Items", id);
                expected.Item("Items/" + id);
                return "add Items/" + id;
            default:
                root.Settings.Theme = value;
                expected.Put("Settings/Theme", value);
                return "theme";
        }
    }

    private static string EditSubs(BornItem item, Expected expected, string path, string id)
    {
        if (item.Subs.GetById(id) is null)
        {
            item.Subs.Create(id);
            expected.Sub(path, id);
            return $"add {path}/Subs/{id}";
        }

        item.Subs.RemoveById(id);
        expected.RemoveItem($"{path}/Subs/{id}");
        return $"remove {path}/Subs/{id}";
    }

    private static void ShouldHold(KVOverlay overlay, Expected expected, string because) =>
        Expected.Of(overlay).Select(entry => $"{entry.Key}: {entry.Value}").Should().Equal(expected.Select(entry => $"{entry.Key}: {entry.Value}"), "{0}", because);

    // The values by path, as text; what is unset or empty is left out. The defaults are written out here once more.
    private sealed class Expected : SortedDictionary<string, string>
    {
        public Expected()
            : base(StringComparer.Ordinal)
        {
        }

        public static Expected NewAggregate()
        {
            var expected = new Expected { ["Title"] = "Untitled", ["Settings/Theme"] = "dark" };
            expected.List("Items", "plain");
            expected.Item("Items/plain");
            expected.List("Items", "bare");
            expected.Put("Items/bare/$type", "ITEM");
            expected.Put("Items/bare/Quantity", "1");
            return expected;
        }

        public static Expected Of(KVSnapshot snapshot) => Of(KVOverlay.Create(snapshot, "reader"));

        public static Expected Of(KVOverlay overlay)
        {
            var held = new Expected();
            foreach (var (path, value) in DraftScenarios.View(overlay))
                held.Put(path, value.Value is string[] ids ? string.Join(",", ids) : Convert.ToString(value.Value, CultureInfo.InvariantCulture));
            return held;
        }

        public Expected Copy()
        {
            var copy = new Expected();
            foreach (var (path, value) in this) copy[path] = value;
            return copy;
        }

        public void Put(string path, string? value)
        {
            if (string.IsNullOrEmpty(value)) this.Remove(path);
            else this[path] = value;
        }

        public void Clear(string path)
        {
            foreach (var key in this.Keys.Where(key => key.StartsWith(path + "/", StringComparison.Ordinal)).ToList()) this.Remove(key);
        }

        public void Item(string path)
        {
            this.Put(path + "/$type", "ITEM");
            this.Put(path + "/Name", "unnamed");
            this.Put(path + "/Quantity", "1");
            this.Part(path, other: false);
            this.Sub(path, "s1");
        }

        public void Part(string path, bool other)
        {
            this.Put(path + "/Part/$type", other ? "OTHER" : "PART");
            this.Put(path + "/Part/Grade", other ? "B" : "A");
        }

        public void Sub(string path, string id)
        {
            this.List(path + "/Subs", id);
            this.Put($"{path}/Subs/{id}/$type", "SUB");
            this.Put($"{path}/Subs/{id}/Count", "7");
        }

        public void List(string collection, string id) =>
            this.Put(collection + "/$items", this.TryGetValue(collection + "/$items", out var ids) ? ids + "," + id : id);

        public void RemoveItem(string path)
        {
            this.Clear(path);
            var slash = path.LastIndexOf('/');
            var list = path[..slash] + "/$items";
            this.Put(list, string.Join(",", this[list].Split(',').Where(id => id != path[(slash + 1)..])));
        }

        // As the migration of the test: the name moves to the note, quantity and part go.
        public Expected Migrated()
        {
            var migrated = new Expected();
            foreach (var (path, value) in this)
            {
                var parts = path.Split('/');
                if (parts is ["Items", _, "Quantity" or "Part", ..]) continue;
                migrated.Put(parts is ["Items", var id, "Name"] ? $"Items/{id}/Note" : path, value);
            }

            return migrated;
        }
    }
}
