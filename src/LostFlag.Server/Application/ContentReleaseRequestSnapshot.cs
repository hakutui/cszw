using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Freezes the currently published content release for one protocol request.
/// A null revision preserves legacy development/test behavior unless the
/// PublicBeta runtime explicitly requires a published release. Once a release
/// is published, every participating flow must match its exact domain revision.
/// </summary>
public sealed record ContentReleaseRequestSnapshot(
    ContentReleaseRevision? Revision,
    bool RequiresPublishedRelease = false,
    DateTimeOffset? ResolvedAtUtc = null,
    bool ActivityExpired = false)
{
    public bool RequiresContentRelease => Revision is not null || RequiresPublishedRelease;
}

public sealed class ContentReleaseRequestSnapshotResolver(
    IContentReleaseStore releases,
    IOptions<RuntimeOptions>? runtimeOptionsAccessor = null,
    IOptions<PublicBetaOptions>? publicBetaOptionsAccessor = null,
    ContentReleaseSchedulingService? scheduling = null)
{
    private readonly bool requiresPublishedRelease =
        ContentReleaseRuntimePolicy.RequiresPublishedRelease(
            runtimeOptionsAccessor?.Value,
            publicBetaOptionsAccessor?.Value);

    public async Task<ContentReleaseRequestSnapshot> ResolveAsync(
        CancellationToken cancellationToken)
    {
        if (scheduling is not null)
        {
            var resolved = await scheduling.ResolveRequestAsync(cancellationToken);
            return new(resolved.Revision, requiresPublishedRelease, resolved.ResolvedAtUtc, resolved.ActivityExpired);
        }
        return new(await releases.GetPublishedAsync(cancellationToken), requiresPublishedRelease);
    }
}

internal static class ContentReleaseRuntimePolicy
{
    public static bool RequiresPublishedRelease(
        RuntimeOptions? runtimeOptions,
        PublicBetaOptions? publicBetaOptions) =>
        runtimeOptions?.Tier == RuntimeTier.PublicBeta &&
        publicBetaOptions?.Enabled == true &&
        publicBetaOptions.RequirePublishedContentRelease;
}

public sealed class ContentReleaseRequestSnapshotAccessor
{
    private readonly AsyncLocal<ContentReleaseRequestSnapshot?> current = new();

    public ContentReleaseRequestSnapshot? Current
    {
        get => current.Value;
        set => current.Value = value;
    }
}
