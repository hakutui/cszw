using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// The three stamina routes used to assert an exact body shape, and the live
/// 7.4.0 client did not match it: a real user/stamina_recover from the device was
/// refused with invalid_stamina_recovery_body, which the client renders as the
/// opaque "400-000" dialog. These cases pin the shapes that have to get through.
///
/// The positive assertion is deliberately "the body was not refused for its
/// shape" rather than "the recovery succeeded". A fresh account sits at full
/// stamina and owns no recovery items, so stamina_full / item_not_owned /
/// not_enough_precious_coin all prove the body parsed and reached the business
/// rules — which keeps these cases independent of seeded state.
///
/// Every case also asserts the response is not a 500. StaminaRecoveryPolicy
/// .Validate throws ArgumentException, which the protocol middleware does not
/// recognise, so anything the flow service lets through that Validate then
/// refuses surfaces as an empty-bodied 500 — a blank dialog on the device.
/// </summary>
public sealed class StaminaRecoveryBodyShapeIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    private const int RecoveryItemId = 1000002;

    private const int OtherRecoveryItemId = 1000003;

    private const string ShapeErrorCode = "invalid_stamina_recovery_body";

    [Theory]
    [InlineData("standard")]
    [InlineData("native-740")]
    [InlineData("empty-list-with-coin")]
    [InlineData("null-list-with-coin")]
    [InlineData("missing-list-with-coin")]
    [InlineData("null-coin-with-item")]
    [InlineData("string-numbers")]
    [InlineData("string-coin")]
    [InlineData("extra-entry-key")]
    [InlineData("zero-count-placeholder")]
    [InlineData("reversed-entry-keys")]
    [InlineData("several-entries")]
    [InlineData("extra-top-level-key")]
    [InlineData("placeholder-beside-real-entry")]
    [InlineData("plan-at-cap")]
    [InlineData("coin-at-cap")]
    [InlineData("item-count-at-cap")]
    public async Task NativeMixedBodyShapesAreNotRefusedForTheirShape(string shape)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);

        var response = await protocol.PostEncryptedAsync(
            "/api0000/user/stamina_recover",
            session.CryptoKey,
            BuildMixedBody(shape),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"stamina-shape-{Guid.NewGuid():N}");

        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        var code = ErrorCode(response);
        Assert.NotEqual(ShapeErrorCode, code);
        Assert.NotEqual(StaminaRecoveryPolicy.NothingSelectedErrorCode, code);
    }

    [Theory]
    [InlineData("nothing-selected", StaminaRecoveryPolicy.NothingSelectedErrorCode)]
    [InlineData("all-placeholders", StaminaRecoveryPolicy.NothingSelectedErrorCode)]
    [InlineData("over-plan-cap", ShapeErrorCode)]
    [InlineData("over-item-cap", ShapeErrorCode)]
    [InlineData("over-coin-cap", ShapeErrorCode)]
    [InlineData("negative-coin", ShapeErrorCode)]
    [InlineData("negative-item-count", ShapeErrorCode)]
    [InlineData("zero-item-id", ShapeErrorCode)]
    [InlineData("entry-is-not-an-object", ShapeErrorCode)]
    [InlineData("unparsable-coin", ShapeErrorCode)]
    [InlineData("unparsable-item-id", ShapeErrorCode)]
    [InlineData("conflicting-item-aliases", ShapeErrorCode)]
    [InlineData("conflicting-coin-aliases", ShapeErrorCode)]
    [InlineData("native-items-wrong-type", ShapeErrorCode)]
    [InlineData("native-coin-wrong-type", ShapeErrorCode)]
    [InlineData("missing-item-count", ShapeErrorCode)]
    public async Task InvalidMixedBodiesAreRefusedWithAMessageInsteadOfCrashing(
        string shape,
        string expectedCode)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);

        var response = await protocol.PostEncryptedAsync(
            "/api0000/user/stamina_recover",
            session.CryptoKey,
            BuildMixedBody(shape),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"stamina-shape-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expectedCode, ErrorCode(response));

        // A refusal must carry a message the client can render. The "400-000"
        // dialog is what the player sees when it cannot.
        Assert.False(string.IsNullOrWhiteSpace(
            response.Envelope["error"]?["mes"]?.GetValue<string>()));
    }

    [Fact]
    public async Task UnknownKeysAreIgnoredOnTheSingleItemAndPreciousCoinRoutes()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);

        var singleItem = await protocol.PostEncryptedAsync(
            "/api0000/user/stamina_recover_item",
            session.CryptoKey,
            new JsonObject
            {
                ["itemId"] = RecoveryItemId,
                ["itemNum"] = 1,
                ["is_skip"] = false
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"stamina-shape-{Guid.NewGuid():N}");
        Assert.NotEqual(HttpStatusCode.InternalServerError, singleItem.StatusCode);
        Assert.NotEqual("invalid_stamina_recovery_item_body", ErrorCode(singleItem));

        var preciousCoin = await protocol.PostEncryptedAsync(
            "/api0000/user/stamina_recover_precious_coin",
            session.CryptoKey,
            new JsonObject
            {
                ["is_skip"] = false
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"stamina-shape-{Guid.NewGuid():N}");
        Assert.NotEqual(HttpStatusCode.InternalServerError, preciousCoin.StatusCode);
        Assert.NotEqual(
            "invalid_stamina_recovery_precious_coin_body",
            ErrorCode(preciousCoin));
    }

    /// <summary>
    /// The picker emits one row per owned recovery item and zeroes the ones the
    /// player did not spend. A zero row must not spend anything, and must not
    /// take the row beside it down with it.
    /// </summary>
    [Fact]
    public async Task PlaceholderRowsAreSkippedWithoutSpendingTheItemBesideThem()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

        await GrantItemAsync(userId, RecoveryItemId, 1);
        await GrantItemAsync(userId, OtherRecoveryItemId, 1);
        await ConsumeOneStageStaminaAsync(session, userId);

        var response = await protocol.PostEncryptedAsync(
            "/api0000/user/stamina_recover",
            session.CryptoKey,
            new JsonObject
            {
                ["itemInfo"] = new JsonArray
                {
                    Entry(OtherRecoveryItemId, 0),
                    Entry(RecoveryItemId, 1)
                },
                ["recoverCountByPreciousCoin"] = 0
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"stamina-placeholder-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal("34", RequiredString(body, "before_stamina"));
        Assert.Equal("44", RequiredString(body, "stamina"));

        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.DoesNotContain(assets.Items, item => item.ItemId == RecoveryItemId);
        Assert.Equal(
            1,
            Assert.Single(assets.Items, item => item.ItemId == OtherRecoveryItemId).Amount);

        // One ledger row, for the row that was actually spent.
        var ledger = await factory.Services
            .GetRequiredService<IBattleSettlementStore>()
            .ListAssetLedgerAsync(userId, CancellationToken.None);
        Assert.Single(
            ledger,
            entry => entry.SourceKind == StaminaRecoveryPolicy.Operation &&
                     entry.AssetId == RecoveryItemId &&
                     entry.Delta == -1);
        Assert.DoesNotContain(
            ledger,
            entry => entry.SourceKind == StaminaRecoveryPolicy.Operation &&
                     entry.AssetId == OtherRecoveryItemId);
    }

    private static JsonObject BuildMixedBody(string shape) => shape switch
    {
        "standard" => Mixed(new JsonArray { Entry(RecoveryItemId, 1) }, 0),
        "native-740" => new JsonObject
        {
            ["user_id"] = 280,
            ["uuid"] = "native-device-uuid",
            ["items"] = new JsonArray { Entry(RecoveryItemId, 1) },
            ["recover_count_by_precious_coin"] = 0
        },
        "empty-list-with-coin" => Mixed(new JsonArray(), 1),
        "null-list-with-coin" => new JsonObject
        {
            ["itemInfo"] = null,
            ["recoverCountByPreciousCoin"] = 1
        },
        "missing-list-with-coin" => new JsonObject
        {
            ["recoverCountByPreciousCoin"] = 1
        },
        "null-coin-with-item" => new JsonObject
        {
            ["itemInfo"] = new JsonArray { Entry(RecoveryItemId, 1) },
            ["recoverCountByPreciousCoin"] = null
        },
        "string-numbers" => new JsonObject
        {
            ["itemInfo"] = new JsonArray
            {
                new JsonObject
                {
                    ["item_id"] = RecoveryItemId.ToString(CultureInfo.InvariantCulture),
                    ["item_num"] = "1"
                }
            },
            ["recoverCountByPreciousCoin"] = "0"
        },
        "string-coin" => new JsonObject
        {
            ["itemInfo"] = new JsonArray { Entry(RecoveryItemId, 1) },
            ["recoverCountByPreciousCoin"] = "0"
        },
        "extra-entry-key" => Mixed(
            new JsonArray
            {
                new JsonObject
                {
                    ["item_id"] = RecoveryItemId,
                    ["item_num"] = 1,
                    ["item_type"] = StaminaRecoveryPolicy.ItemAssortmentType
                }
            },
            0),
        "zero-count-placeholder" => Mixed(new JsonArray { Entry(RecoveryItemId, 0) }, 1),
        "reversed-entry-keys" => Mixed(
            new JsonArray
            {
                new JsonObject
                {
                    ["item_num"] = 1,
                    ["item_id"] = RecoveryItemId
                }
            },
            0),
        "several-entries" => Mixed(
            new JsonArray { Entry(RecoveryItemId, 1), Entry(OtherRecoveryItemId, 1) },
            0),
        "extra-top-level-key" => new JsonObject
        {
            ["itemInfo"] = new JsonArray { Entry(RecoveryItemId, 1) },
            ["recoverCountByPreciousCoin"] = 0,
            ["is_skip"] = false
        },
        "placeholder-beside-real-entry" => Mixed(
            new JsonArray { Entry(OtherRecoveryItemId, 0), Entry(RecoveryItemId, 1) },
            0),
        "plan-at-cap" => Mixed(
            EntriesOf(StaminaRecoveryPolicy.MaxPlanItemCount, 1),
            0),
        "coin-at-cap" => Mixed(
            new JsonArray(),
            StaminaRecoveryPolicy.MaxPreciousCoinCount),
        "item-count-at-cap" => Mixed(
            new JsonArray { Entry(RecoveryItemId, StaminaRecoveryPolicy.MaxItemCount) },
            0),

        "nothing-selected" => Mixed(new JsonArray(), 0),
        "all-placeholders" => Mixed(
            new JsonArray { Entry(RecoveryItemId, 0), Entry(OtherRecoveryItemId, 0) },
            0),
        "over-plan-cap" => Mixed(
            EntriesOf(StaminaRecoveryPolicy.MaxPlanItemCount + 1, 1),
            0),
        "over-item-cap" => Mixed(
            new JsonArray { Entry(RecoveryItemId, StaminaRecoveryPolicy.MaxItemCount + 1) },
            0),
        "over-coin-cap" => Mixed(
            new JsonArray(),
            StaminaRecoveryPolicy.MaxPreciousCoinCount + 1),
        "negative-coin" => Mixed(new JsonArray { Entry(RecoveryItemId, 1) }, -1),
        "negative-item-count" => Mixed(new JsonArray { Entry(RecoveryItemId, -1) }, 0),
        "zero-item-id" => Mixed(new JsonArray { Entry(0, 1) }, 0),
        "entry-is-not-an-object" => Mixed(new JsonArray { RecoveryItemId }, 0),
        "unparsable-coin" => new JsonObject
        {
            ["itemInfo"] = new JsonArray { Entry(RecoveryItemId, 1) },
            ["recoverCountByPreciousCoin"] = "not-a-number"
        },
        "unparsable-item-id" => Mixed(
            new JsonArray
            {
                new JsonObject
                {
                    ["item_id"] = "not-a-number",
                    ["item_num"] = 1
                }
            },
            0),
        "conflicting-item-aliases" => new JsonObject
        {
            ["items"] = new JsonArray { Entry(RecoveryItemId, 1) },
            ["itemInfo"] = new JsonArray { Entry(OtherRecoveryItemId, 1) },
            ["recover_count_by_precious_coin"] = 0
        },
        "conflicting-coin-aliases" => new JsonObject
        {
            ["items"] = new JsonArray { Entry(RecoveryItemId, 1) },
            ["recover_count_by_precious_coin"] = 0,
            ["recoverCountByPreciousCoin"] = 1
        },
        "native-items-wrong-type" => new JsonObject
        {
            ["items"] = new JsonObject { ["item_id"] = RecoveryItemId },
            ["recover_count_by_precious_coin"] = 0
        },
        "native-coin-wrong-type" => new JsonObject
        {
            ["items"] = new JsonArray { Entry(RecoveryItemId, 1) },
            ["recover_count_by_precious_coin"] = new JsonObject()
        },
        "missing-item-count" => new JsonObject
        {
            ["items"] = new JsonArray
            {
                new JsonObject { ["item_id"] = RecoveryItemId }
            },
            ["recover_count_by_precious_coin"] = 0
        },
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "Unknown shape.")
    };

    private static JsonObject Mixed(JsonArray itemInfo, int preciousCoinCount) => new()
    {
        ["itemInfo"] = itemInfo,
        ["recoverCountByPreciousCoin"] = preciousCoinCount
    };

    private static JsonObject Entry(int itemId, int itemCount) => new()
    {
        ["item_id"] = itemId,
        ["item_num"] = itemCount
    };

    private static JsonArray EntriesOf(int count, int itemCount)
    {
        var entries = new JsonArray();
        for (var index = 0; index < count; index++)
        {
            entries.Add(Entry(RecoveryItemId, itemCount));
        }

        return entries;
    }

    private static string? ErrorCode(ProtocolHttpResponse response) =>
        response.Envelope["error"]?["code"]?.GetValue<string>();

    private async Task GrantItemAsync(long userId, int itemId, long amount)
    {
        var operationKey = $"stamina-shape-seed-{Guid.NewGuid():N}";
        var result = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    operationKey,
                    operationKey,
                    "stamina_shape_test",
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

    private async Task ConsumeOneStageStaminaAsync(SessionCredentials session, long userId)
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
                $"stamina-shape-start-{Guid.NewGuid():N}",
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
                $"stamina-shape-finish-{Guid.NewGuid():N}",
                1,
                attemptTime.AddSeconds(1),
                _ => "{}",
                CancellationToken.None);
            Assert.Equal(PersistentBattleFinishStatus.Completed, finish.Status);
        }
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol)
    {
        var uuid = $"stamina-shape-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            "/api0000/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        var login = await protocol.PostEncryptedAsync(
            "/api0000/user/login",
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
