using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class StaminaRecoveryEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedRecoveryProjectsUpdatedStaminaAndReplaysForBothPrefixes(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

        await GrantItemAsync(factory, userId, 1000002, 1);
        await ConsumeOneStageStaminaAsync(factory, session, userId);

        var operationId = $"stamina-endpoint-{Guid.NewGuid():N}";
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/stamina_recover_item",
            session.CryptoKey,
            new JsonObject
            {
                ["itemId"] = 1000002,
                ["itemNum"] = 1
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ciphertext = response.Envelope["body"]!.GetValue<string>();
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.False(body["updated_user_data"]!.AsObject().ContainsKey("user_units"));
        Assert.Equal("34", RequiredString(body, "before_stamina"));
        Assert.Equal("44", RequiredString(body, "stamina"));
        Assert.Equal(
            "44",
            RequiredString(body["updated_user_data"]!["user_status"]!.AsObject(), "stamina"));
        var exhausted = Assert.Single(body["updated_user_data"]!["user_items"]!.AsArray(),
            item => RequiredString(item!.AsObject(), "item_id") == "1000002")!;
        Assert.Equal("0", exhausted["item_num"]!.GetValue<string>());

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/user/stamina_recover_item",
            session.CryptoKey,
            new JsonObject
            {
                ["itemNum"] = 1,
                ["itemId"] = 1000002
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(ciphertext, replay.Envelope["body"]!.GetValue<string>());

        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.DoesNotContain(assets.Items, item => item.ItemId == 1000002);
        var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
        Assert.Single(
            await settlement.ListAssetLedgerAsync(userId, CancellationToken.None),
            entry => entry.SourceKind == StaminaRecoveryPolicy.Operation &&
                     entry.AssetId == 1000002 &&
                     entry.Delta == -1);
    }

    [Fact]
    public async Task RecoveryRejectsUnsupportedAndInsufficientItemsWithoutChangingStamina()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await ConsumeOneStageStaminaAsync(factory, session, userId);

        var unsupported = await protocol.PostEncryptedAsync(
            "/api/user/stamina_recover_item",
            session.CryptoKey,
            new JsonObject
            {
                ["itemId"] = 9999999,
                ["itemNum"] = 1
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"stamina-unsupported-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal(
            StaminaRecoveryPolicy.UnsupportedErrorCode,
            RequiredString(unsupported.Envelope["error"]!.AsObject(), "code"));

        var insufficient = await protocol.PostEncryptedAsync(
            "/api/user/stamina_recover_item",
            session.CryptoKey,
            new JsonObject
            {
                ["itemId"] = 1000002,
                ["itemNum"] = 1
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"stamina-insufficient-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, insufficient.StatusCode);
        Assert.Equal(
            StaminaRecoveryPolicy.ItemNotOwnedErrorCode,
            RequiredString(insufficient.Envelope["error"]!.AsObject(), "code"));

        var stamina = await factory.Services
            .GetRequiredService<IPlayerStaminaReader>()
            .GetStaminaAsync(userId, CancellationToken.None);
        Assert.Equal(34, stamina.CurrentStamina);
        Assert.Equal(0, stamina.ReservedStamina);
    }

    [Fact]
    public async Task RecoveryRejectsForgedSessionAndMalformedBodiesBeforeMutation()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await GrantItemAsync(factory, userId, 1000002, 1);
        await ConsumeOneStageStaminaAsync(factory, session, userId);

        var forged = await protocol.PostEncryptedAsync(
            "/api0000/user/stamina_recover_item",
            session.CryptoKey,
            new JsonObject
            {
                ["itemId"] = 1000002,
                ["itemNum"] = 1
            },
            session.UserId,
            session.AccessToken,
            $"forged-{Guid.NewGuid():N}",
            operationId: $"stamina-forged-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(forged.Envelope["error"]!.AsObject(), "code"));

        // An unknown key is not malformed — the route reads the properties it
        // knows and ignores the rest. Omitting one it needs is.
        var malformed = await protocol.PostEncryptedAsync(
            "/api0000/user/stamina_recover_item",
            session.CryptoKey,
            new JsonObject
            {
                ["itemId"] = 1000002
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"stamina-malformed-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(
            "invalid_stamina_recovery_item_body",
            RequiredString(malformed.Envelope["error"]!.AsObject(), "code"));

        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(1, Assert.Single(assets.Items, item => item.ItemId == 1000002).Amount);
        var stamina = await factory.Services
            .GetRequiredService<IPlayerStaminaReader>()
            .GetStaminaAsync(userId, CancellationToken.None);
        Assert.Equal(34, stamina.CurrentStamina);
    }

    private static async Task GrantItemAsync(
        LostFlagFactory factory,
        long userId,
        int itemId,
        long amount)
    {
        var operationKey = $"stamina-endpoint-seed-{Guid.NewGuid():N}";
        var result = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    operationKey,
                    operationKey,
                    "stamina_endpoint_test",
                    itemId,
                    [new PlayerAssetMutation(
                        StaminaRecoveryPolicy.ItemAssortmentType,
                        itemId,
                        amount)],
                    "{}",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static async Task ConsumeOneStageStaminaAsync(
        LostFlagFactory factory,
        SessionCredentials session,
        long userId)
    {
        var battle = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var startedAt = DateTimeOffset.UtcNow;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var attemptTime = startedAt.AddSeconds(attempt * 2);
            var start = await battle.StartAsync(
                userId,
                session.SessionId,
                FirstNormalStageSettlementPolicy.StageId,
                [new BattleDeckPositionSnapshot(1, 101)],
                $"stamina-endpoint-start-{Guid.NewGuid():N}",
                attemptTime,
                CancellationToken.None,
                allowSameSessionRepeat: attempt > 0);
            Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
            var ticket = await battle.GetTicketAsync(
                userId,
                session.SessionId,
                attemptTime.AddSeconds(1),
                CancellationToken.None);
            Assert.NotNull(ticket);
            var finish = await battle.FinishAsync(
                userId,
                session.SessionId,
                ticket!.TicketId,
                $"stamina-endpoint-finish-{Guid.NewGuid():N}",
                1,
                attemptTime.AddSeconds(1),
                _ => "{}",
                CancellationToken.None);
            Assert.Equal(PersistentBattleFinishStatus.Completed, finish.Status);
        }
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"stamina-endpoint-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"));
    }

    private static string RequiredString(JsonObject objectNode, string propertyName) =>
        objectNode[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId);
}
