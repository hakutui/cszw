using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RuinRescueGuestOwnerTests
{
    [Theory]
    [InlineData("1", "12", true)]
    [InlineData("0001", "0012", true)]
    [InlineData("2", "12", false)]
    public void GuestIdentityUsesTheSameNumericSemanticsForLockingAndDeckSelection(string slot, string auth, bool matches)
    {
        var snapshot = new JsonObject { ["mercenaries"] = new JsonArray(new JsonObject
        { ["user_id"] = "7", ["mercenary_id"] = "1", ["auth_id"] = "12" }) };
        var owners = RescueFlowService.RuinRescueGuestOwners(snapshot, new JsonObject
            { ["mercenary_id"] = slot, ["auth_id"] = auth });
        Assert.Equal(matches ? new long[] { 7 } : [], owners);
    }
}
