using LostFlag.Server.Application;
using LostFlag.Server.Configuration;

namespace LostFlag.Server.Storage;

internal static class BattleStageCombatSnapshotPolicy
{
    public const string SchemaVersion = "lostflag-battle-stage-combat-snapshot/v1";
    public const string ResolvedOpeningStatus = "resolved_local_first_row";
    public const string UnresolvedOpeningStatus = "unresolved";
    public const string SkipStageIdsForbidden = "forbidden";
    public const string SkipStageIdsRequiredExact = "required_exact";
    public const string SkipStageIdsOptionalSubset = "optional_subset";

    public static BattleStageCombatSnapshot? ResolveMainline(
        int stageId,
        MainlineStageLedgerCatalog? catalog)
    {
        if (catalog is null ||
            !catalog.TryGetCompleteStage(stageId, out var stage) ||
            stage is null)
        {
            return null;
        }

        var snapshot = new BattleStageCombatSnapshot(
            SchemaVersion,
            MainlineStageLedgerCatalog.RevisionId,
            MainlineReleaseCatalog.Revision,
            catalog.SourceRevision.StagesMasterVersion,
            catalog.SourceRevision.StageMissionsMasterVersion,
            catalog.SourceRevision.EnemiesMasterVersion,
            catalog.SourceRevision.EnemyDecksSource,
            catalog.SourceRevision.StagesCsvSha256,
            catalog.SourceRevision.StageMissionsCsvSha256,
            catalog.SourceRevision.EnemiesCsvSha256,
            catalog.SourceRevision.EnemyDecksCsvSha256,
            stage.StageId,
            stage.StageType,
            stage.UseCost,
            stage.TimeLimit,
            stage.FieldWidth,
            stage.FieldBackgroundId,
            stage.GroundEffect,
            stage.SurprisePerformanceGroupId,
            stage.EnemyDeckId,
            ResolveEnemyOpening(stage),
            stage.WinCondition.ConditionType,
            stage.WinCondition.ConditionId,
            stage.DropBoxGroupId,
            stage.BgmPath,
            ResolveSkipStageIdsMode(stageId),
            Freeze(ResolveRequiredSkipStageIds(stageId)),
            Freeze(ResolveAllowedSkipStageIds(stageId)),
            Freeze(stage.EnemyDeck.Slots
                .Where(slot => slot.Enemy is not null)
                .Select(slot => new BattleEnemyCombatSnapshot(
                    slot.Slot,
                    slot.EnemyId,
                    slot.Enemy!.EnemyUnitId,
                    slot.Enemy.EnemyLevel,
                    slot.Enemy.EnemySkillGroupId,
                    Freeze(slot.Enemy.WeaknessAttributes),
                    slot.Enemy.BossId))),
            Freeze(stage.StageMissions
                .Where(slot => slot.Mission is not null)
                .Select(slot => new BattleStageMissionCombatSnapshot(
                    slot.Slot,
                    slot.MissionId,
                    slot.Mission!.ConditionType,
                    slot.Mission.ConditionId,
                    slot.Mission.ConditionValue,
                    slot.Mission.RewardType,
                    slot.Mission.RewardId,
                    slot.Mission.RewardNum))),
            new BattleStageRewardRuleSnapshot(
                stage.StageMissionCompleteReward.RewardType,
                stage.StageMissionCompleteReward.RewardId,
                stage.StageMissionCompleteReward.RewardNum));

        if (!IsComplete(snapshot, stageId))
        {
            throw new InvalidOperationException(
                $"Mainline stage {stageId} produced an incomplete combat snapshot.");
        }

        return snapshot;
    }

    public static int EvaluateMissionMask(
        BattleStageCombatSnapshot snapshot,
        int survivorCount)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!IsComplete(snapshot, snapshot.StageId))
        {
            throw new ArgumentOutOfRangeException(nameof(snapshot));
        }

        if (survivorCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(survivorCount));
        }

        var missionMask = 0;
        foreach (var mission in snapshot.Missions.OrderBy(mission => mission.Slot))
        {
            var completed = (mission.ConditionType, mission.ConditionId) switch
            {
                (1, 0) when mission.ConditionValue == 1 => true,
                (2, 0) when mission.ConditionValue > 0 =>
                    survivorCount >= mission.ConditionValue,
                _ => throw new InvalidOperationException(
                    $"Stage {snapshot.StageId} has an unsupported mission condition " +
                    $"{mission.ConditionType}/{mission.ConditionId}/{mission.ConditionValue}.")
            };
            if (completed)
            {
                missionMask |= 1 << (mission.Slot - 1);
            }
        }

        if ((missionMask & FirstNormalStageSettlementPolicy.VerifiedVictoryMissionMask) == 0)
        {
            throw new InvalidOperationException(
                $"Stage {snapshot.StageId} did not produce a victory mission.");
        }

        return missionMask;
    }

    private static string ResolveSkipStageIdsMode(int stageId) =>
        stageId switch
        {
            FirstNormalStageSettlementPolicy.StageId => SkipStageIdsForbidden,
            QuestOptions.SecondNormalStageId => SkipStageIdsRequiredExact,
            _ => SkipStageIdsOptionalSubset
        };

    private static IEnumerable<int> ResolveRequiredSkipStageIds(int stageId) =>
        stageId == QuestOptions.SecondNormalStageId
            ? [FirstNormalStageSettlementPolicy.StageId]
            : [];

    /// <summary>
    /// A clear may report the earlier stages of its own difficulty tier as batch-cleared,
    /// so the frozen allowance is the prerequisite closure plus every published stage the
    /// area-batch unlock lets the client co-clear. Kept ordered and distinct because the
    /// snapshot contract asserts both.
    /// </summary>
    private static IEnumerable<int> ResolveAllowedSkipStageIds(int stageId)
    {
        var allowed = new HashSet<int>(
            MainlineReleaseCatalog.GetPrerequisiteStageIds(stageId));
        allowed.UnionWith(MainlineReleaseCatalog.GetBatchClearableStageIds(stageId));
        return allowed.Order();
    }

    private static BattleEnemyOpeningCombatSnapshot? ResolveEnemyOpening(
        MainlineStageLedgerStage stage)
    {
        var position = stage.EnemyDeck.ProloguePerformancePos;
        var groupId = stage.EnemyDeck.ProloguePerformanceGroupId;
        if (position == 0 && groupId == 0)
        {
            return null;
        }

        var enemy = stage.EnemyDeck.Slots
            .SingleOrDefault(slot => slot.Slot == position)?.Enemy
            ?? throw new InvalidOperationException(
                $"Mainline stage {stage.StageId} has an opening without an enemy at position {position}.");
        if (RecoveredBattlePrologueCatalog.TryGetEnemyPerformance(
                stage.StageId,
                out var resolvedPosition,
                out var unitId,
                out var performanceId))
        {
            if (resolvedPosition != position || unitId != enemy.EnemyUnitId)
            {
                throw new InvalidOperationException(
                    $"Mainline stage {stage.StageId} has conflicting enemy opening evidence.");
            }

            return new BattleEnemyOpeningCombatSnapshot(
                position,
                unitId,
                groupId,
                performanceId,
                ResolvedOpeningStatus,
                nameof(RecoveredBattlePrologueCatalog));
        }

        return new BattleEnemyOpeningCombatSnapshot(
            position,
            enemy.EnemyUnitId,
            groupId,
            PerformanceId: null,
            UnresolvedOpeningStatus,
            MainlineStageLedgerCatalog.RevisionId);
    }

    public static bool IsComplete(BattleStageCombatSnapshot? snapshot, int stageId)
    {
        if (snapshot is null ||
            !string.Equals(snapshot.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(snapshot.RevisionId) ||
            snapshot.RevisionId.Length > 160 ||
            !MainlineReleaseCatalog.PublishesStage(snapshot.MainlineRevision, stageId) ||
            string.IsNullOrWhiteSpace(snapshot.StageMasterRevision) ||
            string.IsNullOrWhiteSpace(snapshot.StageMissionMasterRevision) ||
            string.IsNullOrWhiteSpace(snapshot.EnemyMasterRevision) ||
            string.IsNullOrWhiteSpace(snapshot.EnemyDeckSource) ||
            !IsSha256(snapshot.StagesSourceHash) ||
            !IsSha256(snapshot.StageMissionsSourceHash) ||
            !IsSha256(snapshot.EnemiesSourceHash) ||
            !IsSha256(snapshot.EnemyDecksSourceHash) ||
            snapshot.StageId != stageId ||
            snapshot.StageType <= 0 ||
            snapshot.UseCost < 0 ||
            snapshot.TimeLimitSeconds <= 0 ||
            snapshot.FieldWidth <= 0 ||
            snapshot.FieldBackgroundId <= 0 ||
            snapshot.GroundEffectId < 0 ||
            snapshot.EnemyDeckId <= 0 ||
            snapshot.WinConditionType <= 0 ||
            snapshot.DropBoxGroupId < 0 ||
            string.IsNullOrWhiteSpace(snapshot.BgmPath) ||
            snapshot.RequiredSkipStageIds is null ||
            snapshot.AllowedSkipStageIds is null ||
            snapshot.Enemies is not { Count: > 0 } ||
            snapshot.Missions is not { Count: 3 } ||
            snapshot.AllMissionsReward is null)
        {
            return false;
        }

        if (snapshot.SkipStageIdsMode switch
        {
            SkipStageIdsForbidden => snapshot.RequiredSkipStageIds.Count != 0,
            SkipStageIdsRequiredExact => snapshot.RequiredSkipStageIds.Count == 0,
            SkipStageIdsOptionalSubset => snapshot.RequiredSkipStageIds.Count != 0,
            _ => true
        })
        {
            return false;
        }

        if (!snapshot.RequiredSkipStageIds.SequenceEqual(
                snapshot.RequiredSkipStageIds.Distinct().Order()) ||
            snapshot.RequiredSkipStageIds.Any(value =>
                value <= 0 ||
                !snapshot.AllowedSkipStageIds.Contains(value)))
        {
            return false;
        }

        if (snapshot.EnemyOpening is not null &&
            (snapshot.EnemyOpening.Position is < 1 or > 9 ||
             snapshot.EnemyOpening.UnitId <= 0 ||
             snapshot.EnemyOpening.GroupId <= 0 ||
             string.IsNullOrWhiteSpace(snapshot.EnemyOpening.Source) ||
             snapshot.EnemyOpening.Status switch
             {
                 ResolvedOpeningStatus => snapshot.EnemyOpening.PerformanceId is null or <= 0,
                 UnresolvedOpeningStatus => snapshot.EnemyOpening.PerformanceId is not null,
                 _ => true
             }))
        {
            return false;
        }

        if (!snapshot.AllowedSkipStageIds.SequenceEqual(
                snapshot.AllowedSkipStageIds.Distinct().Order()) ||
            snapshot.AllowedSkipStageIds.Any(value => value <= 0 || value == stageId))
        {
            return false;
        }

        var enemyPositions = new HashSet<int>();
        foreach (var enemy in snapshot.Enemies)
        {
            if (enemy.Position is < 1 or > 9 ||
                !enemyPositions.Add(enemy.Position) ||
                enemy.EnemyId <= 0 ||
                enemy.EnemyUnitId <= 0 ||
                enemy.Level <= 0 ||
                enemy.SkillGroupId < 0 ||
                enemy.BossId < 0 ||
                enemy.WeaknessAttributes is not { Count: 4 } ||
                enemy.WeaknessAttributes.Any(value => value < 0))
            {
                return false;
            }
        }

        var missionSlots = new HashSet<int>();
        foreach (var mission in snapshot.Missions)
        {
            if (mission.Slot is < 1 or > 3 ||
                !missionSlots.Add(mission.Slot) ||
                mission.MissionId <= 0 ||
                mission.ConditionType <= 0 ||
                mission.ConditionId < 0 ||
                mission.ConditionValue < 0 ||
                mission.RewardType < 0 ||
                mission.RewardId < 0 ||
                mission.RewardAmount < 0)
            {
                return false;
            }
        }

        return snapshot.AllMissionsReward.RewardType >= 0 &&
               snapshot.AllMissionsReward.RewardId >= 0 &&
               snapshot.AllMissionsReward.RewardAmount >= 0;
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static IReadOnlyList<T> Freeze<T>(IEnumerable<T> values) =>
        Array.AsReadOnly(values.ToArray());

    public static BattleStageCombatSnapshot Clone(BattleStageCombatSnapshot snapshot) =>
        snapshot with
        {
            RequiredSkipStageIds = Freeze(snapshot.RequiredSkipStageIds),
            AllowedSkipStageIds = Freeze(snapshot.AllowedSkipStageIds),
            Enemies = Freeze(snapshot.Enemies
                .Select(enemy => enemy with
                {
                    WeaknessAttributes = Freeze(enemy.WeaknessAttributes)
                })),
            EnemyOpening = snapshot.EnemyOpening is null
                ? null
                : snapshot.EnemyOpening with { },
            Missions = Freeze(snapshot.Missions.Select(mission => mission with { })),
            AllMissionsReward = snapshot.AllMissionsReward with { }
        };
}

internal sealed record BattleStageCombatSnapshot(
    string SchemaVersion,
    string RevisionId,
    string MainlineRevision,
    string StageMasterRevision,
    string StageMissionMasterRevision,
    string EnemyMasterRevision,
    string EnemyDeckSource,
    string StagesSourceHash,
    string StageMissionsSourceHash,
    string EnemiesSourceHash,
    string EnemyDecksSourceHash,
    int StageId,
    int StageType,
    int UseCost,
    int TimeLimitSeconds,
    int FieldWidth,
    int FieldBackgroundId,
    int GroundEffectId,
    int SurprisePerformanceGroupId,
    int EnemyDeckId,
    BattleEnemyOpeningCombatSnapshot? EnemyOpening,
    int WinConditionType,
    int WinConditionId,
    int DropBoxGroupId,
    string BgmPath,
    string SkipStageIdsMode,
    IReadOnlyList<int> RequiredSkipStageIds,
    IReadOnlyList<int> AllowedSkipStageIds,
    IReadOnlyList<BattleEnemyCombatSnapshot> Enemies,
    IReadOnlyList<BattleStageMissionCombatSnapshot> Missions,
    BattleStageRewardRuleSnapshot AllMissionsReward);

internal sealed record BattleEnemyOpeningCombatSnapshot(
    int Position,
    int UnitId,
    int GroupId,
    int? PerformanceId,
    string Status,
    string Source);

internal sealed record BattleEnemyCombatSnapshot(
    int Position,
    int EnemyId,
    int EnemyUnitId,
    int Level,
    int SkillGroupId,
    IReadOnlyList<int> WeaknessAttributes,
    int BossId);

internal sealed record BattleStageMissionCombatSnapshot(
    int Slot,
    int MissionId,
    int ConditionType,
    int ConditionId,
    int ConditionValue,
    int RewardType,
    int RewardId,
    int RewardAmount);

internal sealed record BattleStageRewardRuleSnapshot(
    int RewardType,
    int RewardId,
    int RewardAmount);
