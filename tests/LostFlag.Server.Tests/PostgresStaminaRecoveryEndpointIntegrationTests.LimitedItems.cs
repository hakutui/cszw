using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresStaminaRecoveryEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api", 11, 911)]
    [InlineData("/api0000", 11, 911)]
    [InlineData("/api", 105, 1005)]
    [InlineData("/api0000", 105, 1005)]
    [InlineData("/api", 999, 1899)]
    [InlineData("/api0000", 999, 1899)]
    public async Task HistoricalLimitedItemRecoversNineNativeMixedItemsOnceAndRejectsUnknownItems(
        string prefix, int initialStamina, int expectedStamina)
    {
        const int limitedItemId = 900001;
        const int unknownItemId = 9999999;
        await using var scope = await PostgresStaminaEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.SeedItemAsync(userId, limitedItemId, 12);
        await scope.SeedItemAsync(userId, unknownItemId, 9);
        await scope.SetStaminaAsync(userId, initialStamina, 0);

        var request = NativeMixedRecoveryRequest(session, limitedItemId);
        request["items"]![0]!["item_num"] = 9;
        var operationId = $"postgres-limited-stamina-{Guid.NewGuid():N}";
        var first = await PostAsync(request, operationId);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstBody = protocol.DecryptResponseBody(first, session.CryptoKey);
        Assert.Equal(initialStamina.ToString(CultureInfo.InvariantCulture), RequiredString(firstBody, "before_stamina"));
        Assert.Equal(expectedStamina.ToString(CultureInfo.InvariantCulture), RequiredString(firstBody, "stamina"));
        Assert.Equal(expectedStamina.ToString(CultureInfo.InvariantCulture),
            RequiredString(firstBody["updated_user_data"]!["user_status"]!.AsObject(), "stamina"));
        var item = Assert.Single(firstBody["updated_user_data"]!["user_items"]!.AsArray(),
            row => RequiredString(row!.AsObject(), "item_id") == limitedItemId.ToString(CultureInfo.InvariantCulture));
        Assert.Equal("3", RequiredString(item!.AsObject(), "item_num"));
        Assert.Equal(3, await scope.ReadItemAmountAsync(userId, limitedItemId));
        Assert.Equal(expectedStamina, await scope.ReadStaminaAsync(userId));

        var replay = await PostAsync(request, operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(firstBody.ToJsonString(), protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(3, await scope.ReadItemAmountAsync(userId, limitedItemId));
        Assert.Equal(expectedStamina, await scope.ReadStaminaAsync(userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_stamina_recovery_operations WHERE user_id = @user_id;", userId));

        // An unknown entry must reject the entire native plan without spending the known item.
        var unsupportedRequest = NativeMixedRecoveryRequest(session, limitedItemId);
        unsupportedRequest["items"]!.AsArray().Add(new JsonObject
        {
            ["item_id"] = unknownItemId,
            ["item_num"] = 1
        });
        var unsupported = await PostAsync(unsupportedRequest, $"postgres-unknown-stamina-{Guid.NewGuid():N}");
        AssertFailure(unsupported, StaminaRecoveryPolicy.UnsupportedErrorCode, "尚不支持");
        Assert.Equal(3, await scope.ReadItemAmountAsync(userId, limitedItemId));
        Assert.Equal(9, await scope.ReadItemAmountAsync(userId, unknownItemId));
        Assert.Equal(expectedStamina, await scope.ReadStaminaAsync(userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = @source_kind;",
            userId, StaminaRecoveryPolicy.Operation));

        Task<ProtocolHttpResponse> PostAsync(JsonObject body, string operation) =>
            protocol.PostEncryptedAsync(
                $"{prefix}/user/stamina_recover", session.CryptoKey, body,
                session.UserId, session.AccessToken, session.SessionId, operationId: operation);
    }
}
