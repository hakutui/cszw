using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresKoikoiEconomyTests
{
    [Theory]
    [InlineData("/api", 101, false)]
    [InlineData("/api", 101, true)]
    [InlineData("/api", 8301, false)]
    [InlineData("/api", 8301, true)]
    [InlineData("/api0000", 101, false)]
    [InlineData("/api0000", 101, true)]
    [InlineData("/api0000", 8301, false)]
    [InlineData("/api0000", 8301, true)]
    public async Task EncryptedDuelistSkipAcceptsNativeRequestAndChargesExactlyOnce(string prefix, int unit, bool automatic)
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests.PostgresNormalShopEndpointScope.CreateAsync();
        using var app = scope.CreateFactory();
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId);
        var assets = app.Services.GetRequiredService<PostgresPlayerAssetStore>();
        await Post("top", new(), "duelist-top");
        await assets.TransactAsync(new(user, "duelist-test-seed", "test-seed", "test", 0,
            [new(6000, 0, 10000), new(2201, 30000006, 1)], "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        var before = await assets.GetAssetsAsync(user, CancellationToken.None);
        var route = automatic ? "start" : "fixed_win_skip";
        var body = automatic ? new JsonObject
            { ["minigame_koikoi_unit_id"] = unit, ["difficulty"] = 3, ["is_skip"] = 1 }
            : new JsonObject { ["minigame_koikoi_unit_id"] = unit, ["skip_num"] = 1 };
        var first = await Post(route, body, "duelist-entry");
        var replay = await Post(route, body, "duelist-entry");
        var entered = await assets.GetAssetsAsync(user, CancellationToken.None);
        Assert.Equal(before.Items.Single(i => i.ItemId == 30000006).Amount - 1,
            entered.Items.FirstOrDefault(i => i.ItemId == 30000006)?.Amount ?? 0);
        if (automatic)
        {
            Assert.Equal(before.MinigamePoint - 750, entered.MinigamePoint);
            var result = await Post("finish", FinishBody(70, -10), "duelist-finish");
            var repeated = await Post("finish", FinishBody(70, -10), "duelist-finish");
            Assert.Equal("1750", result["koikoi_point"]!.ToString());
            Assert.Equal(result["koikoi_point"]!.ToString(), repeated["koikoi_point"]!.ToString());
            Assert.Equal(before.MinigamePoint + 1000, (await assets.GetAssetsAsync(user, CancellationToken.None)).MinigamePoint);
        }
        else
        {
            Assert.Equal("100", first["get_minigame_point"]!.ToString());
            Assert.Equal(first["get_minigame_point"]!.ToString(), replay["get_minigame_point"]!.ToString());
            Assert.Equal(before.MinigamePoint + 100, entered.MinigamePoint);
        }

        async Task<JsonObject> Post(string path, JsonObject request, string operation)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/minigamekoikoi/" + path,
                session.CryptoKey, request, session.UserId, session.AccessToken, session.SessionId, operationId: operation);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, session.CryptoKey);
        }
    }

    [Theory]
    [InlineData(101)]
    [InlineData(8301)]
    public async Task DuelistFixedSkipPreservesLastWholeRewardAndDailyCap(int unit)
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests.PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString, tickets: 2);
        await game.SetUsed(2950);
        var before = await game.Balance();
        var last = await game.Skip(unit, 1, "last-duelist-skip");
        Assert.Equal("100", last["get_minigame_point"]!.ToString());
        Assert.Equal("0", last["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        Assert.Equal("koikoi_skip_limit", (await Assert.ThrowsAsync<Protocol.ProtocolException>(() => game.Skip(unit, 1))).Code);
        Assert.Equal(before + 100, await game.Balance());
        var balance = await game.Assets.GetAssetsAsync(game.Session.UserId, CancellationToken.None);
        Assert.Equal(1, balance.Items.Single(i => i.ItemId == 30000006).Amount);
    }

    [Theory]
    [InlineData(101)]
    [InlineData(8301)]
    public async Task DuelistAutomaticPracticeConsumesTicketWithoutStakeOrReward(int unit)
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests.PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString, tickets: 1, points: 0);
        await game.SetUsed(3000);
        var before = await game.Balance();
        await game.Start(unit, 3, "duelist-practice", skip: true);
        Assert.Equal(before, await game.Balance());
        Assert.Equal("0", (await game.Call("finish", FinishBody(70, -10)))["koikoi_point"]!.ToString());
        Assert.Equal(before, await game.Balance());
    }
}
