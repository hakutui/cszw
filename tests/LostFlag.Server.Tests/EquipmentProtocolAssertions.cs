using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

internal static class EquipmentProtocolAssertions
{
    // Native UserData applies this list as a delta; an omitted ID is not removed.
    public static void AssertDeleted(JsonObject response, IEnumerable<int> authIds)
    {
        foreach (var authId in authIds)
        {
            var row = Assert.Single(response["user_equipments"]!.AsArray(), item =>
                item!["auth_id"]!.GetValue<string>() == authId.ToString(CultureInfo.InvariantCulture));
            Assert.Equal("0", row!["status"]!.GetValue<string>());
        }
    }
}
