using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Reactions;

// Reactions whose changes trigger other reactions: the order they run in, and what the draft holds afterwards.
public class ReactionChainTests
{
    [Fact]
    public void Chain_RunsEachReactionInsideTheOneThatTriggeredIt()
    {
        var root = Open(x => x.OnA = () => x.B = x.A + "b", x => x.OnB = () => x.C = x.B + "c", x => x.OnC = () => x.D = x.C + "d");

        var patch = root.Patch(KVPatchOperation.Set("/A", "1"));

        InlineSnapshot.Validate(root.Order, "A( B( C( D( ) Sum( ) ) ) )");
        InlineSnapshot.Validate(KVText.Of(patch.Changes), """
            + A: "1"
            + B: "1b"
            + C: "1bc"
            + D: "1bcd"
            + Sum: "sum of 1bcd"
            """);
    }

    [Fact]
    public void TwoWaysToTheSameField_RunItsReactionsTwice_AndEndWithTheFinalValue()
    {
        var root = Open(
            x => x.OnA = () =>
            {
                x.B = x.A + "b";
                x.C = x.A + "c";
            },
            x => x.OnB = () => x.D = x.B + x.C,
            x => x.OnC = () => x.D = x.B + x.C);

        root.A = "1";

        InlineSnapshot.Validate(root.Order, "A( B( D( ) Sum( ) ) C( D( ) Sum( ) ) )");
        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            A: "1"
            B: "1b"
            C: "1c"
            D: "1b1c"
            Sum: "sum of 1b1c"
            """);
    }

    [Fact]
    public void WritingBackTheSameValue_EndsTheChain()
    {
        var root = Open(x => x.OnA = () => x.B = x.A, x => x.OnB = () => x.A = x.B);

        root.A = "same";

        InlineSnapshot.Validate(root.Order, "A( B( ) )");
    }

    [Fact]
    public void WritingBackAnotherValue_IsACycle()
    {
        var root = Open(x => x.OnA = () => x.B = x.A, x => x.OnB = () => x.A = x.B + "!");

        root.Invoking(x => x.A = "1").Should().Throw<InvalidOperationException>().WithMessage("Cyclic change reaction detected for 'A' on ''.");
    }

    // The exception reaches the edit as it is; the rest of the chain, later reactions to the same change, and those
    // of the nodes above do not run.
    [Fact]
    public void ReactionThatThrows_SkipsEverythingThatHadNotRun()
    {
        var root = Open(
            x => x.OnA = () =>
            {
                x.B = "set";
                x.D = "never";
            },
            x => x.OnB = () => throw new NotSupportedException("from B"));

        root.Invoking(x => x.A = "1").Should().Throw<NotSupportedException>().WithMessage("from B");

        InlineSnapshot.Validate(root.Order, "A( B(");
        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            A: "1"
            B: "set"
            """);
    }

    [Fact]
    public void ReactionOfAnItemThatThrows_SkipsLaterReactionsOfTheItem_AndThoseOfTheRoot()
    {
        var root = Open();
        var item = root.Items.Create<ChainItem>("i");

        item.Name = "fine";
        InlineSnapshot.Validate(root.Order, "first second root");

        root.Order = string.Empty;
        item.Invoking(x => x.Name = "throw").Should().Throw<NotSupportedException>();
        InlineSnapshot.Validate(root.Order, "first");
    }

    private static ChainRoot Open(params Action<ChainRoot>[] reactions)
    {
        var builder = new KVBindBuilder<ChainRoot>();
        builder.Field(x => x.A);
        builder.Field(x => x.B);
        builder.Field(x => x.C);
        builder.Field(x => x.D);
        builder.Field(x => x.Sum, field => field.Computed());
        builder.OnChange(path => path.Field(x => x.A), x => x.ReactToA);
        builder.OnChange(path => path.Field(x => x.B), x => x.ReactToB);
        builder.OnChange(path => path.Field(x => x.C), x => x.ReactToC);
        builder.OnChange(path => path.Field(x => x.D), x => x.ReactToD);
        builder.Computed(path => path.Field(x => x.D), x => x.CalculateSum);
        builder.Collection(x => x.Items, items => items.Item<ChainItem>(item =>
        {
            item.Field(x => x.Name);
            item.OnChange(path => path.Field(x => x.Name), x => x.First);
            item.OnChange(path => path.Field(x => x.Name), x => x.Second);
        }));
        builder.OnChange(path => path.Collection(x => x.Items).Field(x => x.Name), x => x.ItemNamed);
        var root = KVRootNode.Create<ChainRoot>(KVOverlay.Create(new KVSnapshot(), "user"), builder.Build());
        foreach (var reaction in reactions) reaction(root);
        return root;
    }
}

public partial class ChainRoot : KVRootNode
{
    [KVBind("A")]
    public partial string? A { get; set; }

    [KVBind("B")]
    public partial string? B { get; set; }

    [KVBind("C")]
    public partial string? C { get; set; }

    [KVBind("D")]
    public partial string? D { get; set; }

    [KVBind("Sum")]
    public partial string? Sum { get; set; }

    [KVBind("Items")]
    public KVCollectionNode<ChainItem> Items { get; } = new();

    // What ran: "A( B( ) )" is B's reaction inside A's.
    public string Order { get; set; } = string.Empty;

    public Action? OnA { get; set; }

    public Action? OnB { get; set; }

    public Action? OnC { get; set; }

    public void ReactToA(KVChangeContext<ChainRoot> change) => this.Run("A", this.OnA);

    public void ReactToB(KVChangeContext<ChainRoot> change) => this.Run("B", this.OnB);

    public void ReactToC(KVChangeContext<ChainRoot> change) => this.Run("C", this.OnC);

    public void ReactToD(KVChangeContext<ChainRoot> change) => this.Run("D", null);

    public void CalculateSum(KVChangeContext<ChainRoot> change) => this.Run("Sum", () => this.Sum = $"sum of {this.D}");

    public void ItemNamed(KVChangeContext<ChainRoot> change) => this.Note("root");

    public void Note(string text) => this.Order = $"{this.Order} {text}".Trim();

    private void Run(string name, Action? reaction)
    {
        this.Note($"{name}(");
        reaction?.Invoke();
        this.Note(")");
    }
}

public partial class ChainItem : KVCollectionItemNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }

    private ChainRoot Root => (ChainRoot)((KVCollectionNodeBase)this.Parent!).Parent!;

    public void First(KVChangeContext<ChainItem> change)
    {
        this.Root.Note("first");
        if (this.Name == "throw") throw new NotSupportedException("from the item");
    }

    public void Second(KVChangeContext<ChainItem> change) => this.Root.Note("second");
}
