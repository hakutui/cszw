using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresSpecializedGameplayPieceTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TotalWarSaveAndClearRefreshNativeOverviewWithoutReentering(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder => builder.UseSetting("GameplayPublication:TotalWarId", "1"));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedCachePieces(scope, session.Id);

        async Task<JsonObject> Save(JsonArray ids)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/totalwar/edit_kaleidoscope", session.Key,
                new JsonObject { ["totalwar_id"] = 1, ["piece_auth_ids"] = ids },
                session.UserId, session.Token, session.SessionId);
            Assert.Null(response.Envelope["error"]);
            return protocol.DecryptResponseBody(response, session.Key);
        }

        var saved = await Save(CachePieceIds());
        Assert.Equal("10", saved["cost"]!.ToString());
        Assert.Equal("20", saved["assessment_score"]!.ToString());
        var update = Assert.IsType<JsonObject>(saved["updated_user_data"]);
        var board = Assert.IsType<JsonObject>(update["user_totalwar_kaleidoscope"]);
        Assert.Equal("1", board["totalwar_id"]!.ToString());
        Assert.Equal("10", board["cost"]!.ToString());
        Assert.Equal("30", board["max_cost"]!.ToString());
        Assert.Equal("20", board["assessment_score"]!.ToString());
        Assert.Equal("7250", Assert.Single(board["piece_effects"]!.AsArray())!["effect_value"]!.ToString());
        Assert.Equal(6, update["user_totalwar_pieces"]!.AsArray().Count);
        Assert.All(update["user_totalwar_pieces"]!.AsArray(), piece =>
            Assert.Equal("1", piece!["is_in_kaleidoscope"]!.ToString()));
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var top = await Run(flow, session, "totalwar_top", null, DateTimeOffset.UtcNow,
            new JsonObject { ["totalwar_id"] = 1 });
        Assert.Equal(top["user_totalwar_kaleidoscope"]!.ToJsonString(), board.ToJsonString());

        var cleared = await Save(new JsonArray());
        var clearUpdate = cleared["updated_user_data"]!;
        var empty = clearUpdate["user_totalwar_kaleidoscope"]!;
        Assert.Equal("0", empty["cost"]!.ToString());
        Assert.Equal("0", empty["assessment_score"]!.ToString());
        Assert.Equal("30", empty["max_cost"]!.ToString());
        Assert.Empty(empty["piece_effects"]!.AsArray());
        Assert.All(clearUpdate["user_totalwar_pieces"]!.AsArray(), piece =>
            Assert.Equal("0", piece!["is_in_kaleidoscope"]!.ToString()));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND is_in_kaleidoscope;", session.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TotalWarEditReplayKeepsReceiptButRefreshesCurrentSelection(bool legacyReceipt)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder => builder.UseSetting("GameplayPublication:TotalWarId", "1"));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await SeedCachePieces(scope, session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var now = DateTimeOffset.UtcNow;
        var body = new JsonObject { ["totalwar_id"] = 1, ["piece_auth_ids"] = CachePieceIds() };
        await Run(flow, session, "totalwar_edit_kaleidoscope", "cache-save", now, body);
        if (legacyReceipt)
            await scope.ExecuteAsync("""
                UPDATE player_operations SET response_json=(response_json::jsonb-'updated_user_data')::text
                WHERE user_id=@user_id AND route='specialized/totalwar_edit_kaleidoscope' AND operation_id='cache-save';
                """, session.Id);
        var frozen = await Receipt();
        foreach (var selection in new[] { new JsonArray(1400090001), new JsonArray() })
        {
            var expected = await Run(flow, session, "totalwar_edit_kaleidoscope", "change-" + selection.Count,
                now.AddSeconds(1), new JsonObject { ["totalwar_id"] = 1, ["piece_auth_ids"] = selection });
            var replay = await Run(flow, session, "totalwar_edit_kaleidoscope", "cache-save", now.AddMinutes(1), body);
            Assert.Equal("10", replay["cost"]!.ToString());
            Assert.Equal("20", replay["assessment_score"]!.ToString());
            Assert.Equal(expected["updated_user_data"]!.ToJsonString(), replay["updated_user_data"]!.ToJsonString());
            Assert.Equal(selection.Count, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND is_in_kaleidoscope;", session.Id));
        }
        Assert.Equal(frozen, await Receipt());
        await Run(flow, session, "totalwar_edit_kaleidoscope", "before-assessment", now.AddMinutes(2), body);
        await Run(flow, session, "totalwar_assess_kaleidoscope", "assessment", now.AddMinutes(3),
            new JsonObject { ["totalwar_id"] = 1 });
        var afterAssessment = await Run(flow, session, "totalwar_edit_kaleidoscope", "cache-save", now.AddMinutes(4), body);
        Assert.Empty(afterAssessment["updated_user_data"]!["user_totalwar_pieces"]!.AsArray());
        Assert.Equal(6, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND disposed_at IS NOT NULL;", session.Id));

        using var nextPeriod = scope.Factory(builder => builder.UseSetting("GameplayPublication:TotalWarId", "2"));
        var otherFlow = nextPeriod.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var oldReplay = await Run(otherFlow, session, "totalwar_edit_kaleidoscope", "cache-save", now.AddMinutes(5), body);
        Assert.Equal("10", oldReplay["cost"]!.ToString());
        Assert.Null(oldReplay["updated_user_data"]);

        async Task<string> Receipt()
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var query = new NpgsqlCommand("""
                SELECT response_json FROM player_operations WHERE user_id=@user_id
                  AND route='specialized/totalwar_edit_kaleidoscope' AND operation_id='cache-save';
                """, connection);
            query.Parameters.AddWithValue("user_id", session.Id);
            return (string)(await query.ExecuteScalarAsync())!;
        }
    }

    private static JsonArray CachePieceIds() => new(Enumerable.Range(1400090001, 6)
        .Select(id => (JsonNode)JsonValue.Create(id)!).ToArray());

    private static Task SeedCachePieces(MercenarySupportTestScope scope, long user) => scope.ExecuteAsync("""
        INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
            totalwar_piece_effect_id,effect_size,effect_value,assessment_score,got_at,updated_at)
        VALUES(1400090001,@user_id,1,101,3,3,110001,1,1000,3,NOW(),NOW()),
            (1400090002,@user_id,1,102,4,1,110001,1,1100,4,NOW(),NOW()),
            (1400090003,@user_id,1,103,3,1,110001,1,1200,3,NOW(),NOW()),
            (1400090004,@user_id,1,104,4,1,110001,1,1300,4,NOW(),NOW()),
            (1400090005,@user_id,1,105,3,3,110001,1,1400,3,NOW(),NOW()),
            (1400090006,@user_id,1,106,3,1,110001,1,1250,3,NOW(),NOW());
        """, user);
}
