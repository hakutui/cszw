using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRuinExplorationTests
{
    [Theory]
    [InlineData("/api", 0)]
    [InlineData("/api0000", 0)]
    [InlineData("/api", 3)]
    [InlineData("/api0000", 3)]
    [InlineData("/api", 200)]
    [InlineData("/api0000", 200)]
    [InlineData("/api", 250)]
    [InlineData("/api0000", 250)]
    public async Task RuinWinAndReturnToHistoricalEventPreserveRealStamina(string prefix, int stamina)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(builder =>
        {
            clock.Configure(builder);
            builder.UseSetting("LostFlag:CompatibilityServerTime", "2020-05-06T03:00:00Z");
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableRuin", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", "2030-05-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EndsAtUtc", "2030-06-01T00:00:00Z");
            builder.UseSetting("Events:EnablePublishedEvents", "true");
            builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
            builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
            builder.UseSetting("Events:ScheduleTime", "2030-05-06T03:00:00Z");
            builder.UseSetting("Events:Definitions:0:EventTopGroupId", "101");
            builder.UseSetting("Events:Definitions:0:EventGroupId", "1");
            builder.UseSetting("Events:Definitions:0:Key", "sword-slave-light");
            builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
            builder.UseSetting("Events:Definitions:0:StartsAt", "2030-05-01T00:00:00Z");
            builder.UseSetting("Events:Definitions:0:EndsAt", "2030-06-01T00:00:00Z");
            builder.UseSetting("Events:Definitions:0:Enabled", "true");
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        await scope.ExecuteAsync($"INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at) VALUES(@user_id,200,{stamina},0,'2030-05-06T03:00:00Z') ON CONFLICT(user_id) DO UPDATE SET max_stamina=200,current_stamina={stamina},reserved_stamina=0,updated_at='2030-05-06T03:00:00Z';", session.Id);
        async Task Check(ProtocolHttpResponse response, bool ruin)
        {
            var body = Ok(protocol, session, response);
            var status = Assert.IsType<JsonObject>(body["user_status"]);
            Assert.Equal(stamina.ToString(CultureInfo.InvariantCulture), status["stamina"]!.ToString());
            Assert.Equal("200", status["max_stamina"]!.ToString());
            var now = DateTime.ParseExact(response.Envelope["header"]!["server_time"]!.ToString(), ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture);
            Assert.True(ruin ? now.Year == 2030 : now.Year < 2022);
            var full = DateTime.ParseExact(status["stamina_full_recovery_time"]!.ToString(), ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture);
            Assert.Equal(StaminaNaturalRecoveryPolicy.SecondsUntilFull(stamina, 200, 0), (long)(full - now).TotalSeconds);
            Assert.Equal(stamina, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id));
        }
        await Check(await Post(protocol, prefix, session, "top"), true);
        await Check(await Post(protocol, prefix, session, "battle_start", StartBody(gear)), true);
        var finish = new JsonObject { ["battle_result_type"] = 1 };
        await Check(await Post(protocol, prefix, session, "battle_finish", finish, "stamina-win"), true);
        await Check(await Post(protocol, prefix, session, "battle_finish", finish, "stamina-win"), true);
        await Check(await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = false }), true);
        await Check(await protocol.PostEncryptedAsync($"{prefix}/event/top", session.Key, new JsonObject
        {
            ["user_id"] = session.Id, ["uuid"] = session.Uuid, ["event_top_group_id"] = 101
        }, session.UserId, session.Token, session.SessionId), false);
    }

    [Theory]
    [InlineData("/api", 1)]
    [InlineData("/api0000", 1)]
    [InlineData("/api", 101)]
    [InlineData("/api0000", 101)]
    public async Task SkippingToThirtyPaysMissingLayersAndSurvivesConcurrentFinishAndRebuild(string prefix, int ruin)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        SupportTestSession session;
        JsonObject receipt;
        long ledger;
        int gear;
        using (var factory = scope.Factory(clock.Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            gear = (await scope.SeedAsync(session.Id))[0];
            var catalog = factory.Services.GetRequiredService<RecoveredRuinExplorationCatalog>();
            var start = StartBody(gear, 30); start["ruin_id"] = ruin;
            Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", start));
            var before = await CoinBalanceAsync(scope, session.Id);
            var wins = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
                Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 })));
            receipt = Ok(protocol, session, wins[0]);
            Assert.All(wins, win => Assert.True(JsonNode.DeepEquals(receipt, Ok(protocol, session, win))));
            var expected = Enumerable.Range(1, 30).SelectMany(level => catalog.Resolve(ruin, level).FirstRewards).ToArray();
            AssertFirstRewards(receipt, expected);
            Assert.Equal(before + expected.Where(g => g.AssortmentType == 10000).Sum(g => g.Delta), await CoinBalanceAsync(scope, session.Id));
            Assert.Equal(30, await scope.ScalarAsync("SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id;", session.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_explorations WHERE user_id=@user_id;", session.Id));
            ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        }
        using var rebuilt = scope.Factory(clock.Configure);
        var next = new ProtocolTestClient(rebuilt.CreateClient());
        var renewed = await MercenarySupportTestScope.LoginAsync(next, prefix, session.Uuid);
        Assert.True(JsonNode.DeepEquals(receipt, Ok(next, renewed,
            await Post(next, prefix, renewed, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }))));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        var nextCatalog = rebuilt.Services.GetRequiredService<RecoveredRuinExplorationCatalog>();
        foreach (var (level, newLayers) in new[] { (10, 0), (30, 0), (40, 10), (40, 0) })
        {
            var start = StartBody(gear, level); start["ruin_id"] = ruin;
            Ok(next, renewed, await Post(next, prefix, renewed, "battle_start", start));
            var finished = Ok(next, renewed, await Post(next, prefix, renewed, "battle_finish",
                new JsonObject { ["battle_result_type"] = 1 }, $"finish-{level}-{ledger}"));
            var expected = Enumerable.Range(31, newLayers)
                .SelectMany(l => nextCatalog.Resolve(ruin, l).FirstRewards).ToArray();
            AssertFirstRewards(finished, expected);
            var nextLedger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
            Assert.Equal(expected.Length > 0, nextLedger > ledger);
            ledger = nextLedger;
        }
        var other = StartBody(gear, 1); other["ruin_id"] = ruin == 1 ? 2 : 102;
        Ok(next, renewed, await Post(next, prefix, renewed, "battle_start", other));
        var otherReceipt = Ok(next, renewed, await Post(next, prefix, renewed, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        AssertFirstRewards(otherReceipt, nextCatalog.Resolve(ruin == 1 ? 2 : 102, 1).FirstRewards);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task LegacyIndividualWinsOnlyBackfillUnpaidLayersOnce(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        var catalog = factory.Services.GetRequiredService<RecoveredRuinExplorationCatalog>();
        foreach (var level in new[] { 10, 30 })
        {
            Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear, level)));
            var key = $"legacy-layer-{level}";
            var grant = await factory.Services.GetRequiredService<PostgresPlayerAssetStore>().TransactAsync(
                new(session.Id, key, key, "ruin", 1, catalog.Resolve(1, level).FirstRewards, "{}", clock.Now), CancellationToken.None);
            Assert.Equal(PlayerAssetTransactionStatus.Completed, grant.Status);
            await scope.ExecuteAsync("UPDATE player_ruin_battles SET result_type=1,completed_at=started_at," +
                "snapshot=snapshot-'first_rewards_by_level',finish_response='{}'::jsonb " +
                "WHERE user_id=@user_id AND completed_at IS NULL; " +
                $"INSERT INTO player_ruin_progress(user_id,ruin_id,max_level) VALUES(@user_id,1,{level}) " +
                "ON CONFLICT(user_id,ruin_id) DO UPDATE SET max_level=EXCLUDED.max_level;", session.Id);
        }
        var before = await CoinBalanceAsync(scope, session.Id);
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear, 30)));
        // A battle started before the update has only its original target-layer definition.
        await scope.ExecuteAsync("UPDATE player_ruin_battles SET snapshot=snapshot-'first_rewards_by_level' " +
            "WHERE user_id=@user_id AND completed_at IS NULL;", session.Id);
        var receipt = Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        var missing = Enumerable.Range(1, 30).Except([10, 30]).ToArray();
        var expected = missing.SelectMany(level => catalog.Resolve(1, level).FirstRewards).ToArray();
        AssertFirstRewards(receipt, expected);
        Assert.Equal(missing, (await SnapshotAsync(scope, session.Id))["first_reward_levels"]!.AsArray().Select(n => n!.GetValue<int>()));
        Assert.Equal(before + expected.Where(g => g.AssortmentType == 10000).Sum(g => g.Delta), await CoinBalanceAsync(scope, session.Id));
        foreach (var level in new[] { 1, 10, 30 })
        {
            Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear, level)));
            AssertFirstRewards(Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish",
                new JsonObject { ["battle_result_type"] = 1 })), []);
        }
        Assert.Equal(30, await scope.ScalarAsync("SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id;", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CumulativeRewardOverflowRollsBackEveryLayerAndCanRetry(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear, 30)));
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) " +
            "VALUES(@user_id,10000,0,2147483547) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;", session.Id);
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        Error(await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }, "cumulative-overflow"), "ruin_asset_limit");
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_progress WHERE user_id=@user_id;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND result_type IS NULL AND NOT(snapshot ? 'first_reward_levels');", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='cumulative-overflow';", session.Id));
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=0 WHERE user_id=@user_id AND assortment_type=10000 AND asset_id=0;", session.Id);
        var won = Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }, "cumulative-overflow"));
        var catalog = factory.Services.GetRequiredService<RecoveredRuinExplorationCatalog>();
        AssertFirstRewards(won, Enumerable.Range(1, 30).SelectMany(level => catalog.Resolve(1, level).FirstRewards));
    }

    private static void AssertFirstRewards(JsonObject body, IEnumerable<PlayerAssetMutation> expected)
    {
        var combined = expected.GroupBy(g => (g.AssortmentType, g.AssetId)).ToDictionary(g => g.Key, g => g.Sum(x => x.Delta));
        var rows = body["first_achieve_rewards"]!.AsArray();
        Assert.Equal(combined.Count, rows.Count);
        Assert.Equal(combined.Count > 0 ? "1" : "0", body["is_first_clear"]!.ToString());
        foreach (var (key, amount) in combined)
            Assert.Equal(amount, Amount(rows, key.AssortmentType.ToString(), key.AssetId.ToString()));
        Assert.All(rows, row => Assert.Equal("10", row!["reward_type"]!.ToString()));
    }

    [Theory]
    [InlineData("/api", 40)]
    [InlineData("/api0000", 40)]
    [InlineData("/api", 1)]
    [InlineData("/api0000", 1)]
    public async Task NativeExplorationUpdateSettlesOnlyOldRunAndReplaysCommonInventory(string prefix, int level)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        SupportTestSession session;
        JsonObject updated;
        JsonObject old;
        JsonObject other;
        long copies;
        long ledger;
        using (var factory = scope.Factory(clock.Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var gear = await scope.SeedAsync(session.Id);
            await ClearAndExploreAsync(protocol, prefix, session, gear[0], 101);
            await UseSingleSynonymDropAsync(scope, session.Id);
            old = await ExplorationSnapshotAsync(scope, session.Id, 101);
            await ClearAndExploreAsync(protocol, prefix, session, gear[0], 102);
            other = await ExplorationSnapshotAsync(scope, session.Id, 102);
            clock.Now = clock.Now.AddDays(10);
            var request = StartBody(gear[0], level, gear[1]); request["ruin_id"] = 101;
            Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", request));
            Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
            var beforeItems = await RuinAssetBalanceAsync(scope, session.Id, 2201, 21000001);
            var definition = old["reward_json"]!;
            var cycles = definition["MaxStack"]!.GetValue<int>();
            copies = 2L * cycles * (definition["PickCount"]!.GetValue<int>() +
                (definition["BonusPickCount"]?.GetValue<int>() ?? 0));
            var results = await Task.WhenAll(
                Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = 1 }, "update-once"),
                Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = 1 }, "update-once"));
            updated = Ok(protocol, session, results[0]);
            Assert.True(JsonNode.DeepEquals(updated, Ok(protocol, session, results[1])));
            AssertSynonymDrop(updated, copies);
            Assert.Equal(copies, await RuinAssetBalanceAsync(scope, session.Id, 2602, 11001));
            Assert.Equal(beforeItems + copies, await RuinAssetBalanceAsync(scope, session.Id, 2201, 21000001));
            var item = Assert.Single(updated["user_items"]!.AsArray(), row => row!["item_id"]!.ToString() == "21000001")!;
            Assert.Equal((beforeItems + copies).ToString(), item["item_num"]!.ToString());
            Assert.NotNull(updated["user_ruin_status"]);
            Assert.NotNull(updated["user_treasures"]);
            Assert.NotNull(updated["user_artifact_modules"]);
            Assert.True(JsonNode.DeepEquals(other, await ExplorationSnapshotAsync(scope, session.Id, 102)));
            var run = await ExplorationSnapshotAsync(scope, session.Id, 101);
            Assert.NotEqual(old["run_id"]!.ToString(), run["run_id"]!.ToString());
            Assert.Equal(level, run["ruin_level"]!.GetValue<int>());
            Assert.Equal(0, run["claimed_cycles"]!.GetValue<int>());
            Assert.Equal(new[] { "201", "101" }, run["deck_json"]!["units"]!.AsArray().Select(row => row!["unit_id"]!.ToString()));
            Assert.Equal(cycles, await scope.ScalarAsync("SELECT SUM(cycles) FROM player_ruin_reward_cycle_history WHERE user_id=@user_id AND ruin_id=101 AND ruin_level=1;", session.Id));
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_reward_cycle_history WHERE user_id=@user_id;", session.Id));
            Assert.Equal(level, await scope.ScalarAsync("SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id AND ruin_id=101;", session.Id));
            ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
            Assert.True(JsonNode.DeepEquals(updated, Ok(protocol, session, await Post(protocol, prefix, session,
                "exploration_start", new JsonObject { ["is_update"] = true }, "update-once"))));
        }
        using var rebuilt = scope.Factory(clock.Configure);
        var next = new ProtocolTestClient(rebuilt.CreateClient());
        var renewed = await MercenarySupportTestScope.LoginAsync(next, prefix, session.Uuid);
        var retry = Ok(next, renewed, await Post(next, prefix, renewed, "exploration_start", new JsonObject { ["is_update"] = 1 }));
        Assert.True(JsonNode.DeepEquals(updated["running_user_ruins"], retry["running_user_ruins"]));
        foreach (var name in new[] { "user_items", "user_synonyms", "user_treasures", "user_artifact_modules", "user_ruin_status" })
            Assert.True(JsonNode.DeepEquals(updated[name], retry[name]), name);
        Assert.False(retry.ContainsKey("drops"));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", renewed.Id));
        var top = Ok(next, renewed, await Post(next, prefix, renewed, "top"));
        Assert.Equal("0", top["is_battle_finished"]!.ToString());
        Assert.Equal(copies, await RuinAssetBalanceAsync(scope, renewed.Id, 2602, 11001));
        Assert.True(JsonNode.DeepEquals(other, await ExplorationSnapshotAsync(scope, renewed.Id, 102)));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeExplorationUpdateAssetLimitRollsBackOldRewardAndNewConfirmation(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        await ClearAndExploreAsync(protocol, prefix, session, gear, 1);
        await scope.ExecuteAsync("UPDATE player_ruin_explorations SET reward_json=" +
            "jsonb_set(reward_json,'{Drops}'," +
            "'[{\"AssortmentType\":2602,\"AssetId\":11001,\"Amount\":2,\"WeightStart\":1,\"WeightEnd\":1}]'::jsonb) " +
            "WHERE user_id=@user_id;", session.Id);
        clock.Now = clock.Now.AddHours(2);
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear, 40)));
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=2147483647 WHERE user_id=@user_id AND assortment_type=10000 AND asset_id=0;", session.Id);
        var old = await ExplorationSnapshotAsync(scope, session.Id);
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        Error(await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = 1 }, "update-overflow"), "ruin_asset_limit");
        Assert.True(JsonNode.DeepEquals(old, await ExplorationSnapshotAsync(scope, session.Id)));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_reward_cycle_history WHERE user_id=@user_id;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND result_type=1 AND exploration_started_at IS NULL;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='update-overflow';", session.Id));
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=0 WHERE user_id=@user_id AND assortment_type=10000 AND asset_id=0;", session.Id);
        var updated = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = 1 }, "update-overflow"));
        Assert.Equal("40", updated["running_user_ruins"]![0]!["ruin_level"]!.ToString());
        Assert.Equal(10, Amount(updated["rewards"]!.AsArray(), "10000", "0"));
        Assert.Equal(10, await CoinBalanceAsync(scope, session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ConcurrentNativeExplorationUpdatesWithoutOperationIdsGrantOnlyOnce(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        await ClearAndExploreAsync(protocol, prefix, session, gear, 1);
        await scope.ExecuteAsync("UPDATE player_ruin_explorations SET reward_json=" +
            "jsonb_set(reward_json,'{Drops}'," +
            "'[{\"AssortmentType\":2602,\"AssetId\":11001,\"Amount\":2,\"WeightStart\":1,\"WeightEnd\":1}]'::jsonb) " +
            "WHERE user_id=@user_id;", session.Id);
        clock.Now = clock.Now.AddHours(2);
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear, 40)));
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        var balance = await CoinBalanceAsync(scope, session.Id);
        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = 1 })));
        var bodies = responses.Select(response => Ok(protocol, session, response)).ToArray();
        Assert.Single(bodies, body => body.ContainsKey("rewards"));
        Assert.All(bodies, body => Assert.Equal("40", body["running_user_ruins"]![0]!["ruin_level"]!.ToString()));
        Assert.Equal(balance + 10, await CoinBalanceAsync(scope, session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_reward_cycle_history WHERE user_id=@user_id;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT SUM(cycles) FROM player_ruin_reward_cycle_history WHERE user_id=@user_id;", session.Id));
    }

    private static async Task ClearAndExploreAsync(ProtocolTestClient protocol, string prefix,
        SupportTestSession session, int gear, int ruin)
    {
        var request = StartBody(gear); request["ruin_id"] = ruin;
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", request));
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = 0 }));
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task NativeSynonymDropsGrantSlotUnlockItemsForFirstAndRepeatedTitlesOnBothClaimPaths(
        string prefix, bool keysFirst)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear)));
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = false }));
        await UseSingleSynonymDropAsync(scope, session.Id);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) " +
            "VALUES(@user_id,2201,40020001,1);", session.Id);
        var run = await ExplorationSnapshotAsync(scope, session.Id);
        var definition = run["reward_json"]!;
        var copies = 2L * (definition["PickCount"]!.GetValue<int>() +
            (definition["BonusPickCount"]?.GetValue<int>() ?? 0));
        var beforeItems = await RuinAssetBalanceAsync(scope, session.Id, 2201, 21000001);
        Assert.Equal(0, await RuinAssetBalanceAsync(scope, session.Id, 2602, 11001));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_synonyms WHERE user_id=@user_id AND synonym_id=11001;", session.Id));
        var keys = new JsonObject
        {
            ["ruin_id"] = 1,
            ["item_infos"] = new JsonArray(new JsonObject { ["item_id"] = "40020001", ["use_num"] = "1" })
        };

        for (var claim = 0; claim < 2; claim++)
        {
            var useKey = claim == 0 ? keysFirst : !keysFirst;
            var cursor = (await ExplorationSnapshotAsync(scope, session.Id))["reward_at"]!.ToJsonString();
            if (!useKey) clock.Now = clock.Now.AddHours(12);
            var route = useKey ? "use_item" : "exploration_get_reward";
            var request = useKey ? keys : null;
            var operation = "synonym-" + route;
            var awarded = Ok(protocol, session, await Post(protocol, prefix, session, route, request, operation));
            AssertSynonymDrop(awarded, copies);
            Assert.Equal(copies * (claim + 1), await RuinAssetBalanceAsync(scope, session.Id, 2602, 11001));
            Assert.Equal(beforeItems + copies * (claim + 1), await RuinAssetBalanceAsync(scope, session.Id, 2201, 21000001));
            var unlockItem = Assert.Single(awarded["user_items"]!.AsArray(), row => row!["item_id"]!.GetValue<string>() == "21000001")!;
            Assert.Equal(beforeItems + copies * (claim + 1), long.Parse(unlockItem["item_num"]!.GetValue<string>(), CultureInfo.InvariantCulture));
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_synonyms WHERE user_id=@user_id AND synonym_id=11001 AND status=1;", session.Id));
            if (useKey)
                Assert.Equal(cursor, (await ExplorationSnapshotAsync(scope, session.Id))["reward_at"]!.ToJsonString());
            var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
            Assert.True(JsonNode.DeepEquals(awarded, Ok(protocol, session,
                await Post(protocol, prefix, session, route, request, operation))));
            Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
            Assert.Equal(beforeItems + copies * (claim + 1), await RuinAssetBalanceAsync(scope, session.Id, 2201, 21000001));
        }

        Assert.Equal(0, await RuinAssetBalanceAsync(scope, session.Id, 2201, 40020001));
        Assert.Equal(2, await scope.ScalarAsync("SELECT claimed_cycles FROM player_ruin_explorations WHERE user_id=@user_id;", session.Id));
        Assert.Equal(2, await scope.ScalarAsync("SELECT SUM(cycles) FROM player_ruin_reward_cycle_history WHERE user_id=@user_id;", session.Id));
        Assert.Equal(copies * 2, await scope.ScalarAsync("SELECT SUM(delta) FROM player_asset_ledger " +
            "WHERE user_id=@user_id AND source_kind='ruin' AND assortment_type=2201 AND asset_id=21000001;", session.Id));
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task SlotUnlockItemOverflowRollsBackExplorationTitleKeysAndCursor(string prefix, bool useKey)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear)));
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = false }));
        await UseSingleSynonymDropAsync(scope, session.Id);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) " +
            "VALUES(@user_id,2201,40020001,1),(@user_id,2201,21000001,9223372036854775807) " +
            "ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;", session.Id);
        clock.Now = clock.Now.AddHours(12);
        var before = await ExplorationSnapshotAsync(scope, session.Id);
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        var route = useKey ? "use_item" : "exploration_get_reward";
        var request = useKey ? new JsonObject
        {
            ["ruin_id"] = 1,
            ["item_infos"] = new JsonArray(new JsonObject { ["item_id"] = "40020001", ["use_num"] = "1" })
        } : null;
        Error(await Post(protocol, prefix, session, route, request, "synonym-overflow"), "ruin_asset_limit");
        Assert.True(JsonNode.DeepEquals(before, await ExplorationSnapshotAsync(scope, session.Id)));
        Assert.Equal(1, await RuinAssetBalanceAsync(scope, session.Id, 2201, 40020001));
        Assert.Equal(long.MaxValue, await RuinAssetBalanceAsync(scope, session.Id, 2201, 21000001));
        Assert.Equal(0, await RuinAssetBalanceAsync(scope, session.Id, 2602, 11001));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_synonyms WHERE user_id=@user_id AND synonym_id=11001;", session.Id));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_reward_cycle_history WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='synonym-overflow';", session.Id));

        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=0 " +
            "WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=21000001;", session.Id);
        var retried = Ok(protocol, session, await Post(protocol, prefix, session, route, request, "synonym-overflow"));
        var copies = Amount(retried["drops"]!.AsArray(), "2602", "11001");
        Assert.True(copies > 0);
        AssertSynonymDrop(retried, copies);
        Assert.Equal(copies, await RuinAssetBalanceAsync(scope, session.Id, 2201, 21000001));
        Assert.Equal(useKey ? 0 : 1, await RuinAssetBalanceAsync(scope, session.Id, 2201, 40020001));
        Assert.Equal(1, await scope.ScalarAsync("SELECT claimed_cycles FROM player_ruin_explorations WHERE user_id=@user_id;", session.Id));
    }

    [Theory]
    [InlineData("/api", 1)]
    [InlineData("/api0000", 1)]
    [InlineData("/api", 103)]
    [InlineData("/api0000", 103)]
    public async Task NativeKeysGrantAdditionalCyclesWithoutResettingTimedStacksAndRollbackAtomically(string prefix, int ruin)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        var start = StartBody(gear); start["ruin_id"] = ruin;
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", start));
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        var running = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = 0 }));
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) " +
            "VALUES(@user_id,2201,40020001,8),(@user_id,2201,40010001,1);", session.Id);
        JsonObject Item(int id, int count) => new() { ["item_id"] = id.ToString(), ["use_num"] = count.ToString() };
        JsonObject Request(JsonArray items) => new() { ["ruin_id"] = ruin.ToString(), ["item_infos"] = items };
        var request = Request(new JsonArray(Item(40020001, 3), Item(40020001, 5)));
        var first = Ok(protocol, session, await Post(protocol, prefix, session, "use_item", request, "keys-once"));
        Assert.True(JsonNode.DeepEquals(running["running_user_ruins"], first["running_user_ruins"]));
        Assert.NotEmpty(first["rewards"]!.AsArray()); Assert.NotEmpty(first["drops"]!.AsArray());
        Assert.Equal("0", Assert.Single(first["user_items"]!.AsArray(), row => row!["item_id"]!.GetValue<string>() == "40020001")!["item_num"]!.GetValue<string>());
        Assert.Equal(8, await scope.ScalarAsync("SELECT claimed_cycles FROM player_ruin_explorations WHERE user_id=@user_id;", session.Id));
        Assert.Equal(8, await scope.ScalarAsync("SELECT SUM(cycles) FROM player_ruin_reward_cycle_history WHERE user_id=@user_id;", session.Id));
        var replay = Ok(protocol, session, await Post(protocol, prefix, session, "use_item", Request(new JsonArray(Item(40020001, 8))), "keys-once"));
        Assert.True(JsonNode.DeepEquals(first, replay));
        Error(await Post(protocol, prefix, session, "use_item", Request(new JsonArray(Item(40020001, 1))), "keys-once"), "ruin_operation_conflict");
        Error(await Post(protocol, prefix, session, "use_item", Request(new JsonArray(Item(40020001, 1))), "no-stock"), "inventory_insufficient");
        var special = Request(new JsonArray(Item(40010001, 1)));
        if (ruin == 1) Error(await Post(protocol, prefix, session, "use_item", special), "invalid_ruin_items");
        else Ok(protocol, session, await Post(protocol, prefix, session, "use_item", special));
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=1 WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=40020001; " +
            "UPDATE player_asset_balances SET amount=2147483647 WHERE user_id=@user_id AND assortment_type=10000 AND asset_id=0;", session.Id);
        var before = await ExplorationSnapshotAsync(scope, session.Id);
        Error(await Post(protocol, prefix, session, "use_item", Request(new JsonArray(Item(40020001, 1))), "reward-overflow"), "ruin_asset_limit");
        Assert.Equal(1, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=40020001;", session.Id));
        Assert.True(JsonNode.DeepEquals(before, await ExplorationSnapshotAsync(scope, session.Id)));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id IN('no-stock','reward-overflow');", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PublishedArtifactActivationUpgradeReplayAndReloginKeepTheRuinClock(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock { Now = new DateTimeOffset(2026, 10, 7, 0, 0, 0, TimeSpan.Zero) };
        using var factory = scope.Factory(builder =>
        {
            clock.Configure(builder);
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", clock.Now.AddDays(-1).ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", clock.Now.AddDays(-1).AddMonths(1).ToString("O"));
            builder.UseSetting("GameplayPublication:EnableRuin", "true");
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) " +
            "VALUES(@user_id,10000,0,100),(@user_id,10101,10101101,1); " +
            "INSERT INTO player_artifact_modules(user_id,artifact_module_id,stock_num,current_level,got_at,updated_at) " +
            "VALUES(@user_id,10101101,1,0,NOW(),NOW());", session.Id);

        async Task<JsonObject> Artifact(string route, JsonObject body, string? operation = null)
        {
            var result = await protocol.PostEncryptedAsync(prefix + "/artifact/" + route, session.Key, body,
                session.UserId, session.Token, session.SessionId, operationId: operation);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Equal("2026-10-07 09:00:00", result.Envelope["header"]!["server_time"]!.GetValue<string>());
            return protocol.DecryptResponseBody(result, session.Key);
        }

        var activate = new JsonObject { ["artifact_module_id"] = "10101101" };
        var active = await Artifact("module_activate", activate, "native-module-activate");
        Assert.True(JsonNode.DeepEquals(active, await Artifact("module_activate", activate, "native-module-activate")));
        Assert.Equal(100, await scope.ScalarAsync("SELECT amount FROM player_asset_balances " +
            "WHERE user_id=@user_id AND assortment_type=10000 AND asset_id=0;", session.Id));
        var upgrade = new JsonObject { ["artifact_module_id"] = "10101101", ["level"] = "2" };
        var upgraded = await Artifact("module_upgrade", upgrade, "native-module-upgrade");
        Assert.True(JsonNode.DeepEquals(upgraded, await Artifact("module_upgrade", upgrade, "native-module-upgrade")));
        Assert.Equal(0, await scope.ScalarAsync("SELECT amount FROM player_asset_balances " +
            "WHERE user_id=@user_id AND assortment_type=10101 AND asset_id=10101101;", session.Id));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        var listed = await Artifact("module_list", new JsonObject());
        var module = Assert.Single(listed["user_artifact_modules"]!.AsArray())!;
        Assert.Equal("2", module["current_level"]!.GetValue<string>());
        Assert.Equal("0", module["stock_num"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api", 1)]
    [InlineData("/api", 2)]
    [InlineData("/api0000", 1)]
    [InlineData("/api0000", 2)]
    public async Task NativeSameOrLowerClearKeepsRunningExplorationAndPendingRewards(string prefix, int repeatedLevel)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        SupportTestSession session;
        JsonObject running;
        using (var factory = scope.Factory(clock.Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var gear = (await scope.SeedAsync(session.Id))[0];
            foreach (var level in new[] { 1, 2 })
            {
                Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear, level: level)));
                Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish",
                    new JsonObject { ["battle_result_type"] = 1 }));
            }
            running = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start",
                new JsonObject { ["is_update"] = 0 }));
            var originalRun = await ExplorationSnapshotAsync(scope, session.Id);
            clock.Now = clock.Now.AddHours(14);
            Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear, level: repeatedLevel)));
            var finished = Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish",
                new JsonObject { ["battle_result_type"] = 1 }));
            Assert.Equal("0", finished["is_first_clear"]!.GetValue<string>());
            Assert.Equal("1", Ok(protocol, session, await Post(protocol, prefix, session, "top"))["is_battle_finished"]!.GetValue<string>());
            var kept = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start",
                new JsonObject { ["is_update"] = 0 }, "keep-running"));
            // The exploration stays frozen while its claimable-cycle notification advances.
            Assert.True(JsonNode.DeepEquals(running["running_user_ruins"], kept["running_user_ruins"]));
            Assert.Equal("0", Assert.Single(running["notifications"]!.AsArray(),
                row => row!["type"]!.ToString() == "80")!["data"]![0]!["count"]!.ToString());
            Assert.Equal("2", Assert.Single(kept["notifications"]!.AsArray(),
                row => row!["type"]!.ToString() == "80")!["data"]![0]!["count"]!.ToString());
            Assert.True(JsonNode.DeepEquals(kept, Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start",
                new JsonObject { ["is_update"] = false }, "keep-running"))));
            Assert.True(JsonNode.DeepEquals(kept, Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start",
                new JsonObject { ["is_update"] = 0 }))));
            Assert.True(JsonNode.DeepEquals(originalRun, await ExplorationSnapshotAsync(scope, session.Id)));
            Assert.Equal(0, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM (SELECT exploration_started_at FROM player_ruin_battles " +
                "WHERE user_id=@user_id ORDER BY battle_sequence DESC LIMIT 1) b WHERE exploration_started_at IS NULL;", session.Id));
        }
        using var rebuilt = scope.Factory(clock.Configure);
        var next = new ProtocolTestClient(rebuilt.CreateClient());
        var renewed = await MercenarySupportTestScope.LoginAsync(next, prefix, session.Uuid);
        var top = Ok(next, renewed, await Post(next, prefix, renewed, "top"));
        Assert.Equal("0", top["is_battle_finished"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(running["running_user_ruins"], top["running_user_ruins"]));
        var claimed = Ok(next, renewed, await Post(next, prefix, renewed, "exploration_get_reward"));
        Assert.True(Amount(claimed["rewards"]!.AsArray(), "10000", "0") > 0);
        Assert.Empty(Ok(next, renewed, await Post(next, prefix, renewed, "exploration_get_reward"))["rewards"]!.AsArray());
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_ruin_reward_cycle_history WHERE user_id=@user_id;", session.Id));
        Ok(next, renewed, await Post(next, prefix, renewed, "exploration_finish", new JsonObject { ["ruin_id"] = 1 }));
        Error(await Post(next, prefix, renewed, "exploration_start", new JsonObject { ["is_update"] = 0 }), "ruin_battle_consumed");
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeHigherClearStillRequiresExplicitExplorationUpdate(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear)));
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        var running = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = 0 }));
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear, level: 2)));
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        Error(await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = 0 }), "ruin_already_running");
        var top = Ok(protocol, session, await Post(protocol, prefix, session, "top"));
        Assert.Equal("1", top["is_battle_finished"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(running["running_user_ruins"], top["running_user_ruins"]));
        var updated = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = 1 }));
        Assert.Equal("2", updated["running_user_ruins"]![0]!["ruin_level"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api", 0)]
    [InlineData("/api", 1)]
    [InlineData("/api0000", 0)]
    [InlineData("/api0000", 1)]
    public async Task NativeNumericUpdateFlagStartsExplorationAndReplaysWithTheBooleanForm(string prefix, int flag)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear)));
        var finished = Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish",
            new JsonObject { ["battle_result_type"] = 1 }));
        foreach (var invalid in new JsonNode?[] { JsonValue.Create(2), JsonValue.Create(-1), JsonValue.Create("0"), null })
            Error(await Post(protocol, prefix, session, "exploration_start",
                new JsonObject { ["is_update"] = invalid }), "invalid_ruin_start");
        var result = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start",
            new JsonObject { ["is_update"] = flag }, operation: "native-start"));
        Assert.Single(result["running_user_ruins"]!.AsArray());
        var replay = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start",
            new JsonObject { ["is_update"] = flag == 1 }, operation: "native-start"));
        Assert.True(JsonNode.DeepEquals(result, replay));
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        var headerless = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start",
            new JsonObject { ["is_update"] = flag }));
        Assert.True(JsonNode.DeepEquals(result["running_user_ruins"], headerless["running_user_ruins"]));
        foreach (var name in new[] { "user_items", "user_synonyms", "user_treasures", "user_artifact_modules", "user_ruin_status" })
            Assert.True(JsonNode.DeepEquals(finished[name], headerless[name]), name);
        Assert.False(headerless.ContainsKey("rewards"));
        Assert.False(headerless.ContainsKey("drops"));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_ruin_explorations WHERE user_id=@user_id;", session.Id));
    }

    [Fact]
    public async Task OneMonthPublicationUsesTheNativeRuinEraAndLetsAnAlreadyWonBattleStartExplorationAfterClosing()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock { Now = new DateTimeOffset(2026, 10, 6, 0, 0, 0, TimeSpan.Zero) };
        var start = clock.Now;
        var end = start.AddMonths(1);
        using var factory = scope.Factory(builder =>
        {
            clock.Configure(builder);
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", end.ToString("O"));
            builder.UseSetting("GameplayPublication:EnableRuin", "true");
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api0000");
        var gear = (await scope.SeedAsync(session.Id))[0];

        var preload = await protocol.PostEncryptedAsync("/api0000/user/preload", session.Key,
            new JsonObject(), session.UserId, session.Token, session.SessionId);
        var settings = protocol.DecryptResponseBody(preload, session.Key)["game_settings"]!.AsArray();
        Assert.Single(settings, row => row!["key_category"]!.GetValue<string>() == "ruin_start_date");
        var treasureGate = Assert.Single(settings, row => row!["key_category"]!.GetValue<string>() == "treasure_start_date");
        Assert.Equal("1", treasureGate!["value"]!.GetValue<string>());
        Assert.Equal("0", treasureGate["key_id"]!.GetValue<string>());
        Assert.Single(settings, row => row!["id"]!.GetValue<string>() == treasureGate["id"]!.GetValue<string>());
        var openLimit = Assert.Single(settings, row => row!["key_category"]!.ToString() == "limit_open_treasure_num");
        Assert.Equal(PostgresRuinInventoryMutationStore.MaxTreasureOpenCount.ToString(), openLimit!["value"]!.ToString());
        var challengeOffsets = settings.Where(row => row!["key_category"]!.GetValue<string>() == "ruin_battle_possible_level").ToArray();
        Assert.Equal(new[] { "1", "2", "3" }, challengeOffsets.Select(row => row!["key_id"]!.GetValue<string>()));
        Assert.Equal(new[] { "1", "10", "100" }, challengeOffsets.Select(row => row!["value"]!.GetValue<string>()));
        var timeLimit = Assert.Single(settings, row => row!["key_category"]!.GetValue<string>() == "ruin_battle_extension_time");
        Assert.Equal("0", timeLimit!["key_id"]!.GetValue<string>());
        Assert.Equal("180", timeLimit["value"]!.GetValue<string>());

        var top = await Post(protocol, "/api0000", session, "top");
        Assert.Equal("2026-10-06 09:00:00", top.Envelope["header"]!["server_time"]!.GetValue<string>());
        Assert.Equal(28, Ok(protocol, session, top)["ruins"]!.AsArray().Count);
        Assert.All(Ok(protocol, session, top)["ruins"]!.AsArray(), row =>
            Assert.Equal(RuinExplorationClock.PublishedEnd, row!["period_end_time"]!.GetValue<string>()));
        Assert.Empty(Ok(protocol, session, top)["max_user_ruin_levels"]!.AsArray());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_progress WHERE user_id=@user_id;", session.Id));
        Ok(protocol, session, await Post(protocol, "/api0000", session, "battle_start", StartBody(gear)));
        Ok(protocol, session, await Post(protocol, "/api0000", session, "battle_finish",
            new JsonObject { ["battle_result_type"] = 1 }));

        clock.Now = end.AddSeconds(1);
        var closedPreload = await protocol.PostEncryptedAsync("/api0000/user/preload", session.Key,
            new JsonObject(), session.UserId, session.Token, session.SessionId);
        Assert.DoesNotContain(protocol.DecryptResponseBody(closedPreload, session.Key)["game_settings"]!.AsArray(),
            row => row!["key_category"]!.GetValue<string>() is "ruin_start_date" or "treasure_start_date");
        var continued = Ok(protocol, session, await Post(protocol, "/api0000", session,
            "exploration_start", new JsonObject { ["is_update"] = false }));
        Assert.Single(continued["running_user_ruins"]!.AsArray());
        Error(await Post(protocol, "/api0000", session, "battle_start", StartBody(gear)),
            "gameplay_not_published");
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeExplorationLifecycleClaimsExactlyOnceAndSurvivesRebuild(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        SupportTestSession session;
        JsonObject claimed;

        using (var factory = scope.Factory(clock.Configure))
        using (var client = factory.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var gear = (await scope.SeedAsync(session.Id))[0];

            Assert.Equal(28, Ok(protocol, session, await Post(protocol, prefix, session, "top"))["ruins"]!.AsArray().Count);
            var started = Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear)));
            Assert.Equal("201", started["prologues"]!["ally"]!["unit_id"]!.GetValue<string>());
            var cleared = Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish",
                new JsonObject { ["battle_result_type"] = 1 }));
            Assert.Equal("1", cleared["is_first_clear"]!.GetValue<string>());
            Assert.Equal(100, Amount(cleared["first_achieve_rewards"]!.AsArray(), "10000", "0"));
            Assert.All(cleared["first_achieve_rewards"]!.AsArray(), reward =>
                Assert.Equal("10", reward!["reward_type"]!.GetValue<string>()));
            var pending = Ok(protocol, session, await Post(protocol, prefix, session, "top"));
            var frozen = Assert.Single(pending["battle_finished_deck"]!.AsArray())!.AsObject();
            AssertNumericStrings(frozen, "unit_id", "level", "rank", "promotion_level", "skill_max_step", "pos");
            Assert.Equal("201", frozen["unit_id"]!.GetValue<string>());
            Assert.Equal(gear.ToString(CultureInfo.InvariantCulture), frozen["equipments"]![0]!["auth_id"]!.GetValue<string>());
            Assert.All(frozen["skills"]!.AsArray(), skill => AssertNumericStrings(skill!.AsObject(), "id", "level", "max_step"));
            AssertNumericStrings(frozen["unit_parameters"]!.AsObject(), "max_hp", "attack", "defence");

            var running = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start",
                new JsonObject { ["is_update"] = false }));
            var run = Assert.Single(running["running_user_ruins"]!.AsArray())!.AsObject();
            AssertNumericStrings(run, "ruin_id", "ruin_level", "ruin_exploration_level_zone_id", "stack_num");
            var empty = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_get_reward"));
            Assert.Empty(empty["rewards"]!.AsArray());
            Assert.Empty(empty["drops"]!.AsArray());

            // Protocol time is offsetless Japan time: 03:00 -> 17:00 crosses 05:00 and 17:00 exactly once each.
            clock.Now = clock.Now.AddHours(14);
            var pendingBadge = Ok(protocol, session, await Post(protocol, prefix, session, "top"));
            Assert.Equal("2", pendingBadge["notifications"]!.AsArray().Single(row => row!["type"]!.ToString() == "80")!["data"]![0]!["count"]!.ToString());
            var concurrent = await Task.WhenAll(
                Post(protocol, prefix, session, "exploration_get_reward", operation: "ruin-claim-a"),
                Post(protocol, prefix, session, "exploration_get_reward", operation: "ruin-claim-a"));
            claimed = Ok(protocol, session, concurrent[0]);
            Assert.True(JsonNode.DeepEquals(claimed, Ok(protocol, session, concurrent[1])));
            Assert.Equal(20, Amount(claimed["rewards"]!.AsArray(), "10000", "0"));
            Assert.Equal("0", claimed["notifications"]!.AsArray().Single(row => row!["type"]!.ToString() == "80")!["data"]![0]!["count"]!.ToString());
            Assert.NotEmpty(claimed["drops"]!.AsArray());
            Assert.All(claimed["rewards"]!.AsArray().Concat(claimed["drops"]!.AsArray()), reward =>
                Assert.Equal("50", reward!["reward_type"]!.GetValue<string>()));
            Assert.Equal(100 + ResponseAmount(claimed), await scope.ScalarAsync(
                "SELECT COALESCE(SUM(delta),0) FROM player_asset_ledger " +
                "WHERE user_id=@user_id AND source_kind='ruin';", session.Id));
            Assert.True(JsonNode.DeepEquals(claimed, Ok(protocol, session,
                await Post(protocol, prefix, session, "exploration_get_reward", operation: "ruin-claim-a"))));
            var headerless = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_get_reward"));
            Assert.Empty(headerless["rewards"]!.AsArray());
            Assert.Empty(headerless["drops"]!.AsArray());

            var stopped = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_finish",
                new JsonObject { ["ruin_id"] = 1 }));
            Assert.Empty(stopped["running_user_ruins"]!.AsArray());
            Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear)));

            var other = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            Assert.Empty(Ok(protocol, other, await Post(protocol, prefix, other, "top"))["running_user_ruins"]!.AsArray());
        }

        using var rebuilt = scope.Factory(clock.Configure);
        using var rebuiltClient = rebuilt.CreateClient();
        var next = new ProtocolTestClient(rebuiltClient);
        var renewed = await MercenarySupportTestScope.LoginAsync(next, prefix, session.Uuid);
        var rebuiltReplay = Ok(next, renewed,
            await Post(next, prefix, renewed, "exploration_get_reward", operation: "ruin-claim-a"));
        Assert.Equal("0", rebuiltReplay["notifications"]!.AsArray().Single(row => row!["type"]!.ToString() == "80")!["data"]![0]!["count"]!.ToString());
        // The durable reward receipt is unchanged; common badges reflect the
        // now-stopped exploration instead of reviving the old category.
        var claimedReceipt = claimed.DeepClone().AsObject();
        claimedReceipt.Remove("notifications");
        rebuiltReplay.Remove("notifications");
        Assert.True(JsonNode.DeepEquals(claimedReceipt, rebuiltReplay));
        Assert.Empty(Ok(next, renewed, await Post(next, prefix, renewed, "top"))["running_user_ruins"]!.AsArray());
    }

    [Fact]
    public async Task MissingLockedLossAndOverflowDoNotGrantOrAdvanceExploration()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var gear = (await scope.SeedAsync(session.Id))[0];

        Error(await Post(protocol, "/api", session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }),
            "ruin_battle_missing");
        Error(await Post(protocol, "/api", session, "battle_start", StartBody(gear, level: 61)), "ruin_level_unavailable");
        Ok(protocol, session, await Post(protocol, "/api", session, "battle_start", StartBody(gear)));
        var lost = Ok(protocol, session, await Post(protocol, "/api", session, "battle_finish",
            new JsonObject { ["battle_result_type"] = 0 }));
        Assert.Equal("0", lost["is_first_clear"]!.GetValue<string>());
        Assert.Empty(lost["first_achieve_rewards"]!.AsArray());
        Error(await Post(protocol, "/api", session, "exploration_start", new JsonObject { ["is_update"] = false }),
            "ruin_victory_required");
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id=@user_id AND source_kind='ruin';", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_progress WHERE user_id=@user_id;", session.Id));

        Ok(protocol, session, await Post(protocol, "/api", session, "battle_start", StartBody(gear)));
        Ok(protocol, session, await Post(protocol, "/api", session, "battle_finish",
            new JsonObject { ["battle_result_type"] = 1 }));
        var initial = Ok(protocol, session, await Post(protocol, "/api", session, "exploration_start",
            new JsonObject { ["is_update"] = false }));
        var cursor = Assert.Single(initial["running_user_ruins"]!.AsArray())!["last_get_reward_date"]!.GetValue<string>();
        var grantsBeforeOverflow = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id=@user_id AND source_kind='ruin';", session.Id);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) " +
            "VALUES(@user_id,10000,0,2147483647,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) " +
            "DO UPDATE SET amount=EXCLUDED.amount,updated_at=EXCLUDED.updated_at;", session.Id);
        clock.Now = clock.Now.AddHours(13);
        Error(await Post(protocol, "/api", session, "exploration_get_reward", operation: "overflow"), "ruin_asset_limit");
        var after = Ok(protocol, session, await Post(protocol, "/api", session, "top"));
        Assert.Equal(cursor, Assert.Single(after["running_user_ruins"]!.AsArray())!["last_get_reward_date"]!.GetValue<string>());
        Assert.Equal(int.MaxValue, await scope.ScalarAsync("SELECT amount FROM player_asset_balances " +
            "WHERE user_id=@user_id AND assortment_type=10000 AND asset_id=0;", session.Id));
        Assert.Equal(grantsBeforeOverflow, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id=@user_id AND source_kind='ruin';", session.Id));
    }

    [Fact]
    public async Task BattleSnapshotFreezesOwnedStarterUnitsEquipmentAndSkills()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var gear = await scope.SeedAsync(session.Id);

        Ok(protocol, session, await Post(protocol, "/api", session, "battle_start", StartBody(gear[0], otherGear: gear[1])));
        var snapshot = await SnapshotAsync(scope, session.Id);
        var units = snapshot["units"]!.AsArray().Select(unit => unit!.AsObject()).ToArray();
        Assert.Equal(new[] { "101", "201" }, units.Select(unit => unit["unit_id"]!.GetValue<string>()).Order());
        Assert.All(units, unit => Assert.NotEmpty(unit["skills"]!.AsArray()));
        Assert.Equal(gear[0].ToString(CultureInfo.InvariantCulture), units.Single(unit => unit["unit_id"]!.GetValue<string>() == "201")["equipments"]![0]!["auth_id"]!.GetValue<string>());
        Assert.Equal(gear[1].ToString(CultureInfo.InvariantCulture), units.Single(unit => unit["unit_id"]!.GetValue<string>() == "101")["equipments"]![0]!["auth_id"]!.GetValue<string>());
        Assert.Equal(2, snapshot["owned_units"]!.AsArray().Count);
        Assert.Equal(2, snapshot["owned_equipment"]!.AsArray().Count);
    }

    [Fact]
    public async Task RunningExplorationRestoresAtLoginAndDeckUpdateCannotSwallowRewards()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        SupportTestSession session;
        int gear;
        string start;
        using (var factory = scope.Factory(clock.Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
            gear = (await scope.SeedAsync(session.Id))[0];
            var request = StartBody(gear);
            request["user_id"] = session.UserId;
            request["uuid"] = session.Uuid;
            var begun = Ok(protocol, session, await Post(protocol, "/api", session, "battle_start", request, "battle-1"));
            Assert.True(JsonNode.DeepEquals(begun, Ok(protocol, session,
                await Post(protocol, "/api", session, "battle_start", StartBody(gear), "battle-1"))));
            var won = Ok(protocol, session, await Post(protocol, "/api", session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
            Assert.True(JsonNode.DeepEquals(won, Ok(protocol, session,
                await Post(protocol, "/api", session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }))));
            var running = Ok(protocol, session, await Post(protocol, "/api", session, "exploration_start", new JsonObject { ["is_update"] = false }));
            start = running["running_user_ruins"]![0]!["start_time"]!.GetValue<string>();
            // 03:00 -> 05:00 Japan time crosses the JST 05:00 daily reset exactly once, so one stack is pending.
            clock.Now = clock.Now.AddHours(2);
        }
        using var rebuilt = scope.Factory(clock.Configure);
        var next = new ProtocolTestClient(rebuilt.CreateClient());
        var renewed = await MercenarySupportTestScope.LoginAsync(next, "/api", session.Uuid);
        var preload = Ok(next, renewed, await next.PostEncryptedAsync("/api/user/preload", renewed.Key,
            new JsonObject(), renewed.UserId, renewed.Token, renewed.SessionId));
        Assert.Equal(start, preload["running_user_ruins"]![0]!["start_time"]!.GetValue<string>());
        Assert.Equal("100", preload["user_ruin_status"]!["ruin_point"]!.GetValue<string>());
        var settings = preload["game_settings"]!.AsArray().Where(s => s!["key_category"]!.GetValue<string>() == "stack_time").ToArray();
        Assert.Equal(2, settings.Length);
        Assert.Equal("43200", settings[1]!["value"]!.GetValue<string>());
        // Postgres wiring with the ruin store registered: id 3100 comes from RuinExplorationClock exactly once,
        // and the Postgres-only friend projection publishes max_nice_sent_num = FriendNiceRules.Default.DailyTargetLimit.
        var all = preload["game_settings"]!.AsArray().Select(s => s!.AsObject()).ToArray();
        Assert.Single(all, s => s["key_category"]!.GetValue<string>() == "daily_reset_time" && s["id"]!.GetValue<string>() == "3100" && s["value"]!.GetValue<string>() == "18000");
        Assert.Single(all, s => s["key_category"]!.GetValue<string>() == "max_nice_sent_num" && s["id"]!.GetValue<string>() == "7004" && s["value"]!.GetValue<string>() == "100");
        Assert.Single(all, s => s["key_category"]!.GetValue<string>() == "max_num_ordinary_coin" && s["value"]!.GetValue<string>() == "999999999");
        Assert.Equal(all.Length, all.Select(s => s["key_category"]!.GetValue<string>() + "\u001f" + s["key_id"]!.GetValue<string>()).Distinct().Count());

        Ok(next, renewed, await Post(next, "/api", renewed, "battle_start", StartBody(gear, level: 2)));
        Ok(next, renewed, await Post(next, "/api", renewed, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        var updated = Ok(next, renewed, await Post(next, "/api", renewed, "exploration_start", new JsonObject { ["is_update"] = true }));
        Assert.Equal(10, Amount(updated["rewards"]!.AsArray(), "10000", "0"));
        var claim = Ok(next, renewed, await Post(next, "/api", renewed, "exploration_get_reward"));
        Assert.Empty(claim["rewards"]!.AsArray());
        Assert.Empty(claim["drops"]!.AsArray());
        Assert.Equal("2", updated["running_user_ruins"]![0]!["ruin_level"]!.GetValue<string>());
        clock.Now = clock.Now.AddHours(13);
        var retry = Ok(next, renewed, await Post(next, "/api", renewed, "exploration_start", new JsonObject { ["is_update"] = true }));
        Assert.Equal(updated["running_user_ruins"]![0]!["last_get_reward_date"]!.GetValue<string>(),
            retry["running_user_ruins"]![0]!["last_get_reward_date"]!.GetValue<string>());
        var stopped = Ok(next, renewed, await Post(next, "/api", renewed, "exploration_finish", new JsonObject { ["ruin_id"] = 1 }));
        Assert.Equal(10, Amount(stopped["rewards"]!.AsArray(), "10000", "0"));
        Assert.Empty(stopped["running_user_ruins"]!.AsArray());
        var again = Ok(next, renewed, await Post(next, "/api", renewed, "exploration_finish", new JsonObject { ["ruin_id"] = 1 }));
        Assert.Empty(again["rewards"]!.AsArray());
        Assert.Empty(again["drops"]!.AsArray());
        Error(await Post(next, "/api", renewed, "exploration_start", new JsonObject { ["is_update"] = false }), "ruin_battle_consumed");
    }

    [Theory]
    [InlineData(1, "/api")]
    [InlineData(2, "/api0000")]
    [InlineData(3, "/api")]
    [InlineData(4, "/api0000")]
    [InlineData(5, "/api")]
    [InlineData(6, "/api0000")]
    [InlineData(101, "/api")]
    [InlineData(102, "/api0000")]
    [InlineData(103, "/api")]
    [InlineData(104, "/api0000")]
    [InlineData(105, "/api")]
    [InlineData(106, "/api0000")]
    [InlineData(107, "/api")]
    [InlineData(108, "/api0000")]
    [InlineData(109, "/api")]
    [InlineData(110, "/api0000")]
    [InlineData(111, "/api")]
    [InlineData(112, "/api0000")]
    [InlineData(113, "/api")]
    [InlineData(114, "/api0000")]
    [InlineData(115, "/api")]
    [InlineData(116, "/api0000")]
    [InlineData(117, "/api")]
    [InlineData(118, "/api0000")]
    [InlineData(119, "/api")]
    [InlineData(120, "/api0000")]
    [InlineData(121, "/api")]
    [InlineData(122, "/api0000")]
    public async Task EveryRuinHighestClearPaysAllLayersAndLowerClearDoesNotPayAgain(int ruinId, string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        var catalog = factory.Services.GetRequiredService<RecoveredRuinExplorationCatalog>();
        var maximum = catalog.MaximumLevel(ruinId);
        Assert.Empty(Ok(protocol, session, await Post(protocol, prefix, session, "top"))["max_user_ruin_levels"]!.AsArray());
        var start = StartBody(gear, level: maximum);
        start["ruin_id"] = ruinId;
        var first = Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", start));
        Assert.True(JsonNode.DeepEquals(first, Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", start))));
        var win = new JsonObject { ["battle_result_type"] = 1 };
        var finished = Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", win));
        Assert.Equal("1", finished["is_first_clear"]!.GetValue<string>());
        AssertFirstRewards(finished, Enumerable.Range(1, maximum).SelectMany(level => catalog.Resolve(ruinId, level).FirstRewards));
        Assert.Equal(Enumerable.Range(1, maximum), (await SnapshotAsync(scope, session.Id))["first_reward_levels"]!
            .AsArray().Select(level => level!.GetValue<int>()));
        var progress = Assert.Single(Ok(protocol, session, await Post(protocol, prefix, session, "top"))["max_user_ruin_levels"]!.AsArray())!;
        Assert.Equal(ruinId.ToString(CultureInfo.InvariantCulture), progress["ruin_id"]!.GetValue<string>());
        Assert.Equal(maximum.ToString(CultureInfo.InvariantCulture), progress["ruin_level"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(finished, Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", win))));
        var running = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = false }));
        Assert.Equal(ruinId.ToString(CultureInfo.InvariantCulture), Assert.Single(running["running_user_ruins"]!.AsArray())!["ruin_id"]!.GetValue<string>());
        clock.Now = clock.Now.AddHours(14);
        var renewed = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        var rewards = Ok(protocol, renewed, await Post(protocol, prefix, renewed, "exploration_get_reward", operation: "six-ruins-reward"));
        Assert.NotEmpty(rewards["rewards"]!.AsArray());
        Assert.NotEmpty(rewards["drops"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(rewards, Ok(protocol, renewed, await Post(protocol, prefix, renewed, "exploration_get_reward", operation: "six-ruins-reward"))));
        var stopped = Ok(protocol, renewed, await Post(protocol, prefix, renewed, "exploration_finish", new JsonObject { ["ruin_id"] = ruinId }));
        Assert.Empty(stopped["running_user_ruins"]!.AsArray());
        Assert.Equal(maximum, await scope.ScalarAsync("SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id;", session.Id));
        start["ruin_level"] = 1;
        Ok(protocol, renewed, await Post(protocol, prefix, renewed, "battle_start", start));
        var lower = Ok(protocol, renewed, await Post(protocol, prefix, renewed, "battle_finish", win));
        Assert.Equal("0", lower["is_first_clear"]!.GetValue<string>());
        Assert.Empty(lower["first_achieve_rewards"]!.AsArray());
        Ok(protocol, renewed, await Post(protocol, prefix, renewed, "battle_start", start));
        var repeated = Ok(protocol, renewed, await Post(protocol, prefix, renewed, "battle_finish", win));
        Assert.Equal("0", repeated["is_first_clear"]!.GetValue<string>());
        Assert.Empty(repeated["first_achieve_rewards"]!.AsArray());
    }

    [Theory]
    [InlineData("/api", 948)]
    [InlineData("/api0000", 948)]
    [InlineData("/api", 3660)]
    [InlineData("/api0000", 3660)]
    [InlineData("/api", 7199)]
    [InlineData("/api0000", 7199)]
    public async Task LongWallClockRuin50FinishesOnceAndKeepsEquipmentReserved(string prefix, int elapsedSeconds)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        var start = StartBody(gear, 50);
        start["ruin_id"] = 120;
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", start));
        clock.Now = clock.Now.AddSeconds(elapsedSeconds);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", session.Id));
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT " + PostgresEquipmentUsageGuard.ExistsFor("@auth") + ";", connection);
            command.Parameters.AddWithValue("user_id", session.Id);
            command.Parameters.AddWithValue("auth", (long)gear);
            PostgresEquipmentUsageGuard.BindTime(command, RuinExplorationClock.FromProtocol(clock.Now));
            Assert.True((bool)(await command.ExecuteScalarAsync())!);
        }
        var win = new JsonObject { ["battle_result_type"] = 1 };
        var result = Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", win, "long-finish"));
        Assert.Equal("1", result["is_first_clear"]!.ToString());
        Assert.NotEmpty(result["first_achieve_rewards"]!.AsArray());
        Assert.Equal(50, await scope.ScalarAsync("SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id AND ruin_id=120;", session.Id));
        var paid = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='ruin';", session.Id);
        Assert.True(paid > 0);
        Assert.True(JsonNode.DeepEquals(result, Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", win, "long-finish"))));
        Assert.Equal(paid, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='ruin';", session.Id));
    }

    [Theory]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    public async Task AbandonedBattleExpiresWithoutRewardAndCanRestartAfterRelogin(string prefix, bool relogin)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear)));
        clock.Now = clock.Now.Add(ActiveBattleTicketStore.TicketLifetime);
        var renewed = relogin ? await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid) : session;
        var top = Ok(protocol, renewed, await Post(protocol, prefix, renewed, "top"));
        Assert.Equal("0", top["is_battle_finished"]!.GetValue<string>());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_progress WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='ruin';", session.Id));
        Error(await Post(protocol, prefix, renewed, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }), "ruin_result_conflict");
        Ok(protocol, renewed, await Post(protocol, prefix, renewed, "battle_start", StartBody(gear)));
        var loss = Ok(protocol, renewed, await Post(protocol, prefix, renewed, "battle_finish", new JsonObject { ["battle_result_type"] = 2 }));
        Assert.Empty(loss["first_achieve_rewards"]!.AsArray());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='ruin';", session.Id));
    }

    [Theory]
    [InlineData("/api", true)]
    [InlineData("/api0000", false)]
    public async Task ReloginReleasesUnfinishedBattleImmediatelyWithoutChangingExploration(string prefix, bool visitTop)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear)));
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = false }));
        var exploration = await ExplorationSnapshotAsync(scope, session.Id);
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='ruin';", session.Id);
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear, 20), "abandoned-start"));
        var renewed = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        Assert.NotEqual(session.SessionId, renewed.SessionId);
        Error(await Post(protocol, prefix, renewed, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }), "ruin_result_conflict");
        if (visitTop)
        {
            Ok(protocol, renewed, await protocol.PostEncryptedAsync($"{prefix}/user/preload", renewed.Key,
                new JsonObject(), renewed.UserId, renewed.Token, renewed.SessionId));
            var top = Ok(protocol, renewed, await Post(protocol, prefix, renewed, "top"));
            Assert.Equal("0", top["is_battle_finished"]!.GetValue<string>());
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", session.Id));
        }
        var starts = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            Post(protocol, prefix, renewed, "battle_start", StartBody(gear, 30), "renewed-start")));
        var opening = Ok(protocol, renewed, starts[0]);
        Assert.All(starts, start => Assert.True(JsonNode.DeepEquals(opening, Ok(protocol, renewed, start))));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND ruin_level=20 AND result_type=0 AND completed_at IS NOT NULL;", session.Id));
        Assert.True(JsonNode.DeepEquals(exploration, await ExplorationSnapshotAsync(scope, session.Id)));
        Assert.Equal(1, await scope.ScalarAsync("SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id AND ruin_id=1;", session.Id));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='ruin';", session.Id));
        Error(await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }), "unauthorized");
        Error(await Post(protocol, prefix, renewed, "battle_start", StartBody(gear, 20), "abandoned-start"), "ruin_operation_conflict");
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL AND ruin_level=30;", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SameSessionBattleRetriesRemainProtectedAndOldReceiptsCannotAffectNewBattle(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        var start = Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear), "old-start"));
        await scope.ExecuteAsync("UPDATE player_operations SET response_json=(response_json::jsonb->'response')::text WHERE user_id=@user_id AND route='ruin/battle_start' AND response_json::jsonb ? 'ruin_battle_ticket';", session.Id);
        Ok(protocol, session, await Post(protocol, prefix, session, "top"));
        Assert.True(JsonNode.DeepEquals(start, Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear), "old-start"))));
        Assert.True(JsonNode.DeepEquals(start, Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear)))));
        Error(await Post(protocol, prefix, session, "battle_start", StartBody(gear, 2)), "ruin_battle_running");
        var finish = new JsonObject { ["battle_result_type"] = 2 };
        var lost = Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", finish, "old-finish"));
        var renewed = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        Assert.True(JsonNode.DeepEquals(lost, Ok(protocol, renewed, await Post(protocol, prefix, renewed, "battle_finish", finish, "old-finish"))));
        Ok(protocol, renewed, await Post(protocol, prefix, renewed, "battle_start", StartBody(gear)));
        Error(await Post(protocol, prefix, renewed, "battle_start", StartBody(gear), "old-start"), "ruin_operation_conflict");
        Error(await Post(protocol, prefix, renewed, "battle_finish", finish, "old-finish"), "ruin_operation_conflict");
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='ruin';", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ReloginPreservesCompletedVictoryAndItsFinishReceiptForExploration(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", StartBody(gear)));
        var finish = new JsonObject { ["battle_result_type"] = 1 };
        var won = Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", finish, "victory"));
        // Preserve pre-upgrade durable receipts as well as the new ticket-bound format.
        await scope.ExecuteAsync("UPDATE player_operations SET response_json=(response_json::jsonb->'response')::text WHERE user_id=@user_id AND route='ruin/battle_finish' AND response_json::jsonb ? 'ruin_battle_ticket';", session.Id);
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        var renewed = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        var top = Ok(protocol, renewed, await Post(protocol, prefix, renewed, "top"));
        Assert.Equal("1", top["is_battle_finished"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(won, Ok(protocol, renewed, await Post(protocol, prefix, renewed, "battle_finish", finish, "victory"))));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Ok(protocol, renewed, await Post(protocol, prefix, renewed, "exploration_start", new JsonObject { ["is_update"] = false }));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_explorations WHERE user_id=@user_id AND stopped_at IS NULL;", session.Id));
    }

    [Theory]
    [InlineData("/api", 1)]
    [InlineData("/api0000", 5)]
    public async Task OwnedBonusFreezesAtBattleStartAcrossDeckEditsAndBothClaimPaths(string prefix, int rank)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(session.Id))[0];
        await scope.ExecuteAsync($"INSERT INTO player_units(user_id,unit_id,unit_rank) " +
            $"VALUES(@user_id,5201,{rank}),(@user_id,13101,{rank}),(@user_id,13201,{rank});", session.Id);

        Ok(protocol, session, await Post(protocol, prefix, session, "battle_start", BonusStartBody(gear)));
        var battle = await SnapshotAsync(scope, session.Id);
        Assert.Equal(2, battle["definition"]!["BonusPickCount"]!.GetValue<int>());
        Assert.Equal(4, battle["definition"]!["PickCount"]!.GetValue<int>());
        Assert.Equal(new[] { "201", "5201", "13101" }, battle["units"]!.AsArray()
            .Select(unit => unit!["unit_id"]!.GetValue<string>()).OrderBy(id => int.Parse(id, CultureInfo.InvariantCulture)));

        // The selected saved team changes while the battle is active. Rank also
        // changes, and the third eligible character remains owned but off deck.
        await SaveOrdinaryRuinDeckAsync(protocol, prefix, session, gear);
        await scope.ExecuteAsync("UPDATE player_units SET unit_rank=2 WHERE user_id=@user_id AND unit_id IN(5201,13101);", session.Id);
        Ok(protocol, session, await Post(protocol, prefix, session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        Ok(protocol, session, await Post(protocol, prefix, session, "exploration_start", new JsonObject { ["is_update"] = false }));
        var run = await ExplorationSnapshotAsync(scope, session.Id);
        Assert.Equal(2, run["reward_json"]!["BonusPickCount"]!.GetValue<int>());
        await UseSingleCoinDropAsync(scope, session.Id);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) VALUES(@user_id,2201,40020001,2);", session.Id);
        var before = await CoinBalanceAsync(scope, session.Id);
        var cursor = run["reward_at"]!.ToJsonString();
        var keyRequest = new JsonObject
        {
            ["ruin_id"] = 101,
            ["item_infos"] = new JsonArray(new JsonObject { ["item_id"] = "40020001", ["use_num"] = "2" })
        };
        var keys = Ok(protocol, session, await Post(protocol, prefix, session, "use_item", keyRequest, "bonus-keys"));
        Assert.Equal(12, ResponseAmount(keys));
        Assert.Equal(before + 12, await CoinBalanceAsync(scope, session.Id));
        Assert.Equal(cursor, (await ExplorationSnapshotAsync(scope, session.Id))["reward_at"]!.ToJsonString());
        Assert.True(JsonNode.DeepEquals(keys, Ok(protocol, session,
            await Post(protocol, prefix, session, "use_item", keyRequest, "bonus-keys"))));
        Assert.Equal(before + 12, await CoinBalanceAsync(scope, session.Id));

        clock.Now = clock.Now.AddHours(12);
        var timed = Ok(protocol, session, await Post(protocol, prefix, session, "exploration_get_reward", operation: "bonus-timed"));
        Assert.Equal(6, ResponseAmount(timed));
        Assert.Equal(before + 18, await CoinBalanceAsync(scope, session.Id));
        Assert.True(JsonNode.DeepEquals(timed, Ok(protocol, session,
            await Post(protocol, prefix, session, "exploration_get_reward", operation: "bonus-timed"))));
        Assert.Equal(before + 18, await CoinBalanceAsync(scope, session.Id));
        Assert.Equal(3, await scope.ScalarAsync("SELECT claimed_cycles FROM player_ruin_explorations WHERE user_id=@user_id;", session.Id));
    }

    [Fact]
    public async Task DuplicateForeignAndGuestCharactersCannotCreateABonusBattle()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var foreign = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,5201,4);", session.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,13101,4);", foreign.Id);

        var duplicate = BonusStartBody(0);
        duplicate["deck"] = new JsonArray(Position(1, 5201, 0), Position(2, 5201, 0));
        Error(await Post(protocol, "/api", session, "battle_start", duplicate), "invalid_ruin_battle_deck");
        var notOwned = BonusStartBody(0);
        notOwned["deck"] = new JsonArray(Position(1, 5201, 0), Position(2, 13101, 0));
        Error(await Post(protocol, "/api", session, "battle_start", notOwned), "deck_unit_not_owned");
        var guest = BonusStartBody(0);
        var guestPosition = Position(1, 5201, 0);
        guestPosition["mercenary"] = new JsonObject { ["unit_id"] = 13101 };
        guest["deck"] = new JsonArray(guestPosition);
        Error(await Post(protocol, "/api", session, "battle_start", guest), "invalid_battle_start_mercenary");
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_explorations WHERE user_id=@user_id;", session.Id));
    }

    [Fact]
    public async Task EquipmentAndOwnedCharactersOutsideTheDeckDoNotAddBonus()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var gear = (await scope.SeedAsync(session.Id))[0];
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,5201,4);", session.Id);
        var request = StartBody(gear);
        request["ruin_id"] = 101;
        Ok(protocol, session, await Post(protocol, "/api", session, "battle_start", request));
        Assert.Equal(0, (await SnapshotAsync(scope, session.Id))["definition"]!["BonusPickCount"]!.GetValue<int>());
        Ok(protocol, session, await Post(protocol, "/api", session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
        Ok(protocol, session, await Post(protocol, "/api", session, "exploration_start", new JsonObject { ["is_update"] = false }));
        await UseSingleCoinDropAsync(scope, session.Id);
        var before = await CoinBalanceAsync(scope, session.Id);
        clock.Now = clock.Now.AddHours(12);
        var claim = Ok(protocol, session, await Post(protocol, "/api", session, "exploration_get_reward"));
        Assert.Equal(4, ResponseAmount(claim));
        Assert.Equal(before + 4, await CoinBalanceAsync(scope, session.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldSavedRunRestoresBonusFromItsFrozenOwnedDeckAfterRebuild(bool explicitNull)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        SupportTestSession session;
        using (var factory = scope.Factory(clock.Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
            var gear = (await scope.SeedAsync(session.Id))[0];
            await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) " +
                "VALUES(@user_id,5201,4),(@user_id,13101,4),(@user_id,13201,4);", session.Id);
            Ok(protocol, session, await Post(protocol, "/api", session, "battle_start", BonusStartBody(gear)));
            Ok(protocol, session, await Post(protocol, "/api", session, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }));
            Ok(protocol, session, await Post(protocol, "/api", session, "exploration_start", new JsonObject { ["is_update"] = false }));
            await UseSingleCoinDropAsync(scope, session.Id);
            await SaveOrdinaryRuinDeckAsync(protocol, "/api", session, gear);
            // The current inventory now has one different eligible character;
            // the old run must restore two from its own winning snapshot.
            await scope.ExecuteAsync("DELETE FROM player_units WHERE user_id=@user_id AND unit_id IN(5201,13101);", session.Id);
            await scope.ExecuteAsync(explicitNull
                ? "UPDATE player_ruin_explorations SET reward_json=jsonb_set(reward_json,'{BonusPickCount}','null'::jsonb) WHERE user_id=@user_id;"
                : "UPDATE player_ruin_explorations SET reward_json=reward_json-'BonusPickCount' WHERE user_id=@user_id;", session.Id);
            var old = await ExplorationSnapshotAsync(scope, session.Id);
            Assert.Null(old["reward_json"]!["BonusPickCount"]);
            Assert.Equal(new[] { "201", "5201", "13101" }, old["deck_json"]!["units"]!.AsArray()
                .Select(unit => unit!["unit_id"]!.GetValue<string>()).OrderBy(id => int.Parse(id, CultureInfo.InvariantCulture)));
        }

        using var rebuilt = scope.Factory(clock.Configure);
        var next = new ProtocolTestClient(rebuilt.CreateClient());
        var renewed = await MercenarySupportTestScope.LoginAsync(next, "/api", session.Uuid);
        var top = Ok(next, renewed, await Post(next, "/api", renewed, "top"));
        Assert.Equal(3, Assert.Single(top["running_user_ruins"]!.AsArray())!["deck_info"]!["units"]!.AsArray().Count);
        var before = await CoinBalanceAsync(scope, session.Id);
        clock.Now = clock.Now.AddHours(12);
        var claim = Ok(next, renewed, await Post(next, "/api", renewed, "exploration_get_reward", operation: "old-bonus-timed"));
        Assert.Equal(6, ResponseAmount(claim));
        Assert.Equal(before + 6, await CoinBalanceAsync(scope, session.Id));
        Assert.True(JsonNode.DeepEquals(claim, Ok(next, renewed,
            await Post(next, "/api", renewed, "exploration_get_reward", operation: "old-bonus-timed"))));
        Assert.Equal(before + 6, await CoinBalanceAsync(scope, session.Id));
    }

    private static JsonObject BonusStartBody(int gear) => new()
    {
        ["ruin_id"] = 101, ["ruin_level"] = 1, ["prologue_unit_id"] = 5201,
        ["deck"] = new JsonArray(Position(1, 5201, 0), Position(2, 13101, 0), Position(3, 201, gear))
    };

    private static async Task SaveOrdinaryRuinDeckAsync(ProtocolTestClient protocol, string prefix, SupportTestSession session, int gear)
    {
        var body = new JsonObject { ["decks"] = new JsonArray(RuinDeckPolicyTests.Deck(101, 1, 201, gear)) };
        var response = await protocol.PostEncryptedAsync($"{prefix}/deck/save_ruin_decks", session.Key,
            body, session.UserId, session.Token, session.SessionId);
        Ok(protocol, session, response);
    }

    private static Task UseSingleCoinDropAsync(MercenarySupportTestScope scope, long userId) =>
        // Keep the real frozen draw count and use one deterministic reward to
        // observe every draw in the protocol and persisted balance, without RNG.
        scope.ExecuteAsync("UPDATE player_ruin_explorations SET reward_json=" +
            "jsonb_set(jsonb_set(reward_json,'{FixedRewards}','[]'::jsonb),'{Drops}'," +
            "'[{\"AssortmentType\":10000,\"AssetId\":0,\"Amount\":1,\"WeightStart\":1,\"WeightEnd\":1}]'::jsonb) " +
            "WHERE user_id=@user_id;", userId);

    private static Task UseSingleSynonymDropAsync(MercenarySupportTestScope scope, long userId) =>
        scope.ExecuteAsync("UPDATE player_ruin_explorations SET reward_json=" +
            "jsonb_set(jsonb_set(reward_json,'{FixedRewards}','[]'::jsonb),'{Drops}'," +
            "'[{\"AssortmentType\":2602,\"AssetId\":11001,\"Amount\":2,\"WeightStart\":1,\"WeightEnd\":1}]'::jsonb) " +
            "WHERE user_id=@user_id;", userId);

    private static Task<long> RuinAssetBalanceAsync(MercenarySupportTestScope scope, long userId, int type, long id) =>
        scope.ScalarAsync("SELECT COALESCE(SUM(amount),0) FROM player_asset_balances " +
            $"WHERE user_id=@user_id AND assortment_type={type} AND asset_id={id};", userId);

    private static void AssertSynonymDrop(JsonObject body, long copies)
    {
        Assert.Empty(body["rewards"]!.AsArray());
        var drop = Assert.Single(body["drops"]!.AsArray())!;
        Assert.Equal("2602", drop["any_type"]!.GetValue<string>());
        Assert.Equal("11001", drop["any_id"]!.GetValue<string>());
        Assert.Equal(copies, Amount(body["drops"]!.AsArray(), "2602", "11001"));
        Assert.Contains(body["user_synonyms"]!.AsArray(), row => row!["synonym_id"]!.GetValue<string>() == "11001");
    }

    private static Task<long> CoinBalanceAsync(MercenarySupportTestScope scope, long userId) =>
        scope.ScalarAsync("SELECT COALESCE(SUM(amount),0) FROM player_asset_balances " +
            "WHERE user_id=@user_id AND assortment_type=10000 AND asset_id=0;", userId);

    private static JsonObject StartBody(int gear, int level = 1, int otherGear = 0)
    {
        var deck = new JsonArray(Position(1, 201, gear));
        if (otherGear != 0) deck.Add(Position(2, 101, otherGear));
        return new JsonObject
        {
            ["ruin_id"] = 1, ["ruin_level"] = level, ["prologue_unit_id"] = 201, ["deck"] = deck
        };
    }

    private static JsonObject Position(int pos, int unit, int gear) => new()
    {
        ["pos"] = pos, ["unit_id"] = unit,
        ["equipments"] = new JsonArray(Equipment(1, gear), Equipment(2, 0), Equipment(3, 0), Equipment(4, 0)),
        ["mercenary"] = null
    };

    private static JsonObject Equipment(int slot, int auth) => new() { ["slot"] = slot, ["auth_id"] = auth };

    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient protocol, string prefix, SupportTestSession session,
        string route, JsonObject? body = null, string? operation = null) => protocol.PostEncryptedAsync(
            $"{prefix}/ruin/{route}", session.Key, body ?? new JsonObject(), session.UserId, session.Token, session.SessionId,
            operationId: operation);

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

    private static long Amount(JsonArray rows, string type, string id) => rows.Where(row => row!["any_type"]!.GetValue<string>() == type &&
        row["any_id"]!.GetValue<string>() == id).Sum(row => long.Parse(row!["any_num"]!.GetValue<string>(), CultureInfo.InvariantCulture));

    private static long ResponseAmount(JsonObject body) => body["rewards"]!.AsArray().Concat(body["drops"]!.AsArray())
        .Sum(row => long.Parse(row!["any_num"]!.GetValue<string>(), CultureInfo.InvariantCulture));

    private static void AssertNumericStrings(JsonObject body, params string[] names) => Assert.All(names, name =>
        Assert.True(long.TryParse(body[name]!.GetValue<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _), name));

    private static async Task<JsonObject> SnapshotAsync(MercenarySupportTestScope scope, long userId)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT snapshot::text FROM player_ruin_battles " +
            "WHERE user_id=@user_id ORDER BY battle_sequence DESC LIMIT 1;", connection);
        command.Parameters.AddWithValue("user_id", userId);
        return JsonNode.Parse((string)(await command.ExecuteScalarAsync())!)!.AsObject();
    }

    private static async Task<JsonObject> ExplorationSnapshotAsync(MercenarySupportTestScope scope, long userId, int ruinId = 0)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT row_to_json(r)::text FROM player_ruin_explorations r WHERE user_id=@user_id" +
            (ruinId == 0 ? ";" : " AND ruin_id=@ruin_id;"), connection);
        command.Parameters.AddWithValue("user_id", userId);
        if (ruinId != 0) command.Parameters.AddWithValue("ruin_id", ruinId);
        return JsonNode.Parse((string)(await command.ExecuteScalarAsync())!)!.AsObject();
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2030, 5, 6, 3, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        public void Configure(IWebHostBuilder builder)
        {
            builder.UseSetting("Ruin:EnableExploration", "true");
            builder.UseSetting("LostFlag:CompatibilityServerTime", "2030-05-06T03:00:00+00:00");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(this);
            });
        }
    }
}
