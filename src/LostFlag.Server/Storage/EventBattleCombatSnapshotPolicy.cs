using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal static class EventBattleCombatSnapshotPolicy
{
    public const string SchemaVersion = "lostflag-event-battle-combat-snapshot/v1";
    public const string CatalogRevision = "recovered-events-740/v1";

    public static EventBattleCombatSnapshot Resolve(ActiveEventStage activeStage)
    {
        ArgumentNullException.ThrowIfNull(activeStage);

        var stage = activeStage.Stage;
        if (activeStage.Group.EventGroupId == 93 && stage.MissionRewards is null)
            throw new InvalidOperationException("Event 93 requires its recovered Master mission rewards before opening a new ticket.");
        var snapshot = new EventBattleCombatSnapshot(
            SchemaVersion,
            CatalogRevision,
            stage.StageId,
            stage.EnemyDeck.EnemyDeckId,
            stage.EnemyDeck.Slots
                .Select(slot => new EventBattleEnemySlotSnapshot(slot.Slot, slot.EnemyId))
                .ToArray())
        {
            ActivityDeploymentId = activeStage.Definition.DeploymentId,
            ActivityStartsAtUtc = activeStage.Definition.StartsAt,
            ActivityEndsAtUtc = activeStage.Definition.EndsAt,
            MissionRewards = stage.MissionRewards?
                .Select(mission => mission with { Reward = mission.Reward with { } })
                .ToArray(),
            CompleteMissionReward = stage.CompleteMissionReward is null
                ? null : stage.CompleteMissionReward with { }
        };
        if (!IsComplete(snapshot, stage.StageId))
        {
            throw new InvalidOperationException(
                "The recovered event stage did not produce a complete combat snapshot.");
        }

        return snapshot;
    }

    public static bool IsComplete(EventBattleCombatSnapshot? snapshot, int stageId)
    {
        if (snapshot is null ||
            !string.Equals(snapshot.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(snapshot.RevisionId, CatalogRevision, StringComparison.Ordinal) ||
            snapshot.StageId != stageId ||
            snapshot.EnemyDeckId <= 0 ||
            snapshot.EnemySlots is null ||
            snapshot.EnemySlots.Count != 9)
        {
            return false;
        }

        var positions = new HashSet<int>();
        var hasEnemy = false;
        foreach (var slot in snapshot.EnemySlots)
        {
            if (slot.Position is < 1 or > 9 ||
                slot.EnemyId < 0 ||
                !positions.Add(slot.Position))
            {
                return false;
            }

            hasEnemy |= slot.EnemyId != 0;
        }

        return hasEnemy && HasValidMissionRewards(snapshot);
    }

    private static bool HasValidMissionRewards(EventBattleCombatSnapshot snapshot)
    {
        // Missing optional rewards identify a historical ticket. Never resolve
        // those tickets against a newer catalog during settlement.
        if (snapshot.MissionRewards is null)
            return snapshot.CompleteMissionReward is null;
        if (snapshot.MissionRewards.Count != 3 ||
            snapshot.CompleteMissionReward is null ||
            !IsValidReward(snapshot.CompleteMissionReward)) return false;

        var ids = new HashSet<int>();
        for (var index = 0; index < 3; index++)
        {
            var mission = snapshot.MissionRewards[index];
            if (mission is null || mission.Slot != index + 1 || mission.MissionId <= 0 ||
                !ids.Add(mission.MissionId) || mission.ConditionId != 0 ||
                mission.ConditionType != (index == 0 ? 1 : 2) ||
                mission.ConditionValue != (index == 0 ? 1 : index + 2) ||
                !IsValidReward(mission.Reward)) return false;
        }
        return true;
    }

    private static bool IsValidReward(RecoveredEventStageReward? reward) =>
        reward is { Amount: > 0 } && PlayerAssetPolicy.IsSupported(reward.AssortmentType, reward.AssetId);

    public static IReadOnlyList<BattleRewardLedgerEntry> BuildMissionRewardEntries(
        EventBattleCombatSnapshot snapshot,
        Guid ticketId,
        long userId,
        int newlyCompletedMask,
        bool allMissionsNewlyCompleted,
        DateTimeOffset createdAtUtc)
    {
        if (!IsComplete(snapshot, snapshot.StageId) || snapshot.MissionRewards is null)
            throw new InvalidOperationException("The battle ticket has no valid frozen mission rewards.");
        var entries = new List<BattleRewardLedgerEntry>();
        foreach (var mission in snapshot.MissionRewards)
            if ((newlyCompletedMask & (1 << (mission.Slot - 1))) != 0)
                entries.Add(ToEntry("mission", mission.MissionId, mission.Reward));
        if (allMissionsNewlyCompleted)
            entries.Add(ToEntry("mission_all", snapshot.StageId, snapshot.CompleteMissionReward!));
        return entries;

        BattleRewardLedgerEntry ToEntry(string sourceKind, long sourceId, RecoveredEventStageReward reward) =>
            new(ticketId, userId, snapshot.StageId, sourceKind, sourceId,
                reward.AssortmentType, reward.AssetId, reward.Amount, createdAtUtc);
    }

    public static bool IsMissionReward(BattleRewardLedgerEntry entry, EventBattleCombatSnapshot snapshot)
    {
        if (!IsComplete(snapshot, entry.StageId) || snapshot.MissionRewards is null) return false;
        var reward = entry.SourceKind switch
        {
            "mission" => snapshot.MissionRewards.FirstOrDefault(mission => mission.MissionId == entry.SourceId)?.Reward,
            "mission_all" when entry.SourceId == entry.StageId => snapshot.CompleteMissionReward,
            _ => null
        };
        return reward is not null && reward.AssortmentType == entry.AssortmentType &&
            reward.AssetId == entry.AssetId && reward.Amount == entry.Amount;
    }

    public static EventBattleCombatSnapshot Clone(EventBattleCombatSnapshot snapshot) =>
        snapshot with
        {
            EnemySlots = snapshot.EnemySlots
                .Select(slot => slot with { })
                .ToArray(),
            MissionRewards = snapshot.MissionRewards?
                .Select(mission => mission with { Reward = mission.Reward with { } })
                .ToArray(),
            CompleteMissionReward = snapshot.CompleteMissionReward is null
                ? null : snapshot.CompleteMissionReward with { }
        };
}

internal sealed record EventBattleCombatSnapshot(
    string SchemaVersion,
    string RevisionId,
    int StageId,
    int EnemyDeckId,
    IReadOnlyList<EventBattleEnemySlotSnapshot> EnemySlots)
{
    public Guid? ActivityDeploymentId { get; init; }
    public DateTimeOffset? ActivityStartsAtUtc { get; init; }
    public DateTimeOffset? ActivityEndsAtUtc { get; init; }

    // Frozen at battle start so a later catalog/profile change cannot alter the
    // breakdown shown when the ticket is finished or replayed.
    public int? BaseEventPoint { get; init; }
    public int? BonusEventPoint { get; init; }
    public IReadOnlyList<RecoveredEventStageMission>? MissionRewards { get; init; }
    public RecoveredEventStageReward? CompleteMissionReward { get; init; }
}

internal sealed record EventBattleEnemySlotSnapshot(int Position, int EnemyId);
