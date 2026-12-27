using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Binding;

// A list a field returned or was given belongs to the caller. Changing it must not reach the stored data, which the
// snapshot shares with its copies, and assigning the changed list back must be an edit like any other.
public class ListFieldTests
{
    private static readonly string[] DefaultMarks = ["default"];

    private static readonly KVNodeDefinition Definition = BuildDefinition();

    [Fact]
    public void ListChangedInPlace_AndAssignedBack_IsAnEdit()
    {
        var root = Open(Committed());

        var tags = root.Tags!;
        tags[0] = "changed";
        root.Tags = tags;
        var sizes = root.Sizes!;
        sizes.Add(3);
        root.Sizes = sizes;
        var colors = root.Colors!;
        colors[0] = "blue";
        root.Colors = colors;

        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            Colors: ["blue"] (List`1)
            Sizes: [1,2,3] (List`1)
            Tags: ["changed","b"]
            """);
    }

    [Fact]
    public void ListChangedInPlace_WithoutAssigning_ChangesNothing()
    {
        var snapshot = Committed();
        var root = Open(snapshot);
        var before = KVText.Of(snapshot.Data).ToString();

        root.Tags![0] = "changed";
        root.Sizes!.Clear();
        root.Colors![0] = "blue";
        root.Model.Get<string[]>("Tags")[0] = "changed";

        root.Model.Overlay.HasChanges.Should().BeFalse();
        root.Tags.Should().Equal("a", "b");
        KVText.Of(snapshot.Data).ToString().Should().Be(before);
    }

    [Fact]
    public void ListChangedAfterAssigning_DoesNotChangeTheDraft()
    {
        var root = Open(Committed());
        string[] tags = ["new"];
        List<int> sizes = [9];
        string[] patched = ["red", "blue"];

        root.Tags = tags;
        root.Sizes = sizes;
        root.Patch(KVPatchOperation.Set("/Colors", patched));
        tags[0] = "later";
        sizes.Clear();
        patched[0] = "blue";

        root.Tags.Should().Equal("new");
        root.Sizes.Should().Equal(9);
        root.Colors.Should().Equal("red", "blue");
    }

    [Fact]
    public void ListWithTheSameElements_IsNoEdit()
    {
        var root = Open(Committed());

        var read = root.Tags;
        root.Tags = read;
        root.Tags = ["a", "b"];
        root.Sizes = [1, 2];
        root.Colors = ["red"];
        root.Patch(KVPatchOperation.Set("/Tags", new[] { "a", "b" }));

        root.Model.Overlay.HasChanges.Should().BeFalse();
    }

    [Fact]
    public void ListThatIsTheFieldsDefault_IsNotSharedBetweenAggregates()
    {
        var first = KVRootNode.CreateNew<ListRoot>(KVOverlay.Create(new KVSnapshot(), "user"), Definition);

        first.Marks![0] = "changed";

        var second = KVRootNode.CreateNew<ListRoot>(KVOverlay.Create(new KVSnapshot(), "user"), Definition);
        second.Marks.Should().Equal("default");
        first.Marks.Should().Equal("default");
    }

    private static KVSnapshot Committed()
    {
        var root = Open(new KVSnapshot());
        root.Tags = ["a", "b"];
        root.Sizes = [1, 2];
        root.Colors = ["red"];
        var snapshot = new KVSnapshot();
        snapshot.Apply(root.CreateCommit(DateTimeOffset.UnixEpoch));
        return snapshot;
    }

    private static ListRoot Open(KVSnapshot snapshot) => KVRootNode.Create<ListRoot>(KVOverlay.Create(snapshot, "user"), Definition);

    private static KVNodeDefinition BuildDefinition()
    {
        var builder = new KVBindBuilder<ListRoot>();
        builder.Field(x => x.Tags);
        builder.Field(x => x.Sizes);
        builder.Field(x => x.Marks, field => field.Default(DefaultMarks));
        builder.Field(x => x.Colors, field => field.AllowedElementValues(["red", "blue"], value => value, value => value));
        return builder.Build();
    }
}

public partial class ListRoot : KVRootNode
{
    [KVBind("Tags")]
    public partial string[]? Tags { get; set; }

    [KVBind("Sizes")]
    public partial List<int>? Sizes { get; set; }

    [KVBind("Marks")]
    public partial string[]? Marks { get; set; }

    [KVBind("Colors")]
    public partial string[]? Colors { get; set; }
}
