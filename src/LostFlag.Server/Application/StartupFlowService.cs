using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Protocol;
using LostFlag.Server.Resources;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

public sealed class StartupFlowService(
    IPlayerStore playerStore,
    StoryUnlockService storyUnlocks,
    ResourcePackageService resourcePackages,
    IOptions<LostFlagOptions> options,
    IOptions<StoryOptions> storyOptions,
    IOptions<QuestOptions> questOptions,
    IOptions<UnitOptions> unitOptions,
    IOptions<ProfileOptions> profileOptions,
    IOptions<ExpeditionOptions> expeditionOptions,
    IStageMissionProgressReader stageMissionProgressReader,
    IPlayerStaminaReader staminaReader,
    IPlayerAssetReader assetReader,
    IPlayerEquipmentReader equipmentReader,
    EquipmentProtocolProjection equipmentProjection,
    IPlayerGrowthEquipmentReader growthEquipmentReader,
    IPlayerEventProgressReader eventProgressReader,
    IPlayerUnitSkillReader unitSkillReader,
    ITrainingReadStore trainingStore,
    RecoveredEventStoryArchive eventStoryArchive,
    AlphaPlayableUnitCatalog alphaPlayableUnitCatalog,
    UnitVoicePublicationCatalog unitVoicePublicationCatalog,
    ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
    TimeProvider timeProvider,
    ILogger<StartupFlowService> logger,
    IServiceProvider? services = null,
    CompatibilityClock? compatibilityClock = null,
    IOptions<GameplayPublicationOptions>? gameplayPublication = null,
    IOptions<ServerProtectionOptions>? protectionOptions = null,
    IHttpContextAccessor? httpContextAccessor = null)
{
    private readonly TubeJadePolicy tubeJade = new(services?.GetService<IConfiguration>()
        ?.GetSection("TubeJade").Get<TubeJadeOptions>() ?? new());
    private static readonly IReadOnlySet<string> UserNameRequestKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "user_id",
            "uuid",
            "update_name",
            "is_save"
        };

    public Task<FlowResponse> StartupAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["versioned_setting"] = new JsonObject
            {
                ["api_server"] = protectionOptions?.Value.RequireEncryptedApiTransport == true
                    ? "http://127.0.0.1:8080/api0000"
                    : options.Value.ApiServer,
                ["resource_server"] = request.ClientVersion >= 216
                    ? "http://127.0.0.1:8080/resources/"
                    : EnsureTrailingSlash(options.Value.ResourceServer)
            }
        };
        return Task.FromResult(new FlowResponse(body));
    }

    private static string EnsureTrailingSlash(string value)
        => value.EndsWith("/", StringComparison.Ordinal) ? value : value + '/';

    public Task<FlowResponse> GeneralPrivacyPolicyAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(
            new FlowResponse(
                new JsonObject
                {
                    ["privacy_policy"] =
                        "本地兼容服务说明：此服务用于离线兼容测试，不代表官方在线服务。",
                    ["version"] = "0"
                }));
    }

    public Task<FlowResponse> GeneralTermAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(
            new FlowResponse(
                new JsonObject
                {
                    ["term"] =
                        "本地兼容服务使用条件：本服务用于离线兼容性验证，不代表官方在线服务。",
                    ["version"] = "0"
                }));
    }

    public async Task<FlowResponse> AuthAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var (player, issued) = await GuestEntry.ResolveAsync(playerStore, request.Body, cancellationToken);

        var body = new JsonObject
        {
            ["code"] = TutorialProgression.RequiresCreationBootstrap(
                    options.Value.TutorialMode,
                    player.IsCreated,
                    player.IntroductionCheckpoint)
                ? options.Value.NewUserAuthCode
                : options.Value.ExistingUserAuthCode,
            ["user_id"] = player.UserId.ToString(),
            ["user_alias_id"] = FriendCodeProjection.FromAlias(player.AliasId),
            ["crypto_key"] = player.CryptoKey,
            // The client does not read the nickname bounds from here -- GameData.get_*CountUserName
            // goes through GameSettings, which preload feeds. Both carriers share the constants so
            // they cannot drift apart.
            ["max_count_user_name"] =
                OpenScreenGameSettingsProjectionPolicy.MaxUserNameTextElements.ToString(
                    CultureInfo.InvariantCulture),
            ["min_count_user_name"] =
                OpenScreenGameSettingsProjectionPolicy.MinUserNameTextElements.ToString(
                    CultureInfo.InvariantCulture),
            ["new_term_version"] = "0",
            ["new_privacy_policy_version"] = "0",
            ["user_tutorial"] = PlayerProtocolProjection.BuildUserTutorial(player)
        };
        if (issued) body["uuid"] = player.DeviceUuid;
        if (options.Value.TutorialMode == TutorialRunMode.Restoration &&
            player.IsCreated &&
            player.IntroductionCheckpoint < TutorialProgression.CompatibilityInitialCheckpoint)
        {
            // Native checkpoint-5 restoration can open the tutorial directly
            // from auth, skipping both legal_read and login. The common-response
            // pass must hydrate rank/game_phase before its header UI starts.
            var assets = await assetReader.GetAssetsAsync(player.UserId, cancellationToken);
            body["user_status"] = BuildUserStatus(player, assets);
        }

        return new FlowResponse(body, player);
    }

    public async Task<FlowResponse> CreateAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = RequireAuthenticatedPlayer(request);
        player = await playerStore.MarkCreatedAsync(
            player.UserId,
            request.Header.AccessToken,
            cancellationToken)
            ?? throw new ProtocolException(
                "unauthorized",
                "The account session is not valid.");
        var assets = await assetReader.GetAssetsAsync(player.UserId, cancellationToken);

        return new FlowResponse(
            new JsonObject
            {
                ["user_id"] = player.UserId.ToString(),
                ["user_alias_id"] = FriendCodeProjection.FromAlias(player.AliasId),
                ["crypto_key"] = player.CryptoKey,
                ["user_status"] = BuildUserStatus(player, assets)
            },
            player);
    }

    public async Task<FlowResponse> LegalReadAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var player = RequireAuthenticatedPlayer(request);
        if (options.Value.TutorialMode != TutorialRunMode.Restoration ||
            player.IntroductionCheckpoint >= TutorialProgression.CompatibilityInitialCheckpoint)
        {
            return new FlowResponse(new JsonObject(), player);
        }

        // Native 7.4.0 can resume a created checkpoint-5 save through
        // auth -> legal_read -> tutorial, without user/login. The common-response
        // pass must hydrate rank/game_phase before the tutorial loads its UI.
        var assets = await assetReader.GetAssetsAsync(player.UserId, cancellationToken);
        return new FlowResponse(
            new JsonObject { ["user_status"] = BuildUserStatus(player, assets) },
            player);
    }

    public async Task<FlowResponse> UserNameAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var current = RequireAuthenticatedPlayer(request);
        var userName = ValidateUserNameRequest(request.Body, current);
        var updated = await playerStore.SetUserNameAsync(
            current.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            userName,
            cancellationToken)
            ?? throw new ProtocolException(
                "unauthorized",
                "The account session is not valid.");

        logger.LogInformation(
            "Updated player name user={UserId} name_text_elements={NameTextElements} session_present={SessionPresent}",
            updated.UserId,
            StringInfo.ParseCombiningCharacters(userName).Length,
            !string.IsNullOrEmpty(request.Header.SessionId));

        return new FlowResponse(
            new JsonObject { ["update_name"] = updated.UserName },
            updated);
    }

    public async Task<FlowResponse> LoginAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var existing = RequireAuthenticatedPlayer(request);
        var player = await playerStore.LoginAsync(existing.UserId, cancellationToken);
        if (services?.GetService<LaunchEventLoginBonusService>() is { } eventLoginBonus)
            await eventLoginBonus.DeliverAsync(player.UserId, cancellationToken);
        if (services?.GetService<PermanentSigninService>() is { } permanentSignin)
            await permanentSignin.DeliverAsync(player.UserId, cancellationToken);
        var assets = await assetReader.GetAssetsAsync(player.UserId, cancellationToken);
        var lastLogin = options.Value.CompatibilityServerTime;

        return new FlowResponse(
            new JsonObject
            {
                ["user_login"] = new JsonObject
                {
                    ["continuous_count"] = player.TotalLoginCount.ToString(),
                    ["total_count"] = player.TotalLoginCount.ToString(),
                    ["last_login_time"] = lastLogin.ToUnixTimeSeconds().ToString(),
                    ["session_id"] = player.SessionId
                },
                ["user_status"] = BuildUserStatus(player, assets)
            },
            player);
    }

    public Task<FlowResponse> ResourcePackagesAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(
            new FlowResponse(resourcePackages.BuildResponse(request.Body, request.ClientVersion), request.Player));
    }

    public async Task<FlowResponse> IntroductionCheckpointAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var current = RequireAuthenticatedPlayer(request);
        var checkpoint = RequireInt32(request.Body, "checkpoint");
        EnsureTutorialCheckpointTransition(current, checkpoint);
        var player = await playerStore.AdvanceIntroductionCheckpointAsync(
            current.UserId,
            request.Header.AccessToken,
            checkpoint,
            cancellationToken)
            ?? throw new ProtocolException(
                "unauthorized",
                "The account session is not valid.");
        logger.LogInformation(
            "Saved tutorial checkpoint={Checkpoint} user={UserId}",
            checkpoint,
            player.UserId);

        return new FlowResponse(new JsonObject(), player);
    }

    public async Task<FlowResponse> IntroductionFinishAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var current = RequireAuthenticatedPlayer(request);
        var checkpoint = RequireInt32(request.Body, "checkpoint");
        EnsureTutorialFinishTransition(current, checkpoint);
        var player = await playerStore.AdvanceIntroductionCheckpointAsync(
            current.UserId,
            request.Header.AccessToken,
            checkpoint,
            cancellationToken)
            ?? throw new ProtocolException(
                "unauthorized",
                "The account session is not valid.");
        var assets = await assetReader.GetAssetsAsync(player.UserId, cancellationToken);

        logger.LogInformation(
            "Finished tutorial checkpoint={Checkpoint} user={UserId}",
            checkpoint,
            player.UserId);

        return new FlowResponse(
            new JsonObject { ["user_status"] = BuildUserStatus(player, assets) },
            player);
    }

    public async Task<FlowResponse> FunctionCheckedAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var current = RequireSessionPlayer(request);
        var functionIds = RequireFunctionIds(request.Body);
        var player = await playerStore.ReplaceCheckedFunctionIdsAsync(
            current.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            functionIds,
            cancellationToken)
            ?? throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");

        logger.LogInformation(
            "Saved checked tutorial functions user={UserId} ids={FunctionIds}",
            player.UserId,
            string.Join(',', player.CheckedFunctionIds));

        return new FlowResponse(
            new JsonObject { ["user_tutorial"] = PlayerProtocolProjection.BuildUserTutorial(player) },
            player);
    }

    public async Task<FlowResponse> FavoriteUnitAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var current = await RequireStrictSessionPlayerAsync(request, cancellationToken);
        var unitId = RequireFavoriteUnitId(request.Body);
        if (!alphaPlayableUnitCatalog.TryGetUnit(unitId, out _))
        {
            throw new ProtocolException(
                "favorite_unit_not_playable",
                $"Unit {unitId} is not in the public Alpha playable catalog.");
        }

        var player = await playerStore.SetFavoriteUnitAsync(
            current.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            unitId,
            cancellationToken)
            ?? throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");

        logger.LogInformation(
            "Saved favorite unit user={UserId} unit={UnitId}",
            player.UserId,
            unitId);

        return new FlowResponse(
            new JsonObject
            {
                ["favorite_unit_id"] = unitId.ToString(CultureInfo.InvariantCulture)
            },
            player);
    }

    private void EnsureTutorialCheckpointTransition(
        PlayerRecord current,
        int requestedCheckpoint)
    {
        if (TutorialProgression.CanAcceptClientTransition(
                options.Value.TutorialMode,
                current.IntroductionCheckpoint,
                requestedCheckpoint))
        {
            return;
        }

        logger.LogWarning(
            "Rejected tutorial checkpoint transition user={UserId} current={CurrentCheckpoint} requested={RequestedCheckpoint}",
            current.UserId,
            current.IntroductionCheckpoint,
            requestedCheckpoint);

        throw new ProtocolException(
            "unsupported_tutorial_transition",
            $"Tutorial checkpoint transition {current.IntroductionCheckpoint} -> " +
            $"{requestedCheckpoint} is not supported by the recovered state machine.");
    }

    private void EnsureTutorialFinishTransition(
        PlayerRecord current,
        int requestedCheckpoint)
    {
        if (TutorialProgression.CanAcceptClientFinishTransition(
                options.Value.TutorialMode,
                current.IntroductionCheckpoint,
                requestedCheckpoint))
        {
            return;
        }

        logger.LogWarning(
            "Rejected tutorial finish transition user={UserId} current={CurrentCheckpoint} requested={RequestedCheckpoint}",
            current.UserId,
            current.IntroductionCheckpoint,
            requestedCheckpoint);

        throw new ProtocolException(
            "unsupported_tutorial_transition",
            $"Tutorial finish checkpoint transition {current.IntroductionCheckpoint} -> " +
            $"{requestedCheckpoint} is not supported by the recovered state machine.");
    }

    public async Task<FlowResponse> PreloadAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await ReconcileStoryRewardsAsync(RequireSessionPlayer(request), cancellationToken);
        request = request with { Player = player };
        if (services?.GetService<LaunchEventLoginBonusService>() is { } eventLoginBonus)
            await eventLoginBonus.DeliverAsync(player.UserId, cancellationToken);
        if (services?.GetService<PermanentSigninService>() is { } permanentSignin)
            await permanentSignin.DeliverAsync(player.UserId, cancellationToken);
        var socialStore = services?.GetService<IFriendSocialStore>();
        var socialSelf = socialStore is null
            ? null
            : await socialStore.ReadSelfAsync(
                new FriendSession(player.UserId, request.Header.AccessToken,
                    request.Header.SessionId, player.DeviceUuid), cancellationToken)
                ?? throw new ProtocolException("unauthorized", "登录状态已失效，请重新登录。");
        var niceStore = services?.GetService<IFriendNiceStore>();
        var sentNice = niceStore is null
            ? Array.Empty<long>()
            : await niceStore.ReadSentNiceAsync(
                new FriendSession(player.UserId, request.Header.AccessToken,
                    request.Header.SessionId, player.DeviceUuid), timeProvider.GetUtcNow(),
                cancellationToken)
                ?? throw new ProtocolException("unauthorized", "登录状态已失效，请重新登录。");
        var episodesTask = storyUnlocks.ListUnlockedEpisodesAsync(player, cancellationToken);
        var staminaTask = staminaReader.GetStaminaAsync(player.UserId, cancellationToken);
        var assetsTask = assetReader.GetAssetsAsync(player.UserId, cancellationToken);
        var equipmentsTask = equipmentReader.GetEquipmentsAsync(player.UserId, cancellationToken);
        var growthEquipmentsTask = growthEquipmentReader.GetGrowthEquipmentsAsync(
            player.UserId,
            cancellationToken);
        var eventProgressTask = eventProgressReader.ListEventProgressAsync(
            player.UserId,
            cancellationToken);
        var unitSkillsTask = unitSkillReader.GetUnitSkillsAsync(player.UserId, cancellationToken);
        var trainingTask = BuildTrainingProjectionAsync(player.UserId, cancellationToken);
        var stagesTask = BuildUserStagesAsync(player, cancellationToken);
        var expeditionStore = services?.GetService<IExpeditionStore>();
        var expeditionTask = expeditionStore is null
            ? Task.FromResult<IReadOnlyList<ExpeditionRequestState>>([])
            : expeditionStore.ListAsync(player.UserId, timeProvider.GetUtcNow(), cancellationToken);
        var presentboxStore = services?.GetService<IPresentboxStore>();
        var presentsTask = presentboxStore is null
            ? Task.FromResult(0)
            : presentboxStore.RefreshAndCountPendingAsync(
                player.UserId,
                timeProvider.GetUtcNow(),
                cancellationToken);
        var missionsTask = BuildUserMissionsAsync(request, cancellationToken);
        var specializedDecksTask = services?.GetService<PostgresSpecializedDeckStore>()
            ?.ReadAsync(player.UserId, cancellationToken);
        // Synonyms, treasures and artifact modules ride the common response fields, so the client
        // expects them from preload whether or not ruin exploration itself is switched on.
        var ruinInventoryTask = services?.GetService<PostgresRuinInventoryStore>()
            ?.ReadAsync(player.UserId, cancellationToken);
        var ruinStore = services?.GetService<PostgresRuinExplorationStore>();
        var ruinProjectionTask = ruinStore?.ExecuteAsync(
            new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid),
            "top", new JsonObject(), null,
            services!.GetRequiredService<EventCompatibilitySnapshotAccessor>().Current?.ServerTime
                ?? throw new InvalidOperationException("Ruin preload requires the authenticated protocol clock."), cancellationToken);
        // The Koi-Koi top screen reads its four CommonResponseDataBase fields
        // straight out of the preload cache, before it calls the mini-game at all.
        var koikoiProjectionTask = services?.GetService<PostgresKoikoiStore>()?.ProjectAsync(
            player.UserId,
            services!.GetRequiredService<EventCompatibilitySnapshotAccessor>().Current?.ServerTime
                ?? throw new InvalidOperationException("Koi-Koi preload requires the authenticated protocol clock."),
            cancellationToken);
        var userEpisodes = BuildUserEpisodes(player, await episodesTask);
        var stamina = await staminaTask;
        var assets = await assetsTask;
        var equipments = await equipmentsTask;
        var growthEquipments = await growthEquipmentsTask;
        var eventProgress = await eventProgressTask;
        var unitSkills = await unitSkillsTask;
        var training = await trainingTask;
        var userStages = await stagesTask;
        var expeditionRequests = await expeditionTask;
        var presentCount = await presentsTask;
        var userMissions = await missionsTask;
        var characterMissionCounts = await BuildCharacterMissionNotificationsAsync(
            request, unitSkills, cancellationToken);
        var specializedDecks = specializedDecksTask is null ? null : await specializedDecksTask;
        var ruinProjection = ruinProjectionTask is null ? null : await ruinProjectionTask;
        var ruinInventory = ruinInventoryTask is null
            ? PlayerRuinInventoryState.Empty
            : await ruinInventoryTask;
        var ruinInventoryFallbackTime = services?.GetService<CompatibilityClock>()?.Now
            ?? options.Value.CompatibilityServerTime;
        var rescueService = services?.GetService<RescueFlowService>();
        var rescueStartup = rescueService is null
            ? new JsonObject
            {
                ["user_rescue_requests"] = new JsonArray(),
                ["suspended_rescue_accept_info"] = null
            }
            : await rescueService.BuildStartupProjectionAsync(player.UserId, cancellationToken);
        var empty = static () => new JsonArray();
        var body = new JsonObject
        {
            ["game_settings"] = BuildGameSettings(expeditionRequests, player.UserId, request.ClientVersion),
            ["user_status"] = BuildUserStatus(player, stamina, assets),
            ["notifications"] = NotificationProtocolProjection.Build(
                expeditionRequests, userMissions, presentCount, characterMissionCounts),
            ["lostflag_home_badges"] = BuildHomeBadges(
                userMissions,
                presentCount,
                userEpisodes,
                expeditionRequests),
            ["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(assets),
            ["stamina_recovery_use_precious_coin_num"] =
                StaminaRecoveryPolicy.PreciousCoinPrice.ToString(CultureInfo.InvariantCulture),
            ["stamina_recovery_precious_coin_num"] =
                StaminaRecoveryPolicy.PreciousCoinRecoveryAmount.ToString(CultureInfo.InvariantCulture),
            ["friend_code"] = FriendCodeProjection.FromAlias(player.AliasId),
            ["user_units"] = BuildUserUnits(player, unitSkills),
            ["user_items"] = PlayerProtocolProjection.BuildUserItems(player, assets),
            ["user_events"] = EventProgressProtocolProjection.BuildUserEvents(eventProgress),
            ["user_stages"] = userStages,
            ["user_episodes"] = userEpisodes,
            ["unlocked_unit_message_ids"] = BuildUnlockedUnitMessageIds(player),
            ["user_missions"] = userMissions,
            ["user_presents_num"] = presentCount.ToString(CultureInfo.InvariantCulture),
            ["archived_chapter_ids"] = StoryFlowService.BuildArchivedChapterIds(
                storyOptions.Value,
                eventStoryArchive),
            ["user_equipments"] = equipmentProjection.Build(equipments),
            ["user_growth_equipments"] =
                PlayerGrowthEquipmentProtocolProjection.Build(growthEquipments),
            ["user_ornaments"] = empty(),
            // The common response restores running mirror occupancy before the
            // player opens the expedition screen after logging in.
            ["user_expedition_decks"] = DeckFlowService.BuildUserDecks(player.ExpeditionDecks),
            ["user_expedition_requests"] = ExpeditionEndpoints.BuildVisibleRequestsForStartup(
                player, expeditionRequests, expeditionOptions.Value.EnablePermanentBeforeExpeditionProjection,
                timeProvider.GetUtcNow(), CompatibilityNow),
            ["user_auto_words"] = empty(),
            ["user_training_statuses"] = TrainingProtocolProjection.BuildStatuses(training),
            ["user_trainings"] = TrainingProtocolProjection.BuildStages(training),
            ["campaign_ids"] = empty(),
            ["profile_settings"] = (socialSelf?.ProfileSettings ?? 0).ToString(CultureInfo.InvariantCulture),
            ["friend_request_settings"] = (socialSelf?.FriendRequestSettings ?? 0).ToString(CultureInfo.InvariantCulture),
            ["profile"] = ProfileSettingProtocolProjection.Build(player,
                ProfileLayerPolicy.ReadViewerVersion(httpContextAccessor)),
            ["sent_user_ids"] = FriendNiceFlowService.BuildSentUserIds(sentNice),
            // BillingManager parses this field as a DateTime after preload.
            // An empty string crashes the client even when there are no purchases.
            ["latest_purchase_item_period_start_time"] = options.Value.CompatibilityServerTime.ToString(
                ProtocolCodec.ServerTimeFormat,
                CultureInfo.InvariantCulture),
            ["user_rescue_status"] = services?.GetService<RescueFlowService>() is { } rescue
                ? await rescue.ReadProfileAsync(player.UserId, cancellationToken)
                : RescueFlowService.EmptyProfile(),
            ["user_rescue_requests"] = rescueStartup["user_rescue_requests"]?.DeepClone() ?? empty(),
            ["user_ruin_decks"] = specializedDecks is null ? empty()
                : RuinDeckFlowService.BuildGroups(specializedDecks.RuinDecks),
            ["user_raid_decks"] = specializedDecks is null ? empty()
                : SpecializedDeckFlowService.BuildRaidGroups(specializedDecks),
            ["user_totalwar_decks"] = specializedDecks is null ? empty()
                : SpecializedDeckFlowService.BuildTotalWarDecks(specializedDecks),
            ["user_totalwar_stage_deck_infos"] = empty(),
            ["user_totalwar_stages"] = empty(),
            ["user_synonyms"] = RuinInventoryProtocolProjection.BuildUserSynonyms(
                assets,
                ruinInventory,
                ruinInventoryFallbackTime),
            ["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(assets),
            ["user_artifact_modules"] = RuinInventoryProtocolProjection.BuildUserArtifactModules(
                assets,
                ruinInventory)
        };

        if (profileOptions.Value.EnableDecryptedRequestCapture)
        {
            // The isolated profile-capture runtime may inspect response shape,
            // but never logs response values or credentials.
            logger.LogInformation(
                "Preload response schema user={UserId} shape={Shape}",
                player.UserId,
                ProfileCaptureArtifactWriter.BuildShape(body, depth: 4).ToJsonString());
        }

        if (ruinProjection is not null)
            foreach (var key in new[] { "user_ruin_status", "running_user_ruins", "max_user_ruin_levels",
                "user_artifact_modules", "user_treasures", "user_synonyms" })
                body[key] = ruinProjection[key]!.DeepClone();

        if (koikoiProjectionTask is not null)
        {
            var koikoiProjection = await koikoiProjectionTask;
            foreach (var key in PostgresKoikoiStore.ProjectedFields)
                body[key] = koikoiProjection[key]!.DeepClone();
        }

        var gameplay = await BuildPublishedGameplayAsync(request, cancellationToken);
        SpecializedGameplayEntryProjection.ApplyCommonFields(body, gameplay.Raid, gameplay.TotalWar);
        body["battle_in_progress_raid_info"] = await BuildRaidRecoveryAsync(request, cancellationToken);
        body["opened_event_ids"] = await services!.GetRequiredService<OpenedEventIdsProjectionService>()
            .BuildAsync(cancellationToken);

        await AddSupportProjectionAsync(request, player, body, cancellationToken);
        return new FlowResponse(body, player);
    }

    private JsonArray BuildGameSettings(IReadOnlyList<ExpeditionRequestState> expeditionRequests, long userId, int clientVersion)
    {
        var settings = DisplayGameSettingsProjection.Build();
        AppendSettings(settings, NativeBattleGameSettingsProjectionPolicy.BuildGameSettings());
        settings.Add(new JsonObject
        {
            ["id"] = "19861001",
            ["key_category"] = "lostflag_numeric_battle_v1",
            ["key_id"] = "0",
            ["value"] = clientVersion >= 220 && options.Value.NumericBattleCompatibilityEnabled &&
                options.Value.NumericBattleCompatibilityUserId > 0 &&
                options.Value.NumericBattleCompatibilityUserId == userId ? "1" : "0"
        });
        AppendSettings(settings, NativeHoldingCapGameSettingsProjectionPolicy.BuildGameSettings());
        // Feature gates the client reads through TimeConversionHelper.IsBegan. These travel with
        // every startup because the screens behind them are always reachable.
        AppendSettings(settings, FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(
            gameplayPublication?.Value,
            timeProvider.GetUtcNow(),
            services?.GetService<PostgresRuinExplorationStore>() is not null,
            tubeJade.Available(userId, timeProvider.GetUtcNow())));
        // Keys the client reads on screens that are already reachable. Unlike the gates above, an
        // absent key here hides nothing -- GameSettings.Get returns 0 and the open screen breaks.
        AppendSettings(settings, OpenScreenGameSettingsProjectionPolicy.BuildGameSettings());
        // Match settlement for every native breakthrough index (0..5).
        for (var rarity = 1; rarity <= 3; rarity++)
        {
            for (var extendedCount = 0; extendedCount <= 5; extendedCount++)
            {
                settings.Add(new JsonObject
                {
                    ["id"] = (9920 + rarity * 10 + extendedCount).ToString(CultureInfo.InvariantCulture),
                    ["key_category"] = $"dust_num_rarity_{rarity}",
                    ["key_id"] = extendedCount.ToString(CultureInfo.InvariantCulture),
                    ["value"] = PlayerEquipmentSalePolicy.MikujiPointForMirror(1, rarity).ToString(CultureInfo.InvariantCulture)
                });
            }
        }
        if (services?.GetService<PostgresRuinExplorationStore>() is not null)
        {
            AppendSettings(settings, RuinExplorationClock.GameSettings());
        }
        else
        {
            AppendSettings(settings, NativeHoldingCapGameSettingsProjectionPolicy.BuildDailyResetTimeSettings());
        }
        if (services?.GetService<IFriendSocialStore>() is not null &&
            services.GetService<FriendSocialLimits>() is { } friendLimits)
        {
            AppendSettings(settings, FriendGameSettingsProjection.Build(friendLimits,
                services.GetService<FriendNiceRules>() ?? FriendNiceRules.Default));
        }
        if (unitOptions.Value.EnableRankUp)
        {
            AppendSettings(settings, UnitRankUpUiProjectionPolicy.BuildGameSettings());
        }
        else if (unitOptions.Value.EnableRankUpCaptureUiProjection)
        {
            AppendSettings(settings, RankUpCaptureUiProjectionPolicy.BuildGameSettings());
        }

        if (unitOptions.Value.EnablePromotionCapture || unitOptions.Value.EnablePromotion)
        {
            AppendSettings(settings, PromotionCaptureUiProjectionPolicy.BuildGameSettings());
        }

        if (profileOptions.Value.EnableProfileSettingPersistence)
        {
            AppendSettings(
                settings,
                ProfileSettingProtocolProjection.BuildGameSettings(
                    profileOptions.Value.MaxProfileSpeakerTextElements,
                    profileOptions.Value.MaxProfileCommentTextElements));
        }

        if (expeditionOptions.Value.EnablePermanentBeforeExpeditionProjection)
        {
            settings.Add(
                new JsonObject
                {
                    ["id"] = "3001",
                    ["key_category"] = "max_num_expedition_request",
                    ["key_id"] = "0",
                    ["value"] = ExpeditionDiscardPolicy.NativeSlotCapacity(expeditionRequests).ToString(
                        CultureInfo.InvariantCulture)
                });
        }

        if (questOptions.Value.EnableBattleSkip)
        {
            AppendSettings(
                settings,
                OrdinaryBattleSkipGameSettingsProjectionPolicy.BuildGameSettings());
        }

        if (gameplayPublication?.Value.EnableRaid == true)
        {
            AppendSettings(settings, RaidSkipGameSettingsProjectionPolicy.BuildGameSettings());
        }

        if (gameplayPublication?.Value.EnableTotalWar == true)
        {
            AppendSettings(settings, TotalWarSkipGameSettingsProjectionPolicy.BuildGameSettings());
        }

        if (services?.GetService<PostgresKoikoiStore>() is not null)
        {
            AppendSettings(settings, KoikoiGameSettingsProjectionPolicy.BuildGameSettings());
        }

        // The synonym slot screens look up the item each of the three operations is paid in before
        // they enable its button, so these travel with the store that accepts those requests.
        if (services?.GetService<PostgresRuinInventoryMutationStore>() is not null)
        {
            AppendSettings(settings, SynonymSlotGameSettingsProjectionPolicy.BuildGameSettings());
        }

        return settings;
    }

    private static void AppendSettings(JsonArray target, JsonArray source)
    {
        foreach (var setting in source)
        {
            target.Add(setting?.DeepClone());
        }
    }

    public async Task<FlowResponse> HomeAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var timing = Stopwatch.StartNew();
        var stages = new List<string>(12);
        long previousStageMs = 0;
        void MarkStage(string name)
        {
            var elapsed = timing.ElapsedMilliseconds;
            stages.Add(name + "=" + (elapsed - previousStageMs).ToString(CultureInfo.InvariantCulture));
            previousStageMs = elapsed;
        }

        var player = await ReconcileStoryRewardsAsync(RequireSessionPlayer(request), cancellationToken);
        MarkStage("story_rewards");
        request = request with { Player = player };
        if (services?.GetService<LaunchEventLoginBonusService>() is { } eventLoginBonus)
            await eventLoginBonus.DeliverAsync(player.UserId, cancellationToken);
        if (services?.GetService<PermanentSigninService>() is { } permanentSignin)
            await permanentSignin.DeliverAsync(player.UserId, cancellationToken);
        if (services?.GetService<HolidayLetterService>() is { } holidayLetters)
            await holidayLetters.DeliverDueAsync(player.UserId, cancellationToken);
        if (services?.GetService<TotalWarJackpotService>() is { Enabled: true } lottery)
            await lottery.DeliverAsync(player.UserId, timeProvider.GetUtcNow(), cancellationToken);
        MarkStage("due_deliveries");
        var episodesTask = storyUnlocks.ListUnlockedEpisodesAsync(player, cancellationToken);
        var staminaTask = staminaReader.GetStaminaAsync(player.UserId, cancellationToken);
        var assetsTask = assetReader.GetAssetsAsync(player.UserId, cancellationToken);
        var equipmentsTask = equipmentReader.GetEquipmentsAsync(player.UserId, cancellationToken);
        var growthEquipmentsTask = growthEquipmentReader.GetGrowthEquipmentsAsync(
            player.UserId,
            cancellationToken);
        var eventProgressTask = eventProgressReader.ListEventProgressAsync(
            player.UserId,
            cancellationToken);
        var unitSkillsTask = unitSkillReader.GetUnitSkillsAsync(player.UserId, cancellationToken);
        var trainingTask = BuildTrainingProjectionAsync(player.UserId, cancellationToken);
        var stagesTask = BuildUserStagesAsync(player, cancellationToken);
        var expeditionStore = services?.GetService<IExpeditionStore>();
        var expeditionTask = expeditionStore is null
            ? Task.FromResult<IReadOnlyList<ExpeditionRequestState>>([])
            : expeditionStore.ListAsync(player.UserId, timeProvider.GetUtcNow(), cancellationToken);
        var presentboxStore = services?.GetService<IPresentboxStore>();
        var presentsTask = presentboxStore is null
            ? Task.FromResult(0)
            : presentboxStore.RefreshAndCountPendingAsync(
                player.UserId,
                timeProvider.GetUtcNow(),
                cancellationToken);
        var missionsTask = BuildUserMissionsAsync(request, cancellationToken);
        var ruinInventoryTask = services?.GetService<PostgresRuinInventoryStore>()
            ?.ReadAsync(player.UserId, cancellationToken);
        var episodeStates = await episodesTask;
        var userEpisodes = BuildUserEpisodes(player, episodeStates);
        var stamina = await staminaTask;
        var assets = await assetsTask;
        var equipments = await equipmentsTask;
        var growthEquipments = await growthEquipmentsTask;
        var eventProgress = await eventProgressTask;
        var unitSkills = await unitSkillsTask;
        var training = await trainingTask;
        var userStages = await stagesTask;
        var expeditionRequests = await expeditionTask;
        var presentCount = await presentsTask;
        var userMissions = await missionsTask;
        MarkStage("parallel_reads");
        var characterMissionCounts = await BuildCharacterMissionNotificationsAsync(
            request, unitSkills, cancellationToken);
        MarkStage("character_missions");
        var ruinInventory = ruinInventoryTask is null
            ? PlayerRuinInventoryState.Empty
            : await ruinInventoryTask;
        var ruinInventoryFallbackTime = services?.GetService<CompatibilityClock>()?.Now
            ?? options.Value.CompatibilityServerTime;
        var rescueService = services?.GetService<RescueFlowService>();
        var rescueStartup = rescueService is null
            ? new JsonObject
            {
                ["user_rescue_requests"] = new JsonArray(),
                ["suspended_rescue_accept_info"] = null
            }
            : await rescueService.BuildStartupProjectionAsync(player.UserId, cancellationToken);
        MarkStage("ruin_and_rescue");
        var empty = static () => new JsonArray();
        var releasedStageIds = BuildReleasedStageIds(userStages);
        var releasedEpisodeIds = episodeStates
            .Select(entry => (JsonNode?)JsonValue.Create(
                entry.EpisodeId.ToString(CultureInfo.InvariantCulture)))
            .ToArray();
        var body = new JsonObject
        {
            ["user_status"] = BuildUserStatus(player, stamina, assets),
            ["notifications"] = NotificationProtocolProjection.Build(
                expeditionRequests, userMissions, presentCount, characterMissionCounts),
            ["lostflag_home_badges"] = BuildHomeBadges(
                userMissions,
                presentCount,
                userEpisodes,
                expeditionRequests),
            ["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(assets),
            ["stamina_recovery_use_precious_coin_num"] =
                StaminaRecoveryPolicy.PreciousCoinPrice.ToString(CultureInfo.InvariantCulture),
            ["stamina_recovery_precious_coin_num"] =
                StaminaRecoveryPolicy.PreciousCoinRecoveryAmount.ToString(CultureInfo.InvariantCulture),
            ["user_units"] = BuildUserUnits(player, unitSkills),
            ["user_items"] = PlayerProtocolProjection.BuildUserItems(player, assets),
            ["user_events"] = EventProgressProtocolProjection.BuildUserEvents(eventProgress),
            ["user_stages"] = userStages,
            ["user_episodes"] = userEpisodes,
            ["user_missions"] = userMissions,
            ["user_presents_num"] = presentCount.ToString(CultureInfo.InvariantCulture),
            ["archived_chapter_ids"] = StoryFlowService.BuildArchivedChapterIds(
                storyOptions.Value,
                eventStoryArchive),
            ["user_equipments"] = equipmentProjection.Build(equipments),
            ["user_growth_equipments"] =
                PlayerGrowthEquipmentProtocolProjection.Build(growthEquipments),
            ["user_auto_words"] = empty(),
            ["user_training_statuses"] = TrainingProtocolProjection.BuildStatuses(training),
            ["user_trainings"] = TrainingProtocolProjection.BuildStages(training),
            ["received_login_bonuses"] = empty(),
            ["enable_premium_login_bonuses"] = empty(),
            ["unlocked_unit_message_ids"] = BuildUnlockedUnitMessageIds(player),
            ["user_decks"] = DeckFlowService.BuildUserDecks(player),
            ["user_expedition_decks"] = DeckFlowService.BuildUserDecks(player.ExpeditionDecks),
            ["gone_unit_ids"] = empty(),
            ["user_expedition_requests"] = ExpeditionEndpoints.BuildVisibleRequestsForStartup(
                player, expeditionRequests, expeditionOptions.Value.EnablePermanentBeforeExpeditionProjection,
                timeProvider.GetUtcNow(), CompatibilityNow),
            ["released_stage_ids"] = releasedStageIds,
            ["released_episode_ids"] = new JsonArray(releasedEpisodeIds),
            ["released_training_ids"] = TrainingProtocolProjection.BuildReleasedStageIds(training),
            ["information_ids"] = empty(),
            ["converted_items"] = empty(),
            ["battle_in_progress_raid_info"] = null,
            ["unchecked_user_raid_jackpot_results"] = empty(),
            ["user_home_setting"] = PlayerProtocolProjection.BuildUserHomeSetting(player),
            ["is_regulated_username"] = "0",
            ["is_regulated_profile"] = "0",
            ["suspended_rescue_accept_info"] = rescueStartup["suspended_rescue_accept_info"]?.DeepClone(),
            ["user_rescue_requests"] = rescueStartup["user_rescue_requests"]?.DeepClone() ?? empty(),
            ["totalwar_info"] = null,
            ["user_synonyms"] = RuinInventoryProtocolProjection.BuildUserSynonyms(
                assets,
                ruinInventory,
                ruinInventoryFallbackTime),
            ["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(assets),
            ["user_artifact_modules"] = RuinInventoryProtocolProjection.BuildUserArtifactModules(
                assets,
                ruinInventory)
        };

        if (rescueService is not null)
            RescueFlowService.ProjectProfile(body, await rescueService.ReadProfileAsync(player.UserId, cancellationToken));
        MarkStage("projection");
        var gameplay = await BuildPublishedGameplayAsync(request, cancellationToken, consumePhaseNotice: true);
        MarkStage("published_gameplay");
        SpecializedGameplayEntryProjection.ApplyCommonFields(body, gameplay.Raid, gameplay.TotalWar);
        body["battle_in_progress_raid_info"] = await BuildRaidRecoveryAsync(request, cancellationToken);
        MarkStage("raid_recovery");
        body["opened_event_ids"] = await services!.GetRequiredService<OpenedEventIdsProjectionService>()
            .BuildAsync(cancellationToken);
        if (gameplay.TotalWar is not null)
            body["totalwar_info"] = SpecializedGameplayEntryProjection.BuildHomeTotalWarInfo(
                SpecializedGameplayPublicationResolver.CurrentTotalWarId(gameplayPublication!.Value,
                    timeProvider.GetUtcNow(), services!.GetRequiredService<RecoveredTotalWarCatalog>().ChronologicalTotalWarIds), gameplay.TotalWar);

        MarkStage("opened_events");
        await AddSupportProjectionAsync(request, player, body, cancellationToken);
        MarkStage("support");
        if (services?.GetService<PermanentSigninService>() is { } signinPresentation)
            body["received_login_bonuses"] = await signinPresentation.TakeHomePresentationAsync(player.UserId,cancellationToken);
        if (timing.ElapsedMilliseconds >= 1000)
            logger.LogWarning("Slow Home data: {ElapsedMs}ms; UserId={UserId}; TraceId={TraceId}; stages_ms {Stages}",
                timing.ElapsedMilliseconds, player.UserId, httpContextAccessor?.HttpContext?.TraceIdentifier,
                string.Join(",", stages));
        return new FlowResponse(body, player);
    }

    private async Task<JsonObject?> BuildRaidRecoveryAsync(ProtocolRequest request, CancellationToken ct)
    {
        var publication = gameplayPublication?.Value;
        if (publication?.IsPublished(GameplayMode.Raid, timeProvider.GetUtcNow()) != true &&
            !(publication is { EnforceWindow: true, EnableRaid: true, EnableRaidMonthlyCalendar: true }))
            return null;
        var player = RequireSessionPlayer(request);
        return await services!.GetRequiredService<SpecializedGameplayFlowService>().ReadRaidRecoveryAsync(
            new FriendSession(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid),
            timeProvider.GetUtcNow(), ct);
    }

    private async Task AddSupportProjectionAsync(ProtocolRequest request, PlayerRecord player,
        JsonObject body, CancellationToken cancellationToken)
    {
        var supportStore = services?.GetService<IMercenarySupportStore>();
        if (supportStore is null) return;
        var rows = await supportStore.ReadAsync(new FriendSession(player.UserId, request.Header.AccessToken,
            request.Header.SessionId, player.DeviceUuid), cancellationToken);
        if (rows is null) throw new ProtocolException("unauthorized", "登录会话已失效，请重新登录。");
        body["user_mercenaries"] = MercenarySupportFlowService.BuildResponse(player.UserId, rows, saving: false)
            ["user_mercenaries"]!.DeepClone();
    }

    private async Task<(JsonObject? Raid, JsonObject? TotalWar)> BuildPublishedGameplayAsync(
        ProtocolRequest request, CancellationToken cancellationToken, bool consumePhaseNotice = false)
    {
        var publication = gameplayPublication?.Value;
        var nowUtc = timeProvider.GetUtcNow();
        var raidPublished = publication?.IsPublished(GameplayMode.Raid, nowUtc) == true;
        var totalWarPublished = publication?.IsPublished(GameplayMode.TotalWar, nowUtc) == true;
        if (!raidPublished && !totalWarPublished)
            return (null, null);

        var flow = services?.GetRequiredService<SpecializedGameplayFlowService>()
            ?? throw new InvalidOperationException("Published gameplay preload requires gameplay services.");
        var player = RequireSessionPlayer(request);
        var session = new FriendSession(player.UserId, request.Header.AccessToken,
            request.Header.SessionId, player.DeviceUuid);
        var raidId = raidPublished
            ? SpecializedGameplayPublicationResolver.CurrentRaidId(publication!, nowUtc,
                services!.GetRequiredService<RecoveredRaidCatalog>().RaidIds) : 0;
        var totalWarId = totalWarPublished
            ? SpecializedGameplayPublicationResolver.CurrentTotalWarId(publication!, nowUtc,
                services!.GetRequiredService<RecoveredTotalWarCatalog>().ChronologicalTotalWarIds) : 0;
        JsonObject? raid = null;
        JsonObject? totalWar = null;
        if (raidPublished)
            raid = await flow.ExecuteAsync(session, "raid_top",
                new JsonObject { ["raid_id"] = raidId }, null, nowUtc, cancellationToken);
        if (totalWarPublished)
            totalWar = await flow.ExecuteAsync(session, consumePhaseNotice ? "totalwar_home" : "totalwar_top",
                new JsonObject { ["totalwar_id"] = totalWarId }, null, nowUtc, cancellationToken);
        return (raid, totalWar);
    }

    /// <summary>
    /// The mission board the client caches at startup. It is the same
    /// MissionResponseData that /mission/list answers with, and the client feeds
    /// it straight into UserMissionData.Init, which projects
    /// missions.daily/normal/campaign/event without a null check — under its
    /// Newtonsoft deserializer a <c>"missions": null</c> leaves that field null
    /// and the first projection throws. So preload has to carry the same shape
    /// /mission/list already builds, never a bare null.
    ///
    /// A mission revision the release does not publish is answered with the
    /// empty board rather than a refusal: preload is the login path, and the
    /// client has no mission state to show either way.
    /// </summary>
    private async Task<JsonObject> BuildUserMissionsAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (services?.GetService<MissionFlowService>() is not { } missions)
        {
            return MissionFlowService.BuildListBody(null);
        }

        try
        {
            var response = await missions.ListAsync(request, cancellationToken);
            return response.Body;
        }
        catch (ProtocolException exception)
        {
            logger.LogInformation(
                "Preload mission board unavailable user={UserId} code={Code}",
                request.Player?.UserId,
                exception.Code);
            return MissionFlowService.BuildListBody(null);
        }
    }

    private async Task<IReadOnlyDictionary<int, int>> BuildCharacterMissionNotificationsAsync(
        ProtocolRequest request,
        IReadOnlyList<PlayerUnitSkillRecord> playerSkills,
        CancellationToken cancellationToken)
    {
        if (services?.GetService<MissionFlowService>() is not { } missions)
            return new Dictionary<int, int>();
        try
        {
            return await missions.BuildCharacterMissionNotificationsAsync(
                request, playerSkills, cancellationToken);
        }
        catch (ProtocolException exception)
        {
            logger.LogInformation(
                "Startup character mission notifications unavailable user={UserId} code={Code}",
                request.Player?.UserId, exception.Code);
            return new Dictionary<int, int>();
        }
    }

    private Task<TrainingProjectionState> BuildTrainingProjectionAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        var requestSnapshot = contentReleaseSnapshots.Current;
        var release = requestSnapshot?.Revision;
        var isPublished = release is null
            ? requestSnapshot?.RequiresPublishedRelease != true
            : TrainingReleaseCatalog.IsCurrent(release.Snapshot.TrainingRevision);
        return isPublished
            ? trainingStore.GetProjectionAsync(userId, timeProvider.GetUtcNow(), cancellationToken)
            : Task.FromResult(new TrainingProjectionState([], []));
    }

    private static PlayerRecord RequireAuthenticatedPlayer(ProtocolRequest request)
    {
        return request.Player
            ?? throw new ProtocolException(
                "unauthorized",
                "The account must be authenticated by /user/auth first.");
    }

    private static PlayerRecord RequireSessionPlayer(ProtocolRequest request)
    {
        return request.Player
            ?? throw new ProtocolException("unauthorized", "A valid login session is required.");
    }

    private async Task<PlayerRecord> RequireStrictSessionPlayerAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException("unauthorized", "A valid login session is required.");
        }

        return await playerStore.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken)
            ?? throw new ProtocolException("unauthorized", "A valid login session is required.");
    }

    private static string? GetString(JsonObject body, string name)
    {
        return body[name] is JsonValue value &&
               value.TryGetValue<string>(out var result)
            ? result
            : null;
    }

    private static string ValidateUserNameRequest(
        JsonObject body,
        PlayerRecord authorizedPlayer)
    {
        if (body.Count != UserNameRequestKeys.Count ||
            body.Any(property => !UserNameRequestKeys.Contains(property.Key)))
        {
            throw new ProtocolException(
                "invalid_user_name_body",
                "The user name request has an unsupported shape.");
        }

        if (body["user_id"] is not JsonValue userIdValue ||
            !userIdValue.TryGetValue<long>(out var bodyUserId))
        {
            throw new ProtocolException(
                "invalid_user_name_body",
                "The user name request requires integer 'user_id'.");
        }

        if (body["uuid"] is not JsonValue uuidValue ||
            !uuidValue.TryGetValue<string>(out var bodyUuid) ||
            string.IsNullOrEmpty(bodyUuid))
        {
            throw new ProtocolException(
                "invalid_user_name_body",
                "The user name request requires non-empty string 'uuid'.");
        }

        if (bodyUserId != authorizedPlayer.UserId ||
            !string.Equals(bodyUuid, authorizedPlayer.DeviceUuid, StringComparison.Ordinal))
        {
            throw new ProtocolException(
                "invalid_user_name_identity",
                "The user name request identity must match the authorized player.");
        }

        if (body["is_save"] is not JsonValue saveValue ||
            !saveValue.TryGetValue<int>(out var isSave) ||
            isSave != 1)
        {
            throw new ProtocolException(
                "invalid_user_name_body",
                "The user name request requires integer 'is_save' equal to 1.");
        }

        return RequireUserName(body);
    }

    private static string RequireUserName(JsonObject body)
    {
        if (body["update_name"] is not JsonValue value ||
            !value.TryGetValue<string>(out var rawName) ||
            rawName is null)
        {
            throw new ProtocolException(
                "invalid_user_name_body",
                "The user name request requires string 'update_name'.");
        }

        // The recovered client passes the input text through unchanged and
        // validates its length in Unicode text elements. Keep that observable
        // behavior instead of silently trimming or adding a forbidden-word
        // policy. Control characters remain a local fail-closed boundary.
        if (rawName.Any(char.IsControl))
        {
            throw new ProtocolException(
                "invalid_user_name",
                "The user name must not contain control characters.");
        }

        var textElementCount = StringInfo.ParseCombiningCharacters(rawName).Length;
        if (string.IsNullOrWhiteSpace(rawName) || textElementCount is < 1 or > 12)
        {
            throw new ProtocolException(
                "invalid_user_name",
                "The user name must contain 1 to 12 text elements.");
        }

        return rawName;
    }

    private static int RequireInt32(JsonObject body, string name)
    {
        if (body[name] is JsonValue value &&
            value.TryGetValue<int>(out var result))
        {
            return result;
        }

        throw new ProtocolException(
            "invalid_tutorial_checkpoint",
            $"The request body must include integer '{name}'.");
    }

    private static int RequireFavoriteUnitId(JsonObject body)
    {
        if (body["unit_id"] is JsonValue value &&
            value.TryGetValue<int>(out var unitId) &&
            unitId > 0)
        {
            return unitId;
        }

        throw new ProtocolException(
            "invalid_favorite_unit",
            "The request body must include a positive integer 'unit_id'.");
    }

    private static int[] RequireFunctionIds(JsonObject body)
    {
        if (body["function_ids"] is not JsonArray values || values.Count > 512)
        {
            throw InvalidFunctionIds();
        }

        var functionIds = new HashSet<int>();
        foreach (var node in values)
        {
            if (node is not JsonValue value)
            {
                throw InvalidFunctionIds();
            }

            var parsed = value.TryGetValue<int>(out var integerValue)
                ? integerValue
                : value.TryGetValue<string>(out var stringValue) &&
                  int.TryParse(
                      stringValue,
                      NumberStyles.None,
                      CultureInfo.InvariantCulture,
                      out integerValue)
                    ? integerValue
                    : 0;
            if (parsed <= 0)
            {
                throw InvalidFunctionIds();
            }

            functionIds.Add(parsed);
        }

        return functionIds.Order().ToArray();
    }

    private static ProtocolException InvalidFunctionIds()
    {
        return new ProtocolException(
            "invalid_function_ids",
            "The request body must include an array named 'function_ids' containing positive integers.");
    }

    private static JsonArray BuildUserEpisodes(
        PlayerRecord player,
        IReadOnlyList<UserEpisodeState> episodesState)
    {
        var episodes = new JsonArray();
        // The native story list can replay the tutorial prologue even though it
        // is not an ordinary published chapter. ConnectEpisodeFinish looks up
        // its user episode before deciding whether to call the finish endpoint.
        // A completed tutorial must therefore hydrate its already-read episodes;
        // this is replay state, not new story publication or a progress write.
        var replayEpisodes = player.IntroductionCheckpoint >= StoryUnlockPolicy.FirstTutorialCompletedCheckpoint
            ? RecoveredStoryCatalog.PrologueEpisodeIds
                .Concat(RecoveredStoryCatalog.KoikoiTutorialReplayEpisodeIds)
                .Select(id => new UserEpisodeState(id, true))
            : Enumerable.Empty<UserEpisodeState>();
        foreach (var entry in episodesState.Concat(replayEpisodes))
        {
            episodes.Add(new JsonObject
            {
                ["episode_id"] = entry.EpisodeId.ToString(CultureInfo.InvariantCulture),
                ["is_opened"] = "1",
                ["is_read"] = entry.IsRead ? "1" : "0"
            });
        }

        return episodes;
    }

    private static JsonObject BuildHomeBadges(
        JsonObject missionBody,
        int presentCount,
        JsonArray episodes,
        IReadOnlyList<ExpeditionRequestState> expeditionRequests)
    {
        var missionCount = 0;
        if (missionBody["missions"] is JsonObject groups)
        {
            foreach (var group in groups)
            {
                if (group.Value is not JsonArray rows) continue;
                missionCount += rows.Count(row =>
                    row is JsonObject mission &&
                    string.Equals(
                        mission["status"]?.GetValue<string>(),
                        "2",
                        StringComparison.Ordinal));
            }
        }

        var unreadEpisodes = episodes.Count(episode =>
            episode is JsonObject item &&
            !string.Equals(item["is_read"]?.GetValue<string>(), "1", StringComparison.Ordinal));
        var claimableExpeditions = expeditionRequests.Count(item =>
            item.Status == ExpeditionLifecycleStatus.Claimable);
        return new JsonObject
        {
            ["mission_claimable"] = missionCount,
            ["present_unreceived"] = presentCount,
            ["information_unread"] = 0,
            ["story_unread"] = unreadEpisodes,
            ["expedition_claimable"] = claimableExpeditions
        };
    }

    internal static JsonArray BuildReleasedStageIds(JsonArray userStages)
    {
        var stageIds = new SortedSet<int>();
        foreach (var stage in userStages)
        {
            if (stage?["stage_id"]?.GetValue<string>() is { } value &&
                int.TryParse(
                    value,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var stageId))
            {
                stageIds.Add(stageId);
            }
        }

        var releasedStageIds = new JsonArray();
        foreach (var stageId in stageIds)
        {
            releasedStageIds.Add(JsonValue.Create(
                stageId.ToString(CultureInfo.InvariantCulture)));
        }

        return releasedStageIds;
    }

    private JsonArray BuildUserUnits(
        PlayerRecord player,
        IReadOnlyList<PlayerUnitSkillRecord> unitSkills)
        => PlayerProtocolProjection.BuildUserUnits(
            player,
            questOptions.Value.EnableStarterSkillCompatibilityProjection,
            unitSkills);

    private JsonArray BuildUnlockedUnitMessageIds(PlayerRecord player)
    {
        var messageIds = new JsonArray();
        foreach (var unit in player.Units.OrderBy(entry => entry.UnitId))
        {
            foreach (var messageId in unitVoicePublicationCatalog.GetUnlockedMessageIds(unit))
            {
                messageIds.Add(JsonValue.Create(
                    messageId.ToString(CultureInfo.InvariantCulture)));
            }
        }

        return messageIds;
    }

    private async Task<JsonArray> BuildUserStagesAsync(
        PlayerRecord player,
        CancellationToken cancellationToken)
    {
        if (player.IntroductionCheckpoint < StoryUnlockPolicy.FirstTutorialCompletedCheckpoint)
        {
            return [];
        }

        var visibleStageIds = questOptions.Value
            .GetPublishedStageIds()
            .Concat(questOptions.Value.GetCaptureStageIds())
            .Concat(questOptions.Value.GetPracticeStageIds())
            .Concat(GetContentReleasedStageIds())
            .Distinct()
            .Order()
            .ToArray();
        var requestedStageIds = visibleStageIds
            .Append(QuestOptions.FirstNormalStageId)
            .Distinct()
            .ToArray();
        var progressByStageId = await ReadStageProgressAsync(
            player.UserId,
            requestedStageIds,
            cancellationToken);
        var stages = new JsonArray();
        foreach (var stageId in visibleStageIds)
        {
            if (MainlineReleaseCatalog.TryGetPrerequisiteStageId(
                    stageId,
                    out var prerequisiteStageId) &&
                (!progressByStageId.TryGetValue(prerequisiteStageId, out var prerequisite) ||
                 !prerequisite.IsCleared))
            {
                continue;
            }

            progressByStageId.TryGetValue(stageId, out var progress);
            var missionStatuses = progress?.MissionStatuses ??
                FirstNormalStageSettlementPolicy.ToMissionStatuses(0);

            stages.Add(new JsonObject
            {
                ["stage_id"] = stageId.ToString(
                    CultureInfo.InvariantCulture),
                ["is_opened"] = "1",
                ["is_cleared"] = progress?.IsCleared == true ? "1" : "0",
                ["stage_mission_statuses"] = new JsonArray(
                    missionStatuses
                        .Select(status => (JsonNode?)JsonValue.Create(status))
                        .ToArray())
            });
        }

        return stages;
    }

    private IReadOnlyList<int> GetContentReleasedStageIds()
    {
        var revision = contentReleaseSnapshots.Current?.Revision?.Snapshot.MainlineRevision;
        return MainlineReleaseCatalog.GetPublishedStageIds(revision);
    }

    private async Task<IReadOnlyDictionary<int, BattleStageProgressState>> ReadStageProgressAsync(
        long userId,
        IEnumerable<int> stageIds,
        CancellationToken cancellationToken)
    {
        var requestedStageIds = stageIds.Distinct().ToArray();
        if (requestedStageIds.Length == 0)
        {
            return new Dictionary<int, BattleStageProgressState>();
        }

        if (stageMissionProgressReader is IStageMissionProgressBatchReader batchReader)
        {
            return await batchReader.GetStageProgressAsync(
                userId,
                requestedStageIds,
                cancellationToken);
        }

        var result = new Dictionary<int, BattleStageProgressState>();
        foreach (var stageId in requestedStageIds)
        {
            var progress = await stageMissionProgressReader.GetStageProgressAsync(
                userId,
                stageId,
                cancellationToken);
            if (progress is not null)
            {
                result[stageId] = progress;
            }
        }

        return result;
    }

    /// <summary>
    /// The compatibility time of the current request, which is what the
    /// response header reports as server_time. Falls back to the configured
    /// origin when no clock was injected, matching the behaviour these
    /// projections had before the stamina countdown was put on the header's
    /// clock.
    /// </summary>
    private async Task<PlayerRecord> ReconcileStoryRewardsAsync(PlayerRecord player, CancellationToken ct)
    {
        if (services?.GetService<PostgresLaunchEventStoryRewardStore>() is { } rewards &&
            await rewards.ReconcileCompletedAsync(player.UserId, ct) > 0)
            return await playerStore.GetByUserIdAsync(player.UserId, ct)
                ?? throw new InvalidOperationException("The story reward player is missing.");
        return player;
    }

    private DateTimeOffset CompatibilityNow =>
        compatibilityClock?.Now ?? options.Value.CompatibilityServerTime;

    private JsonObject BuildUserStatus(
        PlayerRecord player,
        PlayerAssetBalances assets)
        => PlayerProtocolProjection.BuildUserStatus(
            player,
            CompatibilityNow,
            assets: assets,
            playerRank: options.Value.CompatibilityPlayerRank);

    private JsonObject BuildUserStatus(
        PlayerRecord player,
        BattleStaminaState stamina,
        PlayerAssetBalances assets)
        => PlayerProtocolProjection.BuildUserStatus(
            player,
            CompatibilityNow,
            stamina,
            assets,
            options.Value.CompatibilityPlayerRank);
}
