using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RuinRescueBattleSnapshotTests
{
    private static readonly int[] OwnedUnitIds = [201, 101, 301, 401, 501];

    [Fact]
    public void FiveOwnedUnitsAndOneGuestPreserveAllOwnedUnitsInPositionOrder()
    {
        var deck = Deck();
        var snapshot = PostgresRuinExplorationStore.BuildRescueBattleSnapshot(Requester(), deck);

        Assert.Equal(OwnedUnitIds, snapshot["units"]!.AsArray()
            .Select(unit => int.Parse(unit!["unit_id"]!.ToString())));
        Assert.Equal(Enumerable.Range(1, 5), snapshot["units"]!.AsArray()
            .Select(unit => int.Parse(unit!["pos"]!.ToString())));
        var guest = Assert.IsType<MercenaryBattleSelection>(PostgresRuinExplorationStore.RescueGuest(deck, 10));
        Assert.Equal(6, guest.Position);
        Assert.Equal(12001, guest.UnitId);
    }

    [Theory]
    [InlineData(1, 12001)]
    [InlineData(6, 201)]
    public void RejectsGuestSharingAnOwnedPositionOrUnit(int guestPosition, int guestUnit)
    {
        var error = Assert.Throws<ProtocolException>(() =>
            PostgresRuinExplorationStore.BuildRescueBattleSnapshot(Requester(), Deck(guestPosition, guestUnit)));

        Assert.Equal("invalid_battle_start_mercenary", error.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsSixOwnedUnitsWithOrWithoutGuest(bool withGuest)
    {
        var deck = Deck(7);
        var positions = deck["positions"]!.AsArray();
        if (!withGuest) positions.RemoveAt(positions.Count - 1);
        positions.Add(Position(6, 601));

        var error = Assert.Throws<ProtocolException>(() =>
            PostgresRuinExplorationStore.BuildRescueBattleSnapshot(Requester(), deck));

        Assert.Equal("invalid_ruin_battle_deck", error.Code);
    }

    private static JsonObject Requester()
    {
        var definition = new RuinExplorationDefinition(1, 1, 1, 1, 1, 1, 1,
            new(), new(), new(), new(), new(), new(), [], [], []);
        return new JsonObject
        {
            ["request_user_info"] = new JsonObject { ["user_id"] = 10 },
            ["ruin_info"] = new JsonObject { ["definition"] = JsonSerializer.SerializeToNode(definition) },
            ["ruin_running_units"] = new JsonArray(OwnedUnitIds.Select(unit => (JsonNode)new JsonObject
                { ["unit_id"] = unit }).ToArray())
        };
    }

    private static JsonObject Deck(int guestPosition = 6, int guestUnit = 12001)
    {
        var positions = new JsonArray(OwnedUnitIds.Select((unit, index) =>
            (JsonNode)Position(index + 1, unit)).ToArray());
        var guest = Position(guestPosition, 0);
        guest["mercenary"] = new JsonObject
        {
            ["user_id"] = 20, ["mercenary_id"] = 1, ["auth_id"] = 1,
            ["mercenary_info"] = new JsonObject { ["unit_id"] = guestUnit }
        };
        positions.Add(guest);
        return new JsonObject { ["positions"] = positions };
    }

    private static JsonObject Position(int position, int unit) => new()
    {
        ["pos"] = position, ["unit_id"] = unit, ["equipments"] = new JsonArray()
    };
}
