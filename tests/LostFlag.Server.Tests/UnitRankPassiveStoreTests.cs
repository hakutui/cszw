using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitRankPassiveStoreTests
{
    private static readonly DateTimeOffset RequestedAtUtc =
        new(2026, 9, 5, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RankTwoToThreePublishesTheRankPassiveInTheResponseAndStore()
    {
        var gate = new TestPlayerGate(CreatePlayer(unitRank: 2));
        var store = CreateStore(gate);

        PlayerUnitSkillRecord[]? responseSkills = null;
        var result = await store.RankUpAsync(
            CreateRankCommand(gate.Player, beforeRank: 2, afterRank: 3),
            (_, skills, _, _, _, _) =>
            {
                responseSkills = skills.ToArray();
                return "{\"rank\":3}";
            },
            CancellationToken.None);

        Assert.Equal(UnitRankUpStatus.Completed, result.Status);
        var expected = ResolveRankPassive(unitRank: 3, beforeLevel: 1, afterLevel: 2);
        var responseSkill = Assert.Single(responseSkills!);
        Assert.Equal(
            (UnitSkillLevelUpCatalog.LearningType, UnitSkillLevelUpCatalog.RankPassiveSlot,
                expected.SkillId, 1),
            (responseSkill.LearningType, responseSkill.SkillSlot, responseSkill.SkillId,
                responseSkill.SkillLevel));
        Assert.Equal(responseSkills, await store.GetUnitSkillsAsync(gate.Player.UserId, CancellationToken.None));
    }

    [Fact]
    public async Task RankThreeToFourPreservesTheExistingRankPassiveLevel()
    {
        var gate = new TestPlayerGate(CreatePlayer(unitRank: 2));
        var store = CreateStore(gate);
        await RankUpAsync(store, gate, beforeRank: 2, afterRank: 3);

        var levelUpRule = ResolveRankPassive(unitRank: 3, beforeLevel: 1, afterLevel: 2);
        var levelUp = await store.LevelUpAsync(
            CreateLevelUpCommand(gate.Player, levelUpRule),
            (_, _) => "{\"level\":2}",
            CancellationToken.None);
        Assert.Equal(UnitSkillLevelUpStatus.Completed, levelUp.Status);

        await RankUpAsync(store, gate, beforeRank: 3, afterRank: 4);

        var skill = Assert.Single(await store.GetUnitSkillsAsync(gate.Player.UserId, CancellationToken.None));
        Assert.Equal(2, skill.SkillLevel);
    }

    [Fact]
    public async Task RankPassiveLevelUpRequiresThePersistedMatchingRow()
    {
        var missingGate = new TestPlayerGate(CreatePlayer(unitRank: 3));
        var missingStore = CreateStore(missingGate);
        var rule = ResolveRankPassive(unitRank: 3, beforeLevel: 1, afterLevel: 2);

        var missing = await missingStore.LevelUpAsync(
            CreateLevelUpCommand(missingGate.Player, rule),
            (_, _) => "{\"unexpected\":true}",
            CancellationToken.None);
        Assert.Equal(UnitSkillLevelUpStatus.SkillLocked, missing.Status);
        Assert.Throws<ArgumentException>(() => UnitSkillLevelUpProgressionPolicy.Validate(
            CreateLevelUpCommand(missingGate.Player, rule with { SkillId = rule.SkillId + 1 })));

        var actualGate = new TestPlayerGate(CreatePlayer(unitRank: 2));
        var actualStore = CreateStore(actualGate);
        await RankUpAsync(actualStore, actualGate, beforeRank: 2, afterRank: 3);
        var actual = await actualStore.LevelUpAsync(
            CreateLevelUpCommand(actualGate.Player, rule),
            (_, _) => "{\"level\":2}",
            CancellationToken.None);
        Assert.Equal(UnitSkillLevelUpStatus.Completed, actual.Status);
    }

    [Fact]
    public async Task RankPassiveInsertIsAtomicOnResponseFailureAndRankReplayReturnsStoredResponse()
    {
        var gate = new TestPlayerGate(CreatePlayer(unitRank: 2));
        var store = CreateStore(gate);
        var failedCommand = CreateRankCommand(gate.Player, beforeRank: 2, afterRank: 3);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RankUpAsync(
            failedCommand,
            (_, _, _, _, _, _) => throw new InvalidOperationException("response failed"),
            CancellationToken.None));
        Assert.Equal(2, Assert.Single(gate.Player.Units).UnitRank);
        Assert.Empty(await store.GetUnitSkillsAsync(gate.Player.UserId, CancellationToken.None));

        var completedCommand = CreateRankCommand(gate.Player, beforeRank: 2, afterRank: 3);
        var completed = await store.RankUpAsync(
            completedCommand,
            (_, _, _, _, _, _) => "{\"rank\":3}",
            CancellationToken.None);
        var replay = await store.RankUpAsync(
            completedCommand,
            (_, _, _, _, _, _) => throw new InvalidOperationException("replay rebuilt response"),
            CancellationToken.None);

        Assert.Equal(UnitRankUpStatus.Completed, completed.Status);
        Assert.Equal(UnitRankUpStatus.Replayed, replay.Status);
        Assert.Equal(completed.StoredResponseJson, replay.StoredResponseJson);
        Assert.Single(await store.GetUnitSkillsAsync(gate.Player.UserId, CancellationToken.None));
    }

    private static InMemoryBattleSettlementStore CreateStore(TestPlayerGate gate) =>
        new(
            gate,
            _ => new PlayerAssetBalances(
                SkillPoints: 20_000,
                OrdinaryCoin: 0,
                FreeCoin: 0,
                Items: [new PlayerAssetItemBalance(9101, 20), new PlayerAssetItemBalance(9102, 20)]),
            skillCatalog: UnitSkillLevelUpCatalog.EmbeddedDefault);

    private static async Task RankUpAsync(
        InMemoryBattleSettlementStore store,
        TestPlayerGate gate,
        int beforeRank,
        int afterRank)
    {
        var result = await store.RankUpAsync(
            CreateRankCommand(gate.Player, beforeRank, afterRank),
            (_, _, _, _, _, _) => $"{{\"rank\":{afterRank}}}",
            CancellationToken.None);
        Assert.Equal(UnitRankUpStatus.Completed, result.Status);
    }

    private static UnitRankUpCommand CreateRankCommand(
        PlayerRecord player,
        int beforeRank,
        int afterRank) =>
        new(
            player.UserId,
            player.AccessToken,
            player.SessionId,
            player.DeviceUuid,
            UnitId: 201,
            RequestedRank: afterRank,
            OperationId: $"rank-passive-{Guid.NewGuid():N}",
            RequestFingerprint: $"rank-passive-{Guid.NewGuid():N}",
            RequestedAtUtc: RequestedAtUtc,
            IsLegacyOperation: false,
            CatalogMaximumRank: 5,
            Rule: new UnitRankUpRule(
                SourceId: 1,
                UnitId: 201,
                BeforeRank: beforeRank,
                AfterRank: afterRank,
                SegmentItemId: 9101,
                CommonMaterialItemId: 9102,
                TotalMaterialCost: 1,
                EquipSlotNum: 0,
                SkillStepMaxLevel: 0,
                SkillPassiveMaxLevel: 0,
                AdditionalMaxHp: 0,
                AdditionalAttack: 0,
                AdditionalDefense: 0,
                AdditionalRatio: 0));

    private static UnitSkillLevelUpCommand CreateLevelUpCommand(
        PlayerRecord player,
        UnitSkillLevelUpRule rule) =>
        new(
            player.UserId,
            player.AccessToken,
            player.SessionId,
            player.DeviceUuid,
            rule.UnitId,
            rule.LearningType,
            rule.SkillSlot,
            rule.SkillId,
            rule.BeforeLevel,
            rule.AfterLevel,
            rule.SkillPointCost,
            $"rank-passive-level-{Guid.NewGuid():N}",
            $"rank-passive-level-{Guid.NewGuid():N}",
            RequestedAtUtc: RequestedAtUtc,
            IsLegacyOperation: false,
            Rule: rule);

    private static UnitSkillLevelUpRule ResolveRankPassive(
        int unitRank,
        int beforeLevel,
        int afterLevel)
    {
        Assert.True(UnitSkillLevelUpCatalog.EmbeddedDefault.TryResolve(
            unitId: 201,
            learningType: UnitSkillLevelUpCatalog.LearningType,
            skillSlot: UnitSkillLevelUpCatalog.RankPassiveSlot,
            beforeLevel: beforeLevel,
            afterLevel: afterLevel,
            unitRank: unitRank,
            promotionLevel: 0,
            out var rule));
        return Assert.IsType<UnitSkillLevelUpRule>(rule);
    }

    private static PlayerRecord CreatePlayer(int unitRank) =>
        new(
            UserId: 17,
            DeviceUuid: "rank-passive-device",
            AliasId: "rank-passive-alias",
            UserName: "rank-passive",
            CryptoKey: "rank-passive-key",
            AccessToken: "rank-passive-access",
            SessionId: "rank-passive-session",
            IsCreated: true,
            TotalLoginCount: 1,
            LastLoginAt: RequestedAtUtc,
            IntroductionCheckpoint: 0,
            TutorialGachaPlayed: true,
            CheckedFunctionIds: [])
        {
            Units =
            [
                new PlayerUnitRecord(
                    UnitId: 201,
                    GotAt: RequestedAtUtc,
                    Level: 1,
                    Exp: 0,
                    PromotionLevel: 0,
                    UnitRank: unitRank,
                    SkillMaxStep: 0,
                    IsViewPromotion: false,
                    SynonymMaxHp: 0,
                    SynonymAttack: 0)
            ]
        };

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
