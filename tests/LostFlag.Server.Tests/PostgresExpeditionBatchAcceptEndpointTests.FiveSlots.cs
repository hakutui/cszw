using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresExpeditionBatchAcceptEndpointTests
{
    [Theory]
    [InlineData("/api", false)] [InlineData("/api0000", false)]
    [InlineData("/api", true)] [InlineData("/api0000", true)]
    public async Task FiveSlotLegacySevenCanReplayAndClaimBeforeNewDispatchIsLimited(string prefix, bool batch)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, prefix);
        await Prepare(scope, s);
        var single = new JsonObject { ["auth_id"] = A, ["deck_id"] = 1,
            ["decks"] = new JsonArray(Deck(1, 101)) };
        Ok(p, s, await Post(p, prefix, s, "expedition/accept", single));
        // A genuine dispatch supplies all frozen reward/mechanism fields.
        // Only the isolated fixture reconstructs the pre-change seven-trip state.
        await CloneLegacy(scope, s, 7);
        var list = Ok(p, s, await Post(p, prefix, s, "expedition/list", new()));
        Assert.Equal(7, list["user_expedition_requests"]!.AsArray().Count);
        Assert.Equal(7, await RunningCount(scope, s));
        var oldBody = Body(Enumerable.Range(0, 7).Select(i => (A + i * 10, i + 1)).ToArray());
        if (batch)
        {
            var input = ExpeditionBatchAcceptPolicy.Parse(oldBody);
            var canonical = JsonSerializer.Serialize(new ExpeditionBatchAcceptInput(input.Selections.OrderBy(x => x.AuthId).ToArray(),
                input.DeckUpdates.OrderBy(d => d.DeckId).ToArray()));
            await using var c = new Npgsql.NpgsqlConnection(scope.ConnectionString);
            await c.OpenAsync();
            await using var q = new Npgsql.NpgsqlCommand(
                "INSERT INTO player_expedition_batch_accepts(user_id,operation_key,request_json,response_json,accepted_at) " +
                "VALUES(@uid,'explicit:old-seven',@request::jsonb,@response,NOW())", c);
            q.Parameters.AddWithValue("uid", s.Id);q.Parameters.AddWithValue("request", canonical);
            q.Parameters.AddWithValue("response", list.ToJsonString());await q.ExecuteNonQueryAsync();
            Ok(p, s, await Batch(p, prefix, s, oldBody, "old-seven"));
        }
        else Ok(p, s, await Post(p, prefix, s, "expedition/accept", single));
        var request = new JsonObject { ["auth_id"] = B, ["deck_id"] = 1,
            ["decks"] = new JsonArray(Deck(1, 201)) };
        async Task TryNew(int count)
        {
            Assert.Equal(count, await RunningCount(scope, s));
            var response = batch ? await Batch(p, prefix, s, Body([(B, 1)], Deck(1, 201))) :
                await Post(p, prefix, s, "expedition/accept", request);
            if (count >= 5)
            {
                CapacityError(response);
                Assert.Equal(20, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, B));
                Assert.Equal(count, await RunningCount(scope, s));
            }
            else { Ok(p, s, response);Assert.Equal(5, await RunningCount(scope, s)); }
        }
        await TryNew(7);
        await scope.ExecuteAsync("UPDATE player_expeditions SET end_at=received_at WHERE user_id=@user_id AND status=30", s.Id);
        for (var i = 0; i < 3; i++)
        {
            Ok(p, s, await Post(p, prefix, s, "expedition/finish", new() { ["auth_id"] = A + i * 10 }));
            if (i < 2) await TryNew(6 - i);
        }
        await TryNew(4);
        await scope.ExecuteAsync("UPDATE player_expeditions SET end_at=received_at WHERE user_id=@user_id AND status=30", s.Id);
        var ids = Enumerable.Range(3, 4).Select(i => JsonValue.Create(A + i * 10)).Cast<JsonNode?>().Append(JsonValue.Create(B)).ToArray();
        Ok(p, s, await Post(p, prefix, s, "expedition/finish_auto", new() { ["auth_ids"] = new JsonArray(ids) }));
        Assert.Equal(0, await RunningCount(scope, s));
        Assert.Equal(8 * 3, await LedgerCount(scope, s));
        var reloaded = await MercenarySupportTestScope.LoginAsync(p, prefix, s.Uuid);
        var home = Ok(p, reloaded, await Post(p, prefix, reloaded, "expedition/list", new()));
        Assert.InRange(home["user_expedition_requests"]!.AsArray().Count, 0, 5);
    }

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task FiveSlotConcurrentSingleAndBatchNeverExceedFive(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, prefix);
        await Prepare(scope, s);
        Ok(p, s, await Post(p, prefix, s, "expedition/accept", new()
            { ["auth_id"] = A, ["deck_id"] = 1, ["decks"] = new JsonArray(Deck(1, 101)) }));
        await CloneLegacy(scope, s, 4);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,301,4);", s.Id);
        var batch = Body([(B, 5), ((int)s.Id, 6)], Deck(5, 201), Deck(6, 301));
        CapacityError(await Batch(p, prefix, s, batch));
        Assert.Equal(4, await RunningCount(scope, s));
        var race = await Task.WhenAll(Batch(p, prefix, s, Body([(B, 5)], Deck(5, 201))),
            Post(p, prefix, s, "expedition/accept", new() { ["auth_id"] = (int)s.Id, ["deck_id"] = 6,
                ["decks"] = new JsonArray(Deck(6, 301)) }));
        Assert.Single(race, r => r.Envelope["error"] is null);
        CapacityError(Assert.Single(race, r => r.Envelope["error"] is not null));
        Assert.Equal(5, await RunningCount(scope, s));
        Assert.Equal(0, await LedgerCount(scope, s));
    }

    private static void CapacityError(ProtocolHttpResponse response)
    {
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("4200", response.Envelope["error"]!["code"]!.GetValue<string>());
        Assert.Equal("expedition_capacity_reached", response.Envelope["error"]!["reason"]!.GetValue<string>());
        Assert.Equal("50", response.Envelope["error"]!["btns"]![0]!["type"]!.GetValue<string>());
    }

    private static async Task CloneLegacy(MercenarySupportTestScope scope, SupportTestSession session, int total)
    {
        await scope.ExecuteAsync($"INSERT INTO player_expeditions SELECT (jsonb_populate_record(NULL::player_expeditions," +
            $"to_jsonb(e)||jsonb_build_object('auth_id',{A}+n*10,'position',n+2,'deck_id',n+1,'run_id',gen_random_uuid()))).* " +
            $"FROM player_expeditions e CROSS JOIN generate_series(1,{total - 1}) n " +
            $"WHERE e.user_id=@user_id AND e.auth_id={A};", session.Id);
    }
}
