using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Serves the recovered Q101 and first-event mission projections with durable,
/// idempotent claims.
/// </summary>
internal sealed partial class MissionFlowService(
    IPlayerStore playerStore,
    IStageMissionProgressReader stageMissionProgressReader,
    IPlayerEventProgressReader eventProgressReader,
    IEventReleaseStore eventReleaseStore,
    EventNativeCombatDependencyLedgerCatalog eventNativeCombatDependencies,
    Event1PointMissionCatalog eventMissionCatalog,
    ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
    IMissionRewardClaimStore missionRewardClaims,
    TimeProvider timeProvider,
    LaunchEventMissionService? launchMissions = null,
    CharacterMissionCatalog? characterMissionCatalog = null,
    IUnitBattleWinCountStore? unitBattleWinCountStore = null,
    IKoikoiMissionCountStore? koikoiMissionCountStore = null,
    ICharacterMissionRewardClaimStore? characterMissionRewardClaims = null,
    IPlayerUnitSkillReader? unitSkillReader = null,
    SpecializedGameplayMissionService? specializedMissions = null,
    IPlayerAssetReader? assetReader = null)
{
    private static readonly Lazy<CharacterMissionCatalog?> EmbeddedCharacterMissionCatalog =
        new(TryLoadEmbeddedCharacterMissionCatalog);

    public async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var authorizedPlayer = await RequireAuthorizedSessionAsync(request, cancellationToken);
        var missionRevision = RequirePublishedMissionRevision();

        var stageProgress = await stageMissionProgressReader.GetStageProgressAsync(
            authorizedPlayer.UserId,
            FirstNormalStageSettlementPolicy.StageId,
            cancellationToken);

        var claimedMissionIds = await missionRewardClaims.ListClaimedMissionIdsAsync(
            authorizedPlayer.UserId,
            cancellationToken);
        var eventMissionsAvailable =
            MissionReleaseCatalog.IncludesEventPointMissions(missionRevision) &&
            await IsEvent1AvailableAsync(cancellationToken);
        var eventProgress = eventMissionsAvailable
            ? await eventProgressReader.GetEventProgressAsync(
                authorizedPlayer.UserId,
                Event1PointMissionCatalog.EventGroupId,
                cancellationToken)
            : null;
        var body = BuildListBody(
                stageProgress,
                claimedMissionIds,
                eventProgress,
                eventMissionsAvailable,
                eventMissionCatalog);
        if (missionRevision == LaunchEventMissionCatalog.ReleaseRevision)
        {
            // Q101's alpha reward IDs 20011..20013 have no row in the restored
            // native missions Master. Counting them creates an invisible badge.
            body["missions"]!["normal_missions"] = new JsonArray();
            if (launchMissions is not null)
                await launchMissions.AddListAsync(body, authorizedPlayer.UserId, cancellationToken);
        }
        if (specializedMissions is not null)
            await specializedMissions.AddListAsync(body, authorizedPlayer.UserId, cancellationToken);
        return new FlowResponse(body, authorizedPlayer);
    }

    public async Task<FlowResponse> UnitListAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var authorizedPlayer = await RequireAuthorizedSessionAsync(request, cancellationToken);
        RequirePublishedMissionRevision();
        var unitId = RequireOwnedUnitId(request.Body, authorizedPlayer);

        var groups = FindCharacterMissionGroups(unitId);
        if (groups.Count == 0 ||
            characterMissionCatalog is null ||
            unitBattleWinCountStore is null ||
            koikoiMissionCountStore is null ||
            characterMissionRewardClaims is null)
        {
            return new FlowResponse(
                new JsonObject { ["missions"] = new JsonArray() },
                authorizedPlayer);
        }

        var unit = authorizedPlayer.Units.Single(unit => unit.UnitId == unitId);
        var counters = await ReadMissionCountersAsync(
            authorizedPlayer.UserId,
            unitId,
            cancellationToken);
        var claimedMissionIds = await characterMissionRewardClaims.ListClaimedMissionIdsAsync(
            authorizedPlayer.UserId,
            unitId,
            cancellationToken);
        var missions = new JsonArray(
            groups
                .SelectMany(group => group.Missions)
                .Select(mission =>
                {
                    var progress = CharacterMissionEvaluator.ResolveProgress(
                        mission,
                        unit,
                        counters);
                    var status = claimedMissionIds.Contains(mission.MissionId)
                        ? "3"
                        : CharacterMissionEvaluator.IsAchieved(mission, progress)
                            ? "2"
                            : "1";
                    return (JsonNode?)BuildMissionRow(
                        mission.MissionId,
                        status,
                        progress);
                })
                .ToArray());

        return new FlowResponse(
            new JsonObject { ["missions"] = missions },
            authorizedPlayer);
    }

    internal async Task<IReadOnlyDictionary<int, int>> BuildCharacterMissionNotificationsAsync(
        ProtocolRequest request,
        IReadOnlyList<PlayerUnitSkillRecord> playerSkills,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        RequirePublishedMissionRevision();
        var counts = new Dictionary<int, int>();
        if (characterMissionCatalog is null || unitBattleWinCountStore is null ||
            koikoiMissionCountStore is null || characterMissionRewardClaims is null)
            return counts;

        var units = player.Units.Where(unit =>
            characterMissionCatalog.GetMissionsForUnit(unit.UnitId).Count > 0).ToArray();
        if (units.Length == 0) return counts;

        var unitWins = await unitBattleWinCountStore.GetAsync(player.UserId, cancellationToken);
        var koikoiWins = await koikoiMissionCountStore.GetWinCountsAsync(player.UserId, cancellationToken);
        var koikoiYaku = await koikoiMissionCountStore.GetYakuAsync(player.UserId, cancellationToken);
        var koikoiPoints = await koikoiMissionCountStore.GetBestWinningPointsAsync(player.UserId, cancellationToken);
        var claimedByUnit = await characterMissionRewardClaims.ListClaimedMissionIdsByUnitAsync(
            player.UserId, units.Select(unit => unit.UnitId).ToArray(), cancellationToken);
        foreach (var unit in units)
        {
            var claimed = claimedByUnit[unit.UnitId];
            var counters = new CharacterMissionCounters(
                ReadCount(unitWins, unit.UnitId),
                ReadCount(koikoiWins, unit.UnitId),
                koikoiYaku.TryGetValue(unit.UnitId, out var yaku) ? yaku : new HashSet<int>())
            {
                KoikoiBestWinningPoint = ReadCount(koikoiPoints, unit.UnitId),
                UnitSkillLevelsByTypeAndSlot = unitSkillReader is null ? null : playerSkills
                    .Where(skill => skill.UnitId == unit.UnitId)
                    .GroupBy(skill => (skill.LearningType, skill.SkillSlot))
                    .ToDictionary(group => group.Key, group => group.Last().SkillLevel)
            };
            counts[unit.UnitId] = CountClaimableCharacterMissions(
                characterMissionCatalog, unit, counters, claimed);
        }
        return counts;
    }

    internal static int CountClaimableCharacterMissions(
        CharacterMissionCatalog catalog,
        PlayerUnitRecord unit,
        CharacterMissionCounters counters,
        IReadOnlySet<int> claimed) =>
        catalog.GetMissionsForUnit(unit.UnitId).Count(mission =>
            !claimed.Contains(mission.MissionId) &&
            catalog.GetRewardGrants(mission).Count > 0 &&
            CharacterMissionEvaluator.IsAchieved(mission,
                CharacterMissionEvaluator.ResolveProgress(mission, unit, counters)));

    public async Task<FlowResponse> RewardGainAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var response = await RewardGainCoreAsync(request, cancellationToken);
        // Notifications are live UI state, not part of the immutable reward
        // receipt. Replays refresh them without awarding anything again.
        var board = await ListAsync(request, cancellationToken);
        var skills = unitSkillReader is null
            ? Array.Empty<PlayerUnitSkillRecord>()
            : await unitSkillReader.GetUnitSkillsAsync(request.Player!.UserId, cancellationToken);
        var characters = await BuildCharacterMissionNotificationsAsync(request, skills, cancellationToken);
        response.Body["notifications"] = NotificationProtocolProjection.BuildMissions(board.Body, characters);
        return response;
    }

    private async Task<FlowResponse> RewardGainCoreAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var authorizedPlayer = await RequireAuthorizedSessionAsync(request, cancellationToken);
        var missionRevision = RequirePublishedMissionRevision();

        if (TryBuildMixedSpecializedClaim(request.Body, missionRevision, out var batches))
        {
            return new FlowResponse(
                await ClaimMixedSpecializedMissionsAsync(request, authorizedPlayer.UserId, batches, cancellationToken),
                authorizedPlayer);
        }

        if (specializedMissions?.ContainsRequestedMission(request.Body) == true)
            return new FlowResponse(await specializedMissions.ClaimAsync(request, authorizedPlayer.UserId, cancellationToken), authorizedPlayer);

        if (launchMissions?.ContainsRequestedMission(request.Body) == true &&
            missionRevision == LaunchEventMissionCatalog.ReleaseRevision)
            return new FlowResponse(await launchMissions.ClaimAsync(request, authorizedPlayer.UserId, cancellationToken), authorizedPlayer);

        var parsingCatalog = characterMissionCatalog ?? EmbeddedCharacterMissionCatalog.Value;
        var parsedRequest = ParseMissionIds(request.Body, parsingCatalog);
        var missionIds = parsedRequest.MissionIds;
        if (parsedRequest.CharacterMissions.Count > 0)
        {
            if (characterMissionCatalog is null ||
                unitBattleWinCountStore is null ||
                koikoiMissionCountStore is null ||
                characterMissionRewardClaims is null)
            {
                throw Failure(MissionRewardClaimPolicy.RewardUnavailableErrorCode);
            }

            if (!TryGetSingleCharacterMissionUnit(
                    parsedRequest.CharacterMissions,
                    out var unitId))
            {
                throw InvalidRewardGainBody();
            }

            return await ClaimCharacterMissionsAsync(
                request,
                authorizedPlayer,
                unitId,
                parsedRequest.CharacterMissions,
                missionIds,
                cancellationToken);
        }

        var isEventMission = MissionRewardClaimPolicy.GetSource(missionIds) ==
            MissionRewardSource.EventPoint;
        var eventDeployment = isEventMission &&
            MissionReleaseCatalog.IncludesEventPointMissions(missionRevision)
            ? await ResolveEvent1DeploymentAsync(cancellationToken)
            : null;
        var eventMissionAvailable = eventDeployment is not null;

        var requestFingerprint = MissionRewardClaimPolicy.BuildRequestFingerprint(missionIds);
        var requestedAtUtc = timeProvider.GetUtcNow();
        var isLegacyOperation = request.OperationId is null;
        var operationId = request.OperationId ??
            MissionRewardClaimPolicy.BuildLegacyOperationId(requestFingerprint);
        var result = await missionRewardClaims.ClaimAsync(
            new MissionRewardClaimCommand(
                authorizedPlayer.UserId,
                missionIds,
                operationId,
                requestFingerprint,
                requestedAtUtc,
                isLegacyOperation,
                missionRevision,
                eventMissionAvailable,
                eventDeployment?.DeploymentId,
                contentReleaseSnapshots.Current?.Revision?.RevisionId),
            (ids, progress, afterAssets) =>
            {
                var body = BuildRewardGainBody(ids, progress);
                body["user_items"] = PlayerProtocolProjection.BuildUserItems(authorizedPlayer, afterAssets);
                return body.ToJsonString();
            },
            cancellationToken);

        return result.Status switch
        {
            MissionRewardClaimStatus.Completed or MissionRewardClaimStatus.Replayed =>
                new FlowResponse(ParseStoredResponse(result.ResponseJson), authorizedPlayer),
            MissionRewardClaimStatus.Failed => throw Failure(result.ErrorCode),
            MissionRewardClaimStatus.Conflict => throw new ProtocolException(
                "operation_conflict",
                "操作编号已用于另一项任务领取请求。"),
            MissionRewardClaimStatus.OperationInProgress => throw new ProtocolException(
                "operation_in_progress",
                "任务奖励正在处理中，请稍后重试。"),
            _ => throw new InvalidOperationException(
                "The mission reward claim returned an unsupported status.")
        };
    }

    private bool TryBuildMixedSpecializedClaim(
        JsonObject body,
        string missionRevision,
        out IReadOnlyList<(string Kind, IReadOnlyList<int> MissionIds)> batches)
    {
        batches = [];
        if (specializedMissions is null || launchMissions is null ||
            ProtocolBodyGuard.DomainKeyCount(body) != 1 ||
            body["mission_ids"] is not JsonArray list || list.Count < 2)
            return false;

        var ids = new List<int>(list.Count);
        foreach (var value in list)
        {
            if (value is null || !int.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                return false;
            ids.Add(id);
        }

        if (ids.Distinct().Count() != ids.Count)
            return false;

        var specialized = specializedMissions.FilterKnownMissionIds(ids);
        // Native raid daily IDs can overlap restored event IDs. Match the
        // specialized-first ownership used by individual reward claims.
        var launch = launchMissions.FilterKnownMissionIds(ids.Except(specialized));
        var remaining = ids.Where(id => !specialized.Contains(id) && !launch.Contains(id)).ToArray();
        if (specialized.Count == 0 || launch.Count == 0 || remaining.Length != 0 ||
            missionRevision != LaunchEventMissionCatalog.ReleaseRevision)
            return false;

        // Reject an invalid launch batch before either store can commit rewards.
        launchMissions.ValidateClaimIds(launch);
        batches = new[]
        {
            ("specialized", (IReadOnlyList<int>)specialized),
            ("launch", (IReadOnlyList<int>)launch)
        };
        return true;
    }

    private async Task<JsonObject> ClaimMixedSpecializedMissionsAsync(
        ProtocolRequest request,
        long userId,
        IReadOnlyList<(string Kind, IReadOnlyList<int> MissionIds)> batches,
        CancellationToken cancellationToken)
    {
        var baseOperation = request.OperationId is null ? null : "mixed-" + JsonSemanticFingerprint.Compute(
            new JsonObject { ["operation_id"] = request.OperationId });
        var legacyLaunchIds = launchMissions!.FilterKnownMissionIds(request.Body["mission_ids"]!.AsArray()
            .Select(value => int.Parse(value!.ToString(), CultureInfo.InvariantCulture)));
        var responses = new List<JsonObject>(batches.Count);
        foreach (var batch in batches)
        {
            var body = new JsonObject
            {
                ["mission_ids"] = new JsonArray(batch.MissionIds
                    .Select(id => (JsonNode?)JsonValue.Create(id)).ToArray())
            };
            var subRequest = request with
            {
                Body = body,
                OperationId = baseOperation is null ? null : baseOperation + ":" + batch.Kind
            };
            var legacyReceipt = request.OperationId is null
                ? "mixed-" + JsonSemanticFingerprint.Compute(request.Body) + ":" + batch.Kind : null;
            var response = batch.Kind == "specialized"
                ? await specializedMissions!.ClaimAsync(subRequest, userId, cancellationToken,
                    isBulkClaim: true, legacyReceiptOperation: legacyReceipt)
                : await launchMissions!.ClaimAsync(subRequest, userId, cancellationToken,
                    isBulkClaim: true, legacyReceiptOperation: legacyReceipt, legacyReceiptIds: legacyLaunchIds);
            responses.Add(response);
        }

        var merged = MergeMissionClaimResponses(responses);
        // One category may replay its earlier receipt while another grants new
        // rewards. Publish live item and currency totals after both batches commit.
        if (assetReader is not null)
        {
            var assets = await assetReader.GetAssetsAsync(userId, cancellationToken);
            merged["user_items"] = PlayerProtocolProjection.BuildUserItems(assets);
            merged["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(assets);
        }
        return merged;
    }

    private static JsonObject MergeMissionClaimResponses(IReadOnlyList<JsonObject> responses)
    {
        var appendKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "rewards", "user_missions", "released_episode_ids"
        };
        var merged = new JsonObject();
        foreach (var response in responses)
        foreach (var property in response)
        {
            if (appendKeys.Contains(property.Key) && property.Value is JsonArray values)
            {
                var target = merged[property.Key] as JsonArray;
                if (target is null)
                {
                    target = new JsonArray();
                    merged[property.Key] = target;
                }
                foreach (var value in values)
                    target.Add(value?.DeepClone());
            }
            else
            {
                merged[property.Key] = property.Value?.DeepClone();
            }
        }
        return merged;
    }

    private string RequirePublishedMissionRevision()
    {
        var missionRevision = contentReleaseSnapshots.Current?
            .Revision?
            .Snapshot
            .MissionRevision;
        if (missionRevision is not null && !MissionReleaseCatalog.IsSupported(missionRevision))
        {
            throw new ProtocolException(
                "content_release_mission_unavailable",
                "任务内容版本暂不可用，请稍后重试。");
        }

        return missionRevision ?? MissionReleaseCatalog.Revision;
    }

    private async Task<bool> IsEvent1AvailableAsync(CancellationToken cancellationToken)
    {
        return await ResolveEvent1DeploymentAsync(cancellationToken) is not null;
    }

    private async Task<EventReleaseDeployment?> ResolveEvent1DeploymentAsync(CancellationToken cancellationToken)
    {
        if (contentReleaseSnapshots.Current?.ActivityExpired == true)
            return null;
        var release = contentReleaseSnapshots.Current?.Revision;
        if (release is null)
            return null;
        var deployment = await eventReleaseStore.GetCurrentAsync(
            contentReleaseSnapshots.Current?.ResolvedAtUtc ?? timeProvider.GetUtcNow(),
            cancellationToken);
        if (deployment is not
            {
                EventGroupId: Event1PointMissionCatalog.EventGroupId
            } ||
            !string.Equals(
                release.Snapshot.ActivityRevision,
                deployment.RevisionId.ToString("D"),
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var revision = await eventReleaseStore.GetRevisionAsync(
            deployment.RevisionId,
            cancellationToken);
        return revision is
        {
            EventGroupId: EventNativeCombatDependencyLedgerCatalog.EventGroupId
        } &&
            EventReleasePolicy.IsReadyForProjection(revision) &&
            revision.PublishedStageIds.Count > 0 &&
            eventNativeCombatDependencies.IsPublishedStageSetClosed(
                revision.EventGroupId,
                revision.PublishedStageIds)
            ? deployment
            : null;
    }

    private async Task<PlayerRecord> RequireAuthorizedSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");
        }

        // The shared protocol codec can be configured to accept account-only
        // requests for diagnostics. Mission data is a game-session boundary,
        // so always revalidate the exact current access token and session here.
        var authorizedPlayer = await playerStore.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        if (authorizedPlayer is null)
        {
            throw new ProtocolException(
                "unauthorized",
                "The mission request session is not valid.");
        }

        return authorizedPlayer;
    }

    // The contract catalog lists this helper's parameter as `characterId`, but that
    // is the native helper's C# signature, not the JSON it serializes. The real
    // request body was captured from the live client opening a character's mission
    // page: object{user_id:Number|uuid:String|unit_id:Number}. Reading
    // `character_id` here rejected every genuine request with
    // invalid_unit_mission_list_body, which the client renders as an error dialog.
    private static int RequireOwnedUnitId(JsonObject body, PlayerRecord player)
    {
        if (ProtocolBodyGuard.DomainKeyCount(body) != 1 ||
            body["unit_id"] is not JsonValue unitIdValue ||
            !unitIdValue.TryGetValue<int>(out var unitId))
        {
            throw new ProtocolException(
                "invalid_unit_mission_list_body",
                "The unit mission request must contain one integer unit_id.");
        }

        if (!player.Units.Any(unit => unit.UnitId == unitId))
        {
            throw new ProtocolException(
                "unit_not_available",
                "The requested character is not available to the player.");
        }

        return unitId;
    }

    private IReadOnlyList<CharacterMissionGroup> FindCharacterMissionGroups(int unitId) =>
        characterMissionCatalog?.Groups
            .Where(group => group.UnitId == unitId)
            .OrderBy(group => group.Priority)
            .ThenBy(group => group.GroupId)
            .ToArray() ?? [];

    private static IReadOnlyList<(CharacterMissionGroup Group, CharacterMissionDefinition Mission)>
        FindCharacterMissionMatches(
            IReadOnlyList<int> missionIds,
            CharacterMissionCatalog? catalog)
    {
        if (catalog is null)
        {
            return [];
        }

        var requested = missionIds.ToHashSet();
        return catalog.Groups
            .SelectMany(group => group.Missions.Select(mission => (Group: group, Mission: mission)))
            .Where(candidate => requested.Contains(candidate.Mission.MissionId))
            .OrderBy(candidate => candidate.Mission.SortNo)
            .ThenBy(candidate => candidate.Group.GroupId)
            .ThenBy(candidate => candidate.Mission.MissionId)
            .ToArray();
    }

    private static bool TryGetSingleCharacterMissionUnit(
        IReadOnlyList<(CharacterMissionGroup Group, CharacterMissionDefinition Mission)> matches,
        out int unitId)
    {
        unitId = 0;
        if (matches.Count == 0 || matches.Any(match => match.Group.UnitId != matches[0].Group.UnitId))
        {
            return false;
        }

        unitId = matches[0].Group.UnitId;
        return true;
    }

    private async Task<CharacterMissionCounters> ReadMissionCountersAsync(
        long userId,
        int unitId,
        CancellationToken cancellationToken)
    {
        var unitBattleWins = await unitBattleWinCountStore!.GetAsync(
            userId,
            cancellationToken);
        var koikoiWins = await koikoiMissionCountStore!.GetWinCountsAsync(
            userId,
            cancellationToken);
        var koikoiYaku = await koikoiMissionCountStore!.GetYakuAsync(
            userId,
            cancellationToken);
        var koikoiBestWinningPoints = await koikoiMissionCountStore!.GetBestWinningPointsAsync(
            userId,
            cancellationToken);
        IReadOnlyDictionary<(int LearningType, int SkillSlot), int>? skillLevels = null;
        if (unitSkillReader is not null)
        {
            var playerSkills = await unitSkillReader.GetUnitSkillsAsync(userId, cancellationToken);
            skillLevels = playerSkills
                .Where(skill => skill.UnitId == unitId)
                .GroupBy(skill => (skill.LearningType, skill.SkillSlot))
                .ToDictionary(group => group.Key, group => group.Last().SkillLevel);
        }

        return new CharacterMissionCounters(
            ReadCount(unitBattleWins, unitId),
            ReadCount(koikoiWins, unitId),
            koikoiYaku.TryGetValue(unitId, out var achievedYaku)
                ? achievedYaku
                : new HashSet<int>())
        {
            KoikoiBestWinningPoint = ReadCount(koikoiBestWinningPoints, unitId),
            UnitSkillLevelsByTypeAndSlot = skillLevels
        };
    }

    private async Task<FlowResponse> ClaimCharacterMissionsAsync(
        ProtocolRequest request,
        PlayerRecord authorizedPlayer,
        int unitId,
        IReadOnlyList<(CharacterMissionGroup Group, CharacterMissionDefinition Mission)> matches,
        IReadOnlyList<int> missionIds,
        CancellationToken cancellationToken)
    {
        var unit = authorizedPlayer.Units.SingleOrDefault(unit => unit.UnitId == unitId);
        if (unit is null)
        {
            throw new ProtocolException(
                "unit_not_available",
                "The requested character is not available to the player.");
        }

        var counters = await ReadMissionCountersAsync(
            authorizedPlayer.UserId,
            unitId,
            cancellationToken);
        var candidates = matches
            .OrderBy(match => match.Mission.SortNo)
            .ThenBy(match => match.Group.GroupId)
            .ThenBy(match => match.Mission.MissionId)
            .Select(match =>
            {
                var progress = CharacterMissionEvaluator.ResolveProgress(
                    match.Mission,
                    unit,
                    counters);
                return new CharacterMissionClaimCandidate(
                    match.Mission.MissionId,
                    progress,
                    CharacterMissionEvaluator.IsAchieved(match.Mission, progress),
                    characterMissionCatalog!.GetRewardGrants(match.Mission));
            })
            .ToArray();

        var requestedIds = missionIds
            .Order()
            .ToArray();
        var requestFingerprintText = string.Join(
            ",",
            requestedIds.Select(id => id.ToString(CultureInfo.InvariantCulture)));
        var requestFingerprint = requestFingerprintText.Length <= 128
            ? requestFingerprintText
            : JsonSemanticFingerprint.Compute(new JsonObject
            {
                ["ids"] = requestFingerprintText
            });
        var achievedIds = candidates
            .Where(candidate => candidate.IsAchieved)
            .Select(candidate => candidate.MissionId)
            .Order()
            .ToArray();
        var operationId = request.OperationId ??
            "legacy-character-mission:" + JsonSemanticFingerprint.Compute(new JsonObject
            {
                ["unit_id"] = unitId,
                ["requested"] = BuildMissionIdArray(requestedIds),
                ["achieved"] = BuildMissionIdArray(achievedIds)
            });
        var result = await characterMissionRewardClaims!.ClaimAsync(
            new CharacterMissionClaimCommand(
                authorizedPlayer.UserId,
                unitId,
                candidates,
                operationId,
                requestFingerprint,
                timeProvider.GetUtcNow()),
            (payable, afterAssets) =>
            {
                var body = BuildCharacterRewardGainBody(payable);
                body["user_items"] = PlayerProtocolProjection.BuildUserItems(authorizedPlayer, afterAssets);
                return body.ToJsonString();
            },
            cancellationToken);

        return result.Status switch
        {
            CharacterMissionClaimStatus.Completed or CharacterMissionClaimStatus.Replayed =>
                new FlowResponse(ParseStoredResponse(result.ResponseJson), authorizedPlayer),
            CharacterMissionClaimStatus.Failed => throw Failure(result.ErrorCode),
            CharacterMissionClaimStatus.Conflict => throw new ProtocolException(
                "operation_conflict",
                "操作编号已用于另一项任务领取请求。"),
            CharacterMissionClaimStatus.OperationInProgress => throw new ProtocolException(
                "operation_in_progress",
                "任务奖励正在处理中，请稍后重试。"),
            _ => throw new InvalidOperationException(
                "The character mission reward claim returned an unsupported status.")
        };
    }

    private static long ReadCount(
        IReadOnlyDictionary<int, long> counts,
        int unitId) =>
        counts.TryGetValue(unitId, out var count) ? Math.Max(0, count) : 0;

    internal static JsonObject BuildListBody(
        BattleStageProgressState? stageProgress,
        IReadOnlySet<int>? claimedMissionIds = null,
        PlayerEventProgressState? eventProgress = null,
        bool eventMissionsAvailable = false,
        Event1PointMissionCatalog? eventMissionCatalog = null) =>
        new()
        {
            ["missions"] = new JsonObject
            {
                ["daily_missions"] = new JsonArray(),
                ["normal_missions"] = BuildNormalMissionList(stageProgress, claimedMissionIds),
                ["campaign_missions"] = new JsonArray(),
                ["event_missions"] = eventMissionsAvailable && eventProgress is not null
                    ? BuildEventMissionList(
                        eventProgress,
                        claimedMissionIds,
                        eventMissionCatalog ?? Event1PointMissionCatalog.Load())
                    : new JsonArray()
            }
        };

    internal static JsonObject BuildRewardGainBody(
        IReadOnlyList<int> missionIds,
        long eventPointProgress = 1)
    {
        var normalizedMissionIds = MissionRewardClaimPolicy.NormalizeMissionIds(missionIds);
        return new JsonObject
        {
            ["rewards"] = new JsonArray(
                normalizedMissionIds
                    .Select(MissionRewardClaimPolicy.GetDefinition)
                    .Select(BuildReward)
                    .Cast<JsonNode?>()
                    .ToArray()),
            ["user_missions"] = new JsonArray(
                normalizedMissionIds
                    .Select(missionId => BuildMissionRow(
                        missionId,
                        "3",
                        MissionRewardClaimPolicy.GetDefinition(missionId).Source ==
                            MissionRewardSource.EventPoint
                            ? eventPointProgress
                            : 1))
                    .Cast<JsonNode?>()
                    .ToArray()),
            ["released_episode_ids"] = new JsonArray()
        };
    }

    private static JsonObject BuildCharacterRewardGainBody(
        IReadOnlyList<CharacterMissionClaimCandidate> payable) =>
        new()
        {
            ["rewards"] = new JsonArray(
                payable
                    .SelectMany(candidate => candidate.Grants.Select(grant =>
                        BuildCharacterMissionReward(candidate.MissionId, grant)))
                    .Cast<JsonNode?>()
                    .ToArray()),
            ["user_missions"] = new JsonArray(
                payable
                    .Select(candidate => BuildMissionRow(
                        candidate.MissionId,
                        "3",
                        candidate.Progress))
                    .Cast<JsonNode?>()
                    .ToArray()),
            ["released_episode_ids"] = new JsonArray()
        };

    private static JsonObject BuildCharacterMissionReward(
        int missionId,
        CharacterMissionRewardGrant grant) =>
        new()
        {
            ["reward_type"] = grant.AnyType.ToString(CultureInfo.InvariantCulture),
            ["is_exchanged_to_item"] = "0",
            ["is_exchanged_from_unit"] = "0",
            ["any_type"] = grant.AnyType.ToString(CultureInfo.InvariantCulture),
            ["any_id"] = grant.AnyId.ToString(CultureInfo.InvariantCulture),
            ["any_num"] = grant.AnyNum.ToString(CultureInfo.InvariantCulture),
            ["added_num"] = "0",
            ["posted_num"] = "0",
            ["discarded_num"] = "0",
            ["is_skipped"] = "0",
            ["is_first_time"] = "1",
            ["uq"] = missionId.ToString(CultureInfo.InvariantCulture),
            ["original_uq"] = string.Empty,
            ["is_activated_now"] = "0",
            ["is_level_max"] = "0",
            ["is_hidden"] = "0",
            ["treasure_element_id"] = "0",
            ["assortment_group_id"] = grant.AssortmentGroupId.ToString(
                CultureInfo.InvariantCulture),
            ["assortment_id"] = grant.AssortmentId.ToString(CultureInfo.InvariantCulture)
        };

    private static JsonArray BuildMissionIdArray(IEnumerable<int> missionIds)
    {
        var array = new JsonArray();
        foreach (var missionId in missionIds)
        {
            array.Add(missionId);
        }

        return array;
    }

    private static JsonArray BuildNormalMissionList(
        BattleStageProgressState? stageProgress,
        IReadOnlySet<int>? claimedMissionIds)
    {
        if (stageProgress is null)
        {
            return [];
        }

        return new JsonArray(
            MissionReleaseCatalog.MissionIds
                .Select((missionId, index) => BuildMissionRow(
                    missionId,
                    (stageProgress.MissionMask & (1 << index)) != 0
                        ? claimedMissionIds?.Contains(missionId) == true ? "3" : "2"
                        : "1",
                    (stageProgress.MissionMask & (1 << index)) != 0 ? 1 : 0))
                .ToArray());
    }

    private static JsonArray BuildEventMissionList(
        PlayerEventProgressState eventProgress,
        IReadOnlySet<int>? claimedMissionIds,
        Event1PointMissionCatalog catalog)
    {
        var claimed = claimedMissionIds ?? new HashSet<int>();
        return new JsonArray(
            catalog.Missions
                .Where(mission =>
                    mission.PrerequisiteMissionId is null ||
                    claimed.Contains(mission.PrerequisiteMissionId.Value))
                .Select(mission => BuildMissionRow(
                    mission.MissionId,
                    claimed.Contains(mission.MissionId)
                        ? "3"
                        : eventProgress.TotalEventPoint >= mission.PointThreshold ? "2" : "1",
                    eventProgress.TotalEventPoint))
                .Cast<JsonNode?>()
                .ToArray());
    }

    private static JsonObject BuildMissionRow(int missionId, string status, long progress = 1)
    {
        var normalizedProgress = Math.Max(0, progress);
        return new JsonObject
        {
            ["mission_id"] = missionId.ToString(
                CultureInfo.InvariantCulture),
            ["status"] = status,
            ["progress"] = normalizedProgress.ToString(CultureInfo.InvariantCulture),
            ["chunked_huge_int_progress"] = new JsonObject
            {
                ["progress_36_25"] = ((normalizedProgress >> 24) & 0xfff)
                    .ToString(CultureInfo.InvariantCulture),
                ["progress_24_13"] = ((normalizedProgress >> 12) & 0xfff)
                    .ToString(CultureInfo.InvariantCulture),
                ["progress_12_1"] = (normalizedProgress & 0xfff)
                    .ToString(CultureInfo.InvariantCulture)
            }
        };
    }

    private static JsonObject BuildReward(MissionRewardDefinition definition) =>
        new()
        {
            ["reward_type"] = definition.RewardType.ToString(CultureInfo.InvariantCulture),
            ["is_exchanged_to_item"] = "0",
            ["is_exchanged_from_unit"] = "0",
            ["any_type"] = definition.AssortmentType.ToString(CultureInfo.InvariantCulture),
            ["any_id"] = definition.AssetId.ToString(CultureInfo.InvariantCulture),
            ["any_num"] = definition.Amount.ToString(CultureInfo.InvariantCulture),
            ["added_num"] = "0",
            ["posted_num"] = "0",
            ["discarded_num"] = "0",
            ["is_skipped"] = "0",
            ["is_first_time"] = "1",
            ["uq"] = definition.MissionId.ToString(CultureInfo.InvariantCulture),
            ["original_uq"] = string.Empty,
            ["is_activated_now"] = "0",
            ["is_level_max"] = "0",
            ["is_hidden"] = "0",
            ["treasure_element_id"] = "0",
            ["assortment_group_id"] = "0",
            ["assortment_id"] = "0"
        };

    private ParsedMissionRequest ParseMissionIds(
        JsonObject body,
        CharacterMissionCatalog? characterMissions)
    {
        if (ProtocolBodyGuard.DomainKeyCount(body) != 1 ||
            body["mission_ids"] is not JsonArray values ||
            values.Count < 1 ||
            values.Count > Math.Max(3, characterMissions?.MaxMissionsPerUnit ?? 0))
        {
            throw InvalidRewardGainBody();
        }

        var missionIds = new List<int>(values.Count);
        foreach (var node in values)
        {
            if (node is not JsonValue value ||
                !TryReadMissionId(value, out var missionId))
            {
                throw InvalidRewardGainBody();
            }

            missionIds.Add(missionId);
        }

        if (missionIds.Distinct().Count() != missionIds.Count)
        {
            throw InvalidRewardGainBody();
        }

        var characterMatches = FindCharacterMissionMatches(missionIds, characterMissions);
        if (characterMatches.Count > 0)
        {
            if (characterMatches.Count != missionIds.Count ||
                missionIds.Count > characterMissions!.MaxMissionsPerUnit ||
                characterMatches.Select(match => match.Group.UnitId).Distinct().Count() != 1)
            {
                throw InvalidRewardGainBody();
            }

            return new ParsedMissionRequest(
                characterMatches.Select(match => match.Mission.MissionId).ToArray(),
                characterMatches);
        }

        if (missionIds.Count > 3)
        {
            throw InvalidRewardGainBody();
        }

        try
        {
            var normalized = MissionRewardClaimPolicy.NormalizeMissionIds(missionIds);
            if (MissionRewardClaimPolicy.GetSource(normalized) ==
                    MissionRewardSource.EventPoint &&
                normalized.Count != 1)
            {
                throw new ArgumentException("Event missions are claimed in unlock order.");
            }

            return new ParsedMissionRequest(normalized, []);
        }
        catch (ArgumentException)
        {
            throw InvalidRewardGainBody();
        }
    }

    private static CharacterMissionCatalog? TryLoadEmbeddedCharacterMissionCatalog()
    {
        try
        {
            return CharacterMissionCatalog.Load();
        }
        catch (Exception exception) when (
            exception is InvalidDataException or InvalidOperationException or JsonException)
        {
            return null;
        }
    }

    private sealed record ParsedMissionRequest(
        IReadOnlyList<int> MissionIds,
        IReadOnlyList<(CharacterMissionGroup Group, CharacterMissionDefinition Mission)>
            CharacterMissions);

    private static bool TryReadMissionId(JsonValue value, out int missionId)
    {
        if (value.TryGetValue<int>(out missionId))
        {
            return true;
        }

        if (value.TryGetValue<string>(out var text) &&
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out missionId))
        {
            return true;
        }

        missionId = 0;
        return false;
    }

    private static JsonObject ParseStoredResponse(string? responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson) ||
            JsonNode.Parse(responseJson) is not JsonObject body)
        {
            throw new InvalidOperationException(
                "The mission reward claim response snapshot is invalid.");
        }

        return body;
    }

    private static ProtocolException Failure(string? errorCode) =>
        errorCode switch
        {
            MissionRewardClaimPolicy.MissionNotCompletedErrorCode => new ProtocolException(
                errorCode,
                "任务尚未完成。"),
            MissionRewardClaimPolicy.RewardUnavailableErrorCode => new ProtocolException(
                errorCode,
                "任务奖励暂不可领取，请先完成关卡结算。"),
            MissionRewardClaimPolicy.AlreadyClaimedErrorCode => new ProtocolException(
                errorCode,
                "任务奖励已经领取。"),
            MissionRewardClaimPolicy.EventMissionUnavailableErrorCode => new ProtocolException(
                errorCode,
                "活动任务当前不可用。请返回活动页面确认开放状态。"),
            _ => new ProtocolException(
                "mission_reward_unavailable",
                "任务奖励暂不可领取，请稍后重试。")
        };

    private static ProtocolException InvalidRewardGainBody() =>
        new(
            "invalid_mission_reward_gain_body",
            "任务领取请求格式无效。请重新进入任务页面后重试。");
}
