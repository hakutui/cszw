using System.Globalization;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Keeps the operator-controlled release window on the real clock while
/// projecting a date inside the matching historical Master window to the
/// 7.4.0 client.
/// </summary>
public sealed class EventCompatibilityTimeResolver(
    IEventReleaseStore releases,
    RecoveredEventCatalog catalog,
    IOptions<EventOptions> eventOptionsAccessor,
    IOptions<LostFlagOptions> lostFlagOptionsAccessor,
    TimeProvider? timeProvider = null,
    IContentReleaseStore? contentReleases = null,
    ContentReleaseRequestSnapshotAccessor? requestSnapshotAccessor = null,
    ICompatibilityClockAnchorStore? clockAnchorStore = null,
    IOptions<RuntimeOptions>? runtimeOptionsAccessor = null,
    IOptions<PublicBetaOptions>? publicBetaOptionsAccessor = null,
    IOptions<GameplayPublicationOptions>? gameplayOptionsAccessor = null)
{
    private const string MasterTimeFormat = "yyyy-MM-dd HH:mm:ss";

    private readonly EventOptions eventOptions = eventOptionsAccessor.Value;
    private readonly LostFlagOptions lostFlagOptions = lostFlagOptionsAccessor.Value;
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly DateTimeOffset realTimeOrigin =
        (timeProvider ?? TimeProvider.System).GetUtcNow().ToUniversalTime();
    private readonly ICompatibilityClockAnchorStore? persistentClockAnchor =
        clockAnchorStore;
    private readonly bool requirePublishedContentRelease =
        ContentReleaseRuntimePolicy.RequiresPublishedRelease(
            runtimeOptionsAccessor?.Value,
            publicBetaOptions: publicBetaOptionsAccessor?.Value);
    private readonly SemaphoreSlim clockAnchorGate = new(1, 1);
    private DateTimeOffset? resolvedRealTimeOrigin;

    public async Task<EventCompatibilitySnapshot> ResolveAsync(
        CancellationToken cancellationToken)
    {
        var nowUtc = clock.GetUtcNow();
        var elapsed = await ElapsedSinceOriginAsync(nowUtc, cancellationToken);
        if (!eventOptions.EnablePublishedEvents)
        {
            return new EventCompatibilitySnapshot(
                FallbackTime(nowUtc, elapsed),
                null);
        }

        if (requestSnapshotAccessor?.Current is { ActivityExpired: true } expired)
        {
            Guid? activityRevisionId = Guid.TryParseExact(
                expired.Revision?.Snapshot.ActivityRevision, "D", out var parsed) ? parsed : null;
            return new EventCompatibilitySnapshot(
                await DisplayFallbackAsync(nowUtc, elapsed, cancellationToken),
                null,
                expired.Revision?.RevisionId,
                activityRevisionId,
                RequiresContentRelease: true);
        }

        var selection = requestSnapshotAccessor?.Current is { } requestSnapshot
            ? await EventReleaseSelectionResolver.ResolveWithPreloadedContentReleaseAsync(
                releases,
                catalog,
                requestSnapshot.Revision,
                requestSnapshot.ResolvedAtUtc ?? nowUtc,
                cancellationToken,
                requestSnapshot.RequiresContentRelease)
            : await EventReleaseSelectionResolver.ResolveAsync(
                releases,
                contentReleases,
                catalog,
                nowUtc,
                cancellationToken,
                requirePublishedContentRelease);
        if (!selection.IsResolved)
        {
            return new EventCompatibilitySnapshot(
                await DisplayFallbackAsync(nowUtc, elapsed, cancellationToken),
                null,
                selection.ContentReleaseRevisionId,
                selection.ActivityRevisionId,
                selection.RequiresContentRelease);
        }

        var deployment = selection.Deployment!;
        var group = catalog.Groups.Single(candidate =>
            candidate.EventGroupId == deployment.EventGroupId);

        var start = ParseMasterTime(
            group.RootEvent.Window.Start,
            lostFlagOptions.CompatibilityServerTime.Offset);
        var end = ParseMasterTime(
            group.RootEvent.Window.End,
            lostFlagOptions.CompatibilityServerTime.Offset);
        var resolvedAt = requestSnapshotAccessor?.Current?.ResolvedAtUtc ?? nowUtc;
        if (EventReleasePolicy.IsFollowupEventGroup(group.EventGroupId))
        {
            if (!FollowupEventStagePhaseCatalog.Default.Covers(group))
                throw new InvalidOperationException($"Historical phase catalog does not cover event {group.EventGroupId}.");
            return new EventCompatibilitySnapshot(
                ProjectDisplayTime(start, end, deployment, resolvedAt),
                deployment,
                selection.ContentReleaseRevisionId,
                selection.ActivityRevisionId,
                selection.RequiresContentRelease,
                selection.Revision,
                ProjectDeploymentTime(start, end, deployment, resolvedAt));
        }
        return new EventCompatibilitySnapshot(
            ProjectDisplayTime(start, end, deployment, resolvedAt),
            deployment,
            selection.ContentReleaseRevisionId,
            selection.ActivityRevisionId,
            selection.RequiresContentRelease,
            selection.Revision);
    }

    // Native countdowns subtract this clock from cached Master dates. Advance
    // exactly one second per real second; historical stage phases use PhaseTime.
    internal static DateTimeOffset ProjectDisplayTime(
        DateTimeOffset historicalStart, DateTimeOffset historicalEnd,
        EventReleaseDeployment deployment, DateTimeOffset nowUtc)
    {
        if (historicalEnd <= historicalStart || deployment.EndsAtUtc <= deployment.StartsAtUtc)
            throw new InvalidOperationException("Event display projection requires positive release windows.");
        var midpoint = historicalStart.AddSeconds((long)((historicalEnd - historicalStart).TotalSeconds / 2));
        return midpoint.AddTicks(Math.Max((nowUtc - deployment.StartsAtUtc).Ticks, 0));
    }

    private async Task<DateTimeOffset> DisplayFallbackAsync(DateTimeOffset nowUtc, TimeSpan elapsed,
        CancellationToken cancellationToken)
    {
        // Grace keeps only the display clock. No active deployment/revision is
        // returned, so battle/story/mission publication remains closed.
        var exchanges = await EventExchangePolicy.ResolveAsync(releases, catalog, contentReleases,
            nowUtc, requirePublishedContentRelease, cancellationToken);
        var exchange = exchanges.OrderByDescending(e => e.Deployment.EndsAtUtc).FirstOrDefault();
        if (exchange is null) return FallbackTime(nowUtc, elapsed);
        var group = catalog.Groups.Single(g => g.EventGroupId == exchange.Deployment.EventGroupId);
        return ProjectDisplayTime(
            ParseMasterTime(group.RootEvent.Window.Start, lostFlagOptions.CompatibilityServerTime.Offset),
            ParseMasterTime(group.RootEvent.Window.End, lostFlagOptions.CompatibilityServerTime.Offset),
            exchange.Deployment, nowUtc);
    }

    private static DateTimeOffset AdvanceFrom(
        DateTimeOffset compatibilityOrigin,
        TimeSpan elapsed) =>
        compatibilityOrigin.Add(elapsed);

    // Monthly raid resources must have a deterministic 1x fallback clock after
    // the ordinary-event schedule ends, independent of server restarts.
    private DateTimeOffset FallbackTime(DateTimeOffset nowUtc, TimeSpan elapsed) =>
        gameplayOptionsAccessor?.Value is { EnforceWindow: true, EnableRaidMonthlyCalendar: true } raid
            ? lostFlagOptions.CompatibilityServerTime + (nowUtc - raid.RaidSequenceStartAtUtc)
            : AdvanceFrom(lostFlagOptions.CompatibilityServerTime, elapsed);

    internal static DateTimeOffset ProjectDeploymentTime(
        DateTimeOffset historicalStart,
        DateTimeOffset historicalEnd,
        EventReleaseDeployment deployment,
        DateTimeOffset nowUtc)
    {
        var realTicks = (deployment.EffectiveEndsAtUtc - deployment.StartsAtUtc).Ticks;
        var historicalTicks = (historicalEnd - historicalStart).Ticks;
        if (realTicks <= 0 || historicalTicks <= 0)
            throw new InvalidOperationException("Event phase projection requires positive release windows.");
        var elapsedTicks = Math.Clamp((nowUtc - deployment.StartsAtUtc).Ticks, 0, realTicks);
        // Integer arithmetic makes the same deployment/time independent of process start
        // and prevents rounding a still-active request into the exclusive historical end.
        var projectedTicks = (long)((Int128)elapsedTicks * historicalTicks / realTicks);
        return historicalStart.AddTicks(projectedTicks);
    }

    private async Task<TimeSpan> ElapsedSinceOriginAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var origin = await ResolveRealTimeOriginAsync(nowUtc, cancellationToken);
        var elapsed = nowUtc - origin;
        return elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;
    }

    private async Task<DateTimeOffset> ResolveRealTimeOriginAsync(
        DateTimeOffset fallbackUtc,
        CancellationToken cancellationToken)
    {
        if (persistentClockAnchor is null)
        {
            return realTimeOrigin;
        }

        if (resolvedRealTimeOrigin is { } cached)
        {
            return cached;
        }

        await clockAnchorGate.WaitAsync(cancellationToken);
        try
        {
            if (resolvedRealTimeOrigin is null)
            {
                resolvedRealTimeOrigin = await persistentClockAnchor.GetOrCreateAsync(
                    fallbackUtc,
                    cancellationToken);
            }

            return resolvedRealTimeOrigin.Value;
        }
        finally
        {
            clockAnchorGate.Release();
        }
    }

    private static DateTimeOffset ParseMasterTime(string value, TimeSpan compatibilityOffset)
    {
        var localTime = DateTime.ParseExact(
            value,
            MasterTimeFormat,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None);
        return new DateTimeOffset(localTime, compatibilityOffset);
    }
}

public sealed record EventCompatibilitySnapshot(
    DateTimeOffset ServerTime,
    EventReleaseDeployment? Deployment,
    Guid? ContentReleaseRevisionId = null,
    Guid? ActivityRevisionId = null,
    bool RequiresContentRelease = false,
    EventReleaseRevision? ResolvedRevision = null,
    DateTimeOffset? PhaseTime = null)
{
    public DateTimeOffset HistoricalPhaseTime => PhaseTime ?? ServerTime;
}

public sealed class EventCompatibilitySnapshotAccessor
{
    private readonly AsyncLocal<EventCompatibilitySnapshot?> current = new();

    public EventCompatibilitySnapshot? Current
    {
        get => current.Value;
        set => current.Value = value;
    }
}
