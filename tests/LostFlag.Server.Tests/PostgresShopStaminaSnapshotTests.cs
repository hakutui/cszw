using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresShopStaminaSnapshotTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SpecializedPurchaseAndOldReceiptPreserveCurrentStamina(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "false");
            builder.UseSetting("GameplayPublication:TotalWarId", "5");
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_statuses(user_id,totalwar_id,totalwar_point,total_totalwar_point,created_at,updated_at)
            VALUES(@user_id,5,1000,1000,NOW(),NOW());
            INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at)
            VALUES(@user_id,120,73,0,NOW()) ON CONFLICT(user_id) DO UPDATE
            SET max_stamina=120,current_stamina=73,updated_at=NOW();
            """, session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
        var body = new JsonObject { ["totalwar_id"] = 5, ["totalwar_shop_item_id"] = 980050001, ["purchase_num"] = 1 };
        var receipt = await flow.ExecuteAsync(session.StoreSession, "totalwar_shop_buy_item", body, "stamina-purchase", DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal("73", receipt["user_status"]!["stamina"]!.ToString());
        Assert.Equal("120", receipt["user_status"]!["max_stamina"]!.ToString());
        await scope.ExecuteAsync("""
            UPDATE player_battle_stamina SET current_stamina=61,updated_at=NOW() WHERE user_id=@user_id;
            UPDATE player_operations SET response_json=jsonb_set(response_json::jsonb,
                '{user_status,stamina}', '"40"'::jsonb)::text
            WHERE user_id=@user_id AND route='specialized/totalwar_shop_buy_item';
            """, session.Id);
        var replay = await flow.ExecuteAsync(session.StoreSession, "totalwar_shop_buy_item", body, "stamina-purchase", DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal("61", replay["user_status"]!["stamina"]!.ToString());
        Assert.Equal("120", replay["user_status"]!["max_stamina"]!.ToString());
        Assert.Equal(995, await scope.ScalarAsync("SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
    }
}
