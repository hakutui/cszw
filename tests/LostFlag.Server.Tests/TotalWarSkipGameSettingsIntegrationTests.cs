using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TotalWarSkipGameSettingsIntegrationTests(LostFlagFactory factory) : IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    public async Task NativePreloadPublishesTenSkipsOnlyWhenTotalWarIsEnabled(string prefix, bool enabled)
    {
        using var app = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("GameplayPublication:EnableTotalWar", enabled.ToString()));
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, prefix);
        var response = await protocol.PostEncryptedAsync(prefix + "/user/preload", session.CryptoKey,
            new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var settings = protocol.DecryptResponseBody(response, session.CryptoKey)["game_settings"]!.AsArray();
        Assert.Equal(settings.Count, settings.Select(row => row!["id"]!.GetValue<string>()).Distinct().Count());
        var limits = settings.Where(row => row!["key_category"]!.GetValue<string>() == "limit_skip_num_totalwar").ToArray();
        if (!enabled) { Assert.Empty(limits); return; }
        var limit = Assert.Single(limits)!;
        Assert.Equal("0", limit["key_id"]!.GetValue<string>());
        Assert.Equal("10", limit["value"]!.GetValue<string>());
    }
}
