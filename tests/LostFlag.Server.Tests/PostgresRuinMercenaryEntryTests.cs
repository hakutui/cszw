using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresRuinMercenaryEntryTests
{
    [Theory]
    [InlineData("/api", 12001, false)]
    [InlineData("/api0000", 12001, false)]
    [InlineData("/api", 15401, false)]
    [InlineData("/api0000", 15401, false)]
    [InlineData("/api", 12001, true)]
    [InlineData("/api0000", 12001, true)]
    [InlineData("/api", 15401, true)]
    [InlineData("/api0000", 15401, true)]
    [InlineData("/api", 12001, false, 5, 1)]
    [InlineData("/api0000", 12001, false, 5, 1)]
    [InlineData("/api", 12001, true, 5, 1)]
    [InlineData("/api0000", 12001, true, 5, 1)]
    public async Task VerifiedGuestStartsWithNativePlaceholdersAndRejectsStaleIdentity(
        string prefix, int unitId, bool nested, int ruinId = 104, int ruinLevel = 13)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("Ruin:EnableExploration", "true");
            b.UseSetting("Mercenary:EnableDailyBorrowLimit", "false");
            b.UseSetting("LostFlag:CompatibilityServerTime", "2030-05-06T03:00:00+00:00");
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(borrower.Id);
        await scope.ExecuteAsync($"INSERT INTO player_units(user_id,unit_id,unit_rank,level) VALUES(@user_id,{unitId},5,50);", owner.Id);
        var support = await PostgresGameplayMercenaryTests.Save(factory.Services, owner, unitId);
        var positions = new JsonArray(Enumerable.Range(1, 6).Select(pos => (JsonNode)new JsonObject
        {
            ["pos"] = pos, ["unit_id"] = pos == 1 ? 101 : 0,
            ["equipments"] = new JsonArray(), ["mercenary"] = null
        }).ToArray());
        var info = new JsonObject { ["unit_id"] = unitId, ["level"] = 99999, ["total_power"] = int.MaxValue };
        var body = new JsonObject
        {
            ["ruin_id"] = ruinId, ["ruin_level"] = ruinLevel, ["prologue_unit_id"] = unitId, ["deck"] = positions
        };
        if (nested)
        {
            positions[5]!["mercenary"] = new JsonObject
            {
                ["user_id"] = (int)owner.Id, ["mercenary_id"] = support.MercenaryId,
                ["auth_id"] = support.AuthId, ["mercenary_info"] = info
            };
        }
        else
        {
            body["mercenary_info"] = info;
            body["mercenary_use_info"] = new JsonObject
            {
                ["user_id"] = (int)owner.Id, ["mercenary_id"] = support.MercenaryId,
                ["auth_id"] = support.AuthId, ["pos"] = 6
            };
        }
        var stale = body.DeepClone().AsObject();
        (nested ? stale["deck"]![5]!["mercenary"]! : stale["mercenary_use_info"]!)["auth_id"] = int.MaxValue;
        var rejected = await Post("battle_start", stale);
        Assert.NotEqual(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Contains("invalid_battle_start_mercenary", rejected.Envelope.ToJsonString());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id;", borrower.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id;", borrower.Id));
        var start = await Ok("battle_start", body);
        Assert.True(JsonNode.DeepEquals(start, await Ok("battle_start", body)));
        Assert.Equal(unitId.ToString(), start["prologues"]!["ally"]!["unit_id"]!.ToString());
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id;", borrower.Id));
        Assert.Equal(unitId, await scope.ScalarAsync("SELECT (snapshot->'mercenary'->'mercenary_info'->>'unit_id')::bigint FROM player_ruin_battles WHERE user_id=@user_id;", borrower.Id));
        Assert.Equal(50, await scope.ScalarAsync("SELECT (snapshot->'mercenary'->'mercenary_info'->>'level')::bigint FROM player_ruin_battles WHERE user_id=@user_id;", borrower.Id));
        var finish = new JsonObject { ["battle_result_type"] = 2 };
        Assert.True(JsonNode.DeepEquals(await Ok("battle_finish", finish), await Ok("battle_finish", finish)));

        Task<ProtocolHttpResponse> Post(string route, JsonObject request) => protocol.PostEncryptedAsync(
            prefix + "/ruin/" + route, borrower.Key, request, borrower.UserId, borrower.Token, borrower.SessionId);
        async Task<JsonObject> Ok(string route, JsonObject request)
        {
            var result = await Post(route, request);
            Assert.True(result.StatusCode == HttpStatusCode.OK, result.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(result, borrower.Key);
        }
    }
}
