using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed class PostgresKoikoiVoiceEndpointTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RestoredOpponentsAfter2020CanStartAllDifficultiesAndReauthenticate(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        using var app = scope.CreateFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("LostFlag:CompatibilityServerTime", "2020-02-25T13:00:00+09:00"));
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var assetStore = app.Services.GetRequiredService<PostgresPlayerAssetStore>();
        await assetStore.TransactAsync(new(long.Parse(session.UserId), "koikoi-endpoint-funds", "funds", "test", 0,
            [new(6000, 0, 5000)], "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        var opponents = new[] { 1503, 2202, 14801, 10001 };
        foreach (var unit in opponents)
        foreach (var difficulty in new[] { 1, 2, 3 })
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/minigamekoikoi/start", session.CryptoKey,
                new JsonObject { ["minigame_koikoi_unit_id"] = unit, ["difficulty"] = difficulty, ["is_skip"] = 0 },
                session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var started = protocol.DecryptResponseBody(response, session.CryptoKey);
            Assert.Equal(unit.ToString(), started["user_koikoi_manager"]!["minigame_koikoi_unit_id"]!.ToString());
            Assert.Contains(started["user_minigame_koikoi_unit_list"]!.AsArray(),
                row => row!["minigame_koikoi_unit_id"]!.ToString() == unit.ToString());
        }
        var invalid = await protocol.PostEncryptedAsync(prefix + "/minigamekoikoi/start", session.CryptoKey,
            new JsonObject { ["minigame_koikoi_unit_id"] = 1503, ["difficulty"] = 99, ["is_skip"] = 0 },
            session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var rebuilt = scope.CreateFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("LostFlag:CompatibilityServerTime", "2020-02-25T13:00:00+09:00"));
        using var rebuiltClient = rebuilt.CreateClient();
        protocol = new ProtocolTestClient(rebuiltClient);
        session = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
        var top = await protocol.PostEncryptedAsync(prefix + "/minigamekoikoi/top", session.CryptoKey, new JsonObject(),
            session.UserId, session.AccessToken, session.SessionId);
        var projected = protocol.DecryptResponseBody(top, session.CryptoKey)["user_minigame_koikoi_unit_list"]!.AsArray();
        Assert.All(opponents, unit => Assert.Contains(projected,
            row => row!["minigame_koikoi_unit_id"]!.ToString() == unit.ToString()));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task VoicePreviewIsFreeBeforeFirstMatchAndExistingGrantRemainsOnceAfterRestart(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        using var app = scope.CreateFactory();
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId);
        await app.Services.GetRequiredService<IPlayerStore>().AdvanceIntroductionCheckpointAsync(
            user, session.AccessToken, 20, CancellationToken.None);
        await Post("/minigamekoikoi/checkpoint", new() { ["tutorial_type"] = 1, ["checkpoint"] = 2 });
        var assets = app.Services.GetRequiredService<IPlayerAssetReader>();
        var before = await assets.GetAssetsAsync(user, CancellationToken.None);
        Assert.DoesNotContain(before.Items, item => item.ItemId == 18000101);
        Assert.Equal("1", (await Post("/unit/voice_list", new() { ["unit_id"] = 101 }))
            ["is_unlock_koikoi_voice"]!.GetValue<string>());
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(before),
            System.Text.Json.JsonSerializer.Serialize(await assets.GetAssetsAsync(user, CancellationToken.None)));
        Assert.DoesNotContain(await app.Services.GetRequiredService<IBattleSettlementStore>()
            .ListAssetLedgerAsync(user, CancellationToken.None), entry => entry.SourceKind == "koikoi_voice");
        foreach (var attempt in new[] { 0, 1 })
        {
            var start = await Post("/minigamekoikoi/start", new()
            {
                ["minigame_koikoi_unit_id"] = 101, ["difficulty"] = 1, ["is_skip"] = 0
            });
            AssertVoice(start);
            Assert.Equal("1", (await Post("/unit/voice_list", new() { ["unit_id"] = 101 }))
                ["is_unlock_koikoi_voice"]!.GetValue<string>());
        }
        var after = await assets.GetAssetsAsync(user, CancellationToken.None);
        Assert.Equal(before.FreeCoin, after.FreeCoin);
        Assert.Equal(before.MinigamePoint - 2 * 150, after.MinigamePoint);
        Assert.Equal(1, after.Items.Single(item => item.ItemId == 18000101).Amount);
        Assert.Single(await app.Services.GetRequiredService<IBattleSettlementStore>()
            .ListAssetLedgerAsync(user, CancellationToken.None), entry => entry.SourceKind == "koikoi_voice");
        using var rebuilt = scope.CreateFactory();
        using var rebuiltClient = rebuilt.CreateClient();
        protocol = new ProtocolTestClient(rebuiltClient);
        session = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
        AssertVoice(await Post("/minigamekoikoi/top", new()));
        Assert.Equal("1", (await Post("/unit/voice_list", new() { ["unit_id"] = 101 }))
            ["is_unlock_koikoi_voice"]!.GetValue<string>());

        async Task<JsonObject> Post(string route, JsonObject body)
        {
            var response = await protocol.PostEncryptedAsync(prefix + route, session.CryptoKey, body,
                session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, session.CryptoKey);
        }
    }

    private static void AssertVoice(JsonObject body) => Assert.Equal("1",
        body["user_items"]!.AsArray().Single(item => item!["item_id"]!.ToString() == "18000101")!["item_num"]!.ToString());
}
