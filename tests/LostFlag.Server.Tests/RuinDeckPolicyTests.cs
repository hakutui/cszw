using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RuinDeckPolicyTests
{
    internal static int First => RuinDeckPolicy.KnownRuinIds[0];
    internal static int Second => RuinDeckPolicy.KnownRuinIds[1];

    [Fact]
    public void MultiRuinPatchKeepsIndependentIdsAndBothNativeResponseShapes()
    {
        var body = new JsonObject { ["decks"] = new JsonArray(Deck(Second, 7, 201), Deck(First, 1, 101)) };
        var command = RuinDeckPolicy.Parse(body);
        Assert.Equal(new[] { First, Second }, command.Groups.Select(g => g.GroupId));
        var save = RuinDeckFlowService.BuildGroups(command.Groups, saveResponse: true);
        var read = RuinDeckFlowService.BuildGroups(command.Groups);
        Assert.NotNull(save[0]!["user_decks"]);
        Assert.Null(save[0]!["decks"]);
        Assert.NotNull(read[0]!["decks"]);
        Assert.Null(read[0]!["user_decks"]);
        var auto = read[1]!["decks"]![0]!["auto_settings"]!;
        Assert.Equal(Second.ToString(), auto["ruin_id"]!.GetValue<string>());
        Assert.Equal("3", auto["auto_loop_start"]!.GetValue<string>());
        Assert.Equal(24, auto["auto_timeline"]!.AsArray().Count);
        Assert.Equal(Second, body["decks"]![0]!["ruin_id"]!.GetValue<int>()); // input was not mutated
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void DirectHelperAcceptsScopedOrDefaultInnerIdentity(bool explicitInner)
    {
        var row = Deck(explicitInner ? First : 0, 7, 201);
        var command = RuinDeckPolicy.Parse(new JsonObject { ["ruin_id"] = First, ["decks"] = new JsonArray(row) });
        Assert.Equal(First, command.DirectRuinId);
        Assert.Equal(7, Assert.Single(Assert.Single(command.Groups).Decks).DeckId);
        Assert.Equal(explicitInner ? First : 0, row["ruin_id"]!.GetValue<int>());
        var empty = RuinDeckPolicy.Parse(new JsonObject { ["ruin_id"] = First, ["decks"] = new JsonArray() });
        Assert.Empty(Assert.Single(empty.Groups).Decks);
    }

    [Theory]
    [InlineData("unknown")] [InlineData("mismatch")] [InlineData("duplicate")]
    [InlineData("range")] [InlineData("auto")] [InlineData("missing-identity")]
    public void InvalidBatchIsRejectedAsAWhole(string kind)
    {
        var row = Deck(First, 1, 101);
        var body = new JsonObject { ["decks"] = new JsonArray(row) };
        switch (kind)
        {
            case "unknown": row["ruin_id"] = int.MaxValue; break;
            case "mismatch": body["ruin_id"] = Second; break;
            case "duplicate": body["decks"]!.AsArray().Add(row.DeepClone()); break;
            case "range": row["deck_id"] = 8; break;
            case "auto": row["auto_settings"]!["auto_timeline"]!.AsArray().RemoveAt(0); break;
            case "missing-identity": row.Remove("ruin_id"); break;
        }
        Assert.Throws<ProtocolException>(() => RuinDeckPolicy.Parse(body));
    }

    internal static JsonObject Deck(int ruin, int id, int unit, int gear = 0)
    {
        var deck = ExpeditionDeckPolicyTests.Deck(id, unit, gear);
        deck["ruin_id"] = ruin;
        return deck;
    }
}
