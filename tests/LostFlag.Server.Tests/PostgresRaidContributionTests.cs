using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresRaidContributionTests
{
    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task OnlyClearingTeamEarnsFrozenContributionAndReplayDoesNotCreditAgain(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("GameplayPublication:EnableRaid", "true");
            b.UseSetting("GameplayPublication:EnforceWindow", "false");
            b.UseSetting("GameplayPublication:RaidId", "1");
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user_id;
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step)
            VALUES(@user_id,101,4,3),(@user_id,201,4,3),(@user_id,304,4,3),(@user_id,405,4,3)
            ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=4,skill_max_step=3;
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,2201,19000161,10,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=10;
            """, session.Id);
        var challenge = factory.Services.GetRequiredService<RecoveredRaidCatalog>().Resolve(1, 100);
        Assert.Equal(3, challenge.Phases.Count);
        var decks = new JsonArray(new[] { 304, 101, 201, 405 }.Select((u, i) => (JsonNode)ExpeditionDeckPolicyTests.Deck(i + 1, u)).ToArray());
        long expected = 0, basic = 0;
        JsonObject? result = null;
        foreach (var phase in challenge.Phases)
        {
            await Ok("raidboss/battle_start", new()
            {
                ["raid_id"] = 1, ["raid_level"] = 100, ["phase_no"] = phase.PhaseNo,
                ["deck"] = new JsonObject { ["deck_group_id"] = 1, ["deck_id"] = phase.PhaseNo }, ["decks"] = decks.DeepClone()
            }, "start-" + phase.PhaseNo);
            // A submitted client copy must not be able to multiply a later phase's bonus.
            decks[1]!["raid_contribution_bonus_basis_points"] = 9999999;
            var finish = new JsonObject
            {
                ["raid_id"] = 1, ["raid_level"] = 100, ["phase_no"] = phase.PhaseNo,
                ["boss_info"] = new JsonObject { ["hp"] = 0, ["berserk_level"] = 0, ["berserk_gauge"] = 0, ["skill_power"] = 0, ["buff_debuff_info"] = new JsonArray() }
            };
            result = await Ok("raidboss/battle_finish", finish, "finish-" + phase.PhaseNo);
            await Ok("raidboss/battle_finish", finish, "finish-" + phase.PhaseNo);
            basic += phase.RewardEventPoint;
            expected += phase.PhaseNo == 1 ? RaidContributionCatalog.Apply(phase.RewardEventPoint, 5000) : phase.RewardEventPoint;
        }
        // A first level-100 clear also pays the previously unclaimed lower levels.
        var catalog = factory.Services.GetRequiredService<RecoveredRaidCatalog>();
        foreach (var all in Enumerable.Range(1, 100).Select(level => catalog.Resolve(1, level).Zone.AllPhaseAchieveReward))
            if (all.AssortmentType == 1031) { basic += all.NumMin; expected += all.NumMin; }
        Assert.Equal(basic.ToString(), result!["extends_rewards"]!["event_point"]!["base_reward"]!.ToString());
        Assert.Equal((expected - basic).ToString(), result["extends_rewards"]!["event_point"]!["effective_reward"]!.ToString());
        Assert.Equal(expected, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=16;", session.Id));
        Assert.Equal(9, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=19000161;", session.Id));
        async Task<JsonObject> Ok(string route, JsonObject body, string request)
        {
            var reply = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key, body,
                session.UserId, session.Token, session.SessionId, operationId: request);
            Assert.True(reply.StatusCode == HttpStatusCode.OK, reply.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(reply, session.Key);
        }
    }
}
