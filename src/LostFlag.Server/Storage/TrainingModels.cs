using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

public sealed record TrainingCategoryStatusState(
    int CategoryId,
    int RemainingCount,
    DateOnly BusinessDate);

public sealed record TrainingStageProgressState(
    int StageId,
    bool IsOpened,
    bool IsCleared,
    int ClearCount,
    int MissionMask);

public sealed record TrainingProjectionState(
    IReadOnlyList<TrainingCategoryStatusState> Categories,
    IReadOnlyList<TrainingStageProgressState> Stages);

public sealed record TrainingDeckPosition(int Position, int UnitId)
{
    public int? ExperienceBasisPoints { get; init; }
    public bool IsMercenary { get; init; }
}

internal sealed record TrainingEnemyResult(int Position, long Hp);

public interface ITrainingReadStore
{
    Task<TrainingProjectionState> GetProjectionAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<TrainingDeckPosition>> GetLastClearDeckAsync(
        long userId,
        int stageId,
        CancellationToken cancellationToken);
}

internal static class TrainingReleaseCatalog
{
    public const string UnpublishedRevision = "training-unpublished/v1";
    public const string Revision = "training-category4-740/v1";

    public static bool IsCurrent(string? revision) =>
        string.Equals(revision, Revision, StringComparison.Ordinal);

    public static bool IsKnown(string? revision) =>
        string.Equals(revision, UnpublishedRevision, StringComparison.Ordinal) ||
        IsCurrent(revision);

    public static bool PublishesStage(string? revision, int stageId) =>
        IsCurrent(revision) && TrainingContentCatalog.TryGetStage(stageId, out _);
}

internal static class TrainingContentCatalog
{
    public const string RewardComponentRevision = "training-category4-rewards-740/v3";
    public const int CategoryId = 4;
    public const int DummyStageId = 404;
    public const int BaseDailyLimit = 3;
    public const int RecoveryItemId = 30_000_007;
    public const int CompleteMissionMask = 0b111;
    public const int MaximumSkipCount = 10;
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromHours(2);

    // Official stage_missions rows bound to every category-4 training stage by
    // training_stages.csv (stage_mission_id_1..3 = 1011/1012/1013):
    //   1011 勝利            -> 1002 無料石 x20
    //   1012 3体以上生存      -> 1101 ゼン x5000
    //   1013 4体以上生存      -> 2201 スキップチケット(30000006) x5
    // and stage_mission_complete_reward_* = 1002 無料石 x30 once all three are met.
    public const int VictoryMissionId = 1011;
    public const int ThreeSurvivorsMissionId = 1012;
    public const int FourSurvivorsMissionId = 1013;
    public const int VictoryMissionRewardAmount = 20;
    public const int ThreeSurvivorsMissionRewardAmount = 5_000;
    public const int FourSurvivorsMissionRewardItemId = 30_000_006;
    public const int FourSurvivorsMissionRewardAmount = 5;

    // RewardTypeID values the client uses to slot each settlement line into the result panel.
    public const int MissionRewardType1 = 10;
    public const int MissionRewardType2 = 20;
    public const int MissionRewardType3 = 30;
    public const int CompleteRewardType = 40;
    public const int DropRewardType = 50;

    private sealed record StageData(int StageId, int? PrerequisiteStageId, int[] EnemyPositions,
        int ItemId, int OrdinaryCoin, int SkillPoints);
    private static IReadOnlyDictionary<int, TrainingStageDefinition> BuildStages()
    {
        var rows = CatalogInput.Read<StageData[]>("training-stages");
        var byId = rows.ToDictionary(x => x.StageId, x => CreateStage(x.StageId, x.PrerequisiteStageId,
            x.EnemyPositions, x.ItemId, x.OrdinaryCoin, x.SkillPoints));
        byId.Add(DummyStageId, new(DummyStageId, CategoryId, null, [2], [], 0) { IsPractice = true });
        return byId;
    }
    private static readonly IReadOnlyDictionary<int, TrainingStageDefinition> ByStageId = BuildStages();

    public static IReadOnlyList<TrainingStageDefinition> Stages { get; } =
        ByStageId.Values.OrderBy(stage => stage.StageId).ToArray();

    public static bool TryGetStage(int stageId, out TrainingStageDefinition? stage) =>
        ByStageId.TryGetValue(stageId, out stage);

    public static TrainingStageDefinition RequireStage(int stageId) =>
        TryGetStage(stageId, out var stage) && stage is not null
            ? stage
            : throw new TrainingStateException(
                "training_stage_unavailable",
                "该演习关卡暂未开放。");

    public static int GetRemainingCount(int usedCount, int recoveryCount)
    {
        if (usedCount < 0 || recoveryCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(usedCount));
        }

        return Math.Max(0, checked(BaseDailyLimit + recoveryCount - usedCount));
    }

    // Training stages are scored by the same three official missions as quest stages
    // (victory / >=3 survivors / >=4 survivors), so both share one evaluation rule.
    public static int EvaluateMissionMask(int survivorCount) =>
        FirstNormalStageSettlementPolicy.EvaluateMissionMask(survivorCount);

    // Single source of truth for the settlement panel: every line carries both the asset
    // mutation and the RewardTypeID the client needs to render it. BuildRewardMutations
    // derives from this, so the panel can never disagree with what was actually granted.
    public static IReadOnlyList<TrainingRewardLine> BuildRewardLines(
        TrainingStageDefinition stage,
        int clearCount,
        int newlyCompletedMissionMask,
        bool allMissionsNewlyCompleted)
    {
        if (clearCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(clearCount));
        }

        if (stage.IsPractice) return [];

        var lines = stage.Rewards
            .Select(reward => new TrainingRewardLine(
                reward.AssortmentType,
                reward.AssetId,
                checked((long)reward.Amount * clearCount),
                reward.RewardType))
            .ToList();
        lines.AddRange((stage.AdditionalSkillRewards ?? []).Select(reward =>
            new TrainingRewardLine(reward.AssortmentType, reward.AssetId, reward.Amount, 70)));

        if ((newlyCompletedMissionMask & 1) != 0)
        {
            lines.Add(new TrainingRewardLine(
                FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
                0,
                VictoryMissionRewardAmount,
                MissionRewardType1));
        }

        if ((newlyCompletedMissionMask & (1 << 1)) != 0)
        {
            lines.Add(new TrainingRewardLine(
                FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType,
                0,
                ThreeSurvivorsMissionRewardAmount,
                MissionRewardType2));
        }

        if ((newlyCompletedMissionMask & (1 << 2)) != 0)
        {
            lines.Add(new TrainingRewardLine(
                FirstNormalStageSettlementPolicy.ItemAssortmentType,
                FourSurvivorsMissionRewardItemId,
                FourSurvivorsMissionRewardAmount,
                MissionRewardType3));
        }

        if (allMissionsNewlyCompleted)
        {
            lines.Add(new TrainingRewardLine(
                FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
                0,
                stage.AllMissionsRewardAmount,
                CompleteRewardType));
        }

        return lines;
    }

    // The panel shows a drop line and a mission line separately even when both pay the same
    // currency, but an asset transaction may carry each (assortment, asset) pair only once --
    // so the lines are coalesced here while keeping first-appearance order.
    public static IReadOnlyList<PlayerAssetMutation> BuildRewardMutations(
        TrainingStageDefinition stage,
        int clearCount,
        int newlyCompletedMissionMask,
        bool allMissionsNewlyCompleted) =>
        BuildRewardLines(stage, clearCount, newlyCompletedMissionMask, allMissionsNewlyCompleted)
            .GroupBy(line => (line.AssortmentType, line.AssetId))
            .Select(group => new PlayerAssetMutation(
                group.Key.AssortmentType,
                group.Key.AssetId,
                group.Sum(line => line.Amount)))
            .ToArray();

    private static TrainingStageDefinition CreateStage(
        int stageId,
        int? prerequisiteStageId,
        IReadOnlyList<int> enemyPositions,
        int itemId,
        int ordinaryCoin,
        int skillPoints) =>
        new(
            stageId,
            CategoryId,
            prerequisiteStageId,
            enemyPositions,
            // All three come out of the stage's official drop_box_group, so all three are
            // REWARD_DROP -- the coin and skill point lines used to carry RewardType 0, which
            // made the projection drop them from the panel even though they were granted.
            [
                new TrainingAssetReward(
                    FirstNormalStageSettlementPolicy.ItemAssortmentType,
                    itemId,
                    3,
                    DropRewardType),
                new TrainingAssetReward(
                    FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType,
                    0,
                    ordinaryCoin,
                    DropRewardType),
                new TrainingAssetReward(
                    FirstNormalStageSettlementPolicy.SkillPointAssortmentType,
                    0,
                    skillPoints,
                    DropRewardType)
            ],
            AllMissionsRewardAmount: 30)
        {
            UserExperience = stageId switch { 401 => 660, 402 => 1080, 403 => 1600, _ => 0 },
            UnitExperience = 30
        };
}

internal sealed record TrainingAssetReward(
    int AssortmentType,
    long AssetId,
    int Amount,
    int RewardType);

internal sealed record TrainingRewardLine(
    int AssortmentType,
    long AssetId,
    long Amount,
    int RewardType);

internal sealed record TrainingStageDefinition(
    int StageId,
    int CategoryId,
    int? PrerequisiteStageId,
    IReadOnlyList<int> EnemyPositions,
    IReadOnlyList<TrainingAssetReward> Rewards,
    int AllMissionsRewardAmount)
{
    public IReadOnlyList<TrainingAssetReward>? AdditionalSkillRewards { get; init; }
    public bool IsPractice { get; init; }

    // Missing fields in pre-fix frozen tickets retain their original zero EXP.
    public int UserExperience { get; init; }
    public int UnitExperience { get; init; }
}

internal sealed record TrainingTicketState(
    Guid TicketId,
    long UserId,
    string SessionId,
    int CategoryId,
    int StageId,
    IReadOnlyList<TrainingDeckPosition> Deck,
    string RequestFingerprint,
    DateTimeOffset StartedAtUtc,
    DateOnly BusinessDate,
    string TrainingRevision,
    string RewardRevision,
    Guid? ContentReleaseRevisionId,
    bool IsCompleted,
    bool IsExpired,
    string? CompletedRequestFingerprint,
    string? CompletedResponseJson)
{
    public TrainingStageDefinition? FrozenStage { get; init; }
}

internal sealed record TrainingStartCommand(
    long UserId,
    string SessionId,
    int CategoryId,
    int StageId,
    IReadOnlyList<TrainingDeckPosition> Deck,
    string RequestFingerprint,
    DateTimeOffset StartedAtUtc,
    string TrainingRevision,
    string RewardRevision,
    Guid? ContentReleaseRevisionId)
{
    public bool AdditionalRewardSlot { get; init; }
}

internal sealed record TrainingStartResult(
    TrainingTicketState Ticket,
    TrainingCategoryStatusState Status,
    bool Replayed);

internal sealed record TrainingFinishCommand(
    long UserId,
    string SessionId,
    string RequestFingerprint,
    string? OperationId,
    bool IsVictory,
    int ElapsedSeconds,
    IReadOnlyList<TrainingEnemyResult> Enemies,
    int SurvivorCount,
    DateTimeOffset FinishedAtUtc,
    Func<TrainingSettlementOutcome, string> ResponseFactory)
{
    public PlayerRecord? PlayerSnapshot { get; init; }
}

internal sealed record TrainingSkipCommand(
    long UserId,
    int StageId,
    int SkipCount,
    string RequestFingerprint,
    string OperationId,
    DateTimeOffset SkippedAtUtc,
    string TrainingRevision,
    string RewardRevision,
    Guid? ContentReleaseRevisionId,
    Func<TrainingSettlementOutcome, string> ResponseFactory,
    bool IsLegacyOperation = false)
{
    public bool AdditionalRewardSlot { get; init; }
    public PlayerRecord? PlayerSnapshot { get; init; }
}

internal sealed record TrainingRecoveryCommand(
    long UserId,
    int CategoryId,
    int UseCount,
    string RequestFingerprint,
    string OperationId,
    DateTimeOffset RecoveredAtUtc,
    Func<TrainingRecoveryOutcome, string> ResponseFactory,
    bool IsLegacyOperation = false);

internal sealed record TrainingSettlementOutcome(
    TrainingStageDefinition Stage,
    int ClearCount,
    bool IsVictory,
    bool IsFirstClear,
    TrainingCategoryStatusState Status,
    TrainingStageProgressState BeforeProgress,
    TrainingStageProgressState AfterProgress,
    PlayerAssetBalances BeforeAssets,
    PlayerAssetBalances AfterAssets,
    IReadOnlyList<PlayerAssetMutation> GrantedAssets,
    IReadOnlyList<int> ReleasedTrainingIds)
{
    public BattleGrowthSettlement? Growth { get; init; }
    public BattleStaminaState? BeforeStamina { get; init; }
}

internal sealed record TrainingRecoveryOutcome(
    TrainingCategoryStatusState Status,
    PlayerAssetBalances BeforeAssets,
    PlayerAssetBalances AfterAssets);

internal sealed record TrainingOperationResult(
    string ResponseJson,
    bool Replayed);

internal interface ITrainingStore : ITrainingReadStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<TrainingStartResult> StartAsync(
        TrainingStartCommand command,
        CancellationToken cancellationToken);

    Task<TrainingOperationResult> FinishAsync(
        TrainingFinishCommand command,
        CancellationToken cancellationToken);

    Task<TrainingOperationResult> SkipAsync(
        TrainingSkipCommand command,
        CancellationToken cancellationToken);

    Task<TrainingOperationResult> RecoverAsync(
        TrainingRecoveryCommand command,
        CancellationToken cancellationToken);
}

internal sealed class TrainingStateException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal static class TrainingOperationPolicy
{
    public const string FinishRoute = "training_finish";
    public const string SkipRoute = "training_skip";
    public const string RecoveryRoute = "training_limit_recovery";

    public static readonly TimeSpan LegacyReplayWindow = TimeSpan.FromSeconds(15);

    public static string RequireOperationId(string? operationId, string legacyIdentity)
    {
        var value = NormalizeExplicitOperationId(operationId) ?? legacyIdentity;

        if (!PlayerOperationIdPolicy.IsValid(value))
        {
            throw new TrainingStateException(
                "invalid_training_operation_id",
                "演习操作标识无效，请重新操作。");
        }

        return value;
    }

    public static string RequireOperationId(string? operationId) =>
        RequireOperationId(operationId, string.Empty);

    public static string? NormalizeExplicitOperationId(string? operationId)
    {
        var value = operationId?.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!PlayerOperationIdPolicy.IsValid(value))
        {
            throw new TrainingStateException(
                "invalid_training_operation_id",
                "演习操作标识无效，请重新操作。");
        }

        return value;
    }

    public static string BuildLegacyFinishId(Guid ticketId) =>
        FormattableString.Invariant($"legacy-training-finish:{ticketId:D}");

    public static string BuildLegacyOperationId(string route) =>
        $"legacy-{route}:{Guid.NewGuid():N}";

    public static void ValidateVictoryEvidence(
        TrainingStageDefinition stage,
        TrainingFinishCommand command)
    {
        if (command.ElapsedSeconds is < 0 or > 7_200)
        {
            throw new TrainingStateException(
                "invalid_training_finish_time",
                "演习战斗时间无效。");
        }

        if (!command.IsVictory)
        {
            return;
        }

        var expected = stage.EnemyPositions.Order().ToArray();
        var actual = command.Enemies
            .Where(enemy => enemy.Hp == 0)
            .Select(enemy => enemy.Position)
            .Order()
            .ToArray();
        if (command.Enemies.Count != expected.Length ||
            command.Enemies.Any(enemy => enemy.Hp != 0) ||
            !actual.SequenceEqual(expected))
        {
            throw new TrainingStateException(
                "invalid_training_finish_enemies",
                "演习战斗结果与开战关卡不一致。");
        }
    }
}
