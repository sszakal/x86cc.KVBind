using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

// A client that sends any operation to any path, sensible or not, while application code works on the same draft. It must
// never change what PatchReadOnly() and AllowOperations() reserve, and a patch that is rejected must change nothing.
public class RandomPatchRestrictionTests
{
    private static readonly string[] Operations = ["SET", "UNSET", "ADD", "REMOVE", "MOVE", "INIT", "DROP", "DISCARD", "RESET"];

    private static readonly string[] Members =
    [
        string.Empty, "Title", "Status", "Audit", "Audit/Note", "Lines", "Signatures", "Log", "Jobs", "Order", "Nowhere", "$items", "Lines/a/Text", "Lines/a/Approval", "Lines/a/State",
        "Lines/a/Detail", "Lines/a/Detail/Verified", "Lines/b/Approval", "Lines/b/Detail", "Jobs/a/Steps", "Jobs/b/Steps",
    ];

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 200)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void AClient_NeverChangesWhatIsReserved(int seed)
    {
        var random = new Random(seed);
        var snapshot = new KVSnapshot();
        var root = KVRootNode.CreateNew<GuardedRoot>(KVOverlay.Create(snapshot, "author"), GuardedRoot.Schema);
        for (var edits = 0; edits < 8; edits++) EditInCode(root, random, "old");
        var accepted = 0;

        for (var step = 0; step < 60; step++)
        {
            if (random.Next(4) == 0) EditInCode(root, random, "code" + step);
            if (random.Next(12) == 0)
            {
                snapshot = DraftScenarios.Stored(root.Model.Overlay.Snapshot);
                snapshot.Apply(root.Model.Overlay.ToCommit(DateTimeOffset.UnixEpoch));
                root = KVRootNode.Create<GuardedRoot>(KVOverlay.Create(snapshot, "author"), GuardedRoot.Schema);
            }

            var patch = AnyPatch(root.Model.Overlay, random);
            var because = $"seed {seed}, step {step}: {patch.OperationCode} {patch.Path} {patch.Value}";
            var before = Shown(root.Model.Overlay);
            var anew = before.Keys.Where(root.Model.Overlay.IsInReplaced).ToHashSet(StringComparer.Ordinal);
            try
            {
                root.Patch(patch);
                accepted++;
            }
            catch (Exception rejection) when (rejection is InvalidOperationException or ArgumentException)
            {
                Shown(root.Model.Overlay).Should().Equal(before, "{0} was rejected", because);
                continue;
            }

            var after = Shown(root.Model.Overlay);
            ShouldBeWhole(after, because);
            foreach (var path in before.Keys.Union(after.Keys, StringComparer.Ordinal).Where(path => before.GetValueOrDefault(path) != after.GetValueOrDefault(path)))
                IsClientsToChange(path, patch, before, after, root.Model.Overlay, anew).Should().BeTrue("{0} changed {1}", because, path);
        }

        accepted.Should().BePositive();
    }

    // $type and $items are how an object and a list are stored, not something a user edited.
    [Theory]
    [InlineData("/Lines/$items")]
    [InlineData("Lines/a/$type")]
    [InlineData("/Lines/a/Detail/$type/")]
    [InlineData("/$items")]
    public void AnInternalPath_CannotBeDiscarded(string path)
    {
        var root = KVRootNode.CreateNew<GuardedRoot>(KVOverlay.Create(new KVSnapshot(), "author"), GuardedRoot.Schema);
        root.Lines.Create("a").Detail = new GuardedDetail();
        var before = Shown(root.Model.Overlay);

        ((Action)(() => root.Patch(KVPatchOperation.Discard(path)))).Should().Throw<InvalidOperationException>();
        ((Action)(() => root.Discard(path))).Should().Throw<InvalidOperationException>().WithMessage("*cannot be discarded*");

        Shown(root.Model.Overlay).Should().Equal(before);
    }

    // Every item and nested node that holds something has its type, and is listed if it is an item.
    private static void ShouldBeWhole(Dictionary<string, string> shown, string because)
    {
        foreach (var path in shown.Keys)
        {
            var parts = path.Split('/');
            if (parts is ["Lines" or "Signatures" or "Log" or "Jobs" or "Order", not "$items", ..]) ShouldBeListed(parts[0], parts[1]);
            if (parts is ["Lines", _, "Detail", ..]) shown.Should().ContainKey($"Lines/{parts[1]}/Detail/$type", "{0} left {1}", because, path);
            if (parts is ["Jobs", _, "Steps", not "$items", ..]) ShouldBeListed($"Jobs/{parts[1]}/Steps", parts[3]);

            void ShouldBeListed(string collection, string id)
            {
                shown.Should().ContainKey($"{collection}/{id}/$type", "{0} left {1}", because, path);
                shown.GetValueOrDefault(collection + "/$items", string.Empty).Split(',').Should().Contain(id, "{0} left {1}", because, path);
            }
        }
    }

    private static bool IsClientsToChange(
        string path, KVPatchOperation patch, Dictionary<string, string> before, Dictionary<string, string> after, KVOverlay overlay, HashSet<string> anew)
    {
        var parts = path.Split('/');
        return parts switch
        {
            ["Status"] or ["Audit" or "Signatures", ..] => false,
            ["Lines", var id, "Approval"] => IsNew("Lines/" + id, @default: string.Empty),
            ["Lines", var id, "State"] => IsNew("Lines/" + id, @default: "new"),
            ["Lines", var id, "Detail", "Verified"] => IsNew($"Lines/{id}/Detail", @default: "no"),
            ["Log", "$items"] => IsListChangeBy("ADD"),
            ["Order", "$items"] => IsListChangeBy("MOVE"),

            // With its job the list comes and goes, and a reset makes the job a new one.
            ["Jobs", var id, "Steps", "$items"] => IsGoneBeforeOrAfter("Jobs/" + id) || Is(KVPatchOperations.Reset) || IsListChangeBy("ADD"),
            _ => true,
        };

        bool Is(string operation) => string.Equals(patch.OperationCode, operation, StringComparison.OrdinalIgnoreCase);

        // Another object took the place of this one: it went, came, has another type, or was initialized once more. A discard
        // may also take back an object the client created anew, as long as code has set nothing in it.
        bool IsNew(string owner, string @default) =>
            IsGoneBeforeOrAfter(owner)
            || (Is(KVPatchOperations.Init) && KVPath.Normalize(patch.Path) == owner)
            || (Is(KVPatchOperations.Discard) && before.GetValueOrDefault(path, string.Empty) is var value && (value == @default || value.Length == 0)
                && (anew.Contains(owner + "/$type") || overlay.IsInReplaced(path)));

        bool IsGoneBeforeOrAfter(string owner) => before.GetValueOrDefault(owner + "/$type") != after.GetValueOrDefault(owner + "/$type");

        // What happened to the list is what the allowed operation does.
        bool IsListChangeBy(string allowed)
        {
            var (old, now) = (Ids(before), Ids(after));
            return (allowed == "ADD" || now.All(id => old.Contains(id, StringComparer.Ordinal))) && old.All(id => now.Contains(id, StringComparer.Ordinal))
                && (allowed == "MOVE" || now.Where(id => old.Contains(id, StringComparer.Ordinal)).SequenceEqual(old, StringComparer.Ordinal));
        }

        string[] Ids(Dictionary<string, string> shown) => shown.GetValueOrDefault(path, string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    private static KVPatchOperation AnyPatch(KVOverlay overlay, Random random)
    {
        var known = overlay.Snapshot.Data.Keys.Union(overlay.Changes.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var path = random.Next(3) == 0 ? Members[random.Next(Members.Length)] : known[random.Next(known.Length)];
        for (var up = random.Next(3); up > 0 && path.Contains('/', StringComparison.Ordinal); up--) path = path[..path.LastIndexOf('/')];
        path = random.Next(20) switch
        {
            0 => path,
            1 => "//" + path + "/",
            2 => "/" + path.ToUpperInvariant(),
            3 => "/" + path + "/more",
            _ => "/" + path,
        };
        if (path.Length == 0) path = "/";

        // Half of the time something that fits the path, or hardly any patch would be accepted.
        var operation = Operations[random.Next(Operations.Length)];
        if (random.Next(2) == 0) operation = random.Next(2) == 0 ? "DISCARD" : path.Count(c => c == '/') switch { 1 => "ADD", 2 => "REMOVE", _ => "SET" };
        string[] ids = ["a", "b", "c", "d"];
        object? value = operation switch
        {
            "ADD" => new KVAddPatchPayload(ids[random.Next(ids.Length)]),
            "MOVE" => random.Next(3),
            "INIT" => random.Next(4) == 0 ? "NONE" : "DETAIL",
            "SET" when random.Next(4) > 0 => "client",
            _ => null,
        };
        return new KVPatchOperation(random.Next(5) == 0 ? operation.ToLowerInvariant() : operation, path, value);
    }

    private static void EditInCode(GuardedRoot root, Random random, string text)
    {
        string[] ids = ["a", "b", "c"];
        var id = ids[random.Next(ids.Length)];
        var line = root.Lines.GetById(id) ?? root.Lines.Create(id);
        var job = root.Jobs.GetById(id) ?? root.Jobs.Create(id);
        switch (random.Next(13))
        {
            case 0: root.Status = text; break;
            case 1: root.Audit.Note = text; break;
            case 2: line.Approval = text; break;
            case 3: line.State = text; break;
            case 4: line.Detail = new GuardedDetail(); break;
            case 5 when line.Detail is { } detail: detail.Verified = text; break;
            case 6: line.Reset(); break;
            case 7 when root.Signatures.GetById(id) is null: root.Signatures.Create(id).Text = text; break;
            case 8: root.Signatures.RemoveById(id); break;
            case 9 when job.Steps.GetById(id) is null: job.Steps.Create(id).Text = text; break;
            case 10: job.Steps.RemoveById(id); break;
            case 11 when root.Order.GetById(id) is null: root.Order.Create(id).Text = text; break;
            default:
                if (root.Log.GetById(id) is null) root.Log.Create(id).Text = text;
                else root.Log.RemoveById(id);
                break;
        }
    }

    private static Dictionary<string, string> Shown(KVOverlay overlay) => DraftScenarios.View(overlay)
        .Select(entry => KeyValuePair.Create(entry.Key, entry.Value.Value is string[] ids ? string.Join(",", ids) : entry.Value.Value?.ToString() ?? string.Empty))
        .Where(entry => entry.Value.Length > 0)
        .ToDictionary(StringComparer.Ordinal);
}

public partial class GuardedRoot : KVRootNode
{
    public static KVNodeDefinition Schema { get; } = Build();

    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Status")]
    public partial string? Status { get; set; }

    [KVBind("Audit")]
    public GuardedAudit Audit { get; } = new();

    [KVBind("Lines")]
    public KVCollectionNode<GuardedLine> Lines { get; } = new();

    // Only code adds and removes these.
    [KVBind("Signatures")]
    public KVCollectionNode<GuardedText> Signatures { get; } = new();

    // Clients may only add.
    [KVBind("Log")]
    public KVCollectionNode<GuardedText> Log { get; } = new();

    [KVBind("Jobs")]
    public KVCollectionNode<GuardedJob> Jobs { get; } = new();

    // Clients may only reorder.
    [KVBind("Order")]
    public KVCollectionNode<GuardedText> Order { get; } = new();

    private static KVNodeDefinition Build()
    {
        static void Text(KVBindBuilder<GuardedText> item) => item.Field(x => x.Text);
        var root = new KVBindBuilder<GuardedRoot>();
        root.Field(x => x.Title);
        root.Field(x => x.Status, f => f.PatchReadOnly());
        root.FieldGroup(x => x.Audit, audit => audit.Field(x => x.Note), group => group.PatchReadOnly());
        root.Collection(x => x.Lines, lines => lines.Item<GuardedLine>("LINE", line =>
        {
            line.Field(x => x.Text);
            line.Field(x => x.Approval, f => f.PatchReadOnly());
            line.Field(x => x.State, f => f.Default("new").PatchReadOnly());
            line.NestedNode(x => x.Detail, detail => detail.Bind<GuardedDetail>("DETAIL", d =>
            {
                d.Field(x => x.Name);
                d.Field(x => x.Verified, f => f.Default("no").PatchReadOnly());
            }));
        }));
        root.Collection(x => x.Signatures, signatures => signatures.Item<GuardedText>("TEXT", Text).PatchReadOnly());
        root.Collection(x => x.Log, log => log.Item<GuardedText>("TEXT", Text).AllowOperations(KVPatchOperations.Add));
        root.Collection(x => x.Jobs, jobs => jobs.Item<GuardedJob>("JOB", job =>
        {
            job.Field(x => x.Name);
            job.Collection(x => x.Steps, steps => steps.Item<GuardedText>("TEXT", Text).AllowOperations(KVPatchOperations.Add));
        }));
        root.Collection(x => x.Order, order => order.Item<GuardedText>("TEXT", Text).AllowOperations(KVPatchOperations.Move));
        return root.Build();
    }
}

public partial class GuardedAudit : KVFieldGroupNode
{
    [KVBind("Note")]
    public partial string? Note { get; set; }
}

public partial class GuardedText : KVCollectionItemNode
{
    [KVBind("Text")]
    public partial string? Text { get; set; }
}

public partial class GuardedLine : KVCollectionItemNode
{
    [KVBind("Text")]
    public partial string? Text { get; set; }

    [KVBind("Approval")]
    public partial string? Approval { get; set; }

    [KVBind("State")]
    public partial string? State { get; set; }

    [KVBind("Detail")]
    public partial GuardedDetail? Detail { get; internal set; }
}

public partial class GuardedDetail : KVNestedNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }

    [KVBind("Verified")]
    public partial string? Verified { get; set; }
}

public partial class GuardedJob : KVCollectionItemNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }

    [KVBind("Steps")]
    public KVCollectionNode<GuardedText> Steps { get; } = new();
}
