using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresRaidCharacterShopTests
{
    [Theory]
    [InlineData("/api", 100000, 10000)] [InlineData("/api0000", 100000, 10000)]
    [InlineData("/api", 500000, 50000)] [InlineData("/api0000", 500000, 50000)]
    public async Task RaidPtOffersDebitOnlyTheirPeriodGrantOnceAndPersist(string prefix, long characterPrice, long mirrorPrice)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var offer = CharacterShopCatalogTests.Offer(201) with
            { RaidId = 1, PaymentType = 1031, Price = characterPrice,
                StartsAtUtc = DateTimeOffset.UtcNow.AddHours(12), EndsAtUtc = DateTimeOffset.UtcNow.AddMonths(1).AddHours(12) };
        var start = DateTimeOffset.UtcNow.AddDays(-15);
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("GameplayPublication:EnforceWindow", "false");
            b.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            b.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
            b.UseSetting("GameplayPublication:SequenceStartAtUtc", start.ToString("O"));
            b.UseSetting("GameplayPublication:RaidSequenceStartAtUtc", start.ToString("O"));
            b.UseSetting("GameplayPublication:EnableRaid", "true");
            b.UseSetting("GameplayPublication:RaidId", "1");
            b.ConfigureTestServices(s => s.AddSingleton(new CharacterShopCatalog(
                new CharacterShopOptions { Enabled = true, Offers = [offer] }, CharacterShopCatalogTests.Units())));
            foreach (var pair in new Dictionary<string, string>
            {
                ["ShopItemId"] = "981000001", ["ShopCategory"] = "201", ["RaidId"] = "1",
                ["EquipmentId"] = "21018", ["Price"] = mirrorPrice.ToString(), ["Limit"] = "1"
            }) b.UseSetting("RaidPtShop:Offers:0:" + pair.Key, pair.Value);
        });
        using var client = factory.CreateClient(); var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        // Exercise the publication policy without requiring a production resource manifest.
        var configured = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<GameplayPublicationOptions>>().Value;
        configured.EnforceWindow = true; configured.EnableRaidMonthlyCalendar = true;
        configured.RaidFirstBattleEndAtUtc = null;
        await scope.ExecuteAsync("""
            INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
            VALUES(@user_id,16,99999,1500000,NOW()),(@user_id,20,800000,900000,NOW());
            """, session.Id);
        async Task<JsonObject> Call(string route, JsonObject body, string? error = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/raid/" + route, session.Key, body,
                session.UserId, session.Token, session.SessionId);
            if (error is not null) { Assert.Equal(error, MirrorErrorAssertions.Reason(response)); return new(); }
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
        JsonObject Buy(int id, string key, int period = 1) => new()
            { ["raid_id"] = period, ["raid_shop_item_id"] = id, ["purchase_num"] = 1, ["request_id"] = key };
        var list = await Call("shop_list", new() { ["raid_id"] = 1 });
        var item = Assert.Single(list["shop"]!["items"]!.AsArray(), r => r!["id"]!.ToString() == offer.Id.ToString())!;
        Assert.Equal("1031", item["use_item_type"]!.ToString());
        Assert.Equal("16", item["use_item_id"]!.ToString());
        Assert.Equal(characterPrice.ToString(), item["use_item_price"]!.ToString());
        Assert.Equal("1", item["raid_id"]!.ToString());
        await Call("shop_buy_item", Buy(offer.Id, "raid-short"), "shop_insufficient_point");
        await Call("shop_buy_item", Buy(offer.Id, "raid-wrong-period", 2), "character_shop_unavailable");
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=702;", session.Id));
        await scope.ExecuteAsync($"UPDATE player_event_progress SET event_point={characterPrice + mirrorPrice + 10000} WHERE user_id=@user_id AND event_group_id=16;", session.Id);
        var bought = await Call("shop_buy_item", Buy(offer.Id, "raid-character"));
        Assert.Equal((mirrorPrice + 10000).ToString(), bought["user_events"]![0]!["event_point"]!.ToString());
        Assert.NotEmpty(Assert.Single(bought["user_units"]!.AsArray(), u => u!["unit_id"]!.ToString() == "702")!["skills"]!.AsArray());
        await Task.WhenAll(Call("shop_buy_item", Buy(offer.Id, "raid-character")), Call("shop_buy_item", Buy(offer.Id, "raid-character")));
        await Call("shop_buy_item", Buy(offer.Id, "raid-owned"), "character_shop_already_owned");
        var mirror = await Call("shop_buy_item", Buy(981000001, "raid-mirror"));
        Assert.Equal("40", Assert.Single(mirror["user_equipments"]!.AsArray())!["level"]!.ToString());
        await Task.WhenAll(Call("shop_buy_item", Buy(981000001, "raid-mirror")), Call("shop_buy_item", Buy(981000001, "raid-mirror")));
        await Call("shop_buy_item", Buy(981000001, "raid-mirror-limit"), "shop_purchase_limit");
        Assert.Equal(10000, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=16;", session.Id));
        Assert.Equal(1500000, await scope.ScalarAsync("SELECT total_event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=16;", session.Id));
        Assert.Equal(800000, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=20;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND equipment_id=21018;", session.Id));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        var refreshed = await Call("shop_list", new() { ["raid_id"] = 1 });
        Assert.DoesNotContain(refreshed["shop"]!["enable_item_ids"]!.AsArray(), x => x!.ToString() == offer.Id.ToString());
        var normal = await protocol.PostEncryptedAsync(prefix + "/shop/buy_item", session.Key,
            new() { ["shop_category"] = 201, ["shop_item_id"] = offer.Id, ["purchase_num"] = 1 }, session.UserId, session.Token, session.SessionId);
        Assert.Equal("character_shop_unavailable", MirrorErrorAssertions.Reason(normal));
        var publication = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<GameplayPublicationOptions>>().Value;
        publication.EnforceWindow = true; publication.EnableRaidMonthlyCalendar = true;
        publication.RaidSequenceStartAtUtc = DateTimeOffset.UtcNow.AddMonths(-1).AddDays(-2);
        var grace = await Call("shop_list", new() { ["raid_id"] = 1 });
        Assert.Contains(grace["shop"]!["items"]!.AsArray(), x => x!["id"]!.ToString() == offer.Id.ToString());
        publication.RaidSequenceStartAtUtc = DateTimeOffset.UtcNow.AddMonths(-1).AddDays(-8);
        await Call("shop_buy_item", Buy(offer.Id, "raid-after-exchange"), "character_shop_unavailable");
        await Call("shop_buy_item", Buy(offer.Id, "raid-character")); // durable replay remains valid after close
    }
}

public sealed class RaidPtShopCatalogTests
{
    [Fact]
    public void OperatorAddedRaidMirrorRetainsSingleStockAndPrice()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RaidPtShop:Offers:0:ShopItemId"] = "981000001",
                ["RaidPtShop:Offers:0:ShopCategory"] = "201",
                ["RaidPtShop:Offers:0:RaidId"] = "1",
                ["RaidPtShop:Offers:0:EquipmentId"] = "21018",
                ["RaidPtShop:Offers:0:Price"] = "10000",
                ["RaidPtShop:Offers:0:Limit"] = "1"
            }).Build();
        var offer = Assert.Single(new SpecializedGameplayShopCatalog(configuration).ForRaid(1),
            o => o.ShopItemId == 981000001);
        Assert.Equal((10000L, 1, 1, 21018), (offer.Price, offer.Limit, offer.RewardAmount, offer.EquipmentId));
    }

    [Fact]
    public void RaidCharacterCurrencyPeriodAndExclusionsAreValidated()
    {
        var units = CharacterShopCatalogTests.Units();
        var offer = CharacterShopCatalogTests.Offer(201) with { RaidId = 1, PaymentType = 1031 };
        Assert.Single(new CharacterShopCatalog(new CharacterShopOptions { Enabled = true, Offers = [offer] }, units).Offers);
        foreach (var invalid in new[] { offer with { RaidId = 0 }, offer with { RaidId = 18 },
                     offer with { TotalWarId = 1 }, offer with { PaymentType = 1032 }, offer with { PaymentId = 16 } }
                 .Concat(units.Units.Where(CharacterShopCatalog.IsExcludedFromPt).Select(u => offer with { UnitId = u.UnitId })))
            Assert.Throws<InvalidOperationException>(() => new CharacterShopCatalog(
                new CharacterShopOptions { Enabled = true, Offers = [invalid] }, units));
    }

    [Fact]
    public void RaidShopNamesKeepConfiguredLabelsWithoutChangingEconomics()
    {
        var catalog = new SpecializedGameplayShopCatalog();
        foreach (var id in Enumerable.Range(1, 17))
            foreach (var offer in catalog.ForRaid(id))
            {
                var item = offer.ToNativeItem();
                Assert.Equal(offer.Label ?? offer.EquipmentId.ToString(), item["name"]!.ToString());
                Assert.Equal(offer.Price.ToString(), item["use_item_price"]!.ToString());
                Assert.Equal(offer.EquipmentId.ToString(), item["sale_any_id"]!.ToString());
            }
    }

    [Fact]
    public void ContributionEffectsArePeriodBoundAndRespectRemappedWindows()
    {
        var catalog = RaidContributionCatalog.Load();
        Assert.Equal(5000, catalog.Bonus(1, [304], []));
        Assert.Equal(14000, catalog.Bonus(1, [304, 405], [21018, 21018]));
        Assert.Equal(0, catalog.Bonus(2, [304], []));
        Assert.Equal(123, RaidContributionCatalog.Apply(100, 2300));
        var start = DateTimeOffset.Parse("2026-10-19T14:39:41Z");
        var window = new RaidWindow(1, 16, start, start.AddMonths(1), start.AddMonths(1).AddDays(7));
        Assert.Equal(0, catalog.Bonus(1, [304], [], window, start.AddTicks(-1)));
        Assert.Equal(5000, catalog.Bonus(1, [304], [], window, start));
        Assert.Equal(0, catalog.Bonus(1, [304], [], window, window.BattleEnd));
    }
}
