using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ShopPurchaseStaminaSnapshotTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyLegacyReceiptsRefreshStaminaAndKeepAllSettlementFields(bool versioned)
    {
        var receipt = new JsonObject
        {
            ["shop_item"] = new JsonObject { ["id"] = "910001" },
            ["user_status"] = new JsonObject
            {
                ["stamina"] = "40", ["max_stamina"] = "40",
                ["stamina_last_recovery_time"] = "2026-10-01 00:00:00",
                ["stamina_full_recovery_time"] = "2026-10-01 00:00:00",
                ["ordinary_coin"] = "12345", ["rank"] = "37"
            },
            ["user_items"] = new JsonArray(new JsonObject { ["id"] = "3000001", ["num"] = "1" })
        };
        if (versioned) receipt["_shop_stamina_snapshot_version"] = 1;
        var originalJson = receipt.ToJsonString();
        var currentStatus = new JsonObject
        {
            ["stamina"] = "0", ["max_stamina"] = "137",
            ["stamina_last_recovery_time"] = "2026-10-17 10:00:00",
            ["stamina_full_recovery_time"] = "2026-10-17 21:25:00",
            ["ordinary_coin"] = "99999", ["rank"] = "150"
        };
        var restored = ShopFlowService.RestorePurchaseSnapshot(originalJson, currentStatus);
        var expected = receipt.DeepClone().AsObject();
        expected.Remove("_shop_stamina_snapshot_version");
        if (!versioned)
            foreach (var key in new[] { "stamina", "max_stamina",
                         "stamina_last_recovery_time", "stamina_full_recovery_time" })
                expected["user_status"]![key] = currentStatus[key]!.DeepClone();
        Assert.Equal(expected.ToJsonString(), restored.ToJsonString());
        Assert.Equal(originalJson, receipt.ToJsonString());
        Assert.False(restored.ContainsKey("_shop_stamina_snapshot_version"));
    }
}
