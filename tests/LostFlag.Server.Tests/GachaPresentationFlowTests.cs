using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class GachaPresentationFlowTests
{
    [Fact]
    public void ResponseExtensionPreservesNativeFieldsAndItsFrozenJsonReplaysUnchanged()
    {
        var catalog = GachaPresentationCatalog.Parse(
            """
            {
              "version": 1,
              "revision": "test-revision",
              "fallback_selection": "random_without_replacement",
              "pools": [
                {
                  "pool_id": 30002,
                  "pool_revision": "master-57201/pool-30002",
                  "pickup_character_variation_ids": [901],
                  "character_pvs": { "901": "character_901_pv" },
                  "generic_movie_keys": ["gacha_movie_001", "gacha_movie_002"]
                }
              ]
            }
            """);
        var body = new JsonObject
        {
            ["prizes"] = new JsonArray(),
            ["gachas"] = new JsonArray(),
            ["user_have_prices"] = new JsonArray(),
            ["user_gacha_stamp_card"] = null,
            ["user_status"] = new JsonObject()
        };
        var settlement = new NormalGachaAlphaSettlement(
            1,
            30002,
            "master-57201/pool-30002",
            3000201,
            300,
            DateTimeOffset.UnixEpoch,
            PlayerAssetBalances.Empty,
            PlayerAssetBalances.Empty,
            [
                new NormalGachaAlphaPrizeAcquisition(
                    0, 1, 3, 1, 901, null, null,
                    NormalGachaAlphaAcquisitionKind.Unit, 2102, 901, 1, null)
            ]);

        GachaFlowService.AddNormalGachaPresentation(
            body,
            settlement,
            new GachaPresentationSelector(catalog, new FixedRandomSource()),
            enableCustomPresentation: true);
        var storedResponseJson = body.ToJsonString();
        var replay = JsonNode.Parse(storedResponseJson)!.AsObject();

        Assert.Equal(storedResponseJson, replay.ToJsonString());
        Assert.Equal(6, replay.Count);
        Assert.NotNull(replay["prizes"]);
        Assert.Equal("character_901_pv", replay["lf_gacha_presentation"]!["clips"]![0]!["movie_key"]!.GetValue<string>());
        Assert.True(Guid.TryParse(replay["lf_gacha_presentation"]!["presentation_id"]!.GetValue<string>(), out _));
    }

    [Fact]
    public void MissingOptionalSelectorLeavesTheExistingResponseShapeUntouched()
    {
        var body = new JsonObject { ["native"] = "unchanged" };
        var settlement = new NormalGachaAlphaSettlement(
            1, 30002, "master-57201/pool-30002", 3000201, 300,
            DateTimeOffset.UnixEpoch, PlayerAssetBalances.Empty, PlayerAssetBalances.Empty, []);

        GachaFlowService.AddNormalGachaPresentation(body, settlement, null, enableCustomPresentation: true);

        Assert.Equal("{\"native\":\"unchanged\"}", body.ToJsonString());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(0L, false)]
    [InlineData(-1L, false)]
    [InlineData(123L, true)]
    [InlineData(124L, false)]
    public void LegacyPresentationIsRestrictedToTheSelectedAccountAndPreservesNativePayload(
        long? diagnosticUserId, bool expectLegacy)
    {
        var body = JsonNode.Parse(
            """
            {
              "prizes": [
                { "any_type": "2102", "any_id": "901", "any_num": "1", "sort_no": "1", "is_first_time": "1" },
                { "any_type": "2201", "any_id": "2000001", "any_num": "1", "sort_no": "2", "is_first_time": "0" }
              ],
              "user_have_prices": [{ "any_type": "2101", "any_num": "700" }],
              "user_items": [{ "item_id": "2000001", "num": "1" }],
              "user_units": [{ "unit_id": "901" }],
              "user_status": { "user_id": "123" }
            }
            """)!.AsObject();
        var nativeJson = body.ToJsonString();
        var settlement = new NormalGachaAlphaSettlement(
            123, 30002, "master-57201/pool-30002", 3000201, 300,
            DateTimeOffset.UnixEpoch, PlayerAssetBalances.Empty, PlayerAssetBalances.Empty,
            [new NormalGachaAlphaPrizeAcquisition(
                0, 1, 3, 1, 901, null, null,
                NormalGachaAlphaAcquisitionKind.Unit, 2102, 901, 1, null)]);
        var catalog = GachaPresentationCatalog.Parse(
            """
            {
              "version": 1,
              "revision": "test-revision",
              "fallback_selection": "random_without_replacement",
              "pools": [{
                "pool_id": 30002,
                "pool_revision": "master-57201/pool-30002",
                "pickup_character_variation_ids": [901],
                "character_pvs": { "901": "character_901_pv" },
                "generic_movie_keys": ["gacha_movie_001", "gacha_movie_002"]
              }]
            }
            """);
        var options = new GachaOptions { LegacyPresentationUserId = diagnosticUserId };

        GachaFlowService.AddNormalGachaPresentation(
            body, settlement,
            new GachaPresentationSelector(catalog, new FixedRandomSource()),
            options.LegacyPresentationUserId, enableCustomPresentation: true);

        Assert.Equal(!expectLegacy, body.ContainsKey("lf_gacha_presentation"));
        if (!expectLegacy)
        {
            Assert.Equal("character_901_pv",
                body["lf_gacha_presentation"]!["clips"]![0]!["movie_key"]!.GetValue<string>());
        }

        body.Remove("lf_gacha_presentation");
        Assert.Equal(nativeJson, body.ToJsonString());
    }

    [Fact]
    public void LegacyPresentationDiagnosticIsDisabledByDefault()
    {
        Assert.Null(new GachaOptions().LegacyPresentationUserId);
    }

    [Theory]
    [InlineData(true, 2102, 901, 1)]
    [InlineData(true, 2102, 902, 1)]
    [InlineData(true, 2201, 2000001, 0)]
    [InlineData(true, 2501, 31003, 1)]
    [InlineData(false, 2102, 901, 1)]
    public void NativeDefaultOmitsBridgeForPickupsDuplicatesMirrorsAndEmptyQueues(
        bool hasPickupMapping, int awardType, int awardId, int firstReceipt)
    {
        var body = new JsonObject
        {
            ["prizes"] = new JsonArray(new JsonObject
            {
                ["any_type"] = awardType.ToString(), ["any_id"] = awardId.ToString(),
                ["any_num"] = "1", ["gacha_prize_id"] = "12345",
                ["sort_no"] = "1", ["is_first_time"] = firstReceipt.ToString()
            }),
            ["user_have_prices"] = new JsonArray(),
            ["user_gacha_stamp_card"] = null
        };
        var original = body.ToJsonString();
        var mapping = hasPickupMapping ? "901" : "903";
        var catalog = GachaPresentationCatalog.Parse($$"""
            {"version":1,"revision":"native-default-test",
             "fallback_selection":"random_without_replacement","pools":[{
             "pool_id":30002,"pool_revision":"master-57201/pool-30002",
             "pickup_character_variation_ids":[{{mapping}}],"character_pvs":{},
             "generic_movie_keys":["gacha_movie_001","gacha_movie_002"]}]}
            """);
        var settlement = new NormalGachaAlphaSettlement(
            123, 30002, "master-57201/pool-30002", 3000201, 300,
            DateTimeOffset.UnixEpoch, PlayerAssetBalances.Empty, PlayerAssetBalances.Empty,
            [new NormalGachaAlphaPrizeAcquisition(
                0, 12345, 3, 1, 901, null, null,
                firstReceipt == 0 ? NormalGachaAlphaAcquisitionKind.DuplicateSegment : NormalGachaAlphaAcquisitionKind.Unit,
                awardType, awardId, 1, null)]);

        GachaFlowService.AddNormalGachaPresentation(
            body, settlement, new GachaPresentationSelector(catalog, new ThrowingRandomSource()));

        Assert.False(body.ContainsKey("lf_gacha_presentation"));
        Assert.Equal(original, body.ToJsonString());
        Assert.False(new GachaOptions().EnableCustomPresentation);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(123L)]
    [InlineData(124L)]
    public void NativeDefaultDoesNotDependOnDiagnosticAccount(long? diagnosticUserId)
    {
        var body = new JsonObject { ["native"] = "unchanged" };
        var settlement = new NormalGachaAlphaSettlement(
            123, 30002, "master-57201/pool-30002", 3000201, 300,
            DateTimeOffset.UnixEpoch, PlayerAssetBalances.Empty, PlayerAssetBalances.Empty, []);
        GachaFlowService.AddNormalGachaPresentation(body, settlement, null, diagnosticUserId);
        Assert.Equal("{\"native\":\"unchanged\"}", body.ToJsonString());
    }

    private sealed class ThrowingRandomSource : IGachaPresentationRandomSource
    {
        public int GetInt32(int exclusiveUpperBound) =>
            throw new InvalidOperationException("Native presentation must not select a custom PV.");
    }

    private sealed class FixedRandomSource : IGachaPresentationRandomSource
    {
        public int GetInt32(int exclusiveUpperBound) => 0;
    }
}
