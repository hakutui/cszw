using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class ExpeditionEndpointsIntegrationTests
{
    private const int CompletionItemId = 14_000_002;
    private const int CompletionShopItemId = 830_027;

    [Theory]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    public async Task ExpeditionCompletionItemPurchaseUseReloginReplayAndFinishGrantRewardsExactlyOnce(
        string prefix, bool explicitOperationId)
    {
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2030, 5, 6, 3, 0, 0, TimeSpan.Zero));
        using var lifecycleFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("LostFlag:CompatibilityServerTime", CompatibilityServerTime);
            builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
            builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var assets = lifecycleFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        var reader = lifecycleFactory.Services.GetRequiredService<IPlayerAssetReader>();
        var seedKey = $"completion-item-seed:{Guid.NewGuid():N}";
        var seeded = await assets.TransactAsync(new PlayerAssetTransactionCommand(
            userId, seedKey, seedKey, "completion_item_test", CompletionShopItemId,
            [new PlayerAssetMutation(NormalShopCatalog.FreePreciousCoinAssortmentType, 0, 1_000),
             new PlayerAssetMutation(NormalShopCatalog.OrdinaryCoinAssortmentType, 0, 17),
             new PlayerAssetMutation(1001, 0, 29),
             new PlayerAssetMutation(ExpeditionItemUsePolicy.ItemAssortmentType, AcceleratorItemId, 3)],
            "{}", clock.GetUtcNow()), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, seeded.Status);
        var beforePurchase = await reader.GetAssetsAsync(userId, CancellationToken.None);

        var purchased = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/buy_item", session.CryptoKey,
            new JsonObject
            {
                ["shop_category"] = NormalShopCatalog.ItemShopCategory,
                ["shop_item_id"] = CompletionShopItemId,
                ["purchase_num"] = 1
            }, session.UserId, session.AccessToken, session.SessionId,
            operationId: $"completion-purchase:{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.OK, purchased.StatusCode);
        var afterPurchase = await reader.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(beforePurchase.FreeCoin - 500, afterPurchase.FreeCoin);
        Assert.Equal(beforePurchase.OrdinaryCoin, afterPurchase.OrdinaryCoin);
        Assert.Equal(beforePurchase.PaidCoin, afterPurchase.PaidCoin);
        Assert.Equal(ItemAmount(beforePurchase, CompletionItemId) + 1,
            ItemAmount(afterPurchase, CompletionItemId));
        Assert.Equal(ItemAmount(beforePurchase, AcceleratorItemId),
            ItemAmount(afterPurchase, AcceleratorItemId));

        var offered = await ReadExpeditionRequestAsync(protocol, prefix, session);
        var authId = ReadString(offered, "auth_id");
        var accepted = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/accept", session.CryptoKey,
            BuildAcceptBody(authId),
            session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var acceptedRequest = Assert.Single(protocol.DecryptResponseBody(accepted, session.CryptoKey)
            ["user_expedition_requests"]!.AsArray())!.AsObject();
        Assert.True(ParseProtocolTime(ReadString(acceptedRequest, "end_time")) > clock.GetUtcNow());

        var operationId = explicitOperationId ? $"completion-use:{Guid.NewGuid():N}" : null;
        var used = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/use_items", session.CryptoKey,
            BuildUseItemsBody(authId, CompletionItemId, 1, useLegacyStrings: false),
            session.UserId, session.AccessToken, session.SessionId, operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, used.StatusCode);
        var usedBody = protocol.DecryptResponseBody(used, session.CryptoKey);
        var completedRequest = AssertUseItemsResponse(usedBody);
        Assert.Equal("30", ReadString(completedRequest, "status"));
        Assert.Equal("0", ReadString(completedRequest, "is_expired"));
        Assert.Equal(clock.GetUtcNow(), ParseProtocolTime(ReadString(completedRequest, "end_time")));
        var afterUse = await reader.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(ItemAmount(beforePurchase, CompletionItemId), ItemAmount(afterUse, CompletionItemId));
        Assert.Equal(ItemAmount(beforePurchase, AcceleratorItemId), ItemAmount(afterUse, AcceleratorItemId));
        Assert.Equal(afterPurchase.FreeCoin, afterUse.FreeCoin);
        Assert.Equal(afterPurchase.OrdinaryCoin, afterUse.OrdinaryCoin);
        Assert.Equal(afterPurchase.PaidCoin, afterUse.PaidCoin);

        var alternatePrefix = prefix == "/api" ? "/api0000" : "/api";
        var relogin = await ReLoginAsync(protocol, alternatePrefix, session);
        var replay = await protocol.PostEncryptedAsync(
            $"{alternatePrefix}/expedition/use_items", relogin.CryptoKey,
            BuildUseItemsBody(authId, CompletionItemId, 1, useLegacyStrings: true),
            relogin.UserId, relogin.AccessToken, relogin.SessionId, operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(usedBody, protocol.DecryptResponseBody(replay, relogin.CryptoKey)));
        var listed = await ReadExpeditionRequestAsync(protocol, alternatePrefix, relogin);
        Assert.Equal("30", ReadString(listed, "status"));
        Assert.Equal("0", ReadString(listed, "is_expired"));
        Assert.Equal(clock.GetUtcNow(), ParseProtocolTime(ReadString(listed, "end_time")));
        var beforeFinish = await reader.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(afterUse.Items.OrderBy(item => item.ItemId), beforeFinish.Items.OrderBy(item => item.ItemId));
        Assert.Equal(afterUse.FreeCoin, beforeFinish.FreeCoin);

        var finishBody = new JsonObject { ["auth_id"] = authId };
        var finished = await protocol.PostEncryptedAsync(
            $"{alternatePrefix}/expedition/finish", relogin.CryptoKey, finishBody,
            relogin.UserId, relogin.AccessToken, relogin.SessionId);
        Assert.Equal(HttpStatusCode.OK, finished.StatusCode);
        var finishedBody = protocol.DecryptResponseBody(finished, relogin.CryptoKey);
        Assert.NotEmpty(finishedBody["user_items"]!.AsArray());
        Assert.Equal("200", ReadString(finishedBody["reward"]!.AsObject(), "ordinary_coin"));
        var afterFinish = await reader.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(beforeFinish.OrdinaryCoin + 200, afterFinish.OrdinaryCoin);
        Assert.Equal(beforeFinish.FreeCoin, afterFinish.FreeCoin);
        Assert.Equal(beforeFinish.PaidCoin, afterFinish.PaidCoin);
        var finishReplay = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/finish", relogin.CryptoKey, finishBody,
            relogin.UserId, relogin.AccessToken, relogin.SessionId);
        Assert.Equal(HttpStatusCode.OK, finishReplay.StatusCode);
        Assert.True(JsonNode.DeepEquals(finishedBody,
            protocol.DecryptResponseBody(finishReplay, relogin.CryptoKey)));
        var afterFinishReplay = await reader.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(afterFinish.OrdinaryCoin, afterFinishReplay.OrdinaryCoin);
        Assert.Equal(afterFinish.FreeCoin, afterFinishReplay.FreeCoin);
        Assert.Equal(afterFinish.PaidCoin, afterFinishReplay.PaidCoin);
        Assert.Equal(afterFinish.Items.OrderBy(item => item.ItemId),
            afterFinishReplay.Items.OrderBy(item => item.ItemId));
    }
}
