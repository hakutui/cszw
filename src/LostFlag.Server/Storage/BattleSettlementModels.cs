using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal static class FirstNormalStageSettlementPolicy
{
    public const int VerifiedVictoryMissionMask = 1;
    public const string RewardComponentRevision = "battle-q101/v1";
    public const int StageId = 110110101;
    public const int StaminaCost = 6;
    public const int StagePlayerExperience = 24;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 24;
    public const int SkillPoints = 24;
    public const int MaxStamina = 40;

    public const int VictoryMissionId = 20011;
    public const int ThreeSurvivorsMissionId = 20012;
    public const int FourSurvivorsMissionId = 20013;

    public const int UserExperienceAssortmentType = 1301;
    public const int UnitExperienceAssortmentType = 1302;
    public const int SkillPointAssortmentType = 3201;
    public const int FreePreciousCoinAssortmentType = 1002;
    public const int OrdinaryCoinAssortmentType = 1101;
    public const int ItemAssortmentType = 2201;

    public const int VictoryMissionRewardAmount = 20;
    public const int ThreeSurvivorsMissionRewardAmount = 5000;
    public const int FourSurvivorsMissionRewardItemId = 30000006;
    public const int FourSurvivorsMissionRewardAmount = 5;
    public const int AllMissionsRewardAmount = 30;

    public static int EvaluateMissionMask(int survivorCount)
    {
        var mask = VerifiedVictoryMissionMask;
        if (survivorCount >= 3)
        {
            mask |= 1 << 1;
        }

        if (survivorCount >= 4)
        {
            mask |= 1 << 2;
        }

        return mask;
    }

    /// <summary>
    /// The client parses every entry of <c>stage_mission_statuses</c> into its
    /// <c>StageMissionStatus</c> enum, which is encoded NotAchieved=0 / Achieved=50 /
    /// Received=90 — not 0/1. Sending "1" left the stage looking unachieved no matter
    /// how the battle ended, which is why cleared stages showed no stars.
    /// Received=90 only marks that the mission reward was collected; the stage select
    /// screen renders 50 and 90 identically, and collecting happens over
    /// <c>/mission/reward_gain</c>, so achievement is all this projection reports.
    /// </summary>
    public const string MissionNotAchievedStatus = "0";

    public const string MissionAchievedStatus = "50";

    public static IReadOnlyList<string> ToMissionStatuses(int missionMask) =>
        [
            (missionMask & 1) != 0 ? MissionAchievedStatus : MissionNotAchievedStatus,
            (missionMask & (1 << 1)) != 0 ? MissionAchievedStatus : MissionNotAchievedStatus,
            (missionMask & (1 << 2)) != 0 ? MissionAchievedStatus : MissionNotAchievedStatus
        ];
}

internal static class SecondNormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q102-master-740/v1";
    public const int StageId = 110110102;
    public const int StagePlayerExperience = 24;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 24;
    public const int SkillPoints = 24;
}

internal static class ThirdNormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q103-master-740/v1";
    public const int StageId = 110110103;
    public const int StagePlayerExperience = 24;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 24;
    public const int SkillPoints = 24;
}

internal static class FourthNormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q104-master-740/v1";
    public const int StageId = 110110104;
    public const int StaminaCost = 7;
    public const int StagePlayerExperience = 28;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 28;
    public const int SkillPoints = 28;
}

internal static class FifthNormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q105-master-740/v1";
    public const int StageId = 110110105;
    public const int StaminaCost = 7;
    public const int StagePlayerExperience = 28;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 28;
    public const int SkillPoints = 28;
}

internal static class SixthNormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q106-master-740/v1";
    public const int StageId = 110110106;
    public const int StaminaCost = 8;
    public const int StagePlayerExperience = 32;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 32;
    public const int SkillPoints = 32;
}

internal static class SeventhNormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q107-master-740/v1";
    public const int StageId = 110110107;
    public const int StaminaCost = 8;
    public const int StagePlayerExperience = 32;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 32;
    public const int SkillPoints = 32;
}

internal static class EighthNormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q108-master-740/v1";
    public const int StageId = 110110108;
    public const int StaminaCost = 9;
    public const int StagePlayerExperience = 36;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 36;
    public const int SkillPoints = 36;
}

internal static class NinthNormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q201-master-740/v1";
    public const int StageId = 110110201;
    public const int StaminaCost = 9;
    public const int StagePlayerExperience = 40;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 40;
    public const int SkillPoints = 40;
}

internal static class TenthNormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q202-master-740/v1";
    public const int StageId = 110110202;
    public const int StaminaCost = 10;
    public const int StagePlayerExperience = 45;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 45;
    public const int SkillPoints = 45;
}

internal static class EleventhNormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q203-master-740/v1";
    public const int StageId = 110110203;
    public const int StaminaCost = 10;
    public const int StagePlayerExperience = 45;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 45;
    public const int SkillPoints = 45;
}

internal static class Q205NormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q205-master-740/v1";
    public const int StageId = 110110205;
    public const int StaminaCost = 11;
    public const int StagePlayerExperience = 49;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 49;
    public const int SkillPoints = 49;
}

internal static class Q206NormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q206-master-740/v1";
    public const int StageId = 110110206;
    public const int StaminaCost = 11;
    public const int StagePlayerExperience = 49;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 49;
    public const int SkillPoints = 49;
}

internal static class Q207NormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q207-master-740/v1";
    public const int StageId = 110110207;
    public const int StaminaCost = 11;
    public const int StagePlayerExperience = 49;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 49;
    public const int SkillPoints = 49;
}

internal static class Q208NormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q208-master-740/v1";
    public const int StageId = 110110208;
    public const int StaminaCost = 12;
    public const int StagePlayerExperience = 54;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 54;
    public const int SkillPoints = 54;
}

internal static class Q301NormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q301-master-740/v1";
    public const int StageId = 110110301;
    public const int StaminaCost = 12;
    public const int StagePlayerExperience = 60;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 60;
    public const int SkillPoints = 60;
}

internal static class Q302NormalStageSettlementPolicy
{
    public const string RewardComponentRevision = "battle-q302-master-740/v1";
    public const int StageId = 110110302;
    public const int StaminaCost = 12;
    public const int StagePlayerExperience = 60;
    public const int FirstClearPlayerExperience = 1000;
    public const int UnitExperience = 60;
    public const int SkillPoints = 60;
}

internal static class BattleSettlementStagePolicy
{
    public const string EventRewardComponentRevision = "battle-event-master/v2";
    public const string MainlineLedgerBatchRewardComponentRevision =
        "battle-mainline-ledger-batch-740/v19";
    public const int SecondNormalStageId = 110110102;
    public const int ThirdNormalStageId = 110110103;
    public const int FourthNormalStageId = 110110104;
    public const int FifthNormalStageId = 110110105;
    public const int SixthNormalStageId = 110110106;
    public const int SeventhNormalStageId = 110110107;
    public const int EighthNormalStageId = 110110108;
    public const int NinthNormalStageId = 110110201;
    public const int TenthNormalStageId = 110110202;
    public const int EleventhNormalStageId = 110110203;
    public const int Q205NormalStageId = 110110205;
    public const int Q206NormalStageId = 110110206;
    public const int Q207NormalStageId = 110110207;
    public const int Q208NormalStageId = 110110208;
    public const int Q301NormalStageId = 110110301;
    public const int Q302NormalStageId = 110110302;
    // The native three-mission slice is currently evidenced only for this
    // recovered event stage. Other event stages remain victory-only.
    public const int FirstEventStageId = 5001101;
    public static bool IsSupported(
        int stageId,
        MainlineStageLedgerCatalog? mainlineStageLedger = null) =>
        IsNormalStage(stageId) &&
            (mainlineStageLedger is null ||
             mainlineStageLedger.TryGetCompleteStage(stageId, out _)) ||
        IsRecoveredEventStage(stageId);

    public static bool IsEventStage(int stageId) => IsRecoveredEventStage(stageId);

    // All 54 recovered event stages carry the same official mission rows as the mainline
    // (20011 victory / 20012 >=3 survivors / 20013 >=4 survivors), so every event stage is
    // scored from the survivor count -- not just the first one.
    public static int ResolveEventMissionMaskWithoutCombatSnapshot(
        int stageId,
        int survivorCount) =>
        FirstNormalStageSettlementPolicy.EvaluateMissionMask(survivorCount);

    public static int GetNormalStaminaCost(
        int stageId,
        bool isCleared,
        MainlineStageLedgerCatalog? mainlineStageLedger = null)
    {
        if (!IsNormalStage(stageId))
        {
            throw new ArgumentOutOfRangeException(nameof(stageId));
        }

        if (!isCleared)
        {
            return 0;
        }

        if (mainlineStageLedger is not null &&
            mainlineStageLedger.TryGetCompleteStage(stageId, out var ledgerStage) &&
            ledgerStage is not null)
        {
            return ledgerStage.UseCost;
        }

        return stageId switch
        {
            FourthNormalStageId => FourthNormalStageSettlementPolicy.StaminaCost,
            FifthNormalStageId => FifthNormalStageSettlementPolicy.StaminaCost,
            SixthNormalStageId => SixthNormalStageSettlementPolicy.StaminaCost,
            SeventhNormalStageId => SeventhNormalStageSettlementPolicy.StaminaCost,
            EighthNormalStageId => EighthNormalStageSettlementPolicy.StaminaCost,
            NinthNormalStageId => NinthNormalStageSettlementPolicy.StaminaCost,
            TenthNormalStageId => TenthNormalStageSettlementPolicy.StaminaCost,
            EleventhNormalStageId => EleventhNormalStageSettlementPolicy.StaminaCost,
            Q205NormalStageId => Q205NormalStageSettlementPolicy.StaminaCost,
            Q206NormalStageId => Q206NormalStageSettlementPolicy.StaminaCost,
            Q207NormalStageId => Q207NormalStageSettlementPolicy.StaminaCost,
            Q208NormalStageId => Q208NormalStageSettlementPolicy.StaminaCost,
            Q301NormalStageId => Q301NormalStageSettlementPolicy.StaminaCost,
            Q302NormalStageId => Q302NormalStageSettlementPolicy.StaminaCost,
            _ => FirstNormalStageSettlementPolicy.StaminaCost
        };
    }

    public static int ResolveStaminaCost(
        int stageId,
        bool isCleared,
        int? suppliedStaminaCost,
        RecoveredEventCatalog? eventCatalog,
        MainlineStageLedgerCatalog? mainlineStageLedger = null)
    {
        if (IsNormalStage(stageId))
        {
            var expected = GetNormalStaminaCost(stageId, isCleared, mainlineStageLedger);
            if (suppliedStaminaCost is null || suppliedStaminaCost == expected)
            {
                return expected;
            }

            throw new ArgumentOutOfRangeException(nameof(suppliedStaminaCost));
        }

        if (IsRecoveredEventStage(stageId) &&
            eventCatalog is not null &&
            eventCatalog.TryGetStage(stageId, out var stage) &&
            stage is not null)
        {
            if (suppliedStaminaCost is null || suppliedStaminaCost == stage.Cost)
            {
                return stage.Cost;
            }

            throw new ArgumentOutOfRangeException(nameof(suppliedStaminaCost));
        }

        throw new ArgumentOutOfRangeException(nameof(stageId));
    }

    // The settled mission mask is persisted as-is. This previously force-wrote a bare victory
    // bit for managed mainline stages lacking a combat snapshot, which capped stored progress
    // at one star and -- because first-clear mission rewards are derived from the persisted
    // mask -- also made the >=3 and >=4 survivor rewards unreachable.
    public static int GetPersistedMissionMask(
        int stageId,
        int missionMask,
        BattleStageCombatSnapshot? combatSnapshot = null) => missionMask;

    public static BattleStageRewardSnapshot? ResolveRewardSnapshot(
        int stageId,
        RecoveredEventPointCatalog? recoveredEventPointCatalog,
        MainlineStageLedgerCatalog? mainlineStageLedger = null)
    {
        if (MainlineReleaseCatalog.IsManagedStage(stageId) &&
            mainlineStageLedger is not null &&
            mainlineStageLedger.TryGetCompleteStage(stageId, out var ledgerStage) &&
            ledgerStage is not null)
        {
            return new BattleStageRewardSnapshot(
                ledgerStage.Rewards.UserExp,
                ledgerStage.Rewards.FirstClearUserExp,
                ledgerStage.Rewards.UnitExp,
                ledgerStage.Rewards.SkillPoint);
        }

        if (stageId == FirstNormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                FirstNormalStageSettlementPolicy.StagePlayerExperience,
                FirstNormalStageSettlementPolicy.FirstClearPlayerExperience,
                FirstNormalStageSettlementPolicy.UnitExperience,
                FirstNormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == SecondNormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                SecondNormalStageSettlementPolicy.StagePlayerExperience,
                SecondNormalStageSettlementPolicy.FirstClearPlayerExperience,
                SecondNormalStageSettlementPolicy.UnitExperience,
                SecondNormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == ThirdNormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                ThirdNormalStageSettlementPolicy.StagePlayerExperience,
                ThirdNormalStageSettlementPolicy.FirstClearPlayerExperience,
                ThirdNormalStageSettlementPolicy.UnitExperience,
                ThirdNormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == FourthNormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                FourthNormalStageSettlementPolicy.StagePlayerExperience,
                FourthNormalStageSettlementPolicy.FirstClearPlayerExperience,
                FourthNormalStageSettlementPolicy.UnitExperience,
                FourthNormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == FifthNormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                FifthNormalStageSettlementPolicy.StagePlayerExperience,
                FifthNormalStageSettlementPolicy.FirstClearPlayerExperience,
                FifthNormalStageSettlementPolicy.UnitExperience,
                FifthNormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == SixthNormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                SixthNormalStageSettlementPolicy.StagePlayerExperience,
                SixthNormalStageSettlementPolicy.FirstClearPlayerExperience,
                SixthNormalStageSettlementPolicy.UnitExperience,
                SixthNormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == SeventhNormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                SeventhNormalStageSettlementPolicy.StagePlayerExperience,
                SeventhNormalStageSettlementPolicy.FirstClearPlayerExperience,
                SeventhNormalStageSettlementPolicy.UnitExperience,
                SeventhNormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == EighthNormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                EighthNormalStageSettlementPolicy.StagePlayerExperience,
                EighthNormalStageSettlementPolicy.FirstClearPlayerExperience,
                EighthNormalStageSettlementPolicy.UnitExperience,
                EighthNormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == NinthNormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                NinthNormalStageSettlementPolicy.StagePlayerExperience,
                NinthNormalStageSettlementPolicy.FirstClearPlayerExperience,
                NinthNormalStageSettlementPolicy.UnitExperience,
                NinthNormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == TenthNormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                TenthNormalStageSettlementPolicy.StagePlayerExperience,
                TenthNormalStageSettlementPolicy.FirstClearPlayerExperience,
                TenthNormalStageSettlementPolicy.UnitExperience,
                TenthNormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == EleventhNormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                EleventhNormalStageSettlementPolicy.StagePlayerExperience,
                EleventhNormalStageSettlementPolicy.FirstClearPlayerExperience,
                EleventhNormalStageSettlementPolicy.UnitExperience,
                EleventhNormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == Q205NormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                Q205NormalStageSettlementPolicy.StagePlayerExperience,
                Q205NormalStageSettlementPolicy.FirstClearPlayerExperience,
                Q205NormalStageSettlementPolicy.UnitExperience,
                Q205NormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == Q206NormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                Q206NormalStageSettlementPolicy.StagePlayerExperience,
                Q206NormalStageSettlementPolicy.FirstClearPlayerExperience,
                Q206NormalStageSettlementPolicy.UnitExperience,
                Q206NormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == Q207NormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                Q207NormalStageSettlementPolicy.StagePlayerExperience,
                Q207NormalStageSettlementPolicy.FirstClearPlayerExperience,
                Q207NormalStageSettlementPolicy.UnitExperience,
                Q207NormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == Q208NormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                Q208NormalStageSettlementPolicy.StagePlayerExperience,
                Q208NormalStageSettlementPolicy.FirstClearPlayerExperience,
                Q208NormalStageSettlementPolicy.UnitExperience,
                Q208NormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == Q301NormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                Q301NormalStageSettlementPolicy.StagePlayerExperience,
                Q301NormalStageSettlementPolicy.FirstClearPlayerExperience,
                Q301NormalStageSettlementPolicy.UnitExperience,
                Q301NormalStageSettlementPolicy.SkillPoints);
        }

        if (stageId == Q302NormalStageSettlementPolicy.StageId)
        {
            return new BattleStageRewardSnapshot(
                Q302NormalStageSettlementPolicy.StagePlayerExperience,
                Q302NormalStageSettlementPolicy.FirstClearPlayerExperience,
                Q302NormalStageSettlementPolicy.UnitExperience,
                Q302NormalStageSettlementPolicy.SkillPoints);
        }

        return recoveredEventPointCatalog?.TryGetStage(stageId, out var rule) == true &&
               rule is not null
            ? new BattleStageRewardSnapshot(
                rule.RewardUserExperience,
                rule.FirstClearRewardUserExperience,
                rule.RewardUnitExperience,
                rule.RewardSkillPoint)
            : null;
    }

    private static bool IsNormalStage(int stageId) =>
        MainlineReleaseCatalog.IsManagedStage(stageId);

    private static bool IsRecoveredEventStage(int stageId) =>
        stageId is >= 5001101 and <= 5001115 or
            >= 5002101 and <= 5002109 or
            >= 5003101 and <= 5003115 or
            >= 5004101 and <= 5004109 or
            >= 5005101 and <= 5005115 or
            >= 5007101 and <= 5007117 or
            >= 5007201 and <= 5007217 or
            >= 5009101 and <= 5009116 or
            >= 5011101 and <= 5011116 or
            >= 5013101 and <= 5013112 or
            >= 5014101 and <= 5014116 ||
        IsFollowupEventStage(stageId);

    private static bool IsFollowupEventStage(int stageId)
    {
        var text = stageId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return text.Length == 7 && text.StartsWith("50", StringComparison.Ordinal) &&
               int.TryParse(text.AsSpan(2, 2), out var group) &&
        EventReleasePolicy.IsFollowupEventGroup(group);
    }
}

internal sealed record BattleStageRewardSnapshot(
    int UserExperience,
    int FirstClearUserExperience,
    int UnitExperience,
    int SkillPoints);

/// <param name="RecoveryElapsedSeconds">
/// Seconds already accumulated toward the next naturally recovered point, so
/// the projection can tell the client when the next one lands rather than
/// restarting the interval on every request. Always below one recovery
/// interval, and zero when the bar is full. Defaults to zero so callers that
/// build a stamina state out of thin air (tests, fallbacks) keep their previous
/// shape.
/// </param>
public sealed record BattleStaminaState(
    int MaxStamina,
    int CurrentStamina,
    int ReservedStamina,
    int RecoveryElapsedSeconds = 0)
{
    public int AvailableStamina => Math.Max(0, CurrentStamina - ReservedStamina);
}

public sealed record BattleStageProgressState(
    int StageId,
    int ClearCount,
    int MissionMask)
{
    public bool IsCleared => ClearCount > 0;

    public IReadOnlyList<string> MissionStatuses =>
        FirstNormalStageSettlementPolicy.ToMissionStatuses(MissionMask);
}

public sealed record PlayerEventProgressState(
    int EventGroupId,
    long EventPoint,
    long TotalEventPoint);

internal sealed record BattleEventPointSettlement(
    int EventGroupId,
    int StageReward,
    PlayerEventProgressState Before,
    PlayerEventProgressState After)
{
    // StageReward remains the frozen total for ledger compatibility. New
    // settlements carry the two display components; old/replayed records fall
    // back to the total as the base and keep the effect at zero.
    public int BaseReward { get; init; } = StageReward;

    public int BonusReward { get; init; }
}

internal sealed record BattleTicketSnapshot(
    Guid TicketId,
    long UserId,
    int StageId,
    IReadOnlyList<BattleDeckPositionSnapshot> Deck,
    DateTimeOffset StartedAtUtc,
    bool IsCompleted,
    string? CompletedRequestFingerprint,
    string? StoredResponseJson)
{
    public string RequestFingerprint { get; init; } = string.Empty;

    public int StaminaCost { get; init; }

    public int? EventGroupId { get; init; }

    public int EventPointDelta { get; init; }

    public BattleStageRewardSnapshot? RewardSnapshot { get; init; }

    public Guid? ContentReleaseRevisionId { get; init; }

    public string? GrowthRevision { get; init; }

    public BattleStageCombatSnapshot? CombatSnapshot { get; init; }

    public EventBattleCombatSnapshot? EventCombatSnapshot { get; init; }

    public OrdinaryBattleDropSnapshot? DropSnapshot { get; init; }

    public bool IsExpired { get; init; }
}

internal enum PersistentBattleTicketStartStatus
{
    Created,
    Replayed,
    AlreadyActive,
    AlreadyCompleted,
    InsufficientStamina,
    UnitStateUnavailable,
    EquipmentUnavailable,
    EquipmentInWarehouse
}

internal sealed record PersistentBattleTicketStartResult(
    PersistentBattleTicketStartStatus Status,
    Guid? TicketId);

internal enum PersistentBattleFinishStatus
{
    Completed,
    Replayed,
    AlreadyCompleted,
    Missing,
    Superseded
}

internal sealed record BattleSettlementOutcome(
    bool IsFirstClear,
    BattleStaminaState BeforeStamina,
    BattleStaminaState AfterStamina,
    int MissionMask,
    PlayerAssetBalances BeforeAssets,
    PlayerAssetBalances AfterAssets,
    IReadOnlyList<PlayerAssetLedgerEntry> GrantedAssets,
    BattleEventPointSettlement? EventPointSettlement,
    BattleGrowthSettlement? GrowthSettlement,
    IReadOnlyList<PlayerUnitSkillRecord> UnitSkills)
{
    public IReadOnlyList<BattleSkippedStageSettlement> SkippedStages { get; init; } = [];
}

internal sealed record BattleSkippedStageSettlement(int StageId, int MissionMask);

internal sealed record PersistentBattleFinishResult(
    PersistentBattleFinishStatus Status,
    string? StoredResponseJson,
    BattleSettlementOutcome? Outcome);

internal sealed record BattleRewardLedgerEntry(
    Guid TicketId,
    long UserId,
    int StageId,
    string SourceKind,
    long SourceId,
    int AssortmentType,
    long AssetId,
    int Amount,
    DateTimeOffset CreatedAtUtc);

public interface IPlayerStaminaReader
{
    Task<BattleStaminaState> GetStaminaAsync(
        long userId,
        CancellationToken cancellationToken);
}

public interface IStageMissionProgressReader
{
    Task<BattleStageProgressState?> GetStageProgressAsync(
        long userId,
        int stageId,
        CancellationToken cancellationToken);
}

public interface IStageMissionProgressBatchReader
{
    Task<IReadOnlyDictionary<int, BattleStageProgressState>> GetStageProgressAsync(
        long userId,
        IReadOnlyCollection<int> stageIds,
        CancellationToken cancellationToken);
}

public interface IPlayerEventProgressReader
{
    Task<PlayerEventProgressState?> GetEventProgressAsync(
        long userId,
        int eventGroupId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<PlayerEventProgressState>> ListEventProgressAsync(
        long userId,
        CancellationToken cancellationToken);
}

internal interface IBattleSettlementStore :
    IStageProgressReader,
    IStageMissionProgressReader,
    IStageMissionProgressBatchReader,
    IPlayerStaminaReader,
    IPlayerAssetReader,
    IPlayerEventProgressReader
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<PersistentBattleTicketStartResult> StartAsync(
        long userId,
        string sessionId,
        int stageId,
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        string requestFingerprint,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken,
        bool allowSameSessionRepeat = false,
        int? staminaCost = null,
        Guid? contentReleaseRevisionId = null,
        string? growthRevision = null,
        PlayerRecord? playerSnapshot = null,
        BattleStageCombatSnapshot? combatSnapshot = null,
        Func<OrdinaryBattleDropSnapshot>? dropSnapshotFactory = null,
        bool importLegacyTicketWithoutDropSnapshot = false,
        EventBattleCombatSnapshot? eventCombatSnapshot = null,
        Func<IReadOnlyList<BattleDeckPositionSnapshot>, OrdinaryBattleDropSnapshot>? frozenDeckDropSnapshotFactory = null);

    Task<BattleTicketSnapshot?> GetTicketAsync(
        long userId,
        string sessionId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<PersistentBattleFinishResult> FinishAsync(
        long userId,
        string sessionId,
        Guid ticketId,
        string requestFingerprint,
        int missionMask,
        DateTimeOffset finishedAtUtc,
        Func<BattleSettlementOutcome, string> responseFactory,
        CancellationToken cancellationToken,
        PlayerRecord? playerSnapshot = null,
        IReadOnlyCollection<int>? skippedStageIds = null);

    Task<PersistentBattleFinishResult> FinishDefeatAsync(
        long userId,
        string sessionId,
        Guid ticketId,
        string requestFingerprint,
        DateTimeOffset finishedAtUtc,
        Func<BattleSettlementOutcome, string> responseFactory,
        CancellationToken cancellationToken,
        PlayerRecord? playerSnapshot = null);

    Task<IReadOnlyList<BattleRewardLedgerEntry>> ListRewardLedgerAsync(
        long userId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<PlayerAssetLedgerEntry>> ListAssetLedgerAsync(
        long userId,
        CancellationToken cancellationToken);
}
