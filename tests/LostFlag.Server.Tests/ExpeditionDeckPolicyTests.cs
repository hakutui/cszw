using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionDeckPolicyTests
{
    [Fact]
    public void NativePlaceholdersAndCustomAutoRoundTripWithoutInventingSettings()
    {
        var body = Deck(7, 201, 42);
        body["positions"]!.AsArray().Add(new JsonObject
        {
            ["pos"] = 9, ["unit_id"] = 0,
            ["equipments"] = new JsonArray(new JsonObject { ["slot"] = 4, ["auth_id"] = 0 })
        });
        var parsed = Assert.Single(ExpeditionDeckPolicy.Parse(new JsonArray(body)));
        Assert.Single(parsed.Positions);
        var restored = JsonSerializer.Deserialize<PlayerDeckRecord>(JsonSerializer.Serialize(parsed))!;
        var output = DeckFlowService.BuildUserDecks(new[] { restored });
        Assert.Equal("7", output[0]!["deck_id"]!.GetValue<string>());
        Assert.Equal("3", output[0]!["auto_settings"]!["auto_loop_start"]!.GetValue<string>());
        Assert.Equal("11", output[0]!["auto_settings"]!["auto_timeline"]![0]!["auto_setting"]!.GetValue<string>());
        var cleared = Deck(1, 0);
        cleared["auto_settings"] = null;
        Assert.Null(DeckFlowService.BuildUserDecks(ExpeditionDeckPolicy.Parse(new JsonArray(cleared)))[0]!["auto_settings"]);
        Assert.Empty(ExpeditionDeckPolicy.Parse(new JsonArray())); // no-op, not clear-all
    }

    [Theory]
    [InlineData("deck_id", 0)] [InlineData("deck_id", 8)] [InlineData("ruin_id", 1)]
    public void RejectsOtherModesAndOutOfRangeIds(string field, int n)
    {
        var deck = Deck(1, 101);
        deck[field] = n;
        Assert.Throws<ProtocolException>(() => ExpeditionDeckPolicy.Parse(new JsonArray(deck)));
    }

    [Theory]
    [InlineData("duplicate-unit")] [InlineData("duplicate-gear")] [InlineData("gear-without-unit")]
    [InlineData("duplicate-deck")] [InlineData("bad-auto")] [InlineData("short-auto")]
    [InlineData("auto-loop")] [InlineData("wrong-wrapper")]
    public void RejectsInvalidNativeSelections(string kind)
    {
        var deck = Deck(1, 101, 42);
        var rows = new JsonArray(deck);
        switch (kind)
        {
            case "duplicate-unit":
            case "duplicate-gear":
                var second = deck["positions"]![0]!.DeepClone().AsObject();
                second["pos"] = 2;
                if (kind == "duplicate-gear") second["unit_id"] = 201;
                else second["equipments"] = new JsonArray();
                deck["positions"]!.AsArray().Add(second);
                break;
            case "gear-without-unit": deck["positions"]![0]!["unit_id"] = 0; break;
            case "duplicate-deck": rows.Add(deck.DeepClone()); break;
            case "bad-auto": deck["auto_settings"]!["auto_timeline"]![0]!["auto_setting"] = 15; break;
            case "short-auto": deck["auto_settings"]!["auto_timeline"]!.AsArray().RemoveAt(0); break;
            case "auto-loop": deck["auto_settings"]!["auto_loop_end"] = 2; break;
            case "wrong-wrapper": Assert.Throws<ProtocolException>(() => ExpeditionDeckPolicy.Parse(new JsonObject { ["decks"] = rows })); return;
        }
        Assert.Throws<ProtocolException>(() => ExpeditionDeckPolicy.Parse(rows));
    }

    internal static JsonObject Deck(int id, int unit, int gear = 0) => new()
    {
        ["deck_id"] = id, ["ruin_id"] = 0,
        ["positions"] = unit == 0 ? new JsonArray() : new JsonArray(new JsonObject
        {
            ["pos"] = 1, ["unit_id"] = unit,
            ["equipments"] = new JsonArray(new JsonObject { ["slot"] = 1, ["auth_id"] = gear })
        }),
        ["auto_settings"] = new JsonObject
        {
            ["auto_loop_start"] = 3, ["auto_loop_end"] = 8, ["auto_timeline_skip_setting"] = 1,
            ["auto_timeline"] = new JsonArray(Enumerable.Range(1, 24).Select(i => new JsonObject
            {
                ["id"] = i, ["pos"] = i == 1 ? 1 : 0, ["auto_setting"] = i == 1 ? 11 : 10
            }).ToArray())
        }
    };
}
