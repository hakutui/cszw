using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class SpecializedDeckPolicyTests
{
    [Theory]
    [InlineData(1)] [InlineData(5)]
    public void NativeRowsKeepTrueSettingsAndEmptyPatchDoesNotInventADeck(int id)
    {
        var rows = SpecializedDeckPolicy.Parse(new JsonArray(ExpeditionDeckPolicyTests.Deck(id, 201, 42)));
        var snapshot = new SpecializedDeckSnapshot(rows, rows);
        var raid = SpecializedDeckFlowService.BuildRaidGroups(snapshot);
        Assert.Equal("1", raid[0]!["deck_group_id"]!.GetValue<string>());
        Assert.Equal("1", raid[0]!["decks"]![0]!["auto_settings"]!["deck_group_id"]!.GetValue<string>());
        var settings = Assert.Single(SpecializedDeckFlowService.BuildTotalWarSettings(snapshot))!;
        Assert.Equal("3", settings["auto_loop_start"]!.GetValue<string>());
        Assert.Equal(24, settings["auto_timeline"]!.AsArray().Count);
        Assert.Empty(SpecializedDeckPolicy.Parse(new JsonArray()));
        var empty = ExpeditionDeckPolicyTests.Deck(id, 0);
        empty["auto_settings"] = null;
        var cleared = SpecializedDeckPolicy.Parse(new JsonArray(empty));
        Assert.Empty(SpecializedDeckFlowService.BuildTotalWarSettings(new(cleared, cleared)));
    }

    [Theory]
    [InlineData(0)] [InlineData(6)] [InlineData(7)]
    public void RejectsIdsOutsideTheFiveSpecializedSlots(int id) => Assert.Throws<ProtocolException>(
        () => SpecializedDeckPolicy.Parse(new JsonArray(ExpeditionDeckPolicyTests.Deck(id, 101))));

    [Fact]
    public void RejectsMissingArraysAndMalformedAutoSettings()
    {
        Assert.Throws<ProtocolException>(() => SpecializedDeckPolicy.Parse(null));
        var deck = ExpeditionDeckPolicyTests.Deck(1, 101);
        deck["auto_settings"]!["auto_timeline"]!.AsArray().RemoveAt(0);
        Assert.Throws<ProtocolException>(() => SpecializedDeckPolicy.Parse(new JsonArray(deck)));
    }
}
