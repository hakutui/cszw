using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresFeatureSchemaMigrationContractTests
{
    [Fact]
    public void StoryChapterReadIsScopedAndPublicationSetIsNotRebuiltPerEpisode()
    {
        var source = ReadStorageSource("PostgresStoryStore.cs");
        var chapterMethod = source[source.IndexOf(
            "public async Task<StoryChapter?> GetChapterAsync(",
            StringComparison.Ordinal)..];
        chapterMethod = chapterMethod[..chapterMethod.IndexOf(
            "public async Task<StoryEpisode?> GetEpisodeAsync(",
            StringComparison.Ordinal)];

        Assert.Contains("WHERE c.chapter_id = @chapter_id", chapterMethod, StringComparison.Ordinal);
        Assert.DoesNotContain("ListChaptersAsync(cancellationToken)", chapterMethod, StringComparison.Ordinal);
        Assert.Contains("ReadChaptersAsync(reader, cancellationToken)", chapterMethod, StringComparison.Ordinal);

        var publicationGate = source[source.IndexOf(
            "private StoryEpisode ApplyPublicationGate(",
            StringComparison.Ordinal)..];
        Assert.Contains("publishedEpisodeIds.Contains(episode.EpisodeId)", publicationGate, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "GetPublishedEpisodeIds(storyOptions, eventOptions, eventStoryArchive)",
            publicationGate,
            StringComparison.Ordinal);
    }

    [Fact]
    public void BatchStageProgressReadUsesOneAnyQuery()
    {
        var source = ReadStorageSource("PostgresBattleSettlementStore.cs");
        var method = source[source.IndexOf(
            "public async Task<IReadOnlyDictionary<int, BattleStageProgressState>> GetStageProgressAsync(",
            StringComparison.Ordinal)..];
        method = method[..method.IndexOf(
            "public async Task<BattleStaminaState> GetStaminaAsync(",
            StringComparison.Ordinal)];

        const string query = "SELECT stage_id, clear_count, mission_mask";
        Assert.Equal(1, method.Split(query, StringSplitOptions.None).Length - 1);
        Assert.Contains("stage_id = ANY(@stage_ids)", method, StringComparison.Ordinal);
        Assert.Contains("stageIds.ToArray()", method, StringComparison.Ordinal);
    }

    [Fact]
    public void FeatureMigrationsOwnBattleAssetsShopAndGachaSchema()
    {
        var migrations = PostgresSchemaMigrator.LoadEmbeddedMigrations(
            typeof(PostgresSchemaMigrator).Assembly);

        var battle = Assert.Single(migrations, migration => migration.Version == 3);
        Assert.Equal("battle_and_shared_assets", battle.Name);
        Assert.Contains("CREATE TABLE IF NOT EXISTS battle_tickets", battle.Sql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS player_asset_ledger", battle.Sql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS player_asset_balances", battle.Sql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS player_unit_skills", battle.Sql);
        Assert.Contains("ADD CONSTRAINT fk_player_asset_ledger_ticket", battle.Sql);
        Assert.Contains("WITH inserted_asset_ledger AS", battle.Sql);
        Assert.Contains("reward.stage_id = 110110101", battle.Sql);
        Assert.Contains("reward.stage_id BETWEEN 5001101 AND 5001115", battle.Sql);
        Assert.Contains("reward.stage_id BETWEEN 5005101 AND 5005115", battle.Sql);
        Assert.DoesNotContain("reward.stage_id = 110110102", battle.Sql);

        var shop = Assert.Single(migrations, migration => migration.Version == 4);
        Assert.Equal("normal_shop", shop.Name);
        Assert.Contains("CREATE TABLE IF NOT EXISTS normal_shop_daily_snapshots", shop.Sql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS normal_shop_purchase_limits", shop.Sql);
        Assert.Contains("CREATE TABLE IF NOT EXISTS normal_shop_orders", shop.Sql);

        var preciousCoinShop = Assert.Single(
            migrations,
            migration => migration.Version == 30);
        Assert.Equal("normal_shop_precious_coin_exchange", preciousCoinShop.Name);
        Assert.Contains(
            "normal_shop_purchase_limits_shop_category_check",
            preciousCoinShop.Sql);
        Assert.Contains("shop_category IN (1, 2, 3)", preciousCoinShop.Sql);
        Assert.Contains("normal_shop_orders_shop_category_check", preciousCoinShop.Sql);

        var staminaRecovery = Assert.Single(
            migrations,
            migration => migration.Version == 31);
        Assert.Equal("stamina_recovery_item", staminaRecovery.Name);
        Assert.Contains(
            "player_stamina_recovery_operations",
            staminaRecovery.Sql,
            StringComparison.Ordinal);
        Assert.Contains(
            "policy_revision TEXT NULL",
            staminaRecovery.Sql,
            StringComparison.Ordinal);
        Assert.Contains(
            "recovery_amount INTEGER NULL",
            staminaRecovery.Sql,
            StringComparison.Ordinal);
        Assert.Contains(
            "restored_stamina INTEGER NULL",
            staminaRecovery.Sql,
            StringComparison.Ordinal);

        var weeklyReset = Assert.Single(migrations, migration => migration.Version == 18);
        Assert.Equal("normal_shop_weekly_reset", weeklyReset.Name);
        Assert.Contains("AT TIME ZONE 'Asia/Tokyo'", weeklyReset.Sql);
        Assert.Contains("INTERVAL '4 hours'", weeklyReset.Sql);
        Assert.Contains("DATE '2000-01-01'", weeklyReset.Sql);
        Assert.Contains("ON CONFLICT", weeklyReset.Sql);
        Assert.Contains("purchase_count", weeklyReset.Sql);

        var gacha = Assert.Single(migrations, migration => migration.Version == 5);
        Assert.Equal("normal_gacha_alpha", gacha.Name);
        Assert.Contains("CREATE TABLE IF NOT EXISTS normal_gacha_alpha_orders", gacha.Sql);
        Assert.Contains(
            "CREATE TABLE IF NOT EXISTS normal_gacha_alpha_unit_acquisition_ledger",
            gacha.Sql);

        var equipmentGacha = Assert.Single(migrations, migration => migration.Version == 21);
        Assert.Equal("normal_gacha_prizes_and_player_equipments", equipmentGacha.Name);
        Assert.Contains("RENAME COLUMN draw_unit_ids_json TO draw_prizes_json", equipmentGacha.Sql);
        Assert.Contains("CREATE TABLE player_equipments", equipmentGacha.Sql);
        Assert.Contains("UNIQUE (user_id, auth_id)", equipmentGacha.Sql);
        Assert.Contains("CREATE TABLE player_deck_position_equipments", equipmentGacha.Sql);
        Assert.Contains(
            "REFERENCES player_deck_positions(user_id, deck_id, pos) ON DELETE CASCADE",
            equipmentGacha.Sql);
        Assert.Contains(
            "REFERENCES player_equipments(user_id, auth_id) ON DELETE RESTRICT",
            equipmentGacha.Sql);
        Assert.Contains("UNIQUE (user_id, deck_id, equipment_auth_id)", equipmentGacha.Sql);
        Assert.Contains("CREATE TABLE normal_gacha_alpha_prize_ledger", equipmentGacha.Sql);
        Assert.Contains("jsonb_build_object(", equipmentGacha.Sql);
        Assert.Contains("'prizeAcquisitions'", equipmentGacha.Sql);
        Assert.Contains("'poolRevision'", equipmentGacha.Sql);
        Assert.Contains("FROM normal_gacha_alpha_unit_acquisition_ledger", equipmentGacha.Sql);
        Assert.Contains("jsonb_typeof(draw_prizes_json) IS DISTINCT FROM 'array'", equipmentGacha.Sql);
        Assert.Contains("jsonb_array_length(draw_prizes_json) NOT IN (1, 10)", equipmentGacha.Sql);
        Assert.Contains("orders.draw_prizes_json -> ledger.draw_index", equipmentGacha.Sql);
        Assert.Contains("IS DISTINCT FROM to_jsonb(ledger.unit_id)", equipmentGacha.Sql);
        Assert.Contains(
            "Legacy normal gacha orders disagree with their acquisition ledger",
            equipmentGacha.Sql);
        Assert.Contains("UNIQUE (user_id, auth_id, equipment_id)", equipmentGacha.Sql);
        Assert.Contains(
            "REFERENCES player_equipments(user_id, auth_id, equipment_id)",
            equipmentGacha.Sql);

        var equipmentLock = Assert.Single(migrations, migration => migration.Version == 22);
        Assert.Equal("equipment_lock_local_rule", equipmentLock.Name);
        Assert.Contains("WHERE status NOT IN (0, 1)", equipmentLock.Sql);
        Assert.Contains(
            "Equipment lock local rule v1 cannot adopt unknown equipment status values",
            equipmentLock.Sql);
        Assert.Contains("CHECK (status IN (0, 1))", equipmentLock.Sql);

        var equipmentSale = Assert.Single(migrations, migration => migration.Version == 23);
        Assert.Equal("equipment_sale_local_rule", equipmentSale.Name);
        Assert.Contains("CREATE TABLE equipment_sale_orders", equipmentSale.Sql);
        Assert.Contains("rule_revision TEXT NOT NULL", equipmentSale.Sql);
        Assert.Contains("auth_ids_json JSONB NOT NULL", equipmentSale.Sql);
        Assert.Contains("ADD COLUMN sold_at TIMESTAMPTZ NULL", equipmentSale.Sql);
        Assert.Contains("ADD COLUMN sale_id UUID NULL", equipmentSale.Sql);
        Assert.Contains("ADD COLUMN sold_ordinary_coin BIGINT NULL", equipmentSale.Sql);
        Assert.Contains(
            "sold_at IS NOT NULL AND sale_id IS NOT NULL AND sold_ordinary_coin > 0",
            equipmentSale.Sql);
        Assert.Contains(
            "REFERENCES equipment_sale_orders(sale_id, user_id)",
            equipmentSale.Sql);
        Assert.Contains("WHERE sold_at IS NULL", equipmentSale.Sql);

        var gachaPoolRevision = Assert.Single(migrations, migration => migration.Version == 24);
        Assert.Equal("normal_gacha_pool_revision", gachaPoolRevision.Name);
        Assert.Contains("ALTER COLUMN pool_revision DROP DEFAULT", gachaPoolRevision.Sql);
        Assert.Contains("settlement_json::jsonb ->> 'poolRevision'", gachaPoolRevision.Sql);
        Assert.Contains("ADD COLUMN pool_revision TEXT", gachaPoolRevision.Sql);
        Assert.Contains(
            "UNIQUE (order_id, pool_revision)",
            gachaPoolRevision.Sql);
        Assert.Contains(
            "FOREIGN KEY (order_id, pool_revision)",
            gachaPoolRevision.Sql);

        var equipmentEnhancement = Assert.Single(
            migrations,
            migration => migration.Version == 33);
        Assert.Equal("equipment_enhancement_local_rule", equipmentEnhancement.Name);
        Assert.Contains("CREATE TABLE equipment_enhancement_orders", equipmentEnhancement.Sql);
        Assert.Contains("before_level INTEGER NOT NULL CHECK (before_level = 1)", equipmentEnhancement.Sql);
        Assert.Contains("after_level INTEGER NOT NULL CHECK (after_level = 2)", equipmentEnhancement.Sql);
        Assert.Contains("added_exp INTEGER NOT NULL CHECK (added_exp = 24)", equipmentEnhancement.Sql);
        Assert.Contains("ADD COLUMN consumed_at TIMESTAMPTZ NULL", equipmentEnhancement.Sql);

        var equipmentMaterialIdentity = Assert.Single(
            migrations,
            migration => migration.Version == 34);
        Assert.Equal(
            "equipment_enhancement_material_identity",
            equipmentMaterialIdentity.Name);
        Assert.Contains("ADD COLUMN material_auth_id INTEGER NULL", equipmentMaterialIdentity.Sql);
        Assert.Contains("ALTER COLUMN material_auth_id SET NOT NULL", equipmentMaterialIdentity.Sql);
        Assert.Contains(
            "material_auth_ids_json = jsonb_build_array(material_auth_id)",
            equipmentMaterialIdentity.Sql);
        Assert.Contains(
            "enhancement_id, user_id, material_auth_id",
            equipmentMaterialIdentity.Sql);
        Assert.Contains(
            "ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED",
            equipmentMaterialIdentity.Sql);
    }

    [Theory]
    [InlineData("PostgresPlayerAssetStore.cs")]
    [InlineData("PostgresBattleSettlementStore.cs")]
    [InlineData("PostgresExpeditionStore.cs")]
    [InlineData("NormalShopStore.cs")]
    [InlineData("PostgresNormalGachaAlphaStore.cs")]
    [InlineData("PostgresPlayerEquipmentStore.cs")]
    public void MigratedStoresContainNoRuntimeSchemaMutation(string fileName)
    {
        var source = File.ReadAllText(FindRepositoryFile(
            "src",
            "LostFlag.Server",
            "Storage",
            fileName));

        foreach (var schemaMutation in new[]
                 {
                     "CREATE TABLE",
                     "CREATE INDEX",
                     "ALTER TABLE",
                     "ALTER SEQUENCE",
                     "DROP TABLE",
                     "DROP INDEX"
                 })
        {
            Assert.DoesNotContain(
                schemaMutation,
                source,
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void EquipmentLockKeepsOperationAssetSessionAndMutationOrder()
    {
        var source = ReadStorageSource("PostgresPlayerEquipmentStore.cs");
        var lockFlow = source[source.IndexOf(
            "public async Task<PlayerEquipmentLockResult> SetLockAsync",
            StringComparison.Ordinal)..];
        var operationClaim = lockFlow.IndexOf(
            "PostgresPlayerOperationStore.ClaimAsync",
            StringComparison.Ordinal);
        var assetLock = lockFlow.IndexOf(
            "PostgresPlayerAssetLock.AcquireAsync",
            StringComparison.Ordinal);
        var sessionLock = lockFlow.IndexOf(
            "LockAuthorizedPlayerAsync",
            assetLock,
            StringComparison.Ordinal);
        var equipmentUpdate = lockFlow.IndexOf(
            "UpdateLockAsync",
            sessionLock,
            StringComparison.Ordinal);
        var operationComplete = lockFlow.IndexOf(
            "PostgresPlayerOperationStore.CompleteAsync",
            equipmentUpdate,
            StringComparison.Ordinal);
        var commit = lockFlow.IndexOf(
            "await transaction.CommitAsync",
            operationComplete,
            StringComparison.Ordinal);

        Assert.True(operationClaim >= 0 && operationClaim < assetLock);
        Assert.True(assetLock < sessionLock);
        Assert.True(sessionLock < equipmentUpdate);
        Assert.True(equipmentUpdate < operationComplete);
        Assert.True(operationComplete < commit);
        Assert.Contains("AND access_token = @access_token", source, StringComparison.Ordinal);
        Assert.Contains("AND session_id = @session_id", source, StringComparison.Ordinal);
        Assert.Contains("AND device_uuid = @device_uuid", source, StringComparison.Ordinal);
        Assert.Contains("FOR UPDATE;", source, StringComparison.Ordinal);
    }

    [Fact]
    public void EquipmentSaleKeepsOperationAssetSessionSettlementAndCommitOrder()
    {
        var source = ReadStorageSource("PostgresPlayerEquipmentStore.cs");
        var saleFlow = source[source.IndexOf(
            "public async Task<PlayerEquipmentSaleResult> SellAsync",
            StringComparison.Ordinal)..];
        var operationClaim = saleFlow.IndexOf(
            "PostgresPlayerOperationStore.ClaimAsync",
            StringComparison.Ordinal);
        var assetLock = saleFlow.IndexOf(
            "PostgresPlayerAssetLock.AcquireAsync",
            operationClaim,
            StringComparison.Ordinal);
        var sessionLock = saleFlow.IndexOf(
            "LockAuthorizedPlayerAsync",
            assetLock,
            StringComparison.Ordinal);
        var equipmentLock = saleFlow.IndexOf(
            "LockSaleEquipmentsAsync",
            sessionLock,
            StringComparison.Ordinal);
        var assetTransaction = saleFlow.IndexOf(
            "assetStore.TransactInTransactionAsync",
            equipmentLock,
            StringComparison.Ordinal);
        var saleOrder = saleFlow.IndexOf(
            "InsertSaleOrderAsync",
            assetTransaction,
            StringComparison.Ordinal);
        var softSale = saleFlow.IndexOf(
            "MarkSoldAsync",
            saleOrder,
            StringComparison.Ordinal);
        var operationComplete = saleFlow.IndexOf(
            "PostgresPlayerOperationStore.CompleteAsync",
            softSale,
            StringComparison.Ordinal);
        var commit = saleFlow.IndexOf(
            "await transaction.CommitAsync",
            operationComplete,
            StringComparison.Ordinal);

        Assert.True(operationClaim >= 0 && operationClaim < assetLock);
        Assert.True(assetLock < sessionLock);
        Assert.True(sessionLock < equipmentLock);
        Assert.True(equipmentLock < assetTransaction);
        Assert.True(assetTransaction < saleOrder);
        Assert.True(saleOrder < softSale);
        Assert.True(softSale < operationComplete);
        Assert.True(operationComplete < commit);
    }

    [Fact]
    public void EquipmentEnhancementKeepsOperationSessionMutationAndCommitOrder()
    {
        var source = ReadStorageSource("PostgresPlayerEquipmentStore.cs");
        var enhancementFlow = source[source.IndexOf(
            "public async Task<PlayerEquipmentEnhancementResult> EnhanceAsync",
            StringComparison.Ordinal)..];
        var operationClaim = enhancementFlow.IndexOf(
            "PostgresPlayerOperationStore.ClaimAsync",
            StringComparison.Ordinal);
        var assetLock = enhancementFlow.IndexOf(
            "PostgresPlayerAssetLock.AcquireAsync",
            operationClaim,
            StringComparison.Ordinal);
        var sessionLock = enhancementFlow.IndexOf(
            "LockAuthorizedPlayerAsync",
            assetLock,
            StringComparison.Ordinal);
        var equipmentLock = enhancementFlow.IndexOf(
            "LockEnhancementEquipmentsAsync",
            sessionLock,
            StringComparison.Ordinal);
        var targetUpdate = enhancementFlow.IndexOf(
            "UpdateEnhancementTargetAsync",
            equipmentLock,
            StringComparison.Ordinal);
        var enhancementOrder = enhancementFlow.IndexOf(
            "InsertEnhancementV2OrderAsync",
            targetUpdate,
            StringComparison.Ordinal);
        var materialLines = enhancementFlow.IndexOf(
            "InsertEnhancementV2MaterialsAsync",
            enhancementOrder,
            StringComparison.Ordinal);
        var materialConsumption = enhancementFlow.IndexOf(
            "MarkEnhancementMaterialsConsumedAsync",
            materialLines,
            StringComparison.Ordinal);
        var operationComplete = enhancementFlow.IndexOf(
            "PostgresPlayerOperationStore.CompleteAsync",
            materialConsumption,
            StringComparison.Ordinal);
        var commit = enhancementFlow.IndexOf(
            "await transaction.CommitAsync",
            operationComplete,
            StringComparison.Ordinal);

        Assert.True(operationClaim >= 0 && operationClaim < assetLock);
        Assert.True(assetLock < sessionLock);
        Assert.True(sessionLock < equipmentLock);
        Assert.True(equipmentLock < targetUpdate);
        Assert.True(targetUpdate < enhancementOrder);
        Assert.True(enhancementOrder < materialLines);
        Assert.True(materialLines < materialConsumption);
        Assert.True(materialConsumption < operationComplete);
        Assert.True(operationComplete < commit);
    }

    [Fact]
    public void DeckSaveSharesTheEquipmentMutationLockOrderAndFiltersDisposedInstances()
    {
        var source = ReadStorageSource("PostgresPlayerStore.cs");
        var deckSave = source[source.IndexOf(
            "public async Task<PlayerRecord?> ReplaceNormalDecksAsync",
            StringComparison.Ordinal)..];
        var assetLock = deckSave.IndexOf(
            "PostgresPlayerAssetLock.AcquireAsync",
            StringComparison.Ordinal);
        var playerLock = deckSave.IndexOf(
            "SELECT *",
            assetLock,
            StringComparison.Ordinal);
        var equipmentLock = deckSave.IndexOf(
            "LockActiveEquipmentsAsync",
            playerLock,
            StringComparison.Ordinal);
        var firstMutation = deckSave.IndexOf(
            "DELETE FROM player_deck_positions",
            equipmentLock,
            StringComparison.Ordinal);

        Assert.True(assetLock >= 0 && assetLock < playerLock);
        Assert.True(playerLock < equipmentLock);
        Assert.True(equipmentLock < firstMutation);
        Assert.Contains("AND sold_at IS NULL", deckSave, StringComparison.Ordinal);
        Assert.Contains("AND consumed_at IS NULL", deckSave, StringComparison.Ordinal);
        Assert.Contains(
            "INNER JOIN player_equipments AS equipment",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "AND equipment.sold_at IS NULL",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "AND equipment.consumed_at IS NULL",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ActiveEquipmentStoresFilterConsumedInstances()
    {
        foreach (var fileName in new[]
                 {
                     "PostgresPlayerEquipmentStore.cs",
                     "PostgresPlayerEquipmentWarehouseStore.cs",
                     "PostgresPlayerStore.cs",
                     "PostgresBattleSettlementStore.cs"
                 })
        {
            var source = ReadStorageSource(fileName);
            Assert.Contains("consumed_at IS NULL", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PlayerAssetSqlWritesExistOnlyInTheSharedStore()
    {
        var storageDirectory = Path.GetDirectoryName(FindRepositoryFile(
            "src",
            "LostFlag.Server",
            "Storage",
            "PostgresPlayerAssetStore.cs"))!;
        var writeStatements = new[]
        {
            "INSERT INTO player_asset_ledger",
            "INSERT INTO player_asset_balances",
            "UPDATE player_asset_balances",
            "DELETE FROM player_asset_balances"
        };
        var offenders = Directory
            .EnumerateFiles(storageDirectory, "*.cs", SearchOption.TopDirectoryOnly)
            .Where(path => !string.Equals(
                Path.GetFileName(path),
                "PostgresPlayerAssetStore.cs",
                StringComparison.Ordinal))
            .Where(path =>
            {
                var source = File.ReadAllText(path);
                return writeStatements.Any(statement => source.Contains(
                    statement,
                    StringComparison.OrdinalIgnoreCase));
            })
            .Select(Path.GetFileName)
            .OrderBy(fileName => fileName, StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(offenders);
    }

    private static string ReadStorageSource(string fileName) =>
        File.ReadAllText(FindRepositoryFile(
            "src",
            "LostFlag.Server",
            "Storage",
            fileName));

    private static string FindRepositoryFile(params string[] relativePath)
    {
        foreach (var startDirectory in new[]
                 {
                     Directory.GetCurrentDirectory(),
                     AppContext.BaseDirectory
                 })
        {
            for (DirectoryInfo? directory = new(startDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                var candidate = Path.Combine([directory.FullName, .. relativePath]);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new FileNotFoundException(
            "Could not find a migrated PostgreSQL Store source file from the test workspace.");
    }
}
