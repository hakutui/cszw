using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PlayerStoreTests
{
    [Fact]
    public async Task DefaultModeStartsNewPlayerFromCheckpointZero()
    {
        var options = new LostFlagOptions();
        var store = new InMemoryPlayerStore(Options.Create(options));

        var player = await store.GetOrCreatePendingAsync(
            $"store-tutorial-restoration-{Guid.NewGuid():N}",
            CancellationToken.None);

        Assert.Equal(0, player.IntroductionCheckpoint);
        Assert.Equal("1", options.NewUserAuthCode);
    }

    [Fact]
    public async Task CompatibilityModeAtomicallySkipsTutorialAndExistingAccountBranch()
    {
        var options = new LostFlagOptions { TutorialMode = TutorialRunMode.CompatibilitySkip };
        var store = new InMemoryPlayerStore(Options.Create(options));

        var player = await store.GetOrCreatePendingAsync(
            $"store-tutorial-compatibility-{Guid.NewGuid():N}",
            CancellationToken.None);

        Assert.Equal(20, player.IntroductionCheckpoint);
        Assert.Equal("0", options.NewUserAuthCode);
    }

    [Fact]
    public async Task NewPlayerHasExpectedStarterUnitsAndHomepageFavorite()
    {
        Assert.Equal(new[] { 101, 201 }, CompatibilityPlayerDefaults.StarterUnitIds);
        Assert.Equal(201, CompatibilityPlayerDefaults.FavoriteUnitId);

        var store = new InMemoryPlayerStore();
        var player = await store.GetOrCreatePendingAsync(
            $"store-home-{Guid.NewGuid():N}",
            CancellationToken.None);

        Assert.Equal(CompatibilityPlayerDefaults.FavoriteUnitId, player.FavoriteUnitId);
        Assert.False(player.IsFavoriteUnitPromotion);
        Assert.Equal(CompatibilityPlayerDefaults.HomeBackgroundId, player.HomeBackgroundId);
        Assert.Equal(CompatibilityPlayerDefaults.HomeBgmId, player.HomeBgmId);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
            player.HomeBackgroundEntitlementItemIds);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBgmItemIds,
            player.HomeBgmEntitlementItemIds);
        AssertStarterUnits(player.Units);
        AssertStarterDeck(player.Decks);

        var loggedIn = await store.LoginAsync(player.UserId, CancellationToken.None);
        Assert.Equal(player.FavoriteUnitId, loggedIn.FavoriteUnitId);
        Assert.Equal(player.HomeBackgroundId, loggedIn.HomeBackgroundId);
        Assert.Equal(player.HomeBgmId, loggedIn.HomeBgmId);
        AssertStarterUnits(loggedIn.Units);
        AssertStarterDeck(loggedIn.Decks);
    }

    [Fact]
    public async Task InMemoryHomeCustomizationFiltersUnknownIdsAndPersistsPublicSelections()
    {
        var store = new InMemoryPlayerStore(
            homeCustomizationOptionsAccessor: Options.Create(
                new HomeCustomizationOptions
                {
                    LocalCompatibilityInitialBackgroundItemIds = [16000118, 16000001],
                    LocalCompatibilityInitialBgmItemIds = [17000002, 17000001, 17000003]
                }));
        var player = await store.GetOrCreatePendingAsync(
            $"store-home-customization-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await store.LoginAsync(player.UserId, CancellationToken.None);

        Assert.Equal(new[] { 16000001 }, session.HomeBackgroundEntitlementItemIds);
        Assert.Equal(new[] { 17000001, 17000003 }, session.HomeBgmEntitlementItemIds);
        Assert.Equal(17000003, session.HomeBgmId);
        Assert.Null(
            await store.SetHomeBackgroundAsync(
                session.UserId,
                session.AccessToken,
                session.SessionId,
                16000118,
                CancellationToken.None));
        Assert.Null(
            await store.SetHomeBgmAsync(
                session.UserId,
                session.AccessToken,
                session.SessionId,
                17000002,
                CancellationToken.None));

        var savedBackground = await store.SetHomeBackgroundAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            16000001,
            CancellationToken.None);
        var savedBgm = await store.SetHomeBgmAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            17000001,
            CancellationToken.None);

        Assert.NotNull(savedBackground);
        Assert.NotNull(savedBgm);
        Assert.Equal(16000001, savedBgm!.HomeBackgroundId);
        Assert.Equal(17000001, savedBgm.HomeBgmId);
        var reloaded = await store.GetByUserIdAsync(player.UserId, CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.Equal(16000001, reloaded!.HomeBackgroundId);
        Assert.Equal(17000001, reloaded.HomeBgmId);
        Assert.Equal(new[] { 16000001 }, reloaded.HomeBackgroundEntitlementItemIds);
        Assert.Equal(new[] { 17000001, 17000003 }, reloaded.HomeBgmEntitlementItemIds);
    }

    [Fact]
    public async Task InMemoryLoginPreservesExistingHomeAndProfileSelections()
    {
        var store = new InMemoryPlayerStore();
        var player = await store.GetOrCreatePendingAsync(
            $"store-profile-home-persistence-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await store.LoginAsync(player.UserId, CancellationToken.None);
        var profile = new PlayerProfileSettingRecord(
            "speaker",
            "comment",
            2,
            HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId,
            HomeCustomizationOptions.VerifiedCompatibilityBgmItemId,
            [
                new PlayerProfileCharacterRecord(
                    LayerType: 0,
                    UnitId: 201,
                    ItemId: 0,
                    CharacterVariationId: 0,
                    FaceId: 0,
                    DisplayType: 0,
                    IsDarken: 0,
                    FanType: 0,
                    ScalePercent: 100,
                    PositionX: 0,
                    PositionY: 0,
                    Angle: 0)
            ]);

        var saved = await store.SetProfileSettingAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            profile,
            CancellationToken.None);
        Assert.NotNull(saved);

        var relogin = await store.LoginAsync(session.UserId, CancellationToken.None);

        Assert.Equal(HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId, relogin.HomeBackgroundId);
        Assert.Equal(HomeCustomizationOptions.VerifiedCompatibilityBgmItemId, relogin.HomeBgmId);
        Assert.NotNull(relogin.ProfileSetting);
        Assert.Equal(profile.BackgroundId, relogin.ProfileSetting!.BackgroundId);
        Assert.Equal(profile.BgmId, relogin.ProfileSetting.BgmId);
        Assert.Equal(201, Assert.Single(relogin.ProfileSetting.Characters).UnitId);
    }

    [Fact]
    public async Task InMemoryEmptyHomeSeedsReceiveTheCompletePublicAlphaCatalog()
    {
        var options = new[]
        {
            new HomeCustomizationOptions
            {
                LocalCompatibilityInitialBackgroundItemIds = [],
                LocalCompatibilityInitialBgmItemIds = []
            },
            new HomeCustomizationOptions()
        };

        foreach (var option in options)
        {
            var store = new InMemoryPlayerStore(
                homeCustomizationOptionsAccessor: Options.Create(option));
            var player = await store.GetOrCreatePendingAsync(
                $"store-home-customization-repair-{Guid.NewGuid():N}",
                CancellationToken.None);

            Assert.Equal(
                HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
                player.HomeBackgroundEntitlementItemIds);
            Assert.Equal(
                HomeCustomizationOptions.PublicAlphaBgmItemIds,
                player.HomeBgmEntitlementItemIds);
            Assert.Equal(16000001, player.HomeBackgroundId);
            Assert.Equal(17000003, player.HomeBgmId);
        }
    }

    [Fact]
    public async Task NormalDeckSaveRequiresCurrentSessionAndPersistsIntentionalClear()
    {
        var store = new InMemoryPlayerStore();
        var player = await store.GetOrCreatePendingAsync(
            $"store-decks-{Guid.NewGuid():N}",
            CancellationToken.None);
        var staleSession = await store.LoginAsync(player.UserId, CancellationToken.None);
        var currentSession = await store.LoginAsync(player.UserId, CancellationToken.None);

        var rejected = await store.ReplaceNormalDecksAsync(
            staleSession.UserId,
            staleSession.AccessToken,
            staleSession.SessionId,
            [new PlayerDeckRecord(1, [new PlayerDeckPositionRecord(1, 101)])],
            CancellationToken.None);
        Assert.Null(rejected);

        var saved = await store.ReplaceNormalDecksAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            [
                new PlayerDeckRecord(
                    1,
                    [
                        new PlayerDeckPositionRecord(2, 101),
                        new PlayerDeckPositionRecord(
                            1,
                            201,
                            [new PlayerDeckEquipmentRecord(1, 700001)])
                    ])
            ],
            CancellationToken.None);
        Assert.NotNull(saved);
        Assert.Equal(
            new[] { (1, 201), (2, 101) },
            saved!.Decks.Single().Positions.Select(position => (position.Pos, position.UnitId)));
        Assert.Equal(
            new PlayerDeckEquipmentRecord(1, 700001),
            Assert.Single(saved.Decks.Single().Positions.Single(position => position.Pos == 1).Equipments));

        var cleared = await store.ReplaceNormalDecksAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            [new PlayerDeckRecord(1, [])],
            CancellationToken.None);
        Assert.NotNull(cleared);
        var emptyDeck = Assert.Single(cleared!.Decks);
        Assert.Equal(CompatibilityPlayerDefaults.StarterDeckId, emptyDeck.DeckId);
        Assert.Empty(emptyDeck.Positions);

        var reloaded = await store.GetByUserIdAsync(player.UserId, CancellationToken.None);
        Assert.NotNull(reloaded);
        emptyDeck = Assert.Single(reloaded!.Decks);
        Assert.Equal(CompatibilityPlayerDefaults.StarterDeckId, emptyDeck.DeckId);
        Assert.Empty(emptyDeck.Positions);
    }

    [Fact]
    public async Task TutorialGachaCompletionIsAtomicAndIdempotent()
    {
        var store = new InMemoryPlayerStore(
            Options.Create(
                new LostFlagOptions
                {
                    TutorialMode = TutorialRunMode.CompatibilitySkip
                }));
        var player = await store.GetOrCreatePendingAsync(
            $"store-test-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await store.LoginAsync(player.UserId, CancellationToken.None);

        using var start = new ManualResetEventSlim(false);
        var completionTasks = Enumerable.Range(0, 16)
            .Select(
                _ => Task.Factory.StartNew(
                    () =>
                    {
                        start.Wait();
                        return store.CompleteTutorialGachaAsync(
                            session.UserId,
                            session.AccessToken,
                            session.SessionId,
                            CancellationToken.None).GetAwaiter().GetResult();
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default))
            .ToArray();
        start.Set();
        var completions = await Task.WhenAll(completionTasks);

        Assert.Single(completions, completion => completion.IsFirstCompletion);
        Assert.All(completions, completion => Assert.True(completion.IsAuthorized));
        Assert.All(completions, completion => Assert.NotNull(completion.Player));
        Assert.All(completions, completion => Assert.True(completion.Player!.TutorialGachaPlayed));
        Assert.All(
            completions,
            completion => Assert.Equal(
                TutorialProgress.CompatibilityPostGachaCheckpoint,
                completion.Player!.IntroductionCheckpoint));
    }

    [Fact]
    public async Task RestorationTutorialGachaCompletionRepairsLegacySplitState()
    {
        var store = new InMemoryPlayerStore();
        var player = await store.GetOrCreatePendingAsync(
            $"store-restoration-gacha-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await store.LoginAsync(player.UserId, CancellationToken.None);

        var seeded = await ((IInMemoryPlayerMutationSessionGate)store)
            .ExecuteAuthorizedPlayerMutationAsync(
                session.UserId,
                session.AccessToken,
                session.SessionId,
                session.DeviceUuid,
                current => new InMemoryAuthorizedPlayerMutation<bool>(
                    current with
                    {
                        IntroductionCheckpoint = TutorialProgression.CompatibilityInitialCheckpoint,
                        TutorialGachaPlayed = true
                    },
                    true),
                () => false,
                CancellationToken.None);
        Assert.True(seeded);

        var completion = await store.CompleteTutorialGachaAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            CancellationToken.None);

        Assert.True(completion.IsAuthorized);
        Assert.False(completion.IsFirstCompletion);
        Assert.True(completion.Player!.TutorialGachaPlayed);
        Assert.Equal(
            TutorialProgress.CompatibilityPostGachaCheckpoint,
            completion.Player.IntroductionCheckpoint);

        var replay = await store.CompleteTutorialGachaAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            CancellationToken.None);

        Assert.True(replay.IsAuthorized);
        Assert.False(replay.IsFirstCompletion);
        Assert.Equal(
            TutorialProgress.CompatibilityPostGachaCheckpoint,
            replay.Player!.IntroductionCheckpoint);
    }

    [Fact]
    public async Task RestorationTutorialGachaCompletionRepairsCheckpointOnlyCompletionWithoutReplay()
    {
        var store = new InMemoryPlayerStore();
        var player = await store.GetOrCreatePendingAsync(
            $"store-restoration-checkpoint-only-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await store.LoginAsync(player.UserId, CancellationToken.None);

        await ((IInMemoryPlayerMutationSessionGate)store).ExecuteAuthorizedPlayerMutationAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            session.DeviceUuid,
            current => new InMemoryAuthorizedPlayerMutation<bool>(
                current with
                {
                    IntroductionCheckpoint = TutorialProgress.CompatibilityPostGachaCheckpoint,
                    TutorialGachaPlayed = false
                },
                true),
            () => false,
            CancellationToken.None);

        var completion = await store.CompleteTutorialGachaAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            CancellationToken.None);

        Assert.True(completion.IsAuthorized);
        Assert.False(completion.IsFirstCompletion);
        Assert.True(completion.Player!.TutorialGachaPlayed);
        Assert.Equal(
            TutorialProgress.CompatibilityPostGachaCheckpoint,
            completion.Player.IntroductionCheckpoint);
    }

    [Theory]
    [InlineData(0, 1, false)]
    [InlineData(0, 2, true)]
    [InlineData(0, 3, true)]
    [InlineData(1, 3, true)]
    [InlineData(2, 3, true)]
    [InlineData(3, 4, true)]
    [InlineData(6, 7, true)]
    [InlineData(0, 7, false)]
    [InlineData(7, 8, true)]
    [InlineData(7, 9, true)]
    [InlineData(7, 10, false)]
    [InlineData(8, 9, true)]
    [InlineData(9, 10, true)]
    [InlineData(10, 11, true)]
    [InlineData(11, 12, true)]
    [InlineData(12, 13, true)]
    [InlineData(13, 14, true)]
    [InlineData(14, 15, true)]
    [InlineData(15, 16, true)]
    [InlineData(16, 17, true)]
    [InlineData(15, 17, false)]
    [InlineData(16, 18, false)]
    [InlineData(17, 18, true)]
    [InlineData(17, 19, false)]
    [InlineData(18, 19, true)]
    [InlineData(10, 20, false)]
    [InlineData(11, 20, false)]
    [InlineData(12, 20, false)]
    [InlineData(13, 20, false)]
    [InlineData(14, 20, false)]
    [InlineData(15, 20, false)]
    [InlineData(16, 20, false)]
    [InlineData(17, 20, false)]
    [InlineData(18, 20, false)]
    [InlineData(19, 20, true)]
    [InlineData(7, 20, false)]
    [InlineData(8, 20, false)]
    [InlineData(9, 20, false)]
    [InlineData(20, 21, true)]
    public void RestorationCheckpointPolicyIsEvidenceBounded(
        int currentCheckpoint,
        int requestedCheckpoint,
        bool expected)
    {
        Assert.Equal(
            expected,
            TutorialProgression.CanAcceptClientTransition(
                TutorialRunMode.Restoration,
                currentCheckpoint,
                requestedCheckpoint));
    }

    [Theory]
    [InlineData(TutorialRunMode.Restoration, 9, 8, false)]
    [InlineData(TutorialRunMode.Restoration, 9, 9, false)]
    [InlineData(TutorialRunMode.Restoration, 9, 10, false)]
    [InlineData(TutorialRunMode.Restoration, 10, 20, false)]
    [InlineData(TutorialRunMode.Restoration, 20, 21, true)]
    [InlineData(TutorialRunMode.CompatibilitySkip, 0, 20, true)]
    public void TutorialFinishPolicyDoesNotInferUnobservedRestorationProgress(
        TutorialRunMode mode,
        int currentCheckpoint,
        int requestedCheckpoint,
        bool expected)
    {
        Assert.Equal(
            expected,
            TutorialProgression.CanAcceptClientFinishTransition(
                mode,
                currentCheckpoint,
                requestedCheckpoint));
    }

    [Fact]
    public async Task TutorialGachaCompletionRejectsRotatedCredentials()
    {
        var store = new InMemoryPlayerStore();
        var player = await store.GetOrCreatePendingAsync(
            $"store-rotation-{Guid.NewGuid():N}",
            CancellationToken.None);
        var authenticatedSnapshot = await store.LoginAsync(player.UserId, CancellationToken.None);
        var rotated = await store.LoginAsync(player.UserId, CancellationToken.None);

        var rejected = await store.CompleteTutorialGachaAsync(
            authenticatedSnapshot.UserId,
            authenticatedSnapshot.AccessToken,
            authenticatedSnapshot.SessionId,
            CancellationToken.None);

        Assert.False(rejected.IsAuthorized);
        Assert.False(rejected.IsFirstCompletion);
        Assert.Null(rejected.Player);
        Assert.False((await store.GetByUserIdAsync(player.UserId, CancellationToken.None))!.TutorialGachaPlayed);

        var currentSessionCompletion = await store.CompleteTutorialGachaAsync(
            rotated.UserId,
            rotated.AccessToken,
            rotated.SessionId,
            CancellationToken.None);
        Assert.True(currentSessionCompletion.IsAuthorized);
        Assert.True(currentSessionCompletion.IsFirstCompletion);
    }

    [Fact]
    public async Task MarkCreatedRequiresCurrentAccessTokenAndIsIdempotent()
    {
        var store = new InMemoryPlayerStore();
        var pending = await store.GetOrCreatePendingAsync(
            $"store-create-rotation-{Guid.NewGuid():N}",
            CancellationToken.None);
        var rotated = await store.RevokeGameSessionAsync(
            pending.UserId,
            CancellationToken.None);

        Assert.NotNull(rotated);
        Assert.False(rotated!.IsCreated);
        Assert.NotEqual(pending.AccessToken, rotated.AccessToken);

        var rejected = await store.MarkCreatedAsync(
            pending.UserId,
            pending.AccessToken,
            CancellationToken.None);
        Assert.Null(rejected);
        Assert.False(
            (await store.GetByUserIdAsync(pending.UserId, CancellationToken.None))!
                .IsCreated);

        var created = await store.MarkCreatedAsync(
            rotated.UserId,
            rotated.AccessToken,
            CancellationToken.None);
        Assert.NotNull(created);
        Assert.True(created!.IsCreated);

        var replay = await store.MarkCreatedAsync(
            rotated.UserId,
            rotated.AccessToken,
            CancellationToken.None);
        Assert.NotNull(replay);
        Assert.True(replay!.IsCreated);
    }

    [Fact]
    public async Task CheckedFunctionIdsAreNormalizedAndRequireCurrentSession()
    {
        var store = new InMemoryPlayerStore();
        var player = await store.GetOrCreatePendingAsync(
            $"store-functions-{Guid.NewGuid():N}",
            CancellationToken.None);
        var staleSession = await store.LoginAsync(player.UserId, CancellationToken.None);
        var currentSession = await store.LoginAsync(player.UserId, CancellationToken.None);

        var rejected = await store.ReplaceCheckedFunctionIdsAsync(
            staleSession.UserId,
            staleSession.AccessToken,
            staleSession.SessionId,
            new[] { 60 },
            CancellationToken.None);
        Assert.Null(rejected);

        var updated = await store.ReplaceCheckedFunctionIdsAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            new[] { 60, 10, 60 },
            CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal(new[] { 10, 60 }, updated!.CheckedFunctionIds);
        Assert.Equal(
            new[] { 10, 60 },
            (await store.GetByUserIdAsync(player.UserId, CancellationToken.None))!
                .CheckedFunctionIds);
    }

    [Fact]
    public async Task IntroductionCheckpointAdvancesMonotonicallyAndRequiresCurrentAccessToken()
    {
        var store = new InMemoryPlayerStore();
        var player = await store.GetOrCreatePendingAsync(
            $"store-checkpoint-{Guid.NewGuid():N}",
            CancellationToken.None);

        var advanced = await store.AdvanceIntroductionCheckpointAsync(
            player.UserId,
            player.AccessToken,
            21,
            CancellationToken.None);
        Assert.NotNull(advanced);
        Assert.Equal(21, advanced!.IntroductionCheckpoint);

        var unchanged = await store.AdvanceIntroductionCheckpointAsync(
            player.UserId,
            player.AccessToken,
            20,
            CancellationToken.None);
        Assert.NotNull(unchanged);
        Assert.Equal(21, unchanged!.IntroductionCheckpoint);

        var rejected = await store.AdvanceIntroductionCheckpointAsync(
            player.UserId,
            "rotated-token",
            22,
            CancellationToken.None);
        Assert.Null(rejected);
        Assert.Equal(
            21,
            (await store.GetByUserIdAsync(player.UserId, CancellationToken.None))!
                .IntroductionCheckpoint);
    }

    [Fact]
    public async Task UserNameUpdateIsAtomicIdempotentAndAllowsPreLoginWithoutSession()
    {
        var store = new InMemoryPlayerStore();
        var pending = await store.GetOrCreatePendingAsync(
            $"store-user-name-{Guid.NewGuid():N}",
            CancellationToken.None);
        var checkpoint = pending.IntroductionCheckpoint;
        var units = pending.Units;
        var decks = pending.Decks;

        var first = await store.SetUserNameAsync(
            pending.UserId,
            pending.AccessToken,
            string.Empty,
            "Shana",
            CancellationToken.None);
        Assert.NotNull(first);
        Assert.Equal("Shana", first!.UserName);
        Assert.Equal(checkpoint, first.IntroductionCheckpoint);
        Assert.Equal(units, first.Units);
        Assert.Equal(decks, first.Decks);

        var replay = await store.SetUserNameAsync(
            pending.UserId,
            pending.AccessToken,
            string.Empty,
            "Shana",
            CancellationToken.None);
        Assert.NotNull(replay);
        Assert.Equal("Shana", replay!.UserName);
        Assert.Equal(checkpoint, replay.IntroductionCheckpoint);

        var staleToken = await store.LoginAsync(pending.UserId, CancellationToken.None);
        var currentToken = await store.LoginAsync(pending.UserId, CancellationToken.None);
        Assert.Null(
            await store.SetUserNameAsync(
                staleToken.UserId,
                staleToken.AccessToken,
                staleToken.SessionId,
                "stale",
                CancellationToken.None));
        Assert.Null(
            await store.SetUserNameAsync(
                currentToken.UserId,
                currentToken.AccessToken,
                "stale-session",
                "stale",
                CancellationToken.None));

        // The real client sends this call before login, so an absent session
        // remains valid even when the current access token belongs to a login.
        var current = await store.SetUserNameAsync(
            currentToken.UserId,
            currentToken.AccessToken,
            string.Empty,
            "Current",
            CancellationToken.None);
        Assert.NotNull(current);
        Assert.Equal("Current", current!.UserName);
    }

    [Fact]
    public async Task UserCommentUpdateRequiresTheExactCurrentGameSession()
    {
        var store = new InMemoryPlayerStore();
        var pending = await store.GetOrCreatePendingAsync(
            $"store-user-comment-{Guid.NewGuid():N}",
            CancellationToken.None);

        Assert.Equal(string.Empty, pending.UserComment);
        Assert.Null(
            await store.SetUserCommentAsync(
                pending.UserId,
                pending.AccessToken,
                string.Empty,
                "before-login",
                CancellationToken.None));

        var staleSession = await store.LoginAsync(pending.UserId, CancellationToken.None);
        var currentSession = await store.LoginAsync(pending.UserId, CancellationToken.None);

        Assert.Null(
            await store.SetUserCommentAsync(
                staleSession.UserId,
                staleSession.AccessToken,
                staleSession.SessionId,
                "stale",
                CancellationToken.None));
        Assert.Null(
            await store.SetUserCommentAsync(
                currentSession.UserId,
                currentSession.AccessToken,
                $"{currentSession.SessionId}-forged",
                "forged",
                CancellationToken.None));

        var saved = await store.SetUserCommentAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            "Local comment",
            CancellationToken.None);
        Assert.NotNull(saved);
        Assert.Equal("Local comment", saved!.UserComment);
        Assert.Equal(currentSession.AccessToken, saved.AccessToken);
        Assert.Equal(currentSession.SessionId, saved.SessionId);

        var replay = await store.SetUserCommentAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            "Local comment",
            CancellationToken.None);
        Assert.NotNull(replay);
        Assert.Equal("Local comment", replay!.UserComment);
        Assert.Equal(
            "Local comment",
            (await store.GetByUserIdAsync(currentSession.UserId, CancellationToken.None))!
                .UserComment);
    }

    [Fact]
    public async Task ProfileSettingUpdateRequiresExactSessionAndSnapshotsCharacters()
    {
        var store = new InMemoryPlayerStore();
        var pending = await store.GetOrCreatePendingAsync(
            $"store-profile-setting-{Guid.NewGuid():N}",
            CancellationToken.None);
        var staleSession = await store.LoginAsync(pending.UserId, CancellationToken.None);
        var currentSession = await store.LoginAsync(pending.UserId, CancellationToken.None);
        var characters = new[]
        {
            new PlayerProfileCharacterRecord(0, 201, 0, 0, 0, 0, 0, 0, 100, 0, 0, 0)
        };
        var profile = new PlayerProfileSettingRecord(
            "Minagi",
            "Local profile",
            1,
            HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId,
            HomeCustomizationOptions.VerifiedCompatibilityBgmItemId,
            characters);

        Assert.Null(
            await store.SetProfileSettingAsync(
                staleSession.UserId,
                staleSession.AccessToken,
                staleSession.SessionId,
                profile,
                CancellationToken.None));
        Assert.Null(
            await store.SetProfileSettingAsync(
                currentSession.UserId,
                currentSession.AccessToken,
                $"{currentSession.SessionId}-forged",
                profile,
                CancellationToken.None));

        var saved = await store.SetProfileSettingAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            profile,
            CancellationToken.None);
        Assert.NotNull(saved?.ProfileSetting);
        Assert.Equal("Local profile", saved!.ProfileSetting!.WordComment);
        Assert.Equal(201, Assert.Single(saved.ProfileSetting.Characters).UnitId);

        characters[0] = characters[0] with { UnitId = 101 };
        var reloaded = await store.GetByUserIdAsync(
            currentSession.UserId,
            CancellationToken.None);
        Assert.Equal(201, Assert.Single(reloaded!.ProfileSetting!.Characters).UnitId);

        var replay = await store.SetProfileSettingAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            saved.ProfileSetting,
            CancellationToken.None);
        Assert.Equal("Local profile", replay!.ProfileSetting!.WordComment);
    }

    private static void AssertStarterUnits(IReadOnlyList<PlayerUnitRecord> units)
    {
        Assert.Equal(
            CompatibilityPlayerDefaults.StarterUnitIds,
            units.Select(unit => unit.UnitId));
        Assert.All(units, AssertStarterUnit);
    }

    private static void AssertStarterUnit(PlayerUnitRecord unit)
    {
        Assert.Equal(1, unit.Level);
        Assert.Equal(0, unit.Exp);
        Assert.Equal(0, unit.PromotionLevel);
        Assert.Equal(1, unit.UnitRank);
        Assert.Equal(CompatibilityPlayerDefaults.StarterSkillMaxStep, unit.SkillMaxStep);
        Assert.False(unit.IsViewPromotion);
        Assert.Equal(0, unit.SynonymMaxHp);
        Assert.Equal(0, unit.SynonymAttack);
    }

    private static void AssertStarterDeck(IReadOnlyList<PlayerDeckRecord> decks)
    {
        var deck = Assert.Single(decks);
        Assert.Equal(CompatibilityPlayerDefaults.StarterDeckId, deck.DeckId);
        Assert.Equal(
            new[]
            {
                (CompatibilityPlayerDefaults.StarterFirstPosition,
                 CompatibilityPlayerDefaults.FirstStarterUnitId),
                (CompatibilityPlayerDefaults.StarterSecondPosition,
                 CompatibilityPlayerDefaults.FavoriteUnitId)
            },
            deck.Positions.Select(position => (position.Pos, position.UnitId)));
    }
}
