using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresMercenarySupportSlotRejectionEndpointTests
{
    [Theory]
    [InlineData("/api", 1, 2)]
    [InlineData("/api0000", 1, 2)]
    [InlineData("/api", 5, 3)]
    [InlineData("/api0000", 5, 3)]
    [InlineData("/api", 5, 4)]
    [InlineData("/api0000", 5, 4)]
    public async Task LockedSlotLogsActualRankAndLeavesSelectionAssetsRewardsAndOperationUnchanged(
        string prefix, int rank, int rejectedSlot)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var capture = new MercenarySlotDiagnosticLogCapture();
        using var factory = scope.Factory(builder => builder.ConfigureLogging(logging => logging.AddProvider(capture)));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        var saved = protocol.DecryptResponseBody(await Send("mercenary/start",
            PostgresMercenarySupportEndpointTests.Selection((1, 101, ids[0], ids[1])), "original"), session.Key);
        await scope.ExecuteAsync($"UPDATE player_units SET unit_rank={rank} WHERE user_id=@user_id AND unit_id=201;", session.Id);
        var before = await CountsAsync(scope, session.Id);
        var invalid = PostgresMercenarySupportEndpointTests.Selection((3, 201, ids[2], 0));
        var gears = invalid["user_mercenaries"]![0]!["equipments"]!.AsArray();
        if (rejectedSlot == 2) gears[1]!["auth_id"] = ids[3].ToString();
        else gears.Add(new JsonObject { ["slot"] = rejectedSlot.ToString(), ["auth_id"] = ids[3].ToString() });

        // Failed saves do not persist an operation; repeated attempts still diagnose the same refusal.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var failure = await Send("mercenary/start", invalid, "slot-denied");
            MercenarySlotDiagnosticLogCapture.AssertNativeFailure(protocol, session, failure);
            var current = protocol.DecryptResponseBody(await Send("mercenary/list", new()), session.Key);
            Assert.True(JsonNode.DeepEquals(saved["user_mercenaries"], current["user_mercenaries"]));
            Assert.Equal(before, await CountsAsync(scope, session.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations " +
                "WHERE user_id=@user_id AND operation_id='slot-denied';", session.Id));
        }
        Assert.Equal(2, capture.Entries.Count);
        Assert.All(capture.Entries, entry => MercenarySlotDiagnosticLogCapture.AssertEvidence(
            entry, session, 201, rank, rank == 1 ? 1 : 2, rejectedSlot, ids[3]));

        var corrected = await Send("mercenary/start",
            PostgresMercenarySupportEndpointTests.Selection((3, 201, ids[2], 0)), "slot-denied");
        Assert.Equal(HttpStatusCode.OK, corrected.StatusCode);
        Assert.Null(corrected.Envelope["error"]);
        Assert.Equal("201", protocol.DecryptResponseBody(corrected, session.Key)["user_mercenaries"]![0]!["unit_id"]!.ToString());
        Assert.Equal(2, capture.Entries.Count);

        Task<ProtocolHttpResponse> Send(string route, JsonObject body, string? operation = null) =>
            protocol.PostEncryptedAsync(prefix + "/" + route, session.Key, body.DeepClone().AsObject(),
                session.UserId, session.Token, session.SessionId, operationId: operation);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task GrantedRank5UnitsAcceptNativeFourSlotRowsWithZeroPlaceholders(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var capture = new MercenarySlotDiagnosticLogCapture();
        using var factory = scope.Factory(builder => builder.ConfigureLogging(logging => logging.AddProvider(capture)));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) " +
            "VALUES(@user_id,6008,5),(@user_id,6010,5),(@user_id,7602,5),(@user_id,13102,5);", session.Id);
        foreach (var thirdUnit in new[] { 7602, 13102 })
        {
            var body = PostgresMercenarySupportEndpointTests.Selection(
                (1, 6008, ids[0], ids[1]), (2, 6010, ids[2], 0), (3, thirdUnit, ids[3], 0));
            foreach (var row in body["user_mercenaries"]!.AsArray())
            {
                row!["mercenary_id"] = row["mercenary_id"]!.ToString();
                row["unit_id"] = row["unit_id"]!.ToString();
                foreach (var gear in row["equipments"]!.AsArray())
                {
                    gear!["slot"] = gear["slot"]!.ToString();
                    gear["auth_id"] = gear["auth_id"]!.ToString();
                }
                row["equipments"]!.AsArray().Add(new JsonObject { ["slot"] = "3", ["auth_id"] = "0" });
                row["equipments"]!.AsArray().Add(new JsonObject { ["slot"] = "4", ["auth_id"] = "0" });
            }
            var response = await protocol.PostEncryptedAsync(prefix + "/mercenary/start", session.Key, body,
                session.UserId, session.Token, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Null(response.Envelope["error"]);
            var rows = protocol.DecryptResponseBody(response, session.Key)["user_mercenaries"]!.AsArray();
            Assert.Equal(3, rows.Count);
            Assert.All(rows, row =>
            {
                Assert.Equal("0", row!["equipment_auth_id_3"]!.ToString());
                Assert.Equal("0", row["equipment_auth_id_4"]!.ToString());
            });
            Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(*) FROM player_mercenary_support_equipments WHERE user_id=@user_id;", session.Id));
        }
        Assert.Empty(capture.Entries);
    }

    private static async Task<long[]> CountsAsync(MercenarySupportTestScope scope, long userId)
    {
        var counts = new List<long>();
        foreach (var query in new[]
        {
            "SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id",
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id",
            "SELECT COALESCE(SUM(amount),0) FROM player_asset_balances WHERE user_id=@user_id",
            "SELECT COUNT(*) FROM mercenary_battle_uses WHERE owner_user_id=@user_id AND claimed_at IS NOT NULL",
            "SELECT COUNT(*) FROM player_mercenary_supports WHERE user_id=@user_id",
            "SELECT COUNT(*) FROM player_mercenary_support_equipments WHERE user_id=@user_id"
        }) counts.Add(await scope.ScalarAsync(query, userId));
        return counts.ToArray();
    }
}
