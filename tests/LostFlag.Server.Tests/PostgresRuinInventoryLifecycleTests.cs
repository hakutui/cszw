using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresRuinInventoryLifecycleTests
{
    private const int Unit = 201;
    private const int FirstSynonym = 11001;
    private const int SecondSynonym = 11002;

    [Fact]
    public async Task RepeatedRuinGrantsPreserveAcquisitionAndMonotonicUpdateTimesAcrossClocks()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreloadAsync(protocol, "/api");
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        PlayerAssetMutation[] grants =
        [
            new(PostgresRuinInventoryStore.SynonymAssortmentType, FirstSynonym, 1),
            new(PostgresRuinInventoryStore.SynonymWithSlotAssortmentType, SecondSynonym, 1),
            new(PostgresRuinInventoryStore.TreasureAssortmentType, 100001, 1),
            new(PostgresRuinInventoryStore.ArtifactModuleAssortmentType, 10101101, 1)
        ];
        var acquired = new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero);
        (string Table, string Key, long Id)[] rows =
        [
            ("player_synonyms", "synonym_id", FirstSynonym),
            ("player_synonyms", "synonym_id", SecondSynonym),
            ("player_treasures", "treasure_id", 100001),
            ("player_artifact_modules", "artifact_module_id", 10101101)
        ];
        foreach (var now in new[] { acquired, acquired.AddHours(-9), acquired.AddHours(2), acquired.AddHours(-7) })
        {
            await PostgresRuinInventoryStore.RecordGrantsAsync(
                connection, transaction, session.Id, grants, now, CancellationToken.None);
            foreach (var (table, key, id) in rows)
            {
                await using var command = new NpgsqlCommand(
                    $"SELECT got_at,updated_at FROM {table} WHERE user_id=@u AND {key}=@id;",
                    connection, transaction);
                command.Parameters.AddWithValue("u", session.Id);
                command.Parameters.AddWithValue("id", id);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(acquired, reader.GetFieldValue<DateTimeOffset>(0));
                Assert.Equal(now == acquired || now == acquired.AddHours(-9) ? acquired : acquired.AddHours(2),
                    reader.GetFieldValue<DateTimeOffset>(1));
                Assert.False(await reader.ReadAsync());
            }
        }
        await transaction.CommitAsync();
    }

    [Theory]
    [InlineData("/api", 1)]
    [InlineData("/api0000", 1)]
    [InlineData("/api", 2)]
    [InlineData("/api0000", 2)]
    [InlineData("/api", 3)]
    [InlineData("/api0000", 3)]
    [InlineData("/api", 4)]
    [InlineData("/api0000", 4)]
    public async Task NativeFourSlotSelectionAcceptsLockedZeroPlaceholdersWithoutUnlockingOrCharging(
        string prefix, int unlockedCount)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreloadAsync(protocol, prefix);
        await SeedUnit(scope, session, rank: 5);
        var catalog = factory.Services.GetRequiredService<RecoveredSynonymCatalog>();
        await Balance(scope, session, 2201, SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId,
            Enumerable.Range(1, unlockedCount).Sum(slot => catalog.Slot(slot).UnlockCost));
        await OwnSynonym(scope, session, FirstSynonym);
        for (var slot = 1; slot <= unlockedCount; slot++)
            Ok(protocol, session, await Post(protocol, session, prefix, "/unit/unlock_synonym_slot", Slot(slot), "open-" + slot));
        await Balance(scope, session, 2201, SynonymSlotGameSettingsProjectionPolicy.SlotLevelUpItemId,
            catalog.SlotLevel(2).Cost + catalog.SlotLevel(3).Cost);
        var upgraded = Ok(protocol, session, await Post(protocol, session, prefix,
            "/unit/level_up_synonym_slot", Slot(1, 3), "upgrade"));
        var before = await Balances(scope, session);
        var ledger = await LedgerCount(scope, session);
        var request = Equip((1, FirstSynonym), (2, 0), (3, 0), (4, 0));

        // Match the native four-row, headerless request captured on the device.
        var saved = Ok(protocol, session, await Post(protocol, session, prefix, "/unit/set_synonyms", request));
        AssertSlot(saved, 1, 3, FirstSynonym, catalog.SlotLevel(3).Strength);
        Assert.Equal(unlockedCount, FindUnit(saved)["synonyms"]!.AsArray().Count);
        Assert.Equal(Number(FindSlot(upgraded, 1), "max_hp"), Number(FindSlot(saved, 1), "max_hp"));
        Assert.Equal(Number(FindSlot(upgraded, 1), "attack"), Number(FindSlot(saved, 1), "attack"));
        await AssertPersistedUnit(scope, session, saved);
        Assert.True(JsonNode.DeepEquals(saved, Ok(protocol, session,
            await Post(protocol, session, Other(prefix), "/unit/set_synonyms", request))));
        AssertBalances(before, await Balances(scope, session));
        Assert.Equal(ledger, await LedgerCount(scope, session));

        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        var preload = Ok(protocol, session, await Post(protocol, session, prefix, "/user/preload", new()));
        AssertSlot(preload, 1, 3, FirstSynonym, catalog.SlotLevel(3).Strength);
        var clear = Equip((1, 0), (2, 0), (3, 0), (4, 0));
        var cleared = Ok(protocol, session, await Post(protocol, session, prefix, "/unit/set_synonyms", clear, "clear-four"));
        AssertSlot(cleared, 1, 3, 0, catalog.SlotLevel(3).Strength);
        Assert.Equal(unlockedCount, FindUnit(cleared)["synonyms"]!.AsArray().Count);
        await AssertPersistedUnit(scope, session, cleared);
        AssertBalances(before, await Balances(scope, session));
        Assert.Equal(ledger, await LedgerCount(scope, session));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeFourSlotSelectionStillRejectsLockedNonzeroDuplicateAndOutOfRangeRowsAtomically(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreloadAsync(protocol, prefix);
        await SeedUnit(scope, session);
        var catalog = factory.Services.GetRequiredService<RecoveredSynonymCatalog>();
        await Balance(scope, session, 2201, SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId, catalog.Slot(1).UnlockCost);
        await OwnSynonym(scope, session, FirstSynonym);
        var initial = Ok(protocol, session, await Post(protocol, session, prefix, "/unit/unlock_synonym_slot", Slot(1), "open-first"));
        var before = await Balances(scope, session);
        var ledger = await LedgerCount(scope, session);
        (JsonObject Request, string Error)[] invalid =
        [
            (Equip((1, FirstSynonym), (2, FirstSynonym), (3, 0), (4, 0)), "synonym_slot_locked"),
            (Equip((1, FirstSynonym), (2, 0), (2, 0), (4, 0)), "invalid_synonym_request"),
            (Equip((1, FirstSynonym), (2, 0), (3, 0), (5, 0)), "invalid_synonym_request"),
            (Equip((1, FirstSynonym), (2, 0), (3, 0), (0, 0)), "invalid_synonym_request"),
            (Equip((1, FirstSynonym), (1, 0), (3, 0), (4, 0)), "invalid_synonym_request"),
            (Equip((1, SecondSynonym), (2, 0), (3, 0), (4, 0)), "synonym_not_owned")
        ];
        for (var index = 0; index < invalid.Length; index++)
        {
            var request = invalid[index].Request;
            var operation = "invalid-four-" + index;
            Error(await Post(protocol, session, prefix, "/unit/set_synonyms", request, operation), invalid[index].Error);
            await AssertPersistedUnit(scope, session, initial);
            AssertBalances(before, await Balances(scope, session));
            Assert.Equal(ledger, await LedgerCount(scope, session));
            Assert.Equal(0, await ClaimCount(scope, session, operation));
        }
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task NativeSynonymTreasureGrantsSlotUnlockItemsForFirstAndRepeatedTitlesAndReplays(
        string prefix, bool alreadyOwned)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(ConfigureSynonymTreasure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreloadAsync(protocol, prefix);
        const int treasure = 100001;
        await Balance(scope, session, PostgresRuinInventoryStore.TreasureAssortmentType, treasure, 2);
        await Balance(scope, session, 2201, 21000001, 7);
        if (alreadyOwned)
            await OwnSynonym(scope, session, FirstSynonym, PostgresRuinInventoryStore.SynonymWithSlotAssortmentType);
        else
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_synonyms WHERE user_id=@user_id AND synonym_id=11001;", session.Id));
        var before = await Balances(scope, session);
        var ledgerBefore = await LedgerCount(scope, session);
        var request = new JsonObject { ["open_treasure_id"] = treasure, ["open_num"] = 2 };
        var opened = Ok(protocol, session, await Post(protocol, session, prefix, "/treasure/open", request, "synonym-open"));
        AssertCommonInventory(opened);
        AssertTreasureStock(opened, treasure, 0);
        await AssertTreasurePayouts(scope, session, opened,
            factory.Services.GetRequiredService<RecoveredTreasureCatalog>().Resolve(treasure), 2, before);
        // Two containers, two draws each, and three copies per draw. The native
        // combined 2602 row already presents the companion; no extra icon row.
        var rewards = opened["rewards"]!.AsArray();
        Assert.Equal(4, rewards.Count);
        Assert.All(rewards, row => Assert.Equal(2602, Number(row!, "any_type")));
        var after = await Balances(scope, session);
        Assert.Equal((alreadyOwned ? 1 : 0) + 12, after[(2602, FirstSynonym)]);
        Assert.Equal(19, after[(2201, 21000001)]);
        Assert.Equal(19, Number(Assert.Single(opened["user_items"]!.AsArray(), row => Number(row!, "item_id") == 21000001)!, "item_num"));
        Assert.Equal(ledgerBefore + 3, await LedgerCount(scope, session));
        Assert.Equal(12, await scope.ScalarAsync("SELECT SUM(delta) FROM player_asset_ledger " +
            "WHERE user_id=@user_id AND source_kind='treasure-open' AND assortment_type=2201 AND asset_id=21000001;", session.Id));
        Assert.True(JsonNode.DeepEquals(opened, Ok(protocol, session,
            await Post(protocol, session, Other(prefix), "/treasure/open", request, "synonym-open"))));
        AssertBalances(after, await Balances(scope, session));
        Assert.Equal(ledgerBefore + 3, await LedgerCount(scope, session));
        Assert.Equal(1, await ClaimCount(scope, session, "synonym-open"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SlotUnlockItemOverflowRollsBackTreasureStockTitleLedgerAndClaim(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(ConfigureSynonymTreasure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreloadAsync(protocol, prefix);
        const int treasure = 100001;
        await Balance(scope, session, PostgresRuinInventoryStore.TreasureAssortmentType, treasure, 2);
        await Balance(scope, session, 2201, 21000001, long.MaxValue);
        var before = await Balances(scope, session);
        var ledger = await LedgerCount(scope, session);
        var synonyms = await scope.ScalarAsync("SELECT COUNT(*) FROM player_synonyms WHERE user_id=@user_id;", session.Id);
        var request = new JsonObject { ["open_treasure_id"] = treasure, ["open_num"] = 2 };
        Error(await Post(protocol, session, prefix, "/treasure/open", request, "synonym-overflow"), "inventory_asset_limit");
        AssertBalances(before, await Balances(scope, session));
        Assert.Equal(ledger, await LedgerCount(scope, session));
        Assert.Equal(synonyms, await scope.ScalarAsync("SELECT COUNT(*) FROM player_synonyms WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await ClaimCount(scope, session, "synonym-overflow"));

        await Balance(scope, session, 2201, 21000001, 0);
        before = await Balances(scope, session);
        var retried = Ok(protocol, session, await Post(protocol, session, prefix, "/treasure/open", request, "synonym-overflow"));
        await AssertTreasurePayouts(scope, session, retried,
            factory.Services.GetRequiredService<RecoveredTreasureCatalog>().Resolve(treasure), 2, before);
        AssertTreasureStock(retried, treasure, 0);
        Assert.Equal(12, (await Balances(scope, session))[(2201, 21000001)]);
        Assert.Equal(1, await ClaimCount(scope, session, "synonym-overflow"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeTreasureRetryWithoutAnOperationIdDoesNotConsumeOrDrawAgain(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreloadAsync(protocol, prefix);
        await Balance(scope, session, PostgresRuinInventoryStore.TreasureAssortmentType, 245201, 5);
        var body = new JsonObject { ["open_treasure_id"] = 245201, ["open_num"] = 2 };
        var first = Ok(protocol, session, await protocol.PostEncryptedAsync(prefix + "/treasure/open",
            session.Key, body, session.UserId, session.Token, session.SessionId));
        var after = await Balances(scope, session);
        Assert.Equal(3, after[(PostgresRuinInventoryStore.TreasureAssortmentType, 245201)]);
        var ledger = await LedgerCount(scope, session);
        var retry = Ok(protocol, session, await protocol.PostEncryptedAsync(prefix + "/treasure/open",
            session.Key, body, session.UserId, session.Token, session.SessionId));
        Assert.True(JsonNode.DeepEquals(first, retry));
        AssertBalances(after, await Balances(scope, session));
        Assert.Equal(ledger, await LedgerCount(scope, session));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='inventory/treasure_open' AND state='completed';", session.Id));
    }

    [Theory]
    [InlineData("/api", 100001)]
    [InlineData("/api0000", 100001)]
    [InlineData("/api", 100003)]
    [InlineData("/api0000", 100003)]
    public async Task NativeTreasureOpeningPersistsCatalogPayoutsZeroStockAndReplayAfterRelogin(
        string prefix, int treasure)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject first;
        Dictionary<(int Type, long Id), long> after;
        long ledgerCount;
        var request = new JsonObject { ["open_treasure_id"] = treasure, ["open_num"] = 2 };
        using (var factory = scope.Factory(Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await LoginAndPreloadAsync(protocol, prefix);
            await Balance(scope, session, PostgresRuinInventoryStore.TreasureAssortmentType, treasure, 2);
            var before = await Balances(scope, session);
            first = Ok(protocol, session, await Post(protocol, session, prefix, "/treasure/open", request, "open-all"));
            AssertCommonInventory(first);
            AssertTreasureStock(first, treasure, 0);
            await AssertTreasurePayouts(scope, session, first,
                factory.Services.GetRequiredService<RecoveredTreasureCatalog>().Resolve(treasure), 2, before);
            after = await Balances(scope, session);
            ledgerCount = await LedgerCount(scope, session);
            Assert.True(JsonNode.DeepEquals(first, Ok(protocol, session,
                await Post(protocol, session, Other(prefix), "/treasure/open", request, "open-all"))));
            AssertBalances(after, await Balances(scope, session));
            Assert.Equal(ledgerCount, await LedgerCount(scope, session));
        }

        using (var factory = scope.Factory(Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            var listed = Ok(protocol, session, await Post(protocol, session, prefix, "/treasure/list", new()));
            Assert.DoesNotContain(listed["user_treasures"]!.AsArray(), row =>
                Number(row!, "treasure_id") == treasure && Number(row!, "item_num") > 0);
            Assert.True(JsonNode.DeepEquals(first, Ok(protocol, session,
                await Post(protocol, session, prefix, "/treasure/open", request, "open-all"))));
            AssertBalances(after, await Balances(scope, session));
            Assert.Equal(ledgerCount, await LedgerCount(scope, session));
            Assert.Equal(1, await ClaimCount(scope, session, "open-all"));
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task InsufficientTreasureOpeningRollsBackRewardsLedgerAndClaimAndCanRetry(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreloadAsync(protocol, prefix);
        const int treasure = 100001;
        await Balance(scope, session, PostgresRuinInventoryStore.TreasureAssortmentType, treasure, 1);
        var before = await Balances(scope, session);
        var ledgerCount = await LedgerCount(scope, session);
        var synonymCount = await scope.ScalarAsync("SELECT COUNT(*) FROM player_synonyms WHERE user_id=@user_id;", session.Id);
        var request = new JsonObject { ["open_treasure_id"] = treasure, ["open_num"] = 2 };
        Error(await Post(protocol, session, prefix, "/treasure/open", request, "retry-open"), "inventory_insufficient");
        AssertBalances(before, await Balances(scope, session));
        Assert.Equal(ledgerCount, await LedgerCount(scope, session));
        Assert.Equal(synonymCount, await scope.ScalarAsync("SELECT COUNT(*) FROM player_synonyms WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await ClaimCount(scope, session, "retry-open"));

        await Balance(scope, session, PostgresRuinInventoryStore.TreasureAssortmentType, treasure, 2);
        before = await Balances(scope, session);
        var opened = Ok(protocol, session, await Post(protocol, session, prefix, "/treasure/open", request, "retry-open"));
        AssertCommonInventory(opened);
        AssertTreasureStock(opened, treasure, 0);
        await AssertTreasurePayouts(scope, session, opened,
            factory.Services.GetRequiredService<RecoveredTreasureCatalog>().Resolve(treasure), 2, before);
        Assert.Equal(1, await ClaimCount(scope, session, "retry-open"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeSynonymLifecycleSyncsUnitCostsEquipmentClearReplayAndRelogin(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject equipped;
        JsonObject rerolled;
        Dictionary<(int Type, long Id), long> after;
        long ledgerCount;
        var equipRequest = Equip((1, FirstSynonym), (2, SecondSynonym));
        var rerollRequest = Slot(1);
        using (var factory = scope.Factory(Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await LoginAndPreloadAsync(protocol, prefix);
            await SeedUnit(scope, session, rank: 5);
            var catalog = factory.Services.GetRequiredService<RecoveredSynonymCatalog>();
            await Balance(scope, session, 2201, SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId,
                catalog.Slot(1).UnlockCost + catalog.Slot(2).UnlockCost);
            await Balance(scope, session, 2201, SynonymSlotGameSettingsProjectionPolicy.SlotLevelUpItemId,
                catalog.SlotLevel(2).Cost + catalog.SlotLevel(3).Cost + catalog.Slot(1).RerollCost);
            await OwnSynonym(scope, session, FirstSynonym);
            await OwnSynonym(scope, session, SecondSynonym, PostgresRuinInventoryStore.SynonymWithSlotAssortmentType);

            var unlocked = await Mutate("unlock_synonym_slot", Slot(1), "unlock-first");
            AssertSlot(unlocked, 1, 1, 0, catalog.SlotLevel(1).Strength);
            AssertItemStock(unlocked, SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId, catalog.Slot(2).UnlockCost);
            unlocked = await Mutate("unlock_synonym_slot", Slot(2), "unlock-second");
            AssertSlot(unlocked, 2, 1, 0, catalog.SlotLevel(1).Strength);
            AssertItemStock(unlocked, SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId, 0);
            var upgraded = await Mutate("level_up_synonym_slot", Slot(1, 3), "upgrade-three");
            AssertSlot(upgraded, 1, 3, 0, catalog.SlotLevel(3).Strength);
            AssertItemStock(upgraded, SynonymSlotGameSettingsProjectionPolicy.SlotLevelUpItemId, catalog.Slot(1).RerollCost);
            rerolled = await Mutate("reroll_synonym_slot", rerollRequest, "reroll-first");
            AssertSlot(rerolled, 1, 3, 0, catalog.SlotLevel(3).Strength);
            Assert.True(JsonNode.DeepEquals(FindSlot(upgraded, 2), FindSlot(rerolled, 2)));
            AssertItemStock(rerolled, SynonymSlotGameSettingsProjectionPolicy.SlotRerollItemId, 0);
            equipped = await Mutate("set_synonyms", equipRequest, "equip-both");
            AssertSlot(equipped, 1, 3, FirstSynonym, catalog.SlotLevel(3).Strength);
            AssertSlot(equipped, 2, 1, SecondSynonym, catalog.SlotLevel(1).Strength);
            Assert.True(JsonNode.DeepEquals(FindSlot(rerolled, 1)!["max_hp"], FindSlot(equipped, 1)!["max_hp"]));
            Assert.True(JsonNode.DeepEquals(FindSlot(rerolled, 1)!["attack"], FindSlot(equipped, 1)!["attack"]));
            after = await Balances(scope, session);
            Assert.Equal(1, after[(PostgresRuinInventoryStore.SynonymAssortmentType, FirstSynonym)]);
            Assert.Equal(1, after[(PostgresRuinInventoryStore.SynonymWithSlotAssortmentType, SecondSynonym)]);
            ledgerCount = await LedgerCount(scope, session);

            async Task<JsonObject> Mutate(string route, JsonObject request, string operation)
            {
                var body = Ok(protocol, session, await Post(protocol, session, prefix, "/unit/" + route, request, operation));
                AssertCommonInventory(body);
                await AssertPersistedUnit(scope, session, body);
                var balances = await Balances(scope, session);
                var ledger = await LedgerCount(scope, session);
                Assert.True(JsonNode.DeepEquals(body, Ok(protocol, session,
                    await Post(protocol, session, Other(prefix), "/unit/" + route, request, operation))));
                AssertBalances(balances, await Balances(scope, session));
                Assert.Equal(ledger, await LedgerCount(scope, session));
                return body;
            }
        }

        using (var factory = scope.Factory(Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            var preload = Ok(protocol, session, await Post(protocol, session, prefix, "/user/preload", new()));
            AssertCommonInventory(preload);
            Assert.True(JsonNode.DeepEquals(FindUnit(equipped)["synonyms"], FindUnit(preload)["synonyms"]));
            await AssertPersistedUnit(scope, session, preload);
            Assert.True(JsonNode.DeepEquals(rerolled, Ok(protocol, session,
                await Post(protocol, session, prefix, "/unit/reroll_synonym_slot", rerollRequest, "reroll-first"))));
            Assert.True(JsonNode.DeepEquals(equipped, Ok(protocol, session,
                await Post(protocol, session, prefix, "/unit/set_synonyms", equipRequest, "equip-both"))));
            await AssertPersistedUnit(scope, session, equipped);
            AssertBalances(after, await Balances(scope, session));
            var clearRequest = Equip((1, 0), (2, 0));
            var cleared = Ok(protocol, session, await Post(protocol, session, prefix, "/unit/set_synonyms", clearRequest, "clear-both"));
            AssertCommonInventory(cleared);
            AssertSlot(cleared, 1, 3, 0, Number(FindSlot(equipped, 1), "max_hp") + Number(FindSlot(equipped, 1), "attack"));
            AssertSlot(cleared, 2, 1, 0, Number(FindSlot(equipped, 2), "max_hp") + Number(FindSlot(equipped, 2), "attack"));
            Assert.Equal(FindUnit(equipped)["synonym_max_hp"]!.ToString(), FindUnit(cleared)["synonym_max_hp"]!.ToString());
            Assert.Equal(FindUnit(equipped)["synonym_attack"]!.ToString(), FindUnit(cleared)["synonym_attack"]!.ToString());
            await AssertPersistedUnit(scope, session, cleared);
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            preload = Ok(protocol, session, await Post(protocol, session, prefix, "/user/preload", new()));
            Assert.True(JsonNode.DeepEquals(FindUnit(cleared)["synonyms"], FindUnit(preload)["synonyms"]));
            await AssertPersistedUnit(scope, session, preload);
            Assert.True(JsonNode.DeepEquals(cleared, Ok(protocol, session,
                await Post(protocol, session, Other(prefix), "/unit/set_synonyms", clearRequest, "clear-both"))));
            AssertBalances(after, await Balances(scope, session));
            Assert.Equal(ledgerCount, await LedgerCount(scope, session));
        }
    }

    [Theory]
    [InlineData("/api", "unlock_synonym_slot")]
    [InlineData("/api0000", "unlock_synonym_slot")]
    [InlineData("/api", "level_up_synonym_slot")]
    [InlineData("/api0000", "level_up_synonym_slot")]
    [InlineData("/api", "reroll_synonym_slot")]
    [InlineData("/api0000", "reroll_synonym_slot")]
    public async Task InsufficientSynonymCostPreservesUnitLedgerAndClaimAndCanRetry(string prefix, string route)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreloadAsync(protocol, prefix);
        await SeedUnit(scope, session, rank: route == "level_up_synonym_slot" ? 5 : null);
        if (route == "level_up_synonym_slot")
        {
            await Balance(scope, session, 2201, UnitRankUpCatalog.CommonMaterialItemId, 0);
        }
        var catalog = factory.Services.GetRequiredService<RecoveredSynonymCatalog>();
        if (route != "unlock_synonym_slot")
        {
            await Balance(scope, session, 2201, SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId, catalog.Slot(1).UnlockCost);
            Ok(protocol, session, await Post(protocol, session, prefix, "/unit/unlock_synonym_slot", Slot(1), "setup-slot"));
        }
        var (item, cost) = route switch
        {
            "unlock_synonym_slot" => (SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId, catalog.Slot(1).UnlockCost),
            "level_up_synonym_slot" => (SynonymSlotGameSettingsProjectionPolicy.SlotLevelUpItemId, catalog.SlotLevel(2).Cost + catalog.SlotLevel(3).Cost),
            _ => (SynonymSlotGameSettingsProjectionPolicy.SlotRerollItemId, catalog.Slot(1).RerollCost)
        };
        await Balance(scope, session, 2201, item, cost - 1);
        var before = await Balances(scope, session);
        var unitBefore = Ok(protocol, session, await Post(protocol, session, prefix, "/user/preload", new()));
        var ledgerCount = await LedgerCount(scope, session);
        var request = Slot(1, route == "level_up_synonym_slot" ? 3 : null);
        Error(await Post(protocol, session, prefix, "/unit/" + route, request, "retry-slot"), "inventory_insufficient");
        AssertBalances(before, await Balances(scope, session));
        await AssertPersistedUnit(scope, session, unitBefore);
        Assert.Equal(ledgerCount, await LedgerCount(scope, session));
        Assert.Equal(0, await ClaimCount(scope, session, "retry-slot"));
        await Balance(scope, session, 2201, item, cost);
        var completed = Ok(protocol, session, await Post(protocol, session, prefix, "/unit/" + route, request, "retry-slot"));
        AssertCommonInventory(completed);
        AssertItemStock(completed, item, 0);
        var level = route == "level_up_synonym_slot" ? 3 : 1;
        AssertSlot(completed, 1, level, 0, catalog.SlotLevel(level).Strength);
        await AssertPersistedUnit(scope, session, completed);
        var after = await Balances(scope, session);
        ledgerCount = await LedgerCount(scope, session);
        Assert.True(JsonNode.DeepEquals(completed, Ok(protocol, session,
            await Post(protocol, session, Other(prefix), "/unit/" + route, request, "retry-slot"))));
        AssertBalances(after, await Balances(scope, session));
        Assert.Equal(ledgerCount, await LedgerCount(scope, session));
        Assert.Equal(1, await ClaimCount(scope, session, "retry-slot"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeSynonymEquipmentRejectsUnownedSecondRowWithoutPartialWrite(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreloadAsync(protocol, prefix);
        await SeedUnit(scope, session);
        var catalog = factory.Services.GetRequiredService<RecoveredSynonymCatalog>();
        await Balance(scope, session, 2201, SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId,
            catalog.Slot(1).UnlockCost + catalog.Slot(2).UnlockCost);
        await OwnSynonym(scope, session, FirstSynonym);
        Ok(protocol, session, await Post(protocol, session, prefix, "/unit/unlock_synonym_slot", Slot(1), "setup-first"));
        var beforeUnit = Ok(protocol, session, await Post(protocol, session, prefix, "/unit/unlock_synonym_slot", Slot(2), "setup-second"));
        var before = await Balances(scope, session);
        var ledgerCount = await LedgerCount(scope, session);
        var request = Equip((1, FirstSynonym), (2, SecondSynonym));
        Error(await Post(protocol, session, prefix, "/unit/set_synonyms", request, "retry-equip"), "synonym_not_owned");
        AssertBalances(before, await Balances(scope, session));
        await AssertPersistedUnit(scope, session, beforeUnit);
        Assert.Equal(ledgerCount, await LedgerCount(scope, session));
        Assert.Equal(0, await ClaimCount(scope, session, "retry-equip"));
        await OwnSynonym(scope, session, SecondSynonym, PostgresRuinInventoryStore.SynonymWithSlotAssortmentType);
        before = await Balances(scope, session);
        var equipped = Ok(protocol, session, await Post(protocol, session, prefix, "/unit/set_synonyms", request, "retry-equip"));
        AssertCommonInventory(equipped);
        AssertSlot(equipped, 1, 1, FirstSynonym, catalog.SlotLevel(1).Strength);
        AssertSlot(equipped, 2, 1, SecondSynonym, catalog.SlotLevel(1).Strength);
        await AssertPersistedUnit(scope, session, equipped);
        AssertBalances(before, await Balances(scope, session));
        Assert.Equal(ledgerCount, await LedgerCount(scope, session));
        Assert.Equal(1, await ClaimCount(scope, session, "retry-equip"));
    }

    private static async Task AssertTreasurePayouts(MercenarySupportTestScope scope, SupportTestSession session,
        JsonObject body, TreasureDefinition definition, int count, Dictionary<(int Type, long Id), long> before)
    {
        var elements = body["reward_treasure_element_ids"]!.AsArray();
        Assert.Equal(count * definition.PickNum, elements.Count);
        var contents = definition.Contents.ToDictionary(element => element.Id);
        var expected = elements.SelectMany(node => contents[int.Parse(node!.GetValue<string>(), CultureInfo.InvariantCulture)].Payouts)
            .GroupBy(payout => (Type: payout.AssortmentType, Id: payout.AssetId))
            .ToDictionary(group => group.Key, group => group.Sum(payout => payout.Delta));
        var rewards = body["rewards"]!.AsArray();
        TreasureOpenRewardContractAssertions.AssertNativePairing(body, definition);
        var actual = rewards.GroupBy(row => ((int)Number(row!, "any_type"), Number(row!, "any_id")))
            .ToDictionary(group => group.Key, group => group.Sum(row => Number(row!, "any_num")));
        AssertBalances(expected, actual);
        foreach (var reward in rewards)
        {
            Assert.Equal(Number(reward!, "any_num"), Number(reward!, "added_num"));
            Assert.Equal(0, Number(reward!, "posted_num"));
            Assert.Equal(0, Number(reward!, "discarded_num"));
        }
        var after = new Dictionary<(int Type, long Id), long>(before);
        after[(PostgresRuinInventoryStore.TreasureAssortmentType, definition.Id)] -= count;
        foreach (var (key, amount) in expected)
            after[key] = after.GetValueOrDefault(key) + amount;
        // Compare native reward rows above unchanged. Only the persisted asset
        // mutations expand 2602 into the matching number of slot unlock items.
        var unlockItems = expected.Where(pair => pair.Key.Type == PostgresRuinInventoryStore.SynonymWithSlotAssortmentType)
            .Sum(pair => pair.Value);
        if (unlockItems > 0)
        {
            var key = (Type: 2201, Id: (long)SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId);
            after[key] = after.GetValueOrDefault(key) + unlockItems;
        }
        AssertBalances(after, await Balances(scope, session));
        foreach (var (key, _) in expected.Where(pair => pair.Key.Type is 2601 or 2602))
        {
            var synonym = Assert.Single(body["user_synonyms"]!.AsArray(), row => Number(row!, "synonym_id") == key.Id)!;
            Assert.Equal("1", synonym["status"]!.GetValue<string>());
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_synonyms " +
                $"WHERE user_id=@user_id AND synonym_id={key.Id};", session.Id));
        }
    }

    private static async Task AssertPersistedUnit(MercenarySupportTestScope scope, SupportTestSession session, JsonObject body)
    {
        var unit = FindUnit(body);
        var rows = unit["synonyms"]!.AsArray();
        var expected = rows.Select(row => new PlayerUnitSynonymSlot((int)Number(row!, "slot"), (int)Number(row!, "level"),
            (int)Number(row!, "synonym_id"), (int)Number(row!, "max_hp"), (int)Number(row!, "attack"))).ToArray();
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT slot,level,synonym_id,max_hp,attack FROM player_unit_synonym_slots " +
            "WHERE user_id=@user AND unit_id=@unit ORDER BY slot;", connection);
        command.Parameters.AddWithValue("user", session.Id);
        command.Parameters.AddWithValue("unit", Unit);
        var actual = new List<PlayerUnitSynonymSlot>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                actual.Add(new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4)));
        Assert.Equal(expected, actual.ToArray());
        Assert.Equal(expected.Sum(slot => slot.MaxHp), Number(unit, "synonym_max_hp"));
        Assert.Equal(expected.Sum(slot => slot.Attack), Number(unit, "synonym_attack"));
        Assert.Equal(Number(unit, "synonym_max_hp"), await scope.ScalarAsync(
            $"SELECT synonym_max_hp FROM player_units WHERE user_id=@user_id AND unit_id={Unit};", session.Id));
        Assert.Equal(Number(unit, "synonym_attack"), await scope.ScalarAsync(
            $"SELECT synonym_attack FROM player_units WHERE user_id=@user_id AND unit_id={Unit};", session.Id));
    }

    private static JsonObject FindUnit(JsonObject body) => Assert.Single(body["user_units"]!.AsArray(),
        row => Number(row!, "unit_id") == Unit)!.AsObject();

    private static JsonObject FindSlot(JsonObject body, int slot) => Assert.Single(FindUnit(body)["synonyms"]!.AsArray(),
        row => Number(row!, "slot") == slot)!.AsObject();

    private static void AssertSlot(JsonObject body, int slot, int level, int synonym, long strength)
    {
        var row = FindSlot(body, slot);
        Assert.Equal(level, Number(row, "level"));
        Assert.Equal(synonym, Number(row, "synonym_id"));
        var hp = Number(row, "max_hp");
        var attack = Number(row, "attack");
        Assert.InRange(hp, 0, strength);
        Assert.InRange(attack, 0, strength);
        Assert.Equal(strength, hp + attack);
    }

    private static void AssertCommonInventory(JsonObject body)
    {
        foreach (var field in new[] { "user_items", "user_synonyms", "user_treasures", "user_artifact_modules" })
            Assert.IsType<JsonArray>(body[field]);
        foreach (var synonym in body["user_synonyms"]!.AsArray())
            Assert.Equal("1", synonym!["status"]!.GetValue<string>());
        Assert.IsType<JsonObject>(body["user_ruin_status"]);
        Assert.True(Number(body["user_ruin_status"]!, "ruin_point") >= 0);
    }

    private static void AssertItemStock(JsonObject body, long item, long amount) =>
        Assert.Equal(amount, Number(Assert.Single(body["user_items"]!.AsArray(), row => Number(row!, "item_id") == item)!, "item_num"));

    private static void AssertTreasureStock(JsonObject body, long treasure, long amount) =>
        Assert.Equal(amount, Number(Assert.Single(body["user_treasures"]!.AsArray(), row => Number(row!, "treasure_id") == treasure)!, "item_num"));

    private static void AssertBalances(Dictionary<(int Type, long Id), long> expected, Dictionary<(int Type, long Id), long> actual) =>
        Assert.Equal(expected.OrderBy(pair => pair.Key.Type).ThenBy(pair => pair.Key.Id).ToArray(),
            actual.OrderBy(pair => pair.Key.Type).ThenBy(pair => pair.Key.Id).ToArray());

    private static async Task<Dictionary<(int Type, long Id), long>> Balances(MercenarySupportTestScope scope, SupportTestSession session)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT assortment_type,asset_id,amount FROM player_asset_balances WHERE user_id=@user;", connection);
        command.Parameters.AddWithValue("user", session.Id);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new Dictionary<(int Type, long Id), long>();
        while (await reader.ReadAsync())
            result.Add((reader.GetInt32(0), reader.GetInt64(1)), reader.GetInt64(2));
        return result;
    }

    private static Task Balance(MercenarySupportTestScope scope, SupportTestSession session, int type, long id, long amount) =>
        scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) " +
            $"VALUES(@user_id,{type},{id},{amount}) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;", session.Id);

    private static async Task SeedUnit(MercenarySupportTestScope scope, SupportTestSession session, int? rank = null)
    {
        await scope.ExecuteAsync($"INSERT INTO player_units(user_id,unit_id) VALUES(@user_id,{Unit}) ON CONFLICT DO NOTHING;", session.Id);
        if (rank is not null)
        {
            await scope.ExecuteAsync($"UPDATE player_units SET unit_rank={rank.Value} WHERE user_id=@user_id AND unit_id={Unit};", session.Id);
        }
    }

    private static async Task OwnSynonym(MercenarySupportTestScope scope, SupportTestSession session, int synonym,
        int type = PostgresRuinInventoryStore.SynonymAssortmentType)
    {
        await Balance(scope, session, type, synonym, 1);
        // Exercise legacy stored status 0: an owned synonym must still project as obtained (1).
        await scope.ExecuteAsync("INSERT INTO player_synonyms(user_id,synonym_id,status,got_at,updated_at) " +
            $"VALUES(@user_id,{synonym},0,'2026-01-01Z','2026-01-01Z') ON CONFLICT DO NOTHING;", session.Id);
    }

    private static Task<long> LedgerCount(MercenarySupportTestScope scope, SupportTestSession session) =>
        scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);

    private static Task<long> ClaimCount(MercenarySupportTestScope scope, SupportTestSession session, string operation) =>
        scope.ScalarAsync($"SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='{operation}' AND route LIKE 'inventory/%';", session.Id);

    private static JsonObject Slot(int slot, int? level = null)
    {
        var body = new JsonObject { ["unit_id"] = Unit, ["slot"] = slot };
        if (level is not null) body["level"] = level.Value;
        return body;
    }

    private static JsonObject Equip(params (int Slot, int Synonym)[] slots) => new()
    {
        ["unit_id"] = Unit,
        // Native SetSynonymsRequestData uses synonyms, not the former server-only alias.
        ["synonyms"] = new JsonArray(slots.Select(slot => (JsonNode?)new JsonObject
            { ["slot"] = slot.Slot, ["synonym_id"] = slot.Synonym }).ToArray())
    };

    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient protocol, SupportTestSession session,
        string prefix, string route, JsonObject body, string? operation = null) =>
        protocol.PostEncryptedAsync(prefix + route, session.Key, body.DeepClone().AsObject(),
            session.UserId, session.Token, session.SessionId, operationId: operation);

    private static JsonObject Ok(ProtocolTestClient protocol, SupportTestSession session, ProtocolHttpResponse response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return protocol.DecryptResponseBody(response, session.Key);
    }

    private static void Error(ProtocolHttpResponse response, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, response.Envelope["error"]!["code"]!.GetValue<string>());
    }

    private static long Number(JsonNode row, string field) => long.Parse(row[field]!.GetValue<string>(), CultureInfo.InvariantCulture);

    private static string Other(string prefix) => prefix == "/api" ? "/api0000" : "/api";

    private static async Task<SupportTestSession> LoginAndPreloadAsync(ProtocolTestClient protocol, string prefix)
    {
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        // Materialize the normal login/preload inventory before taking transaction snapshots.
        Ok(protocol, session, await Post(protocol, session, prefix, "/user/preload", new()));
        return session;
    }

    private static void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("Ruin:EnableExploration", "true");
        builder.UseSetting("LostFlag:CompatibilityServerTime", "2030-05-06T03:00:00+00:00");
    }

    private static void ConfigureSynonymTreasure(IWebHostBuilder builder)
    {
        Configure(builder);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<RecoveredTreasureCatalog>();
            // One positive-weight element makes every draw deterministic while
            // exercising the real catalog expansion and treasure open route.
            services.AddSingleton(new RecoveredTreasureCatalog(JsonNode.Parse("""
                {
                  "treasures": [{"id":"100001","name":"Synonym test treasure","treasure_element_group_id":"100001",
                    "pick_num":"2","treasure_importance_group_id":"100001","rarity":"3"}],
                  "elements": [{"id":"10000101","treasure_element_group_id":"100001","element_type":"2602",
                    "element_id":"11001","element_num":"3","weight":"1","treasure_importance":"1"}],
                  "importances": [{"id":"1","treasure_importance_group_id":"100001"}],
                  "assortments": []
                }
                """)!.AsObject()));
        });
    }
}
