using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class CompatibilityBoundaryEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    public static IEnumerable<object[]> Boundaries() =>
    [
        ["/warehouse/lock", "warehouse_lock_not_captured", new JsonObject { ["warehouse_id"] = 1, ["warehouse_auth_id"] = 1, ["is_lock"] = true }],
        ["/equipment/lock_growth_type", "equipment_lock_growth_type_not_captured", new JsonObject { ["user_id"] = 1, ["equipment_id"] = 1, ["is_lock"] = true }],
        ["/ornament/create", "ornament_create_not_captured", new JsonObject { ["user_id"] = 1, ["ornament_recipe_id"] = 1 }],
        ["/ornament/recycle", "ornament_recycle_not_captured", new JsonObject { ["user_id"] = 1, ["ornaments"] = new JsonArray() }],
        ["/ornament/remove", "ornament_remove_not_captured", new JsonObject { ["user_id"] = 1, ["equipment_auth_id"] = 1, ["ornaments"] = new JsonArray() }],
        ["/ornament/set", "ornament_set_not_captured", new JsonObject { ["user_id"] = 1, ["equipment_auth_id"] = 1, ["ornaments"] = new JsonArray() }],

        // Billing. Every one of these four is declared on the client as
        // Action<...ResponseData>, so an empty 200 would dereference null; a fabricated
        // success would claim money changed hands. Bodies mirror the WebApiHelper
        // signatures (PurchaseStart takes a purchase item id; the rest take none).
        ["/purchase/start", "purchase_start_not_captured", new JsonObject { ["user_id"] = 1, ["purchase_item_id"] = 1 }],
        ["/purchase/cancel", "purchase_cancel_not_captured", new JsonObject { ["user_id"] = 1 }],
        ["/purchase/check", "purchase_check_not_captured", new JsonObject { ["user_id"] = 1 }],
        ["/purchase/android_finish", "purchase_android_finish_not_captured", new JsonObject { ["user_id"] = 1, ["receipt"] = "", ["signature"] = "" }],

        // Account transfer and deletion. Typed callbacks again, and no transfer-code
        // registry exists locally — an explicit refusal beats claiming an account was
        // bound or deleted when it was not.
        ["/user/set_birthday", "user_set_birthday_not_captured", new JsonObject { ["user_id"] = 1, ["year"] = 2000, ["month"] = 1, ["day"] = 1 }],

        // Service-closure refund lookup; this deployment never publishes a refund notice.
        ["/repayment/user_info", "repayment_user_info_not_captured", new JsonObject { ["user_id"] = 1 }]
    ];

    /// <summary>
    /// The wall must cover every boundary the server declares, and nothing more. A path
    /// added to <c>CompatibilityBoundaryEndpoints</c> without a row here would ship
    /// untested; a row here for a path the server has since implemented would assert a
    /// refusal that no longer happens.
    /// </summary>
    [Fact]
    public void BoundaryTheoryCoversEveryDeclaredCompatibilityBoundary()
    {
        var declared = (Array)typeof(CompatibilityBoundaryEndpoints)
            .GetField("Boundaries", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        var declaredPaths = declared
            .Cast<object>()
            .Select(boundary => (string)boundary.GetType()
                .GetProperty("Path")!
                .GetValue(boundary)!)
            .ToArray();
        var declaredCodes = declared
            .Cast<object>()
            .Select(boundary => (string)boundary.GetType()
                .GetProperty("Code")!
                .GetValue(boundary)!)
            .ToArray();

        var covered = Boundaries().Select(row => (string)row[0]).ToArray();
        Assert.Equal(declaredPaths.OrderBy(path => path, StringComparer.Ordinal), covered.OrderBy(path => path, StringComparer.Ordinal));
        Assert.Equal(
            declaredCodes.OrderBy(code => code, StringComparer.Ordinal),
            Boundaries().Select(row => (string)row[1]).OrderBy(code => code, StringComparer.Ordinal));
        Assert.Equal(declaredPaths.Length, declaredPaths.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [MemberData(nameof(Boundaries))]
    public async Task KnownUnrecoveredMutationReturnsEncryptedBoundaryWithoutChangingPlayer(
        string path,
        string expectedCode,
        JsonObject body)
    {
        foreach (var prefix in new[] { "/api", "/api0000" })
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var session = await EstablishSessionAsync(protocol, prefix);
            var store = factory.Services.GetRequiredService<IPlayerStore>();
            var before = JsonSerializer.SerializeToNode(
                await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

            var response = await protocol.PostEncryptedAsync(
                $"{prefix}{path}",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(expectedCode, response.Envelope["error"]!["code"]!.GetValue<string>());

            var after = JsonSerializer.SerializeToNode(
                await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
            Assert.True(JsonNode.DeepEquals(before, after));
        }
    }

    /// <summary>
    /// The five ruin inventory mutations that used to answer from this wall. They are now mapped to
    /// their real implementations, so the wall must no longer claim them — leaving a path in both
    /// places would map it twice, which ASP.NET Core reports as an ambiguous match at request time.
    /// </summary>
    /// <remarks>
    /// This host has no PostgreSQL, so <c>PostgresRuinInventoryMutationStore</c> is unregistered and
    /// the endpoint answers <c>ruin_unavailable</c> rather than a <c>_not_captured</c> boundary. The
    /// mutation logic itself is covered without a database by
    /// <see cref="RuinInventoryMutationTests"/>; what still matters here is that a failed request
    /// leaves the player untouched.
    /// </remarks>
    public static IEnumerable<object[]> RecoveredRuinMutations() =>
    [
        ["/treasure/open", new JsonObject { ["open_treasure_id"] = 1, ["open_num"] = 1 }],
        ["/unit/unlock_synonym_slot", new JsonObject { ["unit_id"] = 201, ["slot"] = 1 }],
        ["/unit/level_up_synonym_slot", new JsonObject { ["unit_id"] = 201, ["slot"] = 1, ["level"] = 1 }],
        ["/unit/reroll_synonym_slot", new JsonObject { ["unit_id"] = 201, ["slot"] = 1 }],
        ["/unit/set_synonyms", new JsonObject { ["unit_id"] = 201, ["synonym_slots"] = new JsonArray() }]
    ];

    [Theory]
    [MemberData(nameof(RecoveredRuinMutations))]
    public async Task RecoveredRuinMutationLeftTheBoundaryWallAndStillLeavesThePlayerUntouched(
        string path,
        JsonObject body)
    {
        Assert.DoesNotContain(path, Boundaries().Select(boundary => (string)boundary[0]));

        foreach (var prefix in new[] { "/api", "/api0000" })
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var session = await EstablishSessionAsync(protocol, prefix);
            var store = factory.Services.GetRequiredService<IPlayerStore>();
            var before = JsonSerializer.SerializeToNode(
                await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

            var response = await protocol.PostEncryptedAsync(
                $"{prefix}{path}",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("ruin_unavailable", response.Envelope["error"]!["code"]!.GetValue<string>());

            var after = JsonSerializer.SerializeToNode(
                await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
            Assert.True(JsonNode.DeepEquals(before, after));
        }
    }

    [Fact]
    public async Task BoundaryRejectsMissingOrForgedSessionBeforeNotCapturedCode()
    {
        using var looseFactory = new BoundaryLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var body = new JsonObject { ["warehouse_id"] = 1 };

        var missing = await protocol.PostEncryptedAsync(
            "/api/warehouse/lock",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("unauthorized", missing.Envelope["error"]!["code"]!.GetValue<string>());

        var forged = await protocol.PostEncryptedAsync(
            "/api/warehouse/lock",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal("unauthorized", forged.Envelope["error"]!["code"]!.GetValue<string>());
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"boundary-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!["access_token"]!.GetValue<string>();

        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(
            userId,
            cryptoKey,
            login.Envelope["header"]!["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!["session_id"]!.GetValue<string>());
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId);
}

public sealed class BoundaryLooseSessionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "Diagnostic");
        builder.UseSetting("LostFlag:RequireSessionId", "false");

    }
}
