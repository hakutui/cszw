using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresPlayerStoreTests
{
    [Fact]
    public async Task LocalPostgresOptionalMusicSurvivesRepeatedColdLoginWithoutEntitlementGrant()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null) return;
        await scope.Store.InitializeAsync(CancellationToken.None);
        var pending = await scope.Store.GetOrCreatePendingAsync($"pg-music-cold-{Guid.NewGuid():N}", CancellationToken.None);
        var session = await scope.Store.LoginAsync(pending.UserId, CancellationToken.None);
        foreach (var id in new[] { MusicPackCatalog.ItemIds.First(), MusicPackCatalog.ItemIds.Last(), 17000001 })
        {
            Assert.NotNull(await scope.Store.SetHomeBgmAsync(session.UserId, session.AccessToken, session.SessionId, id, CancellationToken.None));
            var profile = ProfileTenLayerTests.CreateProfile() with
            { BgmId = id, Characters = ProfileTenLayerTests.CreateProfile().Characters.Take(1).ToArray() };
            Assert.NotNull(await scope.Store.SetProfileSettingAsync(session.UserId, session.AccessToken, session.SessionId, profile, CancellationToken.None, 212));
            for (var login = 0; login < 2; login++)
            {
                var rebuilt = scope.CreateStore(TutorialRunMode.Restoration);
                session = await rebuilt.LoginAsync(session.UserId, CancellationToken.None);
                Assert.Equal(id, session.HomeBgmId);
                Assert.Equal(id, session.ProfileSetting!.BgmId);
                var persisted = await scope.Store.GetByUserIdAsync(session.UserId, CancellationToken.None);
                Assert.Equal(id, persisted!.HomeBgmId);
                if (MusicPackCatalog.Contains(id)) Assert.DoesNotContain(id, persisted.HomeBgmEntitlementItemIds);
            }
        }
    }

    [Fact]
    public async Task LocalPostgresOptionalMusicPersistsAndOlderProfileSaveCannotOverwriteIt()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null) return;
        await scope.Store.InitializeAsync(CancellationToken.None);
        var pending = await scope.Store.GetOrCreatePendingAsync($"pg-music-{Guid.NewGuid():N}", CancellationToken.None);
        var session = await scope.Store.LoginAsync(pending.UserId, CancellationToken.None);
        var id = MusicPackCatalog.ItemIds[0];
        Assert.Null(await scope.Store.SetHomeBgmAsync(session.UserId, session.AccessToken, "forged", id, CancellationToken.None));
        Assert.Null(await scope.Store.SetHomeBgmAsync(session.UserId, session.AccessToken, session.SessionId, 17909999, CancellationToken.None));
        Assert.NotNull(await scope.Store.SetHomeBgmAsync(session.UserId, session.AccessToken, session.SessionId, id, CancellationToken.None));
        var profile = ProfileTenLayerTests.CreateProfile() with
        { BgmId = id, Characters = ProfileTenLayerTests.CreateProfile().Characters.Take(1).ToArray() };
        Assert.Null(await Save(profile, 206));
        Assert.NotNull(await Save(profile, 207));
        Assert.Null(await Save(profile with { BgmId = 17000003 }, 206));
        var rebuilt = scope.CreateStore(TutorialRunMode.Restoration);
        var reloaded = await rebuilt.GetByUserIdAsync(session.UserId, CancellationToken.None);
        Assert.Equal(id, reloaded!.HomeBgmId);
        Assert.Equal(id, reloaded.ProfileSetting!.BgmId);
        Assert.DoesNotContain(id, reloaded.HomeBgmEntitlementItemIds);
        Assert.NotNull(await Save(profile with { BgmId = 17000003 }, 207));

        Task<PlayerRecord?> Save(PlayerProfileSettingRecord value, int version) =>
            scope.Store.SetProfileSettingAsync(session.UserId, session.AccessToken, session.SessionId, value, CancellationToken.None, version);
    }

    [Fact]
    public async Task LocalPostgresTenLayerProfileSurvivesReloadAndOldEditCannotTruncate()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null) return;
        await scope.Store.InitializeAsync(CancellationToken.None);
        var pending = await scope.Store.GetOrCreatePendingAsync(
            $"pg-profile-ten-{Guid.NewGuid():N}", CancellationToken.None);
        var session = await scope.Store.LoginAsync(pending.UserId, CancellationToken.None);
        var profile = ProfileTenLayerTests.CreateProfile();
        Assert.Null(await Save(profile, 202));
        Assert.NotNull(await Save(profile, 203));
        var rebuilt = scope.CreateStore(TutorialRunMode.Restoration);
        var reloaded = await rebuilt.GetByUserIdAsync(session.UserId, CancellationToken.None);
        Assert.Equal(profile.Characters, reloaded!.ProfileSetting!.Characters);
        Assert.Equal(session.Units, reloaded.Units);
        var small = profile with { Characters = profile.Characters.Take(3)
            .Select((character, layer) => character with { LayerType = layer }).ToArray() };
        foreach (var version in new[] { 0, 201, 202 })
            Assert.Null(await Save(small, version));
        foreach (var invalid in new[]
                 {
                     profile with { Characters = profile.Characters.Append(profile.Characters[0] with { LayerType = 10 }).ToArray() },
                     profile with { Characters = [profile.Characters[0], profile.Characters[0]] },
                     profile with { Characters = [profile.Characters[0] with { UnitId = 999999 }] },
                     profile with { Characters = [profile.Characters[0] with { UnitId = 6503 }] },
                     profile with { BackgroundId = 123 },
                     profile with { BgmId = 456 }
                 })
            Assert.Null(await Save(invalid, 203));
        Assert.Equal(profile.Characters, (await rebuilt.GetByUserIdAsync(session.UserId,
            CancellationToken.None))!.ProfileSetting!.Characters);
        Assert.NotNull(await Save(small, 203));

        Task<PlayerRecord?> Save(PlayerProfileSettingRecord value, int version) =>
            scope.Store.SetProfileSettingAsync(session.UserId, session.AccessToken,
                session.SessionId, value, CancellationToken.None, version);
    }

    [Fact]
    public async Task LocalPostgresProfileItemSaveRechecksRealInventoryAndRejectsForgedShape()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var pending = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-profile-item-{Guid.NewGuid():N}", CancellationToken.None);
        var session = await scope.Store.LoginAsync(pending.UserId, CancellationToken.None);
        var character = new PlayerProfileCharacterRecord(0, 0, 20095137, 95137,
            -1, 0, 0, 1, 100, 0, 0, 0);
        var profile = new PlayerProfileSettingRecord("logo", "persisted logo", 2,
            HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId,
            HomeCustomizationOptions.VerifiedCompatibilityBgmItemId, [character]);
        Assert.Null(await Save(profile));

        await scope.ExecuteAsync("""
            INSERT INTO player_asset_balances (user_id, assortment_type, asset_id, amount, updated_at)
            VALUES (@user_id, 2201, 20095137, 1, NOW());
            """, session.UserId);
        var saved = await Save(profile);
        Assert.NotNull(saved);
        Assert.Contains(20095137, saved!.ProfileCharacterItemEntitlementItemIds);
        Assert.NotNull(LostFlag.Server.Application.ProfileSettingProtocolProjection.Build(saved));
        Assert.Null(await Save(profile with { Characters = [character with { UnitId = 201 }] }));
        Assert.Null(await Save(profile with { Characters = [character with { ItemId = 20095136, CharacterVariationId = 95136 }] }));

        var rebuilt = scope.CreateStore(TutorialRunMode.Restoration);
        var reloaded = await rebuilt.GetByUserIdAsync(session.UserId, CancellationToken.None);
        Assert.Equal(character, Assert.Single(reloaded!.ProfileSetting!.Characters));
        Assert.NotNull(LostFlag.Server.Application.ProfileSettingProtocolProjection.Build(reloaded));
        await scope.ExecuteAsync("""
            UPDATE player_asset_balances SET amount = 0
            WHERE user_id = @user_id AND assortment_type = 2201 AND asset_id = 20095137;
            """, session.UserId);
        Assert.Null(await Save(profile));
        var staleOwnership = await rebuilt.GetByUserIdAsync(session.UserId, CancellationToken.None);
        Assert.Empty(staleOwnership!.ProfileCharacterItemEntitlementItemIds);
        Assert.Null(LostFlag.Server.Application.ProfileSettingProtocolProjection.Build(staleOwnership));
        Assert.Equal(character, Assert.Single(staleOwnership.ProfileSetting!.Characters));

        Task<PlayerRecord?> Save(PlayerProfileSettingRecord setting) =>
            scope.Store.SetProfileSettingAsync(session.UserId, session.AccessToken,
                session.SessionId, setting, CancellationToken.None);
    }

    [Fact]
    public async Task RequiredEmptySessionIsRejectedBeforeOpeningDatabaseConnection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] =
                        "Host=127.0.0.1;Port=1;Username=unused;Password=unused;Database=unused;Timeout=1",
                })
            .Build();
        var store = new PostgresPlayerStore(configuration);

        var player = await store.GetAuthorizedAsync(
            1,
            "access-token",
            string.Empty,
            requireSessionId: true,
            CancellationToken.None);

        Assert.Null(player);
    }

    [Fact]
    public async Task LocalPostgresMarkCreatedRequiresCurrentAccessTokenAndIsIdempotent()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var pending = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-create-rotation-{Guid.NewGuid():N}",
            CancellationToken.None);
        var rotated = await scope.Store.RevokeGameSessionAsync(
            pending.UserId,
            CancellationToken.None);

        Assert.NotNull(rotated);
        Assert.False(rotated!.IsCreated);
        Assert.NotEqual(pending.AccessToken, rotated.AccessToken);

        var rejected = await scope.Store.MarkCreatedAsync(
            pending.UserId,
            pending.AccessToken,
            CancellationToken.None);
        Assert.Null(rejected);
        Assert.False(
            (await scope.Store.GetByUserIdAsync(pending.UserId, CancellationToken.None))!
                .IsCreated);

        var created = await scope.Store.MarkCreatedAsync(
            rotated.UserId,
            rotated.AccessToken,
            CancellationToken.None);
        Assert.NotNull(created);
        Assert.True(created!.IsCreated);

        var replay = await scope.Store.MarkCreatedAsync(
            rotated.UserId,
            rotated.AccessToken,
            CancellationToken.None);
        Assert.NotNull(replay);
        Assert.True(replay!.IsCreated);
    }

    [Fact]
    public async Task LocalPostgresUserNameUpdateRevalidatesOptionalSessionAndIsIdempotent()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var pending = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-user-name-{Guid.NewGuid():N}",
            CancellationToken.None);
        var first = await scope.Store.SetUserNameAsync(
            pending.UserId,
            pending.AccessToken,
            string.Empty,
            "Shana",
            CancellationToken.None);
        Assert.NotNull(first);
        Assert.Equal("Shana", first!.UserName);
        Assert.Equal(pending.IntroductionCheckpoint, first.IntroductionCheckpoint);
        Assert.Equal(pending.Units, first.Units);
        Assert.Equal(
            pending.Decks.Select(deck => deck.DeckId),
            first.Decks.Select(deck => deck.DeckId));
        Assert.Equal(
            pending.Decks.SelectMany(
                deck => deck.Positions.Select(
                    position => (deck.DeckId, position.Pos, position.UnitId))),
            first.Decks.SelectMany(
                deck => deck.Positions.Select(
                    position => (deck.DeckId, position.Pos, position.UnitId))));

        var replay = await scope.Store.SetUserNameAsync(
            pending.UserId,
            pending.AccessToken,
            string.Empty,
            "Shana",
            CancellationToken.None);
        Assert.NotNull(replay);
        Assert.Equal("Shana", replay!.UserName);

        var loggedIn = await scope.Store.LoginAsync(
            pending.UserId,
            CancellationToken.None);
        Assert.Null(
            await scope.Store.SetUserNameAsync(
                pending.UserId,
                pending.AccessToken,
                string.Empty,
                "stale",
                CancellationToken.None));
        Assert.Null(
            await scope.Store.SetUserNameAsync(
                loggedIn.UserId,
                loggedIn.AccessToken,
                "stale-session",
                "stale",
                CancellationToken.None));

        var current = await scope.Store.SetUserNameAsync(
            loggedIn.UserId,
            loggedIn.AccessToken,
            string.Empty,
            "Current",
            CancellationToken.None);
        Assert.NotNull(current);
        Assert.Equal("Current", current!.UserName);
        Assert.Equal(
            "Current",
            (await scope.Store.GetByUserIdAsync(
                pending.UserId,
                CancellationToken.None))!.UserName);
    }

    [Fact]
    public async Task LocalPostgresUserCommentRequiresTheExactCurrentGameSessionAndPersists()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var pending = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-user-comment-{Guid.NewGuid():N}",
            CancellationToken.None);
        Assert.Equal(string.Empty, pending.UserComment);

        var staleSession = await scope.Store.LoginAsync(
            pending.UserId,
            CancellationToken.None);
        var currentSession = await scope.Store.LoginAsync(
            pending.UserId,
            CancellationToken.None);

        Assert.Null(
            await scope.Store.SetUserCommentAsync(
                pending.UserId,
                pending.AccessToken,
                string.Empty,
                "before-login",
                CancellationToken.None));
        Assert.Null(
            await scope.Store.SetUserCommentAsync(
                staleSession.UserId,
                staleSession.AccessToken,
                staleSession.SessionId,
                "stale",
                CancellationToken.None));
        Assert.Null(
            await scope.Store.SetUserCommentAsync(
                currentSession.UserId,
                currentSession.AccessToken,
                $"{currentSession.SessionId}-forged",
                "forged",
                CancellationToken.None));

        var saved = await scope.Store.SetUserCommentAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            "Local comment",
            CancellationToken.None);
        Assert.NotNull(saved);
        Assert.Equal("Local comment", saved!.UserComment);
        Assert.Equal(currentSession.AccessToken, saved.AccessToken);
        Assert.Equal(currentSession.SessionId, saved.SessionId);

        var reloaded = await scope.Store.GetByUserIdAsync(
            currentSession.UserId,
            CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.Equal("Local comment", reloaded!.UserComment);

        var replay = await scope.Store.SetUserCommentAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            "Local comment",
            CancellationToken.None);
        Assert.NotNull(replay);
        Assert.Equal("Local comment", replay!.UserComment);
    }

    [Fact]
    public async Task LocalPostgresProfileSettingRequiresExactSessionAndSurvivesReload()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var pending = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-profile-setting-{Guid.NewGuid():N}",
            CancellationToken.None);
        var staleSession = await scope.Store.LoginAsync(
            pending.UserId,
            CancellationToken.None);
        var currentSession = await scope.Store.LoginAsync(
            pending.UserId,
            CancellationToken.None);
        var profile = new PlayerProfileSettingRecord(
            "Minagi",
            "Three\nline\nprofile",
            2,
            HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId,
            HomeCustomizationOptions.VerifiedCompatibilityBgmItemId,
            new[]
            {
                new PlayerProfileCharacterRecord(
                    0,
                    201,
                    0,
                    0,
                    3,
                    1,
                    1,
                    2,
                    125,
                    -10,
                    20,
                    -5)
            });

        Assert.Null(
            await scope.Store.SetProfileSettingAsync(
                staleSession.UserId,
                staleSession.AccessToken,
                staleSession.SessionId,
                profile,
                CancellationToken.None));
        Assert.Null(
            await scope.Store.SetProfileSettingAsync(
                currentSession.UserId,
                currentSession.AccessToken,
                $"{currentSession.SessionId}-forged",
                profile,
                CancellationToken.None));

        var saved = await scope.Store.SetProfileSettingAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            profile,
            CancellationToken.None);
        Assert.NotNull(saved?.ProfileSetting);
        Assert.Equal("Minagi", saved!.ProfileSetting!.WordSpeaker);

        var reloadedStore = scope.CreateStore(TutorialRunMode.Restoration);
        await reloadedStore.InitializeAsync(CancellationToken.None);
        var reloaded = await reloadedStore.GetByUserIdAsync(
            currentSession.UserId,
            CancellationToken.None);
        Assert.NotNull(reloaded?.ProfileSetting);
        Assert.Equal("Three\nline\nprofile", reloaded!.ProfileSetting!.WordComment);
        Assert.Equal(2, reloaded.ProfileSetting.BalloonType);
        var character = Assert.Single(reloaded.ProfileSetting.Characters);
        Assert.Equal(201, character.UnitId);
        Assert.Equal(3, character.FaceId);
        Assert.Equal(1, character.DisplayType);
        Assert.Equal(125, character.ScalePercent);
        Assert.Equal(-10, character.PositionX);
        Assert.Equal(20, character.PositionY);
        Assert.Equal(-5, character.Angle);

        var replay = await reloadedStore.SetProfileSettingAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            reloaded.ProfileSetting,
            CancellationToken.None);
        Assert.Equal("Minagi", replay!.ProfileSetting!.WordSpeaker);
    }

    [Fact]
    public async Task LocalPostgresAddsStartersWithoutReplacingValidFavoriteOrExistingUnits()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync(migrate: false);
        if (scope is null)
        {
            return;
        }

        await scope.ExecuteAsync(
            """
            CREATE TABLE players (
                user_id BIGSERIAL PRIMARY KEY,
                device_uuid TEXT NOT NULL UNIQUE,
                alias_id TEXT NOT NULL UNIQUE,
                user_name TEXT NOT NULL,
                crypto_key TEXT NOT NULL,
                access_token TEXT NOT NULL,
                session_id TEXT NOT NULL DEFAULT '',
                is_created BOOLEAN NOT NULL DEFAULT FALSE,
                total_login_count INTEGER NOT NULL DEFAULT 0,
                last_login_at TIMESTAMPTZ NULL,
                introduction_checkpoint INTEGER NOT NULL DEFAULT 20,
                tutorial_gacha_played BOOLEAN NOT NULL DEFAULT FALSE,
                checked_function_ids INTEGER[] NOT NULL DEFAULT ARRAY[]::INTEGER[],
                favorite_unit_id INTEGER NOT NULL DEFAULT 1001,
                is_favorite_unit_promotion BOOLEAN NOT NULL DEFAULT FALSE,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            CREATE TABLE player_units (
                user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
                unit_id INTEGER NOT NULL,
                got_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                level INTEGER NOT NULL DEFAULT 1,
                exp INTEGER NOT NULL DEFAULT 0,
                promotion_level INTEGER NOT NULL DEFAULT 0,
                unit_rank INTEGER NOT NULL DEFAULT 1,
                skill_max_step INTEGER NOT NULL DEFAULT 0,
                is_view_promotion BOOLEAN NOT NULL DEFAULT FALSE,
                synonym_max_hp INTEGER NOT NULL DEFAULT 0,
                synonym_attack INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (user_id, unit_id)
            );
            INSERT INTO players (
                user_id,
                device_uuid,
                alias_id,
                user_name,
                crypto_key,
                access_token,
                session_id,
                is_created,
                total_login_count,
                introduction_checkpoint,
                tutorial_gacha_played,
                checked_function_ids,
                favorite_unit_id,
                is_favorite_unit_promotion
            ) VALUES
                (
                    42,
                    'legacy-home-player',
                    'L42',
                    'Legacy Player',
                    'legacy-crypto-key',
                    'legacy-access-token',
                    'legacy-session',
                    TRUE,
                    7,
                    24,
                    TRUE,
                    ARRAY[10],
                    1001,
                    FALSE
                ),
                (
                    43,
                    'legacy-with-assets-player',
                    'L43',
                    'Legacy With Assets',
                    'legacy-assets-crypto-key',
                    'legacy-assets-access-token',
                    'legacy-assets-session',
                    TRUE,
                    8,
                    25,
                    TRUE,
                    ARRAY[20],
                    777,
                    TRUE
                );
            INSERT INTO player_units (
                user_id,
                unit_id,
                got_at,
                level,
                exp,
                promotion_level,
                unit_rank,
                skill_max_step,
                is_view_promotion,
                synonym_max_hp,
                synonym_attack
            ) VALUES
                (42, 1001, '2026-08-01T00:00:00Z', 8, 55, 1, 3, 2, TRUE, 11, 12),
                (43, 1001, '2026-08-01T00:00:01Z', 8, 55, 1, 3, 2, TRUE, 11, 12),
                (43, 777, '2026-08-01T00:00:02Z', 15, 99, 2, 4, 5, TRUE, 13, 14);
            ALTER TABLE players
                ADD CONSTRAINT fk_players_favorite_unit
                FOREIGN KEY (user_id, favorite_unit_id)
                REFERENCES player_units (user_id, unit_id)
                DEFERRABLE INITIALLY DEFERRED;
            """);

        await scope.MigrateAsync(CancellationToken.None);
        await scope.Store.InitializeAsync(CancellationToken.None);
        var legacyOnly = await scope.Store.GetByUserIdAsync(42, CancellationToken.None);
        var migrated = await scope.Store.GetByUserIdAsync(43, CancellationToken.None);

        Assert.NotNull(legacyOnly);
        Assert.Equal(1001, legacyOnly!.FavoriteUnitId);
        AssertLegacyMigrationBackfilledStarterUnits(legacyOnly.Units);
        AssertStarterDeck(legacyOnly.Decks);
        var preservedLegacyOnlyUnit = Assert.Single(
            legacyOnly.Units,
            unit => unit.UnitId == 1001);
        Assert.Equal(8, preservedLegacyOnlyUnit.Level);
        Assert.Equal(55, preservedLegacyOnlyUnit.Exp);
        Assert.Equal(3, preservedLegacyOnlyUnit.UnitRank);
        Assert.Equal(2, preservedLegacyOnlyUnit.SkillMaxStep);
        Assert.NotNull(migrated);
        Assert.Equal(25, migrated!.IntroductionCheckpoint);
        Assert.True(migrated.TutorialGachaPlayed);
        Assert.Equal(new[] { 20 }, migrated.CheckedFunctionIds);
        Assert.Equal(777, migrated.FavoriteUnitId);
        Assert.True(migrated.IsFavoriteUnitPromotion);
        AssertLegacyMigrationBackfilledStarterUnits(migrated.Units);
        AssertStarterDeck(migrated.Decks);
        var preservedLegacyUnit = Assert.Single(
            migrated.Units,
            unit => unit.UnitId == 1001);
        Assert.Equal(8, preservedLegacyUnit.Level);
        Assert.Equal(55, preservedLegacyUnit.Exp);
        Assert.Equal(3, preservedLegacyUnit.UnitRank);
        Assert.Equal(2, preservedLegacyUnit.SkillMaxStep);
        var preservedUnknownUnit = Assert.Single(migrated.Units, unit => unit.UnitId == 777);
        Assert.Equal(15, preservedUnknownUnit.Level);
        Assert.Equal(99, preservedUnknownUnit.Exp);
        Assert.Equal(4, preservedUnknownUnit.UnitRank);
        Assert.Equal(5, preservedUnknownUnit.SkillMaxStep);
    }

    [Fact]
    public async Task LocalPostgresInitializesSchemaAndPreservesTutorialGachaState()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-schema-{Guid.NewGuid():N}",
            CancellationToken.None);

        Assert.False(player.TutorialGachaPlayed);
        Assert.Equal(0, player.IntroductionCheckpoint);
        Assert.Empty(player.CheckedFunctionIds);
        Assert.Equal(CompatibilityPlayerDefaults.FavoriteUnitId, player.FavoriteUnitId);
        Assert.False(player.IsFavoriteUnitPromotion);
        Assert.Equal(
            HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId,
            player.HomeBackgroundId);
        Assert.Equal(
            HomeCustomizationOptions.VerifiedCompatibilityBgmItemId,
            player.HomeBgmId);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
            player.HomeBackgroundEntitlementItemIds);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBgmItemIds,
            player.HomeBgmEntitlementItemIds);
        AssertStarterUnits(player.Units);
        AssertStarterDeck(player.Decks);
        var reloaded = await scope.Store.GetByUserIdAsync(
            player.UserId,
            CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.Equal(player.UserId, reloaded!.UserId);
        Assert.Equal(player.DeviceUuid, reloaded.DeviceUuid);
        Assert.Equal(player.FavoriteUnitId, reloaded.FavoriteUnitId);
        Assert.Equal(player.HomeBackgroundId, reloaded.HomeBackgroundId);
        Assert.Equal(player.HomeBgmId, reloaded.HomeBgmId);
        AssertStarterUnits(reloaded.Units);
        AssertStarterDeck(reloaded.Decks);

        var firstLogin = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);
        var secondLogin = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);
        Assert.Equal(player.FavoriteUnitId, firstLogin.FavoriteUnitId);
        Assert.Equal(firstLogin.FavoriteUnitId, secondLogin.FavoriteUnitId);
        Assert.Equal(firstLogin.HomeBackgroundId, secondLogin.HomeBackgroundId);
        Assert.Equal(firstLogin.HomeBgmId, secondLogin.HomeBgmId);
        Assert.Equal(firstLogin.Units, secondLogin.Units);
        AssertStarterUnits(secondLogin.Units);
    }

    [Fact]
    public async Task LocalPostgresInitializationPreservesAPublicFavoriteWithoutUnitOwnership()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-home-repair-{Guid.NewGuid():N}",
            CancellationToken.None);
        await scope.ExecuteAsync(
            """
            ALTER TABLE players DROP CONSTRAINT IF EXISTS fk_players_favorite_unit;
            DELETE FROM player_units WHERE user_id = @user_id;
            UPDATE players
            SET favorite_unit_id = 301,
                is_favorite_unit_promotion = TRUE
            WHERE user_id = @user_id;
            """,
            player.UserId);

        await scope.Store.InitializeAsync(CancellationToken.None);
        var repaired = await scope.Store.GetByUserIdAsync(
            player.UserId,
            CancellationToken.None);

        Assert.NotNull(repaired);
        Assert.Equal(301, repaired!.FavoriteUnitId);
        Assert.True(repaired.IsFavoriteUnitPromotion);
        Assert.Empty(repaired.Units);
        Assert.DoesNotContain(repaired.Units, unit => unit.UnitId == 301);
        await scope.ExecuteAsync(
            "DELETE FROM player_units WHERE user_id = @user_id;",
            player.UserId);
        var afterUnitDelete = await scope.Store.GetByUserIdAsync(
            player.UserId,
            CancellationToken.None);
        Assert.NotNull(afterUnitDelete);
        Assert.Equal(301, afterUnitDelete!.FavoriteUnitId);
        Assert.Empty(afterUnitDelete.Units);
    }

    [Fact]
    public async Task LocalPostgresCompletesTutorialGachaAtomicallyAndReplaysForCurrentSession()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync(
            TutorialRunMode.CompatibilitySkip);
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-completion-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);

        var completions = await Task.WhenAll(
            Enumerable.Range(0, 16).Select(
                _ => scope.Store.CompleteTutorialGachaAsync(
                    session.UserId,
                    session.AccessToken,
                    session.SessionId,
                    CancellationToken.None)));

        Assert.Single(completions, completion => completion.IsFirstCompletion);
        Assert.All(completions, completion => Assert.True(completion.IsAuthorized));
        Assert.All(completions, completion => Assert.True(completion.Player!.TutorialGachaPlayed));
        Assert.All(
            completions,
            completion => Assert.Equal(
                TutorialProgress.CompatibilityPostGachaCheckpoint,
                completion.Player!.IntroductionCheckpoint));

        var replay = await scope.Store.CompleteTutorialGachaAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            CancellationToken.None);
        Assert.True(replay.IsAuthorized);
        Assert.False(replay.IsFirstCompletion);
        Assert.True(replay.Player!.TutorialGachaPlayed);
    }

    [Fact]
    public async Task LocalPostgresRestorationGachaReplayRepairsLegacySplitState()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-restoration-gacha-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);

        await scope.ExecuteAsync(
            """
            UPDATE players
            SET tutorial_gacha_played = TRUE,
                introduction_checkpoint = 20
            WHERE user_id = @user_id;
            """,
            player.UserId);

        var completion = await scope.Store.CompleteTutorialGachaAsync(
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

        var replay = await scope.Store.CompleteTutorialGachaAsync(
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
    public async Task LocalPostgresRepairsCheckpointOnlyGachaCompletionWithoutReplay()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-checkpoint-only-gacha-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);
        await scope.ExecuteAsync(
            """
            UPDATE players
            SET tutorial_gacha_played = FALSE,
                introduction_checkpoint = 21
            WHERE user_id = @user_id;
            """,
            player.UserId);

        var completion = await scope.Store.CompleteTutorialGachaAsync(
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

    [Fact]
    public async Task SwitchingToCompatibilityModeReloadsCompletedTutorialState()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-cross-mode-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);
        var completion = await scope.Store.CompleteTutorialGachaAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            CancellationToken.None);
        Assert.True(completion.Player!.TutorialGachaPlayed);
        Assert.Equal(
            TutorialProgress.CompatibilityPostGachaCheckpoint,
            completion.Player.IntroductionCheckpoint);

        var compatibilityStore = scope.CreateStore(TutorialRunMode.CompatibilitySkip);
        await compatibilityStore.InitializeAsync(CancellationToken.None);
        var reloaded = await compatibilityStore.GetByUserIdAsync(
            player.UserId,
            CancellationToken.None);

        Assert.NotNull(reloaded);
        Assert.True(reloaded!.TutorialGachaPlayed);
        Assert.Equal(
            TutorialProgress.CompatibilityPostGachaCheckpoint,
            reloaded.IntroductionCheckpoint);
    }

    [Fact]
    public async Task LocalPostgresRejectsTutorialGachaForRotatedSession()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-rotation-{Guid.NewGuid():N}",
            CancellationToken.None);
        var authenticatedSnapshot = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);
        var rotated = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);

        var rejected = await scope.Store.CompleteTutorialGachaAsync(
            authenticatedSnapshot.UserId,
            authenticatedSnapshot.AccessToken,
            authenticatedSnapshot.SessionId,
            CancellationToken.None);

        Assert.False(rejected.IsAuthorized);
        Assert.False(rejected.IsFirstCompletion);
        Assert.Null(rejected.Player);
        Assert.False((await scope.Store.GetByUserIdAsync(player.UserId, CancellationToken.None))!.TutorialGachaPlayed);

        var currentSessionCompletion = await scope.Store.CompleteTutorialGachaAsync(
            rotated.UserId,
            rotated.AccessToken,
            rotated.SessionId,
            CancellationToken.None);
        Assert.True(currentSessionCompletion.IsAuthorized);
        Assert.True(currentSessionCompletion.IsFirstCompletion);
    }

    [Fact]
    public async Task LocalPostgresPersistsCheckedFunctionIdsForCurrentSession()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-functions-{Guid.NewGuid():N}",
            CancellationToken.None);
        var staleSession = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);
        var currentSession = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);

        var rejected = await scope.Store.ReplaceCheckedFunctionIdsAsync(
            staleSession.UserId,
            staleSession.AccessToken,
            staleSession.SessionId,
            new[] { 60 },
            CancellationToken.None);
        Assert.Null(rejected);

        var updated = await scope.Store.ReplaceCheckedFunctionIdsAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            new[] { 60, 10, 60 },
            CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal(new[] { 10, 60 }, updated!.CheckedFunctionIds);
        Assert.Equal(
            new[] { 10, 60 },
            (await scope.Store.GetByUserIdAsync(player.UserId, CancellationToken.None))!
                .CheckedFunctionIds);
    }

    [Fact]
    public async Task LocalPostgresPersistsCatalogSeededHomeCustomizationEntitlementsAndSelections()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-home-bgm-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);

        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
            session.HomeBackgroundEntitlementItemIds);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBgmItemIds,
            session.HomeBgmEntitlementItemIds);
        Assert.Equal(16000001, session.HomeBackgroundId);
        Assert.Equal(17000003, session.HomeBgmId);

        var backgroundSaved = await scope.Store.SetHomeBackgroundAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            16000117,
            CancellationToken.None);
        Assert.NotNull(backgroundSaved);

        var bgmSaved = await scope.Store.SetHomeBgmAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            17000001,
            CancellationToken.None);
        Assert.NotNull(bgmSaved);
        Assert.Equal(16000117, backgroundSaved!.HomeBackgroundId);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
            backgroundSaved.HomeBackgroundEntitlementItemIds);

        Assert.Equal(16000117, bgmSaved!.HomeBackgroundId);
        Assert.Equal(17000001, bgmSaved.HomeBgmId);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
            bgmSaved.HomeBackgroundEntitlementItemIds);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBgmItemIds,
            bgmSaved.HomeBgmEntitlementItemIds);

        var restartedStore = scope.CreateStore(TutorialRunMode.Restoration);
        await restartedStore.InitializeAsync(CancellationToken.None);
        var reloaded = await restartedStore.GetByUserIdAsync(
            session.UserId,
            CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.Equal(16000117, reloaded!.HomeBackgroundId);
        Assert.Equal(17000001, reloaded.HomeBgmId);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
            reloaded.HomeBackgroundEntitlementItemIds);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBgmItemIds,
            reloaded.HomeBgmEntitlementItemIds);
    }

    [Fact]
    public async Task LocalPostgresIgnoresUnsupportedHomeRowsWithoutDeletingThem()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-home-unsupported-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);

        await scope.ExecuteAsync(
            """
            INSERT INTO player_home_background_entitlements (user_id, item_id)
            VALUES (@user_id, 16000118);
            INSERT INTO player_home_bgm_entitlements (user_id, item_id)
            VALUES (@user_id, 17000002);
            UPDATE players
            SET home_background_id = 16000118,
                home_bgm_id = 17000002
            WHERE user_id = @user_id;
            """,
            session.UserId);

        var hydrated = await scope.Store.GetByUserIdAsync(
            session.UserId,
            CancellationToken.None);
        Assert.NotNull(hydrated);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
            hydrated!.HomeBackgroundEntitlementItemIds);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBgmItemIds,
            hydrated.HomeBgmEntitlementItemIds);
        Assert.Equal(CompatibilityPlayerDefaults.HomeBackgroundId, hydrated.HomeBackgroundId);
        Assert.Equal(CompatibilityPlayerDefaults.HomeBgmId, hydrated.HomeBgmId);
        Assert.False(hydrated.AllowLegacyHomeBgmSelectionReadThrough);

        Assert.Null(
            await scope.Store.SetHomeBackgroundAsync(
                session.UserId,
                session.AccessToken,
                session.SessionId,
                16000118,
                CancellationToken.None));
        Assert.Null(
            await scope.Store.SetHomeBgmAsync(
                session.UserId,
                session.AccessToken,
                session.SessionId,
                17000002,
                CancellationToken.None));

        var savedBackground = await scope.Store.SetHomeBackgroundAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            16000117,
            CancellationToken.None);
        var savedBgm = await scope.Store.SetHomeBgmAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            17000001,
            CancellationToken.None);
        Assert.NotNull(savedBackground);
        Assert.Equal(CompatibilityPlayerDefaults.HomeBgmId, savedBackground!.HomeBgmId);
        Assert.False(savedBackground.AllowLegacyHomeBgmSelectionReadThrough);
        Assert.NotNull(savedBgm);
        Assert.Equal(16000117, savedBgm!.HomeBackgroundId);
        Assert.Equal(17000001, savedBgm.HomeBgmId);
        Assert.False(savedBgm.AllowLegacyHomeBgmSelectionReadThrough);

        var rawRows = await scope.QueryAsync(
            """
            SELECT
                (SELECT COUNT(*) FROM player_home_background_entitlements WHERE user_id = @user_id),
                (SELECT COUNT(*) FROM player_home_bgm_entitlements WHERE user_id = @user_id);
            """,
            session.UserId);
        Assert.Equal(HomeCustomizationOptions.PublicAlphaBackgroundItemCount + 1L, rawRows[0]);
        Assert.Equal(HomeCustomizationOptions.PublicAlphaBgmItemCount + 1L, rawRows[1]);
    }

    [Fact]
    public async Task LocalPostgresPersists17000001AsAnEntitledPublicAlphaBgm()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-home-formal-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);

        await scope.ExecuteAsync(
            """
            UPDATE players
            SET home_bgm_id = 17000001
            WHERE user_id = @user_id;
            """,
            session.UserId);

        var hydrated = await scope.Store.GetByUserIdAsync(
            session.UserId,
            CancellationToken.None);
        Assert.NotNull(hydrated);
        Assert.Equal(17000001, hydrated!.HomeBgmId);
        Assert.False(hydrated.AllowLegacyHomeBgmSelectionReadThrough);
    }

    [Fact]
    public async Task LocalPostgresEmptyHomeSeedsReceiveTheCompletePublicAlphaCatalog()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var emptySeedPlayer = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-home-empty-{Guid.NewGuid():N}",
            CancellationToken.None);
        var reloadedEmptySeedPlayer = await scope.Store.GetByUserIdAsync(
            emptySeedPlayer.UserId,
            CancellationToken.None);

        Assert.NotNull(reloadedEmptySeedPlayer);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
            reloadedEmptySeedPlayer!.HomeBackgroundEntitlementItemIds);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBgmItemIds,
            reloadedEmptySeedPlayer.HomeBgmEntitlementItemIds);
        Assert.Equal(16000001, reloadedEmptySeedPlayer.HomeBackgroundId);
        Assert.Equal(17000003, reloadedEmptySeedPlayer.HomeBgmId);
    }

    [Fact]
    public async Task LocalPostgresRepairsOnlyTheAccountThatLogsIn()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var first = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-home-repair-a-{Guid.NewGuid():N}",
            CancellationToken.None);
        var second = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-home-repair-b-{Guid.NewGuid():N}",
            CancellationToken.None);
        await scope.ExecuteAsync(
            """
            DELETE FROM player_home_background_entitlements
            WHERE user_id IN (@first_user_id, @second_user_id);
            DELETE FROM player_home_bgm_entitlements
            WHERE user_id IN (@first_user_id, @second_user_id);
            UPDATE players
            SET home_background_id = 0,
                home_bgm_id = 0
            WHERE user_id IN (@first_user_id, @second_user_id);
            """,
            new Dictionary<string, object>
            {
                ["first_user_id"] = first.UserId,
                ["second_user_id"] = second.UserId
            });

        await scope.Store.InitializeAsync(CancellationToken.None);
        var untouchedBeforeLogin = await scope.QueryAsync(
            """
            SELECT
                (SELECT COUNT(*) FROM player_home_background_entitlements WHERE user_id = @user_id)::bigint,
                (SELECT COUNT(*) FROM player_home_bgm_entitlements WHERE user_id = @user_id)::bigint,
                home_background_id::bigint,
                home_bgm_id::bigint
            FROM players
            WHERE user_id = @user_id;
            """,
            first.UserId);
        Assert.Equal([0L, 0L, 0L, 0L], untouchedBeforeLogin);

        var repaired = await scope.Store.LoginAsync(first.UserId, CancellationToken.None);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
            repaired.HomeBackgroundEntitlementItemIds);
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBgmItemIds,
            repaired.HomeBgmEntitlementItemIds);
        Assert.Equal(16000001, repaired.HomeBackgroundId);
        Assert.Equal(17000003, repaired.HomeBgmId);

        var untouchedSecond = await scope.Store.GetByUserIdAsync(
            second.UserId,
            CancellationToken.None);
        Assert.NotNull(untouchedSecond);
        Assert.Empty(untouchedSecond!.HomeBackgroundEntitlementItemIds);
        Assert.Empty(untouchedSecond.HomeBgmEntitlementItemIds);
        Assert.Equal(0, untouchedSecond.HomeBackgroundId);
        Assert.Equal(0, untouchedSecond.HomeBgmId);
    }

    [Fact]
    public async Task LocalPostgresPersistsMonotonicIntroductionCheckpoint()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-checkpoint-{Guid.NewGuid():N}",
            CancellationToken.None);

        var advanced = await scope.Store.AdvanceIntroductionCheckpointAsync(
            player.UserId,
            player.AccessToken,
            21,
            CancellationToken.None);
        Assert.NotNull(advanced);
        Assert.Equal(21, advanced!.IntroductionCheckpoint);

        var unchanged = await scope.Store.AdvanceIntroductionCheckpointAsync(
            player.UserId,
            player.AccessToken,
            20,
            CancellationToken.None);
        Assert.NotNull(unchanged);
        Assert.Equal(21, unchanged!.IntroductionCheckpoint);

        var rejected = await scope.Store.AdvanceIntroductionCheckpointAsync(
            player.UserId,
            "rotated-token",
            22,
            CancellationToken.None);
        Assert.Null(rejected);
    }

    [Fact]
    public async Task LocalPostgresPersistsNormalDecksAndDoesNotReseedClearedDeck()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-decks-{Guid.NewGuid():N}",
            CancellationToken.None);
        var staleSession = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);
        var currentSession = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);
        await scope.ExecuteAsync(
            """
            INSERT INTO player_equipments
                (auth_id, user_id, equipment_id, status, level, exp,
                 extended_count, got_at, updated_at)
            OVERRIDING SYSTEM VALUE
            VALUES
                (700001, @user_id, 11001, 0, 1, 0, 0, NOW(), NOW()),
                (700002, @user_id, 11002, 0, 1, 0, 0, NOW(), NOW());
            """,
            player.UserId);

        var rejected = await scope.Store.ReplaceNormalDecksAsync(
            staleSession.UserId,
            staleSession.AccessToken,
            staleSession.SessionId,
            [new PlayerDeckRecord(1, [new PlayerDeckPositionRecord(1, 101)])],
            CancellationToken.None);
        Assert.Null(rejected);

        var saved = await scope.Store.ReplaceNormalDecksAsync(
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

        var replay = await scope.Store.ReplaceNormalDecksAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            [
                new PlayerDeckRecord(
                    1,
                    [
                        new PlayerDeckPositionRecord(
                            1,
                            201,
                            [new PlayerDeckEquipmentRecord(1, 700002)]),
                        new PlayerDeckPositionRecord(2, 101)
                    ])
            ],
            CancellationToken.None);
        Assert.NotNull(replay);
        Assert.Equal(
            saved.Decks.Single().Positions.Select(position => (position.Pos, position.UnitId)),
            replay!.Decks.Single().Positions.Select(position => (position.Pos, position.UnitId)));
        Assert.Equal(
            new PlayerDeckEquipmentRecord(1, 700002),
            Assert.Single(replay.Decks.Single().Positions.Single(position => position.Pos == 1).Equipments));
        Assert.Equal(
            1,
            Assert.Single(await scope.QueryAsync(
                """
                SELECT COUNT(*)
                FROM player_deck_position_equipments
                WHERE user_id = @user_id;
                """,
                player.UserId)));

        var otherPlayer = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-decks-foreign-{Guid.NewGuid():N}",
            CancellationToken.None);
        await scope.ExecuteAsync(
            """
            INSERT INTO player_equipments
                (auth_id, user_id, equipment_id, status, level, exp,
                 extended_count, got_at, updated_at)
            OVERRIDING SYSTEM VALUE
            VALUES
                (700003, @user_id, 11003, 0, 1, 0, 0, NOW(), NOW());
            """,
            otherPlayer.UserId);
        await Assert.ThrowsAsync<PlayerEquipmentUnavailableException>(
            () => scope.Store.ReplaceNormalDecksAsync(
                currentSession.UserId,
                currentSession.AccessToken,
                currentSession.SessionId,
                [
                    new PlayerDeckRecord(
                        1,
                        [
                            new PlayerDeckPositionRecord(
                                1,
                                201,
                                [new PlayerDeckEquipmentRecord(1, 700003)])
                        ])
                ],
                CancellationToken.None));

        await Assert.ThrowsAsync<PostgresException>(
            () => scope.Store.ReplaceNormalDecksAsync(
                currentSession.UserId,
                currentSession.AccessToken,
                currentSession.SessionId,
                [
                    new PlayerDeckRecord(
                        1,
                        [new PlayerDeckPositionRecord(1, 999999)])
                ],
                CancellationToken.None));
        var preserved = await scope.Store.GetByUserIdAsync(
            player.UserId,
            CancellationToken.None);
        Assert.NotNull(preserved);
        Assert.Equal(
            new[] { (1, 201), (2, 101) },
            preserved!.Decks.Single().Positions.Select(position => (position.Pos, position.UnitId)));
        Assert.Equal(
            new PlayerDeckEquipmentRecord(1, 700002),
            Assert.Single(
                preserved.Decks.Single().Positions.Single(position => position.Pos == 1).Equipments));

        var cleared = await scope.Store.ReplaceNormalDecksAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            [new PlayerDeckRecord(1, [])],
            CancellationToken.None);
        Assert.NotNull(cleared);
        Assert.Empty(Assert.Single(cleared!.Decks).Positions);
        Assert.Equal(
            0,
            Assert.Single(await scope.QueryAsync(
                """
                SELECT COUNT(*)
                FROM player_deck_position_equipments
                WHERE user_id = @user_id;
                """,
                player.UserId)));

        await scope.Store.InitializeAsync(CancellationToken.None);
        var reloaded = await scope.Store.GetByUserIdAsync(
            player.UserId,
            CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.Empty(Assert.Single(reloaded!.Decks).Positions);
    }

    [Fact]
    public async Task LocalPostgresIncrementalDeckSavePreservesExistingEquipmentAndAutoSettings()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-deck-preserve-{Guid.NewGuid():N}",
            CancellationToken.None);
        var session = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);
        await scope.ExecuteAsync(
            """
            INSERT INTO player_equipments
                (auth_id, user_id, equipment_id, status, level, exp,
                 extended_count, got_at, updated_at)
            OVERRIDING SYSTEM VALUE
            VALUES
                (700101, @user_id, 11001, 0, 1, 0, 0, NOW(), NOW());
            """,
            player.UserId);
        var autoSettings = new PlayerDeckAutoSettings(
            [
                new PlayerDeckAutoEntry(1, 1, 13),
                new PlayerDeckAutoEntry(2, 0, 10)
            ],
            LoopStart: 1,
            LoopEnd: 1,
            SkipSetting: 0);

        var firstSave = await scope.Store.ReplaceNormalDecksAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            [
                new PlayerDeckRecord(
                    1,
                    [
                        new PlayerDeckPositionRecord(
                            1,
                            201,
                            [new PlayerDeckEquipmentRecord(1, 700101)])
                    ])
                {
                    AutoSettings = autoSettings
                }
            ],
            CancellationToken.None);
        Assert.NotNull(firstSave);

        var secondSave = await scope.Store.ReplaceNormalDecksAsync(
            session.UserId,
            session.AccessToken,
            session.SessionId,
            [new PlayerDeckRecord(2, [new PlayerDeckPositionRecord(2, 101)])],
            CancellationToken.None);
        Assert.NotNull(secondSave);

        var preserved = secondSave!.Decks.Single(deck => deck.DeckId == 1);
        Assert.Equal(
            new PlayerDeckEquipmentRecord(1, 700101),
            Assert.Single(Assert.Single(preserved.Positions).Equipments));
        Assert.NotNull(preserved.AutoSettings);
        Assert.Equal(autoSettings.LoopStart, preserved.AutoSettings!.LoopStart);
        Assert.Equal(autoSettings.LoopEnd, preserved.AutoSettings.LoopEnd);
        Assert.Equal(autoSettings.SkipSetting, preserved.AutoSettings.SkipSetting);
        Assert.Equal(autoSettings.Timeline, preserved.AutoSettings.Timeline);

        var reloaded = await scope.Store.GetByUserIdAsync(
            player.UserId,
            CancellationToken.None);
        Assert.NotNull(reloaded);
        Assert.Equal(new[] { 1, 2 }, reloaded!.Decks.Select(deck => deck.DeckId));
        preserved = reloaded.Decks.Single(deck => deck.DeckId == 1);
        Assert.Equal(
            new PlayerDeckEquipmentRecord(1, 700101),
            Assert.Single(Assert.Single(preserved.Positions).Equipments));
        Assert.NotNull(preserved.AutoSettings);
        Assert.Equal(autoSettings.LoopStart, preserved.AutoSettings!.LoopStart);
        Assert.Equal(autoSettings.LoopEnd, preserved.AutoSettings.LoopEnd);
        Assert.Equal(autoSettings.SkipSetting, preserved.AutoSettings.SkipSetting);
        Assert.Equal(autoSettings.Timeline, preserved.AutoSettings.Timeline);
    }

    [Fact]
    public async Task ConcurrentLoginDoesNotTurnCommittedDeckSaveIntoUnauthorized()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null)
        {
            return;
        }

        await scope.Store.InitializeAsync(CancellationToken.None);
        var player = await scope.Store.GetOrCreatePendingAsync(
            $"postgres-deck-race-{Guid.NewGuid():N}",
            CancellationToken.None);
        var currentSession = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);
        var commitReached = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSaveReturn = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var saveStore = scope.CreateStore(
            TutorialRunMode.Restoration,
            async cancellationToken =>
            {
                commitReached.TrySetResult();
                await allowSaveReturn.Task.WaitAsync(cancellationToken);
            });
        var expectedDecks = new[]
        {
            new PlayerDeckRecord(
                1,
                [
                    new PlayerDeckPositionRecord(1, 201),
                    new PlayerDeckPositionRecord(2, 101)
                ])
        };

        var saveTask = saveStore.ReplaceNormalDecksAsync(
            currentSession.UserId,
            currentSession.AccessToken,
            currentSession.SessionId,
            expectedDecks,
            CancellationToken.None);
        await commitReached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        PlayerRecord rotated;
        try
        {
            rotated = await scope.Store.LoginAsync(player.UserId, CancellationToken.None);
        }
        finally
        {
            allowSaveReturn.TrySetResult();
        }

        var saved = await saveTask;
        Assert.NotNull(saved);
        Assert.Equal(currentSession.AccessToken, saved!.AccessToken);
        Assert.Equal(currentSession.SessionId, saved.SessionId);
        AssertStarterUnits(saved.Units);
        Assert.Equal(
            new[] { (1, 201), (2, 101) },
            Assert.Single(saved.Decks).Positions.Select(position => (position.Pos, position.UnitId)));
        Assert.Null(
            await scope.Store.GetAuthorizedAsync(
                currentSession.UserId,
                currentSession.AccessToken,
                currentSession.SessionId,
                requireSessionId: true,
                CancellationToken.None));
        Assert.NotNull(
            await scope.Store.GetAuthorizedAsync(
                rotated.UserId,
                rotated.AccessToken,
                rotated.SessionId,
                requireSessionId: true,
                CancellationToken.None));

        var persisted = await scope.Store.GetByUserIdAsync(player.UserId, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal(
            new[] { (1, 201), (2, 101) },
            Assert.Single(persisted!.Decks).Positions.Select(position => (position.Pos, position.UnitId)));
    }

    private static void AssertStarterUnits(IEnumerable<PlayerUnitRecord> units)
    {
        var starterUnits = units
            .Where(unit => CompatibilityPlayerDefaults.StarterUnitIds.Contains(unit.UnitId))
            .OrderBy(unit => unit.UnitId)
            .ToArray();
        Assert.Equal(
            CompatibilityPlayerDefaults.StarterUnitIds,
            starterUnits.Select(unit => unit.UnitId));
        Assert.All(starterUnits, AssertStarterUnit);
    }

    // Starters back-filled for pre-existing players by the immutable
    // Migrations/0002__player_core.sql:178-205 keep that migration's literal
    // skill_max_step 3; only newly created rows use
    // CompatibilityPlayerDefaults.StarterSkillMaxStep (no back-fill by design).
    private static void AssertLegacyMigrationBackfilledStarterUnits(
        IEnumerable<PlayerUnitRecord> units)
    {
        var starterUnits = units
            .Where(unit => CompatibilityPlayerDefaults.StarterUnitIds.Contains(unit.UnitId))
            .OrderBy(unit => unit.UnitId)
            .ToArray();
        Assert.Equal(
            CompatibilityPlayerDefaults.StarterUnitIds,
            starterUnits.Select(unit => unit.UnitId));
        Assert.All(starterUnits, unit =>
        {
            Assert.Equal(1, unit.Level);
            Assert.Equal(0, unit.Exp);
            Assert.Equal(0, unit.PromotionLevel);
            Assert.Equal(1, unit.UnitRank);
            Assert.Equal(3, unit.SkillMaxStep);
            Assert.False(unit.IsViewPromotion);
            Assert.Equal(0, unit.SynonymMaxHp);
            Assert.Equal(0, unit.SynonymAttack);
        });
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

    private sealed class PostgresTestScope : IAsyncDisposable
    {
        private readonly string schemaName;
        private readonly string schemaConnectionString;
        private readonly string storeConnectionString;

        private PostgresTestScope(
            string schemaName,
            string schemaConnectionString,
            string storeConnectionString,
            PostgresPlayerStore store)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            this.storeConnectionString = storeConnectionString;
            Store = store;
        }

        public PostgresPlayerStore Store { get; }

        public Task MigrateAsync(CancellationToken cancellationToken) =>
            PostgresTestEnvironment.MigrateAsync(
                BuildConfiguration(storeConnectionString, RuntimeTier.ReleaseCandidate),
                cancellationToken);

        public PostgresPlayerStore CreateStore(
            TutorialRunMode tutorialMode,
            Func<CancellationToken, Task>? afterNormalDeckCommitAsync = null,
            IReadOnlyList<int>? homeBackgroundItemIds = null,
            IReadOnlyList<int>? homeBgmItemIds = null,
            RuntimeTier runtimeTier = RuntimeTier.ReleaseCandidate) =>
            BuildStore(
                BuildConfiguration(storeConnectionString, runtimeTier),
                tutorialMode,
                afterNormalDeckCommitAsync,
                homeBackgroundItemIds,
                homeBgmItemIds);

        private static PostgresPlayerStore BuildStore(
            IConfiguration configuration,
            TutorialRunMode tutorialMode,
            Func<CancellationToken, Task>? afterNormalDeckCommitAsync = null,
            IReadOnlyList<int>? homeBackgroundItemIds = null,
            IReadOnlyList<int>? homeBgmItemIds = null)
        {
            return new PostgresPlayerStore(
                configuration,
                Options.Create(
                    new LostFlagOptions
                    {
                        TutorialMode = tutorialMode
                    }),
                Options.Create(
                    new HomeCustomizationOptions
                    {
                        LocalCompatibilityInitialBackgroundItemIds =
                            (homeBackgroundItemIds ?? []).ToArray(),
                        LocalCompatibilityInitialBgmItemIds =
                            (homeBgmItemIds ?? []).ToArray()
                    }),
                afterNormalDeckCommitAsync);
        }

        private static IConfiguration BuildConfiguration(
            string connectionString,
            RuntimeTier runtimeTier) =>
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = connectionString,
                        ["Runtime:Tier"] = runtimeTier.ToString()
                    })
                .Build();

        public async Task ExecuteAsync(string sql, long userId)
        {
            await using var scopedConnection = new NpgsqlConnection(storeConnectionString);
            await scopedConnection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, scopedConnection);
            command.Parameters.AddWithValue("user_id", userId);
            await command.ExecuteNonQueryAsync();
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var scopedConnection = new NpgsqlConnection(storeConnectionString);
            await scopedConnection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, scopedConnection);
            await command.ExecuteNonQueryAsync();
        }

        public async Task ExecuteAsync(
            string sql,
            IReadOnlyDictionary<string, object> parameters)
        {
            await using var scopedConnection = new NpgsqlConnection(storeConnectionString);
            await scopedConnection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, scopedConnection);
            foreach (var parameter in parameters)
            {
                command.Parameters.AddWithValue(parameter.Key, parameter.Value);
            }

            await command.ExecuteNonQueryAsync();
        }

        public async Task<long[]> QueryAsync(string sql, long userId)
        {
            await using var scopedConnection = new NpgsqlConnection(storeConnectionString);
            await scopedConnection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, scopedConnection);
            command.Parameters.AddWithValue("user_id", userId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var values = new long[reader.FieldCount];
            for (var index = 0; index < values.Length; index++)
            {
                values[index] = reader.GetInt64(index);
            }

            return values;
        }

        public static async Task<PostgresTestScope?> TryCreateAsync(
            TutorialRunMode tutorialMode = TutorialRunMode.Restoration,
            RuntimeTier runtimeTier = RuntimeTier.ReleaseCandidate,
            bool migrate = true)
        {
            var localConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_gacha_test_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(localConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }

            var connectionString = new NpgsqlConnectionStringBuilder(localConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = BuildConfiguration(connectionString, runtimeTier);
            if (migrate)
            {
                await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
            }

            return new PostgresTestScope(
                schemaName,
                localConnectionString,
                connectionString,
                BuildStore(configuration, tutorialMode));
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
