using System.Reflection;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ShopIconProjectionTests
{
    [Fact]
    public void Completion_offer_projects_its_own_item_icon_without_a_bundle_override()
    {
        var offer = new NormalShopCatalog()
            .FindItemOffer(NormalShopCatalog.ExpeditionCompletionShopItemId)!;
        var projection = typeof(ShopFlowService).GetMethod(
            "BuildNormalShopItem", BindingFlags.NonPublic | BindingFlags.Static)!;
        var row = Assert.IsType<JsonObject>(projection.Invoke(null, [offer, 0]));

        Assert.Equal(string.Empty, row["image_path"]!.GetValue<string>());
        Assert.Equal("830027", row["id"]!.GetValue<string>());
        Assert.Equal("2201", row["sale_any_type"]!.GetValue<string>());
        Assert.Equal("14000002", row["sale_any_id"]!.GetValue<string>());
        Assert.Equal("1", row["sale_any_num"]!.GetValue<string>());
        Assert.Equal("1002", row["use_item_type"]!.GetValue<string>());
        Assert.Equal("500", row["use_item_price"]!.GetValue<string>());
        Assert.Equal("2", row["limit_count"]!.GetValue<string>());
    }
}
