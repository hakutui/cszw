using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresArtifactCollectionTests
{
    [Theory]
    [InlineData(0, 7)]
    [InlineData(1, 6)]
    public async Task CopiesUpgradeSeveralLevelsAndKeepInsufficientRemainder(int before, int copies)
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync();
        using var factory=scope.Factory(Configure);
        var protocol=new ProtocolTestClient(factory.CreateClient());
        var session=await MercenarySupportTestScope.LoginAsync(protocol,"/api");
        await scope.ExecuteAsync($"INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) VALUES(@user_id,10101,10101101,{copies});"+
            $"INSERT INTO player_artifact_modules(user_id,artifact_module_id,current_level,got_at,updated_at) VALUES(@user_id,10101101,{before},NOW(),NOW());",session.Id);
        var result=Ok(protocol,session,await List(protocol,session,"/api","several-levels"));
        var module=Assert.Single(result["user_artifact_modules"]!.AsArray())!;
        Assert.Equal("4",module["current_level"]!.ToString());
        Assert.Equal("1",module["stock_num"]!.ToString());
        Assert.Empty(Ok(protocol,session,await List(protocol,session,"/api"))["auto_upgrade_info"]!.AsArray());
    }

    [Theory]
    [InlineData("/api", 10101101)]
    [InlineData("/api0000", 10101101)]
    [InlineData("/api", 71701116)]
    [InlineData("/api0000", 71701116)]
    public async Task EarnedCopiesActivateAndAutomaticallyUpgradeWithoutChargingPoints(string prefix, int id)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync($"INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) VALUES(@user_id,10101,{id},2);", session.Id);
        var response = Ok(protocol, session, await List(protocol, session, prefix, "activate-earned"));
        var module = Assert.Single(response["user_artifact_modules"]!.AsArray())!;
        Assert.Equal("2", module["current_level"]!.GetValue<string>());
        Assert.Equal("0", module["stock_num"]!.GetValue<string>());
        var activation = Assert.Single(response["auto_upgrade_info"]!.AsArray())!;
        Assert.Equal("2", activation["before_stock_num"]!.GetValue<string>());
        Assert.Equal("0", activation["after_stock_num"]!.GetValue<string>());
        Assert.Equal("0", activation["before_level"]!.GetValue<string>());
        Assert.Equal("0", response["user_ruin_status"]!["ruin_point"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(response, Ok(protocol, session, await List(protocol, session, prefix, "activate-earned"))));
        var next = Ok(protocol, session, await List(protocol, session, prefix));
        Assert.Empty(next["auto_upgrade_info"]!.AsArray());
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='artifact-auto';", session.Id));
    }

    [Theory]
    [InlineData("/api", 10101101, 8)]
    [InlineData("/api0000", 10101201, 36)]
    [InlineData("/api", 10101301, 100)]
    [InlineData("/api0000", 10701401, 250)]
    [InlineData("/api", 10701501, 600)]
    [InlineData("/api0000", 71701116, 0)]
    public async Task MaxLevelDuplicatesConvertAtTheNativeRarityRateOnce(string prefix, int id, int price)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedMax(scope, session, id, 3);
        var first = Ok(protocol, session, await List(protocol, session, prefix, "convert-max"));
        var module = Assert.Single(first["user_artifact_modules"]!.AsArray())!;
        Assert.Equal("50", module["current_level"]!.GetValue<string>());
        Assert.Equal("0", module["stock_num"]!.GetValue<string>());
        Assert.Equal((price * 3).ToString(), first["user_ruin_status"]!["ruin_point"]!.GetValue<string>());
        Assert.Equal((price * 3).ToString(), first["user_ruin_status"]!["total_ruin_point"]!.GetValue<string>());
        var sold = Assert.Single(first["auto_sold_info"]!["sold_artifact_modules"]!.AsArray())!;
        Assert.Equal(id.ToString(), sold["artifact_module_id"]!.GetValue<string>());
        Assert.Equal("3", sold["num"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(first, Ok(protocol, session, await List(protocol, session, prefix, "convert-max"))));
        var second = Ok(protocol, session, await List(protocol, session, prefix));
        Assert.Empty(second["auto_sold_info"]!["sold_artifact_modules"]!.AsArray());
        Assert.Equal(price * 3, await scope.ScalarAsync("SELECT COALESCE(SUM(amount),0) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=10000;", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ConversionOverflowRollsBackCopiesAndOperationAndCanRetry(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedMax(scope, session, 10101101, 2);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) VALUES(@user_id,10000,0,2147483647);", session.Id);
        var failed = await List(protocol, session, prefix, "overflow");
        Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        Assert.Equal("inventory_asset_limit", failed.Envelope["error"]!["code"]!.GetValue<string>());
        Assert.Equal(2, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=10101;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='overflow';", session.Id));
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=0 WHERE user_id=@user_id AND assortment_type=10000;", session.Id);
        var success = Ok(protocol, session, await List(protocol, session, prefix, "overflow"));
        Assert.Equal("16", success["user_ruin_status"]!["ruin_point"]!.GetValue<string>());
    }

    private static Task SeedMax(MercenarySupportTestScope scope, SupportTestSession session, int id, int copies) =>
        scope.ExecuteAsync($"INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) VALUES(@user_id,10101,{id},{copies}); " +
            $"INSERT INTO player_artifact_modules(user_id,artifact_module_id,current_level,got_at,updated_at) VALUES(@user_id,{id},50,'2026-01-01Z','2026-01-01Z');", session.Id);
    private static Task<ProtocolHttpResponse> List(ProtocolTestClient protocol, SupportTestSession session, string prefix, string? key = null) =>
        protocol.PostEncryptedAsync(prefix + "/artifact/module_list", session.Key, new JsonObject(),
            session.UserId, session.Token, session.SessionId, operationId: key);
    private static JsonObject Ok(ProtocolTestClient protocol, SupportTestSession session, ProtocolHttpResponse response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return protocol.DecryptResponseBody(response, session.Key);
    }
    private static void Configure(IWebHostBuilder builder) => builder.UseSetting("Ruin:EnableExploration", "true");
}
