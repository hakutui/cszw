using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalGachaEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeGachaShortageReloadsInsteadOfReturningTitleAndDoesNotCreateAwards(string prefix)
    {
        await using var scope = await PostgresGachaEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await EstablishSessionAsync(protocol);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var tutorial = await Send(4000101, "tutorial");
        Assert.Equal(HttpStatusCode.OK, tutorial.StatusCode);
        await SetCoins(600);
        var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
        var before = await assets.GetAssetsAsync(user, CancellationToken.None);
        var counts = await Counts();

        var failure = await Send(1000102, "shortage");
        AssertReloadDialog(failure);
        AssertReloadDialog(await Send(1000102, "shortage"));
        Assert.Equal(counts, await Counts());
        Assert.Equal(600, (await assets.GetAssetsAsync(user, CancellationToken.None)).FreeCoin);
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT COUNT(*) FROM player_operations WHERE user_id=@u " +
                "AND state='failed' AND error_code='normal_gacha_insufficient_free_coin';", connection);
            command.Parameters.AddWithValue("u", user);
            Assert.Equal(1L, await command.ExecuteScalarAsync());
        }

        // A completed error must not become a draw when funds later arrive.
        await SetCoins(3600);
        AssertReloadDialog(await Send(1000102, "shortage"));
        Assert.Equal(counts, await Counts());
        var success = await Send(1000102, "new-after-funding");
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        Assert.Null(success.Envelope["error"]);
        var body = protocol.DecryptResponseBody(success, session.CryptoKey);
        var buttons = Assert.Single(body["gachas"]!.AsArray())!["buttons"]!.AsArray();
        Assert.Equal("1", buttons.Single(x => x!["id"]!.ToString() == "1000101")!["is_playable"]!.ToString());
        Assert.Equal("0", buttons.Single(x => x!["id"]!.ToString() == "1000102")!["is_playable"]!.ToString());
        Assert.Equal(600, (await assets.GetAssetsAsync(user, CancellationToken.None)).FreeCoin);
        var after = await Counts();
        var replay = await Send(1000102, "new-after-funding");
        Assert.True(JsonNode.DeepEquals(body, protocol.DecryptResponseBody(replay, session.CryptoKey)));
        Assert.Equal(after, await Counts());

        Task<ProtocolHttpResponse> Send(int buttonId, string operation) => protocol.PostEncryptedAsync(
            prefix + "/gacha/play", session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = buttonId, ["request_id"] = operation },
            session.UserId, session.AccessToken, session.SessionId);

        void AssertReloadDialog(ProtocolHttpResponse response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var error = response.Envelope["error"]!.AsObject();
            Assert.Equal("4100", error["code"]!.ToString());
            Assert.Contains("宝珠不足", error["mes"]!.ToString());
            Assert.Equal("70", Assert.Single(error["btns"]!.AsArray())!["type"]!.ToString());
            Assert.Empty(protocol.DecryptResponseBody(response, session.CryptoKey));
        }

        async Task SetCoins(long amount)
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("UPDATE player_asset_balances SET amount=@amount " +
                "WHERE user_id=@u AND assortment_type=1002 AND asset_id=0;", connection);
            command.Parameters.AddWithValue("u", user); command.Parameters.AddWithValue("amount", amount);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        async Task<long[]> Counts()
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT ARRAY[" +
                "(SELECT COUNT(*) FROM normal_gacha_alpha_orders WHERE user_id=@u)," +
                "(SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id=@u)," +
                "(SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@u)," +
                "(SELECT COUNT(*) FROM player_units WHERE user_id=@u)," +
                "(SELECT COUNT(*) FROM player_equipments WHERE user_id=@u)]::bigint[];", connection);
            command.Parameters.AddWithValue("u", user);
            return Assert.IsType<long[]>(await command.ExecuteScalarAsync());
        }
    }
}
