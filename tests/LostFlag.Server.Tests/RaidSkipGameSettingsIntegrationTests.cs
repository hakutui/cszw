using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RaidSkipGameSettingsIntegrationTests(LostFlagFactory factory) : IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    public async Task NativePreloadPublishesTheEnforcedLimitOnlyWhenRaidIsEnabled(string prefix, bool enabled)
    {
        using var app = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("GameplayPublication:EnableRaid", enabled.ToString()));
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, prefix);
        var response = await protocol.PostEncryptedAsync(prefix + "/user/preload", session.CryptoKey,
            new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var settings = protocol.DecryptResponseBody(response, session.CryptoKey)["game_settings"]!.AsArray();
        Assert.Equal(settings.Count, settings.Select(row => row!["id"]!.GetValue<string>()).Distinct().Count());
        var levels = settings.Where(row => row!["key_category"]!.GetValue<string>() == "raid_battle_possible_level")
            .OrderBy(row => int.Parse(row!["key_id"]!.GetValue<string>())).ToArray();
        Assert.Equal(new[] { "0", "1", "2", "3" }, levels.Select(row => row!["key_id"]!.GetValue<string>()));
        Assert.Equal(new[] { "0", "1", "10", "50" }, levels.Select(row => row!["value"]!.GetValue<string>()));
        var limits = settings.Where(row => row!["key_category"]!.GetValue<string>() == "limit_skip_num_raid").ToArray();
        if (!enabled) { Assert.Empty(limits); return; }
        var limit = Assert.Single(limits)!;
        Assert.Equal("0", limit["key_id"]!.GetValue<string>());
        Assert.Equal("10", limit["value"]!.GetValue<string>());
        Assert.Equal(RaidSkipGameSettingsProjectionPolicy.LimitSkipNum.ToString(), limit["value"]!.GetValue<string>());
    }
}
