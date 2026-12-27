using System.Text.Json;
using AwesomeAssertions;
using JasperFx;
using Marten;
using x86cc.KVBind.Core.Migrations;
using x86cc.KVBind.IntegrationTests.Fixtures;
using x86cc.KVBind.Sample.Api.Aggregates;
using x86cc.KVBind.Sample.Api.DeepForms;
using x86cc.KVBind.Sample.Api.Persistence;

namespace x86cc.KVBind.IntegrationTests;

// Users committing to one aggregate at the same moment, through the service and Postgres. Whoever is overtaken
// rebases and tries again, as the API asks clients to do.
[Collection(SampleApiCollection.Name)]
public sealed class ConcurrentUsersTests(SampleApiFixture fixture)
{
    private const int Users = 8;
    private const int CommitsEach = 4;

    private IAggregateModel Deep => fixture.Model(DeepFormModels.Name);

    [Fact]
    public async Task EveryCommitOfEveryUser_IsInTheSnapshot_AndTheHistoryLeadsToIt()
    {
        var title = JsonSerializer.SerializeToElement("Shared");
        var created = await fixture.Service().CreateAsync(this.Deep, new CreateAggregateRequest("setup", new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["Title"] = title }), default);

        var overtaken = (await Task.WhenAll(Enumerable.Range(0, Users).Select(user => Task.Run(() => this.WorkAsync(created.Id, $"user{user}"))))).Sum();

        overtaken.Should().BePositive("otherwise the users never met");
        await using var session = fixture.Store.QuerySession();
        var snapshot = (await session.LoadAsync<AggregateSnapshotDocument>(created.Id))!.Snapshot;
        ((string[])snapshot.Data["Components/$items"].Value!).Should().BeEquivalentTo(
            Enumerable.Range(0, Users).SelectMany(user => Enumerable.Range(0, CommitsEach).Select(commit => $"user{user}-{commit}")));
        for (var user = 0; user < Users; user++)
        {
            snapshot.Data[$"Components/user{user}-0/Name"].Value.Should().Be($"last by user{user} in commit {CommitsEach - 1}");
        }

        var history = (await session.Query<AggregateChangeSetDocument>().Where(document => document.AggregateId == created.Id).ToListAsync())
            .ToDictionary(document => document.Commit.PreviousCommitId ?? Guid.Empty, document => document.Commit);
        history.Should().HaveCount(1 + (Users * CommitsEach), "no two commits follow the same one");
        var replayed = this.Deep.Definition.NewSnapshot();
        while (history.TryGetValue(replayed.LastCommitId ?? Guid.Empty, out var next)) replayed.Apply(next);
        replayed.LastCommitId.Should().Be(snapshot.LastCommitId);
        replayed.Data.Should().BeEquivalentTo(snapshot.Data);
        (await session.Query<AggregateDraftDocument>().CountAsync(draft => draft.AggregateId == created.Id)).Should().Be(0);
    }

    private static PatchOperationRequest Operation(string code, string path, object value) => new(code, path, JsonSerializer.SerializeToElement(value));

    // Adds a component per commit and renames the user's first one; returns how often another user was faster.
    private async Task<int> WorkAsync(Guid id, string user)
    {
        var overtaken = 0;
        for (var commit = 0; commit < CommitsEach; commit++)
        {
            var draft = (await fixture.Service().OpenDraftAsync(this.Deep, id, new OpenDraftRequest(user), default))!.DraftId;
            await fixture.Service().PatchDraftAsync(
                this.Deep,
                id,
                draft,
                [
                    Operation("ADD", "/Components", new { itemId = $"{user}-{commit}" }),
                    Operation("SET", $"/Components/{user}-{commit}/Name", "new"),
                    Operation("SET", $"/Components/{user}-0/Name", $"last by {user} in commit {commit}"),
                ],
                default);
            while (!await this.TryCommitAsync(id, draft, user)) overtaken++;
        }

        return overtaken;
    }

    private async Task<bool> TryCommitAsync(Guid id, Guid draft, string user)
    {
        try
        {
            var result = (await fixture.Service().CommitDraftAsync(this.Deep, id, draft, new CommitDraftRequest(user), default))!;
            result.Invalid.Should().BeNull();
            if (result.Commit is not null) return true;

            var rebase = (await fixture.Service().BeginRebaseAsync(this.Deep, id, draft, default))!;
            rebase.Conflicts.Should().NotContain(conflict => conflict.RequiresResolution, "the users change different components");
            await fixture.Service().FinishRebaseAsync(this.Deep, id, draft, default);
        }
        catch (ConcurrencyException)
        {
            // Another user's commit won the race for the snapshot; nothing of this one was stored.
        }

        return false;
    }
}
