using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RuinBattleRequestTests
{
    [Fact]
    public void ParsesOccupiedNativeDeckThroughTheSharedDeckPolicy()
    {
        var deck = PostgresRuinBattleSnapshotLoader.ParseDeck(
            new JsonArray(Position(2, 201, 10, 20, 0, 40)));

        Assert.Equal(1, deck.DeckId);
        Assert.Null(deck.AutoSettings);
        var position = Assert.Single(deck.Positions);
        Assert.Equal(2, position.Pos);
        Assert.Equal(201, position.UnitId);
        Assert.Equal(new[] { 1, 2, 4 }, position.Equipments.Select(equipment => equipment.Slot));
        Assert.Equal(new[] { 10, 20, 40 }, position.Equipments.Select(equipment => equipment.AuthId));
    }

    [Fact]
    public void RejectsEmptyNativeDeck()
    {
        var error = Assert.Throws<ProtocolException>(() =>
            PostgresRuinBattleSnapshotLoader.ParseDeck(new JsonArray()));

        Assert.Equal("invalid_ruin_battle_deck", error.Code);
    }

    [Fact]
    public void OwnedSnapshotLoaderRejectsUnverifiedGuest()
    {
        var guest = Position(1, 0);
        guest["mercenary"] = new JsonObject { ["owner_user_id"] = 10 };

        var error = Assert.Throws<ProtocolException>(() =>
            PostgresRuinBattleSnapshotLoader.ParseDeck(new JsonArray(guest)));

        Assert.Equal("unsupported_ruin_battle_mercenary", error.Code);
        Assert.Contains("快照", error.Message);
        Assert.Contains("借用", error.Message);
    }

    [Fact]
    public void RejectsDuplicateNativeUnit()
    {
        var error = Assert.Throws<ProtocolException>(() =>
            PostgresRuinBattleSnapshotLoader.ParseDeck(
                new JsonArray(Position(1, 101), Position(2, 101))));

        Assert.Equal("invalid_ruin_battle_deck", error.Code);
    }

    [Fact]
    public void SkipsNativePlaceholdersButRejectsAPlaceholderOnlyDeck()
    {
        var deck = PostgresRuinBattleSnapshotLoader.ParseDeck(
            new JsonArray(Position(1, 101, 42), Position(9, 0)));

        var occupied = Assert.Single(deck.Positions);
        Assert.Equal(101, occupied.UnitId);
        Assert.Throws<ProtocolException>(() =>
            PostgresRuinBattleSnapshotLoader.ParseDeck(new JsonArray(Position(9, 0))));
    }

    /// <summary>
    /// Ruin decks are replayed through <c>DeckFlowService.BuildUserDecks</c>, the
    /// same projection the normal deck editor uses, so a player who owns no gear
    /// in the trailing slots gets a short equipment array back. Demanding all
    /// four slots here rejected the very deck the server had just handed out and
    /// locked the player out of ruin battles. Any subset has to parse.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void AcceptsFewerThanFourNativeEquipmentSlots(int slotCount)
    {
        var position = Position(1, 101);
        var equipments = position["equipments"]!.AsArray();
        while (equipments.Count > slotCount)
        {
            equipments.RemoveAt(equipments.Count - 1);
        }

        var deck = PostgresRuinBattleSnapshotLoader.ParseDeck(new JsonArray(position));

        Assert.Equal(101, Assert.Single(deck.Positions).UnitId);
    }

    /// <summary>
    /// Tolerating a short array must not let a client pad in a fifth slot, so the
    /// upper bound still has to be enforced.
    /// </summary>
    [Fact]
    public void RejectsMoreThanFourNativeEquipmentSlots()
    {
        var position = Position(1, 101);
        position["equipments"]!.AsArray().Add(
            new JsonObject { ["slot"] = 5, ["auth_id"] = 0 });

        var error = Assert.Throws<ProtocolException>(() =>
            PostgresRuinBattleSnapshotLoader.ParseDeck(new JsonArray(position)));

        Assert.Equal("invalid_ruin_battle_deck", error.Code);
    }

    private static JsonObject Position(int pos, int unitId, params int[] authIds)
    {
        var equipments = new JsonArray();
        for (var slot = 1; slot <= 4; slot++)
        {
            equipments.Add(
                new JsonObject
                {
                    ["slot"] = slot,
                    ["auth_id"] = authIds.ElementAtOrDefault(slot - 1)
                });
        }

        return new JsonObject
        {
            ["pos"] = pos,
            ["unit_id"] = unitId,
            ["equipments"] = equipments,
            ["mercenary"] = null
        };
    }
}
