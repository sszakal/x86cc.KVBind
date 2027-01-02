using System.Globalization;
using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Inheritance;

// A parent that keeps changing, and two users working on its child: drafts go stale and are rebased, a user detaches the
// child while the other one has a draft open, and a migration arrives in between. A child shows what its parent holds and
// stores none of it; from the moment it is detached, the values are its own and the parent does not matter any more.
public class RandomInheritanceTests
{
    private static readonly KVNodeDefinition Before = Family.Build(migrated: false);

    private static readonly KVNodeDefinition After = Family.Build(migrated: true);

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 200)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void AChildShowsItsParent_UntilItIsDetached(int seed)
    {
        var random = new Random(seed);
        var world = new World(random);
        for (var step = 0; step < 60; step++)
        {
            world.Because = $"seed {seed}, step {step}";
            if (step == 30) world.Migrate();
            else if (random.Next(5) == 0) world.ChangeParent(step);
            else world.Work(random.Next(2), step);
        }
    }

    private sealed class World
    {
        private readonly Random random;
        private readonly KVSnapshot parent = new();
        private readonly KVSnapshot child;
        private readonly List<KVCommit> history = [];
        private readonly KVOverlay?[] drafts = new KVOverlay?[2];

        // What each user saw last: the child's own values, and the shared ones if the draft is detached.
        private readonly (string Own, string? Shared)[] seen = new (string, string?)[2];
        private KVNodeDefinition definition = Before;

        public World(Random random)
        {
            this.random = random;
            var root = KVRootNode.CreateNew<Family>(KVOverlay.Create(this.parent, "author"), this.definition);
            for (var edits = 0; edits < 6; edits++) this.EditShared(root, "old" + edits);
            this.parent.Apply(root.Model.Overlay.ToCommit(DateTimeOffset.UnixEpoch));
            root = KVRootNode.Create<Family>(KVOverlay.Create(this.parent, "author"), this.definition);
            var born = root.CreateChild<Family>();
            born.Lines.Create("x").Note = "first";
            this.child = born.Model.Overlay.Snapshot;
            this.child.Apply(born.Model.Overlay.ToCommit(DateTimeOffset.UnixEpoch));
        }

        public string Because { get; set; } = string.Empty;

        private string ParentsShared => Shared(KVRootNode.Create<Family>(KVOverlay.Create(this.parent, "reader"), this.definition));

        public void ChangeParent(int step)
        {
            var root = KVRootNode.Create<Family>(KVOverlay.Create(this.parent, "author"), this.definition);
            this.EditShared(root, "parent" + step);
            this.parent.Apply(DraftScenarios.Stored(root.Model.Overlay.ToCommit(DateTimeOffset.UnixEpoch)));
        }

        public void Work(int user, int step)
        {
            var isNew = this.drafts[user] is null;
            var draft = this.drafts[user] = DraftScenarios.Reload(this.drafts[user] ?? KVOverlay.Create(this.child.Clone(), "user" + user));
            var root = this.Bind(draft);
            if (!isNew)
            {
                Own(root).Should().Be(this.seen[user].Own, this.Because);
                if (this.seen[user].Shared is { } shared) Shared(root).Should().Be(shared, this.Because);
            }

            switch (this.random.Next(12))
            {
                case 0 when draft.IsMarkedChild:
                    var parents = Shared(root);
                    root.Detach();
                    Shared(root).Should().Be(parents, "{0}: detaching copies what the parent holds", this.Because);
                    break;
                case 1:
                    root.Clear();
                    root = this.Bind(draft);
                    break;
                case 2 or 3 or 4:
                    root = this.Commit(user, root);
                    break;
                default:
                    for (var edits = this.random.Next(1, 4); edits > 0; edits--) this.EditOwn(root, $"{user}-{step}-{edits}");
                    this.TryShared(root, "mine" + step);
                    break;
            }

            this.See(user, root);
        }

        // Everything moves on together, as a deployment does it; the migration drops the notes and the extras.
        public void Migrate()
        {
            this.definition = After;
            MigrateNow.Snapshot(this.parent, After);
            MigrateNow.Snapshot(this.child, After);
            for (var user = 0; user < this.drafts.Length; user++)
            {
                if (this.drafts[user] is not { } draft) continue;
                var wasDetached = !draft.IsMarkedChild;
                var isBehind = this.history.Exists(commit => commit.PreviousCommitId == draft.BaseCommitId);
                MigrateNow.Draft(draft, this.child.Clone(), After);
                var root = this.Bind(draft);
                root.Lines.Where(line => line.Note is not null).Should().BeEmpty("{0}: migrated", this.Because);
                Shared(root).Should().NotContain("+", "{0}: migrated", this.Because);
                if (wasDetached && !isBehind) Shared(root).Should().Be(this.seen[user].Shared!.Replace("+", string.Empty, StringComparison.Ordinal), this.Because);
                this.See(user, root);
            }

            this.history.Clear();
        }

        private static string Shared(Family root) =>
            $"rate {root.Rate.ToString(CultureInfo.InvariantCulture)}, label {root.Terms.Label}, " + string.Join(" ", root.Shared.Select(item => $"{item.ItemId()}={item.Name}{(item.Extra is null ? string.Empty : "+")}"));

        private static string Own(Family root) =>
            $"{root.Title}: " + string.Join(" ", root.Lines.Select(line => $"{line.ItemId()}={line.Quantity.ToString(CultureInfo.InvariantCulture)}/{line.Note}"));

        private static bool IsShared(string path) => path.Split('/')[0] is "Rate" or "Terms" or "Shared";

        private Family Bind(KVOverlay draft) =>
            KVRootNode.Create<Family>(draft, this.definition, draft.IsMarkedChild ? DraftScenarios.Stored(this.parent) : null);

        private void See(int user, Family root)
        {
            var overlay = root.Model.Overlay;
            if (overlay.IsMarkedChild)
            {
                Shared(root).Should().Be(this.ParentsShared, "{0}: a child shows its parent", this.Because);
                overlay.Changes.Keys.Concat(overlay.Snapshot.Data.Keys).Where(IsShared).Should().BeEmpty("{0}: a child stores nothing of its parent", this.Because);
                root.GetAllChanges().Changes.Where(change => IsShared(change.Path)).Should().BeEmpty(this.Because);
            }

            root.Recompute();
            root.Total.Should().Be(root.Lines.Sum(line => line.Quantity) * root.Rate, this.Because);
            DraftScenarios.ShouldListWhatItHolds(DraftScenarios.View(overlay), this.Because);
            this.seen[user] = (Own(root), overlay.IsMarkedChild ? null : Shared(root));
        }

        private Family Commit(int user, Family root)
        {
            var draft = root.Model.Overlay;
            if (draft.BaseCommitId != this.child.LastCommitId)
            {
                var missing = this.history.SkipWhile(commit => commit.PreviousCommitId != draft.BaseCommitId).ToList();
                missing.Should().NotBeEmpty(this.Because);
                var isDetached = !draft.IsMarkedChild || !KVOverlay.Create(this.child, "reader").IsMarkedChild;
                draft.BeginRebase(this.child.Clone(), missing, this.definition);
                if (this.random.Next(2) == 0) this.drafts[user] = draft = DraftScenarios.Reload(draft);
                foreach (var conflict in draft.Conflicts.Where(conflict => !conflict.IsFixed && !conflict.IsIncoming).ToList())
                    draft.ResolveConflict(conflict.Path, this.random.Next(2) == 0 ? KVConflictResolution.Ours : KVConflictResolution.Theirs);
                var rebase = draft.FinishRebase();
                draft.IsMarkedChild.Should().Be(!isDetached, "{0}: detached by one is detached for both", this.Because);
                root = this.Bind(draft);
                root.Recompute(rebase);
                this.See(user, root);
            }

            var (own, shared) = (Own(root), Shared(root));
            var commit = DraftScenarios.Stored(root.CommitAnything(DateTimeOffset.UnixEpoch));
            this.child.Apply(commit);
            this.history.Add(commit);
            this.drafts[user] = draft = KVOverlay.Create(this.child.Clone(), "user" + user);
            root = this.Bind(draft);
            (Own(root), Shared(root)).Should().Be((own, shared), "{0}: the commit holds what the draft showed", this.Because);
            return root;
        }

        private void EditOwn(Family root, string text)
        {
            var id = "xyz"[this.random.Next(3)].ToString();
            if (root.Lines.GetById(id) is not { } line)
            {
                root.Patch(KVPatchOperation.Add("/Lines", new KVAddPatchPayload(id)));
                return;
            }

            switch (this.random.Next(7))
            {
                case 0: root.Title = text; break;
                case 1: root.Patch(KVPatchOperation.Remove("/Lines/" + id)); break;
                case 2: root.Patch(KVPatchOperation.Reset("/Lines/" + id)); break;
                case 3: root.Patch(KVPatchOperation.Discard("/Lines/" + id)); break;
                case 4 when this.definition == Before: line.Note = text; break;
                default: line.Quantity = this.random.Next(10); break;
            }
        }

        // A child cannot change what it inherits, by no operation; a detached one can.
        private void TryShared(Family root, string text)
        {
            if (!root.Model.Overlay.IsMarkedChild)
            {
                this.EditShared(root, text);
                return;
            }

            var before = DraftScenarios.Stored(root.Model.Overlay.Changes);
            var id = root.Shared.GetActiveItemIds().FirstOrDefault() ?? "a";
            KVPatchOperation[] forbidden =
            [
                KVPatchOperation.Set("/Rate", 5.5m), KVPatchOperation.Unset("/Terms/Label"), KVPatchOperation.Reset("/Terms"), KVPatchOperation.Add("/Shared", new KVAddPatchPayload("n")),
                KVPatchOperation.Remove("/Shared/" + id), KVPatchOperation.Set($"/Shared/{id}/Name", text), KVPatchOperation.Init($"/Shared/{id}/Extra", "EXTRA"), KVPatchOperation.Reset("/Shared/" + id),
            ];
            var patch = forbidden[this.random.Next(forbidden.Length)];
            root.Invoking(target => target.Patch(patch)).Should().Throw<InvalidOperationException>("{0}: {1} {2}", this.Because, patch.OperationCode, patch.Path);
            root.Model.Overlay.Changes.Should().Equal(before, "{0}: {1} {2} was rejected", this.Because, patch.OperationCode, patch.Path);
        }

        private void EditShared(Family root, string text)
        {
            var id = "abc"[this.random.Next(3)].ToString();
            var item = root.Shared.GetById(id);
            switch (this.random.Next(7))
            {
                case 0: root.Rate = this.random.Next(1, 9); break;
                case 1: root.Terms.Label = text; break;
                case 2 when item is not null: root.Shared.RemoveById(id); break;
                case 3 when item is not null: item.Reset(); break;
                case 4 when item is not null && this.definition == Before: item.Extra = new FamilyExtra(); break;
                default:
                    (item ?? root.Shared.Create(id)).Name = text;
                    break;
            }
        }
    }
}

public partial class Family : KVRootNode
{
    [KVBind("Rate")]
    public partial decimal Rate { get; set; }

    [KVBind("Terms")]
    public FamilyTerms Terms { get; } = new();

    [KVBind("Shared")]
    public KVCollectionNode<FamilyItem> Shared { get; } = new();

    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Total")]
    public partial decimal Total { get; set; }

    [KVBind("Lines")]
    public KVCollectionNode<FamilyLine> Lines { get; } = new();

    public static KVNodeDefinition Build(bool migrated)
    {
        var builder = new KVBindBuilder<Family>();
        builder.Field(x => x.Rate, f => f.Inherited().Default(2));
        builder.FieldGroup(x => x.Terms, terms => terms.Field(x => x.Label), group => group.Inherited().Resettable());
        builder.Collection(x => x.Shared, shared => shared.Inherited().Item<FamilyItem>("ITEM", item =>
        {
            item.Field(x => x.Name, f => f.Default("unnamed"));
            item.NestedNode(x => x.Extra, extra => extra.Bind<FamilyExtra>("EXTRA", e => e.Field(x => x.Code, f => f.Default("code"))));
        }));
        builder.Field(x => x.Title, f => f.Default("untitled"));
        builder.Field(x => x.Total, f => f.Computed());
        builder.Collection(x => x.Lines, lines => lines.Item<FamilyLine>("LINE", line =>
        {
            line.Field(x => x.Quantity, f => f.Default(1));
            line.Field(x => x.Note);
        }));
        builder.Computed(path => path.Field(x => x.Rate), x => x.AddUp);
        builder.Computed(path => path.Collection(x => x.Lines).Any(), x => x.AddUp);
        builder.Computed(path => path.Collection(x => x.Lines).Field(x => x.Quantity), x => x.AddUp);
        if (migrated)
        {
            builder.Migration("drop-notes", steps => steps
                .Remove(KVTarget.Root.Seg("Lines").AnyItem().Seg("Note"))
                .Remove(KVTarget.Root.Seg("Shared").AnyItem().Seg("Extra")));
        }

        return builder.Build();
    }

    public void AddUp(KVChangeContext<Family> context) => this.Total = this.Lines.Sum(line => line.Quantity) * this.Rate;
}

public partial class FamilyTerms : KVFieldGroupNode
{
    [KVBind("Label")]
    public partial string? Label { get; set; }
}

public partial class FamilyItem : KVCollectionItemNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }

    [KVBind("Extra")]
    public partial FamilyExtra? Extra { get; internal set; }
}

public partial class FamilyExtra : KVNestedNode
{
    [KVBind("Code")]
    public partial string? Code { get; set; }
}

public partial class FamilyLine : KVCollectionItemNode
{
    [KVBind("Quantity")]
    public partial decimal Quantity { get; set; }

    [KVBind("Note")]
    public partial string? Note { get; set; }
}
