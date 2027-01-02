using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

public class NothingToCommitTests
{
    private static readonly KVNodeDefinition Definition = BuildDefinition();

    public static TheoryData<string, Action<Note>> DraftsWithoutAChange => new()
    {
        { "nothing was done", _ => { } },
        { "a value was set again", note => note.Title = "A" },
        {
            "a value was changed and set back", note =>
            {
                note.Title = "B";
                note.Title = "A";
            }
        },
        {
            "a value was changed and discarded", note =>
            {
                note.Title = "B";
                note.Discard("Title");
            }
        },
        {
            "an item was added and removed", note =>
            {
                note.Lines.Create<NoteLine>("new").Text = "x";
                note.Lines.RemoveById("new");
            }
        },
        {
            "an item was removed and added again", note =>
            {
                note.Lines.RemoveById("first");
                note.Lines.Create<NoteLine>("first").Text = "one";
            }
        },
    };

    public static TheoryData<string, Action<Note>> EditsTwoUsersMake => new()
    {
        { "changed the same value", note => note.Title = "B" },
        { "cleared the same value", note => note.Title = null },
        { "removed the same item", note => note.Lines.RemoveById("first") },
        { "added the same item", note => note.Lines.Create<NoteLine>("second").Text = "two" },
    };

    [Theory]
    [MemberData(nameof(DraftsWithoutAChange))]
    public void Draft_that_changes_nothing_cannot_be_committed(string because, Action<Note> edit)
    {
        var note = Open(Committed(), "ann");
        edit(note);

        note.HasChangesToCommit().Should().BeFalse(because);
        note.Invoking(n => n.CreateCommit(DateTimeOffset.UnixEpoch)).Should().Throw<KVNothingToCommitException>();
    }

    [Theory]
    [MemberData(nameof(EditsTwoUsersMake))]
    public void Draft_has_nothing_left_after_a_rebase_when_someone_else_did_the_same(string because, Action<Note> edit)
    {
        var (draft, latest, commit) = Race(edit, edit);
        draft.HasChangesToCommit().Should().BeTrue("she does not know yet that Bob did the same");

        var overlay = draft.Model.Overlay;
        overlay.BeginRebase(latest, [commit], Definition);
        overlay.FinishRebase();

        Bind(overlay).HasChangesToCommit().Should().BeFalse("both {0}", because);
    }

    [Theory]
    [InlineData(KVConflictResolution.Theirs, false)]
    [InlineData(KVConflictResolution.Ours, true)]
    public void After_a_conflict_it_depends_on_the_side_chosen(KVConflictResolution choice, bool something)
    {
        var (draft, latest, commit) = Race(ann => ann.Title = "Ann's", bob => bob.Title = "Bob's");

        var overlay = draft.Model.Overlay;
        overlay.BeginRebase(latest, [commit], Definition);
        overlay.ResolveConflict("Title", choice);
        overlay.FinishRebase();

        Bind(overlay).HasChangesToCommit().Should().Be(something);
    }

    [Fact]
    public void Another_order_of_the_items_is_a_change()
    {
        var snapshot = Committed();
        var note = Open(snapshot, "ann");
        note.Lines.Create<NoteLine>("second").Text = "two";
        snapshot.Apply(note.CreateCommit(DateTimeOffset.UnixEpoch));
        note = Open(snapshot, "ann");

        note.Lines.MoveById("second", 0);
        note.HasChangesToCommit().Should().BeTrue();

        note.Lines.MoveById("second", 1);
        note.HasChangesToCommit().Should().BeFalse("it is where it was");
    }

    [Fact]
    public void First_commit_may_be_empty()
    {
        var note = KVRootNode.CreateNew<Note>(KVOverlay.Create(new KVSnapshot(), "ann"), Definition);

        note.HasChangesToCommit().Should().BeTrue();
        note.CreateCommit(DateTimeOffset.UnixEpoch).Changes.Count.Should().Be(0);
    }

    [Fact]
    public void Detaching_from_a_parent_without_values_is_a_change()
    {
        var builder = new KVBindBuilder<Note>();
        builder.Field(n => n.Title, title => title.Inherited());
        builder.Collection(n => n.Lines, lines => lines.Item<NoteLine>(line => line.Field(l => l.Text)));
        var definition = builder.Build();
        var parent = new KVSnapshot();
        var child = KVRootNode.Create<Note>(KVOverlay.Create(parent, "ann"), definition).CreateChild<Note>();
        var snapshot = child.Model.Overlay.Snapshot;
        snapshot.Apply(child.CreateCommit(DateTimeOffset.UnixEpoch));
        child = KVRootNode.Create<Note>(KVOverlay.Create(snapshot, "ann"), definition, parent);

        child.HasChangesToCommit().Should().BeFalse();
        child.Detach();
        child.HasChangesToCommit().Should().BeTrue();
    }

    private static (Note Draft, KVSnapshot Latest, KVCommit Commit) Race(Action<Note> ann, Action<Note> bob)
    {
        var latest = Committed();
        var draft = Open(latest.Clone(), "ann");
        ann(draft);
        var other = Open(latest.Clone(), "bob");
        bob(other);
        var commit = other.CreateCommit(DateTimeOffset.UnixEpoch.AddHours(1));
        latest.Apply(commit);
        return (draft, latest, commit);
    }

    private static KVSnapshot Committed()
    {
        var snapshot = new KVSnapshot();
        var note = KVRootNode.CreateNew<Note>(KVOverlay.Create(snapshot, "ann"), Definition);
        note.Title = "A";
        note.Lines.Create<NoteLine>("first").Text = "one";
        snapshot.Apply(note.CreateCommit(DateTimeOffset.UnixEpoch));
        return snapshot;
    }

    private static Note Open(KVSnapshot snapshot, string user) => Bind(KVOverlay.Create(snapshot, user));

    private static Note Bind(KVOverlay overlay) => KVRootNode.Create<Note>(overlay, Definition);

    private static KVNodeDefinition BuildDefinition()
    {
        var builder = new KVBindBuilder<Note>();
        builder.Field(n => n.Title);
        builder.Collection(n => n.Lines, lines => lines.Item<NoteLine>(line => line.Field(l => l.Text)));
        return builder.Build();
    }
}

public partial class Note : KVRootNode
{
    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Lines")]
    public KVCollectionNode<NoteLine> Lines { get; } = new();
}

public partial class NoteLine : KVCollectionItemNode
{
    [KVBind("Text")]
    public partial string? Text { get; set; }
}
