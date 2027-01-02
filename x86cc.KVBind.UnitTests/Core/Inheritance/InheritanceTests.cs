using AwesomeAssertions;
using Meziantou.Framework.InlineSnapshotTesting;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;

namespace x86cc.KVBind.UnitTests.Core.Inheritance;

// A "contract" aggregate where a child inherits root members from its parent (master) read-only:
//   Reference   — normal editable field
//   MasterTerms — inherited field (required)
//   Header      — inherited field group (Region, Currency)
//   Parties     — inherited collection (Name)
//   Signatory   — inherited nested node (Person | Company)
public class InheritanceTests
{
    [Fact]
    public void Child_reads_inherited_values_from_the_parent()
    {
        var child = BindChild(BuildDefinition(), ParentSnapshot());

        child.MasterTerms.Should().Be("Net 30");
        child.Header.Region.Should().Be("EU");
        child.Header.Currency.Should().Be("EUR");
        child.Parties.Single().Name.Should().Be("Acme");
        var signatory = child.Signatory.Should().BeOfType<PersonSignatory>().Subject;
        signatory.Name.Should().Be("Jane");
        signatory.Title.Should().Be("CEO");
    }

    [Fact]
    public void Child_can_edit_non_inherited_fields()
    {
        var child = BindChild(BuildDefinition(), ParentSnapshot());

        child.Reference = "CHILD-1";

        child.Reference.Should().Be("CHILD-1");
    }

    [Fact]
    public void Child_write_to_inherited_field_throws()
    {
        var child = BindChild(BuildDefinition(), ParentSnapshot());

        var act = () => child.MasterTerms = "tampered";

        act.Should().Throw<InvalidOperationException>().WithMessage("Path 'MasterTerms' is inherited from the parent and is read-only.");
    }

    [Fact]
    public void Child_write_into_inherited_subtrees_throws()
    {
        var child = BindChild(BuildDefinition(), ParentSnapshot());

        ((Action)(() => child.Header.Region = "US")).Should().Throw<InvalidOperationException>().WithMessage("Path 'Header/Region' is inherited from the parent and is read-only.");
        var partyId = Guid.NewGuid();
        ((Action)(() => child.Parties.Create(partyId))).Should().Throw<InvalidOperationException>().WithMessage($"Path 'Parties/{partyId}/$type' is inherited from the parent and is read-only.");
        ((Action)(() => child.Signatory!.Name = "Other")).Should().Throw<InvalidOperationException>().WithMessage("Path 'Signatory/Name' is inherited from the parent and is read-only.");
    }

    // A rejected edit must leave the objects as they were too, not only the draft.
    [Fact]
    public void Rejected_edits_of_inherited_members_change_nothing()
    {
        var parent = ParentSnapshot();
        parent.Data["Parties/$items"] = KVValue.FromObject(new[] { "pa", "pb" });
        parent.Data["Parties/pb/$type"] = "ContractParty";
        parent.Data["Parties/pb/Name"] = "Beta";
        var child = BindChild(BuildDefinition(), parent);
        var party = child.Parties.GetById("pa")!;
        var signatory = child.Signatory!;
        var log = new List<string>();
        void Try(string edit, Action apply)
        {
            var error = "accepted";
            try
            {
                apply();
            }
            catch (InvalidOperationException exception)
            {
                error = exception.Message;
            }

            var parties = string.Join(", ", child.Parties.Select(item => $"{item.ItemId()} {item.Name}"));
            log.Add($"{edit}: {error}\n  {child.MasterTerms} | {child.Header.Region} | {parties} | {child.Signatory?.Name}, same objects: {ReferenceEquals(party, child.Parties.GetById("pa")) && ReferenceEquals(signatory, child.Signatory)}");
        }

        Try("terms", () => child.MasterTerms = "x");
        Try("region", () => child.Header.Region = "x");
        Try("reset header", () => child.Header.Reset());
        Try("create", () => child.Parties.Create("new"));
        Try("remove", () => child.Parties.RemoveById("pa"));
        Try("move", () => child.Parties.MoveById("pb", 0));
        Try("rename", () => party.Name = "x");
        Try("reset item", () => party.Reset());
        Try("other signatory", () => child.Signatory = new CompanySignatory());
        Try("no signatory", () => child.Signatory = null);
        Try("sign as", () => signatory.Name = "x");

        InlineSnapshot.Validate(new SnapshotText(string.Join('\n', log)), """
            terms: Path 'MasterTerms' is inherited from the parent and is read-only.
              Net 30 | EU | pa Acme, pb Beta | Jane, same objects: True
            region: Path 'Header/Region' is inherited from the parent and is read-only.
              Net 30 | EU | pa Acme, pb Beta | Jane, same objects: True
            reset header: Path 'Header' is inherited from the parent and is read-only.
              Net 30 | EU | pa Acme, pb Beta | Jane, same objects: True
            create: Path 'Parties/new/$type' is inherited from the parent and is read-only.
              Net 30 | EU | pa Acme, pb Beta | Jane, same objects: True
            remove: Path 'Parties/pa' is inherited from the parent and is read-only.
              Net 30 | EU | pa Acme, pb Beta | Jane, same objects: True
            move: Path 'Parties/$items' is inherited from the parent and is read-only.
              Net 30 | EU | pa Acme, pb Beta | Jane, same objects: True
            rename: Path 'Parties/pa/Name' is inherited from the parent and is read-only.
              Net 30 | EU | pa Acme, pb Beta | Jane, same objects: True
            reset item: Path 'Parties/pa' is inherited from the parent and is read-only.
              Net 30 | EU | pa Acme, pb Beta | Jane, same objects: True
            other signatory: Path 'Signatory' is inherited from the parent and is read-only.
              Net 30 | EU | pa Acme, pb Beta | Jane, same objects: True
            no signatory: Path 'Signatory' is inherited from the parent and is read-only.
              Net 30 | EU | pa Acme, pb Beta | Jane, same objects: True
            sign as: Path 'Signatory/Name' is inherited from the parent and is read-only.
              Net 30 | EU | pa Acme, pb Beta | Jane, same objects: True
            """);
        child.Model.Overlay.Changes.Keys.Should().NotContain(path => IsInheritedPath(path));
    }

    [Fact]
    public void Patch_targeting_an_inherited_path_throws()
    {
        var child = BindChild(BuildDefinition(), ParentSnapshot());

        var act = () => child.Patch(KVPatchOperation.Set("/MasterTerms", "tampered"));

        act.Should().Throw<InvalidOperationException>().WithMessage("Path 'MasterTerms' is inherited from the parent and is read-only.");
    }

    [Fact]
    public void Inherited_values_never_appear_in_draft_changes_or_commits()
    {
        var child = BindChild(BuildDefinition(), ParentSnapshot());

        child.Reference = "CHILD-1";

        var changes = child.GetAllChanges().Changes;
        InlineSnapshot.Validate(KVText.Of(changes), "+ Reference");

        var commit = child.CreateCommit(DateTimeOffset.UtcNow);
        commit.Changes.Keys.Should().Contain("Reference");
        commit.Changes.Keys.Should().NotContain(key =>
            key == "MasterTerms" || key.StartsWith("Header") || key.StartsWith("Parties") || key.StartsWith("Signatory"));
    }

    [Fact]
    public void Master_without_a_parent_can_edit_the_same_members()
    {
        var overlay = KVOverlay.Create(new KVSnapshot(), "master");
        var master = KVRootNode.Create<Contract>(overlay, BuildDefinition()); // no parent → editable

        master.MasterTerms = "Net 60";
        master.Header.Region = "APAC";
        var party = master.Parties.Create(Guid.NewGuid());
        party.Name = "Globex";

        master.MasterTerms.Should().Be("Net 60");
        master.Header.Region.Should().Be("APAC");
        master.Parties.Single().Name.Should().Be("Globex");
    }

    [Fact]
    public void Child_validation_sees_inherited_values_and_passes_when_the_parent_is_valid()
    {
        var definition = BuildDefinition();

        // Parent supplies the required (inherited) MasterTerms → child validates clean.
        BindChild(definition, ParentSnapshot()).Validate().Errors.Should().BeEmpty();

        // Parent missing it → the inherited required field surfaces as an error (effective read participates).
        var bareParent = new KVSnapshot();
        var errors = BindChild(definition, bareParent).Validate().Errors;
        InlineSnapshot.Validate(KVText.Of(errors), "MasterTerms: required: 'MasterTerms' is required.");
    }

    [Fact]
    public void CreateNew_child_does_not_default_into_inherited_members()
    {
        // A child created fresh with a parent must not try to seed/default inherited members (would throw).
        var overlay = KVOverlay.Create(new KVSnapshot(), "child");
        overlay.MarkAsChild();
        var act = () => KVRootNode.CreateNew<Contract>(overlay, BuildDefinition(), ParentSnapshot());

        act.Should().NotThrow();
    }

    [Fact]
    public void Builder_rejects_inherited_on_a_non_root_member()
    {
        var builder = new KVBindBuilder<Contract>();

        var act = () => builder.FieldGroup(
            x => x.Header,
            group => group.Field(x => x.Region, f => f.Inherited()),
            options => { });

        act.Should().Throw<InvalidOperationException>().WithMessage("Inherited members can only be declared on the root definition ('Region').");
    }

    [Fact]
    public void Inherited_field_default_applies_on_master_but_is_skipped_on_a_child()
    {
        var definition = BuildDefinition();

        // Master (no parent) created fresh → the inherited field's default applies; it is editable.
        var masterOverlay = KVOverlay.Create(new KVSnapshot(), "master");
        var master = KVRootNode.CreateNew<Contract>(masterOverlay, definition);
        master.MasterTerms.Should().Be("DEFAULT-TERMS");

        // Child (with parent) created fresh → the default is skipped; the value is inherited from the parent.
        var childOverlay = KVOverlay.Create(new KVSnapshot(), "child");
        childOverlay.MarkAsChild();
        var child = KVRootNode.CreateNew<Contract>(childOverlay, definition, ParentSnapshot());
        child.MasterTerms.Should().Be("Net 30");
    }

    [Fact]
    public void Detach_copies_parent_data_into_the_child_and_makes_it_editable()
    {
        var child = BindChild(BuildDefinition(), ParentSnapshot());

        // Before detach: inherited, read-only.
        ((Action)(() => child.MasterTerms = "x")).Should().Throw<InvalidOperationException>().WithMessage("Path 'MasterTerms' is inherited from the parent and is read-only.");

        child.Detach();

        // The full inherited subtree was copied in and is now the child's own.
        child.MasterTerms.Should().Be("Net 30");
        child.Header.Region.Should().Be("EU");
        child.Parties.Single().Name.Should().Be("Acme");
        child.Signatory.Should().BeOfType<PersonSignatory>().Which.Name.Should().Be("Jane");

        // Edits now succeed and diverge from the (former) parent.
        child.MasterTerms = "Net 90";
        child.MasterTerms.Should().Be("Net 90");

        // The copied values (and the edit) are real draft changes / committable.
        var commit = child.CreateCommit(DateTimeOffset.UtcNow);
        commit.Changes.Keys.Should().Contain(new[] { "MasterTerms", "Header/Region", "Parties/$items", "Signatory/$type" });
        commit.Changes["MasterTerms"].Value.Should().Be("Net 90");
    }

    [Fact]
    public void Clear_after_a_detach_makes_it_a_child_again()
    {
        var marked = KVOverlay.Create(new KVSnapshot(), "child");
        marked.MarkAsChild();
        var committed = new KVSnapshot();
        committed.Apply(marked.ToCommit(DateTimeOffset.UnixEpoch));
        var child = KVRootNode.Create<Contract>(KVOverlay.Create(committed, "child"), BuildDefinition(), ParentSnapshot());
        child.Detach();
        child.Header.Region = "own";

        child.Clear();

        child.Model.Overlay.HasChanges.Should().BeFalse();
        child.Header.Region.Should().Be("EU");
        child.Parties.Single().Name.Should().Be("Acme");
        child.Signatory!.Name.Should().Be("Jane");
        child.Invoking(c => c.Header.Region = "own").Should().Throw<InvalidOperationException>().WithMessage("Path 'Header/Region' is inherited from the parent and is read-only.");
    }

    [Fact]
    public void Detach_persists_after_commit_and_rebind_without_a_parent()
    {
        var definition = BuildDefinition();
        var childSnapshot = new KVSnapshot();

        var overlay = KVOverlay.Create(childSnapshot.Clone(), "child");
        overlay.MarkAsChild();
        var child = KVRootNode.Create<Contract>(overlay, definition, ParentSnapshot());
        child.Detach();
        child.MasterTerms = "Net 90";
        childSnapshot.Apply(child.CreateCommit(DateTimeOffset.UtcNow));

        // Rebind WITHOUT a parent: the formerly-inherited values persist and are editable.
        var reboundOverlay = KVOverlay.Create(childSnapshot.Clone(), "child");
        var rebound = KVRootNode.Create<Contract>(reboundOverlay, definition);
        rebound.MasterTerms.Should().Be("Net 90");
        rebound.Header.Region.Should().Be("EU");

        rebound.MasterTerms = "Net 120";
        rebound.MasterTerms.Should().Be("Net 120");
    }

    [Fact]
    public void Detach_without_a_parent_is_a_noop()
    {
        var overlay = KVOverlay.Create(new KVSnapshot(), "master");
        var master = KVRootNode.Create<Contract>(overlay, BuildDefinition());

        master.Detach();

        master.GetAllChanges().Changes.Should().BeEmpty();
    }

    [Fact]
    public void A_marked_child_bound_without_a_parent_throws()
    {
        var overlay = KVOverlay.Create(new KVSnapshot(), "child");
        overlay.MarkAsChild();

        var act = () => KVRootNode.Create<Contract>(overlay, BuildDefinition());

        act.Should().Throw<InvalidOperationException>().WithMessage("This aggregate is a child and must be bound with its parent snapshot.");
    }

    [Fact]
    public void An_unmarked_master_bound_with_a_parent_throws()
    {
        var overlay = KVOverlay.Create(new KVSnapshot(), "master");

        var act = () => KVRootNode.Create<Contract>(overlay, BuildDefinition(), ParentSnapshot());

        act.Should().Throw<InvalidOperationException>().WithMessage("This aggregate is not a child; a parent snapshot cannot be supplied.");
    }

    [Fact]
    public void CreateChild_produces_a_marked_child_that_reads_the_parent()
    {
        var definition = BuildDefinition();

        // A committed master, holding the inherited data.
        var parent = KVRootNode.Create<Contract>(KVOverlay.Create(ParentSnapshot(), "master"), definition);

        var child = parent.CreateChild<Contract>();

        // The child reads the parent's inherited values…
        child.MasterTerms.Should().Be("Net 30");
        child.Header.Region.Should().Be("EU");

        // …its own non-inherited fields are editable…
        child.Reference = "CHILD-1";
        child.Reference.Should().Be("CHILD-1");

        // …and its first commit carries the child mark.
        var commit = child.CreateCommit(DateTimeOffset.UtcNow);
        commit.Changes.Keys.Should().Contain("$parent");
    }

    [Fact]
    public void Detach_removes_the_mark_so_a_later_bind_needs_no_parent()
    {
        var definition = BuildDefinition();
        var childSnapshot = new KVSnapshot();
        var overlay = KVOverlay.Create(childSnapshot.Clone(), "child");
        overlay.MarkAsChild();
        var child = KVRootNode.Create<Contract>(overlay, definition, ParentSnapshot());

        child.Detach();
        childSnapshot.Apply(child.CreateCommit(DateTimeOffset.UtcNow));

        // The mark is gone → binding without a parent now succeeds (and with a parent now throws).
        var rebind = () => KVRootNode.Create<Contract>(KVOverlay.Create(childSnapshot.Clone(), "child"), definition);
        rebind.Should().NotThrow();
        var rebindWithParent = () => KVRootNode.Create<Contract>(KVOverlay.Create(childSnapshot.Clone(), "child"), definition, ParentSnapshot());
        rebindWithParent.Should().Throw<InvalidOperationException>().WithMessage("This aggregate is not a child; a parent snapshot cannot be supplied.");
    }

    [Fact]
    public void Rebase_of_a_child_leaves_inherited_fields_untouched()
    {
        var definition = BuildDefinition();
        var (overlay, childBase) = ChildOverlayForRebase(definition, ParentSnapshot());

        overlay.TryGet("MasterTerms", out var before);
        before!.Value.Should().Be("Net 30"); // inherited read works before rebase

        // Draft edits a non-inherited field; upstream changed a *different* non-inherited field.
        overlay.Set("Status", "in_review");
        var upstream = new KVCommit { CommitId = Guid.NewGuid(), PreviousCommitId = childBase.LastCommitId, Timestamp = DateTimeOffset.UtcNow };
        upstream.Changes["Reference"] = "R1";
        var target = childBase.Clone();
        target.Apply(upstream);

        overlay.BeginRebase(target, new[] { upstream }).Should().Be(KVRebaseOutcome.CanAutomerge);

        // No conflict touches an inherited path or the child mark; inherited reads still resolve to the parent.
        overlay.Conflicts.Should().NotContain(c => c.Path == "$parent" || IsInheritedPath(c.Path));
        overlay.TryGet("MasterTerms", out var during);
        during!.Value.Should().Be("Net 30");

        overlay.FinishRebase();

        // Non-inherited rebase resolved normally; inherited fields still come from the parent.
        overlay.TryGet("Reference", out var refv);
        refv!.Value.Should().Be("R1");   // incoming accepted
        overlay.TryGet("Status", out var stv);
        stv!.Value.Should().Be("in_review"); // our draft preserved
        overlay.TryGet("MasterTerms", out var after);
        after!.Value.Should().Be("Net 30");
        overlay.TryGet("Header/Region", out var region);
        region!.Value.Should().Be("EU");
    }

    [Fact]
    public void Rebase_of_a_child_with_a_non_inherited_conflict_resolves_normally()
    {
        var definition = BuildDefinition();
        var (overlay, childBase) = ChildOverlayForRebase(definition, ParentSnapshot());

        // Both sides edit the same non-inherited field → a real conflict.
        overlay.Set("Status", "ours");
        var upstream = new KVCommit { CommitId = Guid.NewGuid(), PreviousCommitId = childBase.LastCommitId, Timestamp = DateTimeOffset.UtcNow };
        upstream.Changes["Status"] = "theirs";
        var target = childBase.Clone();
        target.Apply(upstream);

        overlay.BeginRebase(target, new[] { upstream }).Should().Be(KVRebaseOutcome.HasUnresolvedConflicts);

        overlay.Conflicts.Should().Contain(c => c.Path == "Status");
        overlay.Conflicts.Should().NotContain(c => c.Path == "$parent" || IsInheritedPath(c.Path));

        overlay.ResolveConflict("Status", KVConflictResolution.Ours);
        overlay.FinishRebase();

        overlay.TryGet("Status", out var stv);
        stv!.Value.Should().Be("ours"); // our resolution stuck
        overlay.TryGet("MasterTerms", out var mt);
        mt!.Value.Should().Be("Net 30"); // inherited survives
    }

    // A child's whole life at random: whatever it does, inherited members follow the parent and never enter its
    // data; once detached it owns a copy that later parent changes, commits and rebases leave alone.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void A_child_never_holds_inherited_data_until_it_is_detached(int seed)
    {
        var random = new Random(seed);
        var definition = BuildDefinition();
        var parent = ParentSnapshot();
        var marked = KVOverlay.Create(new KVSnapshot(), "child");
        marked.MarkAsChild();
        var snapshot = new KVSnapshot();
        snapshot.Apply(marked.ToCommit(DateTimeOffset.UtcNow));

        for (var step = 0; step < 40; step++)
        {
            var overlay = KVOverlay.Create(DraftScenarios.Stored(snapshot), "child");
            var child = KVRootNode.Create<Contract>(overlay, definition, parent);
            child.Patch(random.Next(3) switch
            {
                0 => KVPatchOperation.Set("/Reference", $"R{step}"),
                1 => KVPatchOperation.Set("/Status", $"S{step}"),
                _ => KVPatchOperation.Unset("/Reference"),
            });
            foreach (var forbidden in new[]
                     {
                         KVPatchOperation.Set("/Header/Region", "US"), KVPatchOperation.Remove("/Parties/pa"), KVPatchOperation.Drop("/Signatory"),
                         KVPatchOperation.Init("/Signatory", "COMPANY"), KVPatchOperation.Reset("/Parties/pa"), KVPatchOperation.Add("/Parties", new KVAddPatchPayload("new")),
                     })
            {
                child.Invoking(c => c.Patch(forbidden)).Should().Throw<InvalidOperationException>();
            }

            overlay.Changes.Keys.Should().NotContain(path => IsInheritedPath(path));
            child.GetAllChanges().Changes.Should().NotContain(change => IsInheritedPath(change.Path));
            snapshot.Apply(child.CommitAnything(DateTimeOffset.UtcNow));
            snapshot.Data.Keys.Should().NotContain(path => IsInheritedPath(path));
            parent.Data["Header/Region"] = $"Region {step}";
            KVRootNode.Create<Contract>(KVOverlay.Create(snapshot, "child"), definition, parent).Header.Region.Should().Be($"Region {step}");
        }

        var detaching = KVOverlay.Create(snapshot.Clone(), "child");
        KVRootNode.Create<Contract>(detaching, definition, parent).Detach();
        detaching = DraftScenarios.Reload(detaching);

        // Someone else commits to the child meanwhile; the detached copy survives the rebase.
        var upstream = KVOverlay.Create(snapshot.Clone(), "other");
        upstream.Set("Status", "theirs");
        var commit = upstream.ToCommit(DateTimeOffset.UtcNow);
        snapshot.Apply(commit);
        detaching.BeginRebase(snapshot.Clone(), [commit]).Should().Be(KVRebaseOutcome.CanAutomerge);
        detaching.FinishRebase();
        snapshot.Apply(detaching.ToCommit(DateTimeOffset.UtcNow));
        parent.Data["Header/Region"] = "changed after";

        var own = KVRootNode.Create<Contract>(KVOverlay.Create(snapshot, "child"), definition);
        own.Header.Region.Should().Be("Region 39");
        own.Parties.Single().Name.Should().Be("Acme");
        own.Signatory!.Name.Should().Be("Jane");
        own.Status.Should().Be("theirs");
    }

    // The overlay was bound as a child before; what the rebase brought in must not stay hidden behind the parent.
    [Fact]
    public void A_draft_rebased_over_a_detach_shows_the_childs_own_values_at_once()
    {
        var definition = BuildDefinition();
        var parent = ParentSnapshot();
        var marked = KVOverlay.Create(new KVSnapshot(), "child");
        marked.MarkAsChild();
        var head = new KVSnapshot();
        head.Apply(marked.ToCommit(DateTimeOffset.UnixEpoch));
        var draft = KVRootNode.Create<Contract>(KVOverlay.Create(head.Clone(), "ann"), definition, parent);
        draft.Status = "ann's";
        var detached = KVRootNode.Create<Contract>(KVOverlay.Create(head.Clone(), "bob"), definition, parent);
        detached.Detach();
        detached.Header.Region = "bob's";
        var commit = detached.CreateCommit(DateTimeOffset.UnixEpoch);
        head.Apply(commit);

        var overlay = draft.Model.Overlay;
        overlay.BeginRebase(head, [commit], definition);
        draft.Recompute(overlay.FinishRebase());

        (draft.Header.Region, draft.Status).Should().Be(("bob's", "ann's"));
        draft.Header.Region = "changed";
        KVRootNode.Create<Contract>(overlay, definition).Header.Region.Should().Be("changed");
    }

    private static KVNodeDefinition BuildDefinition()
    {
        var builder = new KVBindBuilder<Contract>();
        builder.Field(x => x.Reference);
        builder.Field(x => x.Status);
        builder.Field(x => x.MasterTerms, f => f
            .Inherited()
            .Default("DEFAULT-TERMS")
            .Validation(p => p.For<ContractProfile>(r => r.Required())));
        builder.FieldGroup(
            x => x.Header,
            group =>
            {
                group.Field(x => x.Region);
                group.Field(x => x.Currency);
            },
            options => options.Inherited());
        builder.Collection(x => x.Parties, collection =>
        {
            collection.Inherited();
            collection.Item<ContractParty>(item => item.Field(x => x.Name));
        });
        builder.NestedNode(x => x.Signatory, nested =>
        {
            nested.Inherited();
            nested.Bind<PersonSignatory>("PERSON", p =>
            {
                p.Field(x => x.Name);
                p.Field(x => x.Title);
            });
            nested.Bind<CompanySignatory>("COMPANY", c =>
            {
                c.Field(x => x.Name);
                c.Field(x => x.RegistrationNo);
            });
        });
        return builder.Build();
    }

    // The parent (master) committed snapshot, with values at the inherited paths.
    private static KVSnapshot ParentSnapshot()
    {
        var snapshot = new KVSnapshot { LastCommitId = Guid.NewGuid() };
        snapshot.Data["MasterTerms"] = "Net 30";
        snapshot.Data["Header/Region"] = "EU";
        snapshot.Data["Header/Currency"] = "EUR";
        snapshot.Data["Parties/$items"] = KVValue.FromObject(new[] { "pa" });
        snapshot.Data["Parties/pa/$type"] = "ContractParty";
        snapshot.Data["Parties/pa/Name"] = "Acme";
        snapshot.Data["Signatory/$type"] = "PERSON";
        snapshot.Data["Signatory/Name"] = "Jane";
        snapshot.Data["Signatory/Title"] = "CEO";
        return snapshot;
    }

    private static Contract BindChild(KVNodeDefinition definition, KVSnapshot parent, KVSnapshot? childSnapshot = null)
    {
        var overlay = KVOverlay.Create((childSnapshot ?? new KVSnapshot()).Clone(), "child");
        overlay.MarkAsChild(); // a child binding requires the mark under the authoritative rule
        return KVRootNode.Create<Contract>(overlay, definition, parent);
    }

    // ── Rebase × inheritance ──────────────────────────────────────────────────────────────────────

    private static bool IsInheritedPath(string path) =>
        path == "MasterTerms" || path.StartsWith("Header", StringComparison.Ordinal) || path.StartsWith("Parties", StringComparison.Ordinal) || path.StartsWith("Signatory", StringComparison.Ordinal);

    // A child overlay over a marked base (committed non-inherited data, no inherited data) with inheritance set.
    private static (KVOverlay Overlay, KVSnapshot Base) ChildOverlayForRebase(KVNodeDefinition definition, KVSnapshot parent)
    {
        var childBase = new KVSnapshot { LastCommitId = Guid.NewGuid() };
        childBase.Data["$parent"] = KVValue.FromObject(true);
        childBase.Data["Reference"] = "R0";
        childBase.Data["Status"] = "open";

        var overlay = KVOverlay.Create(childBase.Clone(), "child");
        overlay.SetInheritance(parent, definition.InheritedPrefixes);
        return (overlay, childBase);
    }
}

// ── Test model (manual accessors) ─────────────────────────────────────────────────────────────────
public sealed record ContractProfile : KVValidationProfile
{
    private ContractProfile()
    {
    }

    public static ContractProfile Instance { get; } = new();
}

public sealed class Contract : KVRootNode
{
    public string? Reference
    {
        get => this.GetField<string?>(nameof(this.Reference));
        set => this.SetField(nameof(this.Reference), value);
    }

    public string? Status
    {
        get => this.GetField<string?>(nameof(this.Status));
        set => this.SetField(nameof(this.Status), value);
    }

    public string? MasterTerms
    {
        get => this.GetField<string?>(nameof(this.MasterTerms));
        set => this.SetField(nameof(this.MasterTerms), value);
    }

    public ContractHeader Header { get; } = new();

    public KVCollectionNode<ContractParty> Parties { get; } = new();

    public Signatory? Signatory
    {
        get => this.GetNestedNode<Signatory>(nameof(this.Signatory));
        set => this.SetNestedNode(nameof(this.Signatory), value);
    }

    protected override KVValidationProfile GetValidationProfile() => ContractProfile.Instance;
}

public sealed class ContractHeader : KVFieldGroupNode
{
    public string? Region
    {
        get => this.GetField<string?>(nameof(this.Region));
        set => this.SetField(nameof(this.Region), value);
    }

    public string? Currency
    {
        get => this.GetField<string?>(nameof(this.Currency));
        set => this.SetField(nameof(this.Currency), value);
    }
}

public sealed class ContractParty : KVCollectionItemNode
{
    public string? Name
    {
        get => this.GetField<string?>(nameof(this.Name));
        set => this.SetField(nameof(this.Name), value);
    }
}

public abstract class Signatory : KVNestedNode
{
    public string? Name
    {
        get => this.GetField<string?>(nameof(this.Name));
        set => this.SetField(nameof(this.Name), value);
    }
}

public sealed class PersonSignatory : Signatory
{
    public string? Title
    {
        get => this.GetField<string?>(nameof(this.Title));
        set => this.SetField(nameof(this.Title), value);
    }
}

public sealed class CompanySignatory : Signatory
{
    public string? RegistrationNo
    {
        get => this.GetField<string?>(nameof(this.RegistrationNo));
        set => this.SetField(nameof(this.RegistrationNo), value);
    }
}
