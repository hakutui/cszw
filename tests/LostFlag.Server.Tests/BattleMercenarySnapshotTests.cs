using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class BattleMercenarySnapshotTests
{
    [Fact]
    public void OldTicketShapeRemainsUnchangedAndRoundTripsWithoutGuestIdentity()
    {
        const string legacy = """
            {"Position":1,"UnitId":101,"UnitState":{"UnitId":101,"Level":1,"Exp":0,"PromotionLevel":0,"UnitRank":1,"SkillMaxStep":0,"SkillOverrides":[]},"Equipments":[]}
            """;
        var restored = JsonSerializer.Deserialize<BattleDeckPositionSnapshot>(legacy)!;
        Assert.Null(restored.Mercenary);
        Assert.True(BattleUnitStateSnapshotPolicy.IsComplete([restored]));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(legacy), JsonNode.Parse(JsonSerializer.Serialize(restored))));
    }

    [Fact]
    public void CloneAndPersistenceRetainOwnerSupportIdentityAndExcludeGuestFromOwnedExperience()
    {
        var guest = Position(2, 201) with { Mercenary = new(23, 1, 67, "borrow-fixture/v1") };
        var cloned = ActiveBattleTicketStore.CloneDeck([Position(1, 101), guest]);
        var restored = JsonSerializer.Deserialize<BattleDeckPositionSnapshot[]>(JsonSerializer.Serialize(cloned))!;
        Assert.True(BattleUnitStateSnapshotPolicy.IsComplete(restored));
        Assert.Equal(guest.Mercenary, restored[1].Mercenary);
        Assert.Equal([101], BattleUnitStateSnapshotPolicy.GetOwnedGrowthRecipientIds(restored));
        // The same variant in another owned position legitimately receives experience exactly once.
        Assert.Equal([101, 201], BattleUnitStateSnapshotPolicy.GetOwnedGrowthRecipientIds([.. restored, Position(3, 201)]));
        Assert.Empty(BattleUnitStateSnapshotPolicy.GetOwnedGrowthRecipientIds([guest]));
    }

    [Theory]
    [InlineData(0, 1, 2, "v1")]
    [InlineData(1, 0, 2, "v1")]
    [InlineData(1, 4, 2, "v1")]
    [InlineData(1, 1, 0, "v1")]
    [InlineData(1, 1, 2, "")]
    public void MalformedOwnerIdentityIsNotACompleteFrozenSnapshot(long ownerId, int slot, int authId, string revision)
    {
        Assert.False(BattleUnitStateSnapshotPolicy.IsComplete([
            Position(1, 101) with { Mercenary = new(ownerId, slot, authId, revision) }
        ]));
    }

    private static BattleDeckPositionSnapshot Position(int slot, int unit) =>
        new(slot, unit) { UnitState = new(unit, 1, 0, 0, 1, 0) };
}
