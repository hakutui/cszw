using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal sealed record MissionRewardDefinition(
    int MissionId,
    int RewardType,
    int AssortmentType,
    long AssetId,
    long Amount,
    MissionRewardSource Source = MissionRewardSource.NormalStage,
    long ProgressTarget = 1);

internal enum MissionRewardSource
{
    NormalStage,
    EventPoint
}

internal sealed record MissionRewardClaimCommand(
    long UserId,
    IReadOnlyList<int> MissionIds,
    string OperationId,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    bool IsLegacyOperation = false,
    string MissionRevision = MissionReleaseCatalog.Revision,
    bool EventMissionAvailable = false,
    Guid? EventDeploymentId = null,
    Guid? ContentReleaseRevisionId = null);

internal enum MissionRewardClaimStatus
{
    Completed,
    Replayed,
    Conflict,
    OperationInProgress,
    Failed
}

internal sealed record MissionRewardClaimResult(
    MissionRewardClaimStatus Status,
    string? ResponseJson,
    string? ErrorCode);

internal interface IMissionRewardClaimStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<IReadOnlySet<int>> ListClaimedMissionIdsAsync(
        long userId,
        CancellationToken cancellationToken);

    Task<MissionRewardClaimResult> ClaimAsync(
        MissionRewardClaimCommand command,
        Func<IReadOnlyList<int>, long, PlayerAssetBalances, string> responseFactory,
        CancellationToken cancellationToken);
}

internal static class MissionRewardClaimPolicy
{
    public const string OperationRoute = "mission/reward_gain";
    public const string MissionNotCompletedErrorCode = "mission_not_completed";
    public const string RewardUnavailableErrorCode = "mission_reward_unavailable";
    public const string AlreadyClaimedErrorCode = "mission_reward_already_claimed";
    public const string EventMissionUnavailableErrorCode = "event_mission_unavailable";

    public static IReadOnlyList<MissionRewardDefinition> Definitions { get; } =
        Array.AsReadOnly(
        [
            new MissionRewardDefinition(
                FirstNormalStageSettlementPolicy.VictoryMissionId,
                RewardType: 10,
                FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
                AssetId: 0,
                FirstNormalStageSettlementPolicy.VictoryMissionRewardAmount),
            new MissionRewardDefinition(
                FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionId,
                RewardType: 20,
                FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType,
                AssetId: 0,
                FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionRewardAmount),
            new MissionRewardDefinition(
                FirstNormalStageSettlementPolicy.FourSurvivorsMissionId,
                RewardType: 30,
                FirstNormalStageSettlementPolicy.ItemAssortmentType,
                FirstNormalStageSettlementPolicy.FourSurvivorsMissionRewardItemId,
                FirstNormalStageSettlementPolicy.FourSurvivorsMissionRewardAmount)
        ]);

    private static Event1PointMissionCatalog Event1Catalog { get; } =
        Event1PointMissionCatalog.Load();

    public static IReadOnlyList<MissionRewardDefinition> EventDefinitions { get; } =
        Array.AsReadOnly(
            Event1Catalog.Missions
                .Select(mission => new MissionRewardDefinition(
                    mission.MissionId,
                    mission.RewardType,
                    mission.RewardType,
                    mission.RewardId,
                    mission.RewardNumber,
                    MissionRewardSource.EventPoint,
                    mission.PointThreshold))
                .ToArray());

    private static IReadOnlyList<MissionRewardDefinition> AllDefinitions { get; } =
        Definitions.Concat(EventDefinitions).ToArray();

    private static IReadOnlyDictionary<int, int> DefinitionIndexes { get; } =
        AllDefinitions
            .Select((definition, index) => (definition.MissionId, index))
            .ToDictionary(value => value.MissionId, value => value.index);

    private static IReadOnlyDictionary<int, MissionRewardDefinition> DefinitionsById { get; } =
        AllDefinitions.ToDictionary(definition => definition.MissionId);

    public static void Validate(MissionRewardClaimCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UserId <= 0 ||
            command.MissionIds is not { Count: > 0 and <= 3 } ||
            command.MissionIds.Any(missionId => !DefinitionIndexes.ContainsKey(missionId)) ||
            command.MissionIds.Distinct().Count() != command.MissionIds.Count ||
            command.MissionIds
                .Select(missionId => DefinitionsById[missionId].Source)
                .Distinct()
                .Count() != 1 ||
            !MissionReleaseCatalog.IsSupported(command.MissionRevision) ||
            DefinitionsById[command.MissionIds[0]].Source == MissionRewardSource.EventPoint &&
            command.MissionIds.Count != 1 ||
            !PlayerOperationIdPolicy.IsValid(command.OperationId) ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128 ||
            command.RequestedAtUtc == default)
        {
            throw new ArgumentException(
                "Invalid mission reward claim command.",
                nameof(command));
        }
    }

    public static IReadOnlyList<int> NormalizeMissionIds(IEnumerable<int> missionIds)
    {
        ArgumentNullException.ThrowIfNull(missionIds);
        var normalized = missionIds.Distinct().ToArray();
        if (normalized.Length == 0 ||
            normalized.Any(missionId => !DefinitionIndexes.ContainsKey(missionId)))
        {
            throw new ArgumentException("Unknown mission ID.", nameof(missionIds));
        }

        Array.Sort(normalized, (left, right) =>
            DefinitionIndexes[left].CompareTo(DefinitionIndexes[right]));
        return normalized;
    }

    public static MissionRewardDefinition GetDefinition(int missionId) =>
        DefinitionsById.TryGetValue(missionId, out var definition)
            ? definition
            : throw new ArgumentOutOfRangeException(nameof(missionId));

    public static bool IsKnown(int missionId) => DefinitionsById.ContainsKey(missionId);

    public static MissionRewardSource GetSource(IReadOnlyList<int> missionIds)
    {
        ArgumentNullException.ThrowIfNull(missionIds);
        var normalized = NormalizeMissionIds(missionIds);
        var source = GetDefinition(normalized[0]).Source;
        if (normalized.Any(missionId => GetDefinition(missionId).Source != source))
        {
            throw new ArgumentException(
                "A mission reward request cannot mix mission sources.",
                nameof(missionIds));
        }

        return source;
    }

    public static string BuildRequestFingerprint(IReadOnlyList<int> normalizedMissionIds) =>
        string.Join(
            ",",
            normalizedMissionIds.Select(
                missionId => missionId.ToString(CultureInfo.InvariantCulture)));

    public static string BuildLegacyOperationId(string requestFingerprint) =>
        $"legacy-mission-reward:{Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(requestFingerprint)))
            .ToLowerInvariant()}";

    public static bool IsCompleted(
        BattleStageProgressState? stageProgress,
        IReadOnlyList<int> normalizedMissionIds)
    {
        if (stageProgress is null || !stageProgress.IsCleared)
        {
            return false;
        }

        foreach (var missionId in normalizedMissionIds)
        {
            var index = DefinitionIndexes[missionId];
            if ((stageProgress.MissionMask & (1 << index)) == 0)
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsEventPointCompleted(
        PlayerEventProgressState? eventProgress,
        IReadOnlyList<int> normalizedMissionIds)
    {
        if (eventProgress is null ||
            eventProgress.EventGroupId != Event1PointMissionCatalog.EventGroupId)
        {
            return false;
        }

        return normalizedMissionIds.All(missionId =>
        {
            var definition = GetDefinition(missionId);
            return definition.Source == MissionRewardSource.EventPoint &&
                eventProgress.TotalEventPoint >= definition.ProgressTarget;
        });
    }

    public static bool AreEventPrerequisitesSatisfied(
        IReadOnlySet<int> claimedMissionIds,
        IReadOnlyList<int> normalizedMissionIds)
    {
        ArgumentNullException.ThrowIfNull(claimedMissionIds);
        ArgumentNullException.ThrowIfNull(normalizedMissionIds);
        var available = claimedMissionIds.ToHashSet();
        foreach (var missionId in normalizedMissionIds)
        {
            if (!Event1Catalog.TryGetMission(missionId, out var mission) || mission is null ||
                mission.PrerequisiteMissionId is { } prerequisite &&
                !available.Contains(prerequisite))
            {
                return false;
            }

            available.Add(missionId);
        }

        return true;
    }
}
