using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class SpecializedGameplayJackpotContractTests
{
    [Fact]
    public void JackpotAcknowledgementAcceptsNativeNumericAndStringSteps()
    {
        Assert.Equal(new[] { 1, int.MaxValue }, SpecializedGameplayFlowService.JackpotSteps(
            new JsonObject { ["steps"] = new JsonArray(1, int.MaxValue.ToString()) }));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[1,1]")]
    [InlineData("[0]")]
    [InlineData("[-1]")]
    [InlineData("[2147483648]")]
    [InlineData("[true]")]
    [InlineData("[null]")]
    [InlineData("{}")]
    public void EmptyInvalidOrDuplicateJackpotAcknowledgementsCannotComplete(string json)
    {
        Assert.Throws<ProtocolException>(() => SpecializedGameplayFlowService.JackpotSteps(
            new JsonObject { ["steps"] = JsonNode.Parse(json) }));
    }

    [Fact]
    public void HomePreservesUncheckedTotalWarJackpotResults()
    {
        var top = JsonNode.Parse("""
            {"totalwar_info":{"event_phase":"2"},
             "user_totalwar_status":{"checked_event_phase":"1"},
             "user_totalwar_stages":[],"user_totalwar_stage_deck_infos":[],
             "unchecked_user_totalwar_jackpot_results":[{"totalwar_id":"5","step":"3","result_type":"1"}]}
            """)!.AsObject();
        var home = SpecializedGameplayEntryProjection.BuildHomeTotalWarInfo(5, top);
        Assert.Equal(top["unchecked_user_totalwar_jackpot_results"]!.ToJsonString(),
            home["unchecked_user_totalwar_jackpot_results"]!.ToJsonString());
        Assert.NotSame(top["unchecked_user_totalwar_jackpot_results"], home["unchecked_user_totalwar_jackpot_results"]);
    }
}
