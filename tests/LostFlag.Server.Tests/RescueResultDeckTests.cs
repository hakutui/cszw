using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RescueResultDeckTests
{
    [Fact]
    public void SparseResultDecksSupplyEveryNativeCellAndPreserveExistingEmptyAndGuestPositions()
    {
        var decks = JsonNode.Parse("""
            [{"deck_id":"1","positions":[
              {"pos":"4","unit_id":"101","equipments":[]},
              {"pos":"6","unit_id":"0","equipments":[],"mercenary":{"auth_id":"12"}},
              {"pos":"9","unit_id":"0","level":"0","equipments":[]}
            ]},{"deck_id":"3","positions":[]}]
            """)!.AsArray();
        var before = decks.DeepClone();
        var result = RescueFlowService.ProjectRescueResultDecks(decks);
        foreach (var deck in result.OfType<JsonObject>())
        {
            var positions = deck["positions"]!.AsArray().OfType<JsonObject>().ToArray();
            Assert.Equal(Enumerable.Range(1, 9), positions.Select(p => int.Parse(p["pos"]!.GetValue<string>())).Order());
            foreach (var position in positions.Where(p => !new[] { "4", "6", "9" }.Contains(p["pos"]!.GetValue<string>()) || deck["deck_id"]!.GetValue<string>() == "3"))
            {
                foreach (var field in new[] { "unit_id", "level", "rank", "promotion_level", "skill_max_step", "synonym_max_hp", "synonym_attack" })
                    Assert.Equal("0", position[field]!.GetValue<string>());
                foreach (var field in new[] { "skills", "synonyms", "equipments" }) Assert.Empty(position[field]!.AsArray());
                Assert.True(position.ContainsKey("mercenary"));
                Assert.Null(position["mercenary"]);
            }
        }
        foreach (var original in decks[0]!["positions"]!.AsArray().OfType<JsonObject>())
            Assert.True(JsonNode.DeepEquals(original, result[0]!["positions"]!.AsArray().Single(p => p!["pos"]!.GetValue<string>() == original["pos"]!.GetValue<string>())));
        Assert.True(JsonNode.DeepEquals(before, decks));
        Assert.True(JsonNode.DeepEquals(result, RescueFlowService.ProjectRescueResultDecks(result)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyEmptySlotsHaveNativeParametersWithoutChangingTheFrozenDeck(bool missing)
    {
        var decks = JsonNode.Parse("""
            [{"deck_id":"1","positions":[{"pos":"2","unit_id":"101","equipments":[
              {"slot":"1","auth_id":"17","equipment_id":"11001","level":"30","skills":[{"id":"1","level":"2"}],"additional_parameters":{"max_hp":"43","attack":"29"}},
              {"slot":"2","auth_id":"0","equipment_id":"0","level":"0","skills":[],"additional_parameters":null},
              {"slot":"3","auth_id":"0","equipment_id":"0","level":"0","skills":[],"additional_parameters":{"max_hp":"0","attack":"0"}}
            ]}]}]
            """)!.AsArray();
        if (missing) decks[0]!["positions"]![0]!["equipments"]![1]!.AsObject().Remove("additional_parameters");
        var before = decks.DeepClone();

        var result = RescueFlowService.ProjectRescueResultDecks(decks);
        var gears = result[0]!["positions"]![0]!["equipments"]!.AsArray();
        Assert.Equal(3, gears.Count);
        Assert.True(JsonNode.DeepEquals(decks[0]!["positions"]![0]!["equipments"]![0], gears[0]));
        Assert.Equal("2", gears[1]!["slot"]!.GetValue<string>());
        Assert.Equal("0", gears[1]!["auth_id"]!.GetValue<string>());
        Assert.Equal("0", gears[1]!["additional_parameters"]!["max_hp"]!.GetValue<string>());
        Assert.Equal("0", gears[1]!["additional_parameters"]!["attack"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(decks[0]!["positions"]![0]!["equipments"]![2], gears[2]));
        Assert.True(JsonNode.DeepEquals(before, decks));
        Assert.True(JsonNode.DeepEquals(result, RescueFlowService.ProjectRescueResultDecks(result)));
    }
}
