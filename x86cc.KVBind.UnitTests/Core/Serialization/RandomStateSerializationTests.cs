using System.Text.Json;
using AwesomeAssertions;
using x86cc.KVBind.Core;
using x86cc.KVBind.Core.Model;
using x86cc.KVBind.Core.Serialization;
using x86cc.KVBind.UnitTests.Core.Drafts;

namespace x86cc.KVBind.UnitTests.Core.Serialization;

// The same users doing the same things, with their data stored in three ways: as snapshots and changes, as documents whose
// drafts include their base, and as documents whose drafts share it. Nobody may see a difference.
public class RandomStateSerializationTests
{
    private enum Storage
    {
        Parts,
        DocumentsWithBase,
        DocumentsSharingBases,
    }

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 100)];

    [Theory]
    [MemberData(nameof(Seeds))]
    public void HowTheDataIsStored_MakesNoDifference(int seed)
    {
        var parts = Run(seed, Storage.Parts);

        Run(seed, Storage.DocumentsWithBase).Should().Equal(parts, "seed {0}: drafts include their base", seed);
        Run(seed, Storage.DocumentsSharingBases).Should().Equal(parts, "seed {0}: drafts share their base", seed);
    }

    // What everyone saw, step by step. Everything is stored and read back before each step.
    private static List<string> Run(int seed, Storage storage)
    {
        var random = new Random(seed);
        var store = new Store(storage);
        var seen = new List<string>();
        for (var step = 0; step < 40; step++)
        {
            store.Reload();
            var user = random.Next(3);
            var overlay = store.Open(user);
            if (overlay.IsRebasing)
            {
                var open = overlay.Conflicts.Where(conflict => !conflict.IsFixed && !conflict.IsResolved).ToList();
                if (open.Count > 0) overlay.ResolveConflict(open[random.Next(open.Count)].Path, random.Next(2) == 0 ? KVConflictResolution.Ours : KVConflictResolution.Theirs);
                if (!overlay.HasUnresolvedConflicts)
                {
                    overlay.FinishRebase();
                    store.Bound(user);
                    seen.Add($"{step}: user {user} rebased: {Text(overlay)}");
                }
            }
            else if (random.Next(3) > 0)
            {
                for (var edits = random.Next(1, 4); edits > 0; edits--) ChangedPathsTests.Edit(store.Bound(user), random);
                seen.Add($"{step}: user {user} edited: {Text(overlay)} [{string.Join(", ", store.Bound(user).GetAllChanges().Changes.Select(change => $"{change.ChangeType} {change.Path}"))}]");
            }
            else if (store.BeginRebase(overlay))
            {
                seen.Add($"{step}: user {user} rebases: {string.Join(", ", overlay.Conflicts.Select(conflict => $"{conflict.Kind} {conflict.Path} {conflict.Resolution}"))}");
            }
            else
            {
                seen.Add($"{step}: user {user} committed: {store.Commit(user)}");
            }
        }

        return seen;
    }

    private static string Text(KVOverlay overlay) => Text(DraftScenarios.View(overlay));

    private static string Text(IEnumerable<KeyValuePair<string, KVValue>> data) =>
        string.Join("; ", data.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => $"{entry.Key}={JsonSerializer.Serialize(entry.Value)}"));

    // Keeps what an application would keep in its database.
    private sealed class Store(Storage storage)
    {
        private readonly JsonSerializerOptions json =
            new JsonSerializerOptions().AddKVState<ChangedRoot>(ChangedPathsTests.Definition, draftsIncludeBase: storage == Storage.DocumentsWithBase);

        // Of a user, one or the other: the parts of a draft, or the state in a document.
        private readonly KVOverlay?[] overlays = new KVOverlay?[3];
        private readonly ChangedRoot?[] drafts = new ChangedRoot?[3];
        private readonly Dictionary<Guid, KVSnapshot> bases = [];
        private readonly List<KVCommit> history = [];
        private ChangedRoot committed = Bind(KVOverlay.Create(ChangedPathsTests.CommittedTree().Model.Overlay.Snapshot, "system"));

        private KVSnapshot Head => this.committed.GetOverlay().Snapshot;

        public void Reload()
        {
            if (storage == Storage.Parts)
            {
                this.committed = Bind(KVOverlay.Create(DraftScenarios.Stored(this.Head), "system"));
                for (var user = 0; user < this.overlays.Length; user++)
                {
                    if (this.overlays[user] is { } overlay) this.overlays[user] = DraftScenarios.Reload(overlay);
                }

                return;
            }

            this.committed = this.Stored(this.committed);
            for (var user = 0; user < this.drafts.Length; user++)
            {
                if (this.drafts[user] is not { } stored) continue;
                var draft = this.drafts[user] = this.Stored(stored);
                if (!draft.TryAttachBase(this.committed) && draft.GetStatus() == KVStateStatus.NeedsBase) draft.AttachBase(this.bases[draft.GetBaseCommitId()!.Value]);
            }
        }

        public KVOverlay Open(int user) => storage == Storage.Parts
            ? this.overlays[user] ??= KVOverlay.Create(this.Head.Clone(), "user" + user)
            : (this.drafts[user] ??= this.committed.OpenDraft("user" + user)).GetOverlay();

        public ChangedRoot Bound(int user) => storage == Storage.Parts ? Bind(this.overlays[user]!) : this.drafts[user]!.Bind();

        public bool BeginRebase(KVOverlay overlay)
        {
            if (overlay.BaseCommitId == this.Head.LastCommitId) return false;
            overlay.BeginRebase(this.Head.Clone(), [.. this.history.SkipWhile(commit => commit.PreviousCommitId != overlay.BaseCommitId).Select(DraftScenarios.Stored)]);
            return true;
        }

        public string Commit(int user)
        {
            var commit = DraftScenarios.Stored(this.Bound(user).CommitAnything(DateTimeOffset.UnixEpoch));
            if (storage == Storage.Parts) this.Head.Apply(commit);
            else if (this.committed.Apply(commit) is { } replaced) this.bases[replaced.LastCommitId!.Value] = DraftScenarios.Stored(replaced);
            this.history.Add(commit);
            (this.overlays[user], this.drafts[user]) = (null, null);
            return $"{Text(commit.Changes)} giving {Text(this.Head.Data)}";
        }

        private static ChangedRoot Bind(KVOverlay overlay) => KVRootNode.Create<ChangedRoot>(overlay, ChangedPathsTests.Definition);

        private ChangedRoot Stored(ChangedRoot state) => JsonSerializer.Deserialize<ChangedRoot>(JsonSerializer.Serialize(state, this.json), this.json)!;
    }
}
