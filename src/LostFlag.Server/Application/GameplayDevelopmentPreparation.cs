using System.Net;
using System.Text.RegularExpressions;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

// An explicit command creates a local protocol fixture. It never runs during
// ordinary startup and does not claim resource or Unity acceptance evidence.
internal static class GameplayDevelopmentPreparation
{
    internal const string ReleaseId = "local-gameplay-mainline-740-v1";

    internal static void ValidateTarget(IConfiguration configuration, string environment)
    {
        if (environment != "GameplayDevelopment" ||
            configuration["Runtime:Tier"] != nameof(RuntimeTier.Diagnostic) ||
            configuration["Storage:Provider"] != "Postgres")
            throw new InvalidOperationException("Gameplay preparation requires the local GameplayDevelopment PostgreSQL profile.");

        var connection = new NpgsqlConnectionStringBuilder(
            configuration.GetConnectionString("LostFlag")
            ?? throw new InvalidOperationException("A local gameplay database is required."));
        if (!IPAddress.TryParse(connection.Host, out var host) || !IPAddress.IsLoopback(host) ||
            !connection.ContainsKey("Port") || connection.Port != 15432 ||
            !Regex.IsMatch(connection.Database ?? "", "^lostflag_gameplay_dev_[0-9a-f]{32}$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Gameplay preparation accepts only a launcher-created database on a dedicated loopback PostgreSQL port 15432.");
    }

    internal static async Task<ContentReleaseRevision> PrepareAsync(IContentReleaseStore store, CancellationToken ct)
    {
        var current = await store.GetPublishedAsync(ct);
        if (current is not null)
        {
            if (current.Snapshot.ReleaseId == ReleaseId && current.Snapshot.MainlineRevision == MainlineReleaseCatalog.Revision)
                return current;
            throw new InvalidOperationException("The local gameplay database already has different published content.");
        }

        var now = DateTimeOffset.UtcNow;
        const string actor = "local-gameplay-development";
        var draft = await store.CreateDraftAsync(new ContentReleaseSnapshot(
            ReleaseId, "7.4.0", "local-embedded-master", "local-resource21-unverified",
            "local-translation-unverified", MainlineReleaseCatalog.Revision,
            "activity-unpublished", "gacha-unpublished", "shop-unpublished", "mission-unpublished",
            RewardReleaseCatalog.Revision, TrainingReleaseCatalog.UnpublishedRevision, BattleGrowthCatalog.RevisionId),
            actor, now, ct);
        await store.AdvanceAsync(draft.RevisionId, ContentReleaseState.Imported, actor, now, null, null, ct);
        await store.AdvanceAsync(draft.RevisionId, ContentReleaseState.ResourceComplete, actor, now,
            new ContentReleaseEvidence("local-fixture/embedded-mainline-catalog-only", now), null, ct);
        await store.AdvanceAsync(draft.RevisionId, ContentReleaseState.ProtocolVerified, actor, now, null,
            new ContentReleaseEvidence("local-fixture/native-server-contract-only", now), ct);
        return await store.PublishAsync(draft.RevisionId, actor, now, ct);
    }
}
