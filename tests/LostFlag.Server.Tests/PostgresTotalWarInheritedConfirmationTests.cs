using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresTotalWarInheritedConfirmationTests
{
    [Theory]
    [InlineData("/api", true, false)]
    [InlineData("/api0000", true, false)]
    [InlineData("/api", false, false)]
    [InlineData("/api0000", false, false)]
    [InlineData("/api", true, true)]
    [InlineData("/api0000", true, true)]
    [InlineData("/api", false, true)]
    [InlineData("/api0000", false, true)]
    public async Task InheritedEngagementConfirmsWithoutNewBattleAndReplaysWithoutSecondCharge(
        string prefix, bool priorConfirmation, bool jumpToLastPhase)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableTotalWarScorePhases", "false");
            builder.UseSetting("GameplayPublication:StartsAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EndsAtUtc", "2026-11-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", "1");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>();
        var stages = catalog.Phases(1).OrderBy(p => p.EventPhase).Select(p => p.StageIds[0]).ToArray();
        await scope.ExecuteAsync("""
            INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at)
            VALUES(@user_id,100,2000,0,'2026-10-01') ON CONFLICT(user_id) DO UPDATE SET current_stamina=2000;
            """, session.Id);
        var deck = ExpeditionDeckPolicyTests.Deck(1, 101); deck.Remove("ruin_id");
        await Ok("totalwar/battle_start", new JsonObject { ["stage_id"] = stages[0], ["deck"] = deck });
        await Ok("totalwar/battle_finish", new JsonObject
        {
            ["totalwar_id"] = 1, ["event_phase"] = 1, ["stage_id"] = stages[0], ["boss_level"] = 1,
            ["score"] = new JsonObject { ["chunk_36_25"] = 0, ["chunk_24_13"] = 0, ["chunk_12_1"] = 1000 },
            ["in_battle_detail"] = new JsonObject { ["remaining_time_limit"] = 0, ["mvp_unit_id"] = 101 }
        });
        if (priorConfirmation) await Ok("totalwar/commit_score", Identity(1));
        var originalHistory = await BattleHistory();
        var confirmedPhases = priorConfirmation ? 1 : 0;
        foreach (var phase in jumpToLastPhase ? new[] { 3 } : new[] { 2, 3 })
        {
            clock.Now = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero).AddDays((phase - 1) * 7);
            var top = await Ok("totalwar/top");
            Assert.Contains(top["user_totalwar_stages"]!.AsArray(), row =>
                row!["stage_id"]!.ToString() == stages[phase - 1].ToString() && row["status"]!.ToString() == "50");
            var stamina = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id);
            var response = await Ok("totalwar/commit_score", Identity(phase));
            confirmedPhases++;
            Assert.Equal(stamina - 24, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id));
            Assert.Equal((confirmedPhases * 1000).ToString(), response["updated_user_data"]!["user_totalwar_status"]!["total_score"]!["chunk_12_1"]!.ToString());
            Assert.Equal(stages[phase - 1].ToString(), Assert.Single(response["reward_details"]!.AsArray())!["stage_id"]!.ToString());
            var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
            clock.Now += TimeSpan.FromMinutes(1);
            Assert.True(JsonNode.DeepEquals(response, await Ok("totalwar/commit_score", Identity(phase))));
            Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", session.Id));
            Assert.Equal(confirmedPhases, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_mission_commits WHERE user_id=@user_id;", session.Id));
            Assert.Equal(originalHistory, await BattleHistory());
            var ranking = Identity(phase); ranking["rank_top"] = 1; ranking["rank_bottom"] = 10; ranking["is_self_record"] = 1;
            var high = await Ok("totalwar/high_score_ranking_detail", ranking);
            var highRow = Assert.Single(high["high_score_ranking"]!["records"]!.AsArray())!;
            Assert.Equal("1000", highRow["score"]!["chunk_12_1"]!.ToString());
            Assert.Equal("1", Assert.Single(highRow["deck_infos"]!.AsArray())!["stage_slot"]!.ToString());
            Assert.Equal((confirmedPhases * 1000).ToString(), Assert.Single((await Ok("totalwar/total_score_ranking_list", ranking))["total_score_ranking"]!["records"]!.AsArray())!["score"]!["chunk_12_1"]!.ToString());
        }
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        var repeatStamina = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id);
        var repeated = await Ok("totalwar/commit_score", Identity(3));
        Assert.Equal(repeatStamina - 24, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id));
        Assert.True(JsonNode.DeepEquals(repeated, await Ok("totalwar/commit_score", Identity(3))));
        var skip = Identity(3); skip["skip_num"] = 1;
        Assert.Equal(stages[2].ToString(), Assert.Single((await Ok("totalwar/commit_score_skip", skip))["reward_details"]!.AsArray())!["stage_id"]!.ToString());
        Assert.Equal(originalHistory, await BattleHistory());
        var retire = Identity(3); retire["stage_id"] = stages[2];
        await Ok("totalwar/battle_return", retire);
        var ledgerBefore = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        var rejected = await protocol.PostEncryptedAsync(prefix + "/totalwar/commit_score", session.Key, Identity(3), session.UserId, session.Token, session.SessionId);
        Assert.Equal("totalwar_stages_incomplete", rejected.Envelope["error"]!["reason"]!.ToString());
        Assert.Equal(ledgerBefore, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));

        async Task<string> BattleHistory()
        {
            await using var connection = new Npgsql.NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var query = new Npgsql.NpgsqlCommand("SELECT result_json::text FROM player_totalwar_battles WHERE user_id=@user;", connection);
            query.Parameters.AddWithValue("user", session.Id);
            return (string)(await query.ExecuteScalarAsync())!;
        }

        static JsonObject Identity(int phase) => new() { ["totalwar_id"] = 1, ["event_phase"] = phase };
        async Task<JsonObject> Ok(string route, JsonObject? body = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key, body ?? new JsonObject(), session.UserId, session.Token, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Envelope["error"] is null, response.Envelope["error"]?.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
