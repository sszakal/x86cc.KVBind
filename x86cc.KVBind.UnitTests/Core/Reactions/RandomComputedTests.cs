using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

// Totals of totals: whatever users do, each one is what adding everything up from scratch gives. That holds after every
// edit, for drafts that are stored and rebased, and after a migration.
public class RandomComputedTests
{
    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 150)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void EveryTotal_IsWhatACountFromScratchGives(int seed)
    {
        var random = new Random(seed);
        var head = Filled(random);
        var history = new List<KVCommit>();
        var drafts = new KVOverlay?[2];

        for (var step = 0; step < 50; step++)
        {
            var user = random.Next(drafts.Length);
            var draft = DraftScenarios.Reload(drafts[user] ?? KVOverlay.Create(head.Clone(), "user" + user));
            drafts[user] = draft;
            var bill = Bind(draft);
            for (var edits = random.Next(1, 4); edits > 0; edits--)
            {
                var did = Edit(bill, random);
                ShouldAddUp(bill, $"seed {seed}, step {step}: {did}");
            }

            if (random.Next(3) > 0) continue;
            if (draft.BaseCommitId != head.LastCommitId)
            {
                var missing = history.SkipWhile(commit => commit.PreviousCommitId != draft.BaseCommitId).ToList();
                draft.BeginRebase(head.Clone(), missing, Bill.Schema);
                draft = drafts[user] = DraftScenarios.Reload(draft);
                var mine = string.Join(", ", draft.Changes.Keys);
                var entries = string.Join(", ", draft.Conflicts.Select(conflict => $"{conflict.Kind} {conflict.Path}"));
                foreach (var conflict in draft.Conflicts.Where(conflict => !conflict.IsFixed).ToList())
                    draft.ResolveConflict(conflict.Path, random.Next(2) == 0 ? KVConflictResolution.Ours : KVConflictResolution.Theirs);
                var rebase = draft.FinishRebase();
                bill = Bind(draft);
                bill.Recompute(rebase);
                ShouldAddUp(bill, $"seed {seed}, step {step}: rebase over {missing.Count} commits ({entries}) of a draft with {mine}");
            }

            var commit = DraftScenarios.Stored(bill.CommitAnything(DateTimeOffset.UnixEpoch));
            head.Apply(commit);
            history.Add(commit);
            drafts[user] = null;
            ShouldAddUp(Bind(KVOverlay.Create(head.Clone(), "reader")), $"seed {seed}, step {step}: commit");
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void AfterAMigrationOfWhatIsAddedUp_RecomputeCorrectsEveryTotal(int seed)
    {
        var random = new Random(seed);
        var head = Filled(random);
        var bill = Bind(KVOverlay.Create(head.Clone(), "ann"));
        for (var edits = 0; edits < 5; edits++) Edit(bill, random);
        var draft = DraftScenarios.Reload(bill.Model.Overlay);
        KVMigration[] migrations = [KVMigration.Define("no discounts", steps => steps.Remove(KVTarget.Root.Seg("Groups").AnyItem().Seg("Discount")))];
        MigrateNow.Snapshot(head, migrations);

        MigrateNow.Draft(draft, head, migrations);
        bill = Bind(draft);
        bill.Recompute();

        bill.Groups.Should().OnlyContain(group => group.Discount == 0);
        ShouldAddUp(bill, $"seed {seed}");
    }

    // There is nothing to decide about what both did, but the count upstream stored does not include what else the draft did.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatBothUsersDidAlike_IsCountedOnce(bool remove)
    {
        var head = new KVSnapshot();
        var bill = KVRootNode.CreateNew<Bill>(KVOverlay.Create(head, "author"), Bill.Schema);
        bill.Groups.Create("a").Lines.Create("x");
        bill.Groups.Create("b");
        head.Apply(bill.Model.Overlay.ToCommit(DateTimeOffset.UnixEpoch));
        var draft = KVOverlay.Create(head.Clone(), "ann");
        Alike(Bind(draft)).Groups.GetById("b")!.Lines.Create("z");
        var commit = Alike(Bind(KVOverlay.Create(head.Clone(), "bob"))).Model.Overlay.ToCommit(DateTimeOffset.UnixEpoch);
        head.Apply(commit);

        draft.BeginRebase(head.Clone(), [commit], Bill.Schema).Should().Be(KVRebaseOutcome.CanAutomerge);
        draft = DraftScenarios.Reload(draft);
        var rebase = draft.FinishRebase();
        bill = Bind(draft);
        bill.Recompute(rebase);

        bill.LineCount.Should().Be(remove ? 1 : 3);
        ShouldAddUp(bill, "both did the same");

        Bill Alike(Bill target)
        {
            if (remove) target.Groups.GetById("a")!.Lines.RemoveById("x");
            else target.Groups.GetById("a")!.Lines.Create("y");
            return target;
        }
    }

    private static Bill Bind(KVOverlay overlay) => KVRootNode.Create<Bill>(overlay, Bill.Schema);

    private static KVSnapshot Filled(Random random)
    {
        var snapshot = new KVSnapshot();
        var bill = KVRootNode.CreateNew<Bill>(KVOverlay.Create(snapshot, "author"), Bill.Schema);
        for (var edits = 0; edits < 12; edits++) Edit(bill, random);
        snapshot.Apply(bill.Model.Overlay.ToCommit(DateTimeOffset.UnixEpoch));
        return snapshot;
    }

    private static void ShouldAddUp(Bill bill, string because)
    {
        foreach (var group in bill.Groups)
        {
            foreach (var line in group.Lines) line.Amount.Should().Be(line.Quantity * line.Price, "{0} ({1})", because, line.Model.DataPath);
            group.Subtotal.Should().Be(group.Lines.Sum(line => line.Quantity * line.Price) + (group.Fee?.Value ?? 0) - group.Discount, "{0} ({1})", because, group.Model.DataPath);
        }

        bill.Total.Should().Be(bill.Groups.Sum(group => group.Lines.Sum(line => line.Quantity * line.Price) + (group.Fee?.Value ?? 0) - group.Discount), "{0} (Total)", because);
        bill.LineCount.Should().Be(bill.Groups.Sum(group => group.Lines.Count()), "{0} (LineCount)", because);
    }

    // One edit, by a patch or from code.
    private static string Edit(Bill bill, Random random)
    {
        var path = "/Groups/" + "abc"[random.Next(3)];
        var id = path[^1..];
        var number = random.Next(1, 20);
        if (bill.Groups.GetById(id) is not { } group) return Send(KVPatchOperation.Add("/Groups", new KVAddPatchPayload(id)));

        var line = $"{path}/Lines/{"xyz"[random.Next(3)]}";
        if (random.Next(5) < 3)
        {
            if (group.Lines.GetById(line[^1..]) is not { } item) return Send(KVPatchOperation.Add(path + "/Lines", new KVAddPatchPayload(line[^1..])));
            switch (random.Next(9))
            {
                case 0: return Send(KVPatchOperation.Remove(line));
                case 1: return Send(KVPatchOperation.Discard(line));
                case 2: return Send(KVPatchOperation.Discard(line + "/Quantity"));
                case 3: return Send(KVPatchOperation.Reset(line));
                case 4: return Send(KVPatchOperation.Unset(line + "/Price"));
                case 5: return Send(KVPatchOperation.Set(line + "/Quantity", number));
                case 6: return Send(KVPatchOperation.Discard(line + "/Amount"));
                case 7:
                    item.Quantity = number;
                    return $"code {line}/Quantity";
                default: return Send(KVPatchOperation.Set(line + "/Price", number));
            }
        }

        switch (random.Next(12))
        {
            case 0: return Send(KVPatchOperation.Remove(path));
            case 1: return Send(KVPatchOperation.Reset(path));
            case 2: return Send(KVPatchOperation.Discard(path));
            case 3: return Send(KVPatchOperation.Discard(path + "/Lines"));
            case 4: return Send(KVPatchOperation.Init(path + "/Fee", "FEE"));
            case 5: return Send(KVPatchOperation.Drop(path + "/Fee"));
            case 6 when group.Fee is not null: return Send(KVPatchOperation.Set(path + "/Fee/Value", number));
            case 7: return Send(KVPatchOperation.Move(path, 0));
            case 8 when random.Next(3) == 0: return Send(KVPatchOperation.Discard("/"));
            case 9:
                group.Fee = new BillFee();
                group.Fee.Value = number;
                return $"code {path}/Fee";
            case 10: return Send(KVPatchOperation.Remove(path), KVPatchOperation.Add("/Groups", new KVAddPatchPayload(id)), KVPatchOperation.Set(path + "/Discount", number));
            default: return Send(KVPatchOperation.Set(path + "/Discount", number));
        }

        string Send(params KVPatchOperation[] operations)
        {
            bill.Patch(operations);
            return string.Join(", ", operations.Select(operation => $"{operation.OperationCode} {operation.Path}"));
        }
    }
}

public partial class Bill : KVRootNode
{
    public static KVNodeDefinition Schema { get; } = Build();

    [KVBind("Total")]
    public partial decimal Total { get; set; }

    [KVBind("LineCount")]
    public partial int LineCount { get; set; }

    [KVBind("Groups")]
    public KVCollectionNode<BillGroup> Groups { get; } = new();

    public void AddUp(KVChangeContext<Bill> context) => this.Total = this.Groups.Sum(group => group.Subtotal);

    public void CountLines(KVChangeContext<Bill> context) => this.LineCount = this.Groups.Sum(group => group.Lines.Count());

    private static KVNodeDefinition Build()
    {
        var bill = new KVBindBuilder<Bill>();
        bill.Field(x => x.Total, f => f.Computed());
        bill.Field(x => x.LineCount, f => f.Computed());
        bill.Collection(x => x.Groups, groups => groups.Item<BillGroup>("GROUP", BillGroup.Define));
        bill.Computed(path => path.Collection(x => x.Groups).Field(x => x.Subtotal), x => x.AddUp);
        bill.Computed(path => path.Collection(x => x.Groups).Any(), x => x.AddUp);
        bill.Computed(path => path.Collection(x => x.Groups).Any(), x => x.CountLines);
        bill.Computed(path => path.Collection(x => x.Groups).Collection(x => x.Lines).Any(), x => x.CountLines);
        return bill.Build();
    }
}

public partial class BillGroup : KVCollectionItemNode
{
    [KVBind("Discount")]
    public partial decimal Discount { get; set; }

    [KVBind("Subtotal")]
    public partial decimal Subtotal { get; set; }

    [KVBind("Fee")]
    public partial BillFee? Fee { get; internal set; }

    [KVBind("Lines")]
    public KVCollectionNode<BillLine> Lines { get; } = new();

    public static void Define(KVBindBuilder<BillGroup> group)
    {
        group.Field(x => x.Discount, f => f.Default(1));
        group.Field(x => x.Subtotal, f => f.Computed());
        group.NestedNode(x => x.Fee, fee => fee.Bind<BillFee>("FEE", f => f.Field(x => x.Value, v => v.Default(5))));
        group.Collection(x => x.Lines, lines => lines.Item<BillLine>("LINE", line =>
        {
            line.Field(x => x.Quantity, f => f.Default(1));
            line.Field(x => x.Price);
            line.Field(x => x.Amount, f => f.Computed());
            line.Computed(path => path.Field(x => x.Quantity), x => x.Multiply);
            line.Computed(path => path.Field(x => x.Price), x => x.Multiply);
        }));
        group.Computed(path => path.Field(x => x.Discount), x => x.AddUp);
        group.Computed(path => path.NestedNode(x => x.Fee).Any(), x => x.AddUp);
        group.Computed(path => path.NestedNode(x => x.Fee).Field(x => x.Value), x => x.AddUp);
        group.Computed(path => path.Collection(x => x.Lines).Any(), x => x.AddUp);
        group.Computed(path => path.Collection(x => x.Lines).Field(x => x.Amount), x => x.AddUp);
    }

    public void AddUp(KVChangeContext<BillGroup> context) => this.Subtotal = this.Lines.Sum(line => line.Amount) + (this.Fee?.Value ?? 0) - this.Discount;
}

public partial class BillFee : KVNestedNode
{
    [KVBind("Value")]
    public partial decimal Value { get; set; }
}

public partial class BillLine : KVCollectionItemNode
{
    [KVBind("Quantity")]
    public partial decimal Quantity { get; set; }

    [KVBind("Price")]
    public partial decimal Price { get; set; }

    [KVBind("Amount")]
    public partial decimal Amount { get; set; }

    public void Multiply(KVChangeContext<BillLine> context) => this.Amount = this.Quantity * this.Price;
}
