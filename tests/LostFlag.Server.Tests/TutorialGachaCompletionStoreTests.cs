using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TutorialGachaCompletionStoreTests
{
    [Fact]
    public void PolicyContainsOnlyTheVersionedSixThousandFreeJewelGrant()
    {
        var command = TutorialCompletionRewardPolicy.CreateTransaction(
            42,
            RewardReleaseCatalog.Revision,
            new DateTimeOffset(2026, 8, 27, 8, 0, 0, TimeSpan.Zero));

        Assert.Equal(TutorialCompletionRewardPolicy.OperationKey, command.OperationKey);
        Assert.Equal(
            TutorialCompletionRewardPolicy.TransactionFingerprint,
            command.RequestFingerprint);
        Assert.Contains(
            TutorialCompletionRewardPolicy.RewardComponentRevision,
            command.RequestFingerprint,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            RewardReleaseCatalog.Revision,
            command.RequestFingerprint,
            StringComparison.Ordinal);
        Assert.Equal(TutorialCompletionRewardPolicy.SourceKind, command.SourceKind);
        Assert.Equal(TutorialCompletionRewardPolicy.SourceId, command.SourceId);
        var mutation = Assert.Single(command.Mutations);
        Assert.Equal(1002, mutation.AssortmentType);
        Assert.Equal(0, mutation.AssetId);
        Assert.Equal(6000, mutation.Delta);
        Assert.Contains(
            TutorialCompletionRewardPolicy.RewardComponentRevision,
            RewardReleaseCatalog.ComponentRevisions);
        Assert.Equal("lostflag-rewards-aggregate/v39", RewardReleaseCatalog.Revision);
        Assert.Equal(
            "battle-mainline-ledger-batch-740/v19",
            BattleSettlementStagePolicy.MainlineLedgerBatchRewardComponentRevision);
        Assert.Equal(
            "battle-event-master/v2",
            BattleSettlementStagePolicy.EventRewardComponentRevision);
        Assert.DoesNotContain(
            "battle-mainline-ledger-batch-740/v9",
            RewardReleaseCatalog.ComponentRevisions);
        Assert.Equal(
            [
                FirstNormalStageSettlementPolicy.RewardComponentRevision,
                SecondNormalStageSettlementPolicy.RewardComponentRevision,
                ThirdNormalStageSettlementPolicy.RewardComponentRevision,
                FourthNormalStageSettlementPolicy.RewardComponentRevision,
                FifthNormalStageSettlementPolicy.RewardComponentRevision,
                SixthNormalStageSettlementPolicy.RewardComponentRevision,
                SeventhNormalStageSettlementPolicy.RewardComponentRevision,
                EighthNormalStageSettlementPolicy.RewardComponentRevision,
                NinthNormalStageSettlementPolicy.RewardComponentRevision,
                TenthNormalStageSettlementPolicy.RewardComponentRevision,
                EleventhNormalStageSettlementPolicy.RewardComponentRevision,
                Q205NormalStageSettlementPolicy.RewardComponentRevision,
                Q206NormalStageSettlementPolicy.RewardComponentRevision,
                Q207NormalStageSettlementPolicy.RewardComponentRevision,
                Q208NormalStageSettlementPolicy.RewardComponentRevision,
                Q301NormalStageSettlementPolicy.RewardComponentRevision,
                Q302NormalStageSettlementPolicy.RewardComponentRevision,
                BattleSettlementStagePolicy.MainlineLedgerBatchRewardComponentRevision,
                BattleSettlementStagePolicy.EventRewardComponentRevision,
                ActivityStoryRewardPolicy.RewardComponentRevision,
                PermanentExpeditionRewardPolicy.RewardComponentRevision,
                TrainingContentCatalog.RewardComponentRevision,
                TutorialCompletionRewardPolicy.RewardComponentRevision,
                Event1PointMissionCatalog.Revision
            ],
            RewardReleaseCatalog.ComponentRevisions);
        Assert.DoesNotContain(RewardReleaseCatalog.Revision, RewardReleaseCatalog.ComponentRevisions);
    }

    [Fact]
    public async Task InMemoryLegacyTutorialOnlyRevisionIsRejected()
    {
        var fixture = await CreateFixtureAsync();

        await Assert.ThrowsAsync<TutorialCompletionRewardRevisionUnavailableException>(
            () => fixture.Store.CompleteAsync(
                fixture.Request("lostflag-rewards-p9d-core/v2"),
                CancellationToken.None));

        var player = await fixture.Players.GetByUserIdAsync(
            fixture.Session.UserId,
            CancellationToken.None);
        Assert.NotNull(player);
        Assert.False(player!.TutorialGachaPlayed);
        Assert.Equal(
            TutorialProgression.RestorationInitialCheckpoint,
            player.IntroductionCheckpoint);
        Assert.Equal(
            0,
            (await fixture.Assets.GetAssetsAsync(
                fixture.Session.UserId,
                CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task InMemoryFirstCompletionGrantsSixThousandFreeJewelsAndPersistsMetadata()
    {
        var fixture = await CreateFixtureAsync();

        var completion = await fixture.Store.CompleteAsync(
            fixture.Request(),
            CancellationToken.None);

        Assert.True(completion.IsAuthorized);
        Assert.True(completion.IsFirstCompletion);
        Assert.True(completion.IsRewardGranted);
        Assert.Equal(6000, (await fixture.Assets.GetAssetsAsync(
            fixture.Session.UserId,
            CancellationToken.None)).FreeCoin);
        Assert.True(completion.Player!.TutorialGachaPlayed);
        Assert.Equal(
            TutorialProgress.CompatibilityPostGachaCheckpoint,
            completion.Player.IntroductionCheckpoint);
        Assert.True(completion.Player.TutorialCompletionRewardEligible);
        Assert.Equal(RewardReleaseCatalog.Revision, completion.Player.TutorialCompletionRewardRevision);
        Assert.Equal(fixture.RequestedAtUtc, completion.Player.TutorialCompletionRewardGrantedAtUtc);
    }

    [Fact]
    public async Task InMemoryReplayAndConcurrencyGrantExactlyOnce()
    {
        var fixture = await CreateFixtureAsync();

        var completions = await Task.WhenAll(
            Enumerable.Range(0, 12)
                .Select(_ => fixture.Store.CompleteAsync(
                    fixture.Request(),
                    CancellationToken.None)));

        Assert.Single(completions, completion => completion.IsRewardGranted);
        Assert.Equal(6000, (await fixture.Assets.GetAssetsAsync(
            fixture.Session.UserId,
            CancellationToken.None)).FreeCoin);
        Assert.All(completions, completion => Assert.True(completion.IsAuthorized));
    }

    [Fact]
    public async Task InMemoryEligibleAccountCompletedByAnOlderNodeReceivesCatchUpGrantOnce()
    {
        var fixture = await CreateFixtureAsync();
        var legacyCompletion = await fixture.Players.CompleteTutorialGachaAsync(
            fixture.Session.UserId,
            fixture.Session.AccessToken,
            fixture.Session.SessionId,
            CancellationToken.None);
        Assert.True(legacyCompletion.IsAuthorized);
        Assert.True(legacyCompletion.IsFirstCompletion);

        var catchUp = await fixture.Store.CompleteAsync(
            fixture.Request(),
            CancellationToken.None);
        var replay = await fixture.Store.CompleteAsync(
            fixture.Request(),
            CancellationToken.None);

        Assert.False(catchUp.IsFirstCompletion);
        Assert.True(catchUp.IsRewardGranted);
        Assert.False(replay.IsRewardGranted);
        Assert.Equal(6000, (await fixture.Assets.GetAssetsAsync(
            fixture.Session.UserId,
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task InMemoryCatchUpRepairsMissingMetadataWithoutRegrantingStoredAssets()
    {
        var fixture = await CreateFixtureAsync();
        var preexisting = await fixture.Assets.TransactAsync(
            TutorialCompletionRewardPolicy.CreateTransaction(
                fixture.Session.UserId,
                RewardReleaseCatalog.Revision,
                fixture.RequestedAtUtc.AddMinutes(-1)),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, preexisting.Status);

        var completion = await fixture.Store.CompleteAsync(
            fixture.Request(),
            CancellationToken.None);

        Assert.True(completion.IsAuthorized);
        Assert.False(completion.IsRewardGranted);
        Assert.Equal(
            RewardReleaseCatalog.Revision,
            completion.Player!.TutorialCompletionRewardRevision);
        Assert.Equal(6000, (await fixture.Assets.GetAssetsAsync(
            fixture.Session.UserId,
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task InMemoryWrongRevisionLeavesTutorialAndAssetsUnchanged()
    {
        var fixture = await CreateFixtureAsync();

        await Assert.ThrowsAsync<TutorialCompletionRewardRevisionUnavailableException>(
            () => fixture.Store.CompleteAsync(
                fixture.Request("another-reward-revision"),
                CancellationToken.None));

        var player = await fixture.Players.GetByUserIdAsync(
            fixture.Session.UserId,
            CancellationToken.None);
        var assets = await fixture.Assets.GetAssetsAsync(
            fixture.Session.UserId,
            CancellationToken.None);
        Assert.NotNull(player);
        Assert.False(player!.TutorialGachaPlayed);
        Assert.Equal(TutorialProgression.RestorationInitialCheckpoint, player.IntroductionCheckpoint);
        Assert.Null(player.TutorialCompletionRewardRevision);
        Assert.Null(player.TutorialCompletionRewardGrantedAtUtc);
        Assert.Equal(0, assets.FreeCoin);
    }

    [Theory]
    [InlineData("wrong-access-token", null, null)]
    [InlineData(null, "wrong-session", null)]
    [InlineData(null, null, "wrong-device")]
    public async Task InMemoryInvalidSessionIdentityCannotCompleteOrReceiveReward(
        string? accessToken,
        string? sessionId,
        string? deviceUuid)
    {
        var fixture = await CreateFixtureAsync();
        var valid = fixture.Request();

        var completion = await fixture.Store.CompleteAsync(
            valid with
            {
                AccessToken = accessToken ?? valid.AccessToken,
                SessionId = sessionId ?? valid.SessionId,
                DeviceUuid = deviceUuid ?? valid.DeviceUuid
            },
            CancellationToken.None);

        Assert.False(completion.IsAuthorized);
        Assert.Equal(0, (await fixture.Assets.GetAssetsAsync(
            fixture.Session.UserId,
            CancellationToken.None)).FreeCoin);
        var player = await fixture.Players.GetByUserIdAsync(
            fixture.Session.UserId,
            CancellationToken.None);
        Assert.NotNull(player);
        Assert.False(player!.TutorialGachaPlayed);
    }

    private static async Task<Fixture> CreateFixtureAsync()
    {
        var players = new InMemoryPlayerStore();
        var assets = new InMemoryBattleSettlementStore();
        var store = new InMemoryTutorialGachaCompletionStore(players, assets);
        var pending = await players.GetOrCreatePendingAsync(
            $"tutorial-completion-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await players.LoginAsync(pending.UserId, CancellationToken.None);
        return new Fixture(
            players,
            assets,
            store,
            session,
            new DateTimeOffset(2026, 8, 27, 8, 0, 0, TimeSpan.Zero));
    }

    private sealed record Fixture(
        InMemoryPlayerStore Players,
        InMemoryBattleSettlementStore Assets,
        InMemoryTutorialGachaCompletionStore Store,
        PlayerRecord Session,
        DateTimeOffset RequestedAtUtc)
    {
        public TutorialGachaCompletionRequest Request(
            string rewardRevision = RewardReleaseCatalog.Revision) =>
            new(
                Session.UserId,
                Session.AccessToken,
                Session.SessionId,
                Session.DeviceUuid,
                rewardRevision,
                RequestedAtUtc);
    }
}
