using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresTotalWarEditedRestartTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public Task EditedRestartRequiresLatestSavedSameStageDeckAndRollsBackRejectedStarts(string prefix) =>
        VerifyAsync(prefix, ["unit", "position", "equipment", "auto", "pending", "unchanged", "placeholders",
            "unsaved", "stale", "other-stage", "other-deck", "empty", "rank"]);

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public Task ReportedAutoSkipEditRestartsWithoutLogin(string prefix) => VerifyAsync(prefix, ["skip"], eventId: 3);

    private static async Task VerifyAsync(string prefix, IReadOnlyList<string> scenarios, int eventId = 1)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "false");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", eventId.ToString());
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var stages = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>()
            .Phases(eventId).Single(p => p.EventPhase == 1).StageIds;
        foreach (var scenario in scenarios)
        {
            clock.Now += TimeSpan.FromMinutes(1);
            var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var gears = await scope.SeedAsync(session.Id);
            var original = ExpeditionDeckPolicyTests.Deck(1, 101, gears[0]);
            await Save(original);
            await Ok("totalwar/battle_start", Start(original));
            if (scenario == "pending")
            {
                var score = new JsonObject { ["chunk_36_25"] = 0, ["chunk_24_13"] = 0, ["chunk_12_1"] = 12345 };
                await Ok("totalwar/battle_finish", new JsonObject
                {
                    ["totalwar_id"] = eventId, ["event_phase"] = 1, ["stage_id"] = stages[0],
                    ["score"] = score, ["boss_level"] = 1,
                    ["in_battle_detail"] = new JsonObject { ["remaining_time_limit"] = 0, ["mvp_unit_id"] = 101 }
                });
                await Ok("totalwar/battle_start", Start(original));
            }
            clock.Now += TimeSpan.FromSeconds(31);
            var edited = original.DeepClone().AsObject();
            switch (scenario)
            {
                case "unit": edited["positions"]![0]!["unit_id"] = 201; break;
                case "position": edited["positions"]![0]!["pos"] = 2; break;
                case "equipment": edited["positions"]![0]!["equipments"]![0]!["auth_id"] = gears[1]; break;
                case "rank":
                    edited["positions"]![0]!["equipments"]![0]!["slot"] = 2;
                    break;
                case "other-deck": edited["deck_id"] = 2; goto default;
                case "skip": edited["auto_settings"]!["auto_timeline_skip_setting"] = 0; break;
                case "unchanged": break;
                case "placeholders":
                    edited["positions"]!.AsArray().Add(new JsonObject { ["pos"] = 9, ["unit_id"] = 0, ["equipments"] = new JsonArray() });
                    break;
                case "empty": edited["positions"] = new JsonArray(); break;
                default: edited["auto_settings"]!["auto_loop_start"] = 4; break;
            }
            if (scenario != "unsaved") await Save(edited);
            if (scenario == "stale") edited["auto_settings"]!["auto_loop_start"] = 5;
            if (scenario == "rank") await scope.ExecuteAsync(
                "UPDATE player_units SET unit_rank=1 WHERE user_id=@user_id AND unit_id=101;", session.Id);
            var before = await Battles();
            var attempts = await Count("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;");
            var stamina = await Count("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;");
            var response = await protocol.PostEncryptedAsync(prefix + "/totalwar/battle_start", session.Key,
                Start(edited, scenario == "other-stage" ? stages[1] : stages[0]), session.UserId, session.Token, session.SessionId);
            var recover = scenario is "unit" or "position" or "equipment" or "auto" or "skip" or "pending";
            if (recover)
            {
                Assert.True(response.StatusCode == HttpStatusCode.OK && response.Envelope["error"] is null,
                    scenario + ": " + response.Envelope.ToJsonString());
                await Ok("totalwar/battle_start", Start(edited));
                Assert.Equal(attempts + 1, await Count("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;"));
                Assert.Equal(1, await Count("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='retired';"));
                Assert.Equal(scenario == "pending" ? 1 : 0, await Count("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='finished' AND COALESCE((result_json->>'reward_committed')::boolean,false)=false;"));
                // A late duplicate cannot abandon the newly created live attempt.
                clock.Now += TimeSpan.FromSeconds(31);
                var late = await protocol.PostEncryptedAsync(prefix + "/totalwar/battle_start", session.Key,
                    Start(edited), session.UserId, session.Token, session.SessionId);
                Assert.Equal("totalwar_battle_running", late.Envelope["error"]!["reason"]!.ToString());
                Assert.Equal(attempts + 1, await Count("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;"));
            }
            else
            {
                var expected = scenario == "empty" ? "specialized_deck_empty" : scenario == "rank" ? "invalid_deck_equipment_slot" : "totalwar_battle_running";
                Assert.True(response.Envelope["error"] is not null,
                    scenario + ": expected " + expected + " but received " + response.Envelope.ToJsonString());
                Assert.Equal(expected, (response.Envelope["error"]!["reason"] ?? response.Envelope["error"]!["code"])!.ToString());
                Assert.True(JsonNode.DeepEquals(before, await Battles()), scenario + " changed the live battle on rejection");
            }
            Assert.Equal(1, await Count("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND completed_at IS NULL;"));
            Assert.Equal(0, await Count("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind IN ('totalwar','specialized-event');"));
            Assert.Equal(stamina, await Count("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;"));

            Task<long> Count(string sql) => scope.ScalarAsync(sql, session.Id);
            Task<JsonObject> Save(JsonObject deck) => Ok("deck/save_totalwar_decks", new JsonObject { ["decks"] = new JsonArray(deck.DeepClone()) });
            JsonObject Start(JsonObject source, int? stage = null)
            {
                var deck = source.DeepClone().AsObject(); deck.Remove("ruin_id");
                return new JsonObject { ["stage_id"] = stage ?? stages[0], ["deck"] = deck };
            }
            async Task<JsonObject> Ok(string route, JsonObject body)
            {
                var result = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key, body, session.UserId, session.Token, session.SessionId);
                Assert.True(result.StatusCode == HttpStatusCode.OK && result.Envelope["error"] is null, scenario + ": " + result.Envelope.ToJsonString());
                return protocol.DecryptResponseBody(result, session.Key);
            }
            async Task<JsonNode> Battles()
            {
                await using var connection = new Npgsql.NpgsqlConnection(scope.ConnectionString);
                await connection.OpenAsync();
                await using var command = new Npgsql.NpgsqlCommand("SELECT jsonb_agg(to_jsonb(b) ORDER BY started_at,battle_id)::text FROM player_totalwar_battles b WHERE user_id=@user;", connection);
                command.Parameters.AddWithValue("user", session.Id);
                return JsonNode.Parse((string)(await command.ExecuteScalarAsync())!)!;
            }
        }
    }
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
