using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TrainingStoreTests
{
    private const long UserId = 1001;
    private static readonly DateTimeOffset Now =
        new(2026, 8, 31, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InMemoryLifecycleSettlesAndReplaysEachHighValueOperationOnce()
    {
        var assets = CreateAssetStore(recoveryItems: 2);
        var store = new InMemoryTrainingStore(assets);
        await store.InitializeAsync(CancellationToken.None);

        var start = StartCommand(Now, "training-start-401");
        var starts = await Task.WhenAll(
            Enumerable.Range(0, 6)
                .Select(_ => store.StartAsync(start, CancellationToken.None)));

        Assert.Single(starts, result => !result.Replayed);
        Assert.Equal(5, starts.Count(result => result.Replayed));
        Assert.All(starts, result => Assert.Equal(2, result.Status.RemainingCount));

        var finish = FinishCommand(Now.AddMinutes(1), "training-finish-401", "finish-401");
        var finishes = await Task.WhenAll(
            Enumerable.Range(0, 6)
                .Select(_ => store.FinishAsync(finish, CancellationToken.None)));

        Assert.Single(finishes, result => !result.Replayed);
        Assert.Equal(5, finishes.Count(result => result.Replayed));
        Assert.Single(finishes.Select(result => result.ResponseJson).Distinct(StringComparer.Ordinal));

        // Four survivors clear all three official missions (1011/1012/1013) plus the
        // all-missions bonus, so the settlement pays the drop box AND every mission reward.
        var afterFinish = await assets.GetAssetsAsync(UserId, CancellationToken.None);
        Assert.Equal(70, afterFinish.SkillPoints);
        Assert.Equal(5_200 + 5_000, afterFinish.OrdinaryCoin);
        Assert.Equal(20 + 30, afterFinish.FreeCoin);
        Assert.Equal(3, ItemAmount(afterFinish, 3_000_001));
        Assert.Equal(5, ItemAmount(afterFinish, 30_000_006));
        Assert.Equal(2, ItemAmount(afterFinish, TrainingContentCatalog.RecoveryItemId));

        var projection = await store.GetProjectionAsync(
            UserId,
            Now.AddMinutes(2),
            CancellationToken.None);
        Assert.Equal(2, Assert.Single(projection.Categories).RemainingCount);
        var stage401 = Assert.Single(projection.Stages, stage => stage.StageId == 401);
        var stage402 = Assert.Single(projection.Stages, stage => stage.StageId == 402);
        Assert.True(stage401.IsCleared);
        Assert.Equal(1, stage401.ClearCount);
        Assert.Equal(TrainingContentCatalog.CompleteMissionMask, stage401.MissionMask);
        Assert.True(stage402.IsOpened);

        var skip = SkipCommand(Now.AddMinutes(2), "training-skip-401", "skip-401");
        var firstSkip = await store.SkipAsync(skip, CancellationToken.None);
        var replayedSkip = await store.SkipAsync(skip, CancellationToken.None);
        Assert.False(firstSkip.Replayed);
        Assert.True(replayedSkip.Replayed);
        Assert.Equal(firstSkip.ResponseJson, replayedSkip.ResponseJson);

        var skipConflict = await Assert.ThrowsAsync<TrainingStateException>(() =>
            store.SkipAsync(
                skip with { RequestFingerprint = "training-skip-conflict" },
                CancellationToken.None));
        Assert.Equal("training_operation_replay_conflict", skipConflict.Code);

        var recovery = RecoveryCommand(
            Now.AddMinutes(3),
            "training-recovery-one",
            "recovery-one");
        var firstRecovery = await store.RecoverAsync(recovery, CancellationToken.None);
        var replayedRecovery = await store.RecoverAsync(recovery, CancellationToken.None);
        Assert.False(firstRecovery.Replayed);
        Assert.True(replayedRecovery.Replayed);
        Assert.Equal(firstRecovery.ResponseJson, replayedRecovery.ResponseJson);

        var recoveryConflict = await Assert.ThrowsAsync<TrainingStateException>(() =>
            store.RecoverAsync(
                recovery with { RequestFingerprint = "training-recovery-conflict" },
                CancellationToken.None));
        Assert.Equal("training_operation_replay_conflict", recoveryConflict.Code);

        // The skip pays the drop box only -- missions were already completed by the clear above.
        var finalAssets = await assets.GetAssetsAsync(UserId, CancellationToken.None);
        Assert.Equal(140, finalAssets.SkillPoints);
        Assert.Equal(10_400 + 5_000, finalAssets.OrdinaryCoin);
        Assert.Equal(20 + 30, finalAssets.FreeCoin);
        Assert.Equal(6, ItemAmount(finalAssets, 3_000_001));
        Assert.Equal(5, ItemAmount(finalAssets, 30_000_006));
        Assert.Equal(1, ItemAmount(finalAssets, TrainingContentCatalog.RecoveryItemId));

        var finalProjection = await store.GetProjectionAsync(
            UserId,
            Now.AddMinutes(4),
            CancellationToken.None);
        Assert.Equal(2, Assert.Single(finalProjection.Categories).RemainingCount);
        Assert.Equal(
            2,
            Assert.Single(finalProjection.Stages, stage => stage.StageId == 401).ClearCount);
        Assert.Equal(
            9,
            (await assets.ListAssetLedgerAsync(UserId, CancellationToken.None)).Count);
    }

    // Training stages are scored by the same three official missions as quest stages, so a
    // two-survivor clear may only bank mission 1011 -- the >=3 and >=4 rewards have to stay
    // available for a later, better run instead of being handed out on the first clear.
    [Fact]
    public async Task SurvivorCountBanksOnlyTheMissionsActuallyAchievedAndPaysEachRewardOnce()
    {
        var assets = CreateAssetStore(recoveryItems: 0);
        var store = new InMemoryTrainingStore(assets);
        await store.InitializeAsync(CancellationToken.None);

        await store.StartAsync(StartCommand(Now, "partial-start"), CancellationToken.None);
        await store.FinishAsync(
            FinishCommand(
                Now.AddMinutes(1),
                "partial-finish",
                "partial-finish-operation",
                survivorCount: 2),
            CancellationToken.None);

        var afterPartial = await assets.GetAssetsAsync(UserId, CancellationToken.None);
        Assert.Equal(20, afterPartial.FreeCoin);
        Assert.Equal(5_200, afterPartial.OrdinaryCoin);
        Assert.Equal(0, ItemAmount(afterPartial, 30_000_006));
        var partialProjection = await store.GetProjectionAsync(
            UserId,
            Now.AddMinutes(2),
            CancellationToken.None);
        Assert.Equal(
            1,
            Assert.Single(partialProjection.Stages, stage => stage.StageId == 401).MissionMask);

        await store.StartAsync(StartCommand(Now.AddMinutes(3), "full-start"), CancellationToken.None);
        await store.FinishAsync(
            FinishCommand(
                Now.AddMinutes(4),
                "full-finish",
                "full-finish-operation",
                survivorCount: 4),
            CancellationToken.None);

        // The replayed victory must not pay mission 1011 a second time.
        var afterFull = await assets.GetAssetsAsync(UserId, CancellationToken.None);
        Assert.Equal(20 + 30, afterFull.FreeCoin);
        Assert.Equal(5_200 + 5_200 + 5_000, afterFull.OrdinaryCoin);
        Assert.Equal(5, ItemAmount(afterFull, 30_000_006));
        var fullProjection = await store.GetProjectionAsync(
            UserId,
            Now.AddMinutes(5),
            CancellationToken.None);
        Assert.Equal(
            TrainingContentCatalog.CompleteMissionMask,
            Assert.Single(fullProjection.Stages, stage => stage.StageId == 401).MissionMask);
    }

    [Fact]
    public async Task FinishReplayRejectsTheSameOperationIdWithAnotherRequest()
    {
        var store = new InMemoryTrainingStore(CreateAssetStore(recoveryItems: 0));
        await store.StartAsync(
            StartCommand(Now, "training-start-conflict"),
            CancellationToken.None);
        var finish = FinishCommand(Now.AddMinutes(1), "training-finish-original", "finish-conflict");
        await store.FinishAsync(finish, CancellationToken.None);

        var exception = await Assert.ThrowsAsync<TrainingStateException>(() =>
            store.FinishAsync(
                finish with { RequestFingerprint = "training-finish-changed" },
                CancellationToken.None));

        Assert.Equal("training_operation_replay_conflict", exception.Code);
    }

    [Fact]
    public async Task LegacySkipAndRecoveryUseOneBoundedTransportReplay()
    {
        var assets = CreateAssetStore(recoveryItems: 3);
        var store = new InMemoryTrainingStore(assets);
        await store.StartAsync(
            StartCommand(Now, "legacy-transport-start"),
            CancellationToken.None);
        await store.FinishAsync(
            FinishCommand(
                Now.AddMinutes(1),
                "legacy-transport-finish",
                "legacy-transport-finish-operation"),
            CancellationToken.None);

        var skipAt = Now.AddMinutes(2);
        var firstSkip = await store.SkipAsync(
            SkipCommand(skipAt, "legacy-skip", "legacy-skip-one", isLegacyOperation: true),
            CancellationToken.None);
        var boundarySkip = await store.SkipAsync(
            SkipCommand(
                skipAt + TrainingOperationPolicy.LegacyReplayWindow,
                "legacy-skip",
                "legacy-skip-two",
                isLegacyOperation: true),
            CancellationToken.None);
        var freshSkip = await store.SkipAsync(
            SkipCommand(
                skipAt + TrainingOperationPolicy.LegacyReplayWindow + TimeSpan.FromMilliseconds(1),
                "legacy-skip",
                "legacy-skip-three",
                isLegacyOperation: true),
            CancellationToken.None);

        Assert.False(firstSkip.Replayed);
        Assert.True(boundarySkip.Replayed);
        Assert.Equal(firstSkip.ResponseJson, boundarySkip.ResponseJson);
        Assert.False(freshSkip.Replayed);
        Assert.NotEqual(firstSkip.ResponseJson, freshSkip.ResponseJson);

        var recoveryAt = Now.AddMinutes(3);
        var firstRecovery = await store.RecoverAsync(
            RecoveryCommand(
                recoveryAt,
                "legacy-recovery",
                "legacy-recovery-one",
                isLegacyOperation: true),
            CancellationToken.None);
        var boundaryRecovery = await store.RecoverAsync(
            RecoveryCommand(
                recoveryAt + TrainingOperationPolicy.LegacyReplayWindow,
                "legacy-recovery",
                "legacy-recovery-two",
                isLegacyOperation: true),
            CancellationToken.None);
        var freshRecovery = await store.RecoverAsync(
            RecoveryCommand(
                recoveryAt + TrainingOperationPolicy.LegacyReplayWindow +
                    TimeSpan.FromMilliseconds(1),
                "legacy-recovery",
                "legacy-recovery-three",
                isLegacyOperation: true),
            CancellationToken.None);

        Assert.False(firstRecovery.Replayed);
        Assert.True(boundaryRecovery.Replayed);
        Assert.Equal(firstRecovery.ResponseJson, boundaryRecovery.ResponseJson);
        Assert.False(freshRecovery.Replayed);
        Assert.NotEqual(firstRecovery.ResponseJson, freshRecovery.ResponseJson);
        Assert.Equal(
            1,
            ItemAmount(
                await assets.GetAssetsAsync(UserId, CancellationToken.None),
                TrainingContentCatalog.RecoveryItemId));
        var projection = await store.GetProjectionAsync(
            UserId,
            recoveryAt.AddMinutes(1),
            CancellationToken.None);
        Assert.Equal(2, Assert.Single(projection.Categories).RemainingCount);
        Assert.Equal(
            3,
            Assert.Single(projection.Stages, stage => stage.StageId == 401).ClearCount);
    }

    [Fact]
    public async Task TokyoFiveOClockResetsDailyCountWhileAnEarlierTicketCanFinish()
    {
        var store = new InMemoryTrainingStore(CreateAssetStore(recoveryItems: 0));
        var beforeReset = new DateTimeOffset(2026, 8, 31, 19, 59, 59, TimeSpan.Zero);
        var afterReset = beforeReset.AddSeconds(2);

        var startCommand = StartCommand(beforeReset, "training-before-reset");
        var start = await store.StartAsync(
            startCommand,
            CancellationToken.None);
        Assert.Equal(new DateOnly(2026, 8, 31), start.Status.BusinessDate);
        Assert.Equal(2, start.Status.RemainingCount);

        var resetProjection = await store.GetProjectionAsync(
            UserId,
            afterReset,
            CancellationToken.None);
        var resetStatus = Assert.Single(resetProjection.Categories);
        Assert.Equal(new DateOnly(2026, 9, 1), resetStatus.BusinessDate);
        Assert.Equal(3, resetStatus.RemainingCount);

        var replayedStart = await store.StartAsync(
            startCommand with { StartedAtUtc = afterReset },
            CancellationToken.None);
        Assert.True(replayedStart.Replayed);
        Assert.Equal(new DateOnly(2026, 9, 1), replayedStart.Status.BusinessDate);
        Assert.Equal(3, replayedStart.Status.RemainingCount);

        var finish = await store.FinishAsync(
            FinishCommand(afterReset, "training-after-reset", "finish-after-reset"),
            CancellationToken.None);
        var finishBody = JsonNode.Parse(finish.ResponseJson)!.AsObject();
        Assert.Equal("3", finishBody["remaining_count"]!.GetValue<string>());

        var expiredStore = new InMemoryTrainingStore(CreateAssetStore(recoveryItems: 0));
        await expiredStore.StartAsync(
            StartCommand(Now, "training-expiring-ticket"),
            CancellationToken.None);
        var expired = await Assert.ThrowsAsync<TrainingStateException>(() =>
            expiredStore.FinishAsync(
                FinishCommand(
                    Now + TrainingContentCatalog.TicketLifetime,
                    "training-expired-finish",
                    "finish-expired"),
                CancellationToken.None));
        Assert.Equal("training_battle_expired", expired.Code);
    }

    [Fact]
    public async Task SkipIsRejectedWhileATrainingBattleIsActive()
    {
        var store = new InMemoryTrainingStore(CreateAssetStore(recoveryItems: 0));
        await store.StartAsync(StartCommand(Now, "first-clear-start"), CancellationToken.None);
        await store.FinishAsync(
            FinishCommand(Now.AddMinutes(1), "first-clear-finish", "first-clear-operation"),
            CancellationToken.None);
        var completedSkip = SkipCommand(
            Now.AddMinutes(2),
            "completed-skip",
            "completed-skip-operation");
        var firstSkip = await store.SkipAsync(completedSkip, CancellationToken.None);
        await store.StartAsync(StartCommand(Now.AddMinutes(3), "active-start"), CancellationToken.None);

        var replayedSkip = await store.SkipAsync(completedSkip, CancellationToken.None);
        Assert.True(replayedSkip.Replayed);
        Assert.Equal(firstSkip.ResponseJson, replayedSkip.ResponseJson);

        var exception = await Assert.ThrowsAsync<TrainingStateException>(() =>
            store.SkipAsync(
                SkipCommand(Now.AddMinutes(4), "skip-during-battle", "skip-active"),
                CancellationToken.None));

        Assert.Equal("training_battle_already_active", exception.Code);
    }

    [Fact]
    public async Task ExpiredActiveTicketDoesNotBlockAFreshSkip()
    {
        var store = new InMemoryTrainingStore(CreateAssetStore(recoveryItems: 0));
        await store.StartAsync(
            StartCommand(Now, "expired-skip-first-start"),
            CancellationToken.None);
        await store.FinishAsync(
            FinishCommand(
                Now.AddMinutes(1),
                "expired-skip-first-finish",
                "expired-skip-first-operation"),
            CancellationToken.None);
        var activeAt = Now.AddMinutes(2);
        await store.StartAsync(
            StartCommand(activeAt, "expired-skip-active-start"),
            CancellationToken.None);

        var skipped = await store.SkipAsync(
            SkipCommand(
                activeAt + TrainingContentCatalog.TicketLifetime,
                "expired-skip-fresh",
                "expired-skip-fresh-operation"),
            CancellationToken.None);

        Assert.False(skipped.Replayed);
        var projection = await store.GetProjectionAsync(
            UserId,
            activeAt + TrainingContentCatalog.TicketLifetime,
            CancellationToken.None);
        Assert.Equal(0, Assert.Single(projection.Categories).RemainingCount);
        Assert.Equal(
            2,
            Assert.Single(projection.Stages, stage => stage.StageId == 401).ClearCount);
    }

    [Fact]
    public async Task DummyAtZeroCountNeverConsumesOrRewardsIncludingReplayAndExpiry()
    {
        var assets = CreateAssetStore(0);
        var store = new InMemoryTrainingStore(assets);
        await store.InitializeAsync(CancellationToken.None);
        await AssertDummyLifecycleAsync(store, assets, UserId,
            (at, key) => StartCommand(at, key),
            (at, key) => FinishCommand(at, key, key));
    }

    internal static async Task AssertDummyLifecycleAsync(ITrainingStore store, IPlayerAssetReader assets,
        long userId, Func<DateTimeOffset, string, TrainingStartCommand> startFactory,
        Func<DateTimeOffset, string, TrainingFinishCommand> finishFactory)
    {
        var at = Now;
        // Spend the three real entries first; practice must work even with zero left.
        for (var i = 0; i < 3; i++)
        {
            await store.StartAsync(startFactory(at, $"ordinary-{i}"), CancellationToken.None);
            await store.FinishAsync(finishFactory(at.AddSeconds(1), $"ordinary-finish-{i}") with
                { IsVictory = false }, CancellationToken.None);
            at = at.AddSeconds(2);
        }
        var before = await assets.GetAssetsAsync(userId, CancellationToken.None);
        foreach (var victory in new[] { false, false, true })
        {
            var start = startFactory(at, $"dummy-{at.Ticks}") with { StageId = 404 };
            var first = await store.StartAsync(start, CancellationToken.None);
            var replay = await store.StartAsync(start, CancellationToken.None);
            Assert.Equal(0, first.Status.RemainingCount);
            Assert.True(replay.Replayed);
            Assert.Equal(first.Ticket.TicketId, replay.Ticket.TicketId);
            var finish = finishFactory(at.AddSeconds(600), $"dummy-finish-{at.Ticks}") with
                { IsVictory = victory, ElapsedSeconds = 600,
                  Enemies = [new TrainingEnemyResult(2, victory ? 0 : 100_000_000_000L)] };
            var result = await store.FinishAsync(finish, CancellationToken.None);
            Assert.True((await store.FinishAsync(finish, CancellationToken.None)).Replayed);
            Assert.Equal(result.ResponseJson,
                (await store.FinishAsync(finish, CancellationToken.None)).ResponseJson);
            at = at.AddMinutes(11);
        }
        var expired = startFactory(at, "dummy-expired") with { StageId = 404 };
        await store.StartAsync(expired, CancellationToken.None);
        await store.StartAsync(expired with { RequestFingerprint = "dummy-after-expiry",
            StartedAtUtc = at + TrainingContentCatalog.TicketLifetime }, CancellationToken.None);
        var after = await assets.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(before.SkillPoints, after.SkillPoints);
        Assert.Equal(before.OrdinaryCoin, after.OrdinaryCoin);
        Assert.Equal(before.FreeCoin, after.FreeCoin);
        Assert.Equal(before.Items, after.Items);
        var projection = await ((ITrainingReadStore)store).GetProjectionAsync(
            userId, at + TrainingContentCatalog.TicketLifetime, CancellationToken.None);
        Assert.Equal(0, Assert.Single(projection.Categories).RemainingCount);
        Assert.Equal(0, Assert.Single(projection.Stages, x => x.StageId == 404).MissionMask);
        var skipError = await Assert.ThrowsAsync<TrainingStateException>(() => store.SkipAsync(
            new TrainingSkipCommand(userId, 404, 1, "dummy-skip", "dummy-skip", at,
                TrainingReleaseCatalog.Revision, RewardReleaseCatalog.Revision, null, SettlementResponse),
            CancellationToken.None));
        Assert.Equal("training_skip_not_supported", skipError.Code);
        Assert.Empty(TrainingContentCatalog.BuildRewardLines(
            TrainingContentCatalog.RequireStage(404), 1, 7, true));
    }

    private static InMemoryBattleSettlementStore CreateAssetStore(int recoveryItems) =>
        new(initialAssetsFactory: _ => new PlayerAssetBalances(
            SkillPoints: 0,
            OrdinaryCoin: 0,
            FreeCoin: 0,
            recoveryItems == 0
                ? []
                : [new PlayerAssetItemBalance(TrainingContentCatalog.RecoveryItemId, recoveryItems)]));

    private static TrainingStartCommand StartCommand(
        DateTimeOffset startedAtUtc,
        string fingerprint) =>
        new(
            UserId,
            "training-session",
            TrainingContentCatalog.CategoryId,
            401,
            [new TrainingDeckPosition(1, 101)],
            fingerprint,
            startedAtUtc,
            TrainingReleaseCatalog.Revision,
            RewardReleaseCatalog.Revision,
            ContentReleaseRevisionId: null);

    private static TrainingFinishCommand FinishCommand(
        DateTimeOffset finishedAtUtc,
        string fingerprint,
        string operationId,
        int survivorCount = 4) =>
        new(
            UserId,
            "training-session",
            fingerprint,
            operationId,
            IsVictory: true,
            ElapsedSeconds: 30,
            [
                new TrainingEnemyResult(1, 0),
                new TrainingEnemyResult(2, 0),
                new TrainingEnemyResult(3, 0)
            ],
            survivorCount,
            finishedAtUtc,
            SettlementResponse);

    private static TrainingSkipCommand SkipCommand(
        DateTimeOffset skippedAtUtc,
        string fingerprint,
        string operationId,
        bool isLegacyOperation = false) =>
        new(
            UserId,
            401,
            SkipCount: 1,
            fingerprint,
            operationId,
            skippedAtUtc,
            TrainingReleaseCatalog.Revision,
            RewardReleaseCatalog.Revision,
            ContentReleaseRevisionId: null,
            SettlementResponse,
            isLegacyOperation);

    private static TrainingRecoveryCommand RecoveryCommand(
        DateTimeOffset recoveredAtUtc,
        string fingerprint,
        string operationId,
        bool isLegacyOperation = false) =>
        new(
            UserId,
            TrainingContentCatalog.CategoryId,
            UseCount: 1,
            fingerprint,
            operationId,
            recoveredAtUtc,
            outcome => new JsonObject
            {
                ["remaining_count"] = outcome.Status.RemainingCount.ToString(),
                ["recovery_item_count"] = ItemAmount(
                    outcome.AfterAssets,
                    TrainingContentCatalog.RecoveryItemId).ToString()
            }.ToJsonString(),
            isLegacyOperation);

    private static string SettlementResponse(TrainingSettlementOutcome outcome) =>
        new JsonObject
        {
            ["clear_count"] = outcome.AfterProgress.ClearCount.ToString(),
            ["remaining_count"] = outcome.Status.RemainingCount.ToString(),
            ["is_first_clear"] = outcome.IsFirstClear ? "1" : "0"
        }.ToJsonString();

    private static long ItemAmount(PlayerAssetBalances assets, long itemId) =>
        assets.Items.SingleOrDefault(item => item.ItemId == itemId)?.Amount ?? 0;
}
