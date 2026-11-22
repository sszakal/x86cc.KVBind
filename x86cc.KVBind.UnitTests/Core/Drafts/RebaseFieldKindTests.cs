using System.Text.Json;
using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core;

public enum RebaseLevel
{
    Low,
    Medium,
    High,
    Critical
}

// Rebase of a draft over another user's commit, for every kind of field, through the typed model: values are
// written by the generated accessors (so they are stored in their real form: tokens, enums, dates), optionally
// round-tripped through JSON as a stored draft is, and read back typed after the rebase finishes.
// Alice is the draft that rebases; Bob committed first.
public class RebaseFieldKindTests : KVModelTestBase
{
    public RebaseFieldKindTests()
    {
        this.RegisterModelDefinition<RebaseFieldsModel>(builder =>
        {
            builder.Field(x => x.Note);
            builder.Field(x => x.Text);
            builder.Field(x => x.Count);
            builder.Field(x => x.Amount);
            builder.Field(x => x.Ratio);
            builder.Field(x => x.Active);
            builder.Field(x => x.Day);
            builder.Field(x => x.Signed);
            builder.Field(x => x.Stamp);
            builder.Field(x => x.CallTime);
            builder.Field(x => x.Sla);
            builder.Field(x => x.Reference);
            builder.Field(x => x.Choice);
            builder.Field(x => x.Access);
            builder.Field(x => x.Tier, f => f.AllowedValues("A", "B", "C"));
            builder.Field(x => x.Territory, f => f.AllowedValues(1, 2, 3, 4, 5));
            builder.Field(x => x.Status, f => f.AllowedValues(SmartEnum.All, v => v!.Id, v => v!.Label));
            builder.Field(x => x.Compensation, f =>
            {
                f.AllowedValue(CompensationEmployeeType.Manager, "manager_flat", "Manager (Flat Fee)");
                f.AllowedValueComponent(CompensationEmployeeType.Assistant, "assistant_hourly", "Assistant (Hourly)", c => c
                    .Template("Assistant {Hours}h @ {Rate}")
                    .Placeholder<int>("Hours")
                    .Placeholder<decimal>("Rate"));
            });
            builder.Field(x => x.Deductible, f => f
                .AllowedValue("standard", "standard", "Standard")
                .AllowedValueComponent("custom", "custom", "Custom amount", c => c
                    .Template("Custom — {Amount:C} per occurrence")
                    .Placeholder<decimal>("Amount"))
                .AllowedValueComponent("split", "split", "Split", c => c
                    .Template("Split — {Property:C} property, {Liability:C} liability")
                    .Placeholder<decimal>("Property")
                    .Placeholder<decimal>("Liability")));
            builder.Field(x => x.Tags, f =>
            {
                f.AllowedElementValue<string>("urgent", "urgent", "Urgent");
                f.AllowedElementValue<string>("complex", "complex", "Complex");
                f.AllowedElementValue<string>("vip", "vip", "VIP");
                f.AllowedElementValue<string>("review", "review", "Review");
            });
            builder.Field(x => x.Statuses, f => f.AllowedElementValues(MoreStatuses.All, v => v.Id, v => v.Label));
            builder.Field(x => x.StatusList, f => f.AllowedElementValues(MoreStatuses.All, v => v.Id, v => v.Label));
            builder.Field(x => x.Choices, f => f.AllowedElementValues(Enum.GetValues<RebaseLevel>(), v => (int)v));
            builder.Field(x => x.Levels);
            builder.Field(x => x.Numbers);
            builder.Field(x => x.Codes);
        });
    }

    public static IEnumerable<object[]> ScalarCasesWithRoundTrip =>
        from c in ScalarCases from roundTrip in new[] { false, true } select new object[] { c, roundTrip };

    public static IEnumerable<object[]> ScalarCasesWithRoundTripAndSide =>
        from c in ScalarCases
        from roundTrip in new[] { false, true }
        from side in new[] { KVConflictResolution.Ours, KVConflictResolution.Theirs }
        select new object[] { c, roundTrip, side };

    public static IEnumerable<object[]> ArrayCasesWithRoundTrip =>
        from c in ArrayCases from roundTrip in new[] { false, true } select new object[] { c, roundTrip };

    public static IEnumerable<object[]> ArrayCasesWithRoundTripAndSide =>
        from c in ArrayCases
        from roundTrip in new[] { false, true }
        from side in new[] { KVConflictResolution.Ours, KVConflictResolution.Theirs }
        select new object[] { c, roundTrip, side };

    // Every scalar kind, with a base, an ours and a theirs value that all differ.
    private static IReadOnlyList<FieldCase> ScalarCases { get; } =
    [
        FieldCase.Of<string?>("string", "Text", (m, v) => m.Text = v, m => m.Text, "base", "ours", "theirs"),
        FieldCase.Of<int?>("int", "Count", (m, v) => m.Count = v, m => m.Count, 1, 2, 3),
        FieldCase.Of<decimal?>("decimal", "Amount", (m, v) => m.Amount = v, m => m.Amount, 1.5m, 2.25m, 3.125m),
        FieldCase.Of<double?>("double", "Ratio", (m, v) => m.Ratio = v, m => m.Ratio, 0.1, 0.25, 0.5),
        FieldCase.Of<bool?>("bool", "Active", (m, v) => m.Active = v, m => m.Active, null, true, false),
        FieldCase.Of<DateOnly?>("DateOnly", "Day", (m, v) => m.Day = v, m => m.Day, new DateOnly(2026, 1, 1), new DateOnly(2026, 2, 2), new DateOnly(2026, 3, 3)),
        FieldCase.Of<DateTimeOffset?>(
            "DateTimeOffset",
            "Signed",
            (m, v) => m.Signed = v,
            m => m.Signed,
            new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.FromHours(2)),
            new DateTimeOffset(2026, 1, 2, 17, 30, 0, TimeSpan.FromHours(-5))),
        FieldCase.Of<DateTime?>(
            "DateTime",
            "Stamp",
            (m, v) => m.Stamp = v,
            m => m.Stamp,
            new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 4, 1, 8, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 5, 1, 8, 0, 0, DateTimeKind.Utc)),
        FieldCase.Of<TimeOnly?>("TimeOnly", "CallTime", (m, v) => m.CallTime = v, m => m.CallTime, new TimeOnly(9, 0), new TimeOnly(10, 30), new TimeOnly(14, 15)),
        FieldCase.Of<TimeSpan?>("TimeSpan", "Sla", (m, v) => m.Sla = v, m => m.Sla, TimeSpan.FromHours(1), TimeSpan.FromDays(2), TimeSpan.FromMinutes(210)),
        FieldCase.Of<Guid?>(
            "Guid",
            "Reference",
            (m, v) => m.Reference = v,
            m => m.Reference,
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            Guid.Parse("33333333-3333-3333-3333-333333333333")),
        FieldCase.Of<FieldChoice?>("enum", "Choice", (m, v) => m.Choice = v, m => m.Choice, FieldChoice.First, FieldChoice.Second, FieldChoice.Third),
        FieldCase.Of<PvtAccess?>("flags enum", "Access", (m, v) => m.Access = v, m => m.Access, PvtAccess.Read, PvtAccess.Read | PvtAccess.Write, PvtAccess.Share),
        FieldCase.Of<string?>("allowed string values", "Tier", (m, v) => m.Tier = v, m => m.Tier, "A", "B", "C"),
        FieldCase.Of<int?>("allowed int values", "Territory", (m, v) => m.Territory = v, m => m.Territory, 1, 2, 3),
        FieldCase.Of<SmartEnum?>("smart enum (tokens)", "Status", (m, v) => m.Status = v, m => m.Status, SmartEnum.First, SmartEnum.Second, SmartEnum.Third),
        FieldCase.Of<CompensationEmployeeType?>(
            "enum with a placeholder component",
            "Compensation",
            (m, v) => m.Compensation = v,
            m => m.Compensation,
            null,
            CompensationEmployeeType.Manager,
            CompensationEmployeeType.Assistant),
        FieldCase.Of<string?>("string tokens with placeholder components", "Deductible", (m, v) => m.Deductible = v, m => m.Deductible, "standard", "custom", "split"),
    ];

    // Every kind of array field, each with four distinct elements a, b, c, d.
    private static IReadOnlyList<ArrayCase> ArrayCases { get; } =
    [
        ArrayCase.Of("string tokens (multi-select)", "Tags", (m, v) => m.Tags = v, m => m.Tags, "urgent", "complex", "vip", "review"),
        ArrayCase.Of("smart enum tokens", "Statuses", (m, v) => m.Statuses = v, m => m.Statuses, MoreStatuses.Open, MoreStatuses.Pending, MoreStatuses.Closed, MoreStatuses.Archived),
        ArrayCase.Of("smart enum token list", "StatusList", (m, v) => m.StatusList = v?.ToList(), m => m.StatusList, MoreStatuses.Open, MoreStatuses.Pending, MoreStatuses.Closed, MoreStatuses.Archived),
        ArrayCase.Of("int-token enums", "Choices", (m, v) => m.Choices = v, m => m.Choices, RebaseLevel.Low, RebaseLevel.Medium, RebaseLevel.High, RebaseLevel.Critical),
        ArrayCase.Of("plain enums", "Levels", (m, v) => m.Levels = v, m => m.Levels, RebaseLevel.Low, RebaseLevel.Medium, RebaseLevel.High, RebaseLevel.Critical),
        ArrayCase.Of("plain ints", "Numbers", (m, v) => m.Numbers = v, m => m.Numbers, 10, 20, 30, 40),
        ArrayCase.Of("plain string list", "Codes", (m, v) => m.Codes = v?.ToList(), m => m.Codes, "a", "b", "c", "d"),
    ];

    // ── Scalars ──────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(ScalarCasesWithRoundTripAndSide))]
    public void Scalar_BothChangedToDifferentValues_IsAValueConflict_ResolvedWithEitherSide(FieldCase field, bool roundTrip, KVConflictResolution side)
    {
        var overlay = this.Rebase(
            seed: m => field.Set(m, field.Base), alice: m => field.Set(m, field.Ours), bob: m => field.Set(m, field.Theirs), roundTrip, out var outcome);

        outcome.Should().Be(KVRebaseOutcome.HasUnresolvedConflicts);
        var conflict = overlay.Conflicts.Should().ContainSingle().Subject;
        conflict.Path.Should().Be(field.Path);
        conflict.Kind.Should().Be(KVConflictKind.Value);

        overlay.ResolveConflict(field.Path, side);
        overlay.FinishRebase();

        ShouldRead(field.Get(this.Reread(overlay)), side == KVConflictResolution.Ours ? field.Ours : field.Theirs);
    }

    [Theory]
    [MemberData(nameof(ScalarCasesWithRoundTrip))]
    public void Scalar_BothChangedToTheSameValue_IsConverged_WithNothingToChoose(FieldCase field, bool roundTrip)
    {
        var overlay = this.Rebase(
            seed: m => field.Set(m, field.Base), alice: m => field.Set(m, field.Ours), bob: m => field.Set(m, field.Ours), roundTrip, out var outcome);

        outcome.Should().Be(KVRebaseOutcome.CanAutomerge);
        var entry = overlay.Conflicts.Should().ContainSingle().Subject;
        entry.Path.Should().Be(field.Path);
        entry.Kind.Should().Be(KVConflictKind.Converged);
        entry.IsFixed.Should().BeTrue();

        overlay.FinishRebase();
        ShouldRead(field.Get(this.Reread(overlay)), field.Ours);
        overlay.Changes.Should().NotContainKey(field.Path);
    }

    [Theory]
    [MemberData(nameof(ScalarCasesWithRoundTripAndSide))]
    public void Scalar_OnlyUpstreamChanged_IsIncoming_AcceptedOrRejected(FieldCase field, bool roundTrip, KVConflictResolution side)
    {
        var overlay = this.Rebase(
            seed: m => field.Set(m, field.Base), alice: m => m.Note = "alice", bob: m => field.Set(m, field.Theirs), roundTrip, out var outcome);

        outcome.Should().Be(KVRebaseOutcome.CanAutomerge);
        var incoming = overlay.Conflicts.Should().ContainSingle().Subject;
        incoming.Path.Should().Be(field.Path);
        incoming.Kind.Should().Be(KVConflictKind.Incoming);
        incoming.Resolution.Should().Be(KVConflictResolution.Theirs, "an incoming change is accepted by default");

        overlay.ResolveConflict(field.Path, side);
        overlay.FinishRebase();

        var root = this.Reread(overlay);
        ShouldRead(field.Get(root), side == KVConflictResolution.Theirs ? field.Theirs : field.Base);
        root.Note.Should().Be("alice");
    }

    // ── Arrays ───────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(ArrayCasesWithRoundTrip))]
    public void Array_BothSetTheSameElementsInTheSameOrder_IsConverged(ArrayCase field, bool roundTrip)
    {
        var overlay = this.Rebase(
            seed: m => field.Set(m, [field.A]), alice: m => field.Set(m, [field.A, field.B]), bob: m => field.Set(m, [field.A, field.B]), roundTrip, out var outcome);

        outcome.Should().Be(KVRebaseOutcome.CanAutomerge);
        overlay.Conflicts.Should().ContainSingle().Which.Kind.Should().Be(KVConflictKind.Converged);

        overlay.FinishRebase();
        ShouldRead(field.Get(this.Reread(overlay)), new[] { field.A, field.B });
    }

    // The same elements in a different order: the order is the only difference, so the user picks the side
    // whose order they want, and the entry says it is an order mismatch.
    [Theory]
    [MemberData(nameof(ArrayCasesWithRoundTripAndSide))]
    public void Array_BothSetTheSameElementsInADifferentOrder_IsAnElementOrderConflict(ArrayCase field, bool roundTrip, KVConflictResolution side)
    {
        var overlay = this.Rebase(
            seed: m => field.Set(m, [field.A]),
            alice: m => field.Set(m, [field.A, field.B, field.C]),
            bob: m => field.Set(m, [field.C, field.B, field.A]),
            roundTrip,
            out var outcome);

        outcome.Should().Be(KVRebaseOutcome.HasUnresolvedConflicts);
        var conflict = overlay.Conflicts.Should().ContainSingle().Subject;
        conflict.Path.Should().Be(field.Path);
        conflict.Kind.Should().Be(KVConflictKind.ElementOrder);
        conflict.RequiresResolution.Should().BeTrue();
        conflict.MergedValue.Should().BeNull();

        overlay.ResolveConflict(field.Path, side);
        overlay.FinishRebase();

        ShouldRead(
            field.Get(this.Reread(overlay)),
            side == KVConflictResolution.Ours ? new[] { field.A, field.B, field.C } : new[] { field.C, field.B, field.A });
    }

    // Alice removed a and added c, Bob added d: the changes do not overlap, so the whole array is one entry,
    // resolved by default as ours + theirs — the target's order without what Alice removed, then her additions.
    [Theory]
    [MemberData(nameof(ArrayCasesWithRoundTrip))]
    public void Array_AddsAndRemovesOnBothSides_AreOneElementMergeEntry_KeepingBothByDefault(ArrayCase field, bool roundTrip)
    {
        var overlay = this.Rebase(
            seed: m => field.Set(m, [field.A, field.B]),
            alice: m => field.Set(m, [field.B, field.C]),
            bob: m => field.Set(m, [field.A, field.B, field.D]),
            roundTrip,
            out var outcome);

        outcome.Should().Be(KVRebaseOutcome.CanAutomerge, "the default resolution merges both sides");
        var entry = overlay.Conflicts.Should().ContainSingle().Subject;
        entry.Path.Should().Be(field.Path);
        entry.Kind.Should().Be(KVConflictKind.ElementMerge);
        entry.RequiresResolution.Should().BeTrue("the user may still choose a side");
        entry.Resolution.Should().Be(KVConflictResolution.Both);
        entry.MergedValue!.Value!.GetType().Should().Be(entry.OursValue!.Value!.GetType(), "the combined value keeps the field's stored shape");

        overlay.FinishRebase();
        ShouldRead(field.Get(this.Reread(overlay)), new[] { field.B, field.D, field.C });
    }

    [Theory]
    [MemberData(nameof(ArrayCasesWithRoundTripAndSide))]
    public void Array_ElementMerge_CanBeResolvedWithEitherSideInstead(ArrayCase field, bool roundTrip, KVConflictResolution side)
    {
        var overlay = this.Rebase(
            seed: m => field.Set(m, [field.A, field.B]),
            alice: m => field.Set(m, [field.B, field.C]),
            bob: m => field.Set(m, [field.A, field.B, field.D]),
            roundTrip,
            out _);

        overlay.ResolveConflict(field.Path, side);
        overlay.FinishRebase();

        ShouldRead(
            field.Get(this.Reread(overlay)),
            side == KVConflictResolution.Ours ? new[] { field.B, field.C } : new[] { field.A, field.B, field.D });
    }

    [Theory]
    [MemberData(nameof(ArrayCasesWithRoundTrip))]
    public void Array_ElementsAddedAndRemovedOnBothSides_AreEachKeptOnce(ArrayCase field, bool roundTrip)
    {
        // Both added c and both removed nothing in common; Alice also added b, Bob also added d.
        var overlay = this.Rebase(
            seed: m => field.Set(m, [field.A]),
            alice: m => field.Set(m, [field.A, field.B, field.C]),
            bob: m => field.Set(m, [field.A, field.C, field.D]),
            roundTrip,
            out _);

        overlay.Conflicts.Should().ContainSingle().Which.Kind.Should().Be(KVConflictKind.ElementMerge);
        overlay.FinishRebase();

        ShouldRead(field.Get(this.Reread(overlay)), new[] { field.A, field.C, field.D, field.B });
    }

    [Theory]
    [MemberData(nameof(ArrayCasesWithRoundTrip))]
    public void Array_BothAddedDifferentElementsToAnEmptyField_AreMerged(ArrayCase field, bool roundTrip)
    {
        var overlay = this.Rebase(
            seed: null, alice: m => field.Set(m, [field.A, field.B]), bob: m => field.Set(m, [field.C]), roundTrip, out var outcome);

        outcome.Should().Be(KVRebaseOutcome.CanAutomerge);
        overlay.Conflicts.Should().ContainSingle().Which.Kind.Should().Be(KVConflictKind.ElementMerge);
        overlay.FinishRebase();

        ShouldRead(field.Get(this.Reread(overlay)), new[] { field.C, field.A, field.B });
    }

    // Alice reordered the elements she kept as well as adding one: the changes overlap, so it is a plain choice.
    [Theory]
    [MemberData(nameof(ArrayCasesWithRoundTrip))]
    public void Array_AReorderCombinedWithOtherChanges_IsAValueConflict(ArrayCase field, bool roundTrip)
    {
        var overlay = this.Rebase(
            seed: m => field.Set(m, [field.A, field.B]),
            alice: m => field.Set(m, [field.B, field.A, field.C]),
            bob: m => field.Set(m, [field.A, field.B, field.D]),
            roundTrip,
            out var outcome);

        outcome.Should().Be(KVRebaseOutcome.HasUnresolvedConflicts);
        var conflict = overlay.Conflicts.Should().ContainSingle().Subject;
        conflict.Kind.Should().Be(KVConflictKind.Value);
        conflict.MergedValue.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(ArrayCasesWithRoundTrip))]
    public void Array_OnlyUpstreamChanged_IsIncoming(ArrayCase field, bool roundTrip)
    {
        var overlay = this.Rebase(
            seed: m => field.Set(m, [field.A]), alice: m => m.Note = "alice", bob: m => field.Set(m, [field.A, field.B]), roundTrip, out var outcome);

        outcome.Should().Be(KVRebaseOutcome.CanAutomerge);
        overlay.Conflicts.Should().ContainSingle().Which.Kind.Should().Be(KVConflictKind.Incoming);
        overlay.FinishRebase();

        ShouldRead(field.Get(this.Reread(overlay)), new[] { field.A, field.B });
    }

    [Fact]
    public void Array_WithDuplicateElements_IsAValueConflict()
    {
        var overlay = this.Rebase(
            seed: m => m.Numbers = [1], alice: m => m.Numbers = [1, 2, 2], bob: m => m.Numbers = [1, 3], roundTrip: false, out _);

        overlay.Conflicts.Should().ContainSingle().Which.Kind.Should().Be(KVConflictKind.Value, "set rules do not apply to a list with repeats");
    }

    [Fact]
    public void Array_ElementMerge_SurvivesAPersistedRebaseState()
    {
        var overlay = this.Rebase(
            seed: m => m.Tags = ["urgent", "complex"], alice: m => m.Tags = ["complex", "vip"], bob: m => m.Tags = ["urgent", "complex", "review"], roundTrip: true, out _);

        var json = JsonSerializer.Serialize(new PersistedRebase(overlay.Snapshot, overlay.Changes, overlay.RebaseTarget!, overlay.Conflicts));
        var persisted = JsonSerializer.Deserialize<PersistedRebase>(json)!;
        var restored = KVOverlay.Create(persisted.BaseSnapshot, "alice");
        restored.Changes = persisted.Changes;
        restored.RestoreRebaseState(persisted.RebaseTarget, persisted.Conflicts);

        var entry = restored.Conflicts.Should().ContainSingle().Subject;
        entry.Kind.Should().Be(KVConflictKind.ElementMerge);
        entry.Resolution.Should().Be(KVConflictResolution.Both);
        restored.HasUnresolvedConflicts.Should().BeFalse();

        restored.FinishRebase();
        this.Reread(restored).Tags.Should().Equal("complex", "review", "vip");
    }

    [Theory]
    [InlineData(KVConflictKind.Value)]
    [InlineData(KVConflictKind.ElementOrder)]
    public void Both_IsRejected_WhereTheSidesCannotBeCombined(KVConflictKind kind)
    {
        var overlay = kind == KVConflictKind.Value
            ? this.Rebase(seed: null, alice: m => m.Text = "ours", bob: m => m.Text = "theirs", roundTrip: false, out _)
            : this.Rebase(seed: null, alice: m => m.Tags = ["urgent", "vip"], bob: m => m.Tags = ["vip", "urgent"], roundTrip: false, out _);
        var path = overlay.Conflicts.Single().Path;

        var act = () => overlay.ResolveConflict(path, KVConflictResolution.Both);

        act.Should().Throw<InvalidOperationException>().WithMessage("Both is only valid*");
    }

    private static void ShouldRead(object? actual, object? expected)
    {
        if (expected is null)
        {
            actual.Should().BeNull();
            return;
        }

        actual.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
    }

    private static T RoundTrip<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    // Seeds and commits the base, lets Alice and Bob edit it, commits Bob's draft and starts Alice's rebase.
    private KVOverlay Rebase(
        Action<RebaseFieldsModel>? seed,
        Action<RebaseFieldsModel> alice,
        Action<RebaseFieldsModel> bob,
        bool roundTrip,
        out KVRebaseOutcome outcome)
    {
        var seedRoot = this.CreateRoot<RebaseFieldsModel>();
        seed?.Invoke(seedRoot);
        seedRoot.CommitSetup();
        var v1 = ((KVModelRoot)seedRoot.Model).Snapshot;

        var aliceModel = new KVModelRoot(KVOverlay.Create(v1.Clone(), "alice"));
        alice(this.CreateRoot<RebaseFieldsModel>(aliceModel));
        var bobModel = new KVModelRoot(KVOverlay.Create(v1.Clone(), "bob"));
        bob(this.CreateRoot<RebaseFieldsModel>(bobModel));

        var commit = bobModel.Overlay.ToCommit(DateTimeOffset.UtcNow);
        var v2 = v1.Clone();
        v2.Apply(commit);

        var overlay = aliceModel.Overlay;
        if (roundTrip)
        {
            // As a stored draft is read back: base, draft changes and the upstream commit through JSON.
            overlay = KVOverlay.Create(RoundTrip(v1), "alice");
            overlay.Changes = RoundTrip(aliceModel.Overlay.Changes);
            commit = RoundTrip(commit);
            v2 = RoundTrip(v2);
        }

        outcome = overlay.BeginRebase(v2, [commit]);
        return overlay;
    }

    private RebaseFieldsModel Reread(KVOverlay overlay) => this.CreateRoot<RebaseFieldsModel>(new KVModelRoot(overlay));

    public sealed class FieldCase
    {
        private FieldCase(string name, string path, Action<RebaseFieldsModel, object?> set, Func<RebaseFieldsModel, object?> get, object? @base, object? ours, object? theirs)
        {
            this.Name = name;
            this.Path = path;
            this.Set = set;
            this.Get = get;
            this.Base = @base;
            this.Ours = ours;
            this.Theirs = theirs;
        }

        public string Name { get; }

        public string Path { get; }

        public Action<RebaseFieldsModel, object?> Set { get; }

        public Func<RebaseFieldsModel, object?> Get { get; }

        public object? Base { get; }

        public object? Ours { get; }

        public object? Theirs { get; }

        public static FieldCase Of<T>(string name, string path, Action<RebaseFieldsModel, T> set, Func<RebaseFieldsModel, T> get, T @base, T ours, T theirs) =>
            new(name, path, (m, v) => set(m, (T)v!), m => get(m), @base, ours, theirs);

        public override string ToString() => this.Name;
    }

    public sealed class ArrayCase
    {
        private ArrayCase(string name, string path, Action<RebaseFieldsModel, object[]> set, Func<RebaseFieldsModel, object?> get, object a, object b, object c, object d)
        {
            this.Name = name;
            this.Path = path;
            this.SetElements = set;
            this.Get = get;
            this.A = a;
            this.B = b;
            this.C = c;
            this.D = d;
        }

        public string Name { get; }

        public string Path { get; }

        public Func<RebaseFieldsModel, object?> Get { get; }

        public object A { get; }

        public object B { get; }

        public object C { get; }

        public object D { get; }

        private Action<RebaseFieldsModel, object[]> SetElements { get; }

        public static ArrayCase Of<T>(string name, string path, Action<RebaseFieldsModel, T[]?> set, Func<RebaseFieldsModel, IEnumerable<T>?> get, T a, T b, T c, T d)
            where T : notnull =>
            new(name, path, (m, v) => set(m, [.. v.Cast<T>()]), m => get(m), a, b, c, d);

        public void Set(RebaseFieldsModel model, object[] elements) => this.SetElements(model, elements);

        public override string ToString() => this.Name;
    }

    private sealed record PersistedRebase(KVSnapshot BaseSnapshot, KVDictionary Changes, KVSnapshot RebaseTarget, List<KVConflict> Conflicts);
}

public sealed class MoreStatuses : IEquatable<MoreStatuses>
{
    public static readonly MoreStatuses Open = new("open", "Open");

    public static readonly MoreStatuses Pending = new("pending", "Pending");

    public static readonly MoreStatuses Closed = new("closed", "Closed");

    public static readonly MoreStatuses Archived = new("archived", "Archived");

    private MoreStatuses(string id, string label)
    {
        this.Id = id;
        this.Label = label;
    }

    public static IReadOnlyList<MoreStatuses> All { get; } = [Open, Pending, Closed, Archived];

    public string Id { get; }

    public string Label { get; }

    public bool Equals(MoreStatuses? other) => other is not null && string.Equals(this.Id, other.Id, StringComparison.Ordinal);

    public override bool Equals(object? obj) => this.Equals(obj as MoreStatuses);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(this.Id);

    public override string ToString() => this.Id;
}

public partial class RebaseFieldsModel : KVRootNode
{
    [KVBind("Note")]
    public partial string? Note { get; set; }

    [KVBind("Text")]
    public partial string? Text { get; set; }

    [KVBind("Count")]
    public partial int? Count { get; set; }

    [KVBind("Amount")]
    public partial decimal? Amount { get; set; }

    [KVBind("Ratio")]
    public partial double? Ratio { get; set; }

    [KVBind("Active")]
    public partial bool? Active { get; set; }

    [KVBind("Day")]
    public partial DateOnly? Day { get; set; }

    [KVBind("Signed")]
    public partial DateTimeOffset? Signed { get; set; }

    [KVBind("Stamp")]
    public partial DateTime? Stamp { get; set; }

    [KVBind("CallTime")]
    public partial TimeOnly? CallTime { get; set; }

    [KVBind("Sla")]
    public partial TimeSpan? Sla { get; set; }

    [KVBind("Reference")]
    public partial Guid? Reference { get; set; }

    [KVBind("Choice")]
    public partial FieldChoice? Choice { get; set; }

    [KVBind("Access")]
    public partial PvtAccess? Access { get; set; }

    [KVBind("Tier")]
    public partial string? Tier { get; set; }

    [KVBind("Territory")]
    public partial int? Territory { get; set; }

    [KVBind("Status")]
    public partial SmartEnum? Status { get; set; }

    [KVBind("Compensation")]
    public partial CompensationEmployeeType? Compensation { get; set; }

    [KVBind("Deductible")]
    public partial string? Deductible { get; set; }

    [KVBind("Tags")]
    public partial string[]? Tags { get; set; }

    [KVBind("Statuses")]
    public partial MoreStatuses[]? Statuses { get; set; }

    [KVBind("StatusList")]
    public partial List<MoreStatuses>? StatusList { get; set; }

    [KVBind("Choices")]
    public partial RebaseLevel[]? Choices { get; set; }

    [KVBind("Levels")]
    public partial RebaseLevel[]? Levels { get; set; }

    [KVBind("Numbers")]
    public partial int[]? Numbers { get; set; }

    [KVBind("Codes")]
    public partial List<string>? Codes { get; set; }
}
