using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ContentReleaseOutboxContractTests
{
    [Fact]
    public void ContentReleasePublicationWritesLifecycleJobsInsideItsTransaction()
    {
        var source = ReadRepositoryFile(
            "src",
            "LostFlag.Server",
            "Storage",
            "PostgresContentReleaseStore.cs");

        Assert.Contains("PostgresOutboxJobStore.EnqueueInTransactionAsync", source);
        Assert.Contains("ContentReleaseJobTypes.Published", source);
        Assert.Contains("ContentReleaseJobTypes.Retired", source);
        Assert.Contains("await transaction.CommitAsync", source);
        Assert.DoesNotContain("new PostgresOutboxJobStore", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ContentReleaseEventAndShopMutationsShareOnePostgresPublicationLock()
    {
        var contentRelease = ReadRepositoryFile(
            "src", "LostFlag.Server", "Storage", "PostgresContentReleaseStore.cs");
        var eventRelease = ReadRepositoryFile(
            "src", "LostFlag.Server", "Storage", "PostgresEventReleaseStore.cs");
        var eventShop = ReadRepositoryFile(
            "src", "LostFlag.Server", "Storage", "PostgresEventShopStore.cs");
        var coordinator = ReadRepositoryFile(
            "src", "LostFlag.Server", "Storage", "PostgresContentPublicationCoordinator.cs");

        Assert.Contains("PostgresContentPublicationCoordinator.AcquireAsync", contentRelease);
        Assert.Contains("PostgresContentPublicationCoordinator.AcquireAsync", eventRelease);
        Assert.Contains("PostgresContentPublicationCoordinator.AcquireAsync", eventShop);
        Assert.Contains("lostflag:content-publication:mutate", coordinator);
        Assert.Contains("PublishValidatedAsync", contentRelease);
    }

    [Fact]
    public void OutboxClaimsAreLeasedBoundedAndSkipLocked()
    {
        var source = ReadRepositoryFile(
            "src",
            "LostFlag.Server",
            "Storage",
            "PostgresOutboxJobStore.cs");

        Assert.Contains("FOR UPDATE SKIP LOCKED", source);
        Assert.Contains("attempt_count < max_attempts", source);
        Assert.Contains("lease_token = @lease_token", source);
        Assert.Contains("lease_expires_at > @now", source);
        Assert.Contains("ExpireFinalAttemptsAsync", source);
    }

    [Fact]
    public void ProgramWiresProviderStoresReadinessAndWorker()
    {
        var source = ReadRepositoryFile("src", "LostFlag.Server", "Program.cs");

        Assert.Contains("IContentReleaseStore, PostgresContentReleaseStore", source);
        Assert.Contains("IContentReleaseStore, InMemoryContentReleaseStore", source);
        Assert.Contains("IOutboxJobStore, PostgresOutboxJobStore", source);
        Assert.Contains("IOutboxJobStore, InMemoryOutboxJobStore", source);
        Assert.Contains("GetRequiredService<IContentReleaseStore>()", source);
        Assert.Contains("GetRequiredService<IOutboxJobStore>()", source);
        Assert.Contains("AddHostedService<OutboxJobWorker>()", source);

        var worker = ReadRepositoryFile(
            "src",
            "LostFlag.Server",
            "Application",
            "OutboxJobWorker.cs");
        Assert.Contains("cannot be enabled without at least one registered handler", worker);
    }

    private static string ReadRepositoryFile(params string[] relativePath)
    {
        foreach (var startDirectory in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (DirectoryInfo? directory = new(startDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                var candidate = Path.Combine([directory.FullName, .. relativePath]);
                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate);
                }
            }
        }

        throw new FileNotFoundException(
            $"Could not find repository file '{Path.Combine(relativePath)}'.");
    }
}
