using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

// TestServer exercises the encrypted native HTTP contract, not Unity combat execution.
public sealed class PostgresMainlineGameplayAcceptanceTests
{
    // Batches keep each case within the bounded test-runner timeout. Together
    // they cover all 423 stages; only prior batches are seeded as cleared.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(27)]
    [InlineData(28)]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(34)]
    [InlineData(35)]
    public async Task PublishedStageBatchAcceptsSupportSettlesAndSkipsOnceAcrossNativePrefixesAndRelogin(int batch)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(EnableGameplay);
        var services = factory.Services;
        await services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            $"mainline-gameplay-{Guid.NewGuid():N}", "activity-test", DateTimeOffset.UtcNow.AddMinutes(-10),
            CancellationToken.None, mainlineRevision: MainlineReleaseCatalog.Revision,
            playerGrowthRevision: BattleGrowthCatalog.RevisionId);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api0000");
        var settlement = services.GetRequiredService<IBattleSettlementStore>();
        await settlement.GetStaminaAsync(borrower.Id, CancellationToken.None);
        await scope.SeedAsync(borrower.Id);
        var gear = (await scope.SeedAsync(owner.Id))[0];
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,501,4);", owner.Id);
        await scope.ExecuteAsync("DELETE FROM player_units WHERE user_id=@user_id AND unit_id=501; " +
            "INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,301,4),(@user_id,401,4); " +
            // Test-only assets avoid recovery UI between attempts; production
            // stamina rules and settlement debits remain in effect.
            "UPDATE player_battle_stamina SET current_stamina=5000 WHERE user_id=@user_id;", borrower.Id);
        var saved = await PostAsync(protocol, "/api0000", owner, "mercenary/start",
            PostgresMercenarySupportEndpointTests.Selection((1, 501, gear, 0)), "publish-support");
        var supportAuth = int.Parse(saved["user_mercenaries"]![0]!["auth_id"]!.GetValue<string>());
        var grant = await services.GetRequiredService<IPlayerAssetTransactionStore>().TransactAsync(
            new(borrower.Id, "acceptance-skip-tickets", "acceptance-skip-tickets", "local_test", 0,
                [new(OrdinaryBattleSkipPolicy.SkipTicketAssortmentType, OrdinaryBattleSkipPolicy.SkipTicketItemId, 423)],
                "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, grant.Status);
        var deck = await services.GetRequiredService<IPlayerStore>().ReplaceNormalDecksAsync(
            borrower.Id, borrower.Token, borrower.SessionId,
            [new PlayerDeckRecord(1, [new PlayerDeckPositionRecord(1, 101)])], CancellationToken.None);
        Assert.NotNull(deck);

        var stages = MainlineReleaseCatalog.PublishedStageIds.Order().ToArray();
        Assert.Equal(423, stages.Length);
        // Publication alone must not bypass the chapter prerequisite.
        var locked = await protocol.PostEncryptedAsync("/api/quest/battle_start", borrower.Key,
            StartBody(borrower, owner, supportAuth, QuestOptions.Q1303NormalStageId),
            borrower.UserId, borrower.Token, borrower.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        Assert.Equal("battle_start_stage_locked", locked.Envelope["error"]!["code"]!.GetValue<string>());

        const int batchSize = 12;
        var priorStages = stages.Take(batch * batchSize).ToArray();
        if (priorStages.Length > 0)
            await scope.ExecuteAsync(
                "INSERT INTO player_stage_progress(user_id,stage_id,clear_count,is_cleared,mission_mask,first_cleared_at,last_cleared_at) " +
                $"SELECT @user_id,stage_id,1,TRUE,7,NOW(),NOW() FROM unnest(ARRAY[{string.Join(',', priorStages)}]) AS stage_id;",
                borrower.Id);
        stages = stages.Skip(batch * batchSize).Take(batchSize).ToArray();
        Assert.NotEmpty(stages);

        var catalog = services.GetRequiredService<MainlineStageLedgerCatalog>();
        var progress = services.GetRequiredService<IStageMissionProgressReader>();
        for (var index = 0; index < stages.Length; index++)
        {
            var stageId = stages[index];
            var prefix = index % 2 == 0 ? "/api" : "/api0000";
            if (stageId == QuestOptions.Q1303NormalStageId || index == stages.Length - 1)
                borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix, borrower.Uuid);
            var startBody = StartBody(borrower, owner, supportAuth, stageId);
            var start = await PostAsync(protocol, prefix, borrower, "quest/battle_start", startBody);
            Assert.True(JsonNode.DeepEquals(start,
                await PostAsync(protocol, prefix, borrower, "quest/battle_start", startBody)));
            var ticket = Assert.IsType<BattleTicketSnapshot>(await settlement.GetTicketAsync(
                borrower.Id, borrower.SessionId, DateTimeOffset.UtcNow, CancellationToken.None));
            Assert.Equal(stageId, ticket.StageId);
            Assert.NotNull(ticket.DropSnapshot);
            Assert.Single(ticket.Deck, position => position.Mercenary is not null);
            var combat = Assert.IsType<BattleStageCombatSnapshot>(ticket.CombatSnapshot);
            Assert.Equal(catalog.Stages.Single(stage => stage.StageId == stageId).EnemyDeckId, combat.EnemyDeckId);
            var finishBody = FinishBody(borrower, combat, index);
            var finish = await PostAsync(protocol, prefix, borrower, "quest/battle_finish", finishBody);
            Assert.True(JsonNode.DeepEquals(finish,
                await PostAsync(protocol, prefix, borrower, "quest/battle_finish", finishBody)));
            Assert.DoesNotContain(finish["user_units"]!.AsArray(), row => row!["unit_id"]!.GetValue<string>() == "501");
            var afterBattle = Assert.IsType<BattleStageProgressState>(await progress.GetStageProgressAsync(
                borrower.Id, stageId, CancellationToken.None));
            Assert.True(afterBattle.IsCleared, $"Stage {stageId} was not cleared by battle_finish.");
            Assert.Equal(7, afterBattle.MissionMask);
            var skipBody = new JsonObject { ["stage_id"] = stageId, ["deck_id"] = 1, ["skip_num"] = 1 };
            var operation = $"all-mainline-skip-{stageId}";
            var skip = await PostAsync(protocol, prefix, borrower, "quest/battle_skip", skipBody, operation);
            Assert.True(JsonNode.DeepEquals(skip,
                await PostAsync(protocol, prefix, borrower, "quest/battle_skip", skipBody, operation)));
            var afterSkip = (await progress.GetStageProgressAsync(borrower.Id, stageId, CancellationToken.None))!;
            Assert.Equal(afterBattle.ClearCount + 1, afterSkip.ClearCount);
        }

        // A skip creates its own completed settlement ticket as well as the
        // ordinary skip operation; replay must create neither a third ticket
        // nor another support use.
        Assert.Equal(stages.Length * 2, await scope.ScalarAsync("SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id AND state='completed';", borrower.Id));
        Assert.Equal(stages.Length, await scope.ScalarAsync("SELECT COUNT(*) FROM ordinary_battle_skip_operations WHERE user_id=@user_id;", borrower.Id));
        Assert.Equal(stages.Length, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_battle_uses WHERE borrower_user_id=@user_id AND settled_at IS NOT NULL;", borrower.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=501;", borrower.Id));
        Assert.Equal(0, (await settlement.GetStaminaAsync(borrower.Id, CancellationToken.None)).ReservedStamina);
        using var rebuilt = scope.Factory(EnableGameplay);
        var next = new ProtocolTestClient(rebuilt.CreateClient());
        var renewed = await MercenarySupportTestScope.LoginAsync(next, "/api0000", borrower.Uuid);
        var home = await PostAsync(next, "/api0000", renewed, "user/home", new());
        Assert.All(stages, id => Assert.Contains(home["user_stages"]!.AsArray(), row =>
            row!["stage_id"]!.GetValue<string>() == id.ToString() && row["is_cleared"]!.GetValue<string>() == "1"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task Stage13ThreeReplaysFrozenSupportAfterOwnerClearsAndChangesStats(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(EnableGameplay);
        await factory.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            $"q1303-support-{Guid.NewGuid():N}", "activity-test", DateTimeOffset.UtcNow.AddMinutes(-10),
            CancellationToken.None, mainlineRevision: MainlineReleaseCatalog.Revision,
            playerGrowthRevision: BattleGrowthCatalog.RevisionId);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(borrower.Id);
        var gear = (await scope.SeedAsync(owner.Id))[0];
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,501,4);", owner.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,301,4),(@user_id,401,4); " +
            "INSERT INTO player_stage_progress(user_id,stage_id,clear_count,is_cleared,mission_mask,first_cleared_at,last_cleared_at) " +
            "VALUES(@user_id,110111210,1,TRUE,1,NOW(),NOW());", borrower.Id);
        var save = await PostAsync(protocol, prefix, owner, "mercenary/start",
            PostgresMercenarySupportEndpointTests.Selection((1, 501, gear, 0)));
        var authId = int.Parse(save["user_mercenaries"]![0]!["auth_id"]!.GetValue<string>());
        var startBody = StartBody(borrower, owner, authId, QuestOptions.Q1303NormalStageId);
        var start = await PostAsync(protocol, prefix, borrower, "quest/battle_start", startBody);
        var store = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var before = (await store.GetTicketAsync(borrower.Id, borrower.SessionId, DateTimeOffset.UtcNow, CancellationToken.None))!;
        await PostAsync(protocol, prefix, owner, "mercenary/start", PostgresMercenarySupportEndpointTests.Selection());
        await scope.ExecuteAsync("UPDATE player_units SET level=77 WHERE user_id=@user_id AND unit_id=501; " +
            "UPDATE player_equipments SET level=9 WHERE user_id=@user_id AND auth_id=@auth_id;", owner.Id, gear);
        using var rebuilt = scope.Factory(EnableGameplay);
        var next = new ProtocolTestClient(rebuilt.CreateClient());
        Assert.True(JsonNode.DeepEquals(start, await PostAsync(next, prefix, borrower, "quest/battle_start", startBody)));
        var after = (await rebuilt.Services.GetRequiredService<IBattleSettlementStore>().GetTicketAsync(
            borrower.Id, borrower.SessionId, DateTimeOffset.UtcNow, CancellationToken.None))!;
        Assert.Equal(JsonSerializer.Serialize(before.Deck), JsonSerializer.Serialize(after.Deck));
        var result = await PostAsync(next, prefix, borrower, "quest/battle_finish", FinishBody(borrower, after.CombatSnapshot!, 1));
        Assert.True(JsonNode.DeepEquals(result, await PostAsync(next, prefix, borrower, "quest/battle_finish", FinishBody(borrower, after.CombatSnapshot!, 1))));
        var rewards = await PostAsync(next, prefix, owner, "mercenary/receive", new(), "q1303-reward");
        Assert.Equal("1000", Assert.Single(rewards["mercenary_rewards"]!.AsArray())!["reward_ordinary_coin"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(rewards, await PostAsync(next, prefix, owner, "mercenary/receive", new(), "q1303-reward")));
    }

    private static void EnableGameplay(IWebHostBuilder builder)
    {
        builder.UseEnvironment("GameplayDevelopment");

    }

    private static JsonObject StartBody(SupportTestSession borrower, SupportTestSession owner, int supportAuth, int stageId) => new()
    {
        ["user_id"] = borrower.Id, ["uuid"] = borrower.Uuid, ["stage_id"] = stageId, ["prologue_unit_id"] = 101,
        ["deck"] = new JsonArray(Owned(1, 101), Owned(4, 301), Owned(5, 401),
            new JsonObject { ["pos"] = 3, ["unit_id"] = 0, ["equipments"] = new JsonArray(),
                ["mercenary"] = new JsonObject { ["user_id"] = checked((int)owner.Id), ["mercenary_id"] = 1,
                    ["auth_id"] = supportAuth, ["mercenary_info"] = new JsonObject { ["unit_id"] = 501 } } })
    };

    private static JsonObject Owned(int position, int unit) => new()
    {
        ["pos"] = position, ["unit_id"] = unit, ["mercenary"] = null,
        ["equipments"] = new JsonArray(Enumerable.Range(1, 4).Select(slot =>
            new JsonObject { ["slot"] = slot, ["auth_id"] = 0 }).ToArray())
    };

    private static JsonObject FinishBody(SupportTestSession borrower, BattleStageCombatSnapshot combat, int ordinal)
    {
        var result = new JsonObject
        {
            ["user_id"] = borrower.Id, ["uuid"] = borrower.Uuid, ["battle_result_type"] = 1,
            ["elapsed_time"] = 1, ["total_bring_damage"] = ordinal,
            ["units"] = new JsonArray(new[] { (1, 101), (3, 501), (4, 301), (5, 401) }.Select(unit =>
                new JsonObject { ["pos"] = unit.Item1, ["unit_id"] = unit.Item2, ["hp"] = 1, ["life"] = 0 }).ToArray()),
            ["enemies"] = new JsonArray(combat.Enemies.Select(enemy => new JsonObject { ["pos"] = enemy.Position, ["hp"] = 0 }).ToArray()),
            ["summoned_units"] = new JsonArray()
        };
        if (combat.SkipStageIdsMode == BattleStageCombatSnapshotPolicy.SkipStageIdsRequiredExact)
            result["skip_stage_ids"] = new JsonArray(combat.RequiredSkipStageIds.Select(id => JsonValue.Create(id)).ToArray());
        return result;
    }

    private static async Task<JsonObject> PostAsync(ProtocolTestClient protocol, string prefix,
        SupportTestSession session, string route, JsonObject body, string? operation = null)
    {
        var response = await protocol.PostEncryptedAsync($"{prefix}/{route}", session.Key, body.DeepClone().AsObject(),
            session.UserId, session.Token, session.SessionId, operationId: operation);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {response.Envelope.ToJsonString()}");
        return protocol.DecryptResponseBody(response, session.Key);
    }
}
