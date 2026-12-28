using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Reactions;

// A reaction that throws does not undo the edit, as a failed patch does not undo the operations before it: the
// draft in memory keeps it, and the caller must not save that draft.
public class ThrowingReactionTests
{
    [Fact]
    public void Edit_StaysInTheDraft_WithWhatTheReactionWroteBeforeItThrew()
    {
        var root = Open();

        root.Invoking(x => x.Title = "throw").Should().Throw<InvalidOperationException>().WithMessage("reaction failed");

        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            Log: "saw throw"
            Title: "throw"
            """);
    }

    [Fact]
    public void Patch_KeepsWhatRanBeforeTheReactionThrew()
    {
        var root = Open();

        var act = () => root.Patch(KVPatchOperation.Set("/Note", "first"), KVPatchOperation.Set("/Title", "throw"), KVPatchOperation.Set("/Note", "never"));

        act.Should().Throw<InvalidOperationException>().WithMessage("reaction failed");
        InlineSnapshot.Validate(KVText.Of(root.Model.Overlay.Changes), """
            Log: "saw throw"
            Note: "first"
            Title: "throw"
            """);
    }

    [Fact]
    public void NextEdit_WorksNormally()
    {
        var root = Open();
        root.Invoking(x => x.Title = "throw").Should().Throw<InvalidOperationException>();

        root.Title = "fine";

        root.Log.Should().Be("saw fine");
    }

    private static ThrowingRoot Open()
    {
        var builder = new KVBindBuilder<ThrowingRoot>();
        builder.Field(x => x.Title);
        builder.Field(x => x.Note);
        builder.Field(x => x.Log);
        builder.OnChange(path => path.Field(x => x.Title), x => x.React);
        return KVRootNode.Create<ThrowingRoot>(KVOverlay.Create(new KVSnapshot(), "user"), builder.Build());
    }
}

public partial class ThrowingRoot : KVRootNode
{
    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Note")]
    public partial string? Note { get; set; }

    [KVBind("Log")]
    public partial string? Log { get; set; }

    public void React(KVChangeContext<ThrowingRoot> change)
    {
        this.Log = $"saw {change.NewValue}";
        if (this.Title == "throw") throw new InvalidOperationException("reaction failed");
    }
}
