using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalGachaAlphaStoreTests
{
    private const int CurrentPoolPrimaryUnitId = 801;
    private const int CurrentPoolAlternateUnitId = 1001;

    [Fact]
    public async Task PresentationSelectionUsesSettledFirstAcquisitionAndReplaysFrozenQueue()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 3300);
        // Test-only UP mapping exercises settlement eligibility without changing
        // the published normal pool, which has no UP characters.
        var catalog = GachaPresentationCatalog.Parse(new JsonObject
        {
            ["version"] = 1,
            ["revision"] = "settlement-pv-test-v1",
            ["fallback_selection"] = "random_without_replacement",
            ["pools"] = new JsonArray(new JsonObject
            {
                ["pool_id"] = NormalGachaAlphaPolicy.PoolId,
                ["pool_revision"] = NormalGachaAlphaPolicy.PoolRevision,
                ["pickup_character_variation_ids"] = new JsonArray(CurrentPoolPrimaryUnitId),
                ["character_pvs"] = new JsonObject(),
                ["generic_movie_keys"] = new JsonArray("gacha_movie_001", "gacha_movie_002")
            })
        }.ToJsonString());
        var selector = new GachaPresentationSelector(catalog);
        var selectedCount = 0;
        string FreezePresentation(NormalGachaAlphaSettlement settlement)
        {
            selectedCount++;
            var body = new JsonObject();
            GachaFlowService.AddNormalGachaPresentation(body, settlement, selector, enableCustomPresentation: true);
            return body.ToJsonString();
        }
        var now = new DateTimeOffset(2026, 9, 6, 0, 0, 0, TimeSpan.Zero);
        var command = Command(player.UserId, "presentation-first-order",
            Enumerable.Repeat(CurrentPoolPrimaryUnitId, 10).ToArray(), now, FreezePresentation);
        var first = await scope.Store.SettleAsync(command, CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, first.Status);
        var presentation = JsonNode.Parse(first.ResponseJson!)!["lf_gacha_presentation"]!;
        var clip = Assert.Single(presentation["clips"]!.AsArray())!;
        Assert.Equal(0, clip["draw_index"]!.GetValue<int>());
        Assert.Equal(CurrentPoolPrimaryUnitId, clip["character_variation_id"]!.GetValue<int>());
        Assert.Equal(1, selectedCount);

        var rebuilt = new PostgresNormalGachaAlphaStore(
            scope.Configuration, scope.Catalog, scope.PoolRevisions, scope.AssetSettlements);
        await rebuilt.InitializeAsync(CancellationToken.None);
        var replay = await rebuilt.SettleAsync(command with
        {
            RequestedAtUtc = now.AddSeconds(1),
            ResponseFactory = _ => throw new InvalidOperationException("A retry must not select videos again.")
        }, CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, replay.Status);
        Assert.Equal(first.ResponseJson, replay.ResponseJson);
        Assert.Equal(1, selectedCount);

        var duplicate = await rebuilt.SettleAsync(Command(
            player.UserId, "presentation-duplicate-order", [CurrentPoolPrimaryUnitId],
            now.AddMinutes(1), FreezePresentation), CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, duplicate.Status);
        Assert.Empty(JsonNode.Parse(duplicate.ResponseJson!)!["lf_gacha_presentation"]!["clips"]!.AsArray());
        Assert.Equal(0, duplicate.Settlement!.AfterAssets.FreeCoin);
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_orders WHERE user_id = @user_id;", player.UserId));
    }

    [Fact]
    public async Task NativePresentationSwitchPreservesOldCustomOrdersAndNewNativeReplays()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 900);
        var selector = new GachaPresentationSelector(GachaPresentationCatalog.Parse(
            """
            {"version":1,"revision":"switch-test","fallback_selection":"random_without_replacement",
             "pools":[{"pool_id":10001,"pool_revision":"lostflag-normal-gacha-master-57201/v1",
             "pickup_character_variation_ids":[801],"character_pvs":{},
             "generic_movie_keys":["gacha_movie_001","gacha_movie_002"]}]}
            """));
        var custom = true;
        var frozen = 0;
        string Freeze(NormalGachaAlphaSettlement settlement)
        {
            frozen++;
            var body = new JsonObject { ["balance"] = settlement.AfterAssets.FreeCoin };
            GachaFlowService.AddNormalGachaPresentation(body, settlement, selector,
                enableCustomPresentation: custom);
            return body.ToJsonString();
        }
        var now = DateTimeOffset.UnixEpoch.AddYears(56);
        var oldCommand = Command(player.UserId, "old-custom", [CurrentPoolPrimaryUnitId], now, Freeze);
        var old = await scope.Store.SettleAsync(oldCommand, CancellationToken.None);
        Assert.NotNull(JsonNode.Parse(old.ResponseJson!)!["lf_gacha_presentation"]);
        custom = false;
        var rebuilt = new PostgresNormalGachaAlphaStore(
            scope.Configuration, scope.Catalog, scope.PoolRevisions, scope.AssetSettlements);
        await rebuilt.InitializeAsync(CancellationToken.None);
        var oldReplay = await rebuilt.SettleAsync(oldCommand, CancellationToken.None);
        Assert.Equal(old.ResponseJson, oldReplay.ResponseJson);
        Assert.Equal(1, frozen);
        var nativeCommand = Command(player.UserId, "new-native", [CurrentPoolPrimaryUnitId], now.AddMinutes(1), Freeze);
        var native = await rebuilt.SettleAsync(nativeCommand, CancellationToken.None);
        Assert.False(JsonNode.Parse(native.ResponseJson!)!.AsObject().ContainsKey("lf_gacha_presentation"));
        Assert.Equal(300, native.Settlement!.AfterAssets.FreeCoin);
        custom = true;
        var nativeReplay = await rebuilt.SettleAsync(nativeCommand, CancellationToken.None);
        Assert.Equal(native.ResponseJson, nativeReplay.ResponseJson);
        Assert.Equal(2, frozen);
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_orders WHERE user_id = @user_id;", player.UserId));
    }

    [Fact]
    public async Task PostgresSettlementPersistsTenDrawDuplicatesAndReplaysAfterRestart()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 3000);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 0, 0, TimeSpan.Zero);
        var command = Command(
            player.UserId,
            "normal-alpha-fingerprint-replay",
            Enumerable.Repeat(CurrentPoolPrimaryUnitId, 10).ToArray(),
            requestedAt,
            _ => "{\"result\":\"stored\"}");

        var completed = await scope.Store.SettleAsync(command, CancellationToken.None);
        var unit = GetCatalogUnit(scope.Catalog, CurrentPoolPrimaryUnitId);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, completed.Status);
        Assert.NotNull(completed.Settlement);
        Assert.Equal(0, completed.Settlement!.AfterAssets.FreeCoin);
        var first = completed.Settlement.PrizeAcquisitions[0];
        Assert.Equal(NormalGachaAlphaAcquisitionKind.Unit, first.Kind);
        Assert.Equal(2102, first.AwardAnyType);
        Assert.Equal(unit.CharacterVariationId, first.AwardAnyId);
        var duplicates = completed.Settlement.PrizeAcquisitions.Skip(1).ToArray();
        Assert.Equal(9, duplicates.Length);
        Assert.All(duplicates, acquisition =>
        {
            Assert.Equal(NormalGachaAlphaAcquisitionKind.DuplicateSegment, acquisition.Kind);
            Assert.Equal(2201, acquisition.AwardAnyType);
            Assert.Equal(UnitRankUpCatalog.CommonMaterialItemId, acquisition.AwardAnyId);
            Assert.Equal(40, acquisition.AwardAmount);
            Assert.Equal(
                NormalGachaAlphaPolicy.DuplicateSegmentConversionPolicy,
                acquisition.DuplicateConversionPolicy);
        });
        Assert.Equal(360, completed.Settlement.AfterAssets.Items.Single(
            item => item.ItemId == UnitRankUpCatalog.CommonMaterialItemId).Amount);
        Assert.Equal(10, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(10, await scope.CountAsync(
            """
            SELECT COUNT(*)
            FROM normal_gacha_alpha_prize_ledger AS ledger
            INNER JOIN normal_gacha_alpha_orders AS orders
                ON orders.order_id = ledger.order_id
               AND orders.pool_revision = ledger.pool_revision
            WHERE ledger.user_id = @user_id
              AND ledger.pool_revision = @pool_revision;
            """,
            player.UserId,
            NormalGachaAlphaPolicy.PoolRevision));
        Assert.Equal(2, await scope.CountAsync(
            $"""
            SELECT COUNT(*)
            FROM player_unit_skills
            WHERE user_id = @user_id
              AND unit_id = {CurrentPoolPrimaryUnitId}
              AND skill_level = 1
              AND ((skill_slot = 1 AND skill_id = {unit.SkillIds[0]}) OR
                   (skill_slot = 2 AND skill_id = {unit.SkillIds[1]}));
            """,
            player.UserId));

        var reloaded = new PostgresNormalGachaAlphaStore(
            scope.Configuration,
            scope.Catalog,
            scope.PoolRevisions,
            scope.AssetSettlements);
        await reloaded.InitializeAsync(CancellationToken.None);
        var replay = await reloaded.SettleAsync(
            command with
            {
                RequestedAtUtc = requestedAt.AddSeconds(1),
                ResponseFactory = _ => throw new InvalidOperationException("Replay must use the stored snapshot.")
            },
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, replay.Status);
        Assert.Equal("{\"result\":\"stored\"}", replay.ResponseJson);
        Assert.NotNull(replay.Settlement);
        Assert.Equal(10, replay.Settlement!.PrizeAcquisitions.Count);
        Assert.Equal(10, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id = @user_id;",
            player.UserId));
    }

    [Fact]
    public async Task NewUnitAndSkillsProjectAfterPlayerStoreReconstructionAndRelogin()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 300);
        var requestedAt = new DateTimeOffset(2026, 8, 30, 1, 30, 0, TimeSpan.Zero);
        var unit = GetCatalogUnit(scope.Catalog, CurrentPoolPrimaryUnitId);

        var completed = await scope.Store.SettleAsync(
            Command(
                player.UserId,
                "normal-alpha-unit-projection-reload",
                [CurrentPoolPrimaryUnitId],
                requestedAt,
                _ => "{}"),
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, completed.Status);

        var reloadedPlayers = new PostgresPlayerStore(scope.Configuration);
        await reloadedPlayers.InitializeAsync(CancellationToken.None);
        var reloadedSkills = new PostgresBattleSettlementStore(scope.Configuration);
        await reloadedSkills.InitializeAsync(CancellationToken.None);

        var reloaded = await reloadedPlayers.GetByUserIdAsync(
            player.UserId,
            CancellationToken.None);
        Assert.NotNull(reloaded);
        var projected = PlayerProtocolProjection.BuildUserUnits(
            reloaded!,
            includeStarterCompatibilitySkills: false,
            await reloadedSkills.GetUnitSkillsAsync(player.UserId, CancellationToken.None));
        AssertProjectedUnit(projected, unit);

        var relogged = await reloadedPlayers.LoginAsync(
            player.UserId,
            CancellationToken.None);
        var reloggedProjected = PlayerProtocolProjection.BuildUserUnits(
            relogged,
            includeStarterCompatibilitySkills: false,
            await reloadedSkills.GetUnitSkillsAsync(player.UserId, CancellationToken.None));
        AssertProjectedUnit(reloggedProjected, unit);
    }

    [Fact]
    public async Task HistoricalPoolRevisionIsFrozenOnOrderSettlementAndPrizeLedger()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 300);
        var revision = scope.PoolRevisions.List()[0];
        var prize = revision.Prizes.First(value =>
            value.Tier == NormalGachaPrizeTier.EquipmentOneStar);
        var requestedAt = new DateTimeOffset(2026, 8, 28, 0, 0, 0, TimeSpan.Zero);

        var completed = await scope.Store.SettleAsync(
            new NormalGachaAlphaSettleCommand(
                player.UserId,
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [EquipmentPrize(prize.GachaPrizeId, checked((int)prize.AnyId), rarity: 1)],
                "normal-gacha-historical-revision",
                requestedAt,
                settlement => JsonSerializer.Serialize(new
                {
                    pool_revision = settlement.PoolRevision
                }),
                PoolRevision: revision.Id),
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, completed.Status);
        Assert.NotNull(completed.Settlement);
        Assert.Equal(revision.Id, completed.Settlement!.PoolRevision);
        Assert.Equal(1, await scope.CountAsync(
            $"""
            SELECT COUNT(*)
            FROM normal_gacha_alpha_prize_ledger AS ledger
            INNER JOIN normal_gacha_alpha_orders AS orders
                ON orders.order_id = ledger.order_id
               AND orders.pool_revision = ledger.pool_revision
            WHERE ledger.user_id = @user_id
              AND ledger.pool_revision = @pool_revision;
            """,
            player.UserId,
            revision.Id));

        var mismatchedRevision = scope.PoolRevisions.List()[1];
        var mismatchedCatalogPrize = mismatchedRevision.Prizes.First(value =>
            value.AnyType == AlphaPlayableUnitCatalog.HistoricalGachaPrizeAnyType);
        var mismatchedUnit = scope.Catalog.Units.Single(value =>
            value.CharacterVariationId == mismatchedCatalogPrize.AnyId);
        var rejected = await Assert.ThrowsAsync<PostgresException>(() =>
            scope.InsertMismatchedPrizeLedgerRevisionAsync(
                player.UserId,
                mismatchedRevision.Id,
                UnitPrize(mismatchedRevision, mismatchedUnit.UnitId),
                requestedAt.AddSeconds(1)));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, rejected.SqlState);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id = @user_id;",
            player.UserId));
    }

    [Fact]
    public async Task HistoricalPoolRejectsFuturePrizeWithoutWritingAssetsOrOrders()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 300);
        var revision = scope.PoolRevisions.List()[0];
        var revisionPrizeIds = revision.Prizes
            .Select(prize => prize.GachaPrizeId)
            .ToHashSet();
        var futurePrize = scope.PoolRevisions
            .Require(NormalGachaPoolRevisionCatalog.LegacyRevision)
            .Prizes
            .First(prize =>
                prize.Tier == NormalGachaPrizeTier.EquipmentThreeStar &&
                !revisionPrizeIds.Contains(prize.GachaPrizeId));
        var command = new NormalGachaAlphaSettleCommand(
            player.UserId,
            NormalGachaAlphaPolicy.SingleDrawButtonId,
            [EquipmentPrize(
                futurePrize.GachaPrizeId,
                checked((int)futurePrize.AnyId),
                rarity: 3)],
            "normal-gacha-future-prize-rejected",
            new DateTimeOffset(2026, 8, 28, 0, 5, 0, TimeSpan.Zero),
            _ => throw new InvalidOperationException("A future prize must not settle."),
            PoolRevision: revision.Id);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            scope.Store.SettleAsync(command, CancellationToken.None));

        Assert.Equal(300, (await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_orders WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id = @user_id;",
            player.UserId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EquipmentPrizeCreatesOneStableInstanceAndOperationReplayDoesNotDuplicateIt(bool fullBackpack)
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 300);
        if (fullBackpack)
        {
            await using var c=new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag"));
            await c.OpenAsync();
            await using var seed=new NpgsqlCommand("""
                INSERT INTO player_equipments(user_id,equipment_id,status,level,exp,extended_count,got_at,updated_at)
                SELECT @u,11001,0,1,0,0,'2026-01-01Z'::timestamptz,'2026-01-01Z'::timestamptz
                FROM generate_series(1,3000);
                """,c);
            seed.Parameters.AddWithValue("u",player.UserId);await seed.ExecuteNonQueryAsync();
        }
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 15, 0, TimeSpan.Zero);
        var command = new NormalGachaAlphaSettleCommand(
            player.UserId,
            NormalGachaAlphaPolicy.SingleDrawButtonId,
            [EquipmentPrize(10_001_037, 11_001, rarity: 1)],
            "normal-master-equipment-replay",
            requestedAt,
            _ => "{\"result\":\"stored\"}",
            "normal-gacha-equipment-001");

        var completed = await scope.Store.SettleAsync(command, CancellationToken.None);
        var replay = await scope.Store.SettleAsync(
            command with { RequestedAtUtc = requestedAt.AddDays(1) },
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, completed.Status);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, replay.Status);
        var acquisition = Assert.Single(completed.Settlement!.PrizeAcquisitions);
        Assert.Equal(NormalGachaAlphaAcquisitionKind.Equipment, acquisition.Kind);
        Assert.Equal(11_001, acquisition.EquipmentId);
        Assert.True(acquisition.EquipmentAuthId > 0);
        Assert.Equal(fullBackpack,acquisition.PostedToPresentbox);
        Assert.Equal(completed.ResponseJson,replay.ResponseJson);
        var frozen=await scope.Store.ReplayAsync(new(player.UserId,command.ButtonId,command.OperationId,requestedAt.AddDays(1)),CancellationToken.None);
        Assert.Equal(fullBackpack,Assert.Single(frozen!.Settlement!.PrizeAcquisitions).PostedToPresentbox);
        Assert.Equal(fullBackpack ? 1 : 0,await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipment_presents WHERE user_id=@user_id AND released_at IS NULL",player.UserId));
        if (fullBackpack)
        {
            Assert.Equal(3000,(await scope.EquipmentReader.GetEquipmentsAsync(player.UserId,default)).Count);
            Assert.Equal(1,await scope.CountAsync("SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id=@user_id",player.UserId));
            return;
        }
        var equipment = Assert.Single(await scope.EquipmentReader.GetEquipmentsAsync(
            player.UserId,
            CancellationToken.None));
        Assert.Equal(acquisition.EquipmentAuthId, equipment.AuthId);
        Assert.Equal(11_001, equipment.EquipmentId);
        Assert.Equal(1, equipment.Level);
        Assert.Equal(0, equipment.Exp);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id = @user_id;",
            player.UserId));
    }

    [Fact]
    public async Task EquipmentLockPersistsAndOperationReplayDoesNotRewriteTheInstance()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 300);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 16, 0, TimeSpan.Zero);
        var draw = await scope.Store.SettleAsync(
            new NormalGachaAlphaSettleCommand(
                player.UserId,
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [EquipmentPrize(10_001_037, 11_001, rarity: 1)],
                "normal-master-equipment-lock",
                requestedAt,
                _ => "{\"result\":\"stored\"}",
                "normal-gacha-equipment-lock-001"),
            CancellationToken.None);
        var authId = Assert.Single(draw.Settlement!.PrizeAcquisitions).EquipmentAuthId!.Value;
        var command = EquipmentLockCommand(
            player,
            authId,
            isLocked: true,
            requestedAt.AddSeconds(1),
            "equipment-lock-postgres-001");

        var completed = await scope.EquipmentReader.SetLockAsync(command, CancellationToken.None);
        var reloaded = new PostgresPlayerEquipmentStore(
            scope.Configuration,
            scope.AssetSettlements);
        await reloaded.InitializeAsync(CancellationToken.None);
        var replay = await reloaded.SetLockAsync(
            command with
            {
                RequestedAtUtc = requestedAt.AddDays(1),
                ResponseFactory = _ => throw new InvalidOperationException(
                    "A replay must use the stored equipment response.")
            },
            CancellationToken.None);
        var conflict = await reloaded.SetLockAsync(
            command with
            {
                IsLocked = false,
                RequestFingerprint = "equipment-lock-local-v1:changed",
                RequestedAtUtc = requestedAt.AddDays(1)
            },
            CancellationToken.None);

        Assert.Equal(PlayerEquipmentLockStatus.Completed, completed.Status);
        Assert.Equal(PlayerEquipmentLockStatus.Replayed, replay.Status);
        Assert.Equal(completed.ResponseJson, replay.ResponseJson);
        Assert.Equal(PlayerEquipmentLockStatus.Conflict, conflict.Status);
        Assert.Equal(
            PlayerEquipmentLockPolicy.LockedStatus,
            Assert.Single(await reloaded.GetEquipmentsAsync(
                player.UserId,
                CancellationToken.None)).Status);

        var unlocked = await reloaded.SetLockAsync(
            EquipmentLockCommand(
                player,
                authId,
                isLocked: false,
                requestedAt.AddDays(2),
                "equipment-unlock-postgres-001"),
            CancellationToken.None);
        Assert.Equal(PlayerEquipmentLockStatus.Completed, unlocked.Status);
        Assert.Equal(PlayerEquipmentLockPolicy.UnlockedStatus, unlocked.Equipment!.Status);
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/lock';",
            player.UserId));
    }

    [Fact]
    public async Task EquipmentLockRejectsRotatedSessionAndAnotherPlayersEquipment()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var owner = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(owner.UserId, 300);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 17, 0, TimeSpan.Zero);
        var draw = await scope.Store.SettleAsync(
            new NormalGachaAlphaSettleCommand(
                owner.UserId,
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [EquipmentPrize(10_001_037, 11_001, rarity: 1)],
                "normal-master-equipment-lock-authorization",
                requestedAt,
                _ => "{\"result\":\"stored\"}",
                "normal-gacha-equipment-lock-authorization"),
            CancellationToken.None);
        var authId = Assert.Single(draw.Settlement!.PrizeAcquisitions).EquipmentAuthId!.Value;
        var rotated = await scope.Players.LoginAsync(owner.UserId, CancellationToken.None);
        var operationId = "equipment-lock-rotated-session";

        var unauthorized = await scope.EquipmentReader.SetLockAsync(
            EquipmentLockCommand(owner, authId, true, requestedAt.AddSeconds(1), operationId),
            CancellationToken.None);
        var currentSession = await scope.EquipmentReader.SetLockAsync(
            EquipmentLockCommand(rotated, authId, true, requestedAt.AddSeconds(2), operationId),
            CancellationToken.None);

        var anotherPlayer = await scope.CreatePlayerAsync();
        var notOwnedCommand = EquipmentLockCommand(
            anotherPlayer,
            authId,
            true,
            requestedAt.AddSeconds(3),
            "equipment-lock-another-player");
        var notOwned = await scope.EquipmentReader.SetLockAsync(
            notOwnedCommand,
            CancellationToken.None);
        var notOwnedReplay = await scope.EquipmentReader.SetLockAsync(
            notOwnedCommand with { RequestedAtUtc = requestedAt.AddDays(1) },
            CancellationToken.None);

        Assert.Equal(PlayerEquipmentLockStatus.Unauthorized, unauthorized.Status);
        Assert.Equal(PlayerEquipmentLockStatus.Completed, currentSession.Status);
        Assert.Equal(PlayerEquipmentLockStatus.NotOwned, notOwned.Status);
        Assert.Equal(PlayerEquipmentLockStatus.NotOwned, notOwnedReplay.Status);
        Assert.Equal(
            PlayerEquipmentLockPolicy.BuildNotOwnedFailureResponse(),
            notOwned.ResponseJson);
        Assert.Equal(notOwned.ResponseJson, notOwnedReplay.ResponseJson);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/lock';",
            owner.UserId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/lock';",
            anotherPlayer.UserId));
    }

    [Fact]
    public async Task EquipmentSaleCreditsLedgerOnceAndReplaysAfterStoreRestart()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 300);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 18, 0, TimeSpan.Zero);
        var draw = await scope.Store.SettleAsync(
            new NormalGachaAlphaSettleCommand(
                player.UserId,
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [EquipmentPrize(10_001_037, 11_001, rarity: 1)],
                "normal-master-equipment-sale",
                requestedAt,
                _ => "{\"result\":\"drawn\"}",
                "normal-gacha-equipment-sale-001"),
            CancellationToken.None);
        var authId = Assert.Single(draw.Settlement!.PrizeAcquisitions).EquipmentAuthId!.Value;
        var command = EquipmentSaleCommand(
            player,
            [authId],
            requestedAt.AddSeconds(1),
            "equipment-sale-postgres-001");

        var completed = await scope.EquipmentReader.SellAsync(command, CancellationToken.None);
        var reloaded = new PostgresPlayerEquipmentStore(
            scope.Configuration,
            scope.AssetSettlements);
        await reloaded.InitializeAsync(CancellationToken.None);
        var replay = await reloaded.SellAsync(
            command with
            {
                RequestedAtUtc = requestedAt.AddDays(1),
                PriceResolver = _ => throw new InvalidOperationException(
                    "A replay must not resolve equipment prices."),
                ResponseFactory = _ => throw new InvalidOperationException(
                    "A replay must use the stored sale response.")
            },
            CancellationToken.None);
        var conflict = await reloaded.SellAsync(
            command with
            {
                RequestFingerprint = "equipment-sale-master-57701:changed",
                RequestedAtUtc = requestedAt.AddDays(1)
            },
            CancellationToken.None);

        Assert.Equal(PlayerEquipmentSaleStatus.Completed, completed.Status);
        Assert.Equal(PlayerEquipmentSaleStatus.Replayed, replay.Status);
        Assert.Equal(completed.ResponseJson, replay.ResponseJson);
        Assert.Equal(PlayerEquipmentSaleStatus.Conflict, conflict.Status);
        Assert.Equal(1000, completed.Settlement!.TotalOrdinaryCoin);
        Assert.Equal(0, completed.Settlement.BeforeAssets.OrdinaryCoin);
        Assert.Equal(1000, completed.Settlement.AfterAssets.OrdinaryCoin);
        Assert.Empty(await reloaded.GetEquipmentsAsync(player.UserId, CancellationToken.None));
        Assert.Equal(1000, (await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).OrdinaryCoin);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_sale_orders WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'equipment_sale_master_57701_local_v1';",
            player.UserId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_transactions WHERE user_id = @user_id AND source_kind = 'equipment_sale_master_57701_local_v1';",
            player.UserId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/sale';",
            player.UserId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id AND sold_at IS NOT NULL AND sold_ordinary_coin = 1000;",
            player.UserId));
    }

    [Fact]
    public async Task EquipmentSaleFailureReplayAndDeckSaveCannotReviveSoldEquipment()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 600);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 19, 0, TimeSpan.Zero);
        var firstDraw = await scope.Store.SettleAsync(
            new NormalGachaAlphaSettleCommand(
                player.UserId,
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [EquipmentPrize(10_001_037, 11_001, rarity: 1)],
                "normal-master-equipment-sale-locked",
                requestedAt,
                _ => "{}",
                "normal-gacha-equipment-sale-locked"),
            CancellationToken.None);
        var secondDraw = await scope.Store.SettleAsync(
            new NormalGachaAlphaSettleCommand(
                player.UserId,
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [EquipmentPrize(10_001_038, 11_002, rarity: 1)],
                "normal-master-equipment-sale-deck",
                requestedAt.AddSeconds(1),
                _ => "{}",
                "normal-gacha-equipment-sale-deck"),
            CancellationToken.None);
        var lockedAuthId = Assert.Single(
            firstDraw.Settlement!.PrizeAcquisitions).EquipmentAuthId!.Value;
        var soldAuthId = Assert.Single(
            secondDraw.Settlement!.PrizeAcquisitions).EquipmentAuthId!.Value;
        await scope.EquipmentReader.SetLockAsync(
            EquipmentLockCommand(
                player,
                lockedAuthId,
                true,
                requestedAt.AddSeconds(2),
                "equipment-sale-lock-protection"),
            CancellationToken.None);
        var lockedCommand = EquipmentSaleCommand(
            player,
            [lockedAuthId],
            requestedAt.AddSeconds(3),
            "equipment-sale-locked-failure");

        var locked = await scope.EquipmentReader.SellAsync(
            lockedCommand,
            CancellationToken.None);
        await scope.EquipmentReader.SetLockAsync(
            EquipmentLockCommand(
                player,
                lockedAuthId,
                false,
                requestedAt.AddSeconds(4),
                "equipment-sale-unlock-after-failure"),
            CancellationToken.None);
        var lockedReplay = await scope.EquipmentReader.SellAsync(
            lockedCommand with { RequestedAtUtc = requestedAt.AddDays(1) },
            CancellationToken.None);
        var sold = await scope.EquipmentReader.SellAsync(
            EquipmentSaleCommand(
                player,
                [soldAuthId],
                requestedAt.AddSeconds(5),
                "equipment-sale-before-deck-save"),
            CancellationToken.None);

        Assert.Equal(PlayerEquipmentSaleStatus.Locked, locked.Status);
        Assert.Equal(PlayerEquipmentSaleStatus.Locked, lockedReplay.Status);
        Assert.Equal(locked.ResponseJson, lockedReplay.ResponseJson);
        Assert.Equal(PlayerEquipmentSaleStatus.Completed, sold.Status);
        await Assert.ThrowsAsync<PlayerEquipmentUnavailableException>(
            () => scope.Players.ReplaceNormalDecksAsync(
                player.UserId,
                player.AccessToken,
                player.SessionId,
                [new PlayerDeckRecord(
                    1,
                    [new PlayerDeckPositionRecord(
                        1,
                        101,
                        [new PlayerDeckEquipmentRecord(1, soldAuthId)])])],
                CancellationToken.None));
        Assert.Equal(1000, (await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).OrdinaryCoin);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'equipment_sale_master_57701_local_v1';",
            player.UserId));
    }

    [Fact]
    public async Task EquipmentSaleWithoutOperationIdReplaysOnlyInsideTransportWindow()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 300);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 20, 0, TimeSpan.Zero);
        var draw = await scope.Store.SettleAsync(
            new NormalGachaAlphaSettleCommand(
                player.UserId,
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [EquipmentPrize(10_001_037, 11_001, rarity: 1)],
                "normal-master-equipment-sale-transport",
                requestedAt,
                _ => "{}",
                "normal-gacha-equipment-sale-transport"),
            CancellationToken.None);
        var authId = Assert.Single(draw.Settlement!.PrizeAcquisitions).EquipmentAuthId!.Value;
        var command = EquipmentSaleCommand(
            player,
            [authId],
            requestedAt.AddSeconds(1),
            operationId: null);

        var completed = await scope.EquipmentReader.SellAsync(command, CancellationToken.None);
        var replay = await scope.EquipmentReader.SellAsync(
            command with { RequestedAtUtc = command.RequestedAtUtc.AddSeconds(10) },
            CancellationToken.None);
        var expired = await scope.EquipmentReader.SellAsync(
            command with { RequestedAtUtc = command.RequestedAtUtc.AddSeconds(16) },
            CancellationToken.None);

        Assert.Equal(PlayerEquipmentSaleStatus.Completed, completed.Status);
        Assert.Equal(PlayerEquipmentSaleStatus.Replayed, replay.Status);
        Assert.Equal(completed.ResponseJson, replay.ResponseJson);
        Assert.Equal(PlayerEquipmentSaleStatus.NotOwned, expired.Status);
        Assert.Equal(1000, (await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).OrdinaryCoin);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_sale_orders WHERE user_id = @user_id;",
            player.UserId));
    }

    [Fact]
    public async Task EquipmentWarehouseMovesOnlyUnassignedUnsoldInstancesAndReplaysBothModes()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 300);
        var requestedAt = new DateTimeOffset(2026, 8, 28, 2, 0, 0, TimeSpan.Zero);
        var draw = await scope.Store.SettleAsync(
            new NormalGachaAlphaSettleCommand(
                player.UserId,
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [EquipmentPrize(10_001_037, 11_001, rarity: 1)],
                "normal-master-equipment-warehouse",
                requestedAt,
                _ => "{}",
                "normal-gacha-equipment-warehouse"),
            CancellationToken.None);
        var authId = Assert.Single(draw.Settlement!.PrizeAcquisitions).EquipmentAuthId!.Value;
        var warehouse = new PostgresPlayerEquipmentWarehouseStore(scope.Configuration);
        await warehouse.InitializeAsync(CancellationToken.None);

        var stock = WarehouseCommand(
            player,
            [authId],
            takeOut: false,
            requestedAt.AddSeconds(1),
            "warehouse-stock-001");
        var completed = await warehouse.MoveAsync(stock, CancellationToken.None);
        var replay = await warehouse.MoveAsync(
            stock with { RequestedAtUtc = requestedAt.AddDays(1) },
            CancellationToken.None);
        var conflict = await warehouse.MoveAsync(
            WarehouseCommand(
                player,
                [authId + 1],
                takeOut: false,
                requestedAt.AddDays(1),
                "warehouse-stock-001"),
            CancellationToken.None);
        var locked = await scope.EquipmentReader.SetLockAsync(
            EquipmentLockCommand(
                player,
                authId,
                isLocked: true,
                requestedAt.AddSeconds(2),
                "warehouse-lock-001"),
            CancellationToken.None);
        var sale = await scope.EquipmentReader.SellAsync(
            EquipmentSaleCommand(
                player,
                [authId],
                requestedAt.AddSeconds(3),
                "warehouse-sale-001"),
            CancellationToken.None);

        Assert.Equal(PlayerEquipmentWarehouseStatus.Completed, completed.Status);
        Assert.Equal(PlayerEquipmentWarehouseStatus.Replayed, replay.Status);
        Assert.Equal(completed.ResponseJson, replay.ResponseJson);
        Assert.Equal(PlayerEquipmentWarehouseStatus.Conflict, conflict.Status);
        Assert.Equal(PlayerEquipmentLockStatus.InWarehouse, locked.Status);
        Assert.Equal(PlayerEquipmentSaleStatus.InWarehouse, sale.Status);
        Assert.Empty(await scope.EquipmentReader.GetEquipmentsAsync(
            player.UserId,
            CancellationToken.None));
        var stored = Assert.Single(await warehouse.GetWarehouseEquipmentsAsync(
            player.UserId,
            PlayerEquipmentWarehousePolicy.DefaultWarehouseId,
            CancellationToken.None));
        Assert.Equal(authId, stored.AuthId);
        Assert.Equal(0, stored.Status);
        Assert.Equal(1, stored.Level);
        Assert.Equal(0, stored.Exp);
        Assert.Equal(0, stored.ExtendedCount);

        var takeOut = WarehouseCommand(
            player,
            [authId],
            takeOut: true,
            requestedAt.AddSeconds(4),
            operationId: null);
        var takenOut = await warehouse.MoveAsync(takeOut, CancellationToken.None);
        var takeOutReplay = await warehouse.MoveAsync(
            takeOut with { RequestedAtUtc = requestedAt.AddSeconds(14) },
            CancellationToken.None);

        Assert.Equal(PlayerEquipmentWarehouseStatus.Completed, takenOut.Status);
        Assert.Equal(PlayerEquipmentWarehouseStatus.Replayed, takeOutReplay.Status);
        Assert.Equal(takenOut.ResponseJson, takeOutReplay.ResponseJson);
        Assert.Equal(authId, Assert.Single(await scope.EquipmentReader.GetEquipmentsAsync(
            player.UserId,
            CancellationToken.None)).AuthId);
        Assert.Empty(await warehouse.GetWarehouseEquipmentsAsync(
            player.UserId,
            PlayerEquipmentWarehousePolicy.DefaultWarehouseId,
            CancellationToken.None));

        var secondStock = await warehouse.MoveAsync(
            WarehouseCommand(
                player,
                [authId],
                takeOut: false,
                requestedAt.AddSeconds(5),
                operationId: null),
            CancellationToken.None);
        var secondTakeOut = await warehouse.MoveAsync(
            WarehouseCommand(
                player,
                [authId],
                takeOut: true,
                requestedAt.AddSeconds(6),
                operationId: null),
            CancellationToken.None);
        var thirdStock = await warehouse.MoveAsync(
            WarehouseCommand(
                player,
                [authId],
                takeOut: false,
                requestedAt.AddSeconds(7),
                operationId: null),
            CancellationToken.None);

        Assert.Equal(PlayerEquipmentWarehouseStatus.Completed, secondStock.Status);
        Assert.Equal(PlayerEquipmentWarehouseStatus.Completed, secondTakeOut.Status);
        Assert.Equal(PlayerEquipmentWarehouseStatus.Completed, thirdStock.Status);
        Assert.Empty(await scope.EquipmentReader.GetEquipmentsAsync(
            player.UserId,
            CancellationToken.None));
        Assert.Equal(authId, Assert.Single(await warehouse.GetWarehouseEquipmentsAsync(
            player.UserId,
            PlayerEquipmentWarehousePolicy.DefaultWarehouseId,
            CancellationToken.None)).AuthId);
    }

    [Fact]
    public async Task EquipmentLockMigrationRejectsUnknownHistoricalStatus()
    {
        var exception = await Assert.ThrowsAnyAsync<Exception>(
            () => PostgresNormalGachaAlphaScope.CreateAsync(
                initialMigrationVersion: 21,
                beforeRemainingMigrations: async configuration =>
                {
                    var userId = await InsertLegacyPlayerAsync(configuration);
                    await using var connection = new NpgsqlConnection(
                        configuration.GetConnectionString("LostFlag"));
                    await connection.OpenAsync();
                    await using var command = new NpgsqlCommand(
                        """
                        INSERT INTO player_equipments
                            (user_id, equipment_id, status, level, exp,
                             extended_count, got_at, updated_at)
                        VALUES
                            (@user_id, 11001, 2, 1, 0, 0,
                             TIMESTAMPTZ '2026-08-27 01:18:00+00',
                             TIMESTAMPTZ '2026-08-27 01:18:00+00');
                        """,
                        connection);
                    command.Parameters.AddWithValue("user_id", userId);
                    await command.ExecuteNonQueryAsync();
                }));

        Assert.Contains(
            "Equipment lock local rule v1 cannot adopt unknown equipment status values",
            exception.ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task MigrationConvertsLegacyUnitOrderIntoReplayablePrizeSnapshot()
    {
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 20, 0, TimeSpan.Zero);
        var unit = GetCatalogUnit(TestCatalog.Value, 301);
        long? legacyUserId = null;
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync(
            initialMigrationVersion: 20,
            beforeRemainingMigrations: async configuration =>
            {
                legacyUserId = await InsertLegacyPlayerAsync(configuration);
                await InsertLegacyUnitOrderAsync(
                    configuration,
                    legacyUserId.Value,
                    unit,
                    requestedAt);
            });
        var userId = Assert.IsType<long>(legacyUserId);

        var replay = await scope.Store.SettleAsync(
            Command(
                userId,
                "normal-alpha-legacy-migration-replay",
                [CurrentPoolAlternateUnitId],
                requestedAt.AddSeconds(5),
                _ => throw new InvalidOperationException("A migrated order must replay its old response.")),
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, replay.Status);
        Assert.Equal("{\"result\":\"legacy\"}", replay.ResponseJson);
        Assert.NotNull(replay.Settlement);
        Assert.Equal("lostflag-normal-gacha-alpha/v1", replay.Settlement!.PoolRevision);
        var acquisition = Assert.Single(replay.Settlement.PrizeAcquisitions);
        Assert.Equal(0, acquisition.SourcePrizeId);
        Assert.Equal(0, acquisition.Rarity);
        Assert.Equal(unit.UnitId, acquisition.UnitId);
        Assert.Equal(unit.CharacterVariationId, acquisition.CharacterVariationId);
        Assert.Equal(NormalGachaAlphaAcquisitionKind.Unit, acquisition.Kind);
        Assert.Equal(1, await scope.CountAsync(
            """
            SELECT COUNT(*)
            FROM normal_gacha_alpha_orders
            WHERE user_id = @user_id
              AND draw_prizes_json -> 0 ->> 'unitId' = '301'
              AND settlement_json::jsonb ->> 'poolRevision' = 'lostflag-normal-gacha-alpha/v1'
              AND jsonb_array_length(settlement_json::jsonb -> 'prizeAcquisitions') = 1;
            """,
            userId));
        Assert.Equal(1, await scope.CountAsync(
            """
            SELECT COUNT(*)
            FROM normal_gacha_alpha_prize_ledger
            WHERE user_id = @user_id
              AND pool_revision = 'lostflag-normal-gacha-alpha/v1';
            """,
            userId));
    }

    [Fact]
    public async Task MigrationPreservesLegacyTenDrawDuplicateConversionsInReplaySnapshot()
    {
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 25, 0, TimeSpan.Zero);
        var unit = GetCatalogUnit(TestCatalog.Value, 301);
        long? legacyUserId = null;
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync(
            initialMigrationVersion: 20,
            beforeRemainingMigrations: async configuration =>
            {
                legacyUserId = await InsertLegacyPlayerAsync(configuration);
                await InsertLegacyTenDrawOrderAsync(
                    configuration,
                    legacyUserId.Value,
                    unit,
                    requestedAt);
            });
        var userId = Assert.IsType<long>(legacyUserId);

        var replay = await scope.Store.SettleAsync(
            Command(
                userId,
                "normal-alpha-legacy-ten-migration-replay",
                Enumerable.Repeat(CurrentPoolAlternateUnitId, 10).ToArray(),
                requestedAt.AddSeconds(5),
                _ => throw new InvalidOperationException("A migrated ten draw must replay its old response.")),
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, replay.Status);
        Assert.Equal("{\"result\":\"legacy-ten\"}", replay.ResponseJson);
        Assert.NotNull(replay.Settlement);
        Assert.Equal(NormalGachaAlphaPolicy.TenDrawButtonId, replay.Settlement!.ButtonId);
        Assert.Equal(10, replay.Settlement.PrizeAcquisitions.Count);
        var newUnit = replay.Settlement.PrizeAcquisitions[0];
        Assert.Equal(NormalGachaAlphaAcquisitionKind.Unit, newUnit.Kind);
        Assert.Equal(2102, newUnit.AwardAnyType);
        Assert.All(replay.Settlement.PrizeAcquisitions.Skip(1), acquisition =>
        {
            Assert.Equal(NormalGachaAlphaAcquisitionKind.DuplicateSegment, acquisition.Kind);
            Assert.Equal(2201, acquisition.AwardAnyType);
            Assert.Equal(unit.SegmentItemId, acquisition.AwardAnyId);
            Assert.Equal(
                NormalGachaAlphaPolicy.DuplicateSegmentConversionPolicy,
                acquisition.DuplicateConversionPolicy);
        });
        Assert.Equal(
            10,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id = @user_id;",
                userId));
    }

    [Fact]
    public async Task MigrationRejectsLegacyDrawSequenceThatDisagreesWithItsLedger()
    {
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 26, 0, TimeSpan.Zero);
        var unit = GetCatalogUnit(TestCatalog.Value, 301);

        var exception = await Assert.ThrowsAnyAsync<Exception>(
            () => PostgresNormalGachaAlphaScope.CreateAsync(
                initialMigrationVersion: 20,
                beforeRemainingMigrations: async configuration =>
                {
                    var userId = await InsertLegacyPlayerAsync(configuration);
                    await InsertLegacyTenDrawOrderAsync(
                        configuration,
                        userId,
                        unit,
                        requestedAt,
                        corruptDrawSequence: true);
                }));

        Assert.Contains(
            "Legacy normal gacha orders disagree with their acquisition ledger",
            exception.ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task TutorialCompletionRewardFundsOneNormalTenDrawAndLeavesThreeThousand()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var tutorial = new PostgresTutorialGachaCompletionStore(
            scope.Configuration,
            scope.Players,
            scope.AssetSettlements);
        await tutorial.InitializeAsync(CancellationToken.None);
        var tutorialCompletion = await tutorial.CompleteAsync(
            new TutorialGachaCompletionRequest(
                player.UserId,
                player.AccessToken,
                player.SessionId,
                player.DeviceUuid,
                RewardReleaseCatalog.Revision,
                new DateTimeOffset(2026, 8, 27, 1, 30, 0, TimeSpan.Zero)),
            CancellationToken.None);
        Assert.True(tutorialCompletion.IsRewardGranted);

        var normal = await scope.Store.SettleAsync(
            Command(
                player.UserId,
                "tutorial-reward-funded-ten-draw",
                Enumerable.Repeat(CurrentPoolPrimaryUnitId, 10).ToArray(),
                new DateTimeOffset(2026, 8, 27, 1, 31, 0, TimeSpan.Zero),
                _ => "{\"result\":\"stored\"}"),
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, normal.Status);
        Assert.NotNull(normal.Settlement);
        Assert.Equal(6000, normal.Settlement!.BeforeAssets.FreeCoin);
        Assert.Equal(3000, normal.Settlement.AfterAssets.FreeCoin);
        Assert.Equal(3000, (await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task PostgresSettlementStartsANewDrawAfterReplayWindowAndRollsBackInsufficientBalance()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 600);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 2, 0, 0, TimeSpan.Zero);
        var completed = await scope.Store.SettleAsync(
            Command(
                player.UserId,
                "normal-alpha-fingerprint-one",
                [CurrentPoolPrimaryUnitId],
                requestedAt,
                _ => "{\"result\":\"one\"}"),
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, completed.Status);
        var laterDraw = await scope.Store.SettleAsync(
            Command(
                player.UserId,
                "normal-alpha-fingerprint-one",
                [CurrentPoolAlternateUnitId],
                requestedAt.AddSeconds(16),
                _ => "{\"result\":\"two\"}"),
            CancellationToken.None);
        var insufficient = await scope.Store.SettleAsync(
            Command(
                player.UserId,
                "normal-alpha-fingerprint-insufficient",
                [CurrentPoolAlternateUnitId],
                requestedAt.AddSeconds(17),
                _ => "{\"result\":\"insufficient\"}"),
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, laterDraw.Status);
        Assert.Equal(NormalGachaAlphaSettlementStatus.InsufficientBalance, insufficient.Status);
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_orders WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(0, (await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task OperationIdReplaysIndefinitelyAndConflictsBeforeAnotherDraw()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 300);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 4, 0, 0, TimeSpan.Zero);
        var command = Command(
            player.UserId,
            "normal-alpha-operation-fingerprint",
            [CurrentPoolPrimaryUnitId],
            requestedAt,
            _ => "{\"result\":\"stored\"}") with
        {
            OperationId = "normal-gacha-draw-004"
        };

        var completed = await scope.Store.SettleAsync(command, CancellationToken.None);
        var reloaded = new PostgresNormalGachaAlphaStore(
            scope.Configuration,
            scope.Catalog,
            scope.PoolRevisions,
            scope.AssetSettlements);
        await reloaded.InitializeAsync(CancellationToken.None);
        var replay = await reloaded.SettleAsync(
            command with
            {
                DrawPrizes = [UnitPrize(CurrentPoolAlternateUnitId)],
                RequestedAtUtc = requestedAt.AddDays(1),
                ResponseFactory = _ => throw new InvalidOperationException(
                    "A claimed operation replay must not redraw.")
            },
            CancellationToken.None);
        var conflict = await reloaded.SettleAsync(
            command with
            {
                RequestFingerprint = "normal-alpha-operation-fingerprint-changed",
                DrawPrizes = [UnitPrize(CurrentPoolAlternateUnitId)],
                RequestedAtUtc = requestedAt.AddDays(1),
                ResponseFactory = _ => throw new InvalidOperationException(
                    "A conflicting operation must not redraw.")
            },
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, completed.Status);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, replay.Status);
        Assert.Null(replay.Settlement);
        Assert.Equal("{\"result\":\"stored\"}", replay.ResponseJson);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Conflict, conflict.Status);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_orders WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(0, (await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task OperationIdPersistsInsufficientBalanceWithoutCreatingAssets()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var requestedAt = new DateTimeOffset(2026, 8, 27, 5, 0, 0, TimeSpan.Zero);
        var command = Command(
            player.UserId,
            "normal-alpha-insufficient-operation",
            [CurrentPoolPrimaryUnitId],
            requestedAt,
            _ => throw new InvalidOperationException(
                "An insufficient draw must not build a success response.")) with
        {
            OperationId = "normal-gacha-draw-005"
        };

        var insufficient = await scope.Store.SettleAsync(command, CancellationToken.None);
        var replay = await scope.Store.SettleAsync(
            command with
            {
                DrawPrizes = [UnitPrize(CurrentPoolAlternateUnitId)],
                RequestedAtUtc = requestedAt.AddDays(1)
            },
            CancellationToken.None);
        var operation = await scope.ReadOperationAsync(
            player.UserId,
            "normal-gacha-draw-005");

        Assert.Equal(NormalGachaAlphaSettlementStatus.InsufficientBalance, insufficient.Status);
        Assert.Equal(NormalGachaAlphaSettlementStatus.InsufficientBalance, replay.Status);
        Assert.Equal(
            NormalGachaAlphaPolicy.BuildInsufficientBalanceFailureResponse(),
            replay.ResponseJson);
        Assert.Equal("failed", operation.State);
        Assert.Equal(NormalGachaAlphaPolicy.InsufficientBalanceErrorCode, operation.ErrorCode);
        Assert.Equal(
            NormalGachaAlphaPolicy.BuildInsufficientBalanceFailureResponse(),
            operation.ResponseJson);
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_orders WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id = @user_id;",
            player.UserId));
        var assets = await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None);
        Assert.Equal(0, assets.SkillPoints);
        Assert.Equal(0, assets.OrdinaryCoin);
        Assert.Equal(0, assets.FreeCoin);
        Assert.Empty(assets.Items);
    }

    [Fact]
    public async Task ConcurrentOperationIdSettlesOnlyOneDrawAndReplaysTheStoredResult()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 300);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 6, 0, 0, TimeSpan.Zero);
        using var firstReachedResponseFactory = new ManualResetEventSlim();
        using var releaseFirstTransaction = new ManualResetEventSlim();
        var command = Command(
            player.UserId,
            "normal-alpha-concurrent-operation",
            [CurrentPoolPrimaryUnitId],
            requestedAt,
            _ =>
            {
                firstReachedResponseFactory.Set();
                if (!releaseFirstTransaction.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The concurrent gacha test did not release the first transaction.");
                }

                return "{\"result\":\"stored\"}";
            }) with
        {
            OperationId = "normal-gacha-draw-006"
        };
        var secondEnteredStore = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var first = Task.Run(() => scope.Store.SettleAsync(command, CancellationToken.None));
        var firstReached = firstReachedResponseFactory.Wait(TimeSpan.FromSeconds(10));
        if (!firstReached)
        {
            releaseFirstTransaction.Set();
        }

        Assert.True(
            firstReached,
            "The first gacha transaction did not reach the response factory while holding its locks.");
        var second = Task.Run(async () =>
        {
            secondEnteredStore.SetResult(true);
            return await scope.Store.SettleAsync(command, CancellationToken.None);
        });
        await secondEnteredStore.Task;
        bool secondWasBlocked;
        try
        {
            secondWasBlocked = await scope.WaitForBlockedConnectionAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseFirstTransaction.Set();
        }

        var results = await Task.WhenAll(first, second);

        Assert.True(
            secondWasBlocked,
            "PostgreSQL did not report the duplicate operation waiting on the first transaction.");
        Assert.Single(
            results,
            result => result.Status == NormalGachaAlphaSettlementStatus.Completed);
        Assert.Single(
            results,
            result => result.Status == NormalGachaAlphaSettlementStatus.Replayed);
        Assert.All(results, result => Assert.Equal("{\"result\":\"stored\"}", result.ResponseJson));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_orders WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(0, (await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task ConcurrentLegacyRetriesWithInvertedTimesCreateOneEquipmentInstance()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 600);
        var laterRequestedAt = new DateTimeOffset(2026, 8, 27, 6, 30, 10, TimeSpan.Zero);
        using var firstReachedResponseFactory = new ManualResetEventSlim();
        using var releaseFirstTransaction = new ManualResetEventSlim();
        var firstCommand = new NormalGachaAlphaSettleCommand(
            player.UserId,
            NormalGachaAlphaPolicy.SingleDrawButtonId,
            [EquipmentPrize(10_001_037, 11_001, rarity: 1)],
            "normal-master-concurrent-legacy-equipment",
            laterRequestedAt,
            _ =>
            {
                firstReachedResponseFactory.Set();
                if (!releaseFirstTransaction.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The concurrent gacha test did not release the first transaction.");
                }

                return "{\"result\":\"stored\"}";
            });
        var secondCommand = firstCommand with
        {
            DrawPrizes = [EquipmentPrize(10_001_038, 11_002, rarity: 1)],
            RequestedAtUtc = laterRequestedAt.AddSeconds(-10),
            ResponseFactory = _ => "{\"result\":\"unexpected-second-settlement\"}"
        };
        var secondEnteredStore = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var first = Task.Run(() => scope.Store.SettleAsync(firstCommand, CancellationToken.None));
        var firstReached = firstReachedResponseFactory.Wait(TimeSpan.FromSeconds(10));
        if (!firstReached)
        {
            releaseFirstTransaction.Set();
        }

        Assert.True(
            firstReached,
            "The first legacy gacha transaction did not reach the response factory.");
        var second = Task.Run(async () =>
        {
            secondEnteredStore.SetResult(true);
            return await scope.Store.SettleAsync(secondCommand, CancellationToken.None);
        });
        await secondEnteredStore.Task;
        bool secondWasBlocked;
        try
        {
            secondWasBlocked = await scope.WaitForBlockedConnectionAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseFirstTransaction.Set();
        }

        var results = await Task.WhenAll(first, second);

        Assert.True(
            secondWasBlocked,
            "PostgreSQL did not report the legacy retry waiting on the first transaction.");
        Assert.Single(
            results,
            result => result.Status == NormalGachaAlphaSettlementStatus.Completed);
        Assert.Single(
            results,
            result => result.Status == NormalGachaAlphaSettlementStatus.Replayed);
        Assert.All(results, result => Assert.Equal("{\"result\":\"stored\"}", result.ResponseJson));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_orders WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id = @user_id;",
            player.UserId));
        var equipment = Assert.Single(await scope.EquipmentReader.GetEquipmentsAsync(
            player.UserId,
            CancellationToken.None));
        Assert.Equal(11_001, equipment.EquipmentId);
        Assert.Equal(300, (await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task FailedOperationStaysFailedAfterTopUpAndANewOperationCanDraw()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var requestedAt = new DateTimeOffset(2026, 8, 27, 7, 0, 0, TimeSpan.Zero);
        var command = Command(
            player.UserId,
            "normal-alpha-failed-then-funded",
            [CurrentPoolPrimaryUnitId],
            requestedAt,
            _ => "{\"result\":\"stored\"}") with
        {
            OperationId = "normal-gacha-draw-007"
        };

        var insufficient = await scope.Store.SettleAsync(command, CancellationToken.None);
        await scope.GrantFreePreciousCoinAsync(player.UserId, 300);
        var failedReplay = await scope.Store.SettleAsync(
            command with { RequestedAtUtc = requestedAt.AddDays(1) },
            CancellationToken.None);
        var completed = await scope.Store.SettleAsync(
            command with
            {
                OperationId = "normal-gacha-draw-008",
                RequestedAtUtc = requestedAt.AddDays(1)
            },
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.InsufficientBalance, insufficient.Status);
        Assert.Equal(NormalGachaAlphaSettlementStatus.InsufficientBalance, failedReplay.Status);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, completed.Status);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_orders WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(0, (await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
    }

    private static NormalGachaAlphaSettleCommand Command(
        long userId,
        string fingerprint,
        IReadOnlyList<int> unitIds,
        DateTimeOffset requestedAtUtc,
        Func<NormalGachaAlphaSettlement, string> responseFactory) =>
        new(
            userId,
            unitIds.Count == 1
                ? NormalGachaAlphaPolicy.SingleDrawButtonId
                : NormalGachaAlphaPolicy.TenDrawButtonId,
            unitIds.Select(UnitPrize).ToArray(),
            fingerprint,
            requestedAtUtc,
            responseFactory);

    private static PlayerEquipmentLockCommand EquipmentLockCommand(
        PlayerRecord player,
        int authId,
        bool isLocked,
        DateTimeOffset requestedAtUtc,
        string operationId) =>
        new(
            player.UserId,
            player.AccessToken,
            player.SessionId,
            player.DeviceUuid,
            authId,
            isLocked,
            $"{PlayerEquipmentLockPolicy.LocalRuleRevision}:auth:{authId}:locked:{(isLocked ? 1 : 0)}",
            requestedAtUtc,
            equipment => new JsonObject
            {
                ["user_equipment"] = PlayerEquipmentProtocolProjection.Build(equipment)
            }.ToJsonString(),
            operationId);

    private static PlayerEquipmentSaleCommand EquipmentSaleCommand(
        PlayerRecord player,
        IReadOnlyList<int> authIds,
        DateTimeOffset requestedAtUtc,
        string? operationId) =>
        new(
            player.UserId,
            player.AccessToken,
            player.SessionId,
            player.DeviceUuid,
            authIds.Order().ToArray(),
            PlayerEquipmentSalePolicy.BuildRequestFingerprint(authIds),
            requestedAtUtc,
            equipmentId => equipmentId switch
            {
                11_001 or 11_002 => new PlayerEquipmentSalePrice(
                    equipmentId,
                    PlayerEquipmentSalePolicy.OrdinaryEquipmentType,
                    1000),
                _ => null
            },
            settlement => new JsonObject
            {
                ["sales"] = new JsonArray(
                    new JsonObject
                    {
                        ["any_type"] = "1101",
                        ["any_id"] = "0",
                        ["any_num"] = settlement.TotalOrdinaryCoin.ToString(
                            CultureInfo.InvariantCulture),
                        ["added_num"] = "0",
                        ["posted_num"] = "0",
                        ["discarded_num"] = "0"
                    }),
                ["user_equipments"] = PlayerEquipmentProtocolProjection.Build(
                    settlement.RemainingEquipments),
                ["user_growth_equipments"] = new JsonArray(),
                ["user_ornaments"] = new JsonArray()
            }.ToJsonString(),
            operationId);

    private static PlayerEquipmentWarehouseCommand WarehouseCommand(
        PlayerRecord player,
        IReadOnlyList<int> authIds,
        bool takeOut,
        DateTimeOffset requestedAtUtc,
        string? operationId) =>
        new(
            player.UserId,
            player.AccessToken,
            player.SessionId,
            player.DeviceUuid,
            PlayerEquipmentWarehousePolicy.DefaultWarehouseId,
            authIds,
            takeOut,
            PlayerEquipmentWarehousePolicy.BuildRequestFingerprint(
                PlayerEquipmentWarehousePolicy.DefaultWarehouseId,
                authIds,
                takeOut),
            requestedAtUtc,
            snapshot => new JsonObject
            {
                ["stock_info"] = new JsonArray(
                    new JsonObject
                    {
                        ["warehouse_id"] = snapshot.WarehouseId.ToString(CultureInfo.InvariantCulture),
                        ["count"] = snapshot.WarehouseEquipments.Count.ToString(CultureInfo.InvariantCulture)
                    }),
                ["user_equipment_warehouses"] =
                    PlayerEquipmentProtocolProjection.BuildWarehouse(
                        snapshot.UserId,
                        snapshot.WarehouseId,
                        snapshot.WarehouseEquipments),
                ["user_equipments"] = PlayerEquipmentProtocolProjection.Build(
                    snapshot.UserEquipments)
            }.ToJsonString(),
            operationId);

    private static readonly Lazy<AlphaPlayableUnitCatalog> TestCatalog =
        new(() => AlphaPlayableUnitCatalog.LoadFromContentRoot(FindServerContentRoot()));

    private static readonly Lazy<NormalGachaPoolRevisionCatalog> TestPoolRevisions =
        new(() => new NormalGachaPoolRevisionCatalog(
            NormalGachaPrizeCatalog.LoadFromContentRoot(FindServerContentRoot())));

    private static NormalGachaAlphaPrizeRoll UnitPrize(int unitId) =>
        UnitPrize(
            TestPoolRevisions.Value.Require(NormalGachaAlphaPolicy.PoolRevision),
            unitId);

    private static NormalGachaAlphaPrizeRoll UnitPrize(
        NormalGachaPoolRevision revision,
        int unitId)
    {
        var unit = GetCatalogUnit(TestCatalog.Value, unitId);
        var prize = revision.Prizes.Single(value =>
            value.AnyType == AlphaPlayableUnitCatalog.HistoricalGachaPrizeAnyType &&
            value.AnyId == unit.CharacterVariationId);
        return new NormalGachaAlphaPrizeRoll(
            prize.GachaPrizeId,
            NormalGachaAlphaPrizeKind.Unit,
            prize.Tier switch
            {
                NormalGachaPrizeTier.CharacterThreeStar => 3,
                NormalGachaPrizeTier.CharacterTwoStar => 2,
                NormalGachaPrizeTier.CharacterOneStar => 1,
                _ => throw new InvalidOperationException(
                    $"Normal gacha prize {prize.GachaPrizeId} is not a character prize.")
            },
            unit.UnitId,
            unit.CharacterVariationId,
            0,
            prize.AnyType,
            prize.AnyId,
            prize.AnyNum);
    }

    private static NormalGachaAlphaPrizeRoll EquipmentPrize(
        long sourcePrizeId,
        int equipmentId,
        int rarity) =>
        new(
            sourcePrizeId,
            NormalGachaAlphaPrizeKind.Equipment,
            rarity,
            0,
            0,
            equipmentId,
            2501,
            equipmentId,
            1);

    private static async Task InsertLegacyUnitOrderAsync(
        IConfiguration configuration,
        long userId,
        AlphaPlayableUnit unit,
        DateTimeOffset requestedAtUtc)
    {
        var settlementJson = JsonSerializer.Serialize(
            new
            {
                userId,
                poolId = NormalGachaAlphaPolicy.PoolId,
                buttonId = NormalGachaAlphaPolicy.SingleDrawButtonId,
                freePreciousCoinCost = 300,
                requestedAtUtc,
                beforeAssets = new
                {
                    skillPoints = 0L,
                    ordinaryCoin = 0L,
                    freeCoin = 300L,
                    items = Array.Empty<object>()
                },
                afterAssets = new
                {
                    skillPoints = 0L,
                    ordinaryCoin = 0L,
                    freeCoin = 0L,
                    items = Array.Empty<object>()
                },
                unitAcquisitions = new[]
                {
                    new
                    {
                        drawIndex = 0,
                        unitId = unit.UnitId,
                        characterVariationId = unit.CharacterVariationId,
                        kind = 0,
                        awardAnyType = 2102,
                        awardAnyId = unit.CharacterVariationId,
                        awardAmount = 1,
                        duplicateConversionPolicy = (string?)null
                    }
                }
            },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        const string sql =
            """
            INSERT INTO normal_gacha_alpha_orders
                (order_id, user_id, pool_id, order_key, button_id, request_fingerprint,
                 requested_at, replay_until, draw_unit_ids_json, settlement_json,
                 response_json, created_at)
            VALUES
                (@order_id, @user_id, 10001, 'legacy-order', 1000101,
                 'normal-alpha-legacy-migration-replay', @requested_at,
                 @requested_at + INTERVAL '15 seconds', @draw_unit_ids_json,
                 @settlement_json, '{"result":"legacy"}', @requested_at);

            INSERT INTO normal_gacha_alpha_unit_acquisition_ledger
                (order_id, user_id, draw_index, unit_id, character_variation_id,
                 acquisition_kind, award_any_type, award_any_id, award_amount,
                 conversion_policy, created_at)
            VALUES
                (@order_id, @user_id, 0, @unit_id, @character_variation_id,
                 'unit', 2102, @character_variation_id, 1, NULL, @requested_at);
            """;
        await using var connection = new NpgsqlConnection(
            configuration.GetConnectionString("LostFlag"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("order_id", Guid.NewGuid());
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("requested_at", requestedAtUtc);
        command.Parameters.Add("draw_unit_ids_json", NpgsqlDbType.Jsonb).Value = $"[{unit.UnitId}]";
        command.Parameters.AddWithValue("settlement_json", settlementJson);
        command.Parameters.AddWithValue("unit_id", unit.UnitId);
        command.Parameters.AddWithValue("character_variation_id", unit.CharacterVariationId);
        Assert.Equal(2, await command.ExecuteNonQueryAsync());
    }

    private static async Task InsertLegacyTenDrawOrderAsync(
        IConfiguration configuration,
        long userId,
        AlphaPlayableUnit unit,
        DateTimeOffset requestedAtUtc,
        bool corruptDrawSequence = false)
    {
        var unitAcquisitions = Enumerable.Range(0, 10)
            .Select(
                drawIndex => new
                {
                    drawIndex,
                    unitId = unit.UnitId,
                    characterVariationId = unit.CharacterVariationId,
                    kind = drawIndex == 0 ? 0 : 1,
                    awardAnyType = drawIndex == 0 ? 2102 : 2201,
                    awardAnyId = drawIndex == 0
                        ? unit.CharacterVariationId
                        : unit.SegmentItemId,
                    awardAmount = 1,
                    duplicateConversionPolicy = drawIndex == 0
                        ? null
                        : NormalGachaAlphaPolicy.DuplicateSegmentConversionPolicy
                })
            .ToArray();
        var settlementJson = JsonSerializer.Serialize(
            new
            {
                userId,
                poolId = NormalGachaAlphaPolicy.PoolId,
                buttonId = NormalGachaAlphaPolicy.TenDrawButtonId,
                freePreciousCoinCost = 3000,
                requestedAtUtc,
                beforeAssets = new
                {
                    skillPoints = 0L,
                    ordinaryCoin = 0L,
                    freeCoin = 3000L,
                    items = Array.Empty<object>()
                },
                afterAssets = new
                {
                    skillPoints = 0L,
                    ordinaryCoin = 0L,
                    freeCoin = 0L,
                    items = new[]
                    {
                        new
                        {
                            itemId = unit.SegmentItemId,
                            amount = 9L
                        }
                    }
                },
                unitAcquisitions
            },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        const string sql =
            """
            INSERT INTO normal_gacha_alpha_orders
                (order_id, user_id, pool_id, order_key, button_id, request_fingerprint,
                 requested_at, replay_until, draw_unit_ids_json, settlement_json,
                 response_json, created_at)
            VALUES
                (@order_id, @user_id, 10001, 'legacy-ten-order', 1000102,
                 'normal-alpha-legacy-ten-migration-replay', @requested_at,
                 @requested_at + INTERVAL '15 seconds', @draw_unit_ids_json,
                 @settlement_json, '{"result":"legacy-ten"}', @requested_at);

            INSERT INTO normal_gacha_alpha_unit_acquisition_ledger
                (order_id, user_id, draw_index, unit_id, character_variation_id,
                 acquisition_kind, award_any_type, award_any_id, award_amount,
                 conversion_policy, created_at)
            SELECT @order_id,
                   @user_id,
                   draw_index,
                   @unit_id,
                   @character_variation_id,
                   CASE WHEN draw_index = 0 THEN 'unit' ELSE 'duplicate_segment' END,
                   CASE WHEN draw_index = 0 THEN 2102 ELSE 2201 END,
                   CASE WHEN draw_index = 0 THEN @character_variation_id ELSE @segment_item_id END,
                   1,
                   CASE WHEN draw_index = 0 THEN NULL ELSE @conversion_policy END,
                   @requested_at
            FROM generate_series(0, 9) AS draw_index;
            """;
        await using var connection = new NpgsqlConnection(
            configuration.GetConnectionString("LostFlag"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        var drawUnitIds = Enumerable.Repeat(unit.UnitId, 10).ToArray();
        if (corruptDrawSequence)
        {
            drawUnitIds[4] = unit.UnitId + 100;
        }

        command.Parameters.AddWithValue("order_id", Guid.NewGuid());
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("requested_at", requestedAtUtc);
        command.Parameters.Add("draw_unit_ids_json", NpgsqlDbType.Jsonb).Value =
            JsonSerializer.Serialize(drawUnitIds);
        command.Parameters.AddWithValue("settlement_json", settlementJson);
        command.Parameters.AddWithValue("unit_id", unit.UnitId);
        command.Parameters.AddWithValue("character_variation_id", unit.CharacterVariationId);
        command.Parameters.AddWithValue("segment_item_id", unit.SegmentItemId);
        command.Parameters.AddWithValue(
            "conversion_policy",
            NormalGachaAlphaPolicy.DuplicateSegmentConversionPolicy);
        Assert.Equal(11, await command.ExecuteNonQueryAsync());
    }

    private static async Task<long> InsertLegacyPlayerAsync(IConfiguration configuration)
    {
        const string sql =
            """
            INSERT INTO players
                (device_uuid, alias_id, user_name, crypto_key, access_token,
                 session_id, is_created)
            VALUES
                (@device_uuid, @alias_id, 'Legacy Gacha Player',
                 'legacy-crypto-key', 'legacy-access-token', 'legacy-session', TRUE)
            RETURNING user_id;
            """;
        var suffix = Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(
            configuration.GetConnectionString("LostFlag"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("device_uuid", $"legacy-gacha-{suffix}");
        command.Parameters.AddWithValue("alias_id", $"LG{suffix}");
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static AlphaPlayableUnit GetCatalogUnit(AlphaPlayableUnitCatalog catalog, int unitId)
    {
        Assert.True(catalog.TryGetUnit(unitId, out var unit));
        return unit!;
    }

    private static void AssertProjectedUnit(
        JsonArray projectedUnits,
        AlphaPlayableUnit expectedUnit)
    {
        var projected = Assert.Single(
            projectedUnits,
            node =>
                node is not null &&
                node["unit_id"]?.GetValue<string>() ==
                    expectedUnit.UnitId.ToString(CultureInfo.InvariantCulture))!.AsObject();
        Assert.Equal("1", projected["level"]?.GetValue<string>());
        Assert.Equal("0", projected["exp"]?.GetValue<string>());
        Assert.Equal(expectedUnit.BasicRank.ToString(CultureInfo.InvariantCulture),
            projected["unit_rank"]?.GetValue<string>());

        var skills = projected["skills"]!.AsArray();
        var expectedSkills = new List<string>
        {
            $"1:{expectedUnit.SkillIds[0]}:1",
            $"2:{expectedUnit.SkillIds[1]}:1"
        };
        if (UnitSkillLevelUpCatalog.EmbeddedDefault.TryGetRankPassive(
            expectedUnit.UnitId, expectedUnit.BasicRank, out var passive) && passive is not null)
        {
            expectedSkills.Add($"3:{passive.SkillId}:1");
        }
        Assert.Equal(expectedSkills.Count, skills.Count);
        Assert.Equal(
            expectedSkills,
            skills.Select(skill =>
                $"{skill!["slot"]!.GetValue<string>()}:" +
                $"{skill["skill_id"]!.GetValue<string>()}:" +
                skill["skill_level"]!.GetValue<string>()));
    }

    private sealed class PostgresNormalGachaAlphaScope : IAsyncDisposable
    {
        private readonly string schemaName;
        private readonly string schemaConnectionString;

        private PostgresNormalGachaAlphaScope(
            string schemaName,
            string schemaConnectionString,
            IConfiguration configuration,
            AlphaPlayableUnitCatalog catalog,
            NormalGachaPoolRevisionCatalog poolRevisions,
            PostgresPlayerStore players,
            PostgresPlayerAssetStore assetSettlements,
            PostgresPlayerEquipmentStore equipmentReader,
            PostgresNormalGachaAlphaStore store)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            Configuration = configuration;
            Catalog = catalog;
            PoolRevisions = poolRevisions;
            Players = players;
            AssetSettlements = assetSettlements;
            EquipmentReader = equipmentReader;
            Store = store;
        }

        public IConfiguration Configuration { get; }

        public AlphaPlayableUnitCatalog Catalog { get; }

        public NormalGachaPoolRevisionCatalog PoolRevisions { get; }

        public PostgresPlayerStore Players { get; }

        public PostgresPlayerAssetStore AssetSettlements { get; }

        public PostgresPlayerEquipmentStore EquipmentReader { get; }

        public PostgresNormalGachaAlphaStore Store { get; }

        public static async Task<PostgresNormalGachaAlphaScope> CreateAsync(
            int? initialMigrationVersion = null,
            Func<IConfiguration, Task>? beforeRemainingMigrations = null)
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_normal_gacha_alpha_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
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

            try
            {
                var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
                {
                    SearchPath = schemaName,
                    ApplicationName = schemaName
                }.ConnectionString;
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = connectionString
                    })
                    .Build();
                if (beforeRemainingMigrations is not null && initialMigrationVersion is null)
                {
                    throw new ArgumentException(
                        "An initial migration version is required before seeding a legacy schema.",
                        nameof(initialMigrationVersion));
                }

                if (initialMigrationVersion is { } version)
                {
                    await PostgresTestEnvironment.ApplyMigrationsThroughAsync(
                        configuration,
                        version,
                        CancellationToken.None);
                    if (beforeRemainingMigrations is not null)
                    {
                        await beforeRemainingMigrations(configuration);
                    }
                }

                await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
                var players = new PostgresPlayerStore(configuration);
                await players.InitializeAsync(CancellationToken.None);
                var assetSettlements = new PostgresPlayerAssetStore(configuration);
                await assetSettlements.InitializeAsync(CancellationToken.None);
                var equipmentReader = new PostgresPlayerEquipmentStore(
                    configuration,
                    assetSettlements);
                await equipmentReader.InitializeAsync(CancellationToken.None);
                var contentRoot = FindServerContentRoot();
                var catalog = AlphaPlayableUnitCatalog.LoadFromContentRoot(contentRoot);
                var poolRevisions = new NormalGachaPoolRevisionCatalog(
                    NormalGachaPrizeCatalog.LoadFromContentRoot(contentRoot));
                var store = new PostgresNormalGachaAlphaStore(
                    configuration,
                    catalog,
                    poolRevisions,
                    assetSettlements);
                await store.InitializeAsync(CancellationToken.None);
                return new PostgresNormalGachaAlphaScope(
                    schemaName,
                    schemaConnectionString,
                    configuration,
                    catalog,
                    poolRevisions,
                    players,
                    assetSettlements,
                    equipmentReader,
                    store);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public async Task<PlayerRecord> CreatePlayerAsync()
        {
            var pending = await Players.GetOrCreatePendingAsync(
                $"normal-gacha-alpha-{Guid.NewGuid():N}",
                CancellationToken.None);
            await Players.MarkCreatedAsync(
                pending.UserId,
                pending.AccessToken,
                CancellationToken.None);
            return await Players.LoginAsync(pending.UserId, CancellationToken.None);
        }

        public async Task GrantFreePreciousCoinAsync(long userId, long amount)
        {
            var result = await AssetSettlements.TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    $"normal-gacha-alpha-seed-{Guid.NewGuid():N}",
                    $"normal-gacha-alpha-seed-request-{Guid.NewGuid():N}",
                    "normal_gacha_alpha_test_seed",
                    1,
                    [new PlayerAssetMutation(1002, 0, amount)],
                    "{}",
                    new DateTimeOffset(2026, 8, 27, 0, 0, 0, TimeSpan.Zero)),
                CancellationToken.None);
            Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
        }

        public async Task<int> CountAsync(
            string sql,
            long userId,
            string? poolRevision = null)
        {
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            if (poolRevision is not null)
            {
                command.Parameters.AddWithValue("pool_revision", poolRevision);
            }

            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        public async Task InsertMismatchedPrizeLedgerRevisionAsync(
            long userId,
            string poolRevision,
            NormalGachaAlphaPrizeRoll prize,
            DateTimeOffset createdAtUtc)
        {
            const string sql =
                """
                INSERT INTO normal_gacha_alpha_prize_ledger
                    (order_id, user_id, pool_revision, draw_index, source_prize_id,
                     prize_kind, rarity, unit_id, character_variation_id,
                     equipment_auth_id, equipment_id, award_any_type, award_any_id,
                     award_amount, conversion_policy, created_at)
                SELECT orders.order_id,
                       orders.user_id,
                       @pool_revision,
                       1,
                       @source_prize_id,
                       'unit',
                       @rarity,
                       @unit_id,
                       @character_variation_id,
                       NULL,
                       NULL,
                       2102,
                       @character_variation_id,
                       1,
                       NULL,
                       @created_at
                FROM normal_gacha_alpha_orders AS orders
                WHERE orders.user_id = @user_id
                ORDER BY orders.created_at DESC
                LIMIT 1;
                """;
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("pool_revision", poolRevision);
            command.Parameters.AddWithValue("source_prize_id", prize.SourcePrizeId);
            command.Parameters.AddWithValue("rarity", prize.Rarity);
            command.Parameters.AddWithValue("unit_id", prize.UnitId);
            command.Parameters.AddWithValue("character_variation_id", prize.CharacterVariationId);
            command.Parameters.AddWithValue("created_at", createdAtUtc);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<bool> WaitForBlockedConnectionAsync(TimeSpan timeout)
        {
            var deadline = DateTimeOffset.UtcNow + timeout;
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            const string sql =
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_stat_activity AS activity
                    INNER JOIN pg_locks AS locks ON locks.pid = activity.pid
                    WHERE activity.datname = current_database()
                      AND activity.application_name = @application_name
                      AND locks.granted = FALSE
                );
                """;
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("application_name", schemaName);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (await command.ExecuteScalarAsync() is true)
                {
                    return true;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25));
            }

            return false;
        }

        public async Task<StoredOperation> ReadOperationAsync(
            long userId,
            string operationId)
        {
            const string sql =
                """
                SELECT state, error_code, response_json
                FROM player_operations
                WHERE user_id = @user_id
                  AND route = 'gacha/play'
                  AND operation_id = @operation_id;
                """;
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("operation_id", operationId);
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                throw new InvalidOperationException("The expected player operation was not stored.");
            }

            return new StoredOperation(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2));
        }

        public async ValueTask DisposeAsync()
        {
            await DropSchemaAsync(schemaConnectionString, schemaName);
        }

        private static async Task DropSchemaAsync(
            string schemaConnectionString,
            string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed record StoredOperation(string State, string ErrorCode, string ResponseJson);

    private static string FindServerContentRoot()
    {
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var contentRoot = Path.Combine(configured, "src", "LostFlag.Server");
            if (File.Exists(Path.Combine(contentRoot, "LostFlag.Server.csproj"))) return contentRoot;
        }
        foreach (var startingDirectory in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory()
                 })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                var contentRoot = Path.Combine(directory.FullName, "src", "LostFlag.Server");
                if (File.Exists(Path.Combine(contentRoot, "LostFlag.Server.csproj")))
                {
                    return contentRoot;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag server content root.");
    }
}
