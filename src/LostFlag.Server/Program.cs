using System.Threading.RateLimiting;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Protocol;
using LostFlag.Server.Diagnostics;
using LostFlag.Server.Resources;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddRuntimeTierDefaults(builder.Environment.EnvironmentName);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddClientErrorReports(builder.Configuration);

var serverProtection = builder.Configuration.GetSection(ServerProtectionOptions.SectionName)
    .Get<ServerProtectionOptions>() ?? new();
builder.Services.AddOptions<ServerProtectionOptions>()
    .Bind(builder.Configuration.GetSection(ServerProtectionOptions.SectionName))
    .ValidateDataAnnotations()
    .Validate(options => !options.RequireEncryptedApiTransport || options.Enabled,
        "Encrypted transport requires server protection.")
    .ValidateOnStart();
builder.Services.AddSingleton<EncryptedApiTransport>();
builder.Services.AddSingleton<EncryptedApiReplayGuard>();
if (serverProtection.Enabled)
    builder.WebHost.ConfigureKestrel(server =>
    {
        server.Limits.MaxRequestBodySize = EncryptedApiTransport.MaxEnvelopeBytes;
        server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
        server.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(60);
        server.Limits.MaxConcurrentConnections = 1024;
    });

builder.Services.AddOptions<GameplayPublicationOptions>()
    .Bind(builder.Configuration.GetSection(GameplayPublicationOptions.SectionName))
    .Validate(options => options.HasValidTotalWarPhaseScores(),
        "Total War phase scores must be positive increasing integers below 10^36.")
    .Validate(options => options.HasValidRaidCalendar(),
        "Monthly Raid requires an independent explicit UTC anchor and enforced windows.")
    .Validate(options => options.HasOneMonthWindow(),
        "GameplayPublication must use a UTC window ending exactly one calendar month after it starts.")
    .Validate(options => !options.EnforceWindow || !options.EnableRuin ||
        builder.Configuration.GetValue<bool>("Ruin:EnableExploration"),
        "GameplayPublication:EnableRuin requires Ruin:EnableExploration.")
    .ValidateOnStart();

builder.Services
    .AddOptions<OutboxJobOptions>()
    .Bind(builder.Configuration.GetSection(OutboxJobOptions.SectionName))
    .Validate(
        options => options.IsValid(),
        "OutboxJobs polling, lease, and batch settings are outside supported bounds.")
    .ValidateOnStart();

builder.Services
    .AddOptions<RuntimeOptions>()
    .Bind(builder.Configuration.GetSection(RuntimeOptions.SectionName))
    .Validate(
        options => Enum.IsDefined(options.Tier),
        "Runtime:Tier must be Formal, Diagnostic, ReleaseCandidate, or PublicBeta.")
    .Validate(
        options => !builder.Environment.IsProduction() ||
                   options.Tier is RuntimeTier.Formal or RuntimeTier.PublicBeta,
        "ASPNETCORE_ENVIRONMENT=Production requires Runtime:Tier=Formal or PublicBeta.")
    .ValidateOnStart();

builder.Services
    .AddOptions<PublicBetaOptions>()
    .Bind(builder.Configuration.GetSection(PublicBetaOptions.SectionName))
    .Validate(
        options => !options.Enabled || !string.IsNullOrWhiteSpace(options.ReleaseManifestPath),
        "PublicBeta:ReleaseManifestPath is required when PublicBeta is enabled.")
    .Validate(
        options => !options.Enabled ||
                   !string.IsNullOrWhiteSpace(options.ProductVersion) &&
                   !string.IsNullOrWhiteSpace(options.ClientVersion) &&
                   !string.IsNullOrWhiteSpace(options.ResourceVersion) &&
                   !string.IsNullOrWhiteSpace(options.TranslationRevision),
        "PublicBeta version-chain fields are required when PublicBeta is enabled.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.Enabled && !options.EventShopEnabled ||
            runtimeOptions.Value.Tier == RuntimeTier.PublicBeta,
        "PublicBeta options are allowed only when Runtime:Tier=PublicBeta.")
    .Validate<IOptions<LostFlagOptions>>(
        (options, lostFlagOptions) =>
            !options.Enabled ||
            string.Equals(options.ClientVersion, lostFlagOptions.Value.AppVersion, StringComparison.Ordinal) &&
            string.Equals(options.ResourceVersion, lostFlagOptions.Value.ResourceVersion, StringComparison.Ordinal),
        "PublicBeta client/resource versions must match LostFlag protocol versions.")
    .ValidateOnStart();

builder.Services
    .AddOptions<LocalizationOptions>()
    .Bind(builder.Configuration.GetSection(LocalizationOptions.SectionName))
    .Validate(
        options => !options.Enabled || options.IsConfigured(),
        "Localization locale, revision, and content root are required when localization is enabled.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.Enabled || runtimeOptions.Value.Tier == RuntimeTier.PublicBeta,
        "Localization overlays are allowed only when Runtime:Tier=PublicBeta.")
    .ValidateOnStart();

builder.Services
    .AddOptions<ExpeditionOptions>()
    .Bind(builder.Configuration.GetSection(ExpeditionOptions.SectionName))
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            runtimeOptions.Value.Tier != RuntimeTier.Formal ||
            options.IsFormalFailClosed(),
        "Expedition must remain fully fail-closed when Runtime:Tier=Formal.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnablePermanentBeforeExpeditionProjection &&
            !options.EnablePermanentExpeditionLifecycle ||
            runtimeOptions.Value.Tier is RuntimeTier.PublicBeta or RuntimeTier.Diagnostic,
        "Permanent expedition options are allowed only when Runtime:Tier=PublicBeta or Diagnostic.")
    .Validate(
        options =>
            !options.EnablePermanentExpeditionLifecycle ||
            options.EnablePermanentBeforeExpeditionProjection,
        "Expedition:EnablePermanentExpeditionLifecycle requires EnablePermanentBeforeExpeditionProjection.")
    .ValidateOnStart();

builder.Services
    .AddOptions<GachaOptions>()
    .Bind(builder.Configuration.GetSection(GachaOptions.SectionName))
    .Validate(
        options => options.CanEnablePublishedNormalGacha(),
        "Gacha:EnablePublishedNormalGacha requires a portable PublishedAlphaRevision and the persisted settlement implementation.")
    .ValidateOnStart();

builder.Services
    .AddOptions<LostFlagOptions>()
    .Bind(builder.Configuration.GetSection(LostFlagOptions.SectionName))
    .ValidateDataAnnotations()
    .Validate(
        options => Enum.IsDefined(options.TutorialMode),
        "LostFlag:TutorialMode must be Restoration or CompatibilitySkip.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            runtimeOptions.Value.Tier != RuntimeTier.Formal ||
            options.CompatibilityPlayerRank == CompatibilityPlayerRankPolicy.DefaultRank,
        "LostFlag:CompatibilityPlayerRank must remain 1 when Runtime:Tier=Formal.")
    .ValidateOnStart();

builder.Services
    .AddOptions<ResourceCatalogOptions>()
    .Bind(builder.Configuration.GetSection(ResourceCatalogOptions.SectionName))
    .ValidateDataAnnotations()
    .Validate(
        options => options.HasValidOverrideConfiguration,
        "Resources override content root and snapshot path must be configured together.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.HasOverride || runtimeOptions.Value.Tier == RuntimeTier.PublicBeta,
        "Resource overrides are allowed only when Runtime:Tier=PublicBeta.")
    .ValidateOnStart();

builder.Services.AddOptions<StoryOptions>()
    .Bind(builder.Configuration.GetSection(StoryOptions.SectionName))
    .Validate(
        options => options.PublishedEpisodeIds.All(id => id > 0),
        "Story:PublishedEpisodeIds must contain only positive episode IDs.")
    .Validate(
        options => options.PublishedEventArchiveChapterIds.All(id => id > 0),
        "Story:PublishedEventArchiveChapterIds must contain only positive chapter IDs.")
    .Validate<RecoveredEventStoryArchive>(
        (options, archive) =>
            options.PublishedEventArchiveChapterIds.All(chapterId =>
                archive.TryGetChapter(chapterId, out var chapter) &&
                chapter is not null &&
                chapter.Episodes.Count > 0),
        "Story:PublishedEventArchiveChapterIds must belong to non-empty chapters in the recovered event-story archive.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnableEventStoryArchive ||
            runtimeOptions.Value.Tier == RuntimeTier.PublicBeta,
        "Story:EnableEventStoryArchive is allowed only when Runtime:Tier=PublicBeta.")
    .ValidateOnStart();

builder.Services.AddOptions<QuestOptions>()
    .Bind(builder.Configuration.GetSection(QuestOptions.SectionName))
    .Validate(
        options => options.PublishedStageIds.All(id => id > 0),
        "Quest:PublishedStageIds must contain only positive stage IDs.")
    .Validate(
        options => options.CaptureStageIds.All(id => id > 0),
        "Quest:CaptureStageIds must contain only positive stage IDs.")
    .Validate(
        options => options.HasOnlySupportedStageIds(),
        $"Quest:PublishedStageIds currently supports only stage {QuestOptions.FirstNormalStageId}.")
    .Validate(
        options => options.HasOnlySupportedCaptureStageIds(),
        $"Quest:CaptureStageIds currently supports only stages {QuestOptions.FirstNormalStageId} and {QuestOptions.SecondNormalStageId}.")
    .Validate(
        options => options.CaptureStageIds.Count == 0 || options.EnableDecryptedRequestCapture,
        "Quest:CaptureStageIds requires Quest:EnableDecryptedRequestCapture.")
    .Validate(
        options => options.CaptureStageIds.Count == 0 || options.EnableBattleStartBridge,
        "Quest:CaptureStageIds requires Quest:EnableBattleStartBridge.")
    .Validate(
        options => options.HasIsolatedCaptureBoundary(),
        "Quest:CaptureStageIds cannot enable battle finish, settlement, or same-session repeat.")
    .Validate(
        options => !options.EnableBattleStartBridge ||
                   options.IsStagePublished(QuestOptions.FirstNormalStageId),
        $"Quest:EnableBattleStartBridge requires stage {QuestOptions.FirstNormalStageId} to be explicitly published.")
    .Validate(
        options => !options.EnableBattleFinishBridge || options.EnableBattleStartBridge,
        "Quest:EnableBattleFinishBridge requires Quest:EnableBattleStartBridge.")
    .Validate(
        options => !options.EnableSecondNormalPractice ||
                   options.IsStagePublished(QuestOptions.FirstNormalStageId) &&
                   options.EnableBattleStartBridge &&
                   options.EnableBattleFinishBridge,
        $"Quest:EnableSecondNormalPractice requires published stage {QuestOptions.FirstNormalStageId} and both battle bridges.")
    .Validate(
        options => !options.EnableSecondNormalPractice ||
                   !options.CaptureStageIds.Contains(QuestOptions.SecondNormalStageId),
        $"Quest:EnableSecondNormalPractice cannot share stage {QuestOptions.SecondNormalStageId} with CaptureStageIds.")
    .Validate(
        options => !options.EnableSecondNormalSettlement ||
                   options.EnableSecondNormalPractice &&
                   options.EnableBattleSettlement &&
                   options.EnableSameSessionBattleRepeat,
        "Quest:EnableSecondNormalSettlement requires second-stage practice, battle settlement, and same-session repeat.")
    .Validate(
        options => !options.EnableBattleSettlement ||
                   options.EnableBattleStartBridge && options.EnableBattleFinishBridge,
        "Quest:EnableBattleSettlement requires Quest:EnableBattleStartBridge and Quest:EnableBattleFinishBridge.")
    .Validate(
        options => !options.EnableBattleSkip ||
                   options.EnablePublishedStages,
        "Quest:EnableBattleSkip requires published stages.")
    .Validate(
        options => !options.EnableSameSessionBattleRepeat || options.EnableBattleSettlement,
        "Quest:EnableSameSessionBattleRepeat requires Quest:EnableBattleSettlement.")
    .Validate(
        options => !options.EnableStarterSkillCompatibilityProjection ||
                   options.EnableBattleStartBridge,
        "Quest:EnableStarterSkillCompatibilityProjection requires Quest:EnableBattleStartBridge.")
    .Validate(
        options => !options.EnableDecryptedRequestCapture ||
                   QuestCaptureArtifactWriter.IsCaptureDirectoryOutsideWebRoot(
                       options.DecryptedRequestCaptureDirectory,
                       builder.Environment.ContentRootPath,
                       builder.Environment.WebRootPath),
        "Quest:DecryptedRequestCaptureDirectory must resolve outside the web root when capture is enabled.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnableSecondNormalPractice ||
            runtimeOptions.Value.Tier is RuntimeTier.Diagnostic or RuntimeTier.ReleaseCandidate,
        "Quest:EnableSecondNormalPractice is allowed only when Runtime:Tier=Diagnostic or ReleaseCandidate.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnableSecondNormalSettlement ||
            runtimeOptions.Value.Tier == RuntimeTier.ReleaseCandidate,
        "Quest:EnableSecondNormalSettlement is allowed only when Runtime:Tier=ReleaseCandidate.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            runtimeOptions.Value.Tier != RuntimeTier.Formal ||
            options.IsFormalFailClosed(),
        "Quest must remain fully fail-closed when Runtime:Tier=Formal.")
    .ValidateOnStart();

builder.Services.AddOptions<ProtocolCaptureOptions>()
    .Bind(builder.Configuration.GetSection(ProtocolCaptureOptions.SectionName))
    .Validate(options => !options.EnableDecryptedResponseCapture ||
        !string.IsNullOrWhiteSpace(options.DecryptedResponseCaptureDirectory) &&
        QuestCaptureArtifactWriter.IsCaptureDirectoryOutsideWebRoot(
            options.DecryptedResponseCaptureDirectory,
            builder.Environment.ContentRootPath,
            builder.Environment.WebRootPath),
        "Protocol:DecryptedResponseCaptureDirectory must resolve outside the web root when capture is enabled.")
    .Validate(options => !options.EnableDecryptedResponseCapture ||
        options.DecryptedResponseCapturePaths.Length > 0 &&
        options.DecryptedResponseCapturePaths.All(path => !string.IsNullOrWhiteSpace(path)),
        "Protocol:DecryptedResponseCapturePaths must be non-empty when capture is enabled.")
    .Validate(options => !options.EnableDecryptedResponseCapture ||
        options.DecryptedResponseCaptureUserIds.Length > 0 &&
        options.DecryptedResponseCaptureUserIds.All(userId => userId > 0),
        "Protocol:DecryptedResponseCaptureUserIds must be non-empty when capture is enabled.")
    .Validate(options => options.MaxFilesPerPath is >= 1 and <= 500,
        "Protocol:MaxFilesPerPath must be between 1 and 500.")
    .Validate(options => options.MaxBodyBytes is >= 1024 and <= 64_000_000,
        "Protocol:MaxBodyBytes must be between 1024 and 64000000.")
    .ValidateOnStart();

builder.Services
    .AddOptions<EventOptions>()
    .Bind(builder.Configuration.GetSection(EventOptions.SectionName))
    .Validate(
        options => options.HasValidDefinitions(),
        "Events:Definitions contains an invalid event definition.")
    .Validate(
        options => options.HasUniqueDefinitionIds(),
        "Events:Definitions must use unique event_group_id values.")
    .Validate(
        options => options.HasUniqueTopGroupIds(),
        "Events:Definitions must use unique event_top_group_id values.")
    .Validate(
        options => options.HasNonOverlappingEnabledWindows(),
        "Events:Definitions must not contain overlapping enabled windows.")
    .Validate(
        options => !options.EnableReadOnlyEventTop || options.EnablePublishedEvents,
        "Events:EnableReadOnlyEventTop requires Events:EnablePublishedEvents.")
    .Validate<RecoveredEventCatalog>(
        (options, recoveredEventCatalog) =>
            options.Definitions.All(definition =>
                recoveredEventCatalog.TryGetGroup(definition.EventGroupId, out var group) &&
                group is not null &&
                definition.PublishedStageIds.All(stageId =>
                    group.Stages.Any(stage => stage.StageId == stageId)) &&
                definition.PublishedExhibitionStageIds.All(exhibitionStageId =>
                    group.ExhibitionStages.Any(stage => stage.ExhibitionStageId == exhibitionStageId)) &&
                definition.PublishedEpisodeIds.All(episodeId =>
                    group.Episodes.Any(episode => episode.EpisodeId == episodeId))),
        "Events:Definitions published stage and episode IDs must belong to the configured event_group_id in the recovered 7.4.0 event catalog. Exhibition stage IDs are validated against the same group.")
    .Validate<RecoveredEventCatalog>(
        (options, recoveredEventCatalog) =>
            options.Definitions.All(definition =>
            {
                if (!recoveredEventCatalog.TryGetGroup(definition.EventGroupId, out var group) ||
                    group is null)
                {
                    return false;
                }

                var publishedEpisodeIds = definition.PublishedEpisodeIds.ToHashSet();
                var publishedExhibitionStageIds = definition.PublishedExhibitionStageIds.ToHashSet();
                return definition.PublishedExhibitionStageIds.All(exhibitionStageId =>
                           StoryExhibitionBattleStages.IsSupported(exhibitionStageId) &&
                           group.ExhibitionStages.Any(stage =>
                               stage.ExhibitionStageId == exhibitionStageId &&
                               publishedEpisodeIds.Contains(stage.EpisodeId))) &&
                       definition.PublishedEpisodeIds.All(episodeId =>
                       {
                           var episode = group.Episodes.SingleOrDefault(candidate => candidate.EpisodeId == episodeId);
                           return episode is not null &&
                                  (episode.ExhibitionStageId is not int exhibitionStageId ||
                                  StoryExhibitionBattleStages.IsSupported(exhibitionStageId) &&
                                  publishedExhibitionStageIds.Contains(exhibitionStageId));
                       });
            }),
        "Events:Definitions may publish only implemented story exhibition stages, and every linked episode/stage pair must be published together.")
    .Validate<IServiceProvider>(
        (options, services) =>
            options.Definitions.All(definition =>
                definition.PublishedStageIds.Count == 0 ||
                services.GetService<LaunchEventStageCatalog>()?.IsPublishedStageSetClosed(
                    definition.EventGroupId, definition.PublishedStageIds) == true ||
                services.GetRequiredService<EventNativeCombatDependencyLedgerCatalog>().IsPublishedStageSetClosed(
                    definition.EventGroupId,
                    definition.PublishedStageIds)),
        "Events:Definitions published stage IDs must be closed by the event native-combat dependency ledger.")
    .Validate<IOptions<QuestOptions>>(
        (options, questOptions) =>
            !options.EnableEventStageBattles ||
            (options.EnablePublishedEvents &&
             questOptions.Value.EnableBattleStartBridge &&
             questOptions.Value.EnableBattleFinishBridge &&
             questOptions.Value.EnableBattleSettlement),
        "Events:EnableEventStageBattles requires Events:EnablePublishedEvents and Quest battle start, finish, and settlement gates.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            runtimeOptions.Value.Tier != RuntimeTier.Formal ||
            !options.EnablePublishedEvents &&
            !options.EnableReadOnlyEventTop &&
            !options.EnableEventStageBattles,
        "Events must remain fully fail-closed when Runtime:Tier=Formal.")
    .ValidateOnStart();

builder.Services
    .AddOptions<MercenaryOptions>()
    .Bind(builder.Configuration.GetSection(MercenaryOptions.SectionName))
    .Validate(
        options => !options.EnableFixedNpc || options.HasValidFixedNpc(),
        "Mercenary fixed NPC configuration is invalid.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            runtimeOptions.Value.Tier != RuntimeTier.Formal || !options.EnableFixedNpc,
        "Mercenary:EnableFixedNpc is not allowed in Formal runtime.")
    .ValidateOnStart();

builder.Services.AddOptions<UnitOptions>()
    .Bind(builder.Configuration.GetSection(UnitOptions.SectionName))
    .Validate(
        options =>
            (!options.EnableDecryptedRequestCapture &&
             !options.EnableRankUpCapture &&
             !options.EnablePromotionCapture) ||
                   QuestCaptureArtifactWriter.IsCaptureDirectoryOutsideWebRoot(
                       options.DecryptedRequestCaptureDirectory,
                       builder.Environment.ContentRootPath,
                       builder.Environment.WebRootPath),
        "Unit:DecryptedRequestCaptureDirectory must resolve outside the web root when capture is enabled.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            runtimeOptions.Value.Tier != RuntimeTier.Formal ||
            options.IsFormalFailClosed(),
        "Unit must remain fully fail-closed when Runtime:Tier=Formal.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnableExpItemUse ||
            runtimeOptions.Value.Tier is RuntimeTier.ReleaseCandidate or RuntimeTier.PublicBeta,
        "Unit:EnableExpItemUse is allowed only in ReleaseCandidate or PublicBeta.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnableRankUp ||
            runtimeOptions.Value.Tier is RuntimeTier.ReleaseCandidate or RuntimeTier.PublicBeta,
        "Unit:EnableRankUp is allowed only in ReleaseCandidate or PublicBeta.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnableRankUpCapture ||
            runtimeOptions.Value.Tier == RuntimeTier.ReleaseCandidate,
        "Unit:EnableRankUpCapture is allowed only when Runtime:Tier=ReleaseCandidate.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnablePromotionCapture ||
            runtimeOptions.Value.Tier == RuntimeTier.ReleaseCandidate,
        "Unit:EnablePromotionCapture is allowed only when Runtime:Tier=ReleaseCandidate.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnablePromotion ||
            runtimeOptions.Value.Tier is RuntimeTier.ReleaseCandidate or RuntimeTier.PublicBeta,
        "Unit:EnablePromotion is allowed only in ReleaseCandidate or PublicBeta.")
    .Validate(
        options =>
            !options.EnableDecryptedRequestCapture ||
            !options.EnableSkillLevelUp &&
            !options.EnableExpItemUse &&
            !options.EnableRankUpCapture &&
            !options.EnableRankUpCaptureUiProjection &&
            !options.EnableRankUp &&
            !options.EnablePromotionCapture &&
            !options.EnablePromotion,
        "Unit:EnableDecryptedRequestCapture requires every unit mutation and isolated capture gate to remain disabled.")
    .Validate(
        options =>
            !options.EnableRankUpCapture ||
            !options.EnableDecryptedRequestCapture &&
            !options.EnableSkillLevelUp &&
            !options.EnableExpItemUse &&
            !options.EnableRankUp &&
            !options.EnablePromotionCapture &&
            !options.EnablePromotion,
        "Unit:EnableRankUpCapture requires every unit mutation and other capture gate to remain disabled.")
    .Validate(
        options =>
            !options.EnablePromotionCapture ||
            !options.EnableDecryptedRequestCapture &&
            !options.EnableSkillLevelUp &&
            !options.EnableExpItemUse &&
            !options.EnableRankUpCapture &&
            !options.EnableRankUpCaptureUiProjection &&
            !options.EnableRankUp &&
            !options.EnablePromotion,
        "Unit:EnablePromotionCapture requires every unit mutation and other capture gate to remain disabled.")
    .Validate(
        options =>
            !options.EnableRankUp ||
            !options.EnableDecryptedRequestCapture &&
            !options.EnableRankUpCapture &&
            !options.EnableRankUpCaptureUiProjection &&
            !options.EnablePromotionCapture,
        "Unit:EnableRankUp cannot coexist with a unit request capture gate.")
    .Validate(
        options =>
            !options.EnablePromotion ||
            !options.EnableDecryptedRequestCapture &&
            !options.EnableRankUpCapture &&
            !options.EnableRankUpCaptureUiProjection &&
            !options.EnablePromotionCapture,
        "Unit:EnablePromotion cannot coexist with a unit request capture gate.")
    .Validate(
        options =>
            !options.EnableRankUpCaptureUiProjection ||
            options.EnableRankUpCapture,
        "Unit:EnableRankUpCaptureUiProjection requires Unit:EnableRankUpCapture=true.")
    .Validate<IOptions<RuntimeOptions>, IOptions<LostFlagOptions>>(
        (unitOptions, runtimeOptions, lostFlagOptions) =>
            CompatibilityPlayerRankPolicy.IsAllowed(
                lostFlagOptions.Value.CompatibilityPlayerRank,
                runtimeOptions.Value.Tier,
                unitOptions.EnableDecryptedRequestCapture,
                unitOptions.EnableSkillLevelUp,
                unitOptions.EnableExpItemUse),
        "LostFlag:CompatibilityPlayerRank=2 requires Runtime:Tier=ReleaseCandidate, Unit:EnableSkillLevelUp=false, and exactly one of Unit:EnableDecryptedRequestCapture or Unit:EnableExpItemUse.")
    .ValidateOnStart();

builder.Services.AddOptions<ProfileOptions>()
    .Bind(builder.Configuration.GetSection(ProfileOptions.SectionName))
    .Validate(
        options => options.MaxCaptureArtifacts is >= 1 and <= 256,
        "Profile:MaxCaptureArtifacts must be between 1 and 256.")
    .Validate(
        options =>
            !options.EnableCommentPersistence ||
            options.MaxCommentTextElements is >= 1 and <= 256,
        "Profile:MaxCommentTextElements must be between 1 and 256 when comment persistence is enabled.")
    .Validate(
        options =>
            !options.EnableProfileSettingPersistence ||
            options.MaxProfileSpeakerTextElements is >= 1 and <= 64,
        "Profile:MaxProfileSpeakerTextElements must be between 1 and 64 when profile-setting persistence is enabled.")
    .Validate(
        options =>
            !options.EnableProfileSettingPersistence ||
            options.MaxProfileCommentTextElements is >= 1 and <= 256,
        "Profile:MaxProfileCommentTextElements must be between 1 and 256 when profile-setting persistence is enabled.")
    .Validate(
        options =>
            !options.EnableDecryptedRequestCapture ||
            ProfileCaptureArtifactWriter.IsCaptureDirectoryOutsideWebRoot(
                options.DecryptedRequestCaptureDirectory,
                builder.Environment.ContentRootPath,
                builder.Environment.WebRootPath),
        "Profile:DecryptedRequestCaptureDirectory must resolve outside the web root when capture is enabled.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnableDecryptedRequestCapture ||
            runtimeOptions.Value.Tier == RuntimeTier.ReleaseCandidate,
        "Profile:EnableDecryptedRequestCapture is allowed only when Runtime:Tier=ReleaseCandidate.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnableCommentPersistence ||
            runtimeOptions.Value.Tier == RuntimeTier.ReleaseCandidate,
        "Profile:EnableCommentPersistence is allowed only when Runtime:Tier=ReleaseCandidate.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnableProfileSettingPersistence ||
            runtimeOptions.Value.Tier is RuntimeTier.ReleaseCandidate or RuntimeTier.PublicBeta,
        "Profile:EnableProfileSettingPersistence is allowed only when Runtime:Tier=ReleaseCandidate or PublicBeta.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.EnableAllProfileAvatarViewing ||
            options.EnableProfileSettingPersistence && runtimeOptions.Value.Tier == RuntimeTier.PublicBeta,
        "Profile:EnableAllProfileAvatarViewing requires PublicBeta profile-setting persistence.")
    .Validate(
        options =>
            !options.EnableProfileSettingPersistence ||
            !options.EnableDecryptedRequestCapture &&
            !options.EnableCommentPersistence &&
            !options.ContinueAfterProfileSettingCapture,
        "Profile-setting persistence must be isolated from capture and legacy comment persistence.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            !options.ContinueAfterProfileSettingCapture ||
            options.EnableDecryptedRequestCapture &&
            runtimeOptions.Value.Tier == RuntimeTier.ReleaseCandidate,
        "Profile:ContinueAfterProfileSettingCapture requires ReleaseCandidate profile capture.")
    .Validate<IOptions<RuntimeOptions>>(
        (options, runtimeOptions) =>
            runtimeOptions.Value.Tier != RuntimeTier.Formal ||
            options.IsFormalFailClosed(),
        "Profile must remain fully fail-closed when Runtime:Tier=Formal.")
    .ValidateOnStart();

builder.Services.AddOptions<HomeCustomizationOptions>()
    .Bind(builder.Configuration.GetSection(HomeCustomizationOptions.SectionName))
    .ValidateDataAnnotations()
    .Validate(
        options => options.HasOnlyVerifiedDistinctItemIds(),
        "HomeCustomization must contain only distinct resource-closed Public Alpha background and BGM item IDs.")
    .ValidateOnStart();

// Supply IGameMessageCipher from the deployment-specific protocol adapter.
builder.Services.AddSingleton<ProtocolCrypto>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<ProtocolCodec>();
builder.Services.AddSingleton<ReleaseManifestService>();
builder.Services.AddSingleton<ReleaseVersionRegistry>();
builder.Services.AddSingleton<TranslationCatalog>();
builder.Services.AddSingleton<IContentReleaseReferenceValidator, ContentReleaseReferenceValidator>();
builder.Services.AddSingleton<ContentReleasePublicationService>();
builder.Services.AddSingleton<ContentReleaseSchedulingService>();
builder.Services.AddSingleton<ContentReleaseRequestSnapshotResolver>();
builder.Services.AddSingleton<ContentReleaseRequestSnapshotAccessor>();
var baselinePlayable = AlphaPlayableUnitCatalog.LoadFromContentRoot(builder.Environment.ContentRootPath);
builder.Services.AddSingleton(baselinePlayable);
builder.Services.AddSingleton(_ => UnitPromotionCatalog.LoadFromContentRoot(builder.Environment.ContentRootPath, baselinePlayable));
builder.Services.AddSingleton(_ => UnitRankUpCatalog.LoadFromContentRoot(builder.Environment.ContentRootPath, baselinePlayable));
builder.Services.AddSingleton(_ => UnitSkillLevelUpCatalog.LoadFromContentRoot(builder.Environment.ContentRootPath, baselinePlayable));
builder.Services.AddSingleton<EquipmentProgressionCatalog>(
    _ => EquipmentProgressionCatalog.LoadFromContentRoot(
        builder.Environment.ContentRootPath));
builder.Services.AddSingleton<MainlineStageLedgerCatalog>(
    _ => MainlineStageLedgerCatalog.LoadFromContentRoot(builder.Environment.ContentRootPath));
builder.Services.AddSingleton<OrdinaryMainlineDropCatalog>(
    services => OrdinaryMainlineDropCatalog.LoadFromContentRoot(
        builder.Environment.ContentRootPath,
        services.GetRequiredService<MainlineStageLedgerCatalog>()));
builder.Services.AddSingleton<
    IOrdinaryBattleDropRandomSource,
    CryptographicOrdinaryBattleDropRandomSource>();
builder.Services.AddSingleton<OrdinaryBattleDropRollService>();
builder.Services.AddSingleton<EventBattleDropCatalog>(
    _ => EventBattleDropCatalog.LoadFromContentRoot(builder.Environment.ContentRootPath));
builder.Services.AddSingleton<IEventBattleDropRandomSource, CryptographicEventBattleDropRandomSource>();
builder.Services.AddSingleton<EventBattleDropRollService>();
builder.Services.AddSingleton<NativeCombatDependencyLedgerCatalog>(
    services => NativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
        builder.Environment.ContentRootPath,
        services.GetRequiredService<MainlineStageLedgerCatalog>()));
builder.Services.AddSingleton<BattleGrowthCatalog>(
    _ => BattleGrowthCatalog.LoadFromContentRoot(builder.Environment.ContentRootPath));
builder.Services.AddSingleton<UnitVoicePublicationCatalog>(
    services =>
    {
        var logger = services.GetRequiredService<ILogger<UnitVoicePublicationCatalog>>();
        // Unit voice files are packaged with the offline client. The server only
        // publishes the approved message IDs; server-side resource availability
        // must not hide them from clients that already have the local packages.
        var catalog = UnitVoicePublicationCatalog.LoadAvailableFromContentRoot(
            builder.Environment.ContentRootPath,
            baselinePlayable,
            isVoiceResourceAvailable: null,
            issue => logger.LogWarning("Optional unit voice content skipped: {Issue}", issue));
        logger.LogInformation(
            "Optional unit voice publication loaded: units={PublishedUnits}, messages={PublishedMessages}",
            catalog.Publications.Count,
            catalog.Publications.Sum(publication => publication.Messages.Count));
        return catalog;
    });
builder.Services.AddSingleton<NormalGachaPrizeCatalog>(
    _ => NormalGachaPrizeCatalog.LoadFromContentRoot(builder.Environment.ContentRootPath));
// Koi-Koi opponents, lines and customisation items. The ledger is copied beside
// the assembly rather than embedded, so a dll-only deploy leaves it stale.
builder.Services.AddSingleton<KoikoiMasterCatalog>(
    _ => KoikoiMasterCatalog.LoadFromContentRoot(builder.Environment.ContentRootPath));
// The 木札 shelf. Embedded rather than copied, so it cannot go stale the way the
// master above can; it cross-checks itself against that master on load.
builder.Services.AddSingleton<KoikoiShopCatalog>(
    provider => KoikoiShopCatalog.LoadEmbedded(provider.GetRequiredService<KoikoiMasterCatalog>()));
// The 29 Master items whose is_not_for_sale is 0, with their sale prices. Embedded
// for the same reason as the shelf above.
builder.Services.AddSingleton<ItemSaleCatalog>(_ => ItemSaleCatalog.LoadEmbedded());
// Recovered Master snapshots for synonym slots, treasure containers, artifact
// modules, raids and total war. Each one validates its whole snapshot in its
// constructor, so a truncated or mis-shipped Content file fails loudly rather
// than handing a half-loaded table to a request. They are resolved eagerly
// after the host is built — see the startup validation block below.
builder.Services.AddSingleton<RecoveredSynonymCatalog>();
builder.Services.AddSingleton<RecoveredTreasureCatalog>();
builder.Services.AddSingleton<RecoveredArtifactCatalog>();
builder.Services.AddSingleton<RecoveredRaidCatalog>();
builder.Services.AddSingleton<RecoveredTotalWarCatalog>();
builder.Services.AddSingleton(_ => TotalWarEventBoostCatalog.Load());
builder.Services.AddSingleton(RaidContributionCatalog.Load());
builder.Services.AddSingleton<SpecializedGameplayShopCatalog>();
builder.Services.AddSingleton<SpecializedGameplayShopService>();
builder.Services.AddSingleton<RuinKeyShopCatalog>();
builder.Services.AddSingleton(_ => RuinKeyExchangeEntryCatalog.LoadEmbedded());
builder.Services.AddSingleton<RuinKeyShopService>();
builder.Services.AddSingleton<RuinShardShopCatalog>();
builder.Services.AddSingleton<RuinShardShopService>();
builder.Services.AddSingleton<SpecializedGameplayFlowService>();
builder.Services.AddSingleton<TotalWarJackpotService>();
builder.Services.AddSingleton<RescueFlowService>();
builder.Services.AddSingleton<ConquestFlowService>();
builder.Configuration.AddJsonFile("Content/launch-gacha-schedule.json", optional: true, reloadOnChange: true);
builder.Services.Configure<LaunchGachaOptions>(builder.Configuration.GetSection(LaunchGachaOptions.SectionName));
builder.Services.AddSingleton(_ => LaunchGachaCatalog.LoadFromContentRoot(builder.Environment.ContentRootPath));
builder.Services.AddSingleton<LaunchGachaPublicationService>(services =>
{
    var resources = services.GetRequiredService<ResourceCatalog>();
    var packagesByPath = resources.GetDownloadPackages(false).GroupBy(p => p.FilePath)
        .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
    return new LaunchGachaPublicationService(services.GetRequiredService<LaunchGachaCatalog>(),
        services.GetRequiredService<IOptionsMonitor<LaunchGachaOptions>>(), path =>
            resources.IsApkGachaSeedPathAvailable(path) ||
            (packagesByPath.TryGetValue(path, out var packages) && packages.Any(package =>
                resources.TryGetStaticFile(package.RemotePath, out var file) &&
                File.Exists(file.AbsolutePath) && new FileInfo(file.AbsolutePath).Length == package.FileSize)));
});
builder.Services.AddSingleton<NormalGachaPoolRevisionCatalog>();
builder.Services.AddSingleton<NormalGachaClientClosureCatalog>(
    services => NormalGachaClientClosureCatalog.LoadFromContentRoot(
        builder.Environment.ContentRootPath,
        services.GetRequiredService<NormalGachaPrizeCatalog>()));
builder.Services.AddSingleton<INormalGachaRandomSource, CryptographicNormalGachaRandomSource>();
builder.Services.AddSingleton<NormalGachaPrizeDrawService>();
builder.Services.AddSingleton(serviceProvider =>
{
    var presentation = GachaPresentationCatalog.LoadFromContentRoot(
        serviceProvider.GetRequiredService<IWebHostEnvironment>().ContentRootPath);
    serviceProvider.GetRequiredService<LaunchGachaCatalog>().ValidatePresentation(presentation);
    return presentation;
});
builder.Services.AddSingleton<GachaPresentationSelector>();
builder.Services.AddSingleton<StartupFlowService>();
builder.Services.Configure<HolidayLetterOptions>(builder.Configuration.GetSection("HolidayLetters"));
// Existing authored letters stay bound to the approved roster. Development
// candidates have no authored holiday correspondence yet.
builder.Services.AddSingleton(services => new HolidayLetterCatalog(baselinePlayable,
    services.GetRequiredService<IOptions<HolidayLetterOptions>>(), builder.Environment));
builder.Services.AddSingleton<IHolidayLetterStore>(services =>
    services.GetRequiredService<IPresentboxStore>().ProviderName == "Postgres"
        ? new PostgresHolidayLetterStore(builder.Configuration, services.GetRequiredService<HolidayLetterCatalog>())
        : new InMemoryHolidayLetterStore(services.GetRequiredService<IPlayerStore>(),
            services.GetRequiredService<IPresentboxStore>(), services.GetRequiredService<HolidayLetterCatalog>()));
builder.Services.AddSingleton<HolidayLetterService>();
builder.Services.AddSingleton<GachaFlowService>();
builder.Services.AddSingleton<StaminaRecoveryFlowService>();
builder.Services.AddSingleton<MissionFlowService>();
builder.Services.AddSingleton<PresentboxFlowService>();
builder.Services.AddSingleton<WarehouseFlowService>();
builder.Services.AddSingleton<ShopFlowService>();
builder.Services.AddSingleton<CharacterShopCatalog>();
builder.Services.AddSingleton<CharacterShopService>();
builder.Services.AddSingleton<ProfileFlowService>();
builder.Services.AddSingleton<ProfileCaptureFlowService>();
builder.Services.AddSingleton<UserCooperationStatusFlowService>();
builder.Services.AddSingleton<ProfileCaptureArtifactWriter>();
builder.Services.AddSingleton<StoryFlowService>();
builder.Services.AddSingleton<DeckFlowService>();
builder.Services.AddSingleton<EquipmentFlowService>();
builder.Services.AddSingleton<ItemFlowService>();
builder.Services.AddSingleton<HomeSettingFlowService>();
builder.Services.AddSingleton<QuestCaptureFlowService>();
builder.Services.AddSingleton<QuestCaptureArtifactWriter>();
builder.Services.AddSingleton<ProtocolResponseCaptureWriter>();
builder.Services.AddSingleton<UnitCaptureFlowService>();
builder.Services.AddSingleton<UnitCaptureArtifactWriter>();
builder.Services.AddSingleton<UnitSkillLevelUpFlowService>();
builder.Services.AddSingleton<UnitExpItemUseFlowService>();
builder.Services.AddSingleton<UnitRankUpFlowService>();
builder.Services.AddSingleton<UnitPromotionFlowService>();
builder.Services.AddSingleton<UnitVoiceListFlowService>();
builder.Services.AddSingleton<RecoveredEventCatalog>(
    _ => RecoveredEventCatalog.LoadFromContentRoot(
        Path.Combine(builder.Environment.ContentRootPath, "Content"),
        builder.Configuration["Events:RecoveredCatalogFileName"]));
if (!string.IsNullOrWhiteSpace(builder.Configuration["Events:LaunchStageClosureFileName"]))
{
    builder.Services.AddSingleton(services =>
    {
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(
            Path.Combine(builder.Environment.ContentRootPath, "Content"),
            builder.Configuration["Events:LaunchStageClosureFileName"]);
        closure.ValidateAgainst(services.GetRequiredService<RecoveredEventCatalog>());
        return closure;
    });
    if (builder.Configuration["Storage:Provider"] == "Postgres")
    {
        builder.Services.AddSingleton(_ => LaunchEventMissionCatalog.Load());
        builder.Services.AddSingleton<PostgresLaunchEventMissionStore>();
        builder.Services.AddSingleton<LaunchEventMissionService>();
        builder.Services.AddSingleton(_ => LaunchEventLoginBonusCatalog.Load());
        builder.Services.AddSingleton<PostgresLaunchEventLoginBonusStore>();
        builder.Services.AddSingleton<LaunchEventLoginBonusService>();
        builder.Services.AddSingleton<PermanentSigninService>();
    }
}
if (builder.Configuration["Storage:Provider"] == "Postgres")
{
    builder.Services.AddSingleton(_ => LaunchEventStoryRewardCatalog.Load());
    builder.Services.AddSingleton(services => EventStoryRewardCatalog.Load(
        services.GetRequiredService<RecoveredEventStoryArchive>(),
        services.GetRequiredService<LaunchEventStoryRewardCatalog>(),
        services.GetRequiredService<AlphaPlayableUnitCatalog>()));
    builder.Services.AddSingleton<PostgresLaunchEventStoryRewardStore>();
    builder.Services.AddSingleton(services => StoryEpisodeRewardCatalog.Load(
        services.GetRequiredService<AlphaPlayableUnitCatalog>(),
        services.GetRequiredService<EquipmentCatalogService>()));
}
builder.Services.AddSingleton<EventNativeCombatDependencyLedgerCatalog>(
    services => EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
        builder.Environment.ContentRootPath,
        services.GetRequiredService<RecoveredEventCatalog>(),
        builder.Configuration["Events:NativeCombatLedgerFileName"]));
builder.Services.AddSingleton<RecoveredEventPointCatalog>(
    _ => RecoveredEventPointCatalog.LoadFromContentRoot(
        Path.Combine(builder.Environment.ContentRootPath, "Content")));
builder.Services.AddSingleton<EventActivityProfileCatalog>(
    _ => EventActivityProfileCatalog.LoadFromContentRoot(
        Path.Combine(builder.Environment.ContentRootPath, "Content")));
builder.Services.AddSingleton(_ => Event1PointMissionCatalog.Load());
builder.Services.AddSingleton<RecoveredEventStoryArchive>(
    _ => RecoveredEventStoryArchive.LoadFromContentRoot(
        Path.Combine(builder.Environment.ContentRootPath, "Content")));
builder.Services.AddSingleton<EventTopFlowService>();
builder.Services.AddSingleton<EventStageBattlePolicy>();
builder.Services.AddSingleton<EventReleaseProjectionService>();
builder.Services.AddSingleton<OpenedEventIdsProjectionService>();
builder.Services.AddSingleton<EventCompatibilityTimeResolver>();
builder.Services.AddSingleton<EventCompatibilitySnapshotAccessor>();
builder.Services.AddSingleton<CompatibilityClock>();
builder.Services.AddSingleton<StoryExhibitionBattlePolicy>();
builder.Services.AddSingleton<BattleSessionOperationLock>();
builder.Services.AddSingleton<ActiveBattleTicketStore>();
builder.Services.AddSingleton<UnitViewChangeFlowService>();
builder.Services.AddSingleton<QuestBattleStartFlowService>();
builder.Services.AddSingleton<QuestBattleFinishFlowService>();
builder.Services.AddSingleton<QuestBattleSkipFlowService>();
builder.Services.AddSingleton<QuestStageClearOrganizationListFlowService>();
builder.Services.AddSingleton<TrainingFlowService>();
builder.Services.AddSingleton<StoryUnlockService>();
builder.Services.AddSingleton<ResourceCatalog>();
builder.Services.AddSingleton<EquipmentCatalogService>();
builder.Services.AddSingleton<EquipmentProtocolProjection>();
builder.Services.AddSingleton<ResourcePackageService>();
builder.Services.AddSingleton(
    services => new NormalGachaRecoveryGateService(
        services.GetRequiredService<INormalGachaRecoveryGateStore>(),
        path => services.GetRequiredService<ResourceCatalog>().TryGetStaticFile(path, out _)));
builder.Services.Configure<ForwardedHeadersOptions>(
    options =>
    {
        options.ForwardedHeaders =
            ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;
        options.RequireHeaderSymmetry = true;
        foreach (var proxy in builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [])
        {
            options.KnownProxies.Add(System.Net.IPAddress.Parse(proxy));
        }
    });
builder.Services.AddRateLimiter(
    options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<HttpContext, string>(context => serverProtection.Enabled && HotUpdateRequestPolicy.IsHotUpdate(context.Request.Path)
                ? RateLimitPartition.GetConcurrencyLimiter("server", _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = serverProtection.MaxConcurrentRequests,
                    QueueLimit = 0
                })
                : RateLimitPartition.GetNoLimiter("disabled")),
            PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                if (!serverProtection.Enabled || !HotUpdateRequestPolicy.IsHotUpdate(context.Request.Path)) return RateLimitPartition.GetNoLimiter("disabled");
                var resources = context.Request.Path.StartsWithSegments("/resources");
                var partition = (resources ? "resources:" : "api:") +
                    (context.Connection.RemoteIpAddress?.ToString() ?? "unknown");
                return RateLimitPartition.GetFixedWindowLimiter(partition, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = serverProtection.IpRequestsPerMinute * (resources ? 4 : 1),
                    Window = TimeSpan.FromMinutes(1),
                    AutoReplenishment = true,
                    QueueLimit = 0
                });
            }));
        options.AddConcurrencyLimiter(
            StartupEndpoints.ResourcePackagesRateLimitPolicy,
            limiter =>
            {
                limiter.PermitLimit = 1;
                limiter.QueueLimit = 1;
                limiter.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
            });
        // Existing endpoint metadata stays compatible; normal user actions
        // have no frequency quota. Only hot-update resources are rate limited.
    });

var storageProvider = builder.Configuration["Storage:Provider"] ?? "InMemory";
if (string.Equals(storageProvider, "Postgres", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<PostgresSchemaMigrator>();
    builder.Services.AddSingleton<IPlayerStore, PostgresPlayerStore>();
    builder.Services.AddSingleton<PostgresExpeditionDeckStore>();
    builder.Services.AddSingleton<ExpeditionDeckFlowService>();
    builder.Services.AddSingleton<PostgresSpecializedDeckStore>();
    builder.Services.AddSingleton<SpecializedDeckFlowService>();
    builder.Services.AddSingleton<RuinDeckFlowService>();

    // Synonyms, treasures and artifact modules are ruin drops, but their list endpoints answer
    // whether exploration is enabled or not, so this store is registered outside the switch.
    builder.Services.AddSingleton<PostgresRuinInventoryStore>();

    // Spending those three inventories is likewise independent of exploration: a player can hold
    // treasures and modules from an earlier run even with exploration switched off, and the
    // synonym slot screens are reachable from the unit detail page rather than from the ruins.
    builder.Services.AddSingleton<PostgresUnitSynonymSlotStore>();
    builder.Services.AddSingleton<PostgresRuinInventoryMutationStore>();
    // The mission service validates saved ruin progress even with new exploration disabled.
    builder.Services.AddSingleton<RecoveredRuinExplorationCatalog>();
    if (builder.Configuration.GetValue<bool>("Ruin:EnableExploration"))
    {
        builder.Services.AddSingleton<RuinPrologueCatalog>();
        builder.Services.AddSingleton<PostgresRuinBattleSnapshotLoader>();
        builder.Services.AddSingleton<PostgresRuinExplorationStore>();
    }
    builder.Services.AddSingleton<PostgresKoikoiStore>();
    builder.Services.AddSingleton(FriendSocialLimits.Default);
    builder.Services.AddSingleton(FriendNiceRules.Default);
    builder.Services.AddSingleton<PostgresFriendSocialStore>();
    builder.Services.AddSingleton<HomeActivityNotificationService>();
    builder.Services.AddSingleton<IFriendSocialStore>(
        services => services.GetRequiredService<PostgresFriendSocialStore>());
    builder.Services.AddSingleton<IFriendNiceStore>(
        services => services.GetRequiredService<PostgresFriendSocialStore>());
    builder.Services.AddSingleton<FriendFlowService>();
    builder.Services.AddSingleton<FriendNiceFlowService>();
    builder.Services.AddSingleton<PostgresMercenarySupportStore>();
    builder.Services.AddSingleton<IMercenarySupportStore>(services => services.GetRequiredService<PostgresMercenarySupportStore>());
    builder.Services.AddSingleton<IMercenaryRewardStore>(services => services.GetRequiredService<PostgresMercenarySupportStore>());
    builder.Services.AddSingleton<MercenarySupportFlowService>();
    builder.Services.AddSingleton<IMercenaryDirectoryStore, PostgresMercenaryDirectoryStore>();
    builder.Services.AddSingleton<NativeUnitParameterCalculator>();
    builder.Services.AddSingleton<MercenaryDirectoryFlowService>();
    builder.Services.AddSingleton<PostgresPlayerAssetStore>();
    builder.Services.AddSingleton<PostgresPlayerEquipmentStore>();
    builder.Services.AddSingleton<PostgresEquipmentUsageReader>();
    builder.Services.AddSingleton<PostgresPlayerEquipmentWarehouseStore>();
    builder.Services.AddSingleton<IPlayerEquipmentReader>(
        services => services.GetRequiredService<PostgresPlayerEquipmentStore>());
    builder.Services.AddSingleton<IPlayerEquipmentLockStore>(
        services => services.GetRequiredService<PostgresPlayerEquipmentStore>());
    builder.Services.AddSingleton<IPlayerEquipmentSaleStore>(
        services => services.GetRequiredService<PostgresPlayerEquipmentStore>());
    builder.Services.AddSingleton<IPlayerEquipmentEnhancementStore>(
        services => services.GetRequiredService<PostgresPlayerEquipmentStore>());
    builder.Services.AddSingleton<IPlayerGrowthEquipmentReader>(
        services => services.GetRequiredService<PostgresPlayerEquipmentStore>());
    builder.Services.AddSingleton<IPlayerEquipmentExtensionStore>(
        services => services.GetRequiredService<PostgresPlayerEquipmentStore>());
    builder.Services.AddSingleton<IPlayerEquipmentWarehouseStore>(
        services => services.GetRequiredService<PostgresPlayerEquipmentWarehouseStore>());
    builder.Services.AddSingleton<ITutorialGachaCompletionStore, PostgresTutorialGachaCompletionStore>();
    builder.Services.AddSingleton<PostgresBattleSettlementStore>();
    builder.Services.AddSingleton<IBattleSettlementStore>(
        services => services.GetRequiredService<PostgresBattleSettlementStore>());
    builder.Services.AddSingleton<IOrdinaryBattleSkipStore>(
        services => services.GetRequiredService<PostgresBattleSettlementStore>());
    builder.Services.AddSingleton<IPlayerStaminaRecoveryStore>(
        services => services.GetRequiredService<PostgresBattleSettlementStore>());
    builder.Services.AddSingleton<IMissionRewardClaimStore, PostgresMissionRewardClaimStore>();
    builder.Services.AddSingleton(_ => SpecializedGameplayMissionCatalog.Load());
    builder.Services.AddSingleton<SpecializedGameplayMissionService>();
    builder.Services.AddSingleton(_ => CharacterMissionCatalog.Load());
    builder.Services.AddSingleton<IUnitBattleWinCountStore, PostgresUnitBattleWinCountStore>();
    builder.Services.AddSingleton<IKoikoiMissionCountStore, PostgresKoikoiMissionCountStore>();
    builder.Services.AddSingleton<ICharacterMissionRewardClaimStore, PostgresCharacterMissionRewardClaimStore>();
    builder.Services.AddSingleton<IStageProgressReader>(
        services => services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IStageMissionProgressReader>(
        services => services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IPlayerStaminaReader>(
        services => services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IPlayerAssetReader>(
        services => services.GetRequiredService<PostgresPlayerAssetStore>());
    builder.Services.AddSingleton<IPlayerAssetTransactionStore>(
        services => services.GetRequiredService<PostgresPlayerAssetStore>());
    builder.Services.AddSingleton<PostgresTrainingStore>();
    builder.Services.AddSingleton<ITrainingStore>(
        services => services.GetRequiredService<PostgresTrainingStore>());
    builder.Services.AddSingleton<ITrainingReadStore>(
        services => services.GetRequiredService<PostgresTrainingStore>());
    builder.Services.AddSingleton<IPlayerEventProgressReader>(
        services => services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IPlayerUnitSkillReader>(
        services => (IPlayerUnitSkillReader)services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IUnitSkillLevelUpStore>(
        services => (IUnitSkillLevelUpStore)services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IUnitExpItemUseStore>(
        services => (IUnitExpItemUseStore)services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IUnitRankUpStore>(
        services => (IUnitRankUpStore)services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IUnitPromotionStore>(
        services => (IUnitPromotionStore)services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IStoryExhibitionBattleStore, PostgresStoryExhibitionBattleStore>();
    builder.Services.AddSingleton<IEventReleaseStore, PostgresEventReleaseStore>();
    builder.Services.AddSingleton<IContentReleaseStore, PostgresContentReleaseStore>();
    builder.Services.AddSingleton<IOutboxJobStore, PostgresOutboxJobStore>();
    builder.Services.AddSingleton<INormalGachaRecoveryGateStore, PostgresNormalGachaRecoveryGateStore>();
    builder.Services.AddSingleton<INormalGachaAlphaStore, PostgresNormalGachaAlphaStore>();
    builder.Services.AddSingleton<IEventShopStore>(services =>
        new PostgresEventShopStore(
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<PostgresPlayerAssetStore>(),
            services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value));
    builder.Services.AddSingleton<IExpeditionStore, PostgresExpeditionStore>();
    builder.Services.AddSingleton<
        ICompatibilityClockAnchorStore,
        PostgresCompatibilityClockAnchorStore>();
    builder.Services.AddSingleton<IPresentboxStore>(services =>
        new PostgresPresentboxStore(
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<PostgresPlayerAssetStore>(),
            services.GetRequiredService<EquipmentProtocolProjection>(),
            services.GetRequiredService<AlphaPlayableUnitCatalog>(),
            services.GetRequiredService<UnitSkillLevelUpCatalog>()));
}
else
{
    builder.Services.AddSingleton<InMemoryPlayerStore>(services => new InMemoryPlayerStore(
        services.GetRequiredService<IOptions<LostFlagOptions>>(),
        services.GetRequiredService<IOptions<HomeCustomizationOptions>>(),
        (user, ct) => services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user, ct)));
    builder.Services.AddSingleton<IPlayerStore>(
        services => services.GetRequiredService<InMemoryPlayerStore>());
    builder.Services.AddSingleton<IInMemoryPlayerSessionGate>(
        services => services.GetRequiredService<InMemoryPlayerStore>());
    builder.Services.AddSingleton<IInMemoryPlayerMutationSessionGate>(
        services => services.GetRequiredService<InMemoryPlayerStore>());
    builder.Services.AddSingleton<InMemoryAuditStore>();
    builder.Services.AddSingleton<EmptyPlayerEquipmentReader>();
    builder.Services.AddSingleton<IPlayerEquipmentReader>(
        services => services.GetRequiredService<EmptyPlayerEquipmentReader>());
    builder.Services.AddSingleton<IPlayerEquipmentLockStore>(
        services => services.GetRequiredService<EmptyPlayerEquipmentReader>());
    builder.Services.AddSingleton<IPlayerEquipmentSaleStore>(
        services => services.GetRequiredService<EmptyPlayerEquipmentReader>());
    builder.Services.AddSingleton<IPlayerEquipmentEnhancementStore>(
        services => services.GetRequiredService<EmptyPlayerEquipmentReader>());
    builder.Services.AddSingleton<IPlayerEquipmentExtensionStore>(
        services => services.GetRequiredService<EmptyPlayerEquipmentReader>());
    builder.Services.AddSingleton<IPlayerEquipmentWarehouseStore>(
        services => services.GetRequiredService<EmptyPlayerEquipmentReader>());
    builder.Services.AddSingleton<InMemoryBattleSettlementStore>();
    builder.Services.AddSingleton<IPlayerGrowthEquipmentReader>(
        services => services.GetRequiredService<InMemoryBattleSettlementStore>());
    builder.Services.AddSingleton<IBattleSettlementStore>(
        services => services.GetRequiredService<InMemoryBattleSettlementStore>());
    builder.Services.AddSingleton<IOrdinaryBattleSkipStore>(
        services => services.GetRequiredService<InMemoryBattleSettlementStore>());
    builder.Services.AddSingleton<IPlayerStaminaRecoveryStore>(
        services => services.GetRequiredService<InMemoryBattleSettlementStore>());
    builder.Services.AddSingleton<IMissionRewardClaimStore>(services =>
        new InMemoryMissionRewardClaimStore(
            services.GetRequiredService<InMemoryBattleSettlementStore>()));
    builder.Services.AddSingleton<IStageProgressReader>(
        services => services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IStageMissionProgressReader>(
        services => services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IPlayerStaminaReader>(
        services => services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IPlayerAssetReader>(
        services => services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IPlayerAssetTransactionStore>(
        services => services.GetRequiredService<InMemoryBattleSettlementStore>());
    builder.Services.AddSingleton<InMemoryTrainingStore>();
    builder.Services.AddSingleton<ITrainingStore>(
        services => services.GetRequiredService<InMemoryTrainingStore>());
    builder.Services.AddSingleton<ITrainingReadStore>(
        services => services.GetRequiredService<InMemoryTrainingStore>());
    builder.Services.AddSingleton<ITutorialGachaCompletionStore, InMemoryTutorialGachaCompletionStore>();
    builder.Services.AddSingleton<IPlayerEventProgressReader>(
        services => services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IPlayerUnitSkillReader>(
        services => (IPlayerUnitSkillReader)services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IUnitSkillLevelUpStore>(
        services => (IUnitSkillLevelUpStore)services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IUnitExpItemUseStore>(
        services => (IUnitExpItemUseStore)services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IUnitRankUpStore>(
        services => (IUnitRankUpStore)services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IUnitPromotionStore>(
        services => (IUnitPromotionStore)services.GetRequiredService<IBattleSettlementStore>());
    builder.Services.AddSingleton<IStoryExhibitionBattleStore, InMemoryStoryExhibitionBattleStore>();
    builder.Services.AddSingleton<IEventReleaseStore, InMemoryEventReleaseStore>();
    builder.Services.AddSingleton<IContentReleaseStore, InMemoryContentReleaseStore>();
    builder.Services.AddSingleton<IOutboxJobStore, InMemoryOutboxJobStore>();
    builder.Services.AddSingleton<INormalGachaRecoveryGateStore, InMemoryNormalGachaRecoveryGateStore>();
    builder.Services.AddSingleton<INormalGachaAlphaStore, DisabledNormalGachaAlphaStore>();
    builder.Services.AddSingleton<IEventShopStore>(services =>
        new InMemoryEventShopStore(
            services.GetRequiredService<InMemoryBattleSettlementStore>(),
            services.GetRequiredService<IEventReleaseStore>()));
    builder.Services.AddSingleton<IExpeditionStore>(
        services => new InMemoryExpeditionStore(
            services.GetRequiredService<InMemoryBattleSettlementStore>()));
    builder.Services.AddSingleton<IPresentboxStore>(services =>
        new InMemoryPresentboxStore(
            services.GetRequiredService<IPlayerAssetTransactionStore>(),
            services.GetRequiredService<InMemoryAuditStore>(),
            services.GetRequiredService<InMemoryPlayerStore>(),
            services.GetRequiredService<AlphaPlayableUnitCatalog>()));
}

builder.Services.AddSingleton<OutboxJobDispatcher>();
builder.Services.AddSingleton<PresentboxLossInformation>();
builder.Services.AddHostedService<OutboxJobWorker>();
builder.Services.AddHostedService<ContentReleaseScheduleWorker>();
if (string.Equals(storageProvider, "Postgres", StringComparison.OrdinalIgnoreCase))
    builder.Services.AddHostedService<TotalWarJackpotWorker>();
if (string.Equals(storageProvider, "Postgres", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddHostedService<PresentboxExpiryWorker>();
    builder.Services.AddHostedService<RescueRequestExpiry>();
}

if (string.Equals(storageProvider, "Postgres", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IStoryStore, PostgresStoryStore>();
}
else
{
    builder.Services.AddSingleton<IStoryStore>(services =>
    {
        var storyOptions = services.GetRequiredService<IOptions<StoryOptions>>().Value;
        var eventOptions = services.GetRequiredService<IOptions<EventOptions>>().Value;
        var eventStoryArchive = services.GetRequiredService<RecoveredEventStoryArchive>();
        return new InMemoryStoryStore(
            StoryPublicationPolicy.GetPublishedEpisodeIds(
                storyOptions,
                eventOptions,
                eventStoryArchive),
            eventStoryArchive,
            services.GetRequiredService<IPlayerAssetTransactionStore>());
    });
}

var app = builder.Build();
// Validation reads only local content and the supplied plan, before any database
// migrations, bootstrap or compatibility-clock initialization can run.
app.UseForwardedHeaders();
app.UseMiddleware<EncryptedApiMiddleware>();
app.UseRouting();
app.UseRateLimiter();
app.Use(
    async (context, next) =>
    {
        await next();
        if (context.Response.StatusCode >= StatusCodes.Status400BadRequest &&
            (context.Request.Path.StartsWithSegments("/api") ||
             context.Request.Path.StartsWithSegments("/api0000")))
        {
            app.Logger.LogWarning(
                "Lost Flag API response {StatusCode} for {Method} {Path} endpoint {Endpoint}",
                context.Response.StatusCode,
                context.Request.Method,
                context.Request.Path.Value,
                context.GetEndpoint()?.DisplayName ?? "<unmapped>");
        }
    });

app.Services.GetRequiredService<IStartupValidator>().Validate();
if (serverProtection.RequireEncryptedApiTransport) app.Services.GetRequiredService<EncryptedApiTransport>();

var resourceCatalog = app.Services.GetRequiredService<ResourceCatalog>();
resourceCatalog.Initialize();
// Validate prepared letters before accepting requests; never fail the first holiday login.
app.Services.GetRequiredService<HolidayLetterCatalog>();
var resourceOptions = app.Services.GetRequiredService<IOptions<ResourceCatalogOptions>>().Value;
NormalShopCatalog.ValidateDefinition();

// Force the recovered Master snapshots to load now. Each constructor validates
// its own tables, so a dll-only deploy that left a Content file behind fails
// here at startup instead of five hundred-ing the first player who opens the
// kaleidoscope.
app.Services.GetRequiredService<RecoveredSynonymCatalog>();
app.Services.GetRequiredService<RecoveredTreasureCatalog>();
app.Services.GetRequiredService<RecoveredArtifactCatalog>();
app.Services.GetRequiredService<RecoveredRaidCatalog>();
app.Services.GetRequiredService<RecoveredTotalWarCatalog>();

// Same reasoning for the 木札 shelf: the ledger is embedded but the master it
// prices against is a copied Content file, so a deploy that pairs a new dll with
// an old master is caught here rather than on the first shop open.
app.Services.GetRequiredService<KoikoiShopCatalog>();

// The item sale ledger validates its own shape and row count on load, so a
// truncated or mis-shipped embed fails at startup rather than on the first sale.
app.Services.GetRequiredService<ItemSaleCatalog>();

if (resourceCatalog.SnapshotLoaded &&
    app.Configuration["Events:NativeCombatLedgerFileName"] ==
        EventNativeCombatDependencyLedgerCatalog.TenStageFileName)
{
    var sourceLedger = EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
        app.Environment.ContentRootPath,
        app.Services.GetRequiredService<RecoveredEventCatalog>());
    var eventBatchEvidence = Event1StageSixToTenEvidenceCatalog.LoadFromContentRoot(
        app.Environment.ContentRootPath,
        sourceLedger);
    eventBatchEvidence.ValidateNativeCombatResourceCatalog(resourceCatalog);
    eventBatchEvidence.ValidateOptionalSilentDirectionOverlayResources(resourceCatalog);
}

if (string.Equals(storageProvider, "Postgres", StringComparison.OrdinalIgnoreCase))
{
    app.Logger.LogInformation("Startup stage PostgreSQL schema migrations begin");
    await app.Services.GetRequiredService<PostgresSchemaMigrator>()
        .MigrateAsync(app.Lifetime.ApplicationStopping);
    app.Logger.LogInformation("Startup stage PostgreSQL schema migrations complete");
}

if (string.Equals(storageProvider, "Postgres", StringComparison.OrdinalIgnoreCase))
{
    app.Logger.LogInformation("Startup stage compatibility clock initialization begin");
    var compatibilityClockAnchor =
        app.Services.GetRequiredService<ICompatibilityClockAnchorStore>();
    await compatibilityClockAnchor.InitializeAsync(app.Lifetime.ApplicationStopping);
    var configuredClockOrigin = app.Services
        .GetRequiredService<IOptions<LostFlagOptions>>()
        .Value
        .CompatibilityClockOriginUtc;
    var clockFallback = configuredClockOrigin ??
        app.Services.GetRequiredService<TimeProvider>().GetUtcNow();
    var initializedClockOrigin = await compatibilityClockAnchor.GetOrCreateAsync(
        clockFallback,
        app.Lifetime.ApplicationStopping);
    app.Logger.LogInformation(
        "Startup stage compatibility clock initialization complete: provider={Provider}, origin={OriginUtc}",
        compatibilityClockAnchor.ProviderName,
        initializedClockOrigin);
}

app.Logger.LogInformation("Startup stage player initialization begin");
await app.Services.GetRequiredService<IPlayerStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage player initialization complete");
app.Logger.LogInformation("Startup stage tutorial completion initialization begin");
await app.Services.GetRequiredService<ITutorialGachaCompletionStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage tutorial completion initialization complete");
if (string.Equals(storageProvider, "Postgres", StringComparison.OrdinalIgnoreCase))
{
    app.Logger.LogInformation("Startup stage player asset initialization begin");
    await app.Services.GetRequiredService<PostgresPlayerAssetStore>()
        .InitializeAsync(app.Lifetime.ApplicationStopping);
    app.Logger.LogInformation("Startup stage player asset initialization complete");
    app.Logger.LogInformation("Startup stage player equipment initialization begin");
    await app.Services.GetRequiredService<PostgresPlayerEquipmentStore>()
        .InitializeAsync(app.Lifetime.ApplicationStopping);
    app.Logger.LogInformation("Startup stage player equipment initialization complete");
    app.Logger.LogInformation("Startup stage player equipment warehouse initialization begin");
    await app.Services.GetRequiredService<PostgresPlayerEquipmentWarehouseStore>()
        .InitializeAsync(app.Lifetime.ApplicationStopping);
    app.Logger.LogInformation("Startup stage player equipment warehouse initialization complete");
    // Reject a malformed embedded character-mission catalog before serving requests.
    app.Services.GetRequiredService<CharacterMissionCatalog>();
    app.Services.GetRequiredService<SpecializedGameplayMissionCatalog>();
}

app.Logger.LogInformation("Startup stage present-box initialization begin");
await app.Services.GetRequiredService<IPresentboxStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage present-box initialization complete");

app.Logger.LogInformation("Startup stage story initialization begin");
await app.Services.GetRequiredService<IStoryStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage story initialization complete");
app.Logger.LogInformation("Startup stage battle initialization begin");
await app.Services.GetRequiredService<IBattleSettlementStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage battle initialization complete");
app.Logger.LogInformation("Startup stage mission reward claim initialization begin");
await app.Services.GetRequiredService<IMissionRewardClaimStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage mission reward claim initialization complete");
app.Logger.LogInformation("Startup stage story exhibition battle initialization begin");
await app.Services.GetRequiredService<IStoryExhibitionBattleStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage story exhibition battle initialization complete");
app.Logger.LogInformation("Startup stage event shop initialization begin");
await app.Services.GetRequiredService<IEventShopStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage event shop initialization complete");

app.Logger.LogInformation("Startup stage event release initialization begin");
await app.Services.GetRequiredService<IEventReleaseStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage event release initialization complete");

app.Logger.LogInformation("Startup stage normal gacha recovery gate initialization begin");
await app.Services.GetRequiredService<INormalGachaRecoveryGateStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage normal gacha recovery gate initialization complete");

app.Logger.LogInformation("Startup stage Normal Alpha gacha initialization begin");
var normalGachaAlphaStore = app.Services.GetRequiredService<INormalGachaAlphaStore>();
await normalGachaAlphaStore.InitializeAsync(app.Lifetime.ApplicationStopping);
var normalGachaOptions = app.Services.GetRequiredService<IOptions<GachaOptions>>().Value;
var normalGachaRevisions = app.Services.GetRequiredService<NormalGachaPoolRevisionCatalog>();
if (normalGachaOptions.IsAlphaPublicationEnabled &&
    !normalGachaRevisions.TryGet(normalGachaOptions.PublishedAlphaRevision, out _))
{
    throw new InvalidOperationException(
        $"Published normal-gacha revision '{normalGachaOptions.PublishedAlphaRevision}' is not in the immutable Master catalog.");
}
if (normalGachaOptions.IsAlphaPublicationEnabled &&
    !string.Equals(normalGachaAlphaStore.ProviderName, "Postgres", StringComparison.Ordinal))
{
    throw new InvalidOperationException(
        "Published Normal Alpha gacha requires the PostgreSQL settlement store.");
}
app.Logger.LogInformation(
    "Startup stage Normal Alpha gacha initialization complete: provider={Provider}, published={Published}",
    normalGachaAlphaStore.ProviderName,
    normalGachaOptions.IsAlphaPublicationEnabled);

app.Logger.LogInformation("Startup stage expedition initialization begin");
await app.Services.GetRequiredService<IExpeditionStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage expedition initialization complete");

app.Logger.LogInformation("Startup stage content release initialization begin");
await app.Services.GetRequiredService<IContentReleaseStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage content release initialization complete");

app.Logger.LogInformation("Startup stage training initialization begin");
await app.Services.GetRequiredService<ITrainingStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage training initialization complete");

app.Logger.LogInformation("Startup stage transactional outbox initialization begin");
await app.Services.GetRequiredService<IOutboxJobStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage transactional outbox initialization complete");

app.Logger.LogInformation("Startup stage release registry initialization begin");
await app.Services.GetRequiredService<ReleaseVersionRegistry>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage release registry initialization complete");

app.Logger.LogInformation("Startup stage translation catalog begin");
var translationCatalog = app.Services.GetRequiredService<TranslationCatalog>();
app.Logger.LogInformation(
    "Startup stage translation catalog complete: enabled={Enabled}, loaded={Loaded}, entries={Entries}",
    translationCatalog.Enabled,
    translationCatalog.Loaded,
    translationCatalog.StoredEntryCount);

app.Logger.LogInformation("Startup stage Alpha playable-unit catalog begin");
var playableUnitCatalog = app.Services.GetRequiredService<AlphaPlayableUnitCatalog>();
_ = app.Services.GetRequiredService<CharacterShopCatalog>();
app.Logger.LogInformation(
    "Startup stage Alpha playable-unit catalog complete: units={Units}, persons={Persons}, localEligibility={LocalEligibility}",
    playableUnitCatalog.Units.Count,
    playableUnitCatalog.Persons.Count,
    playableUnitCatalog.Counts.LocalAlphaEligibility);

app.Logger.LogInformation("Startup stage mainline ledger begin");
var mainlineStageLedger = app.Services.GetRequiredService<MainlineStageLedgerCatalog>();
app.Logger.LogInformation(
    "Startup stage mainline ledger complete: candidates={Candidates}, complete={Complete}, blocked={Blocked}",
    mainlineStageLedger.Counts.CandidateStages,
    mainlineStageLedger.Counts.CompleteStages,
    mainlineStageLedger.Counts.BlockedStages);

app.Logger.LogInformation("Startup stage native-combat dependency ledger begin");
var nativeCombatDependencyLedger =
    app.Services.GetRequiredService<NativeCombatDependencyLedgerCatalog>();
nativeCombatDependencyLedger.ValidatePublishedStages(MainlineReleaseCatalog.PublishedStageIds);
app.Logger.LogInformation(
    "Startup stage native-combat dependency ledger complete: stages={Stages}, skills={Skills}, effects={Effects}",
    nativeCombatDependencyLedger.Counts.CompleteStages,
    nativeCombatDependencyLedger.Counts.Skills,
    nativeCombatDependencyLedger.Counts.SkillEffects);

app.Logger.LogInformation("Startup stage resource catalog begin");
if (resourceOptions.RequireNativeCombatClosure)
{
    nativeCombatDependencyLedger.ValidateResourceCatalog(resourceCatalog);
}
app.Logger.LogInformation("Startup stage resource catalog complete");

app.Logger.LogInformation("Startup stage recovered event catalog begin");
var recoveredEventCatalog = app.Services.GetRequiredService<RecoveredEventCatalog>();
var eventNativeCombatDependencies = app.Services
    .GetRequiredService<EventNativeCombatDependencyLedgerCatalog>();
var configuredEventOptions = app.Services.GetRequiredService<IOptions<EventOptions>>().Value;
foreach (var definition in configuredEventOptions.Definitions)
{
    if (!recoveredEventCatalog.MatchesGroupMapping(
            definition.EventGroupId,
            definition.EventTopGroupId))
    {
        throw new InvalidOperationException(
            $"Configured event mapping ({definition.EventGroupId}, {definition.EventTopGroupId}) " +
            "does not exist in the recovered 7.4.0 event catalog.");
    }

    if (!recoveredEventCatalog.TryGetGroup(definition.EventGroupId, out var group) ||
        group is null ||
        definition.PublishedExhibitionStageIds.Any(exhibitionStageId =>
            !group.ExhibitionStages.Any(stage => stage.ExhibitionStageId == exhibitionStageId)))
    {
        throw new InvalidOperationException(
            $"Configured event ({definition.EventGroupId}) publishes an exhibition stage " +
            "that does not exist in its recovered event group.");
    }

    if (definition.PublishedStageIds.Count > 0 &&
        app.Services.GetService<LaunchEventStageCatalog>()?.IsPublishedStageSetClosed(
            definition.EventGroupId, definition.PublishedStageIds) != true)
    {
        eventNativeCombatDependencies.ValidatePublishedStages(
            definition.EventGroupId,
            definition.PublishedStageIds);
    }
}
app.Logger.LogInformation("Startup stage recovered event catalog complete");

app.Logger.LogInformation("Startup stage event release initialization begin");
await app.Services.GetRequiredService<IEventReleaseStore>()
    .InitializeAsync(app.Lifetime.ApplicationStopping);
app.Logger.LogInformation("Startup stage event release initialization complete");

app.MapGet(
    "/health",
    async (
        IPlayerStore store,
        ResourceCatalog resources,
        IOptions<LostFlagOptions> options,
        IOptions<StoryOptions> storyOptions,
        IOptions<QuestOptions> questOptions,
        IOptions<EventOptions> eventOptions,
        IOptions<MercenaryOptions> mercenaryOptions,
        IOptions<RuntimeOptions> runtimeOptions,
        RecoveredEventCatalog recoveredEvents,
        EventReleaseProjectionService eventReleaseProjection,
        ReleaseManifestService releaseManifest,
        ReleaseVersionRegistry releaseRegistry,
        TranslationCatalog translations,
        IOptions<PublicBetaOptions> publicBetaOptions,
        RecoveredEventStoryArchive eventStoryArchive,
        IHostEnvironment environment,
        CancellationToken cancellationToken) =>
    {
        var scheduleTime = eventOptions.Value.ResolveScheduleTime(
            options.Value.CompatibilityServerTime);
        var activeEvent = await eventReleaseProjection.GetActiveAsync(cancellationToken);
        var upcomingEvents = eventOptions.Value.GetUpcomingEvents(scheduleTime);
        var configuredPublishedEpisodeIds = StoryPublicationPolicy
            .GetPublishedEpisodeIds(storyOptions.Value, eventOptions.Value, eventStoryArchive);
        var archiveChapterIds = storyOptions.Value
            .GetPublishedEventArchiveChapterIds(eventStoryArchive);
        var archiveEpisodeIds = storyOptions.Value
            .GetPublishedEventArchiveEpisodeIds(eventStoryArchive);
        var publishedEpisodeIds = storyOptions.Value.GetPublishedEpisodeIds()
            .Concat(archiveEpisodeIds)
            .Concat(activeEvent?.PublishedEpisodeIds ?? [])
            .Distinct()
            .Order()
            .ToArray();
        var eventDefinitions = eventOptions.Value.Definitions
            .OrderBy(definition => definition.StartsAt)
            .ThenBy(definition => definition.EventTopGroupId)
            .Select(definition => new
            {
                top_group_id = definition.EventTopGroupId,
                event_group_id = definition.EventGroupId,
                key = definition.Key,
                template = definition.Template,
                starts_at = definition.StartsAt,
                ends_at = definition.EndsAt,
                enabled = definition.Enabled,
                published_stage_ids = definition.PublishedStageIds
                    .Order()
                    .ToArray(),
                published_exhibition_stage_ids = definition.PublishedExhibitionStageIds
                    .Order()
                    .ToArray(),
                published_episode_ids = definition.PublishedEpisodeIds
                    .Order()
                    .ToArray(),
                status = !definition.Enabled
                    ? "disabled"
                    : scheduleTime < definition.StartsAt
                        ? "upcoming"
                        : scheduleTime < definition.EndsAt
                            ? "active"
                            : "ended"
            })
            .ToArray();

        return Results.Ok(new
        {
            status = "ok",
            service = "lost-flag-compat",
            runtime_tier = runtimeOptions.Value.Tier.ToString(),
            runtime_environment = environment.EnvironmentName,
            release = new
            {
                release_id = releaseManifest.Current?.ReleaseId,
                product_version = releaseManifest.Current?.ProductVersion,
                server_contract = releaseManifest.Current?.ServerContract,
                client_version = releaseManifest.Current?.ClientVersion,
                client_revision = releaseManifest.Current?.EffectiveClientRevision,
                master_revision = releaseManifest.Current?.MasterRevision,
                resource_version = releaseManifest.Current?.ResourceVersion,
                resource_revision = releaseManifest.Current?.ResourceRevision,
                translation_revision = releaseManifest.Current?.EffectiveTranslationRevision,
                resource_override_package_count =
                    releaseManifest.Current?.ResourceOverridePackageCount,
                manifest_loaded = releaseManifest.Current is not null,
                manifest_error = releaseManifest.LoadError,
                registry_provider = releaseRegistry.ProviderName,
                registry_initialized = releaseRegistry.Initialized,
                public_beta_enabled = publicBetaOptions.Value.Enabled,
                public_beta_ready = releaseManifest.IsReady(
                    publicBetaOptions.Value,
                    resources,
                    releaseRegistry) && translations.IsReady
            },
            storage = store.ProviderName,
            app_version = options.Value.AppVersion,
            compatibility_player_rank = options.Value.CompatibilityPlayerRank,
            resources = new
            {
                snapshot_loaded = resources.SnapshotLoaded,
                available_packages = resources.AvailablePackageCount,
                missing_packages = resources.MissingFilePackageCount,
                skipped_optional_packages = resources.SkippedOptionalPackageCount,
                override_snapshot_loaded = resources.OverrideSnapshotLoaded,
                override_packages = resources.OverridePackageCount,
                skipped_optional_override_packages =
                    resources.SkippedOptionalOverridePackageCount,
                archive_sha256 = resources.ArchiveSha256,
                content_hashes_verified = resources.ContentHashesVerified,
                voice_release_id = resources.ActiveVoiceReleaseId,
                voice_release_enabled = resources.VoiceReleaseEnabled,
                voice_release_packages = resources.VoiceReleasePackageCount,
                gacha_ui_packages = resources.GachaUiPackageCount
            },
            localization = new
            {
                enabled = translations.Enabled,
                loaded = translations.Loaded,
                locale = translations.Locale,
                revision = translations.Revision,
                load_error = translations.LoadError,
                stored_entries = translations.StoredEntryCount,
                client_applied_entries = translations.ClientAppliedEntryCount,
                by_source_type = translations.SourceTypeCounts,
                application_state = translations.ApplicationState,
                target_expansion_state = translations.TargetExpansionState,
                known_token_warning_count = translations.KnownTokenWarningCount,
                encoded_control_marker_entries = translations.EncodedControlMarkerEntries
            },
            story = new
            {
                publication_enabled = publishedEpisodeIds.Length > 0,
                configured_published_episode_ids = configuredPublishedEpisodeIds
                    .Order()
                    .ToArray(),
                published_episode_ids = publishedEpisodeIds,
                active_published_episode_ids = publishedEpisodeIds,
                event_archive = new
                {
                    enabled = storyOptions.Value.EnableEventStoryArchive,
                    direct_view_enabled = storyOptions.Value.EnableDirectEventStoryArchiveViewing,
                    all_view_enabled = storyOptions.Value.EnableAllEventStoryArchiveViewing,
                    projection_enabled = archiveEpisodeIds.Count > 0,
                    published_chapter_count = archiveChapterIds.Count,
                    published_episode_count = archiveEpisodeIds.Count,
                    published_chapter_ids = archiveChapterIds.Order().ToArray(),
                    published_episode_ids = archiveEpisodeIds.Order().ToArray()
                }
            },
            quest = new
            {
                publication_enabled = questOptions.Value.EnablePublishedStages,
                battle_start_bridge_enabled = questOptions.Value.EnableBattleStartBridge,
                battle_finish_bridge_enabled = questOptions.Value.EnableBattleFinishBridge,
                second_normal_practice_enabled = questOptions.Value.EnableSecondNormalPractice,
                second_normal_settlement_enabled = questOptions.Value.EnableSecondNormalSettlement,
                battle_settlement_enabled = questOptions.Value.EnableBattleSettlement,
                battle_skip_enabled = questOptions.Value.EnableBattleSkip,
                same_session_battle_repeat_enabled =
                questOptions.Value.EnableSameSessionBattleRepeat,
                starter_skill_compatibility_projection_enabled =
                questOptions.Value.EnableStarterSkillCompatibilityProjection,
                decrypted_request_capture_enabled =
                questOptions.Value.EnableDecryptedRequestCapture,
                published_stage_ids = questOptions.Value
                .GetPublishedStageIds()
                .Order()
                .ToArray(),
                capture_stage_ids = questOptions.Value
                .GetCaptureStageIds()
                .Order()
                .ToArray(),
                practice_stage_ids = questOptions.Value
                .GetPracticeStageIds()
                .Order()
                .ToArray()
            },
            events = new
            {
                publication_enabled = eventOptions.Value.EnablePublishedEvents,
                read_only_top_enabled = eventOptions.Value.EnableReadOnlyEventTop,
                stage_battles_enabled = eventOptions.Value.EnableEventStageBattles,
                schedule_time = scheduleTime,
                configured_count = eventDefinitions.Length,
                recovered_group_count = recoveredEvents.Groups.Count,
                recovered_episode_count = recoveredEvents.TotalEpisodeCount,
                recovered_stage_count = recoveredEvents.TotalStageCount,
                recovered_exhibition_stage_count = recoveredEvents.TotalExhibitionStageCount,
                recovered_expedition_group_count = recoveredEvents.TotalExpeditionGroupCount,
                definitions = eventDefinitions,
                active_event_group_id = activeEvent?.EventGroupId,
                scheduled_active_event_group_id = eventOptions.Value
                .GetScheduledActiveEvent(scheduleTime)
                ?.EventGroupId,
                upcoming_event_group_ids = upcomingEvents
                .Select(definition => definition.EventGroupId)
                .ToArray(),
                scheduled_upcoming_event_group_ids = eventOptions.Value
                .GetScheduledUpcomingEvents(scheduleTime)
                .Select(definition => definition.EventGroupId)
                .ToArray()
            },
            mercenary = new
            {
                fixed_npc_enabled = mercenaryOptions.Value.EnableFixedNpc,
                fixed_npc_user_id = mercenaryOptions.Value.EnableFixedNpc
                ? mercenaryOptions.Value.FixedNpcUserId
                : (int?)null,
                fixed_npc_unit_id = mercenaryOptions.Value.EnableFixedNpc
                ? mercenaryOptions.Value.FixedNpcUnitId
                : (int?)null
            },
            profile = new
            {
                decrypted_request_capture_enabled = app.Services
                .GetRequiredService<IOptions<ProfileOptions>>()
                .Value
                .EnableDecryptedRequestCapture,
                continue_after_profile_setting_capture_enabled = app.Services
                .GetRequiredService<IOptions<ProfileOptions>>()
                .Value
                .ContinueAfterProfileSettingCapture,
                comment_persistence_enabled = app.Services
                .GetRequiredService<IOptions<ProfileOptions>>()
                .Value
                .EnableCommentPersistence,
                profile_setting_persistence_enabled = app.Services
                .GetRequiredService<IOptions<ProfileOptions>>()
                .Value
                .EnableProfileSettingPersistence,
                all_profile_avatar_viewing_enabled = app.Services
                .GetRequiredService<IOptions<ProfileOptions>>()
                .Value
                .EnableAllProfileAvatarViewing,
                max_comment_text_elements = app.Services
                .GetRequiredService<IOptions<ProfileOptions>>()
                .Value
                .MaxCommentTextElements,
                max_profile_speaker_text_elements = app.Services
                .GetRequiredService<IOptions<ProfileOptions>>()
                .Value
                .MaxProfileSpeakerTextElements,
                max_profile_comment_text_elements = app.Services
                .GetRequiredService<IOptions<ProfileOptions>>()
                .Value
                .MaxProfileCommentTextElements,
                max_capture_artifacts = app.Services
                .GetRequiredService<IOptions<ProfileOptions>>()
                .Value
                .MaxCaptureArtifacts
            },
            unit = new
            {
                decrypted_request_capture_enabled = app.Services
                .GetRequiredService<IOptions<UnitOptions>>()
                .Value
                .EnableDecryptedRequestCapture,
                skill_level_up_enabled = app.Services
                .GetRequiredService<IOptions<UnitOptions>>()
                .Value
                .EnableSkillLevelUp,
                exp_item_use_enabled = app.Services
                .GetRequiredService<IOptions<UnitOptions>>()
                .Value
                .EnableExpItemUse,
                rank_up_enabled = app.Services
                .GetRequiredService<IOptions<UnitOptions>>()
                .Value
                .EnableRankUp,
                rank_up_capture_enabled = app.Services
                .GetRequiredService<IOptions<UnitOptions>>()
                .Value
                .EnableRankUpCapture,
                rank_up_capture_ui_projection_enabled = app.Services
                .GetRequiredService<IOptions<UnitOptions>>()
                .Value
                .EnableRankUpCaptureUiProjection,
                promotion_capture_enabled = app.Services
                .GetRequiredService<IOptions<UnitOptions>>()
                .Value
                .EnablePromotionCapture,
                promotion_enabled = app.Services
                .GetRequiredService<IOptions<UnitOptions>>()
                .Value
                .EnablePromotion
            }
        });
    });

app.MapGet(
    "/readiness",
    (
        ResourceCatalog resources,
        ReleaseManifestService releaseManifest,
        ReleaseVersionRegistry releaseRegistry,
        TranslationCatalog translations,
        IOptions<PublicBetaOptions> publicBetaOptions) =>
    {
        var ready = releaseManifest.IsReady(
                        publicBetaOptions.Value,
                        resources,
                        releaseRegistry) &&
                    translations.IsReady;
        return Results.Json(
            new
            {
                status = ready ? "ready" : "not_ready",
                release_id = releaseManifest.Current?.ReleaseId,
                product_version = releaseManifest.Current?.ProductVersion,
                client_version = releaseManifest.Current?.ClientVersion,
                client_revision = releaseManifest.Current?.EffectiveClientRevision,
                master_revision = releaseManifest.Current?.MasterRevision,
                resource_version = releaseManifest.Current?.ResourceVersion,
                resource_revision = releaseManifest.Current?.ResourceRevision,
                translation_revision = releaseManifest.Current?.EffectiveTranslationRevision,
                expected_resource_override_packages =
                    releaseManifest.Current?.ResourceOverridePackageCount,
                manifest_loaded = releaseManifest.Current is not null,
                manifest_error = releaseManifest.LoadError,
                public_beta_enabled = publicBetaOptions.Value.Enabled,
                release_registry_provider = releaseRegistry.ProviderName,
                release_registry_initialized = releaseRegistry.Initialized,
                resources_snapshot_loaded = resources.SnapshotLoaded,
                resources_available_packages = resources.AvailablePackageCount,
                resources_skipped_optional_packages = resources.SkippedOptionalPackageCount,
                resources_override_snapshot_loaded = resources.OverrideSnapshotLoaded,
                resources_override_packages = resources.OverridePackageCount,
                resources_skipped_optional_override_packages =
                    resources.SkippedOptionalOverridePackageCount,
                localization_enabled = translations.Enabled,
                localization_loaded = translations.Loaded,
                localization_revision = translations.Revision,
                localization_error = translations.LoadError,
                localization_stored_entries = translations.StoredEntryCount,
                localization_client_applied_entries = translations.ClientAppliedEntryCount
            },
            statusCode: ready ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
    });

app.MapLostFlagStartupEndpoints("/api");
// The public proxy exposes only process readiness; detailed /health remains local.
app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }));
app.MapLostFlagStartupEndpoints("/api0000");
app.MapLostFlagGachaEndpoints("/api");
app.MapLostFlagGachaEndpoints("/api0000");
app.MapLostFlagEventEndpoints("/api");
app.MapLostFlagEventEndpoints("/api0000");
app.MapLostFlagArtifactEndpoints("/api");
app.MapLostFlagArtifactEndpoints("/api0000");
app.MapLostFlagConquestEndpoints("/api");
app.MapLostFlagConquestEndpoints("/api0000");
app.MapLostFlagInformationEndpoints("/api");
app.MapLostFlagInformationEndpoints("/api0000");
app.MapLostFlagExpeditionEndpoints("/api");
app.MapLostFlagExpeditionEndpoints("/api0000");
app.MapLostFlagMercenaryEndpoints("/api");
app.MapLostFlagMercenaryEndpoints("/api0000");
app.MapLostFlagFriendEndpoints("/api");
app.MapLostFlagFriendEndpoints("/api0000");
app.MapLostFlagMissionEndpoints("/api");
app.MapLostFlagMissionEndpoints("/api0000");
app.MapLostFlagPresentboxEndpoints("/api");
app.MapLostFlagPresentboxEndpoints("/api0000");
app.MapLostFlagWarehouseEndpoints("/api");
app.MapLostFlagWarehouseEndpoints("/api0000");
app.MapLostFlagProfileEndpoints("/api");
app.MapLostFlagProfileEndpoints("/api0000");
app.MapLostFlagPurchaseEndpoints("/api");
app.MapLostFlagPurchaseEndpoints("/api0000");
app.MapLostFlagShopEndpoints("/api");
app.MapLostFlagShopEndpoints("/api0000");
app.MapLostFlagMiniGameEndpoints("/api");
app.MapLostFlagMiniGameEndpoints("/api0000");
app.MapLostFlagRescueEndpoints("/api");
app.MapLostFlagRescueEndpoints("/api0000");
app.MapLostFlagStoryProtocolEndpoints("/api");
app.MapLostFlagStoryProtocolEndpoints("/api0000");
app.MapLostFlagQuestEndpoints("/api");
app.MapLostFlagQuestEndpoints("/api0000");
app.MapLostFlagRuinEndpoints("/api");
app.MapLostFlagRuinEndpoints("/api0000");
app.MapLostFlagSpecializedGameplayEndpoints("/api");
app.MapLostFlagSpecializedGameplayEndpoints("/api0000");
app.MapLostFlagSynonymEndpoints("/api");
app.MapLostFlagSynonymEndpoints("/api0000");
app.MapAuthenticatedClientDiagnostics("/api");
app.MapAuthenticatedClientDiagnostics("/api0000");
app.MapLostFlagTreasureEndpoints("/api");
app.MapLostFlagTreasureEndpoints("/api0000");
app.MapLostFlagUnitEndpoints("/api");
app.MapLostFlagUnitEndpoints("/api0000");
app.MapLostFlagStaminaRecoveryEndpoints("/api");
app.MapLostFlagStaminaRecoveryEndpoints("/api0000");
app.MapLostFlagEquipmentEndpoints("/api");
app.MapLostFlagEquipmentEndpoints("/api0000");
app.MapLostFlagItemEndpoints("/api");
app.MapLostFlagItemEndpoints("/api0000");
app.MapLostFlagRuinInventoryMutationEndpoints("/api");
app.MapLostFlagRuinInventoryMutationEndpoints("/api0000");
app.MapLostFlagCompatibilityBoundaryEndpoints("/api");
app.MapLostFlagCompatibilityBoundaryEndpoints("/api0000");
app.MapLostFlagDeckEndpoints("/api");
app.MapLostFlagDeckEndpoints("/api0000");
app.MapLostFlagHomeSettingEndpoints("/api");
app.MapLostFlagHomeSettingEndpoints("/api0000");
app.MapLostFlagResourceEndpoints();
app.MapClientErrorReports();
app.Run();

public partial class Program;
