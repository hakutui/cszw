using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class BattleDefeatSettlementStoreTests
{
    [Fact]
    public async Task DefeatReleasesReservationWithoutRewardsAndReplaysExactly()
    {
        const long userId = 91;
        const string sessionId = "defeat-session";
        var store = new InMemoryBattleSettlementStore();
        var startedAt = DateTimeOffset.UtcNow;
        await ClearFirstStageAsync(store, userId, sessionId, startedAt);

        var progressBefore = await store.GetStageProgressAsync(
            userId,
            FirstNormalStageSettlementPolicy.StageId,
            CancellationToken.None);
        var assetsBefore = await store.GetAssetsAsync(userId, CancellationToken.None);
        var rewardCountBefore = (await store.ListRewardLedgerAsync(
            userId,
            CancellationToken.None)).Count;
        var assetLedgerCountBefore = (await store.ListAssetLedgerAsync(
            userId,
            CancellationToken.None)).Count;

        var start = await store.StartAsync(
            userId,
            sessionId,
            FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)],
            "defeat-start",
            startedAt.AddMinutes(1),
            CancellationToken.None,
            allowSameSessionRepeat: true);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var ticket = Assert.IsType<BattleTicketSnapshot>(await store.GetTicketAsync(
            userId,
            sessionId,
            startedAt.AddMinutes(1),
            CancellationToken.None));
        Assert.Equal(6, ticket.StaminaCost);
        Assert.Equal(
            new BattleStaminaState(40, 40, 6),
            await store.GetStaminaAsync(userId, CancellationToken.None));

        const string storedResponse = "{\"battle_result\":\"defeat\"}";
        var finished = await store.FinishDefeatAsync(
            userId,
            sessionId,
            ticket.TicketId,
            "defeat-finish",
            startedAt.AddMinutes(2),
            outcome =>
            {
                Assert.False(outcome.IsFirstClear);
                Assert.Equal(progressBefore!.MissionMask, outcome.MissionMask);
                Assert.Equal(new BattleStaminaState(40, 40, 6), outcome.BeforeStamina);
                Assert.Equal(new BattleStaminaState(40, 40, 0), outcome.AfterStamina);
                AssertAssetsEqual(assetsBefore, outcome.BeforeAssets);
                AssertAssetsEqual(assetsBefore, outcome.AfterAssets);
                Assert.Empty(outcome.GrantedAssets);
                Assert.Null(outcome.EventPointSettlement);
                Assert.Null(outcome.GrowthSettlement);
                Assert.Empty(outcome.UnitSkills);
                return storedResponse;
            },
            CancellationToken.None);

        Assert.Equal(PersistentBattleFinishStatus.Completed, finished.Status);
        Assert.Equal(storedResponse, finished.StoredResponseJson);
        Assert.Equal(
            new BattleStaminaState(40, 40, 0),
            await store.GetStaminaAsync(userId, CancellationToken.None));
        Assert.Equal(progressBefore, await store.GetStageProgressAsync(
            userId,
            FirstNormalStageSettlementPolicy.StageId,
            CancellationToken.None));
        Assert.Equal(rewardCountBefore, (await store.ListRewardLedgerAsync(
            userId,
            CancellationToken.None)).Count);
        Assert.Equal(assetLedgerCountBefore, (await store.ListAssetLedgerAsync(
            userId,
            CancellationToken.None)).Count);
        AssertAssetsEqual(assetsBefore, await store.GetAssetsAsync(userId, CancellationToken.None));

        var replay = await store.FinishDefeatAsync(
            userId,
            sessionId,
            ticket.TicketId,
            "defeat-finish",
            startedAt.AddMinutes(3),
            _ => throw new InvalidOperationException("A replay must use its stored response."),
            CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Replayed, replay.Status);
        Assert.Equal(storedResponse, replay.StoredResponseJson);

        var conflict = await store.FinishDefeatAsync(
            userId,
            sessionId,
            ticket.TicketId,
            "different-defeat-fingerprint",
            startedAt.AddMinutes(3),
            _ => throw new InvalidOperationException("A conflict must not rebuild a response."),
            CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.AlreadyCompleted, conflict.Status);
        Assert.Null(conflict.StoredResponseJson);

        var victoryConflict = await store.FinishAsync(
            userId,
            sessionId,
            ticket.TicketId,
            "victory-after-defeat",
            1,
            startedAt.AddMinutes(3),
            _ => throw new InvalidOperationException("A defeated ticket cannot settle as a victory."),
            CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.AlreadyCompleted, victoryConflict.Status);

        var nextStart = await store.StartAsync(
            userId,
            sessionId,
            FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)],
            "start-after-defeat",
            startedAt.AddMinutes(4),
            CancellationToken.None,
            allowSameSessionRepeat: true);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, nextStart.Status);
    }

    [Fact]
    public async Task DefeatResponseFactoryFailureLeavesTicketAndReservationActive()
    {
        const long userId = 92;
        const string sessionId = "defeat-factory-failure";
        var store = new InMemoryBattleSettlementStore();
        var startedAt = DateTimeOffset.UtcNow;
        await ClearFirstStageAsync(store, userId, sessionId, startedAt);

        var start = await store.StartAsync(
            userId,
            sessionId,
            FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)],
            "failed-defeat-start",
            startedAt.AddMinutes(1),
            CancellationToken.None,
            allowSameSessionRepeat: true);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var ticket = Assert.IsType<BattleTicketSnapshot>(await store.GetTicketAsync(
            userId,
            sessionId,
            startedAt.AddMinutes(1),
            CancellationToken.None));
        var progressBefore = await store.GetStageProgressAsync(
            userId,
            FirstNormalStageSettlementPolicy.StageId,
            CancellationToken.None);
        var rewardCountBefore = (await store.ListRewardLedgerAsync(
            userId,
            CancellationToken.None)).Count;
        var assetLedgerCountBefore = (await store.ListAssetLedgerAsync(
            userId,
            CancellationToken.None)).Count;

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.FinishDefeatAsync(
            userId,
            sessionId,
            ticket.TicketId,
            "failed-defeat-finish",
            startedAt.AddMinutes(2),
            _ => throw new InvalidOperationException("serialization failed"),
            CancellationToken.None));

        Assert.Equal(
            new BattleStaminaState(40, 40, 6),
            await store.GetStaminaAsync(userId, CancellationToken.None));
        var activeTicket = Assert.IsType<BattleTicketSnapshot>(await store.GetTicketAsync(
            userId,
            sessionId,
            startedAt.AddMinutes(2),
            CancellationToken.None));
        Assert.False(activeTicket.IsCompleted);
        Assert.Null(activeTicket.CompletedRequestFingerprint);
        Assert.Null(activeTicket.StoredResponseJson);
        Assert.Equal(progressBefore, await store.GetStageProgressAsync(
            userId,
            FirstNormalStageSettlementPolicy.StageId,
            CancellationToken.None));
        Assert.Equal(rewardCountBefore, (await store.ListRewardLedgerAsync(
            userId,
            CancellationToken.None)).Count);
        Assert.Equal(assetLedgerCountBefore, (await store.ListAssetLedgerAsync(
            userId,
            CancellationToken.None)).Count);

        var retry = await store.FinishDefeatAsync(
            userId,
            sessionId,
            ticket.TicketId,
            "failed-defeat-finish",
            startedAt.AddMinutes(3),
            _ => "{\"retry\":true}",
            CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, retry.Status);
        Assert.Equal(
            new BattleStaminaState(40, 40, 0),
            await store.GetStaminaAsync(userId, CancellationToken.None));
    }

    private static async Task ClearFirstStageAsync(
        InMemoryBattleSettlementStore store,
        long userId,
        string sessionId,
        DateTimeOffset startedAt)
    {
        var start = await store.StartAsync(
            userId,
            sessionId,
            FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)],
            "initial-clear-start",
            startedAt,
            CancellationToken.None);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var ticket = Assert.IsType<BattleTicketSnapshot>(await store.GetTicketAsync(
            userId,
            sessionId,
            startedAt,
            CancellationToken.None));
        var finish = await store.FinishAsync(
            userId,
            sessionId,
            ticket.TicketId,
            "initial-clear-finish",
            1,
            startedAt.AddSeconds(1),
            _ => "{\"clear\":true}",
            CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, finish.Status);
    }

    private static void AssertAssetsEqual(
        PlayerAssetBalances expected,
        PlayerAssetBalances actual)
    {
        Assert.Equal(expected.SkillPoints, actual.SkillPoints);
        Assert.Equal(expected.OrdinaryCoin, actual.OrdinaryCoin);
        Assert.Equal(expected.FreeCoin, actual.FreeCoin);
        Assert.Equal(expected.ConquestPoint, actual.ConquestPoint);
        Assert.Equal(expected.MinigamePoint, actual.MinigamePoint);
        Assert.Equal(expected.Items, actual.Items);
        Assert.Equal(expected.GrowthEquipments, actual.GrowthEquipments);
        Assert.Equal(expected.RuinAssets, actual.RuinAssets);
    }
}
