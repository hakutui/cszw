using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresRetiredCharacterBoardTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RetiredRoutesPreserveCompletedReceiptsClaimsAndAssets(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var app = scope.Factory();
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.ExecuteAsync("""
            INSERT INTO player_character_mission_claims
              (claim_id,user_id,unit_id,mission_id,progress,rewards_json,catalog_revision,claimed_at)
            VALUES('b8190000-0000-0000-0000-000000000001',@user_id,201,402010106,1,'[]','historical-board',now());
            INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,response_json,completed_at)
            VALUES(@user_id,'mission/character_reward_gain','board190','character-board-v1','completed','{"historical":true}',now());
            """, userId);
        var assets = app.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        var playerStore = app.Services.GetRequiredService<IPlayerStore>();
        var beforeAssets = JsonSerializer.Serialize(await assets.GetAssetsAsync(userId, default));
        var beforePlayer = JsonSerializer.Serialize(await playerStore.GetByUserIdAsync(userId, default));
        var beforeClaims = await SnapshotAsync(scope.ConnectionString, "player_character_mission_claims", userId);
        var beforeReceipts = await SnapshotAsync(scope.ConnectionString, "player_operations", userId);
        foreach (var (route, code) in new[]
        {
            ("/mission/character_list", "character_board_disabled"),
            ("/mission/character_reward_gain", "character_batch_claim_disabled")
        })
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var response = await protocol.PostEncryptedAsync(prefix + route, session.Key,
                    new JsonObject { ["request_id"] = "board190" }, session.UserId, session.Token, session.SessionId);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal(code, response.Envelope["error"]!["code"]!.GetValue<string>());
            }
        }
        Assert.Equal(beforeClaims, await SnapshotAsync(scope.ConnectionString, "player_character_mission_claims", userId));
        Assert.Equal(beforeReceipts, await SnapshotAsync(scope.ConnectionString, "player_operations", userId));
        Assert.Equal(beforeAssets, JsonSerializer.Serialize(await assets.GetAssetsAsync(userId, default)));
        Assert.Equal(beforePlayer, JsonSerializer.Serialize(await playerStore.GetByUserIdAsync(userId, default)));
    }

    private static async Task<string> SnapshotAsync(string connectionString, string table, long userId)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand($"SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text),'[]'::jsonb)::text FROM {table} t WHERE user_id=@user_id;", connection);
        query.Parameters.AddWithValue("user_id", userId);
        return (string)(await query.ExecuteScalarAsync())!;
    }
}
