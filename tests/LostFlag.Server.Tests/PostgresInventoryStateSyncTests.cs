using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresInventoryStateSyncTests
{
    private const long Material = 4000601;

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task SynonymSlotSpendingPublishesZeroAndReplaysWithoutSpendingAgain(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<RecoveredSynonymCatalog>();
        var unlock = SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId;
        var levelup = SynonymSlotGameSettingsProjectionPolicy.SlotLevelUpItemId;
        await scope.ExecuteAsync("UPDATE player_units SET unit_rank=5 WHERE user_id=@user_id AND unit_id=201;", session.Id);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances " +
            "(user_id,assortment_type,asset_id,amount,updated_at) VALUES " +
            $"(@user_id,2201,{unlock},{catalog.Slot(1).UnlockCost},NOW())," +
            $"(@user_id,2201,{levelup},{catalog.SlotLevel(2).Cost},NOW()) " +
            "ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;", session.Id);
        await Spend("unlock_synonym_slot", new() { ["unit_id"] = 201, ["slot"] = 1 }, unlock);
        await Spend("level_up_synonym_slot", new() { ["unit_id"] = 201, ["slot"] = 1, ["level"] = 2 }, levelup);

        async Task Spend(string route, JsonObject request, long itemId)
        {
            var first = await Post();
            AssertInventory(first, itemId, "0");
            Assert.True(JsonNode.DeepEquals(first, await Post()));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COALESCE(SUM(amount),0) FROM player_asset_balances " +
                $"WHERE user_id=@user_id AND assortment_type=2201 AND asset_id={itemId};", session.Id));

            async Task<JsonObject> Post()
            {
                var result = await protocol.PostEncryptedAsync($"{prefix}/unit/{route}", session.Key,
                    request.DeepClone().AsObject(), session.UserId, session.Token, session.SessionId,
                    operationId: route);
                Assert.True(result.StatusCode == HttpStatusCode.OK, result.Envelope.ToJsonString());
                return protocol.DecryptResponseBody(result, session.Key);
            }
        }
    }

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task ItemSaleReturnsExhaustedInventoryFromPostgresAndReplaysAcrossPrefixes(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        const long book = 3000001;
        await scope.ExecuteAsync("INSERT INTO player_asset_balances " +
            "(user_id,assortment_type,asset_id,amount,updated_at) " +
            $"VALUES(@user_id,2201,{book},7,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) " +
            "DO UPDATE SET amount=7;", session.Id);
        var first = await Sell(prefix);
        AssertInventory(first, book, "0");
        Assert.True(JsonNode.DeepEquals(first, await Sell(prefix == "/api" ? "/api0000" : "/api")));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COALESCE(SUM(amount),0) FROM player_asset_balances " +
            $"WHERE user_id=@user_id AND assortment_type=2201 AND asset_id={book};", session.Id));

        async Task<JsonObject> Sell(string path)
        {
            var result = await protocol.PostEncryptedAsync($"{path}/item/sale", session.Key,
                new JsonObject { ["user_id"] = session.UserId, ["uuid"] = session.Uuid,
                    ["item_id"] = book, ["num"] = 7, ["request_id"] = "sell-all-books" },
                session.UserId, session.Token, session.SessionId);
            Assert.True(result.StatusCode == HttpStatusCode.OK, result.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(result, session.Key);
        }
    }

    private static void AssertInventory(JsonObject body, long id, string quantity)
    {
        var row = Assert.Single(body["user_items"]!.AsArray(), item =>
            item!["item_id"]!.GetValue<string>() == id.ToString(CultureInfo.InvariantCulture))!;
        Assert.Equal(quantity, row["item_num"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task ContractAndAwakeningMissionsUseSeparateLevelsAndCanClaimExistingProgress(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            builder.UseEnvironment("ReleaseCandidate");
            builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        const int unit = 801;
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,promotion_level) " +
            $"VALUES(@user_id,{unit},3,4) ON CONFLICT(user_id,unit_id) " +
            "DO UPDATE SET unit_rank=3,promotion_level=4;", session.Id);
        var catalog = factory.Services.GetRequiredService<CharacterMissionCatalog>();
        var missions = catalog.GetMissionsForUnit(unit);
        var awakening4 = Assert.Single(missions, m => m.ConditionType == 203 && m.ConditionValue == 4).MissionId;
        var awakening5 = Assert.Single(missions, m => m.ConditionType == 203 && m.ConditionValue == 5).MissionId;
        var contract4 = Assert.Single(missions, m => m.ConditionType == 204 && m.ConditionValue == 4).MissionId;
        var contract5 = Assert.Single(missions, m => m.ConditionType == 204 && m.ConditionValue == 5).MissionId;
        var contract6 = Assert.Single(missions, m => m.ConditionType == 204 && m.ConditionValue == 6).MissionId;
        var initial = await List();
        AssertMission(initial, awakening4, "1", "3");
        AssertMission(initial, contract4, "2", "4");
        var premature = await protocol.PostEncryptedAsync($"{prefix}/mission/reward_gain", session.Key,
            new JsonObject { ["mission_ids"] = new JsonArray(awakening4) }, session.UserId,
            session.Token, session.SessionId, operationId: "awakening-not-yet");
        Assert.Equal(HttpStatusCode.BadRequest, premature.StatusCode);

        await scope.ExecuteAsync($"UPDATE player_units SET unit_rank=4,promotion_level=5 " +
            $"WHERE user_id=@user_id AND unit_id={unit};", session.Id);
        var updated = await List();
        AssertMission(updated, awakening4, "2", "4");
        AssertMission(updated, awakening5, "1", "4");
        AssertMission(updated, contract5, "2", "5");
        AssertMission(updated, contract6, "1", "5");
        var claimed = await Claim(protocol, session, prefix, contract5, "contract-five");
        Assert.Equal("3", claimed["user_missions"]![0]!["status"]!.GetValue<string>());
        Assert.Equal("5", claimed["user_missions"]![0]!["progress"]!.GetValue<string>());
        await Claim(protocol, session, prefix, awakening4, "already-raised-to-four-stars");
        await scope.ExecuteAsync($"UPDATE player_units SET unit_rank=5 " +
            $"WHERE user_id=@user_id AND unit_id={unit};", session.Id);
        var awakened = await List();
        AssertMission(awakened, awakening5, "2", "5");
        AssertMission(awakened, contract6, "1", "5");
        await Claim(protocol, session, prefix, awakening5, "awakening-five");

        async Task<JsonArray> List()
        {
            var response = await protocol.PostEncryptedAsync($"{prefix}/mission/unit_mission_list", session.Key,
                new JsonObject { ["unit_id"] = unit }, session.UserId, session.Token, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, session.Key)["missions"]!.AsArray();
        }
    }

    private static void AssertMission(JsonArray rows, int id, string status, string progress)
    {
        var row = Assert.Single(rows, row => row!["mission_id"]!.GetValue<string>() ==
            id.ToString(CultureInfo.InvariantCulture))!;
        Assert.Equal(status, row["status"]!.GetValue<string>());
        Assert.Equal(progress, row["progress"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api", 1)] [InlineData("/api0000", 1)]
    [InlineData("/api", 2)] [InlineData("/api0000", 2)]
    public async Task PresentClaimsPublishCombinedInventoryInTheSavedReceiveResponse(string prefix, int count)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPresentboxStore>();
        var posted = DateTimeOffset.UtcNow.AddMinutes(-1);
        var slots = new JsonArray();
        for (var i = 0; i < count; i++)
        {
            var delivery = await store.DeliverAsync(new PresentboxDeliveryCommand(session.Id,
                $"inventory:{Guid.NewGuid():N}", "inventory_test", 1, 2201, Material, 3,
                "Inventory reward", posted, null, null), CancellationToken.None);
            slots.Add(delivery.Item!.SlotId);
        }
        var request = new JsonObject
        {
            ["slots"] = slots,
            ["posted_time_latest"] = PresentboxPolicy.FormatProtocolTime(posted)
        };
        var result = await Receive();
        var item = Assert.Single(result["user_items"]!.AsArray(), row =>
            row!["item_id"]!.GetValue<string>() == Material.ToString(CultureInfo.InvariantCulture))!;
        Assert.Equal((count * 3).ToString(CultureInfo.InvariantCulture), item["item_num"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(result, await Receive()));

        async Task<JsonObject> Receive()
        {
            var response = await protocol.PostEncryptedAsync($"{prefix}/presentbox/receive", session.Key,
                request.DeepClone().AsObject(), session.UserId, session.Token, session.SessionId,
                operationId: "receive-material");
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    [Theory]
    [InlineData("/api", false)] [InlineData("/api0000", false)]
    [InlineData("/api", true)] [InlineData("/api0000", true)]
    public async Task CrossCharacterClaimsUpdateSevenToTenWithoutHomeAndReplaySavedInventory(
        string prefix, bool explicitOperation)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject first;
        var operation = explicitOperation ? "claim-first-material" : null;
        var cache = new Dictionary<long, long> { [Material] = 7 };
        using (var factory = scope.Factory(Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id) VALUES(@user_id,202) " +
                "ON CONFLICT DO NOTHING;", session.Id);
            await scope.ExecuteAsync("INSERT INTO player_asset_balances " +
                "(user_id,assortment_type,asset_id,amount,updated_at) " +
                $"VALUES(@user_id,2201,{Material},7,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) " +
                "DO UPDATE SET amount=7;", session.Id);

            first = await Claim(protocol, session, prefix, 402010101, operation);
            Merge(first);
            Assert.Equal(10, cache[Material]);
            Assert.Equal("1", CharacterBadge(first, "202"));
            var second = await Claim(protocol, session, prefix, 402020101, "claim-second-material");
            Merge(second);
            Assert.Equal(13, cache[Material]);
            var replay = await Claim(protocol, session,
                prefix == "/api" ? "/api0000" : "/api", 402010101, operation);
            AssertReceiptReplay(first, replay);
        }
        using (var factory = scope.Factory(Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            AssertReceiptReplay(first, await Claim(protocol, session, prefix, 402010101, operation));
        }
        Assert.Equal(13, await scope.ScalarAsync("SELECT amount FROM player_asset_balances " +
            $"WHERE user_id=@user_id AND assortment_type=2201 AND asset_id={Material};", session.Id));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_character_mission_claims " +
            "WHERE user_id=@user_id;", session.Id));

        static string CharacterBadge(JsonObject body, string unitId) =>
            body["notifications"]!.AsArray().Single(row => row!["type"]!.GetValue<string>() == "12")!
                ["data"]!.AsArray().Single(row => row!["category"]!.GetValue<string>() == unitId)!
                ["count"]!.GetValue<string>();

        static void AssertReceiptReplay(JsonObject first, JsonObject replay)
        {
            // Reward receipts stay immutable, while mission badges reflect current claims.
            Assert.Equal("0", CharacterBadge(replay, "202"));
            var expected = first.DeepClone().AsObject();
            var actual = replay.DeepClone().AsObject();
            expected.Remove("notifications");
            actual.Remove("notifications");
            Assert.True(JsonNode.DeepEquals(expected, actual),
                $"First={expected.ToJsonString()} Replay={actual.ToJsonString()}");
        }

        void Merge(JsonObject body)
        {
            foreach (var item in body["user_items"]!.AsArray())
                cache[long.Parse(item!["item_id"]!.GetValue<string>(), CultureInfo.InvariantCulture)] =
                    long.Parse(item["item_num"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        }
    }

    private static async Task<JsonObject> Claim(ProtocolTestClient protocol, SupportTestSession session,
        string prefix, int mission, string? operation)
    {
        var result = await protocol.PostEncryptedAsync($"{prefix}/mission/reward_gain", session.Key,
            new JsonObject { ["mission_ids"] = new JsonArray(mission) }, session.UserId,
            session.Token, session.SessionId, operationId: operation);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        return protocol.DecryptResponseBody(result, session.Key);
    }

    private static void Configure(IWebHostBuilder builder)
    {
        builder.UseEnvironment("ReleaseCandidate");
        builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<CharacterMissionCatalog>();
            services.AddSingleton(CharacterMissionCatalog.LoadJson(new JsonObject
            {
                ["revision"] = CharacterMissionCatalog.Revision,
                ["sourcePackageMetadata"] = new JsonObject { ["fixture"] = "shared-inventory" },
                ["groups"] = new JsonArray(Group(201, 4020101), Group(202, 4020201))
            }.ToJsonString()));
        });
    }

    private static JsonObject Group(int unit, int group) => new()
    {
        ["groupId"] = group, ["unitId"] = unit, ["priority"] = 0, ["resetType"] = 0,
        ["missions"] = new JsonArray(new JsonObject
        {
            ["missionId"] = group * 100 + 1, ["sortNo"] = 1, ["description"] = "Shared material reward",
            ["conditionType"] = 202, ["conditionId"] = unit, ["conditionValue"] = 1,
            ["subConditionType"] = 0, ["subCondition"] = "",
            ["rewardType"] = 2201, ["rewardId"] = Material, ["rewardNum"] = 3,
            ["unlockConditionType"] = 0, ["unlockConditionId"] = 0, ["unlockConditionValue"] = 0
        })
    };
}
