using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UserNameEndpointIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task AccountNameRouteUsesCapturedEncryptedBodyAndReturnsOnlyUpdatedName(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
        var userId = long.Parse(account.UserId, CultureInfo.InvariantCulture);
        var before = await store.GetByUserIdAsync(userId, CancellationToken.None);
        var assetsBefore = await assets.GetAssetsAsync(userId, CancellationToken.None);
        Assert.NotNull(before);

        var legalRead = await protocol.PostEncryptedAsync(
            $"{prefix}/user/legal_read",
            account.CryptoKey,
            new JsonObject
            {
                ["termVersion"] = 0,
                ["privacyPolicyVersion"] = 0
            },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, legalRead.StatusCode);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/name",
            account.CryptoKey,
            BuildNameBody(account, " Shana "),
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, account.CryptoKey);
        Assert.Equal(new[] { "update_name" }, body.Select(property => property.Key));
        Assert.Equal(" Shana ", RequiredString(body, "update_name"));

        var after = await store.GetByUserIdAsync(userId, CancellationToken.None);
        var assetsAfter = await assets.GetAssetsAsync(userId, CancellationToken.None);
        Assert.NotNull(after);
        Assert.Equal(" Shana ", after!.UserName);
        Assert.Equal(before!.IntroductionCheckpoint, after.IntroductionCheckpoint);
        Assert.Equal(before.TutorialGachaPlayed, after.TutorialGachaPlayed);
        Assert.Equal(before.CheckedFunctionIds, after.CheckedFunctionIds);
        Assert.Equal(before.Units, after.Units);
        Assert.Equal(before.Decks, after.Decks);
        Assert.Equal(before.FavoriteUnitId, after.FavoriteUnitId);
        Assert.Equal(before.HomeBackgroundId, after.HomeBackgroundId);
        Assert.Equal(before.HomeBgmId, after.HomeBgmId);
        Assert.Equal(assetsBefore.SkillPoints, assetsAfter.SkillPoints);
        Assert.Equal(assetsBefore.OrdinaryCoin, assetsAfter.OrdinaryCoin);
        Assert.Equal(assetsBefore.FreeCoin, assetsAfter.FreeCoin);
        Assert.Equal(assetsBefore.Items, assetsAfter.Items);

        // Replaying the same captured command is idempotent and returns only
        // the persisted update_name field.
        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/user/name",
            account.CryptoKey,
            BuildNameBody(account, " Shana "),
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayBody = protocol.DecryptResponseBody(replay, account.CryptoKey);
        Assert.Equal(new[] { "update_name" }, replayBody.Select(property => property.Key));
        Assert.Equal(" Shana ", RequiredString(replayBody, "update_name"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task InvalidNameBodyIdentitySaveShapeAndTextAreRejectedWithoutMutation(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
        var userId = long.Parse(account.UserId, CultureInfo.InvariantCulture);
        var before = await store.GetByUserIdAsync(userId, CancellationToken.None);
        var assetsBefore = await assets.GetAssetsAsync(userId, CancellationToken.None);
        Assert.NotNull(before);

        var invalidRequests = new (JsonObject Body, string Code)[]
        {
            (WithField(
                BuildNameBody(account, "mismatched-user"),
                "user_id",
                userId + 1), "invalid_user_name_identity"),
            (WithoutField(
                BuildNameBody(account, "missing-user"),
                "user_id"), "invalid_user_name_body"),
            (WithField(
                BuildNameBody(account, "wrong-user-type"),
                "user_id",
                account.UserId), "invalid_user_name_body"),
            (WithField(
                BuildNameBody(account, "floating-user"),
                "user_id",
                userId + 0.5), "invalid_user_name_body"),
            (WithField(
                BuildNameBody(account, "overflow-user"),
                "user_id",
                ulong.MaxValue), "invalid_user_name_body"),
            (WithField(
                BuildNameBody(account, "negative-user"),
                "user_id",
                -1L), "invalid_user_name_identity"),
            (WithField(
                BuildNameBody(account, "mismatched-uuid"),
                "uuid",
                account.DeviceUuid + "-mismatch"), "invalid_user_name_identity"),
            (WithoutField(
                BuildNameBody(account, "missing-uuid"),
                "uuid"), "invalid_user_name_body"),
            (WithField(
                BuildNameBody(account, "wrong-uuid-type"),
                "uuid",
                123), "invalid_user_name_body"),
            (WithField(
                BuildNameBody(account, "empty-uuid"),
                "uuid",
                string.Empty), "invalid_user_name_body"),
            (WithField(
                BuildNameBody(account, "mismatched-save"),
                "is_save",
                0), "invalid_user_name_body"),
            (WithoutField(
                BuildNameBody(account, "missing-save"),
                "is_save"), "invalid_user_name_body"),
            (WithField(
                BuildNameBody(account, "wrong-save-type"),
                "is_save",
                "1"), "invalid_user_name_body"),
            (WithField(
                BuildNameBody(account, "boolean-save"),
                "is_save",
                true), "invalid_user_name_body"),
            (new JsonObject { ["name"] = "legacy-wire-name" }, "invalid_user_name_body"),
            (WithField(
                BuildNameBody(account, "wrong-name-type"),
                "update_name",
                new JsonObject()), "invalid_user_name_body"),
            (WithField(
                BuildNameBody(account, "null-name"),
                "update_name",
                null), "invalid_user_name_body"),
            (BuildNameBody(account, string.Empty), "invalid_user_name"),
            (BuildNameBody(account, "   "), "invalid_user_name"),
            (BuildNameBody(account, new string('x', 13)), "invalid_user_name"),
            (BuildNameBody(
                account,
                string.Concat(Enumerable.Repeat("e\u0301", 13))), "invalid_user_name"),
            (BuildNameBody(
                account,
                string.Concat(Enumerable.Repeat("\U0001F600", 13))), "invalid_user_name"),
            (BuildNameBody(account, "line\nfeed"), "invalid_user_name")
        };

        foreach (var (invalidBody, expectedCode) in invalidRequests)
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/user/name",
                account.CryptoKey,
                invalidBody,
                account.UserId,
                account.AccessToken);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                expectedCode,
                RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }

        var after = await store.GetByUserIdAsync(userId, CancellationToken.None);
        var assetsAfter = await assets.GetAssetsAsync(userId, CancellationToken.None);
        Assert.NotNull(after);
        Assert.Equal(before!.UserId, after!.UserId);
        Assert.Equal(before.DeviceUuid, after.DeviceUuid);
        Assert.Equal(before.AliasId, after.AliasId);
        Assert.Equal(before!.UserName, after!.UserName);
        Assert.Equal(before.CryptoKey, after.CryptoKey);
        Assert.Equal(before.AccessToken, after.AccessToken);
        Assert.Equal(before.SessionId, after.SessionId);
        Assert.Equal(before.IsCreated, after.IsCreated);
        Assert.Equal(before.TotalLoginCount, after.TotalLoginCount);
        Assert.Equal(before.LastLoginAt, after.LastLoginAt);
        Assert.Equal(before.IntroductionCheckpoint, after.IntroductionCheckpoint);
        Assert.Equal(before.TutorialGachaPlayed, after.TutorialGachaPlayed);
        Assert.Equal(before.CheckedFunctionIds, after.CheckedFunctionIds);
        Assert.Equal(before.Units, after.Units);
        Assert.Equal(before.Decks, after.Decks);
        Assert.Equal(before.FavoriteUnitId, after.FavoriteUnitId);
        Assert.Equal(before.IsFavoriteUnitPromotion, after.IsFavoriteUnitPromotion);
        Assert.Equal(before.HomeBackgroundId, after.HomeBackgroundId);
        Assert.Equal(before.HomeBgmId, after.HomeBgmId);
        Assert.Equal(
            before.HomeBackgroundEntitlementItemIds,
            after.HomeBackgroundEntitlementItemIds);
        Assert.Equal(before.HomeBgmEntitlementItemIds, after.HomeBgmEntitlementItemIds);
        Assert.Equal(
            before.AllowLegacyHomeBgmSelectionReadThrough,
            after.AllowLegacyHomeBgmSelectionReadThrough);
        Assert.Equal(assetsBefore.SkillPoints, assetsAfter.SkillPoints);
        Assert.Equal(assetsBefore.OrdinaryCoin, assetsAfter.OrdinaryCoin);
        Assert.Equal(assetsBefore.FreeCoin, assetsAfter.FreeCoin);
        Assert.Equal(assetsBefore.Items, assetsAfter.Items);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NameLengthUsesClientTextElementsAndPreservesCombiningCharacters(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, prefix);
        var twelveTextElements = string.Concat(Enumerable.Repeat("e\u0301", 12));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/name",
            account.CryptoKey,
            BuildNameBody(account, twelveTextElements),
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            twelveTextElements,
            RequiredString(
                protocol.DecryptResponseBody(response, account.CryptoKey),
                "update_name"));

        var twelveEmoji = string.Concat(Enumerable.Repeat("\U0001F600", 12));
        var emojiResponse = await protocol.PostEncryptedAsync(
            $"{prefix}/user/name",
            account.CryptoKey,
            BuildNameBody(account, twelveEmoji),
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.OK, emojiResponse.StatusCode);
        Assert.Equal(
            twelveEmoji,
            RequiredString(
                protocol.DecryptResponseBody(emojiResponse, account.CryptoKey),
                "update_name"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NameRouteRejectsStaleTokenAndOptionalStaleSession(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, prefix);
        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            account.CryptoKey,
            new JsonObject { ["uuid"] = account.DeviceUuid },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, account.CryptoKey);
        var currentToken = RequiredString(login.Envelope["header"]!.AsObject(), "access_token");
        var currentSession = RequiredString(loginBody["user_login"]!.AsObject(), "session_id");

        var staleToken = await protocol.PostEncryptedAsync(
            $"{prefix}/user/name",
            account.CryptoKey,
            BuildNameBody(account, "stale-token"),
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, staleToken.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(staleToken.Envelope["error"]!.AsObject(), "code"));

        var staleSession = await protocol.PostEncryptedAsync(
            $"{prefix}/user/name",
            account.CryptoKey,
            BuildNameBody(account, "stale"),
            account.UserId,
            currentToken,
            sessionId: "stale-session-id");
        Assert.Equal(HttpStatusCode.BadRequest, staleSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(staleSession.Envelope["error"]!.AsObject(), "code"));

        var current = await protocol.PostEncryptedAsync(
            $"{prefix}/user/name",
            account.CryptoKey,
            BuildNameBody(account, "current"),
            account.UserId,
            currentToken,
            currentSession);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        Assert.Equal(
            "current",
            RequiredString(protocol.DecryptResponseBody(current, account.CryptoKey), "update_name"));
    }

    private static JsonObject BuildNameBody(AccountCredentials account, string updateName) =>
        new()
        {
            ["user_id"] = long.Parse(account.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = account.DeviceUuid,
            ["update_name"] = updateName,
            ["is_save"] = 1
        };

    private static JsonObject WithField(JsonObject body, string name, object? value)
    {
        body[name] = value as JsonNode ?? JsonValue.Create(value);
        return body;
    }

    private static JsonObject WithoutField(JsonObject body, string name)
    {
        body.Remove(name);
        return body;
    }

    private static async Task<AccountCredentials> EstablishAccountAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"name-route-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        return new AccountCredentials(
            RequiredString(authBody, "user_id"),
            RequiredString(authBody, "crypto_key"),
            RequiredString(auth.Envelope["header"]!.AsObject(), "access_token"),
            uuid);
    }

    private static string RequiredString(JsonObject objectNode, string propertyName) =>
        objectNode[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record AccountCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string DeviceUuid);
}
