using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RescueBattlePrologueTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyStartUsesAnActualSupportedUnitFromTheSelectedFrozenDeck(bool mercenary)
    {
        var position = new JsonObject { ["pos"] = "2", ["unit_id"] = mercenary ? "0" : "101" };
        if (mercenary) position["mercenary"] = new JsonObject { ["mercenary_info"] = new JsonObject { ["unit_id"] = "101" } };
        var response = Response(position);
        var before = response.DeepClone();
        RescueFlowService.EnsureBattleStartPrologues(response, 3);
        var prologues = Assert.IsType<JsonObject>(response["prologues"]);
        Assert.Equal("2", prologues["ally"]!["pos"]!.GetValue<string>());
        Assert.Equal("101", prologues["ally"]!["unit_id"]!.GetValue<string>());
        Assert.Equal("100101", prologues["ally"]!["prologue_performance_id"]!.GetValue<string>());
        Assert.True(prologues.ContainsKey("enemy"));
        Assert.Null(prologues["enemy"]);
        response.Remove("prologues");
        Assert.True(JsonNode.DeepEquals(before, response));
    }

    [Fact]
    public void NativeChosenOpeningUsesThatUnitAndRejectsOneOutsideTheSelectedDeck()
    {
        var response = Response(new JsonObject { ["pos"] = "2", ["unit_id"] = "101" });
        response["decks"]![1]!["positions"]!.AsArray().Add(new JsonObject { ["pos"] = "4", ["unit_id"] = "201" });
        RescueFlowService.EnsureBattleStartPrologues(response, 3, 201);
        Assert.Equal("4", response["prologues"]!["ally"]!["pos"]!.GetValue<string>());
        Assert.Equal("200201", response["prologues"]!["ally"]!["prologue_performance_id"]!.GetValue<string>());
        var unrelated = Response(new JsonObject { ["pos"] = "2", ["unit_id"] = "101" });
        Assert.Equal("rescue_prologue_unavailable", Assert.Throws<ProtocolException>(() =>
            RescueFlowService.EnsureBattleStartPrologues(unrelated, 3, 201)).Code);
    }

    [Fact]
    public void ExistingOpeningIsPreservedOnReplay()
    {
        var response = Response(new JsonObject { ["pos"] = "2", ["unit_id"] = "101" });
        RescueFlowService.EnsureBattleStartPrologues(response, 3);
        response["prologues"]!["ally"]!["prologue_performance_id"] = "100102";
        var before = response.DeepClone();
        RescueFlowService.EnsureBattleStartPrologues(response, 3);
        Assert.True(JsonNode.DeepEquals(before, response));
    }

    [Fact]
    public void UnsupportedOpeningIsRejectedInsteadOfCreatingANullNativeAllySlot()
    {
        var response = Response(new JsonObject { ["pos"] = "2", ["unit_id"] = "99999999" });
        Assert.Equal("rescue_prologue_unavailable", Assert.Throws<ProtocolException>(() =>
            RescueFlowService.EnsureBattleStartPrologues(response, 3)).Code);
    }

    private static JsonObject Response(JsonObject supportedPosition) => new()
    {
        ["battle_id"] = "frozen-battle", ["auth_id"] = "frozen-auth",
        ["request_info"] = new JsonObject { ["target_battle_id"] = "5003107" },
        ["decks"] = new JsonArray(
            new JsonObject { ["deck_id"] = "1", ["positions"] = new JsonArray(new JsonObject { ["pos"] = "1", ["unit_id"] = "201" }) },
            new JsonObject { ["deck_id"] = "3", ["positions"] = new JsonArray(
                supportedPosition, new JsonObject { ["pos"] = "1", ["unit_id"] = "99999999" }) })
    };
}
