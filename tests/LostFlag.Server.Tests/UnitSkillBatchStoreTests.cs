using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitSkillBatchStoreTests
{
    private static readonly DateTimeOffset RequestedAtUtc =
        new(2026, 9, 5, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task BatchAppliesActiveBaseAndRankThreePassiveWithOneDebit()
    {
        var setup = await CreateRankThreeStoreAsync();
        var entries = ResolveEntries(beforeLevel: 1, afterLevel: 2);

        var result = await setup.Store.LevelUpBatchAsync(
            CreateBatchCommand(setup.Gate.Player, entries),
            (_, skills) => $"{{\"skills\":{skills.Count}}}",
            CancellationToken.None);

        Assert.Equal(UnitSkillLevelUpStatus.Completed, result.Status);
        Assert.All(result.Skills!, skill => Assert.Equal(2, skill.SkillLevel));
        Assert.Equal(3, result.Skills!.Count);
        var ledger = Assert.Single((await setup.Store.ListAssetLedgerAsync(
            setup.Gate.Player.UserId,
            CancellationToken.None)), entry =>
            entry.SourceKind == UnitSkillLevelUpProgressionPolicy.Operation);
        Assert.Equal(201, ledger.SourceId);
        Assert.Equal(-entries.Sum(entry => entry.UseSkillPoints), ledger.Delta);
    }

    [Fact]
    public async Task BatchRejectsTotalShortageWithoutPublishingAnyPlannedSkill()
    {
        var entries = ResolveEntries(beforeLevel: 1, afterLevel: 2);
        var setup = await CreateRankThreeStoreAsync(entries.Sum(entry => entry.UseSkillPoints) - 1);
        var before = await setup.Store.GetUnitSkillsAsync(setup.Gate.Player.UserId, CancellationToken.None);

        var result = await setup.Store.LevelUpBatchAsync(
            CreateBatchCommand(setup.Gate.Player, entries),
            (_, _) => "{\"unexpected\":true}",
            CancellationToken.None);

        Assert.Equal(UnitSkillLevelUpStatus.InsufficientSkillPoints, result.Status);
        Assert.Equal(before, await setup.Store.GetUnitSkillsAsync(
            setup.Gate.Player.UserId,
            CancellationToken.None));
        Assert.DoesNotContain(
            await setup.Store.ListAssetLedgerAsync(setup.Gate.Player.UserId, CancellationToken.None),
            entry => entry.SourceKind == UnitSkillLevelUpProgressionPolicy.Operation);
    }

    [Fact]
    public async Task LaterStaleEntryRollsBackTheEarlierPlan()
    {
        var setup = await CreateRankThreeStoreAsync();
        var initial = ResolveEntries(beforeLevel: 1, afterLevel: 2);
        Assert.Equal(UnitSkillLevelUpStatus.Completed, (await setup.Store.LevelUpBatchAsync(
            CreateBatchCommand(setup.Gate.Player, initial),
            (_, _) => "{\"level\":2}",
            CancellationToken.None)).Status);
        var stale = new[]
        {
            ResolveEntry(skillSlot: 1, beforeLevel: 2, afterLevel: 3),
            ResolveEntry(skillSlot: 2, beforeLevel: 1, afterLevel: 2)
        };

        var result = await setup.Store.LevelUpBatchAsync(
            CreateBatchCommand(setup.Gate.Player, stale),
            (_, _) => "{\"unexpected\":true}",
            CancellationToken.None);

        Assert.NotEqual(UnitSkillLevelUpStatus.Completed, result.Status);
        Assert.All(await setup.Store.GetUnitSkillsAsync(
            setup.Gate.Player.UserId,
            CancellationToken.None), skill => Assert.Equal(2, skill.SkillLevel));
        Assert.Single((await setup.Store.ListAssetLedgerAsync(
            setup.Gate.Player.UserId,
            CancellationToken.None)), entry =>
            entry.SourceKind == UnitSkillLevelUpProgressionPolicy.Operation);
    }

    [Fact]
    public async Task ResponseFailureLeavesSkillsAssetsAndOperationUnchanged()
    {
        var setup = await CreateRankThreeStoreAsync();
        var beforeAssets = await setup.Store.GetAssetsAsync(setup.Gate.Player.UserId, CancellationToken.None);
        var beforeSkills = await setup.Store.GetUnitSkillsAsync(setup.Gate.Player.UserId, CancellationToken.None);
        var command = CreateBatchCommand(setup.Gate.Player, ResolveEntries(1, 2));

        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.Store.LevelUpBatchAsync(
            command,
            (_, _) => throw new InvalidOperationException("response failed"),
            CancellationToken.None));

        var afterAssets = await setup.Store.GetAssetsAsync(
            setup.Gate.Player.UserId,
            CancellationToken.None);
        Assert.Equal(beforeAssets.SkillPoints, afterAssets.SkillPoints);
        Assert.Equal(beforeAssets.OrdinaryCoin, afterAssets.OrdinaryCoin);
        Assert.Equal(beforeAssets.FreeCoin, afterAssets.FreeCoin);
        Assert.Equal(beforeSkills, await setup.Store.GetUnitSkillsAsync(
            setup.Gate.Player.UserId,
            CancellationToken.None));
        Assert.DoesNotContain(
            await setup.Store.ListAssetLedgerAsync(setup.Gate.Player.UserId, CancellationToken.None),
            entry => entry.SourceKind == UnitSkillLevelUpProgressionPolicy.Operation);
    }

    [Fact]
    public async Task SharedOperationIdConflictsAcrossBatchThenSingleAndSingleThenBatch()
    {
        var first = await CreateRankThreeStoreAsync();
        var entries = ResolveEntries(1, 2);
        const string batchThenSingleId = "batch-then-single";
        Assert.Equal(UnitSkillLevelUpStatus.Completed, (await first.Store.LevelUpBatchAsync(
            CreateBatchCommand(first.Gate.Player, entries, batchThenSingleId, "batch-fingerprint"),
            (_, _) => "{\"batch\":true}",
            CancellationToken.None)).Status);
        var singleConflict = await first.Store.LevelUpAsync(
            CreateSingleCommand(first.Gate.Player, entries[0], batchThenSingleId, "single-fingerprint"),
            (_, _) => "{\"unexpected\":true}",
            CancellationToken.None);
        Assert.Equal(UnitSkillLevelUpStatus.Conflict, singleConflict.Status);

        var second = await CreateRankThreeStoreAsync();
        const string singleThenBatchId = "single-then-batch";
        Assert.Equal(UnitSkillLevelUpStatus.Completed, (await second.Store.LevelUpAsync(
            CreateSingleCommand(second.Gate.Player, entries[0], singleThenBatchId, "single-fingerprint"),
            (_, _) => "{\"single\":true}",
            CancellationToken.None)).Status);
        var batchConflict = await second.Store.LevelUpBatchAsync(
            CreateBatchCommand(second.Gate.Player, entries, singleThenBatchId, "batch-fingerprint"),
            (_, _) => "{\"unexpected\":true}",
            CancellationToken.None);
        Assert.Equal(UnitSkillLevelUpStatus.Conflict, batchConflict.Status);
    }

    [Fact]
    public async Task LegacyBatchReplayExpiresAfterFifteenSeconds()
    {
        var time = new TestTimeProvider(RequestedAtUtc);
        var setup = await CreateRankThreeStoreAsync(timeProvider: time);
        var entries = ResolveEntries(1, 2);
        var first = CreateBatchCommand(
            setup.Gate.Player,
            entries,
            "legacy-first",
            "legacy-fingerprint",
            isLegacyOperation: true);
        Assert.Equal(UnitSkillLevelUpStatus.Completed, (await setup.Store.LevelUpBatchAsync(
            first,
            (_, _) => "{\"first\":true}",
            CancellationToken.None)).Status);

        var replay = await setup.Store.LevelUpBatchAsync(
            first with { OperationId = "legacy-replay" },
            (_, _) => throw new InvalidOperationException("must use stored response"),
            CancellationToken.None);
        Assert.Equal(UnitSkillLevelUpStatus.Replayed, replay.Status);

        time.Advance(UnitSkillLevelUpProgressionPolicy.LegacyReplayWindow + TimeSpan.FromTicks(1));
        var expired = await setup.Store.LevelUpBatchAsync(
            first with { OperationId = "legacy-expired" },
            (_, _) => "{\"unexpected\":true}",
            CancellationToken.None);
        Assert.NotEqual(UnitSkillLevelUpStatus.Replayed, expired.Status);
    }

    [Fact]
    public async Task ConcurrentSameIdReplaysOnceAndDifferentIdsDoNotDoubleSpend()
    {
        var same = await CreateRankThreeStoreAsync();
        var entries = ResolveEntries(1, 2);
        var command = CreateBatchCommand(same.Gate.Player, entries, "same-id", "same-fingerprint");
        var sameResults = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            same.Store.LevelUpBatchAsync(command, (_, _) => "{\"ok\":true}", CancellationToken.None))));
        Assert.Contains(sameResults, result => result.Status == UnitSkillLevelUpStatus.Completed);
        Assert.Contains(sameResults, result => result.Status == UnitSkillLevelUpStatus.Replayed);
        Assert.Single((await same.Store.ListAssetLedgerAsync(
            same.Gate.Player.UserId,
            CancellationToken.None)), entry =>
            entry.SourceKind == UnitSkillLevelUpProgressionPolicy.Operation);

        var different = await CreateRankThreeStoreAsync();
        var differentResults = await Task.WhenAll(new[]
        {
            CreateBatchCommand(different.Gate.Player, entries, "different-a", "different-a"),
            CreateBatchCommand(different.Gate.Player, entries, "different-b", "different-b")
        }.Select(item => Task.Run(() => different.Store.LevelUpBatchAsync(
            item,
            (_, _) => "{\"ok\":true}",
            CancellationToken.None))));
        Assert.Equal(1, differentResults.Count(result => result.Status == UnitSkillLevelUpStatus.Completed));
        Assert.Single((await different.Store.ListAssetLedgerAsync(
            different.Gate.Player.UserId,
            CancellationToken.None)), entry =>
            entry.SourceKind == UnitSkillLevelUpProgressionPolicy.Operation);
    }

    private static async Task<(InMemoryBattleSettlementStore Store, TestPlayerGate Gate)> CreateRankThreeStoreAsync(
        int skillPoints = 20_000,
        TimeProvider? timeProvider = null)
    {
        var gate = new TestPlayerGate(CreatePlayer(unitRank: 2));
        var store = new InMemoryBattleSettlementStore(
            gate,
            _ => new PlayerAssetBalances(
                skillPoints,
                OrdinaryCoin: 0,
                FreeCoin: 0,
                Items: [new PlayerAssetItemBalance(9101, 20), new PlayerAssetItemBalance(9102, 20)]),
            timeProvider: timeProvider,
            skillCatalog: UnitSkillLevelUpCatalog.EmbeddedDefault);
        var rank = await store.RankUpAsync(
            new UnitRankUpCommand(
                gate.Player.UserId,
                gate.Player.AccessToken,
                gate.Player.SessionId,
                gate.Player.DeviceUuid,
                UnitId: 201,
                RequestedRank: 3,
                OperationId: $"rank-{Guid.NewGuid():N}",
                RequestFingerprint: $"rank-{Guid.NewGuid():N}",
                RequestedAtUtc: RequestedAtUtc,
                IsLegacyOperation: false,
                CatalogMaximumRank: 5,
                Rule: new UnitRankUpRule(1, 201, 2, 3, 9101, 9102, 1, 0, 0, 0, 0, 0, 0, 0)),
            (_, _, _, _, _, _) => "{\"rank\":3}",
            CancellationToken.None);
        Assert.Equal(UnitRankUpStatus.Completed, rank.Status);
        return (store, gate);
    }

    private static UnitSkillLevelUpBatchCommand CreateBatchCommand(
        PlayerRecord player,
        IReadOnlyList<UnitSkillLevelUpEntry> entries,
        string? operationId = null,
        string? requestFingerprint = null,
        bool isLegacyOperation = false) =>
        new(
            player.UserId,
            player.AccessToken,
            player.SessionId,
            player.DeviceUuid,
            201,
            entries,
            operationId ?? $"batch-{Guid.NewGuid():N}",
            requestFingerprint ?? $"batch-{Guid.NewGuid():N}",
            RequestedAtUtc: RequestedAtUtc,
            IsLegacyOperation: isLegacyOperation);

    private static UnitSkillLevelUpCommand CreateSingleCommand(
        PlayerRecord player,
        UnitSkillLevelUpEntry entry,
        string operationId,
        string requestFingerprint) =>
        new(
            player.UserId,
            player.AccessToken,
            player.SessionId,
            player.DeviceUuid,
            201,
            entry.LearningType,
            entry.SkillSlot,
            entry.SkillId,
            entry.BeforeLevel,
            entry.AfterLevel,
            entry.UseSkillPoints,
            operationId,
            requestFingerprint,
            RequestedAtUtc,
            IsLegacyOperation: false,
            Rule: entry.Rule);

    private static UnitSkillLevelUpEntry[] ResolveEntries(int beforeLevel, int afterLevel) =>
    [
        ResolveEntry(1, beforeLevel, afterLevel),
        ResolveEntry(2, beforeLevel, afterLevel),
        ResolveEntry(UnitSkillLevelUpCatalog.RankPassiveSlot, beforeLevel, afterLevel)
    ];

    private static UnitSkillLevelUpEntry ResolveEntry(int skillSlot, int beforeLevel, int afterLevel)
    {
        Assert.True(UnitSkillLevelUpCatalog.EmbeddedDefault.TryResolve(
            unitId: 201,
            learningType: UnitSkillLevelUpCatalog.LearningType,
            skillSlot: skillSlot,
            beforeLevel: beforeLevel,
            afterLevel: afterLevel,
            unitRank: 3,
            promotionLevel: 0,
            out var rule));
        var resolved = Assert.IsType<UnitSkillLevelUpRule>(rule);
        return new UnitSkillLevelUpEntry(
            resolved.LearningType,
            resolved.SkillSlot,
            resolved.SkillId,
            resolved.BeforeLevel,
            resolved.AfterLevel,
            resolved.SkillPointCost,
            resolved);
    }

    private static PlayerRecord CreatePlayer(int unitRank) =>
        new(
            UserId: 17,
            DeviceUuid: "batch-device",
            AliasId: "batch-alias",
            UserName: "batch",
            CryptoKey: "batch-key",
            AccessToken: "batch-access",
            SessionId: "batch-session",
            IsCreated: true,
            TotalLoginCount: 1,
            LastLoginAt: RequestedAtUtc,
            IntroductionCheckpoint: 0,
            TutorialGachaPlayed: true,
            CheckedFunctionIds: [])
        {
            Units =
            [
                new PlayerUnitRecord(201, RequestedAtUtc, 1, 0, 0, unitRank, 0, false, 0, 0)
            ]
        };

    private sealed class TestTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;

        public override DateTimeOffset GetUtcNow() => current;

        public void Advance(TimeSpan duration) => current += duration;
    }

    private sealed class TestPlayerGate(PlayerRecord player) : IInMemoryPlayerMutationSessionGate
    {
        public PlayerRecord Player { get; private set; } = player;

        public Task<TResult> ExecuteAuthorizedAsync<TResult>(
            long userId,
            string accessToken,
            string sessionId,
            string deviceUuid,
            Func<PlayerRecord, TResult> onAuthorized,
            Func<TResult> onUnauthorized,
            CancellationToken cancellationToken) =>
            Task.FromResult(IsAuthorized(userId, accessToken, sessionId, deviceUuid)
                ? onAuthorized(Player)
                : onUnauthorized());

        public Task<TResult> ExecuteAuthorizedPlayerMutationAsync<TResult>(
            long userId,
            string accessToken,
            string sessionId,
            string deviceUuid,
            Func<PlayerRecord, InMemoryAuthorizedPlayerMutation<TResult>> onAuthorized,
            Func<TResult> onUnauthorized,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsAuthorized(userId, accessToken, sessionId, deviceUuid))
            {
                return Task.FromResult(onUnauthorized());
            }

            var mutation = onAuthorized(Player);
            Player = mutation.UpdatedPlayer;
            return Task.FromResult(mutation.Result);
        }

        private bool IsAuthorized(long userId, string accessToken, string sessionId, string deviceUuid) =>
            userId == Player.UserId &&
            accessToken == Player.AccessToken &&
            sessionId == Player.SessionId &&
            deviceUuid == Player.DeviceUuid;
    }
}
