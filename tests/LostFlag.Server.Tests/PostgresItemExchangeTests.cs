using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresItemExchangeTests
{
    [Theory]
    [InlineData("/api", 2, 0)]
    [InlineData("/api0000", 2, 0)]
    [InlineData("/api", 1128, 2302)]
    [InlineData("/api0000", 1128, 2302)]
    [InlineData("/api", 9999, 2302)]
    [InlineData("/api0000", 9999, 2302)]
    [InlineData("/api", 10000, 2302)]
    [InlineData("/api0000", 10000, 2302)]
    [InlineData("/api", 10001, 2302)]
    [InlineData("/api0000", 10001, 2302)]
    [InlineData("/api", 99999, 2302)]
    [InlineData("/api0000", 99999, 2302)]
    public async Task ExclusiveMaterialConvertsAndReplaysAfterRestart(string prefix, int quantity, int commonBefore)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        string response;
        var request = new JsonObject { ["item_id"] = 2000101, ["num"] = quantity };
        using (var factory = scope.Factory())
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            request["user_id"] = session.Id;
            request["uuid"] = session.Uuid;
            var assets = factory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
            await assets.TransactAsync(new(session.Id, "exchange-seed", "exchange-seed", "fixture", 1,
                [new PlayerAssetMutation(2201, 2000101, quantity + 1)], "{}", DateTimeOffset.UtcNow), CancellationToken.None);
            if (commonBefore > 0)
            {
                await assets.TransactAsync(new(session.Id, "exchange-common-seed", "exchange-common-seed", "fixture", 1,
                    [new PlayerAssetMutation(2201, 2000001, commonBefore)], "{}", DateTimeOffset.UtcNow), CancellationToken.None);
            }
            var result = await protocol.PostEncryptedAsync($"{prefix}/item/exchange", session.Key, request,
                session.UserId, session.Token, session.SessionId, operationId: "native-exchange");
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            response = protocol.DecryptResponseBody(result, session.Key).ToJsonString();
        }
        using var rebuilt = scope.Factory();
        var replayProtocol = new ProtocolTestClient(rebuilt.CreateClient());
        var replay = await replayProtocol.PostEncryptedAsync($"{prefix}/item/exchange", session.Key, request,
            session.UserId, session.Token, session.SessionId, operationId: "native-exchange");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(response, replayProtocol.DecryptResponseBody(replay, session.Key).ToJsonString());
        var insufficient = await replayProtocol.PostEncryptedAsync($"{prefix}/item/exchange", session.Key, request,
            session.UserId, session.Token, session.SessionId, operationId: "insufficient-exchange");
        Assert.Equal(HttpStatusCode.BadRequest, insufficient.StatusCode);
        var after = await rebuilt.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(session.Id, CancellationToken.None);
        Assert.Equal(1, Assert.Single(after.Items, item => item.ItemId == 2000101).Amount);
        Assert.Equal(commonBefore + quantity, Assert.Single(after.Items, item => item.ItemId == 2000001).Amount);
    }
}
