using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresBattleFinishTimeLimitTests
{
    private const int StageId = 110131101;

    [Theory]
    [InlineData("/api", 11)]
    [InlineData("/api0000", 11)]
    [InlineData("/api", 15)]
    [InlineData("/api0000", 15)]
    public async Task HakuFrozenAdditionAcceptsExtendedTimeAndReplaysExactlyOnce(string prefix, int skillLevel)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(EnableGameplay);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await PrepareAsync(scope, factory.Services, protocol, prefix, skillLevel);
        var store = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var progress = factory.Services.GetRequiredService<IStageMissionProgressReader>();

        foreach (var elapsed in new[] { 91, 100, 110 })
        {
            await SetSkillAsync(scope, session, skillLevel);
            await PostAsync(protocol, prefix, session, "quest/battle_start", StartBody(session));
            var ticket = (await store.GetTicketAsync(session.Id, session.SessionId, DateTimeOffset.UtcNow, CancellationToken.None))!;
            Assert.Equal(90, ticket.CombatSnapshot!.TimeLimitSeconds);
            Assert.Equal(skillLevel, Assert.Single(ticket.Deck).UnitState!.SkillOverrides.Single(s => s.SkillId == 100890101).SkillLevel);
            // Changes after battle_start must not change the frozen duration.
            if (elapsed == 100)
                await scope.ExecuteAsync("DELETE FROM player_unit_skills WHERE user_id=@user_id AND unit_id=8901;", session.Id);
            else if (elapsed == 110)
                await SetSkillAsync(scope, session, 10);

            var before = await StateAsync(scope, session);
            foreach (var invalidElapsed in new[] { -1, 111, 901 })
                await RejectAsync(protocol, prefix, session, FinishBody(session, ticket, invalidElapsed), "invalid_battle_finish_elapsed_time");
            var wrongIdentity = FinishBody(session, ticket, elapsed);
            wrongIdentity["user_id"] = session.Id + 1;
            await RejectAsync(protocol, prefix, session, wrongIdentity, "invalid_battle_finish_identity");
            var survivingEnemy = FinishBody(session, ticket, elapsed);
            survivingEnemy["enemies"]![0]!["hp"] = 1;
            await RejectAsync(protocol, prefix, session, survivingEnemy, "invalid_battle_finish_enemies");
            Assert.Equal(before, await StateAsync(scope, session));

            var body = FinishBody(session, ticket, elapsed);
            var result = await PostAsync(protocol, prefix, session, "quest/battle_finish", body);
            var completed = await StateAsync(scope, session);
            var cleared = (await progress.GetStageProgressAsync(session.Id, StageId, CancellationToken.None))!;
            Assert.True(cleared.IsCleared);
            Assert.Equal(before.Clears + 1, cleared.ClearCount);
            Assert.Equal(before.Completed + 1, completed.Completed);
            Assert.True(JsonNode.DeepEquals(result, await PostAsync(protocol, prefix, session, "quest/battle_finish", body)));
            Assert.Equal(completed, await StateAsync(scope, session));
        }
        Assert.Equal(3, (await StateAsync(scope, session)).Completed);
    }

    [Theory]
    [InlineData("/api", 10)]
    [InlineData("/api0000", 10)]
    [InlineData("/api", 0)]
    [InlineData("/api0000", 0)]
    public async Task CurrentSkillUpgradeAndClientClaimsCannotExpandAnOldTicket(string prefix, int level)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(EnableGameplay);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await PrepareAsync(scope, factory.Services, protocol, prefix, level);
        await PostAsync(protocol, prefix, session, "quest/battle_start", StartBody(session));
        var ticket = (await factory.Services.GetRequiredService<IBattleSettlementStore>().GetTicketAsync(
            session.Id, session.SessionId, DateTimeOffset.UtcNow, CancellationToken.None))!;
        Assert.Equal(90, QuestBattleFinishFlowService.GetFrozenElapsedTimeLimitSeconds(ticket.CombatSnapshot, ticket.Deck));
        await SetSkillAsync(scope, session, 15);
        var body = FinishBody(session, ticket, 91);
        var before = await StateAsync(scope, session);
        await RejectAsync(protocol, prefix, session, body, "invalid_battle_finish_elapsed_time");
        body["time_limit_seconds"] = 110;
        await RejectAsync(protocol, prefix, session, body, "invalid_battle_finish_body");
        Assert.Equal(before, await StateAsync(scope, session));
        await PostAsync(protocol, prefix, session, "quest/battle_finish", FinishBody(session, ticket, 90));
        Assert.Equal(1, (await StateAsync(scope, session)).Completed);
    }

    private static async Task<SupportTestSession> PrepareAsync(MercenarySupportTestScope scope, IServiceProvider services,
        ProtocolTestClient protocol, string prefix, int level)
    {
        await services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            $"finish-time-{Guid.NewGuid():N}", "activity-test", DateTimeOffset.UtcNow.AddMinutes(-10),
            CancellationToken.None, mainlineRevision: MainlineReleaseCatalog.Revision, playerGrowthRevision: BattleGrowthCatalog.RevisionId);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,promotion_level,skill_max_step,level,exp) " +
            "VALUES(@user_id,8901,5,15,3,53,160295);", session.Id);
        var prerequisites = MainlineReleaseCatalog.GetPrerequisiteStageIds(StageId);
        await scope.ExecuteAsync("INSERT INTO player_stage_progress(user_id,stage_id,clear_count,is_cleared,mission_mask,first_cleared_at,last_cleared_at) " +
            $"SELECT @user_id,stage_id,1,TRUE,7,NOW(),NOW() FROM unnest(ARRAY[{string.Join(',', prerequisites)}]) AS stage_id;", session.Id);
        if (level > 0) await SetSkillAsync(scope, session, level);
        return session;
    }

    private static Task SetSkillAsync(MercenarySupportTestScope scope, SupportTestSession session, int level) => scope.ExecuteAsync(
        "INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) " +
        $"VALUES(@user_id,8901,0,2,100890101,{level}) ON CONFLICT(user_id,unit_id,learning_type,skill_slot) " +
        "DO UPDATE SET skill_id=EXCLUDED.skill_id,skill_level=EXCLUDED.skill_level;", session.Id);

    private static async Task<(long Clears, long Completed, long Assets)> StateAsync(MercenarySupportTestScope scope, SupportTestSession session) =>
        (await scope.ScalarAsync($"SELECT COALESCE(SUM(clear_count),0) FROM player_stage_progress WHERE user_id=@user_id AND stage_id={StageId};", session.Id),
         await scope.ScalarAsync("SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id AND state='completed';", session.Id),
         await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id;", session.Id));

    private static void EnableGameplay(IWebHostBuilder builder)
    {
        builder.UseEnvironment("GameplayDevelopment");

    }

    private static JsonObject StartBody(SupportTestSession session) => new()
    {
        ["user_id"] = session.Id, ["uuid"] = session.Uuid, ["stage_id"] = StageId, ["prologue_unit_id"] = 8901,
        ["deck"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 8901, ["mercenary"] = null,
            ["equipments"] = new JsonArray(Enumerable.Range(1, 4).Select(slot =>
                new JsonObject { ["slot"] = slot, ["auth_id"] = 0 }).ToArray()) })
    };

    private static JsonObject FinishBody(SupportTestSession session, BattleTicketSnapshot ticket, int elapsed) => new()
    {
        ["user_id"] = session.Id, ["uuid"] = session.Uuid, ["battle_result_type"] = 1,
        ["elapsed_time"] = elapsed, ["total_bring_damage"] = 0,
        ["units"] = new JsonArray(ticket.Deck.Select(unit => new JsonObject
            { ["pos"] = unit.Position, ["unit_id"] = unit.UnitId, ["hp"] = 1, ["life"] = 0 }).ToArray()),
        ["enemies"] = new JsonArray(ticket.CombatSnapshot!.Enemies.Select(enemy => new JsonObject
            { ["pos"] = enemy.Position, ["hp"] = 0 }).ToArray()), ["summoned_units"] = new JsonArray()
    };

    private static async Task<JsonObject> PostAsync(ProtocolTestClient protocol, string prefix, SupportTestSession session, string route, JsonObject body)
    {
        var response = await protocol.PostEncryptedAsync($"{prefix}/{route}", session.Key, body.DeepClone().AsObject(),
            session.UserId, session.Token, session.SessionId);
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return protocol.DecryptResponseBody(response, session.Key);
    }

    private static async Task RejectAsync(ProtocolTestClient protocol, string prefix, SupportTestSession session, JsonObject body, string code)
    {
        var response = await protocol.PostEncryptedAsync($"{prefix}/quest/battle_finish", session.Key, body.DeepClone().AsObject(),
            session.UserId, session.Token, session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, response.Envelope["error"]!["code"]!.GetValue<string>());
    }
}
