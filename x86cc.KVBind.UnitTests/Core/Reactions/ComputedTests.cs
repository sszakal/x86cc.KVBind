using System.Text.Json;
using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

public enum CmpMisuseMode
{
    WriteComputed,
    WritePlainField,
    RaiseEvent,
    AddItem,
    DiscardPath
}

public interface ICmpLines
{
    KVCollectionNode<CmpLine> Lines { get; }
}

// Computed(...) is an OnChange reaction restricted to recalculating Computed() fields. On edits both behave
// alike; they differ in a rebase: computed fields are not offered as conflicts, and after the merge only the
// computed reactions whose inputs the incoming commits changed run again, never an OnChange reaction.
// Alice is the draft that rebases; Bob committed first.
public class ComputedTests : KVModelTestBase
{
    public ComputedTests()
    {
        this.RegisterModelDefinition<CmpOrder>(builder =>
        {
            builder.Field(x => x.Title);
            builder.Field(x => x.Category);
            builder.Field(x => x.Remark);
            builder.Field(x => x.Total, f => f.Computed());
            builder.Field(x => x.LineCount, f => f.Computed());
            builder.FieldGroup(x => x.Stats, stats => stats.Field(x => x.MaxPrice, f => f.Computed()));
            builder.Collection(x => x.Lines, lines => lines.Item<CmpLine>(DefineLine));

            builder.Computed(path => path.Collection(x => x.Lines).Field(x => x.LineTotal), x => x.RecalculateTotal);
            builder.Computed(path => path.Collection(x => x.Lines).Field(x => x.Price), x => x.RecalculateTotal);
            builder.Computed(path => path.Collection(x => x.Lines).Any(), x => x.RecalculateTotal);

            // Side effects: announce a quantity change, clear the remark when the category changes, and
            // announce the total (an OnChange may watch a computed field).
            builder.OnChange(path => path.Collection(x => x.Lines).Field(x => x.Quantity), x => x.AnnounceQuantity);
            builder.OnChange(path => path.Field(x => x.Category), x => x.ClearRemark);
            builder.OnChange(path => path.Field(x => x.Total), x => x.AnnounceTotal);
        });

        this.RegisterModelDefinition<CmpMisuse>(builder =>
        {
            builder.Field(x => x.Trigger);
            builder.Field(x => x.Result, f => f.Computed());
            builder.Field(x => x.Plain);
            builder.Collection(x => x.Items, items => items.Item<CmpMisuseItem>(item => item.Field(x => x.Name)));
            builder.Computed(path => path.Field(x => x.Trigger), x => x.Compute);
            builder.OnChange(path => path.Field(x => x.Result), x => x.AnnounceResult);
        });

        // Value is computed on an A entry, entered on a B entry.
        this.RegisterModelDefinition<CmpDoc>(builder => builder.Collection(x => x.Entries, entries => entries
            .Item<CmpEntryA>("A", a => a.Field(x => x.Value, f => f.Computed()))
            .Item<CmpEntryB>("B", b => b.Field(x => x.Value))));

        this.RegisterModelDefinition<CmpLedger>(builder =>
        {
            builder.Field(x => x.Title);
            builder.Field(x => x.Total, f => f.Computed());
            builder.Collection(x => x.Lines, lines => lines.Item<CmpLine>(DefineLine));
            builder.Computed(path => path.Collection(x => x.Lines).Field(x => x.LineTotal), x => x.RecalculateTotal);
            builder.Computed(path => path.Collection(x => x.Lines).Any(), x => x.RecalculateTotal);
            builder.Migration("v1", m => m.Backfill(KVTarget.Root.Seg("Title"), _ => "migrated"));
        });
    }

    private KVNodeDefinition Definition => this.CreateRegistry().Get<CmpOrder>();

    // ── On edits: like OnChange ─────────────────────────────────────────────────

    [Fact]
    public void Computed_RecalculatesOnEdits_LikeOnChange()
    {
        var order = this.Seeded();

        order.Patch(KVPatchOperation.Set("/Lines/a/Quantity", 3m));
        order.Lines.GetById("a")!.LineTotal.Should().Be(30m);
        order.Total.Should().Be(35m);

        var added = order.Lines.Create("c");
        added.Quantity = 1m;
        added.Price = 50m;
        order.Total.Should().Be(85m);
        order.LineCount.Should().Be(3);
        order.Stats.MaxPrice.Should().Be(50m);

        order.Lines.RemoveById("c");
        order.Total.Should().Be(35m);
        order.LineCount.Should().Be(2);
    }

    [Fact]
    public void Computed_Field_IsPatchReadOnly_AndMarkedInTheDefinition()
    {
        var order = this.Seeded();
        var field = this.CreateRegistry().Get<CmpOrder>().FindField("Total")!;

        var act = () => order.Patch(KVPatchOperation.Set("/Total", 1m));

        act.Should().Throw<InvalidOperationException>().WithMessage("*patch read-only*");
        field.IsComputed.Should().BeTrue();
        field.IsPatchReadOnly.Should().BeTrue();
    }

    [Fact]
    public void OnChange_WatchingAComputedField_RunsOnEdits()
    {
        var order = this.Seeded();
        order.DequeueEvents();

        order.Lines.GetById("b")!.Price = 7m;

        order.DequeueEvents().Should().ContainEquivalentOf(new CmpTotalChanged(27m));
    }

    [Theory]
    [InlineData(CmpMisuseMode.WritePlainField, "*wrote 'Plain', which is not a computed field*")]
    [InlineData(CmpMisuseMode.RaiseEvent, "*raised 'CmpTotalChanged'*")]
    [InlineData(CmpMisuseMode.AddItem, "*structural change (Added)*")]
    [InlineData(CmpMisuseMode.DiscardPath, "*replaced the data*")]
    public void Computed_Reaction_ThatDoesMoreThanRecalculate_Throws(CmpMisuseMode mode, string message)
    {
        var root = this.CreateRoot<CmpMisuse>();
        root.Mode = mode;

        var act = () => root.Trigger = 1;

        act.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    [Fact]
    public void Computed_Write_TriggersOnChange_WhichMayHaveSideEffects()
    {
        var root = this.CreateRoot<CmpMisuse>();
        root.Mode = CmpMisuseMode.WriteComputed;

        root.Trigger = 4;

        root.Result.Should().Be(8);
        root.Plain.Should().Be("announced 8", "the OnChange on the computed field runs under its own rules");
        root.DequeueEvents().Should().ContainSingle();
    }

    // A computed field never blocks a reset or discard of what holds it: it is recalculated instead.
    [Fact]
    public void DiscardPatch_OfAnItemWithAComputedField_IsAllowed_AndRecalculated()
    {
        var order = this.Seeded();
        order.Lines.GetById("a")!.Quantity = 5m;
        order.Total.Should().Be(55m);

        order.Patch(KVPatchOperation.Discard("/Lines/a"));

        order.Lines.GetById("a")!.LineTotal.Should().Be(20m);
        order.Total.Should().Be(25m);
    }

    [Fact]
    public void ResetPatch_OfAnItemWithAComputedField_IsAllowed_AndRecalculated()
    {
        var order = this.Seeded();

        order.Patch(KVPatchOperation.Reset("/Lines/a"));

        order.Lines.GetById("a")!.LineTotal.Should().Be(0m);
        order.Total.Should().Be(5m);
    }

    [Fact]
    public void DiscardPatch_OfAComputedFieldCalculatedFromOutside_RecalculatesIt()
    {
        // MaxPrice sits in the Stats group but is calculated over the lines, which keep the draft's change.
        var order = this.Seeded();
        AddLine(order, "c", 1m, 50m);
        order.Stats.MaxPrice.Should().Be(50m);

        order.Patch(KVPatchOperation.Discard("/Stats"));

        order.Stats.MaxPrice.Should().Be(50m, "recalculated, not reverted to the committed 10");
    }

    [Fact]
    public void DiscardPatch_OfTheComputedFieldItself_RecalculatesIt()
    {
        var order = this.Seeded();
        AddLine(order, "c", 1m, 50m);

        order.Patch(KVPatchOperation.Discard("/Total"));

        order.Total.Should().Be(75m, "recalculated from the lines the draft still holds, not reverted to the committed 25");
    }

    // ── In a rebase: not a conflict, recalculated after the merge ───────────────

    [Fact]
    public void BeginRebase_WithTheDefinition_ReportsAComputedField_AsAFixedComputedEntry()
    {
        // Bob doubles line a; Alice adds line c: both changed the total.
        var (alice, v2, commit) = this.Branch(
            alice: a => AddLine(a, "c", 1m, 50m),
            bob: b => b.Lines.GetById("a")!.Quantity = 4m);
        var overlay = alice.RootModel().Overlay;

        var outcome = overlay.BeginRebase(v2, [commit], this.Definition);

        outcome.Should().Be(KVRebaseOutcome.CanAutomerge, "a computed field is no choice");
        var total = overlay.Conflicts.Single(c => c.Path == "Total");
        total.Kind.Should().Be(KVConflictKind.Computed);
        total.IsFixed.Should().BeTrue();
        total.RequiresResolution.Should().BeFalse();
        total.MainValue!.Value.Should().Be(45m);
        total.OursValue!.Value.Should().Be(75m);
        overlay.Conflicts.Single(c => c.Path == "Lines/a/LineTotal").Kind.Should().Be(KVConflictKind.Computed, "inside an item too");
        overlay.Conflicts.Single(c => c.Path == "Lines/a/Quantity").Kind.Should().Be(KVConflictKind.Incoming);

        var choose = () => overlay.ResolveConflict("Total", KVConflictResolution.Ours);
        choose.Should().Throw<InvalidOperationException>().WithMessage("*computed field, recalculated*");
    }

    // The field is found through the item's $type: the same key is computed on one type, entered on another.
    [Fact]
    public void BeginRebase_WithTheDefinition_TellsAComputedField_ByTheItemsType()
    {
        var v1 = new KVSnapshot();
        v1.Data["Entries/$items"] = KVValue.FromObject(new[] { "a", "b" });
        v1.Data["Entries/a/$type"] = "A";
        v1.Data["Entries/b/$type"] = "B";
        v1.Data["Entries/a/Value"] = KVValue.FromObject(1m);
        v1.Data["Entries/b/Value"] = KVValue.FromObject(1m);
        var overlay = KVOverlay.Create(v1.Clone(), "alice");
        overlay.Set("Entries/a/Value", KVValue.FromObject(2m));
        overlay.Set("Entries/b/Value", KVValue.FromObject(2m));
        var commit = new KVCommit { CommitId = Guid.NewGuid(), PreviousCommitId = v1.LastCommitId, Timestamp = DateTimeOffset.UtcNow };
        commit.Changes["Entries/a/Value"] = KVValue.FromObject(3m);
        commit.Changes["Entries/b/Value"] = KVValue.FromObject(3m);
        var v2 = v1.Clone();
        v2.Apply(commit);

        overlay.BeginRebase(v2, [commit], this.CreateRegistry().Get<CmpDoc>());

        overlay.Conflicts.Single(c => c.Path == "Entries/a/Value").Kind.Should().Be(KVConflictKind.Computed);
        overlay.Conflicts.Single(c => c.Path == "Entries/b/Value").Kind.Should().Be(KVConflictKind.Value);
    }

    [Fact]
    public void BeginRebase_WithoutTheDefinition_ReportsTheComputedField_AsAValueConflict()
    {
        var (alice, v2, commit) = this.Branch(
            alice: a => AddLine(a, "c", 1m, 50m),
            bob: b => b.Lines.GetById("a")!.Quantity = 4m);
        var overlay = alice.RootModel().Overlay;

        var outcome = overlay.BeginRebase(v2, [commit]);

        outcome.Should().Be(KVRebaseOutcome.HasUnresolvedConflicts);
        overlay.Conflicts.Single(c => c.Path == "Total").Kind.Should().Be(KVConflictKind.Value);
    }

    [Fact]
    public void FinishRebase_RecalculatesWhatTheIncomingChangesMadeStale_AndReportsIt()
    {
        var (alice, v2, commit) = this.Branch(
            alice: a => AddLine(a, "c", 1m, 50m),
            bob: b => b.Lines.GetById("a")!.Quantity = 4m);
        alice.RootModel().Overlay.BeginRebase(v2, [commit], this.Definition);

        var result = alice.Recompute(alice.RootModel().Overlay.FinishRebase());

        alice.Lines.GetActiveItemIds().Should().Equal("a", "b", "c");
        alice.Lines.GetById("a")!.LineTotal.Should().Be(40m);
        alice.Total.Should().Be(95m, "Bob's line a (40) + line b (5) + Alice's line c (50)");
        alice.LineCount.Should().Be(3);
        alice.Stats.MaxPrice.Should().Be(50m);
        var change = result.Changes.Should().ContainSingle(c => c.Path == "Total").Subject;
        change.OldValue.Should().Be(45m, "the merged value: upstream's");
        change.NewValue.Should().Be(95m);
        alice.RootModel().Overlay.IsRebasing.Should().BeFalse();
    }

    [Fact]
    public void FinishRebase_RunsNoOnChangeReaction_EvenWhereItsInputsChanged()
    {
        // Bob's commit changes a quantity (announced) and the category (clears the remark); its reactions ran
        // when Bob made them. Alice kept her own remark.
        var (alice, v2, commit) = this.Branch(
            alice: a =>
            {
                AddLine(a, "c", 1m, 50m);
                a.Remark = "Alice's remark";
            },
            bob: b =>
            {
                b.Lines.GetById("a")!.Quantity = 4m;
                b.Category = "priority";
            });
        var overlay = alice.RootModel().Overlay;
        overlay.BeginRebase(v2, [commit], this.Definition);
        overlay.Conflicts.Single(c => c.Path == "Remark").OursValue!.Value.Should().Be("Alice's remark", "Bob's commit holds what his reaction did: the remark cleared");
        overlay.ResolveConflict("Remark", KVConflictResolution.Ours);
        alice.DequeueEvents();
        alice.Log.Clear();

        alice.Recompute(alice.RootModel().Overlay.FinishRebase());

        alice.Log.Should().Equal("RecalculateTotal");
        alice.PendingEvents.Should().BeEmpty("no quantity or total is announced again, though the total changed");
        alice.Remark.Should().Be("Alice's remark", "the category reaction does not clear it again");
        alice.Category.Should().Be("priority");
        alice.Total.Should().Be(95m);
    }

    [Fact]
    public void FinishRebase_DoesNotRunAComputedReaction_WhoseInputsUpstreamDidNotChange()
    {
        var (alice, v2, commit) = this.Branch(
            alice: a => a.Lines.GetById("b")!.Quantity = 2m,
            bob: b => b.Title = "Bob's title");
        alice.RootModel().Overlay.BeginRebase(v2, [commit], this.Definition);
        alice.Log.Clear();

        var result = alice.Recompute(alice.RootModel().Overlay.FinishRebase());

        alice.Log.Should().BeEmpty();
        result.Changes.Should().BeEmpty();
        alice.Title.Should().Be("Bob's title");
        alice.Total.Should().Be(30m, "Alice's own total stands: it already counts her change");
    }

    [Fact]
    public void FinishRebase_RecalculatesAChain_InnermostFirst()
    {
        // Bob changes line a's price, Alice line b's quantity: each line total is one side's, the order total
        // over them is stale on both sides.
        var (alice, v2, commit) = this.Branch(
            alice: a => a.Lines.GetById("b")!.Quantity = 3m,
            bob: b => b.Lines.GetById("a")!.Price = 100m);
        alice.RootModel().Overlay.BeginRebase(v2, [commit], this.Definition);

        alice.Recompute(alice.RootModel().Overlay.FinishRebase());

        alice.Lines.GetById("a")!.LineTotal.Should().Be(200m);
        alice.Lines.GetById("b")!.LineTotal.Should().Be(15m);
        alice.Total.Should().Be(215m);
        alice.Stats.MaxPrice.Should().Be(100m);
    }

    [Fact]
    public void FinishRebase_RecalculatesOverAnItemUpstreamAdded()
    {
        var (alice, v2, commit) = this.Branch(
            alice: a => a.Lines.GetById("b")!.Quantity = 3m,
            bob: b => AddLine(b, "u", 2m, 1m));
        var overlay = alice.RootModel().Overlay;
        overlay.BeginRebase(v2, [commit], this.Definition);
        overlay.Conflicts.Should().Contain(c => c.Path == "Lines/u" && c.Kind == KVConflictKind.IncomingItem);

        alice.Recompute(alice.RootModel().Overlay.FinishRebase());

        alice.Lines.GetActiveItemIds().Should().Equal("a", "b", "u");
        alice.Total.Should().Be(37m, "line a 20 + Alice's line b 15 + Bob's line u 2");
        alice.LineCount.Should().Be(3);
    }

    [Fact]
    public void FinishRebase_FromAPersistedRebaseState_StillRecalculates()
    {
        var (alice, v2, commit) = this.Branch(
            alice: a => AddLine(a, "c", 1m, 50m),
            bob: b => b.Lines.GetById("a")!.Quantity = 4m);
        var overlay = alice.RootModel().Overlay;
        overlay.BeginRebase(v2, [commit], this.Definition);

        var json = JsonSerializer.Serialize(new PersistedRebase(overlay.Snapshot, overlay.Changes, overlay.RebaseTarget!, overlay.Conflicts));
        var persisted = JsonSerializer.Deserialize<PersistedRebase>(json)!;
        var restored = KVOverlay.Create(persisted.BaseSnapshot, "alice");
        restored.Changes = persisted.Changes;
        restored.RestoreRebaseState(persisted.RebaseTarget, persisted.Conflicts);
        restored.Conflicts.Single(c => c.Path == "Total").Kind.Should().Be(KVConflictKind.Computed);

        var rebase = restored.FinishRebase();
        var reloaded = this.CreateRoot<CmpOrder>(new KVModelRoot(restored));
        reloaded.Recompute(rebase);

        reloaded.Total.Should().Be(95m);
    }

    [Fact]
    public void Recompute_ForARebase_StillInProgress_Throws()
    {
        var (alice, v2, commit) = this.Branch(
            alice: a => AddLine(a, "c", 1m, 50m),
            bob: b => b.Lines.GetById("a")!.Quantity = 4m);
        var overlay = alice.RootModel().Overlay;
        overlay.BeginRebase(v2, [commit], this.Definition);

        var act = () => alice.Recompute(this.FinishedElsewhere(v2, commit));

        act.Should().Throw<InvalidOperationException>().WithMessage("The rebase is still in progress*");
    }

    // An upstream item the draft has not seen yet: binding mid-rebase would fail, so the draft is bound after.
    [Fact]
    public void Recompute_OnADraftBoundAfterTheRebase_CoversAnUpstreamItem()
    {
        var (alice, v2, commit) = this.Branch(
            alice: a => a.Lines.GetById("b")!.Quantity = 3m,
            bob: b => AddLine(b, "u", 2m, 1m));
        var overlay = KVOverlay.Create(alice.RootModel().Snapshot.Clone(), "alice");
        overlay.Changes = alice.RootModel().Overlay.Changes;
        overlay.BeginRebase(v2, [commit], this.Definition);

        var rebase = overlay.FinishRebase();
        var bound = this.CreateRoot<CmpOrder>(new KVModelRoot(overlay));
        var result = bound.Recompute(rebase);

        bound.Total.Should().Be(37m);
        InlineSnapshot.Validate(KVText.Of(result.Changes), "~ Total: 27 (Decimal) → 37 (Decimal)");
    }

    [Fact]
    public void Recompute_RecalculatesAfterTheOverlayChangedDirectly_WithoutRunningOnChange()
    {
        var order = this.Seeded();
        order.RootModel().Overlay.Set("Lines/a/Quantity", new KVValue<decimal>(5m));
        order.DequeueEvents();
        order.Log.Clear();

        var result = order.Recompute();

        order.Lines.GetById("a")!.LineTotal.Should().Be(50m);
        order.Total.Should().Be(55m);
        order.Log.Should().Equal("RecalculateTotal");
        order.PendingEvents.Should().BeEmpty();
        InlineSnapshot.Validate(KVText.Of(result.Changes), """
            ~ Lines/a/LineTotal: 20 (Decimal) → 50 (Decimal)
            ~ Total: 25 (Decimal) → 55 (Decimal)
            """);
    }

    [Fact]
    public void DraftMigration_DoesNotReportAComputedField_AndRecomputeRecalculatesIt()
    {
        var definition = this.CreateRegistry().Get<CmpLedger>();
        var seed = this.CreateRoot<CmpLedger>();
        AddLine(seed, "a", 1m, 10m);
        seed.CommitSetup();
        var committed = seed.RootModel().Snapshot;

        var alice = this.CreateRoot<CmpLedger>(new KVModelRoot(KVOverlay.Create(committed.Clone(), "alice")));
        AddLine(alice, "b", 1m, 5m);
        var bob = this.CreateRoot<CmpLedger>(new KVModelRoot(KVOverlay.Create(committed.Clone(), "bob")));
        bob.Lines.GetById("a")!.Price = 20m;
        committed.Apply(bob.RootModel().Overlay.ToCommit(DateTimeOffset.UtcNow));
        var head = committed.Clone();
        KVMigrator.Migrate(head, definition);
        var draft = alice.RootModel().Overlay;

        var result = KVMigrator.RebaseDraft(draft, head, definition);
        var migrated = this.CreateRoot<CmpLedger>(new KVModelRoot(draft));
        migrated.Recompute();

        result.ResolvedConflicts.Should().BeEmpty("only the computed total conflicted");
        migrated.Title.Should().Be("migrated");
        migrated.Total.Should().Be(25m, "Bob's line a (20) + Alice's line b (5)");
    }

    private static void DefineLine(KVBindBuilder<CmpLine> line)
    {
        line.Field(x => x.Quantity);
        line.Field(x => x.Price);
        line.Field(x => x.LineTotal, f => f.Computed());
        line.Computed(path => path.Field(x => x.Quantity), x => x.RecalculateLineTotal);
        line.Computed(path => path.Field(x => x.Price), x => x.RecalculateLineTotal);
    }

    private static void AddLine(ICmpLines owner, string id, decimal quantity, decimal price)
    {
        var line = owner.Lines.Create(id);
        line.Quantity = quantity;
        line.Price = price;
    }

    // A result from another overlay's finished rebase over the same commit.
    private KVRebaseResult FinishedElsewhere(KVSnapshot v2, KVCommit commit)
    {
        var other = KVOverlay.Create(this.Seeded().RootModel().Snapshot.Clone(), "carol");
        other.BeginRebase(v2, [commit], this.Definition);
        return other.FinishRebase();
    }

    // Line a 2 × 10, line b 1 × 5: total 25.
    private CmpOrder Seeded()
    {
        var order = this.CreateRoot<CmpOrder>();
        order.Title = "Order";
        order.Category = "standard";
        order.Remark = "First remark";
        AddLine(order, "a", 2m, 10m);
        AddLine(order, "b", 1m, 5m);
        order.Total.Should().Be(25m);
        order.CommitSetup();
        order.DequeueEvents();
        order.Log.Clear();
        return order;
    }

    // Commits the seed, lets Alice and Bob edit it and commits Bob's draft. Alice's draft stays bound.
    private (CmpOrder Alice, KVSnapshot V2, KVCommit Commit) Branch(Action<CmpOrder> alice, Action<CmpOrder> bob)
    {
        var v1 = this.Seeded().RootModel().Snapshot;

        var aliceRoot = this.CreateRoot<CmpOrder>(new KVModelRoot(KVOverlay.Create(v1.Clone(), "alice")));
        alice(aliceRoot);
        var bobRoot = this.CreateRoot<CmpOrder>(new KVModelRoot(KVOverlay.Create(v1.Clone(), "bob")));
        bob(bobRoot);

        var commit = bobRoot.RootModel().Overlay.ToCommit(DateTimeOffset.UtcNow);
        var v2 = v1.Clone();
        v2.Apply(commit);
        return (aliceRoot, v2, commit);
    }

    private sealed record PersistedRebase(KVSnapshot BaseSnapshot, KVDictionary Changes, KVSnapshot RebaseTarget, List<KVConflict> Conflicts);
}

public sealed record CmpQuantityChanged(string Path);

public sealed record CmpTotalChanged(decimal Total);

public partial class CmpOrder : KVRootNode, ICmpLines
{
    // Which reactions ran, in order (not stored).
    public List<string> Log { get; } = [];

    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Category")]
    public partial string? Category { get; set; }

    [KVBind("Remark")]
    public partial string? Remark { get; set; }

    [KVBind("Total")]
    public partial decimal Total { get; set; }

    [KVBind("LineCount")]
    public partial int LineCount { get; set; }

    [KVBind("Stats")]
    public CmpStats Stats { get; } = new();

    [KVBind("Lines")]
    public KVCollectionNode<CmpLine> Lines { get; } = new();

    public void RecalculateTotal(KVChangeContext<CmpOrder> context)
    {
        if (this.Log.Count == 0 || this.Log[^1] != nameof(this.RecalculateTotal))
            this.Log.Add(nameof(this.RecalculateTotal));
        this.Total = this.Lines.Sum(line => line.LineTotal);
        this.LineCount = this.Lines.Count();
        this.Stats.MaxPrice = this.Lines.Select(line => line.Price).DefaultIfEmpty(0m).Max();
    }

    public void AnnounceQuantity(KVChangeContext<CmpOrder> context)
    {
        this.Log.Add(nameof(this.AnnounceQuantity));
        this.Raise(new CmpQuantityChanged(context.ChangedPath));
    }

    public void ClearRemark(KVChangeContext<CmpOrder> context)
    {
        this.Log.Add(nameof(this.ClearRemark));
        this.Remark = null;
    }

    public void AnnounceTotal(KVChangeContext<CmpOrder> context)
    {
        this.Log.Add(nameof(this.AnnounceTotal));
        this.Raise(new CmpTotalChanged(this.Total));
    }
}

public partial class CmpStats : KVFieldGroupNode
{
    [KVBind("MaxPrice")]
    public partial decimal MaxPrice { get; set; }
}

public partial class CmpLine : KVCollectionItemNode
{
    [KVBind("Quantity")]
    public partial decimal Quantity { get; set; }

    [KVBind("Price")]
    public partial decimal Price { get; set; }

    [KVBind("LineTotal")]
    public partial decimal LineTotal { get; set; }

    public void RecalculateLineTotal(KVChangeContext<CmpLine> context) => this.LineTotal = this.Quantity * this.Price;
}

public partial class CmpLedger : KVRootNode, ICmpLines
{
    [KVBind("Title")]
    public partial string? Title { get; set; }

    [KVBind("Total")]
    public partial decimal Total { get; set; }

    [KVBind("Lines")]
    public KVCollectionNode<CmpLine> Lines { get; } = new();

    public void RecalculateTotal(KVChangeContext<CmpLedger> context) => this.Total = this.Lines.Sum(line => line.LineTotal);
}

public partial class CmpDoc : KVRootNode
{
    [KVBind("Entries")]
    public KVCollectionNode<CmpEntry> Entries { get; } = new();
}

public partial class CmpEntry : KVCollectionItemNode
{
}

public partial class CmpEntryA : CmpEntry
{
    [KVBind("Value")]
    public partial decimal Value { get; set; }
}

public partial class CmpEntryB : CmpEntry
{
    [KVBind("Value")]
    public partial decimal Value { get; set; }
}

public partial class CmpMisuse : KVRootNode
{
    public CmpMisuseMode Mode { get; set; }

    [KVBind("Trigger")]
    public partial int Trigger { get; set; }

    [KVBind("Result")]
    public partial int Result { get; set; }

    [KVBind("Plain")]
    public partial string? Plain { get; set; }

    [KVBind("Items")]
    public KVCollectionNode<CmpMisuseItem> Items { get; } = new();

    public void Compute(KVChangeContext<CmpMisuse> context)
    {
        switch (this.Mode)
        {
            case CmpMisuseMode.WriteComputed:
                this.Result = this.Trigger * 2;
                break;
            case CmpMisuseMode.WritePlainField:
                this.Plain = "x";
                break;
            case CmpMisuseMode.RaiseEvent:
                this.Raise(new CmpTotalChanged(0m));
                break;
            case CmpMisuseMode.AddItem:
                this.Items.Create("x");
                break;
            case CmpMisuseMode.DiscardPath:
                this.Discard("/Plain");
                break;
        }
    }

    public void AnnounceResult(KVChangeContext<CmpMisuse> context)
    {
        this.Plain = $"announced {this.Result}";
        this.Raise(new CmpTotalChanged(this.Result));
    }
}

public partial class CmpMisuseItem : KVCollectionItemNode
{
    [KVBind("Name")]
    public partial string? Name { get; set; }
}
