using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class GameplayDevelopmentPreparationTests
{
    [Theory]
    [InlineData("Production", "Diagnostic", "Postgres", "127.0.0.1", 15432, "lostflag_gameplay_dev_0123456789abcdef0123456789abcdef")]
    [InlineData("GameplayDevelopment", "PublicBeta", "Postgres", "127.0.0.1", 15432, "lostflag_gameplay_dev_0123456789abcdef0123456789abcdef")]
    [InlineData("GameplayDevelopment", "Diagnostic", "InMemory", "127.0.0.1", 15432, "lostflag_gameplay_dev_0123456789abcdef0123456789abcdef")]
    [InlineData("GameplayDevelopment", "Diagnostic", "Postgres", "192.0.2.1", 15432, "lostflag_gameplay_dev_0123456789abcdef0123456789abcdef")]
    [InlineData("GameplayDevelopment", "Diagnostic", "Postgres", "127.0.0.1", 5432, "lostflag_gameplay_dev_0123456789abcdef0123456789abcdef")]
    [InlineData("GameplayDevelopment", "Diagnostic", "Postgres", "127.0.0.1", 15432, "lostflag")]
    public void RefusesOtherEnvironmentsServicesAndDatabases(string environment, string tier,
        string provider, string host, int port, string database)
    {
        var configuration = Configuration(tier, provider, host, port, database);
        Assert.Throws<InvalidOperationException>(() => GameplayDevelopmentPreparation.ValidateTarget(configuration, environment));
    }

    [Fact]
    public void AcceptsOnlyTheExplicitLocalProfile()
    {
        GameplayDevelopmentPreparation.ValidateTarget(Configuration(), "GameplayDevelopment");
    }

    [Fact]
    public async Task PreparationReplaysOneMainlineFixtureAndKeepsOtherContentUnpublished()
    {
        var store = new InMemoryContentReleaseStore();
        var first = await GameplayDevelopmentPreparation.PrepareAsync(store, CancellationToken.None);
        var replay = await GameplayDevelopmentPreparation.PrepareAsync(store, CancellationToken.None);
        Assert.Equal(first.RevisionId, replay.RevisionId);
        Assert.Equal(ContentReleaseState.Published, replay.State);
        Assert.Equal(MainlineReleaseCatalog.Revision, replay.Snapshot.MainlineRevision);
        Assert.Equal(TrainingReleaseCatalog.UnpublishedRevision, replay.Snapshot.TrainingRevision);
        Assert.Equal("gacha-unpublished", replay.Snapshot.GachaRevision);
        Assert.Equal("activity-unpublished", replay.Snapshot.ActivityRevision);
        Assert.Equal("local-resource21-unverified", replay.Snapshot.ResourceRevision);
    }

    [Fact]
    public async Task PreparationCannotReplaceDifferentPublishedContent()
    {
        var store = new InMemoryContentReleaseStore();
        var existing = await store.PublishContentReleaseAsync("another-local-release", "activity-test",
            DateTimeOffset.UtcNow, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            GameplayDevelopmentPreparation.PrepareAsync(store, CancellationToken.None));
        Assert.Equal(existing.RevisionId, (await store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
    }

    private static IConfiguration Configuration(string tier = "Diagnostic", string provider = "Postgres",
        string host = "127.0.0.1", int port = 15432,
        string database = "lostflag_gameplay_dev_0123456789abcdef0123456789abcdef") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:Tier"] = tier,
            ["Storage:Provider"] = provider,
            ["ConnectionStrings:LostFlag"] = $"Host={host};Port={port};Database={database};Username=local_fixture"
        }).Build();
}
