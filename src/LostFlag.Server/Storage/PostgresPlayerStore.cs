using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using LostFlag.Server.Configuration;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Storage;

public sealed class PostgresPlayerStore : IPlayerStore
{
    private readonly string connectionString;
    private readonly TutorialRunMode tutorialRunMode;
    private readonly int initialIntroductionCheckpoint;
    private readonly int[] initialHomeBackgroundEntitlementItemIds;
    private readonly int[] initialHomeBgmEntitlementItemIds;
    private readonly Func<CancellationToken, Task>? afterNormalDeckCommitAsync;

    public PostgresPlayerStore(
        IConfiguration configuration,
        IOptions<LostFlagOptions>? optionsAccessor = null,
        IOptions<HomeCustomizationOptions>? homeCustomizationOptionsAccessor = null,
        IOptions<RuntimeOptions>? runtimeOptionsAccessor = null)
        : this(
            configuration,
            optionsAccessor,
            homeCustomizationOptionsAccessor,
            afterNormalDeckCommitAsync: null)
    {
    }

    internal PostgresPlayerStore(
        IConfiguration configuration,
        IOptions<LostFlagOptions>? optionsAccessor,
        Func<CancellationToken, Task>? afterNormalDeckCommitAsync)
        : this(configuration, optionsAccessor, null, afterNormalDeckCommitAsync)
    {
    }

    internal PostgresPlayerStore(
        IConfiguration configuration,
        IOptions<LostFlagOptions>? optionsAccessor,
        IOptions<HomeCustomizationOptions>? homeCustomizationOptionsAccessor,
        Func<CancellationToken, Task>? afterNormalDeckCommitAsync)
    {
        connectionString = configuration.GetConnectionString("LostFlag")
            ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
        tutorialRunMode = optionsAccessor?.Value.TutorialMode ?? TutorialRunMode.Restoration;
        initialIntroductionCheckpoint =
            optionsAccessor?.Value.InitialIntroductionCheckpoint ??
            TutorialProgression.RestorationInitialCheckpoint;
        initialHomeBackgroundEntitlementItemIds =
            homeCustomizationOptionsAccessor?.Value.GetInitialBackgroundItemIds() ??
            HomeCustomizationOptions.GetSafeInitialBackgroundItemIds(null);
        initialHomeBgmEntitlementItemIds =
            homeCustomizationOptionsAccessor?.Value.GetInitialBgmItemIds() ??
            HomeCustomizationOptions.GetSafeInitialBgmItemIds(null);
        this.afterNormalDeckCommitAsync = afterNormalDeckCommitAsync;
    }

    public string ProviderName => "Postgres";

    internal static async Task<PlayerRecord> ReadInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long userId,
        CancellationToken cancellationToken)
    {
        PlayerRecord player;
        await using (var command = new NpgsqlCommand(
            "SELECT * FROM players WHERE user_id=@user FOR UPDATE;", connection, transaction))
        {
            command.Parameters.AddWithValue("user", userId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The locked gameplay player does not exist.");
            player = Map(reader);
        }
        player = await AttachUnitsAsync(connection, player, cancellationToken, transaction);
        return await AttachDecksAsync(connection, player, cancellationToken, transaction);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT
                player.user_id,
                player.device_uuid,
                player.alias_id,
                player.user_name,
                player.user_comment,
                player.profile_setting,
                player.crypto_key,
                player.access_token,
                player.session_id,
                player.is_created,
                player.total_login_count,
                player.last_login_at,
                player.introduction_checkpoint,
                player.tutorial_gacha_played,
                player.tutorial_completion_reward_eligible,
                player.tutorial_completion_reward_revision,
                player.tutorial_completion_reward_granted_at,
                player.checked_function_ids,
                player.favorite_unit_id,
                player.is_favorite_unit_promotion,
                player.home_background_id,
                player.home_bgm_id,
                player.created_at,
                background_entitlement.user_id,
                background_entitlement.item_id,
                background_seed_state.user_id,
                bgm_entitlement.user_id,
                bgm_entitlement.item_id,
                bgm_seed_state.user_id,
                unit.user_id,
                unit.unit_id,
                unit.got_at,
                unit.level,
                unit.exp,
                unit.promotion_level,
                unit.unit_rank,
                unit.skill_max_step,
                unit.is_view_promotion,
                unit.synonym_max_hp,
                unit.synonym_attack,
                deck.user_id,
                deck.deck_id,
                deck.created_at,
                deck.updated_at,
                position.user_id,
                position.deck_id,
                position.pos,
                position.unit_id
            FROM players AS player
            LEFT JOIN player_home_background_entitlements AS background_entitlement
                ON background_entitlement.user_id = player.user_id
            LEFT JOIN player_home_background_entitlement_seed_state AS background_seed_state
                ON background_seed_state.user_id = player.user_id
            LEFT JOIN player_home_bgm_entitlements AS bgm_entitlement
                ON bgm_entitlement.user_id = player.user_id
            LEFT JOIN player_home_bgm_entitlement_seed_state AS bgm_seed_state
                ON bgm_seed_state.user_id = player.user_id
            LEFT JOIN player_units AS unit
                ON unit.user_id = player.user_id
            LEFT JOIN player_decks AS deck
                ON deck.user_id = player.user_id
            LEFT JOIN player_deck_positions AS position
                ON position.user_id = deck.user_id
               AND position.deck_id = deck.deck_id
            LIMIT 0;
            """,
            connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<PlayerRecord> GetOrCreatePendingAsync(
        string deviceUuid,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        var cryptoKey = CredentialGenerator.CryptoKey();
        var accessToken = CredentialGenerator.AccessToken();
        const string insert =
            """
            WITH allocated AS (
                SELECT nextval('players_user_id_seq')::bigint AS user_id
            )
            , upserted AS (
                INSERT INTO players (
                    user_id, device_uuid, alias_id, user_name, crypto_key, access_token,
                    introduction_checkpoint, home_background_id, home_bgm_id
                )
                SELECT
                    allocated.user_id,
                    @device_uuid,
                    'L' || allocated.user_id::text,
                    'Local Player',
                    @crypto_key,
                    @access_token,
                    @initial_introduction_checkpoint,
                    @home_background_id,
                    @home_bgm_id
                FROM allocated
                ON CONFLICT (device_uuid) DO UPDATE
                    SET device_uuid = EXCLUDED.device_uuid
                RETURNING *
            ), seeded_units AS (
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
                )
                SELECT
                    user_id,
                    starter.unit_id,
                    created_at,
                    @starter_level,
                    @starter_exp,
                    @starter_promotion_level,
                    @starter_unit_rank,
                    @starter_skill_max_step,
                    FALSE,
                    0,
                    0
                FROM upserted
                CROSS JOIN unnest(@starter_unit_ids::integer[]) AS starter (unit_id)
                ON CONFLICT (user_id, unit_id) DO NOTHING
                RETURNING user_id
            ), seeded_deck AS (
                INSERT INTO player_decks (user_id, deck_id)
                SELECT user_id, @starter_deck_id
                FROM upserted
                ON CONFLICT (user_id, deck_id) DO NOTHING
                RETURNING user_id
            ), seeded_positions AS (
                INSERT INTO player_deck_positions (user_id, deck_id, pos, unit_id)
                SELECT seeded_deck.user_id,
                       @starter_deck_id,
                       starter.pos,
                       starter.unit_id
                FROM seeded_deck
                CROSS JOIN (
                    VALUES
                        (@starter_first_position, @first_starter_unit_id),
                        (@starter_second_position, @favorite_unit_id)
                ) AS starter (pos, unit_id)
                ON CONFLICT (user_id, deck_id, pos) DO NOTHING
            ), seeded_home_background_entitlements AS (
                INSERT INTO player_home_background_entitlements (user_id, item_id)
                SELECT upserted.user_id, entitlement.item_id
                FROM upserted
                CROSS JOIN unnest(@home_background_entitlement_item_ids::integer[]) AS entitlement (item_id)
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM player_home_background_entitlement_seed_state
                    WHERE player_home_background_entitlement_seed_state.user_id = upserted.user_id
                )
                ON CONFLICT (user_id, item_id) DO NOTHING
            ), marked_home_background_entitlement_seed AS (
                INSERT INTO player_home_background_entitlement_seed_state (user_id)
                SELECT user_id
                FROM upserted
                ON CONFLICT (user_id) DO NOTHING
            ), seeded_home_bgm_entitlements AS (
                INSERT INTO player_home_bgm_entitlements (user_id, item_id)
                SELECT upserted.user_id, entitlement.item_id
                FROM upserted
                CROSS JOIN unnest(@home_bgm_entitlement_item_ids::integer[]) AS entitlement (item_id)
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM player_home_bgm_entitlement_seed_state
                    WHERE player_home_bgm_entitlement_seed_state.user_id = upserted.user_id
                )
                ON CONFLICT (user_id, item_id) DO NOTHING
            ), marked_home_bgm_entitlement_seed AS (
                INSERT INTO player_home_bgm_entitlement_seed_state (user_id)
                SELECT user_id
                FROM upserted
                ON CONFLICT (user_id) DO NOTHING
            )
            SELECT upserted.*
            FROM upserted;
            """;

        await using var command = new NpgsqlCommand(insert, connection);
        command.Parameters.AddWithValue("device_uuid", deviceUuid);
        command.Parameters.AddWithValue("crypto_key", cryptoKey);
        command.Parameters.AddWithValue("access_token", accessToken);
        command.Parameters.AddWithValue(
            "initial_introduction_checkpoint",
            initialIntroductionCheckpoint);
        command.Parameters.AddWithValue(
            "home_background_id",
            CompatibilityPlayerDefaults.HomeBackgroundId);
        command.Parameters.AddWithValue(
            "home_bgm_id",
            CompatibilityPlayerDefaults.HomeBgmId);
        command.Parameters.AddWithValue(
            "starter_unit_ids",
            CompatibilityPlayerDefaults.StarterUnitIds.ToArray());
        command.Parameters.AddWithValue(
            "starter_level",
            CompatibilityPlayerDefaults.StarterLevel);
        command.Parameters.AddWithValue(
            "starter_exp",
            CompatibilityPlayerDefaults.StarterExp);
        command.Parameters.AddWithValue(
            "starter_promotion_level",
            CompatibilityPlayerDefaults.StarterPromotionLevel);
        command.Parameters.AddWithValue(
            "starter_unit_rank",
            CompatibilityPlayerDefaults.StarterUnitRank);
        command.Parameters.AddWithValue(
            "starter_skill_max_step",
            CompatibilityPlayerDefaults.StarterSkillMaxStep);
        command.Parameters.AddWithValue(
            "starter_deck_id",
            CompatibilityPlayerDefaults.StarterDeckId);
        command.Parameters.AddWithValue(
            "starter_first_position",
            CompatibilityPlayerDefaults.StarterFirstPosition);
        command.Parameters.AddWithValue(
            "starter_second_position",
            CompatibilityPlayerDefaults.StarterSecondPosition);
        command.Parameters.AddWithValue(
            "first_starter_unit_id",
            CompatibilityPlayerDefaults.FirstStarterUnitId);
        command.Parameters.AddWithValue(
            "favorite_unit_id",
            CompatibilityPlayerDefaults.FavoriteUnitId);
        command.Parameters.AddWithValue(
            "home_background_entitlement_item_ids",
            initialHomeBackgroundEntitlementItemIds);
        command.Parameters.AddWithValue(
            "home_bgm_entitlement_item_ids",
            initialHomeBgmEntitlementItemIds);
        return await ReadSingleAsync(command, cancellationToken);
    }

    public async Task<TutorialGachaCompletion> CompleteTutorialGachaAsync(
        long userId,
        string accessToken,
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId))
        {
            return TutorialGachaCompletion.Unauthorized();
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        var repairedOrExisting = await FindAsync(
            connection,
            """
            UPDATE players
            SET introduction_checkpoint = GREATEST(
                    introduction_checkpoint,
                    @post_gacha_checkpoint),
                tutorial_gacha_played = TRUE
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
              AND (
                  tutorial_gacha_played = TRUE
                  OR introduction_checkpoint >= @post_gacha_checkpoint)
            RETURNING *
            """,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
                command.Parameters.AddWithValue("session_id", sessionId);
                command.Parameters.AddWithValue(
                    "post_gacha_checkpoint",
                    TutorialProgress.CompatibilityPostGachaCheckpoint);
            },
            cancellationToken);
        if (repairedOrExisting is not null)
        {
            return new TutorialGachaCompletion(repairedOrExisting, false, true);
        }

        var updated = await FindAsync(
            connection,
            """
            UPDATE players
            SET introduction_checkpoint = @post_gacha_checkpoint,
                tutorial_gacha_played = TRUE
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
              AND tutorial_gacha_played = FALSE
              AND introduction_checkpoint < @post_gacha_checkpoint
            RETURNING *
            """,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
                command.Parameters.AddWithValue("session_id", sessionId);
                command.Parameters.AddWithValue(
                    "post_gacha_checkpoint",
                    TutorialProgress.CompatibilityPostGachaCheckpoint);
            },
            cancellationToken);
        if (updated is not null)
        {
            return new TutorialGachaCompletion(updated, true, true);
        }

        var existing = await FindAsync(
            connection,
            """
            SELECT * FROM players
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
            """,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
                command.Parameters.AddWithValue("session_id", sessionId);
            },
            cancellationToken);
        return existing is null
            ? TutorialGachaCompletion.Unauthorized()
            : new TutorialGachaCompletion(existing, false, true);
    }

    public async Task<PlayerRecord?> AdvanceIntroductionCheckpointAsync(
        long userId,
        string accessToken,
        int checkpoint,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(accessToken))
        {
            return null;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(
            connection,
            """
            UPDATE players
            SET introduction_checkpoint = GREATEST(introduction_checkpoint, @checkpoint)
            WHERE user_id = @user_id
              AND access_token = @access_token
            RETURNING *
            """,
            command =>
            {
                command.Parameters.AddWithValue("checkpoint", checkpoint);
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
            },
            cancellationToken);
    }

    public async Task<PlayerRecord?> SetUserNameAsync(
        long userId,
        string accessToken,
        string sessionId,
        string userName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(accessToken))
        {
            return null;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(
            connection,
            """
            UPDATE players
            SET user_name = @user_name
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND (@session_id = '' OR session_id = @session_id)
            RETURNING *
            """,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
                command.Parameters.AddWithValue("session_id", sessionId ?? string.Empty);
                command.Parameters.AddWithValue("user_name", userName);
            },
            cancellationToken);
    }

    public async Task<PlayerRecord?> SetUserCommentAsync(
        long userId,
        string accessToken,
        string sessionId,
        string userComment,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userComment);
        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(
            connection,
            """
            UPDATE players
            SET user_comment = @user_comment
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
            RETURNING *
            """,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
                command.Parameters.AddWithValue("session_id", sessionId);
                command.Parameters.AddWithValue("user_comment", userComment);
            },
            cancellationToken);
    }

    public async Task<PlayerRecord?> SetProfileSettingAsync(
        long userId,
        string accessToken,
        string sessionId,
        PlayerProfileSettingRecord profileSetting,
        CancellationToken cancellationToken,
        int clientVersion = 0)
    {
        ArgumentNullException.ThrowIfNull(profileSetting);
        if (!ProfileLayerPolicy.CanSave(profileSetting, clientVersion) ||
            (MusicPackCatalog.Contains(profileSetting.BgmId) && clientVersion < MusicPackCatalog.MinimumClientVersion) ||
            !HomeCustomizationOptions.IsVerifiedBackgroundItemId(profileSetting.BackgroundId) ||
            !HomeCustomizationOptions.IsVerifiedBgmItemId(profileSetting.BgmId) ||
            string.IsNullOrEmpty(accessToken) ||
            string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(
            connection,
            """
            UPDATE players
            SET profile_setting = @profile_setting
            WHERE user_id = @user_id
              AND (@allow_extended_profile OR
                   CASE WHEN jsonb_typeof(profile_setting->'character_info') = 'array'
                        THEN jsonb_array_length(profile_setting->'character_info') ELSE 0 END <= 3)
              AND (@allow_music_profile OR
                   COALESCE(profile_setting->>'bgm_id', '') <> ALL(@published_music_ids::text[]))
              AND access_token = @access_token
              AND session_id = @session_id
              AND EXISTS (
                  SELECT 1
                  FROM player_home_background_entitlements
                  WHERE user_id = @user_id
                    AND item_id = @background_item_id)
              AND (@published_music OR EXISTS (
                  SELECT 1
                  FROM player_home_bgm_entitlements
                  WHERE user_id = @user_id
                    AND item_id = @bgm_item_id))
              AND NOT EXISTS (
                  SELECT 1
                  FROM unnest(@profile_character_item_ids::integer[]) AS selected (item_id)
                  WHERE NOT EXISTS (
                      SELECT 1
                      FROM player_asset_balances AS inventory
                      WHERE inventory.user_id = @user_id
                        AND inventory.assortment_type = 2201
                        AND inventory.asset_id = selected.item_id
                        AND inventory.amount > 0))
            RETURNING *
            """,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
                command.Parameters.AddWithValue("session_id", sessionId);
                command.Parameters.AddWithValue("background_item_id", profileSetting.BackgroundId);
                command.Parameters.AddWithValue("allow_extended_profile",
                    clientVersion >= ProfileLayerPolicy.TenLayerClientVersion);
                command.Parameters.AddWithValue("allow_music_profile",
                    clientVersion >= MusicPackCatalog.MinimumClientVersion);
                command.Parameters.AddWithValue("published_music_ids", MusicPackCatalog.ItemIds
                    .Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray());
                command.Parameters.AddWithValue("bgm_item_id", profileSetting.BgmId);
                command.Parameters.AddWithValue("published_music", MusicPackCatalog.Contains(profileSetting.BgmId));
                command.Parameters.AddWithValue("profile_character_item_ids", profileSetting.Characters
                    .Where(character => character.ItemId != 0)
                    .Select(character => character.ItemId).Distinct().ToArray());
                command.Parameters.Add(
                    new NpgsqlParameter(
                        "profile_setting",
                        NpgsqlDbType.Jsonb)
                    {
                        Value = JsonSerializer.Serialize(profileSetting.Snapshot())
                    });
            },
            cancellationToken);
    }

    public async Task<PlayerRecord?> ReplaceCheckedFunctionIdsAsync(
        long userId,
        string accessToken,
        string sessionId,
        IReadOnlyCollection<int> functionIds,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        var normalizedIds = functionIds.Distinct().Order().ToArray();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(
            connection,
            """
            UPDATE players
            SET checked_function_ids = @checked_function_ids
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
            RETURNING *
            """,
            command =>
            {
                command.Parameters.AddWithValue("checked_function_ids", normalizedIds);
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
                command.Parameters.AddWithValue("session_id", sessionId);
            },
            cancellationToken);
    }

    public async Task<PlayerRecord?> SetFavoriteUnitAsync(
        long userId,
        string accessToken,
        string sessionId,
        int unitId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(
            connection,
            """
            UPDATE players
            SET favorite_unit_id = @unit_id,
                is_favorite_unit_promotion = FALSE
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
            RETURNING *;
            """,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
                command.Parameters.AddWithValue("session_id", sessionId);
                command.Parameters.AddWithValue("unit_id", unitId);
            },
            cancellationToken);
    }

    public async Task<PlayerRecord?> SetUnitViewPromotionAsync(
        long userId,
        string accessToken,
        string sessionId,
        int unitId,
        bool isViewPromotion,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        PlayerRecord lockedPlayer;
        await using (var lockCommand = new NpgsqlCommand(
                         """
                         SELECT *
                         FROM players
                         WHERE user_id = @user_id
                           AND access_token = @access_token
                           AND session_id = @session_id
                         FOR UPDATE;
                         """,
                         connection,
                         transaction))
        {
            lockCommand.Parameters.AddWithValue("user_id", userId);
            lockCommand.Parameters.AddWithValue("access_token", accessToken);
            lockCommand.Parameters.AddWithValue("session_id", sessionId);
            await using var reader = await lockCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            lockedPlayer = Map(reader);
        }

        await using (var updateCommand = new NpgsqlCommand(
                         """
                         UPDATE player_units
                         SET is_view_promotion = @is_view_promotion
                         WHERE user_id = @user_id
                           AND unit_id = @unit_id;
                         """,
                         connection,
                         transaction))
        {
            updateCommand.Parameters.AddWithValue("user_id", userId);
            updateCommand.Parameters.AddWithValue("unit_id", unitId);
            updateCommand.Parameters.AddWithValue("is_view_promotion", isViewPromotion);
            if (await updateCommand.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }
        }

        var updated = await AttachUnitsAsync(
            connection,
            lockedPlayer,
            cancellationToken,
            transaction);
        updated = await AttachDecksAsync(
            connection,
            updated,
            cancellationToken,
            transaction);
        updated = await AttachHomeCustomizationEntitlementsAsync(
            connection,
            updated,
            cancellationToken,
            transaction);
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<PlayerRecord?> SetHomeBgmAsync(
        long userId,
        string accessToken,
        string sessionId,
        int itemId,
        CancellationToken cancellationToken)
    {
        if (!HomeCustomizationOptions.IsVerifiedBgmItemId(itemId) ||
            string.IsNullOrEmpty(accessToken) ||
            string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(
            connection,
            """
            UPDATE players
            SET home_bgm_id = @item_id
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
              AND (@published_music OR EXISTS (
                    SELECT 1
                    FROM player_home_bgm_entitlements
                    WHERE player_home_bgm_entitlements.user_id = players.user_id
                      AND player_home_bgm_entitlements.item_id = @item_id
              ))
            RETURNING *;
            """,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
                command.Parameters.AddWithValue("session_id", sessionId);
                command.Parameters.AddWithValue("item_id", itemId);
                command.Parameters.AddWithValue("published_music", MusicPackCatalog.Contains(itemId));
            },
            cancellationToken);
    }

    public async Task<PlayerRecord?> SetHomeBackgroundAsync(
        long userId,
        string accessToken,
        string sessionId,
        int itemId,
        CancellationToken cancellationToken)
    {
        if (!HomeCustomizationOptions.IsVerifiedBackgroundItemId(itemId) ||
            string.IsNullOrEmpty(accessToken) ||
            string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(
            connection,
            """
            UPDATE players
            SET home_background_id = @item_id
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
              AND EXISTS (
                    SELECT 1
                    FROM player_home_background_entitlements
                    WHERE player_home_background_entitlements.user_id = players.user_id
                      AND player_home_background_entitlements.item_id = @item_id
              )
            RETURNING *;
            """,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
                command.Parameters.AddWithValue("session_id", sessionId);
                command.Parameters.AddWithValue("item_id", itemId);
            },
            cancellationToken);
    }

    public async Task<PlayerRecord?> ReplaceNormalDecksAsync(
        long userId,
        string accessToken,
        string sessionId,
        IReadOnlyList<PlayerDeckRecord> decks,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        var normalizedDecks = NormalizeDecks(decks);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            userId,
            cancellationToken);

        PlayerRecord lockedPlayer;
        await using (var lockCommand = new NpgsqlCommand(
                         """
                         SELECT *
                         FROM players
                         WHERE user_id = @user_id
                           AND access_token = @access_token
                           AND session_id = @session_id
                         FOR UPDATE;
                         """,
                         connection,
                         transaction))
        {
            lockCommand.Parameters.AddWithValue("user_id", userId);
            lockCommand.Parameters.AddWithValue("access_token", accessToken);
            lockCommand.Parameters.AddWithValue("session_id", sessionId);
            await using var reader = await lockCommand.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.DisposeAsync();
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }

            lockedPlayer = Map(reader);
        }

        var selectedEquipmentAuthIds = normalizedDecks
            .SelectMany(deck => deck.Positions)
            .SelectMany(position => position.Equipments)
            .Select(equipment => equipment.AuthId)
            .Where(authId => authId > 0)
            .Distinct()
            .Order()
            .ToArray();
        if (!await LockActiveEquipmentsAsync(
                connection,
                transaction,
                userId,
                selectedEquipmentAuthIds,
                cancellationToken))
        {
            if (await AnyDeckEquipmentInWarehouseAsync(
                    connection,
                    transaction,
                    userId,
                    selectedEquipmentAuthIds,
                    cancellationToken))
            {
                throw new PlayerEquipmentInWarehouseException();
            }

            throw new PlayerEquipmentUnavailableException();
        }

        await using (var deletePositions = new NpgsqlCommand(
                         """
                         DELETE FROM player_deck_positions
                         WHERE user_id = @user_id AND deck_id = ANY(@deck_ids);
                         """,
                         connection,
                         transaction))
        {
            deletePositions.Parameters.AddWithValue("user_id", userId);
            deletePositions.Parameters.AddWithValue(
                "deck_ids",
                normalizedDecks.Select(deck => deck.DeckId).ToArray());
            await deletePositions.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var deck in normalizedDecks)
        {
            await using (var deckCommand = new NpgsqlCommand(
                             """
                             INSERT INTO player_decks
                                 (user_id, deck_id, updated_at, auto_settings_json)
                             VALUES (@user_id, @deck_id, NOW(), @auto_settings_json)
                             ON CONFLICT (user_id, deck_id)
                             DO UPDATE SET updated_at = EXCLUDED.updated_at,
                                           auto_settings_json =
                                               EXCLUDED.auto_settings_json;
                             """,
                             connection,
                             transaction))
            {
                deckCommand.Parameters.AddWithValue("user_id", userId);
                deckCommand.Parameters.AddWithValue("deck_id", deck.DeckId);
                deckCommand.Parameters.Add(
                    new NpgsqlParameter("auto_settings_json", NpgsqlDbType.Jsonb)
                    {
                        Value = deck.AutoSettings is { } autoSettings
                            ? JsonSerializer.Serialize(autoSettings)
                            : DBNull.Value
                    });
                await deckCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var position in deck.Positions)
            {
                await using var positionCommand = new NpgsqlCommand(
                    """
                    INSERT INTO player_deck_positions (user_id, deck_id, pos, unit_id)
                    VALUES (@user_id, @deck_id, @pos, @unit_id);
                    """,
                    connection,
                    transaction);
                positionCommand.Parameters.AddWithValue("user_id", userId);
                positionCommand.Parameters.AddWithValue("deck_id", deck.DeckId);
                positionCommand.Parameters.AddWithValue("pos", position.Pos);
                positionCommand.Parameters.AddWithValue("unit_id", position.UnitId);
                await positionCommand.ExecuteNonQueryAsync(cancellationToken);

                foreach (var equipment in position.Equipments)
                {
                    await using var equipmentCommand = new NpgsqlCommand(
                        """
                        INSERT INTO player_deck_position_equipments
                            (user_id, deck_id, pos, slot, equipment_auth_id)
                        VALUES
                            (@user_id, @deck_id, @pos, @slot, @equipment_auth_id);
                        """,
                        connection,
                        transaction);
                    equipmentCommand.Parameters.AddWithValue("user_id", userId);
                    equipmentCommand.Parameters.AddWithValue("deck_id", deck.DeckId);
                    equipmentCommand.Parameters.AddWithValue("pos", position.Pos);
                    equipmentCommand.Parameters.AddWithValue("slot", equipment.Slot);
                    equipmentCommand.Parameters.AddWithValue(
                        "equipment_auth_id",
                        equipment.AuthId);
                    await equipmentCommand.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }

        var updated = await AttachUnitsAsync(
            connection,
            lockedPlayer,
            cancellationToken,
            transaction);
        updated = await AttachDecksAsync(
            connection,
            updated,
            cancellationToken,
            transaction);
        updated = await AttachHomeCustomizationEntitlementsAsync(
            connection,
            updated,
            cancellationToken,
            transaction);
        await transaction.CommitAsync(cancellationToken);
        if (afterNormalDeckCommitAsync is not null)
        {
            await afterNormalDeckCommitAsync(cancellationToken);
        }

        return updated;
    }

    public async Task<PlayerRecord?> GetByDeviceUuidAsync(
        string deviceUuid,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(
            connection,
            "SELECT * FROM players WHERE device_uuid = @device_uuid",
            command => command.Parameters.AddWithValue("device_uuid", deviceUuid),
            cancellationToken);
    }

    public async Task<PlayerRecord?> GetByUserIdAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(
            connection,
            "SELECT * FROM players WHERE user_id = @user_id",
            command => command.Parameters.AddWithValue("user_id", userId),
            cancellationToken);
    }

    public async Task<string?> GetUserNameAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT user_name FROM players WHERE user_id = @user_id",
            connection);
        command.Parameters.AddWithValue("user_id", userId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is string userName ? userName : null;
    }

    public async Task<PlayerRecord?> GetAuthorizedAsync(
        long userId,
        string accessToken,
        string sessionId,
        bool requireSessionId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (requireSessionId && string.IsNullOrEmpty(sessionId))
        {
            return null;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        var sql = requireSessionId
            ? """
              SELECT * FROM players
              WHERE user_id = @user_id
                AND access_token = @access_token
                AND session_id = @session_id
              """
            : """
              SELECT * FROM players
              WHERE user_id = @user_id
                AND access_token = @access_token
              """;

        return await FindAsync(
            connection,
            sql,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
                if (requireSessionId)
                {
                    command.Parameters.AddWithValue("session_id", sessionId);
                }
            },
            cancellationToken);
    }

    public async Task<PlayerRecord?> MarkCreatedAsync(
        long userId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(accessToken))
        {
            return null;
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(
            connection,
            """
            UPDATE players
            SET is_created = TRUE
            WHERE user_id = @user_id
              AND access_token = @access_token
            RETURNING *;
            """,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("access_token", accessToken);
            },
            cancellationToken);
    }

    public async Task<PlayerRecord> LoginAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE players
            SET is_created = TRUE,
                access_token = @access_token,
                session_id = @session_id,
                total_login_count = total_login_count + 1,
                last_login_at = NOW()
            WHERE user_id = @user_id
            RETURNING *;
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, userId, cancellationToken);
        await RepairHomeCustomizationAsync(
            connection,
            transaction,
            userId,
            cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("access_token", CredentialGenerator.AccessToken());
        command.Parameters.AddWithValue("session_id", CredentialGenerator.SessionId());
        var player = await ReadSingleAsync(command, cancellationToken);
        await PostgresLoginBattleRecovery.CloseInterruptedAsync(
            connection, transaction, userId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return player;
    }

    public async Task<PlayerRecord?> RevokeGameSessionAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE players
            SET access_token = @access_token,
                session_id = ''
            WHERE user_id = @user_id
            RETURNING *;
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(
            connection,
            sql,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue(
                    "access_token",
                    CredentialGenerator.AccessToken());
            },
            cancellationToken);
    }

    private async Task<PlayerRecord?> FindAsync(
        NpgsqlConnection connection,
        string sql,
        Action<NpgsqlCommand> configure,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        configure(command);
        PlayerRecord? player;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            player = await reader.ReadAsync(cancellationToken) ? Map(reader) : null;
        }

        if (player is null)
        {
            return null;
        }

        var withUnits = await AttachUnitsAsync(connection, player, cancellationToken);
        var withDecks = await AttachDecksAsync(connection, withUnits, cancellationToken);
        return await AttachHomeCustomizationEntitlementsAsync(
            connection,
            withDecks,
            cancellationToken);
    }

    private async Task<PlayerRecord> ReadSingleAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        PlayerRecord player;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new KeyNotFoundException("The requested player does not exist.");
            }

            player = Map(reader);
        }

        var withUnits = await AttachUnitsAsync(
            command.Connection!,
            player,
            cancellationToken,
            command.Transaction);
        var withDecks = await AttachDecksAsync(
            command.Connection!,
            withUnits,
            cancellationToken,
            command.Transaction);
        return await AttachHomeCustomizationEntitlementsAsync(
            command.Connection!,
            withDecks,
            cancellationToken,
            command.Transaction);
    }

    private async Task RepairHomeCustomizationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_home_background_entitlements (user_id, item_id)
            SELECT @user_id, item_id
            FROM unnest(@background_item_ids::integer[]) AS media (item_id)
            ON CONFLICT (user_id, item_id) DO NOTHING;
            INSERT INTO player_home_bgm_entitlements (user_id, item_id)
            SELECT @user_id, item_id
            FROM unnest(@bgm_item_ids::integer[]) AS media (item_id)
            ON CONFLICT (user_id, item_id) DO NOTHING;
            UPDATE players AS player
            SET home_background_id = CASE
                    WHEN player.home_background_id = ANY(@background_item_ids)
                     AND EXISTS (
                         SELECT 1
                         FROM player_home_background_entitlements AS entitlement
                         WHERE entitlement.user_id = player.user_id
                           AND entitlement.item_id = player.home_background_id)
                    THEN player.home_background_id
                    ELSE @default_background_item_id
                END,
                home_bgm_id = CASE
                    WHEN player.home_bgm_id = ANY(@optional_bgm_item_ids)
                    THEN player.home_bgm_id
                    WHEN player.home_bgm_id = ANY(@bgm_item_ids)
                     AND EXISTS (
                         SELECT 1
                         FROM player_home_bgm_entitlements AS entitlement
                         WHERE entitlement.user_id = player.user_id
                           AND entitlement.item_id = player.home_bgm_id)
                    THEN player.home_bgm_id
                    ELSE @default_bgm_item_id
                END
            WHERE player.user_id = @user_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue(
            "background_item_ids",
            initialHomeBackgroundEntitlementItemIds);
        command.Parameters.AddWithValue("bgm_item_ids", initialHomeBgmEntitlementItemIds);
        command.Parameters.AddWithValue(
            "default_background_item_id",
            CompatibilityPlayerDefaults.HomeBackgroundId);
        command.Parameters.AddWithValue(
            "default_bgm_item_id",
            CompatibilityPlayerDefaults.HomeBgmId);
        command.Parameters.AddWithValue(
            "optional_bgm_item_ids",
            MusicPackCatalog.ItemIds);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<PlayerRecord> AttachUnitsAsync(
        NpgsqlConnection connection,
        PlayerRecord player,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        const string sql =
            """
            SELECT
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
            FROM player_units
            WHERE user_id = @user_id
            ORDER BY unit_id;
            """;
        var units = new List<PlayerUnitRecord>();
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("user_id", player.UserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                units.Add(
                    new PlayerUnitRecord(
                        reader.GetInt32(reader.GetOrdinal("unit_id")),
                        reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("got_at")),
                        reader.GetInt32(reader.GetOrdinal("level")),
                        reader.GetInt32(reader.GetOrdinal("exp")),
                        reader.GetInt32(reader.GetOrdinal("promotion_level")),
                        reader.GetInt32(reader.GetOrdinal("unit_rank")),
                        reader.GetInt32(reader.GetOrdinal("skill_max_step")),
                        reader.GetBoolean(reader.GetOrdinal("is_view_promotion")),
                        reader.GetInt32(reader.GetOrdinal("synonym_max_hp")),
                        reader.GetInt32(reader.GetOrdinal("synonym_attack"))));
            }
        }

        // The per-slot synonym detail rides along on the unit records so that every existing
        // user_units projection keeps emitting it without having to reach for a second store.
        // Reading it here (after the unit reader is closed — one open reader per connection)
        // costs one extra statement on a table that is empty for players who never touched a
        // synonym slot.
        var slotsByUnit = await PostgresUnitSynonymSlotStore.ReadInTransactionAsync(
            connection,
            transaction,
            player.UserId,
            cancellationToken);
        if (slotsByUnit.Count > 0)
        {
            for (var index = 0; index < units.Count; index++)
            {
                if (slotsByUnit.TryGetValue(units[index].UnitId, out var slots))
                {
                    units[index] = units[index] with { SynonymSlots = slots };
                }
            }
        }

        return player with { Units = units };
    }

    private static async Task<PlayerRecord> AttachDecksAsync(
        NpgsqlConnection connection,
        PlayerRecord player,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        const string sql =
            """
            SELECT
                deck.deck_id,
                position.pos,
                position.unit_id,
                deck.auto_settings_json
            FROM player_decks AS deck
            LEFT JOIN player_deck_positions AS position
              ON position.user_id = deck.user_id
             AND position.deck_id = deck.deck_id
            WHERE deck.user_id = @user_id
            ORDER BY deck.deck_id, position.pos;
            """;
        var decks = new List<PlayerDeckRecord>();
        var positionsByDeck = new Dictionary<int, List<PlayerDeckPositionRecord>>();
        var autoSettingsByDeck = new Dictionary<int, PlayerDeckAutoSettings>();
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("user_id", player.UserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var deckId = reader.GetInt32(reader.GetOrdinal("deck_id"));
                if (!positionsByDeck.TryGetValue(deckId, out var positions))
                {
                    positions = [];
                    positionsByDeck[deckId] = positions;
                }

                var autoSettingsOrdinal = reader.GetOrdinal("auto_settings_json");
                if (!autoSettingsByDeck.ContainsKey(deckId) &&
                    !reader.IsDBNull(autoSettingsOrdinal) &&
                    JsonSerializer.Deserialize<PlayerDeckAutoSettings>(
                        reader.GetString(autoSettingsOrdinal)) is { } autoSettings)
                {
                    autoSettingsByDeck[deckId] = autoSettings;
                }

                var positionOrdinal = reader.GetOrdinal("pos");
                if (!reader.IsDBNull(positionOrdinal))
                {
                    positions.Add(
                        new PlayerDeckPositionRecord(
                            reader.GetInt32(positionOrdinal),
                            reader.GetInt32(reader.GetOrdinal("unit_id"))));
                }
            }
        }

        const string equipmentSql =
            """
            SELECT deck_equipment.deck_id,
                   deck_equipment.pos,
                   deck_equipment.slot,
                   deck_equipment.equipment_auth_id
            FROM player_deck_position_equipments AS deck_equipment
            INNER JOIN player_equipments AS equipment
             ON equipment.user_id = deck_equipment.user_id
             AND equipment.auth_id = deck_equipment.equipment_auth_id
             AND equipment.sold_at IS NULL
             AND equipment.consumed_at IS NULL
             AND equipment.warehouse_id IS NULL
            WHERE deck_equipment.user_id = @user_id
            ORDER BY deck_equipment.deck_id, deck_equipment.pos, deck_equipment.slot;
            """;
        var equipmentsByPosition =
            new Dictionary<(int DeckId, int Pos), List<PlayerDeckEquipmentRecord>>();
        await using (var equipmentCommand = new NpgsqlCommand(
                         equipmentSql,
                         connection,
                         transaction))
        {
            equipmentCommand.Parameters.AddWithValue("user_id", player.UserId);
            await using var equipmentReader =
                await equipmentCommand.ExecuteReaderAsync(cancellationToken);
            while (await equipmentReader.ReadAsync(cancellationToken))
            {
                var key = (equipmentReader.GetInt32(0), equipmentReader.GetInt32(1));
                if (!equipmentsByPosition.TryGetValue(key, out var equipments))
                {
                    equipments = [];
                    equipmentsByPosition[key] = equipments;
                }

                equipments.Add(
                    new PlayerDeckEquipmentRecord(
                        equipmentReader.GetInt32(2),
                        equipmentReader.GetInt32(3)));
            }
        }

        foreach (var (deckId, positions) in positionsByDeck.OrderBy(entry => entry.Key))
        {
            decks.Add(
                new PlayerDeckRecord(
                    deckId,
                    positions
                        .Select(
                            position => position with
                            {
                                Equipments = equipmentsByPosition.TryGetValue(
                                    (deckId, position.Pos),
                                    out var equipments)
                                        ? equipments.ToArray()
                                        : []
                            })
                        .ToArray())
                {
                    AutoSettings = autoSettingsByDeck.GetValueOrDefault(deckId)
                });
        }

        return player with
        {
            Decks = decks,
            ExpeditionDecks = await PostgresExpeditionDeckStore.ReadAsync(connection, player.UserId, cancellationToken, transaction)
        };
    }

    private static async Task<bool> LockActiveEquipmentsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<int> authIds,
        CancellationToken cancellationToken)
    {
        if (authIds.Count == 0)
        {
            return true;
        }

        const string sql =
            """
            SELECT auth_id
            FROM player_equipments
            WHERE user_id = @user_id
              AND auth_id = ANY(@auth_ids)
              AND sold_at IS NULL
              AND consumed_at IS NULL
              AND warehouse_id IS NULL
            ORDER BY auth_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("auth_ids", authIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            found++;
        }

        return found == authIds.Count;
    }

    private static async Task<bool> AnyDeckEquipmentInWarehouseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<int> authIds,
        CancellationToken cancellationToken)
    {
        if (authIds.Count == 0)
        {
            return false;
        }

        const string sql =
            """
            SELECT EXISTS (
                SELECT 1
                FROM player_equipments
                WHERE user_id = @user_id
                  AND auth_id = ANY(@auth_ids)
                  AND sold_at IS NULL
                  AND consumed_at IS NULL
                  AND warehouse_id = 1);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("auth_ids", authIds.ToArray());
        return (bool)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("Warehouse equipment query returned no value."));
    }

    private async Task<PlayerRecord> AttachHomeCustomizationEntitlementsAsync(
        NpgsqlConnection connection,
        PlayerRecord player,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        const string sql =
            """
            SELECT 0 AS entitlement_type, item_id
            FROM player_home_background_entitlements
            WHERE user_id = @user_id
            UNION ALL
            SELECT 1 AS entitlement_type, item_id
            FROM player_home_bgm_entitlements
            WHERE user_id = @user_id
            UNION ALL
            SELECT 2 AS entitlement_type, asset_id::integer AS item_id
            FROM player_asset_balances
            WHERE user_id = @user_id
              AND assortment_type = 2201
              AND asset_id = ANY(@profile_character_item_ids::integer[])
              AND amount > 0
            ORDER BY entitlement_type, item_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", player.UserId);
        command.Parameters.AddWithValue("profile_character_item_ids", ProfileCharacterItemCatalog.ItemIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var backgroundItemIds = new List<int>();
        var bgmItemIds = new List<int>();
        var profileCharacterItemIds = new List<int>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var itemId = reader.GetInt32(reader.GetOrdinal("item_id"));
            var entitlementType = reader.GetInt32(reader.GetOrdinal("entitlement_type"));
            if (entitlementType == 2 &&
                ProfileCharacterItemCatalog.TryGetCharacterVariationId(itemId, out _))
            {
                profileCharacterItemIds.Add(itemId);
            }
            else if (HomeCustomizationOptions.TryClassifyVerifiedItemId(
                    itemId,
                    out var itemType) &&
                entitlementType == 0 &&
                itemType == HomeCustomizationItemType.Background)
            {
                backgroundItemIds.Add(itemId);
            }
            else if (HomeCustomizationOptions.TryClassifyVerifiedItemId(
                         itemId,
                         out itemType) &&
                     entitlementType == 1 &&
                     itemType == HomeCustomizationItemType.Bgm)
            {
                bgmItemIds.Add(itemId);
            }
        }

        return player with
        {
            HomeBackgroundEntitlementItemIds = backgroundItemIds,
            HomeBgmEntitlementItemIds = bgmItemIds,
            ProfileCharacterItemEntitlementItemIds = profileCharacterItemIds,
            HomeBackgroundId = HomeCustomizationOptions.ResolveClientBackgroundSelectionItemId(
                player.HomeBackgroundId,
                backgroundItemIds),
            HomeBgmId = HomeCustomizationOptions.ResolveClientBgmSelectionItemId(
                player.HomeBgmId,
                bgmItemIds),
            AllowLegacyHomeBgmSelectionReadThrough = false
        };
    }

    private static IReadOnlyList<PlayerDeckRecord> NormalizeDecks(
        IReadOnlyList<PlayerDeckRecord> decks)
    {
        var normalized = decks
            .OrderBy(deck => deck.DeckId)
            .Select(
                deck => new PlayerDeckRecord(
                    deck.DeckId,
                    deck.Positions
                        .Where(position => position.UnitId > 0)
                        .OrderBy(position => position.Pos)
                        .Select(
                            position => position with
                            {
                                Equipments = position.Equipments
                                    .Where(equipment => equipment.AuthId > 0)
                                    .OrderBy(equipment => equipment.Slot)
                                    .ToArray()
                            })
                        .ToArray())
                {
                    AutoSettings = deck.AutoSettings
                })
            .ToList();

        return normalized;
    }

    private static PlayerRecord Map(NpgsqlDataReader reader)
    {
        var lastLoginOrdinal = reader.GetOrdinal("last_login_at");
        var profileSettingOrdinal = reader.GetOrdinal("profile_setting");
        PlayerProfileSettingRecord? profileSetting = null;
        if (!reader.IsDBNull(profileSettingOrdinal))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<PlayerProfileSettingRecord>(
                    reader.GetString(profileSettingOrdinal));
                if (parsed?.HasValidShape == true)
                {
                    profileSetting = parsed.Snapshot();
                }
            }
            catch (JsonException)
            {
                // Corrupt or legacy profile data must not make preload/profile
                // fail. The client already supports the null-profile shape.
                profileSetting = null;
            }
        }
        return new PlayerRecord(
            reader.GetInt64(reader.GetOrdinal("user_id")),
            reader.GetString(reader.GetOrdinal("device_uuid")),
            reader.GetString(reader.GetOrdinal("alias_id")),
            reader.GetString(reader.GetOrdinal("user_name")),
            reader.GetString(reader.GetOrdinal("crypto_key")),
            reader.GetString(reader.GetOrdinal("access_token")),
            reader.GetString(reader.GetOrdinal("session_id")),
            reader.GetBoolean(reader.GetOrdinal("is_created")),
            reader.GetInt32(reader.GetOrdinal("total_login_count")),
            reader.IsDBNull(lastLoginOrdinal)
                ? null
                : reader.GetFieldValue<DateTimeOffset>(lastLoginOrdinal),
            reader.GetInt32(reader.GetOrdinal("introduction_checkpoint")),
            reader.GetBoolean(reader.GetOrdinal("tutorial_gacha_played")),
            reader.GetFieldValue<int[]>(reader.GetOrdinal("checked_function_ids")))
        {
            UserRank = reader.GetInt32(reader.GetOrdinal("user_rank")),
            UserExp = reader.GetInt32(reader.GetOrdinal("user_exp")),
            TutorialCompletionRewardEligible = reader.GetBoolean(
                reader.GetOrdinal("tutorial_completion_reward_eligible")),
            TutorialCompletionRewardRevision = reader.IsDBNull(
                reader.GetOrdinal("tutorial_completion_reward_revision"))
                ? null
                : reader.GetString(reader.GetOrdinal("tutorial_completion_reward_revision")),
            TutorialCompletionRewardGrantedAtUtc = reader.IsDBNull(
                reader.GetOrdinal("tutorial_completion_reward_granted_at"))
                ? null
                : reader.GetFieldValue<DateTimeOffset>(
                    reader.GetOrdinal("tutorial_completion_reward_granted_at")),
            UserComment = reader.GetString(reader.GetOrdinal("user_comment")),
            ProfileSetting = profileSetting,
            FavoriteUnitId = reader.GetInt32(reader.GetOrdinal("favorite_unit_id")),
            IsFavoriteUnitPromotion = reader.GetBoolean(
                reader.GetOrdinal("is_favorite_unit_promotion")),
            HomeBackgroundId = reader.GetInt32(reader.GetOrdinal("home_background_id")),
            HomeBgmId = reader.GetInt32(reader.GetOrdinal("home_bgm_id"))
        };
    }

    internal static async Task<PlayerRecord> ReadSnapshotInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long userId,
        CancellationToken cancellationToken)
    {
        PlayerRecord player;
        await using (var command = new NpgsqlCommand(
            "SELECT * FROM players WHERE user_id=@user;", connection, transaction))
        {
            command.Parameters.AddWithValue("user", userId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The gameplay player does not exist.");
            player = Map(reader);
        }
        player = await AttachUnitsAsync(connection, player, cancellationToken, transaction);
        return await AttachDecksAsync(connection, player, cancellationToken, transaction);
    }
}
