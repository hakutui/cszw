using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>Master-backed chapter co-clears; ordinary drops are never rolled for linked stages.</summary>
internal static class MainlineChapterBatchClearPolicy
{
    private static readonly Lazy<MainlineStageLedgerCatalog> PackagedLedger = new(() =>
        MainlineStageLedgerCatalog.Load(Path.Combine(
            AppContext.BaseDirectory, "Content", MainlineStageLedgerCatalog.FileName)));

    public static MainlineStageLedgerCatalog GetLedger(MainlineStageLedgerCatalog? ledger) =>
        ledger ?? PackagedLedger.Value;

    public static IReadOnlyList<int> ResolveStageIds(
        int stageId,
        IReadOnlyCollection<int>? reportedStageIds,
        MainlineStageLedgerCatalog? ledger,
        int missionMask = 0)
    {
        var reported = reportedStageIds ?? Array.Empty<int>();
        if (!MainlineReleaseCatalog.IsManagedStage(stageId))
        {
            if (reported.Count != 0) throw new ArgumentOutOfRangeException(nameof(reportedStageIds));
            return Array.Empty<int>();
        }

        var catalog = GetLedger(ledger);
        if (!catalog.TryGetCompleteStage(stageId, out var stage) || stage is null)
            throw new InvalidOperationException("The mainline clear has no complete Master stage.");
        var chapter = catalog.Stages
            .Where(candidate => candidate.AreaId == stage.AreaId &&
                MainlineReleaseCatalog.IsManagedStage(candidate.StageId) &&
                candidate.Integrity.Status == MainlineStageLedgerCatalog.CompleteStatus)
            .ToArray();
        var earlier = chapter.Where(candidate => candidate.StageNo < stage.StageNo)
            .Select(candidate => candidate.StageId).ToHashSet();
        // Native clients may report the whole earlier same-difficulty release closure,
        // including previous chapters. Automatic derivation remains chapter-local.
        var allowedReported = MainlineReleaseCatalog.GetBatchClearableStageIds(stageId);
        if (reported.Distinct().Count() != reported.Count || reported.Any(id => !allowedReported.Contains(id)))
            throw new ArgumentOutOfRangeException(nameof(reportedStageIds));

        var terminalBoss = stage.StageNo == chapter.Max(candidate => candidate.StageNo) &&
            stage.EnemyDeck.Slots.Any(slot => slot.Enemy?.BossId > 0);
        // Later Hard areas and every Very Hard area contain only one stage. A
        // three-star terminal clear must therefore include earlier areas in its
        // own difficulty, using the same published scope accepted from clients.
        if (terminalBoss && missionMask == 7 &&
            stage.AreaId is >= 101201 and <= 101242 or >= 101301 and <= 101315)
            earlier.UnionWith(allowedReported);
        return (terminalBoss ? earlier.Concat(reported) : reported).Distinct().OrderBy(id => id).ToArray();
    }

    public static IReadOnlyList<BattleRewardLedgerEntry> BuildRewardEntries(
        Guid ticketId, long userId, int stageId, int previousMask, int awardedMask,
        DateTimeOffset now, MainlineStageLedgerCatalog? ledger)
    {
        if (!GetLedger(ledger).TryGetCompleteStage(stageId, out var stage) || stage is null)
            throw new InvalidOperationException("The linked stage has no complete Master rewards.");
        var newlyCompleted = awardedMask & ~previousMask;
        var entries = new List<BattleRewardLedgerEntry>();
        foreach (var slot in stage.StageMissions)
        {
            if ((newlyCompleted & (1 << (slot.Slot - 1))) != 0 && slot.Mission is { } mission &&
                mission.RewardNum > 0)
                entries.Add(new(ticketId, userId, stageId, $"batch_mission:{stageId}", mission.MissionId,
                    mission.RewardType, mission.RewardId, mission.RewardNum, now));
        }
        if (previousMask != 7 && (previousMask | awardedMask) == 7 &&
            stage.StageMissionCompleteReward is { RewardNum: > 0 } complete)
            entries.Add(new(ticketId, userId, stageId, $"batch_mission_all:{stageId}", stageId,
                complete.RewardType, complete.RewardId, complete.RewardNum, now));
        if (previousMask == 0 && stage.Rewards.FirstClearUserExp > 0)
            entries.Add(new(ticketId, userId, stageId, "first_clear", stageId,
                FirstNormalStageSettlementPolicy.UserExperienceAssortmentType, 0,
                stage.Rewards.FirstClearUserExp, now));
        return entries;
    }

    public static string CanonicalSourceKind(string sourceKind) =>
        sourceKind.StartsWith("batch_mission_all:", StringComparison.Ordinal) ? "mission_all" :
        sourceKind.StartsWith("batch_mission:", StringComparison.Ordinal) ? "mission" : sourceKind;

    public static BattleStageRewardSnapshot? IncludeFirstClearExperience(
        BattleStageRewardSnapshot? reward, bool isFirstClear, int linkedFirstClearExperience) =>
        reward is null || linkedFirstClearExperience == 0 ? reward : reward with
        {
            FirstClearUserExperience = checked((isFirstClear ? reward.FirstClearUserExperience : 0) +
                linkedFirstClearExperience)
        };
}
