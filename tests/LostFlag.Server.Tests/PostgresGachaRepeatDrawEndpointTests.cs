using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalGachaEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api", false, false)]
    [InlineData("/api", false, true)]
    [InlineData("/api0000", false, false)]
    [InlineData("/api0000", false, true)]
    [InlineData("/api", true, false)]
    [InlineData("/api", true, true)]
    [InlineData("/api0000", true, false)]
    [InlineData("/api0000", true, true)]
    public async Task ConsecutiveTenDrawOperationsRefreshFirstAcquisitionAndPvQueue(
        string prefix,
        bool bodyRequestId, bool customPresentation)
    {
        await using var scope = await PostgresGachaEndpointScope.CreateAsync();
        var rolls = new List<int>();
        using var baseFactory = scope.CreateFactory(randomValues: rolls);
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("Gacha:EnableCustomPresentation", customPresentation.ToString()).ConfigureServices(services =>
            {
                // Both draws occur inside the legacy replay window. Distinct
                // operation IDs must still settle distinct player actions.
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new TenDrawTimeProvider(DateTimeOffset.UtcNow));
                // Test-only pickup mapping verifies first-acquisition PVs without
                // changing the published normal pool, which has no pickups.
                services.RemoveAll<GachaPresentationSelector>();
                services.AddSingleton(new GachaPresentationSelector(GachaPresentationCatalog.Parse(
                    $$"""
                    {
                      "version": 1,
                      "revision": "repeat-ten-draw-test",
                      "fallback_selection": "random_without_replacement",
                      "pools": [{
                        "pool_id": {{NormalGachaAlphaPolicy.PoolId}},
                        "pool_revision": "{{NormalGachaAlphaPolicy.PoolRevision}}",
                        "pickup_character_variation_ids": [5801],
                        "character_pvs": {"5801": "character_5801_pv"},
                        "generic_movie_keys": ["gacha_movie_001", "gacha_movie_002"]
                      }]
                    }
                    """)));
            }));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var tutorial = await protocol.PostEncryptedAsync(prefix + "/gacha/play", session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, tutorial.StatusCode);

        var catalog = factory.Services.GetRequiredService<NormalGachaPrizeCatalog>();
        var revision = factory.Services.GetRequiredService<NormalGachaPoolRevisionCatalog>()
            .Require(NormalGachaAlphaPolicy.PoolRevision);
        var character = revision.Prizes.Single(p => p.AnyType == 2102 && p.AnyId == 5801);
        var mirror = revision.Prizes.First(p => p.AnyType == 2501);
        for (var round = 0; round < 2; round++)
        {
            for (var index = 0; index < 10; index++)
            {
                var target = index % 2 == 0 ? mirror : character;
                var weights = index == 9
                    ? catalog.GetGuaranteedTierWeights() : catalog.GetNormalTierWeights();
                rolls.Add(weights.TakeWhile(w => w.Tier != target.Tier).Sum(w => w.LotWeight));
                rolls.Add(revision.Prizes.Where(p => p.Tier == target.Tier)
                    .TakeWhile(p => p.GachaPrizeId != target.GachaPrizeId).Sum(p => p.LotWeight));
            }
        }

        async Task<JsonObject> Draw(string operationId)
        {
            var body = new JsonObject
            {
                ["gacha_button_id"] = NormalGachaAlphaPolicy.TenDrawButtonId
            };
            if (bodyRequestId)
                body["request_id"] = operationId;
            var response = await protocol.PostEncryptedAsync(prefix + "/gacha/play", session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: bodyRequestId ? null : operationId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, session.CryptoKey);
        }

        var first = await Draw("first-ten");
        Assert.Equal("3000", FreeCoin(first));
        AssertNormalButtonAvailability(first, "1", "1");
        var firstPrizes = first["prizes"]!.AsArray();
        Assert.Equal(14, firstPrizes.Count);
        Assert.Equal(10, GachaDuplicatePrizeProjectionTests.VisiblePrizes(firstPrizes).Length);
        Assert.Equal(4, GachaDuplicatePrizeProjectionTests.Exchanges(firstPrizes).Length);
        Assert.Equal(2, firstPrizes.Count(p => p!["is_first_time"]!.GetValue<string>() == "1"));
        Assert.Equal(customPresentation, first.ContainsKey("lf_gacha_presentation"));
        if (customPresentation)
            Assert.Single(first["lf_gacha_presentation"]!["clips"]!.AsArray());

        var second = await Draw("next-ten");
        Assert.Equal("0", FreeCoin(second));
        AssertNormalButtonAvailability(second, "0", "0");
        var secondPrizes = second["prizes"]!.AsArray();
        Assert.Equal(15, secondPrizes.Count);
        var visibleSecond = GachaDuplicatePrizeProjectionTests.VisiblePrizes(secondPrizes);
        Assert.Equal(10, visibleSecond.Length);
        Assert.Equal(5, visibleSecond.Count(p => p["any_type"]!.GetValue<string>() == "2102"));
        foreach (var item in GachaDuplicatePrizeProjectionTests.Exchanges(secondPrizes))
        {
            var originalCharacter = Assert.Single(visibleSecond, p =>
                p["uq"]!.GetValue<string>() == item["original_uq"]!.GetValue<string>());
            GachaDuplicatePrizeProjectionTests.AssertCommonExchange(originalCharacter, item, 40);
            Assert.Equal("5801", originalCharacter["any_id"]!.GetValue<string>());
        }
        Assert.All(secondPrizes, p => Assert.Equal("0", p!["is_first_time"]!.GetValue<string>()));
        Assert.Equal(5, secondPrizes.Count(p => p!["any_type"]!.GetValue<string>() == "2201"));
        Assert.Equal(5, secondPrizes.Count(p => p!["any_type"]!.GetValue<string>() == "2501"));
        Assert.Equal(customPresentation, second.ContainsKey("lf_gacha_presentation"));
        if (customPresentation)
        {
            Assert.Empty(second["lf_gacha_presentation"]!["clips"]!.AsArray());
            Assert.NotEqual(first["lf_gacha_presentation"]!["presentation_id"]!.GetValue<string>(),
                second["lf_gacha_presentation"]!["presentation_id"]!.GetValue<string>());
        }

        // The random sequence is exhausted. Transport retries must retain each
        // action's exact response and must not debit a third time.
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var assetReader = factory.Services.GetRequiredService<IPlayerAssetReader>();
        var equipmentReader = factory.Services.GetRequiredService<IPlayerEquipmentReader>();
        var assetsBeforeRetry = await assetReader.GetAssetsAsync(userId, CancellationToken.None);
        var equipmentsBeforeRetry = await equipmentReader.GetEquipmentsAsync(userId, CancellationToken.None);
        Assert.Equal(first.ToJsonString(), (await Draw("first-ten")).ToJsonString());
        Assert.Equal(second.ToJsonString(), (await Draw("next-ten")).ToJsonString());
        var assetsAfterRetry = await assetReader.GetAssetsAsync(userId, CancellationToken.None);
        var equipmentsAfterRetry = await equipmentReader.GetEquipmentsAsync(userId, CancellationToken.None);
        Assert.Equal(JsonSerializer.Serialize(assetsBeforeRetry), JsonSerializer.Serialize(assetsAfterRetry));
        Assert.Equal(equipmentsBeforeRetry, equipmentsAfterRetry);
        Assert.Equal(0, assetsAfterRetry.FreeCoin);
        Assert.Equal(360, assetsAfterRetry.Items.Single(item =>
            item.ItemId == UnitRankUpCatalog.CommonMaterialItemId).Amount);
    }

    private static void AssertNormalButtonAvailability(JsonObject body, string expectedSingle, string expectedTen)
    {
        var pool = Assert.Single(body["gachas"]!.AsArray(), gacha =>
            RequiredString(gacha!.AsObject(), "gacha_id") == NormalGachaAlphaPolicy.PoolId.ToString(CultureInfo.InvariantCulture))!;
        var buttons = pool["buttons"]!.AsArray();
        Assert.Equal(expectedSingle, RequiredString(Assert.Single(buttons, button =>
            RequiredString(button!.AsObject(), "id") == NormalGachaAlphaPolicy.SingleDrawButtonId.ToString(CultureInfo.InvariantCulture))!.AsObject(), "is_playable"));
        Assert.Equal(expectedTen, RequiredString(Assert.Single(buttons, button =>
            RequiredString(button!.AsObject(), "id") == NormalGachaAlphaPolicy.TenDrawButtonId.ToString(CultureInfo.InvariantCulture))!.AsObject(), "is_playable"));
    }

    private sealed class TenDrawTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
