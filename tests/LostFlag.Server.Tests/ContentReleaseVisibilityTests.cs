using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ContentReleaseVisibilityTests
{
    [Fact]
    public async Task PublicBetaSnapshotRequiresPublishedReleaseWhenStoreIsEmpty()
    {
        var resolver = new ContentReleaseRequestSnapshotResolver(
            new InMemoryContentReleaseStore(),
            Options.Create(new RuntimeOptions { Tier = RuntimeTier.PublicBeta }),
            Options.Create(new PublicBetaOptions
            {
                Enabled = true,
                RequirePublishedContentRelease = true
            }));

        var snapshot = await resolver.ResolveAsync(CancellationToken.None);

        Assert.Null(snapshot.Revision);
        Assert.True(snapshot.RequiresPublishedRelease);
        Assert.True(snapshot.RequiresContentRelease);
    }

    [Fact]
    public async Task PublicBetaProjectionHidesCurrentEventUntilContentReleaseIsPublished()
    {
        var catalogPath = FindCatalogPath();
        var catalog = RecoveredEventCatalog.Load(catalogPath);
        var eventNativeCombatDependencies = EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            Directory.GetParent(Path.GetDirectoryName(catalogPath)!)!.FullName,
            catalog);
        var eventReleases = new InMemoryEventReleaseStore(catalog, eventNativeCombatDependencies);
        var contentReleases = new InMemoryContentReleaseStore();
        var now = DateTimeOffset.UtcNow;
        var revision = await eventReleases.CreateProtocolVerifiedRevisionAsync(
            1,
            now.AddMinutes(-2),
            CancellationToken.None,
            publishedStageIds: eventNativeCombatDependencies.RuntimePublishedStageIds);
        await eventReleases.PublishAsync(
            revision.RevisionId,
            now.AddHours(-1),
            now.AddHours(1),
            now.AddMinutes(-1),
            CancellationToken.None);

        var projection = new EventReleaseProjectionService(
            eventReleases,
            catalog,
            eventNativeCombatDependencies,
            Options.Create(new EventOptions
            {
                EnablePublishedEvents = true,
                EnableStaticDefinitionFallback = true
            }),
            Options.Create(new LostFlagOptions()),
            contentReleases: contentReleases,
            runtimeOptionsAccessor: Options.Create(new RuntimeOptions
            {
                Tier = RuntimeTier.PublicBeta
            }),
            publicBetaOptionsAccessor: Options.Create(new PublicBetaOptions
            {
                Enabled = true,
                RequirePublishedContentRelease = true
            }));

        Assert.Null(await projection.GetActiveAsync(CancellationToken.None));
    }

    private static string FindCatalogPath()
    {
        foreach (var startingDirectory in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory()
                 })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                var candidate = Path.Combine(
                    directory.FullName,
                    "src",
                    "LostFlag.Server",
                    "Content",
                    RecoveredEventCatalog.FileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new FileNotFoundException("The recovered event catalog was not found.");
    }
}
