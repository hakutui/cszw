using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class SpecializedGameplayPieceContractTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"mercenary\":null}")]
    [InlineData("{\"mercenary\":{}}")]
    public void RaidRankingOwnedPositionKeepsNativeMercenaryWrapper(string json)
    {
        var position = JsonNode.Parse(json)!.AsObject();
        position["unit_id"] = "6506";
        position["unit_level"] = "50";
        position["equipments"] = new JsonArray();
        var snapshot = new JsonArray(new JsonObject { ["positions"] = new JsonArray(position) });
        var original = snapshot.ToJsonString();

        var projected = SpecializedGameplayFlowService.ProjectRaidRankingDecks(snapshot);
        var own = projected[0]!["positions"]![0]!;
        var wrapper = Assert.IsType<JsonObject>(own["mercenary"]);
        // Native SetDeckWindow b__31_1 / b__31_4 first dereference the wrapper,
        // then fall back to the owned unit only when mercenary_info is null.
        Assert.Null(wrapper["mercenary_info"]);
        Assert.Null(wrapper["original_mercenary_info"]);
        Assert.Equal("6506", own["unit_id"]!.GetValue<string>());
        Assert.Equal("50", own["unit_level"]!.GetValue<string>());
        Assert.Equal(original, snapshot.ToJsonString());
        Assert.True(JsonNode.DeepEquals(projected,
            SpecializedGameplayFlowService.ProjectRaidRankingDecks(projected)));
    }

    [Fact]
    public void RaidRankingProjectionPreservesFrozenMercenaryAndHistory()
    {
        var snapshot = JsonNode.Parse("""
            [{"positions":[{"unit_id":"0","unit_level":"92","equipments":[],
                "mercenary":{"user_id":"549","mercenary_id":"2","auth_id":"783","pos":"6",
                    "mercenary_info":{"unit_id":"12001","level":"92","equipments":[
                        {"equipment_id":"31050","level":"250","extended_count":"5"}]},
                    "original_mercenary_info":{"unit_id":"12001","level":"92"}}}]}]
            """)!.AsArray();
        var original = snapshot.ToJsonString();
        var projected = SpecializedGameplayFlowService.ProjectRaidRankingDecks(snapshot);

        Assert.True(JsonNode.DeepEquals(snapshot[0]!["positions"]![0]!["mercenary"],
            projected[0]!["positions"]![0]!["mercenary"]));
        projected[0]!["positions"]![0]!["mercenary"]!["mercenary_info"]!["level"] = "1";
        Assert.Equal(original, snapshot.ToJsonString());
    }

    [Fact]
    public void PieceIdsAcceptNativeIntegerAndStringIdsWithoutLosingAuthRange()
    {
        Assert.Equal(new long[] { 1, int.MaxValue }, SpecializedGameplayFlowService.PieceAuthIds(
            new JsonObject { ["ids"] = new JsonArray(1, int.MaxValue.ToString()) }, "ids"));
        Assert.Empty(SpecializedGameplayFlowService.PieceAuthIds(
            new JsonObject { ["ids"] = new JsonArray() }, "ids"));
    }

    [Fact]
    public void BulkPiecePreviewFreezesAllOwnedEligiblePricesWithoutChangingSource()
    {
        var pieces = new JsonArray(Enumerable.Range(1,7013).Select(n => (JsonNode)new JsonObject
        {
            ["auth_id"] = n.ToString(), ["rarity"] = ((n-1)%5+1).ToString(),
            ["is_locked"] = n == 7012 ? "1" : "0",
            ["is_in_kaleidoscope"] = n == 7013 ? "1" : "0"
        }).ToArray());
        var original = pieces.ToJsonString();
        var now = DateTimeOffset.Parse("2026-10-21T00:00:00Z");
        var frozen = SpecializedGameplayFlowService.FreezeBulkPieces(pieces,5,new string('a',32),now);
        Assert.Equal("7011", frozen["sale_count"]!.GetValue<string>());
        Assert.Equal((1402L*1440+10).ToString(), frozen["reward"]!.GetValue<string>());
        Assert.Equal(7011, frozen["pieces"]!.AsArray().Count);
        Assert.Equal("1", frozen["skipped_locked_count"]!.GetValue<string>());
        Assert.Equal("1", frozen["skipped_in_use_count"]!.GetValue<string>());
        Assert.Equal(now.AddMinutes(10), DateTimeOffset.Parse(frozen["expires_at"]!.GetValue<string>()));
        pieces[0]!["rarity"] = "5";
        Assert.Equal("1", frozen["pieces"]![0]!["rarity"]!.GetValue<string>());
        pieces[0]!["rarity"] = "1";
        Assert.Equal(original, pieces.ToJsonString());
    }

    [Theory]
    [InlineData("[1,1]")]
    [InlineData("[0]")]
    [InlineData("[-1]")]
    [InlineData("[2147483648]")]
    [InlineData("[true]")]
    [InlineData("[null]")]
    [InlineData("[\"1.5\"]")]
    [InlineData("{}")]
    public void InvalidPieceIdsAreRejected(string json)
    {
        Assert.Throws<ProtocolException>(() => SpecializedGameplayFlowService.PieceAuthIds(
            new JsonObject { ["ids"] = JsonNode.Parse(json) }, "ids"));
    }

    [Fact]
    public void FullInventoryPieceIdsUseOwnedInventoryBoundAndRetainIdValidation()
    {
        var body = new JsonObject
        {
            ["ids"] = new JsonArray(Enumerable.Range(1, 1001)
                .Select(number => (JsonNode)JsonValue.Create(number)!).ToArray())
        };
        Assert.Equal(1001, SpecializedGameplayFlowService.PieceAuthIds(body, "ids", 1001).Length);
        Assert.Throws<ProtocolException>(() => SpecializedGameplayFlowService.PieceAuthIds(body, "ids", 1000));
        body["ids"]![1000] = 1;
        Assert.Throws<ProtocolException>(() => SpecializedGameplayFlowService.PieceAuthIds(body, "ids", 1001));
    }

    [Fact]
    public void ExcessivePieceAndRankingQueriesAreRejected()
    {
        var ids = new JsonArray(Enumerable.Range(1, 1001).Select(number => (JsonNode)JsonValue.Create(number)!).ToArray());
        Assert.Throws<ProtocolException>(() => SpecializedGameplayFlowService.PieceAuthIds(
            new JsonObject { ["ids"] = ids }, "ids"));
        Assert.Throws<ProtocolException>(() => SpecializedGameplayFlowService.PieceRankingRange(
            new JsonObject { ["rank_top"] = 1, ["rank_bottom"] = 1001 }));
        Assert.Throws<ProtocolException>(() => SpecializedGameplayFlowService.PieceRankingRange(
            new JsonObject { ["rank_top"] = 0, ["rank_bottom"] = 1 }));
        Assert.Throws<ProtocolException>(() => SpecializedGameplayFlowService.PieceRankingRange(
            new JsonObject { ["rank_top"] = 1, ["rank_bottom"] = 10, ["is_self_record"] = 2 }));
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 30)]
    [InlineData(3, 100)]
    [InlineData(4, 300)]
    [InlineData(5, 1000)]
    public void TotalWarPieceSaleValuesFollowApprovedCompatibilityValues(int rarity, int value)
    {
        Assert.Equal(value, SpecializedGameplayFlowService.TotalWarPieceSaleValue(rarity));
    }

    [Theory]
    [InlineData(1, 100)]
    [InlineData(2, 300)]
    [InlineData(3, 1000)]
    [InlineData(4, 3000)]
    [InlineData(5, 10000)]
    public void RaidPieceSaleValuesFollowApprovedCompatibilityValues(int rarity, int value)
    {
        Assert.Equal(value, SpecializedGameplayFlowService.RaidPieceSaleValue(rarity));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void InvalidRaritySaleIsRejected(int rarity)
    {
        Assert.Equal("invalid_specialized_piece_rarity",
            Assert.Throws<ProtocolException>(() => SpecializedGameplayFlowService.RaidPieceSaleValue(rarity)).Code);
        Assert.Equal("invalid_specialized_piece_rarity",
            Assert.Throws<ProtocolException>(() => SpecializedGameplayFlowService.TotalWarPieceSaleValue(rarity)).Code);
    }
}
