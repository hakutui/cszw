using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalGachaEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api", 30009, 30012)]
    [InlineData("/api0000", 30009, 30012)]
    [InlineData("/api", 30014, 30539)]
    [InlineData("/api0000", 30014, 30539)]
    public async Task UniversalRecruitmentTicketPaysAcrossPoolsAndPersistsSuccessAndShortageReplays(string prefix, int singlePool, int tenPool)
    {
        // These are native Master ticket button IDs. Their original pool-specific
        // prices are mapped to 2201/5000001 by the project's universal-ticket policy.
        var singleButton = singlePool * 100 + 3;
        var tenButton = tenPool * 100 + 4;
        await using var scope = await PostgresGachaEndpointScope.CreateAsync();
        var schedules = new PityMonitor<LaunchGachaOptions>(new());
        using var baseFactory = scope.CreateFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<LaunchGachaPublicationService>();
            services.AddSingleton(sp => new LaunchGachaPublicationService(
                sp.GetRequiredService<LaunchGachaCatalog>(), schedules, _ => true));
        }));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        AssertSuccess(await Send("play", new() { ["gacha_button_id"] = 4000101, ["request_id"] = "universal-tutorial" }));

        var now = DateTimeOffset.UtcNow;
        var release = (await factory.Services.GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync("universal-ticket-endpoint", Guid.Empty.ToString("D"), now.AddMinutes(-10),
                CancellationToken.None, gachaRevision: NormalGachaAlphaPolicy.PoolRevision)).Snapshot;
        var catalog = factory.Services.GetRequiredService<LaunchGachaCatalog>();
        schedules.Value = new LaunchGachaOptions
        {
            Pools = new[] { singlePool, tenPool }.Select(poolId => new LaunchGachaSchedule
            {
                PoolId = poolId, PoolRevision = catalog.Find(poolId)!.PoolRevision,
                Enabled = true, StartsAtUtc = now.AddMinutes(-1), EndsAtUtc = now.AddHours(1),
                IndependentOfActivity = true, ActivityRevisionId = Guid.Empty,
                ContentReleaseId = release.ReleaseId, MasterRevision = release.MasterRevision,
                ResourceRevision = release.ResourceRevision
            }).ToList()
        };

        // Seed the same item identity granted by the shop, with no jewels that
        // could hide a fallback to the existing jewel-only settlement path.
        await SeedBalances(11);
        var before = await Counts();
        var top = AssertSuccess(await Send("top", new()));
        AssertPricesAndButtons(top, 11, singlePlayable: true, tenPlayable: true);

        var single = AssertSuccess(await Draw(singleButton, "universal-single"));
        Assert.Single(GachaDuplicatePrizeProjectionTests.VisiblePrizes(single["prizes"]!.AsArray()));
        AssertPricesAndButtons(single, 10, singlePlayable: true, tenPlayable: true, retainedButton: singleButton);
        await AssertBalances(10);
        var afterSingle = await Counts();
        Assert.Equal(before[0] + 1, afterSingle[0]);
        Assert.Equal(before[1] + 1, afterSingle[1]);
        await AssertTicketDebits([-1]);
        Assert.True(JsonNode.DeepEquals(single, AssertSuccess(await Draw(singleButton, "universal-single"))));
        Assert.Equal(afterSingle, await Counts());
        await AssertBalances(10);

        var ten = AssertSuccess(await Draw(tenButton, "universal-ten"));
        Assert.Equal(10, GachaDuplicatePrizeProjectionTests.VisiblePrizes(ten["prizes"]!.AsArray()).Length);
        AssertPricesAndButtons(ten, 0, singlePlayable: false, tenPlayable: false, retainedButton: tenButton);
        await AssertBalances(0);
        var afterTen = await Counts();
        Assert.Equal(before[0] + 2, afterTen[0]);
        Assert.Equal(before[1] + 11, afterTen[1]);
        await AssertTicketDebits([-10, -1]);

        // Frozen prizes and costs survive another pool's draw. Production still
        // refreshes the complete owned-unit cache on every successful replay.
        var singleReplay = AssertSuccess(await Draw(singleButton, "universal-single"));
        AssertFrozenGachaFields(single, singleReplay);
        Assert.True(JsonNode.DeepEquals(ten["user_units"], singleReplay["user_units"]));
        Assert.True(JsonNode.DeepEquals(ten, AssertSuccess(await Draw(tenButton, "universal-ten"))));
        Assert.Equal(afterTen, await Counts());
        await AssertBalances(0);

        var shortage = await Draw(singleButton, "universal-shortage");
        AssertTicketShortage(shortage);
        AssertTicketShortage(await Draw(singleButton, "universal-shortage"));
        Assert.Equal(afterTen, await Counts());
        await AssertBalances(0);
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT COUNT(*) FROM player_operations " +
                "WHERE user_id=@u AND operation_id='universal-shortage' AND state='failed';", connection);
            command.Parameters.AddWithValue("u", user);
            Assert.Equal(1L, await command.ExecuteScalarAsync());
        }

        // Funding cannot turn the already failed operation into an award. A new
        // operation may consume the replenished ticket exactly once.
        await SeedBalances(1);
        top = AssertSuccess(await Send("top", new()));
        AssertPricesAndButtons(top, 1, singlePlayable: true, tenPlayable: false);
        AssertTicketShortage(await Draw(tenButton, "universal-ten-shortage"));
        AssertTicketShortage(await Draw(tenButton, "universal-ten-shortage"));
        Assert.Equal(afterTen, await Counts());
        await AssertBalances(1);
        AssertTicketShortage(await Draw(singleButton, "universal-shortage"));
        Assert.Equal(afterTen, await Counts());
        await AssertBalances(1);
        var funded = AssertSuccess(await Draw(singleButton, "universal-funded"));
        Assert.Single(GachaDuplicatePrizeProjectionTests.VisiblePrizes(funded["prizes"]!.AsArray()));
        AssertPricesAndButtons(funded, 0, singlePlayable: false, tenPlayable: false, retainedButton: singleButton);
        await AssertBalances(0);
        var afterFunded = await Counts();
        Assert.Equal(before[0] + 3, afterFunded[0]);
        Assert.Equal(before[1] + 12, afterFunded[1]);
        await AssertTicketDebits([-10, -1, -1]);
        Assert.True(JsonNode.DeepEquals(funded, AssertSuccess(await Draw(singleButton, "universal-funded"))));
        Assert.Equal(afterFunded, await Counts());
        await AssertBalances(0);

        Task<ProtocolHttpResponse> Draw(int button, string operation) => Send("play",
            new() { ["gacha_button_id"] = button, ["request_id"] = operation });

        static void AssertFrozenGachaFields(JsonObject original, JsonObject replay)
        {
            var originalFrozen = original.DeepClone().AsObject();
            var replayFrozen = replay.DeepClone().AsObject();
            originalFrozen.Remove("user_units");
            replayFrozen.Remove("user_units");
            Assert.True(JsonNode.DeepEquals(originalFrozen, replayFrozen));
        }

        Task<ProtocolHttpResponse> Send(string route, JsonObject body) => protocol.PostEncryptedAsync(
            prefix + "/gacha/" + route, session.CryptoKey, body,
            session.UserId, session.AccessToken, session.SessionId);

        JsonObject AssertSuccess(ProtocolHttpResponse response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Null(response.Envelope["error"]);
            return protocol.DecryptResponseBody(response, session.CryptoKey);
        }

        void AssertPricesAndButtons(JsonObject body, long tickets, bool singlePlayable, bool tenPlayable, int? retainedButton = null)
        {
            var price = Assert.Single(body["user_have_prices"]!.AsArray(), p =>
                p!["any_type"]!.ToString() == "2201" && p["any_id"]!.ToString() == "5000001")!;
            Assert.Equal(tickets.ToString(CultureInfo.InvariantCulture), price["any_num"]!.ToString());
            foreach (var (poolId, buttonId, playable) in new[]
                { (singlePool, singleButton, singlePlayable), (tenPool, tenButton, tenPlayable) })
            {
                var pool = Assert.Single(body["gachas"]!.AsArray(), g =>
                    g!["gacha_id"]!.ToString() == poolId.ToString(CultureInfo.InvariantCulture))!;
                Assert.Equal(2, pool["buttons"]!.AsArray().Count);
                var count = buttonId == singleButton ? 1 : 10;
                var expectedId = retainedButton == buttonId || tickets >= count
                    ? buttonId : poolId * 100 + (count == 1 ? 1 : 2);
                var button = Assert.Single(pool["buttons"]!.AsArray(), b =>
                    b!["id"]!.ToString() == expectedId.ToString(CultureInfo.InvariantCulture))!;
                Assert.Equal(playable ? "1" : "0", button["is_playable"]!.ToString());
            }
        }

        void AssertTicketShortage(ProtocolHttpResponse response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var error = response.Envelope["error"]!.AsObject();
            Assert.Equal("4100", error["code"]!.ToString());
            Assert.Equal("70", Assert.Single(error["btns"]!.AsArray())!["type"]!.ToString());
            Assert.Empty(protocol.DecryptResponseBody(response, session.CryptoKey));
        }

        async Task SeedBalances(long tickets)
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                INSERT INTO player_asset_balances (user_id, assortment_type, asset_id, amount)
                VALUES (@u, 2201, 5000001, @tickets), (@u, 1002, 0, 0), (@u, 1001, 0, 0)
                ON CONFLICT (user_id, assortment_type, asset_id) DO UPDATE SET amount=EXCLUDED.amount;
                """, connection);
            command.Parameters.AddWithValue("u", user);
            command.Parameters.AddWithValue("tickets", tickets);
            Assert.Equal(3, await command.ExecuteNonQueryAsync());
        }

        async Task AssertBalances(long tickets)
        {
            var assets = await factory.Services.GetRequiredService<IPlayerAssetReader>()
                .GetAssetsAsync(user, CancellationToken.None);
            Assert.Equal(0, assets.FreeCoin);
            Assert.Equal(0, assets.PaidCoin);
            Assert.Equal(tickets, assets.Items.SingleOrDefault(i => i.ItemId == 5000001)?.Amount ?? 0);
        }

        async Task<long[]> Counts()
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT ARRAY[
                    (SELECT COUNT(*) FROM normal_gacha_alpha_orders WHERE user_id=@u),
                    (SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id=@u),
                    (SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@u),
                    (SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@u),
                    (SELECT COUNT(*) FROM player_units WHERE user_id=@u),
                    (SELECT COUNT(*) FROM player_equipments WHERE user_id=@u)
                ]::bigint[];
                """, connection);
            command.Parameters.AddWithValue("u", user);
            return Assert.IsType<long[]>(await command.ExecuteScalarAsync());
        }

        async Task AssertTicketDebits(long[] expected)
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT ARRAY(SELECT delta FROM player_asset_ledger
                    WHERE user_id=@u AND assortment_type=2201 AND asset_id=5000001 AND delta<0
                    ORDER BY delta),
                    (SELECT COUNT(*) FROM player_asset_ledger
                     WHERE user_id=@u AND assortment_type IN (1001,1002) AND delta<0);
                """, connection);
            command.Parameters.AddWithValue("u", user);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(expected, reader.GetFieldValue<long[]>(0));
            Assert.Equal(0, reader.GetInt64(1));
        }
    }
}
