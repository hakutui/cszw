using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

public sealed record ContentReleaseReferenceIssue(
    string Field,
    string Code,
    string? Expected,
    string? Actual);

public sealed record ContentReleaseReferenceValidation
{
    public ContentReleaseReferenceValidation(
        DateTimeOffset validatedAtUtc,
        IReadOnlyList<ContentReleaseReferenceIssue> issues)
    {
        if (validatedAtUtc == default || validatedAtUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException(
                "Content-release validation time must be UTC.",
                nameof(validatedAtUtc));
        }

        ValidatedAtUtc = validatedAtUtc;
        Issues = Array.AsReadOnly((issues ?? throw new ArgumentNullException(nameof(issues))).ToArray());
    }

    public DateTimeOffset ValidatedAtUtc { get; }

    public IReadOnlyList<ContentReleaseReferenceIssue> Issues { get; }

    public bool IsValid => Issues.Count == 0;
}

public sealed record ContentReleaseReferenceValidationResult(
    ContentReleaseRevision Revision,
    ContentReleaseReferenceValidation Validation);

public sealed class ContentReleaseReferenceValidationException(
    IReadOnlyList<ContentReleaseReferenceIssue> issues) : InvalidOperationException(
        "The content release references do not match the currently publishable content chain.")
{
    public IReadOnlyList<ContentReleaseReferenceIssue> Issues { get; } =
        Array.AsReadOnly((issues ?? throw new ArgumentNullException(nameof(issues))).ToArray());
}

public interface IContentReleaseReferenceValidator
{
    Task<ContentReleaseReferenceValidation> ValidateAsync(
        ContentReleaseSnapshot snapshot,
        DateTimeOffset validatedAtUtc,
        CancellationToken cancellationToken);

    async Task<ContentReleaseReferenceValidation> ValidateScheduleAsync(
        ContentReleaseSnapshot snapshot, DateTimeOffset startsAtUtc, DateTimeOffset endsAtUtc,
        CancellationToken cancellationToken)
    {
        var start = await ValidateAsync(snapshot, startsAtUtc, cancellationToken);
        var end = await ValidateAsync(snapshot, endsAtUtc.AddTicks(-10), cancellationToken);
        return new(startsAtUtc, [.. start.Issues, .. end.Issues]);
    }

    Task<ContentReleaseReferenceValidation> ValidateScheduledActivationAsync(
        ContentReleaseSnapshot snapshot, DateTimeOffset atUtc, CancellationToken ct) =>
        ValidateAsync(snapshot, atUtc, ct);
}

/// <summary>
/// Validates every immutable ContentRelease reference against one exact,
/// executable source. Unknown strings never pass as evidence.
/// </summary>
public sealed class ContentReleaseReferenceValidator(
    ReleaseManifestService releaseManifest,
    IOptions<GachaOptions> gachaOptions,
    NormalGachaPoolRevisionCatalog normalGachaRevisions,
    NormalGachaClientClosureCatalog normalGachaClientClosure,
    IOptions<PublicBetaOptions> publicBetaOptions,
    IEventReleaseStore eventReleases,
    IEventShopStore eventShops,
    RecoveredEventCatalog eventCatalog,
    EventNativeCombatDependencyLedgerCatalog eventNativeCombatDependencies,
    LaunchEventStageCatalog? launchStages = null,
    ILogger<ContentReleaseReferenceValidator>? logger = null,
    EventActivityProfileCatalog? activityProfiles = null) : IContentReleaseReferenceValidator
{
    private readonly EventActivityProfileCatalog profiles =
        activityProfiles ?? EventActivityProfileCatalog.Default;

    public async Task<ContentReleaseReferenceValidation> ValidateScheduleAsync(
        ContentReleaseSnapshot snapshot, DateTimeOffset startsAtUtc, DateTimeOffset endsAtUtc,
        CancellationToken cancellationToken)
    {
        var start = await ValidateCoreAsync(snapshot, startsAtUtc, cancellationToken,
            allowClosedNormalGacha: true, requireProfileConfig: true);
        var end = await ValidateCoreAsync(snapshot, endsAtUtc.AddTicks(-10), cancellationToken,
            allowClosedNormalGacha: true, requireProfileConfig: true);
        var issues = new List<ContentReleaseReferenceIssue>([.. start.Issues, .. end.Issues]);
        var deployment = await eventReleases.GetCurrentAsync(startsAtUtc, cancellationToken);
        var lastDeployment = await eventReleases.GetCurrentAsync(endsAtUtc.AddTicks(-10), cancellationToken);
        if (deployment is null || deployment.DeploymentId != lastDeployment?.DeploymentId ||
            deployment.StartsAtUtc != startsAtUtc || deployment.EndsAtUtc != endsAtUtc ||
            (deployment.RetiredAtUtc is { } retiredAt && retiredAt < endsAtUtc))
            issues.Add(new("activityRevision", "activity_schedule_window_mismatch",
                "one exact immutable activity deployment window", snapshot.ActivityRevision));
        return new(startsAtUtc, issues);
    }

    public Task<ContentReleaseReferenceValidation> ValidateAsync(
        ContentReleaseSnapshot snapshot,
        DateTimeOffset validatedAtUtc,
        CancellationToken cancellationToken) => ValidateCoreAsync(snapshot, validatedAtUtc, cancellationToken, false);

    public Task<ContentReleaseReferenceValidation> ValidateScheduledActivationAsync(
        ContentReleaseSnapshot snapshot, DateTimeOffset atUtc, CancellationToken ct) =>
        ValidateCoreAsync(snapshot, atUtc, ct, allowClosedNormalGacha: true, requireProfileConfig: true);

    private async Task<ContentReleaseReferenceValidation> ValidateCoreAsync(
        ContentReleaseSnapshot snapshot, DateTimeOffset validatedAtUtc,
        CancellationToken cancellationToken, bool allowClosedNormalGacha, bool requireProfileConfig = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (validatedAtUtc == default || validatedAtUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException(
                "Content-release validation time must be UTC.",
                nameof(validatedAtUtc));
        }

        var issues = new List<ContentReleaseReferenceIssue>();
        ValidateManifestReferences(snapshot, issues);
        ValidateGachaReference(snapshot, releaseManifest.Current, issues, allowClosedNormalGacha);
        ValidateStaticPolicyReferences(snapshot, issues);

        var activity = await ValidateActivityReferenceAsync(
            snapshot,
            validatedAtUtc,
            issues,
            cancellationToken);
        if (snapshot.MissionRevision == LaunchEventMissionCatalog.ReleaseRevision &&
            (activity is null || launchStages?.IsPublishedStageSetClosed(
                activity.Revision.EventGroupId, activity.Revision.PublishedStageIds) != true))
            issues.Add(new ContentReleaseReferenceIssue("missionRevision", "launch_mission_activity_not_closed",
                "published launch stage closure", snapshot.ActivityRevision));
        EventShopRevision? eventShop = null;
        if (activity is not null)
        {
            eventShop = await ValidateShopReferenceAsync(
                snapshot,
                activity,
                issues,
                requireProfileConfig,
                cancellationToken);
        }

        if (activity is not null)
        {
            var confirmedDeployment = await eventReleases.GetCurrentAsync(
                validatedAtUtc,
                cancellationToken);
            if (confirmedDeployment?.DeploymentId != activity.Deployment.DeploymentId ||
                confirmedDeployment.RevisionId != activity.Deployment.RevisionId)
            {
                issues.Add(new ContentReleaseReferenceIssue(
                    "activityRevision",
                    "activity_revision_changed_during_validation",
                    activity.Deployment.RevisionId.ToString("D"),
                    confirmedDeployment?.RevisionId.ToString("D")));
            }

            if (eventShop is not null)
            {
                var confirmedShop = await eventShops.GetPublishedAsync(
                    activity.Revision.EventGroupId,
                    cancellationToken);
                if (confirmedShop?.RevisionId != eventShop.RevisionId ||
                    confirmedShop.State != EventShopRevisionState.Published)
                {
                    issues.Add(new ContentReleaseReferenceIssue(
                        "shopRevision",
                        "event_shop_revision_changed_during_validation",
                        eventShop.RevisionId.ToString("D"),
                        confirmedShop?.RevisionId.ToString("D")));
                }
            }
        }

        return new ContentReleaseReferenceValidation(validatedAtUtc, issues);
    }

    private void ValidateManifestReferences(
        ContentReleaseSnapshot snapshot,
        ICollection<ContentReleaseReferenceIssue> issues)
    {
        var manifest = releaseManifest.Current;
        if (manifest is null)
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "releaseManifest",
                "release_manifest_unavailable",
                "loaded release manifest with semantic revisions",
                releaseManifest.LoadError));
            return;
        }

        AddMismatch(
            issues,
            "clientRevision",
            "client_revision_mismatch",
            manifest.EffectiveClientRevision,
            snapshot.ClientRevision);
        AddMismatch(
            issues,
            "masterRevision",
            "master_revision_mismatch",
            manifest.MasterRevision,
            snapshot.MasterRevision);
        AddMismatch(
            issues,
            "resourceRevision",
            "resource_revision_mismatch",
            manifest.ResourceRevision,
            snapshot.ResourceRevision);
        AddMismatch(
            issues,
            "translationRevision",
            "translation_revision_mismatch",
            manifest.EffectiveTranslationRevision,
            snapshot.TranslationRevision);
    }

    private void ValidateGachaReference(
        ContentReleaseSnapshot snapshot,
        ReleaseManifest? manifest,
        ICollection<ContentReleaseReferenceIssue> issues,
        bool allowClosedNormalGacha)
    {
        if (!normalGachaRevisions.TryGet(snapshot.GachaRevision, out var revision))
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "gachaRevision",
                "gacha_revision_unknown",
                "an immutable Master 57201 pool revision",
                snapshot.GachaRevision));
        }
        else if (allowClosedNormalGacha && !gachaOptions.Value.EnablePublishedNormalGacha)
        {
            // A scheduled activity may retain a known disabled normal pool. Publishing
            // the activity never enables that pool or makes its prizes available.
            return;
        }
        else if (manifest is not null)
        {
            var closureIssues = normalGachaClientClosure.Validate(revision, manifest);
            if (gachaOptions.Value.RequireClientClosure)
            {
                foreach (var issue in closureIssues)
                {
                    issues.Add(new ContentReleaseReferenceIssue(
                        "gachaRevision",
                        issue.Code,
                        issue.Expected,
                        issue.Actual));
                }
            }
            else
            {
                foreach (var issue in closureIssues)
                {
                    logger?.LogWarning(
                        "Normal-gacha client closure blocker suppressed by Gacha:RequireClientClosure=false; " +
                        "publishing without a verified client closure. component={Component} code={Code} " +
                        "expected={Expected} actual={Actual}",
                        issue.Component,
                        issue.Code,
                        issue.Expected,
                        issue.Actual);
                }
            }
        }

        if (!gachaOptions.Value.IsAlphaPublicationEnabled)
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "gachaRevision",
                "gacha_revision_not_published",
                snapshot.GachaRevision,
                gachaOptions.Value.PublishedAlphaRevision));
        }
    }

    private static void ValidateStaticPolicyReferences(
        ContentReleaseSnapshot snapshot,
        ICollection<ContentReleaseReferenceIssue> issues)
    {
        AddMismatch(
            issues,
            "mainlineRevision",
            "mainline_revision_mismatch",
            MainlineReleaseCatalog.Revision,
            snapshot.MainlineRevision);
        AddMismatch(
            issues,
            "trainingRevision",
            "training_revision_mismatch",
            TrainingReleaseCatalog.Revision,
            snapshot.TrainingRevision);
        AddMismatch(
            issues,
            "playerGrowthRevision",
            "player_growth_revision_mismatch",
            BattleGrowthCatalog.RevisionId,
            snapshot.PlayerGrowthRevision);
        AddMismatch(
            issues,
            "missionRevision",
            "mission_revision_mismatch",
            snapshot.MissionRevision == LaunchEventMissionCatalog.ReleaseRevision
                ? LaunchEventMissionCatalog.ReleaseRevision : MissionReleaseCatalog.Revision,
            snapshot.MissionRevision);
        AddMismatch(
            issues,
            "rewardRevision",
            "reward_revision_mismatch",
            snapshot.MissionRevision == LaunchEventMissionCatalog.ReleaseRevision
                ? RewardReleaseCatalog.LaunchRevision : RewardReleaseCatalog.Revision,
            snapshot.RewardRevision);
    }

    private async Task<ValidatedActivity?> ValidateActivityReferenceAsync(
        ContentReleaseSnapshot snapshot,
        DateTimeOffset validatedAtUtc,
        ICollection<ContentReleaseReferenceIssue> issues,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(snapshot.ActivityRevision, "D", out var activityRevisionId) ||
            activityRevisionId == Guid.Empty)
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "activityRevision",
                "activity_revision_invalid",
                "canonical D UUID",
                snapshot.ActivityRevision));
            return null;
        }

        var deployment = await eventReleases.GetCurrentAsync(
            validatedAtUtc,
            cancellationToken);
        if (deployment is null || deployment.RevisionId != activityRevisionId)
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "activityRevision",
                "activity_revision_not_current",
                deployment?.RevisionId.ToString("D"),
                snapshot.ActivityRevision));
            return null;
        }

        var revision = await eventReleases.GetRevisionAsync(
            activityRevisionId,
            cancellationToken);
        if (revision is null ||
            !EventReleasePolicy.IsReadyForProjection(revision) ||
            revision.EventGroupId != deployment.EventGroupId ||
            !EventReleasePolicy.IsPublishable(revision.EventGroupId) ||
            !eventCatalog.TryGetGroup(revision.EventGroupId, out var group) ||
            group is null ||
            revision.EventTopGroupId != group.EventTopGroupId ||
            revision.RootEventId != group.RootEvent.EventId ||
            revision.RootChapterId != group.RootEvent.ChapterEntry.ChapterId)
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "activityRevision",
                "activity_revision_not_projection_ready",
                activityRevisionId.ToString("D"),
                revision?.ContentState.ToString()));
            return null;
        }

        if (revision.PublishedStageIds.Count > 0 &&
            !IsPublishedStageSetClosed(revision.EventGroupId, revision.PublishedStageIds))
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "activityRevision",
                "activity_revision_native_combat_closure_incomplete",
                "only event stages with approved native-combat closure",
                string.Join(",", revision.PublishedStageIds.Order())));
            return null;
        }

        if (!profiles.TryGet(revision.EventGroupId, out _))
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "activityRevision",
                "activity_profile_missing",
                "a registered event activity profile",
                revision.EventGroupId.ToString()));
            return null;
        }

        return new ValidatedActivity(deployment, revision);
    }

    private bool IsPublishedStageSetClosed(int eventGroupId, IEnumerable<int> stageIds) =>
        launchStages?.IsPublishedStageSetClosed(eventGroupId, stageIds) == true ||
        (eventGroupId == EventNativeCombatDependencyLedgerCatalog.EventGroupId &&
         eventNativeCombatDependencies.IsPublishedStageSetClosed(eventGroupId, stageIds));

    private async Task<EventShopRevision?> ValidateShopReferenceAsync(
        ContentReleaseSnapshot snapshot,
        ValidatedActivity activity,
        ICollection<ContentReleaseReferenceIssue> issues,
        bool requireProfileConfig,
        CancellationToken cancellationToken)
    {
        if (!ShopReleaseRevisionBundle.TryParse(snapshot.ShopRevision, out var bundle) ||
            bundle is null)
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "shopRevision",
                "shop_revision_invalid",
                $"{ShopReleaseRevisionBundle.Schema};normal={NormalShopCatalog.Version};event=<D UUID>",
                snapshot.ShopRevision));
            return null;
        }

        if (!publicBetaOptions.Value.EventShopEnabled)
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "shopRevision",
                "event_shop_not_enabled",
                "enabled",
                "disabled"));
            return null;
        }

        if (!profiles.TryGet(activity.Revision.EventGroupId, out var profile) || profile is null)
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "shopRevision",
                "activity_profile_missing",
                "a registered event activity profile",
                activity.Revision.EventGroupId.ToString()));
            return null;
        }

        var published = await eventShops.GetPublishedAsync(
            activity.Revision.EventGroupId,
            cancellationToken);
        if (published is null ||
            published.State != EventShopRevisionState.Published ||
            published.RevisionId != bundle.EventShopRevisionId ||
            !EventShopPolicy.IsKnownConfigVersion(published.ConfigVersion))
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "shopRevision",
                "event_shop_revision_not_published",
                bundle.EventShopRevisionId.ToString("D"),
                published?.RevisionId.ToString("D")));
            return null;
        }

        // Existing ordinary publications may retain their known legacy shop config.
        if (requireProfileConfig &&
            !string.Equals(published.ConfigVersion, profile.ShopConfigVersion, StringComparison.Ordinal))
        {
            issues.Add(new ContentReleaseReferenceIssue(
                "shopRevision",
                "event_shop_config_profile_mismatch",
                profile.ShopConfigVersion,
                published.ConfigVersion));
            return null;
        }

        return published;
    }

    private static void AddMismatch(
        ICollection<ContentReleaseReferenceIssue> issues,
        string field,
        string code,
        string? expected,
        string actual)
    {
        if (string.IsNullOrWhiteSpace(expected) ||
            !string.Equals(expected, actual, StringComparison.Ordinal))
        {
            issues.Add(new ContentReleaseReferenceIssue(field, code, expected, actual));
        }
    }

    private sealed record ValidatedActivity(
        EventReleaseDeployment Deployment,
        EventReleaseRevision Revision);
}

public sealed class ContentReleasePublicationService(
    IContentReleaseStore releases,
    IContentReleaseReferenceValidator referenceValidator)
{
    public async Task<ContentReleaseReferenceValidationResult> ValidateAsync(
        Guid revisionId,
        DateTimeOffset validatedAtUtc,
        CancellationToken cancellationToken)
    {
        var revision = await releases.GetAsync(revisionId, cancellationToken)
            ?? throw new ContentReleaseNotFoundException(revisionId);
        var validation = await referenceValidator.ValidateAsync(
            revision.Snapshot,
            validatedAtUtc,
            cancellationToken);
        return new ContentReleaseReferenceValidationResult(revision, validation);
    }

    public async Task<ContentReleasePublicationTransition> PublishAsync(
        Guid revisionId,
        string publishedBy,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken)
    {
        var revision = await releases.GetAsync(revisionId, cancellationToken)
            ?? throw new ContentReleaseNotFoundException(revisionId);
        return await releases.PublishValidatedAsync(
            revisionId,
            publishedBy,
            publishedAtUtc,
            async validationCancellationToken =>
            {
                var validation = await referenceValidator.ValidateAsync(
                    revision.Snapshot,
                    publishedAtUtc,
                    validationCancellationToken);
                if (!validation.IsValid)
                {
                    throw new ContentReleaseReferenceValidationException(validation.Issues);
                }
            },
            cancellationToken);
    }
}
