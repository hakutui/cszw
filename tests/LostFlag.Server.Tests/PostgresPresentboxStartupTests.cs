using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresPresentboxStartupTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task StartupCountsRefreshDrawingCapacityWithoutCreatingListSnapshots(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var now = DateTimeOffset.UtcNow;
        await PostgresExpeditionCapacityTests.SeedFor(scope, 7, session.Id, now);
        // 13000001 is the retired permanent drawing; use an ordinary drawing.
        await scope.ExecuteAsync("UPDATE player_expeditions SET drawing_item_id=13000002 WHERE user_id=@user_id AND drawing_item_id=13000001", session.Id);
        var inbox = factory.Services.GetRequiredService<IPresentboxStore>();
        var refreshedCount = await inbox.RefreshAndCountPendingAsync(session.Id, now, default);
        Assert.True(refreshedCount > 0);
        Assert.Equal((long)refreshedCount, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_presents WHERE user_id=@user_id", session.Id));
        foreach (var route in new[] { "preload", "home" })
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/user/" + route, session.Key,
                new JsonObject(), session.UserId, session.Token, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = protocol.DecryptResponseBody(response, session.Key);
            Assert.Equal((await inbox.CountPendingAsync(session.Id, DateTimeOffset.UtcNow, default)).ToString(),
                body["user_presents_num"]!.GetValue<string>());
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_list_snapshots WHERE user_id=@user_id", session.Id));
        }
    }
}
