using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class CharacterShopCatalogTests
{
    internal static AlphaPlayableUnitCatalog Units() =>
        AlphaPlayableUnitCatalog.LoadFromContentRoot(Path.Combine(AppContext.BaseDirectory));
    internal static CharacterShopCatalog ApprovedCatalog()
    {
        var root = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (string.IsNullOrEmpty(root))
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "LostFlag.sln"))) { root = d.FullName; break; }
        var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(root!, "src", "LostFlag.Server", "appsettings.PublicBeta.json")).Build();
        return new CharacterShopCatalog(config, Units());
    }
    internal static CharacterShopOffer Offer(int category = 1, int unit = 702, int id = 970000001) => new()
    {
        Id = id, Category = category, UnitId = unit, Name = "测试角色", Price = 100,
        PaymentType = category switch { 1 => 1101, 3 => 1002, 4 => 5000, _ => 9102 },
        EventGroupId = category == 5 ? 1 : 0
    };
    [Theory]
    [InlineData(1)] [InlineData(3)] [InlineData(4)] [InlineData(5)]
    public void AcceptsOnlyExplicitlyEnabledOffersForExistingCharacters(int category)
    {
        var offer = Offer(category);
        Assert.Single(new CharacterShopCatalog(new CharacterShopOptions { Enabled = true, Offers = [offer] }, Units()).Offers);
        Assert.Empty(new CharacterShopCatalog(new CharacterShopOptions { Offers = [offer] }, Units()).Offers);
        Assert.Empty(new CharacterShopCatalog(new CharacterShopOptions { Enabled = true }, Units()).Offers);
    }
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)] [InlineData(7)]
    [InlineData(8)] [InlineData(9)] [InlineData(10)]
    public void RejectsUnsafeOrAmbiguousOfferDefinitions(int problem)
    {
        var offer = Offer();
        offer = problem switch
        {
            0 => offer with { Id = 810001 }, 1 => offer with { UnitId = int.MaxValue },
            2 => offer with { Price = 0 }, 3 => offer with { PaymentType = 1001 },
            4 => offer with { Category = 2 }, 5 => offer with { ImagePath = "https://example.invalid/image.png" },
            6 => offer with { EndsAtUtc = offer.StartsAtUtc }, 7 => offer with { EventGroupId = 1 },
            8 => offer with { Description = null! }, 9 => offer with { ImagePath = null! },
            _ => null!
        };
        Assert.Throws<InvalidOperationException>(() => new CharacterShopCatalog(
            new CharacterShopOptions { Enabled = true, Offers = [offer] }, Units()));
    }
    [Fact]
    public void AcceptsEventItemPaymentAndRejectsDuplicateIds()
    {
        var offer = Offer(5) with { PaymentType = 2201, PaymentId = 30000020 };
        Assert.Single(new CharacterShopCatalog(new CharacterShopOptions { Enabled = true, Offers = [offer] }, Units()).Offers);
        Assert.Throws<InvalidOperationException>(() => new CharacterShopCatalog(
            new CharacterShopOptions { Enabled = true, Offers = [offer, offer] }, Units()));
    }
    [Fact]
    public void TotalWarPtRequiresAnExplicitPeriodAndCannotUseOtherCurrencies()
    {
        var offer = Offer(301) with { TotalWarId = 1, PaymentType = 1032 };
        Assert.Single(new CharacterShopCatalog(new CharacterShopOptions { Enabled = true, Offers = [offer] }, Units()).Offers);
        foreach (var invalid in new[] { offer with { TotalWarId = 0 }, offer with { TotalWarId = 6 },
                     offer with { PaymentType = 11001 }, offer with { PaymentId = 1 },
                     offer with { EventGroupId = 70 }, offer with { Category = 5, EventGroupId = 3, PaymentType = 9102 } })
            Assert.Throws<InvalidOperationException>(() => new CharacterShopCatalog(
                new CharacterShopOptions { Enabled = true, Offers = [invalid] }, Units()));
    }
    [Fact]
    public void OwnerExcludedNamesAndTheirCardsCannotEnterPtShopsButExistingCoinOffersRemain()
    {
        var units = Units();
        var excluded = units.Units.Where(CharacterShopCatalog.IsExcludedFromPt).ToArray();
        Assert.Equal(new[] { 8901, 8903, 8907, 11801, 12001, 12002, 13101, 13102, 18002 }, excluded.Select(u => u.UnitId).Order());
        foreach (var unit in excluded)
        {
            foreach (var offer in new[] { Offer(5, unit.UnitId), Offer(301, unit.UnitId) with { TotalWarId = 1, PaymentType = 1032 } })
                Assert.Throws<InvalidOperationException>(() => new CharacterShopCatalog(
                    new CharacterShopOptions { Enabled = true, Offers = [offer] }, units));
            Assert.Single(new CharacterShopCatalog(new CharacterShopOptions { Enabled = true, Offers = [Offer(1, unit.UnitId)] }, units).Offers);
        }
        Assert.False(CharacterShopCatalog.IsExcludedFromPt(units.Units.Single(u => u.UnitId == 8906)));
    }
    [Fact]
    public void BindsOperatorConfigurationWithoutPublishingDefaultOffers()
    {
        var values = new Dictionary<string, string?>
        {
            ["CharacterShop:Enabled"] = "true", ["CharacterShop:Offers:0:Id"] = "970000007",
            ["CharacterShop:Offers:0:Category"] = "3", ["CharacterShop:Offers:0:UnitId"] = "702",
            ["CharacterShop:Offers:0:PaymentType"] = "1002", ["CharacterShop:Offers:0:Price"] = "100",
            ["CharacterShop:Offers:0:Name"] = "测试配置", ["CharacterShop:Offers:0:StartsAtUtc"] = "2026-10-18T00:00:00Z",
            ["CharacterShop:Offers:0:EndsAtUtc"] = "2026-10-19T00:00:00Z"
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var offer = Assert.Single(new CharacterShopCatalog(config, Units()).Offers);
        Assert.Equal(100, offer.Price); Assert.Equal(string.Empty, offer.ImagePath);
        Assert.True(offer.AvailableAt(offer.StartsAtUtc)); Assert.False(offer.AvailableAt(offer.EndsAtUtc));
        Assert.Empty(new CharacterShopCatalog(new ConfigurationBuilder().Build(), Units()).Offers);
    }
    [Fact]
    public void ApprovedFourOffersKeepExactCardCurrencyPriceAndFrontOrdering()
    {
        var offers = ApprovedCatalog().Offers;
        Assert.Equal(new[] { 12001, 18002, 13101, 15401 }, offers.Select(o => o.UnitId));
        Assert.Equal(new[] { 1, 1, 4, 4 }, offers.Select(o => o.Category));
        Assert.All(offers.Where(o => o.Category == 1), o => Assert.Equal(1101, o.PaymentType));
        Assert.Equal(new long[] { 20000000, 100000000, 300000, 300000 }, offers.Select(o => o.Price));
        Assert.All(offers.Where(o => o.Category == 4), o => { Assert.Equal(5000, o.PaymentType); Assert.Equal(300000, o.Price); });
        Assert.All(offers, o => { Assert.Equal(0, o.SortNo); Assert.Equal(string.Empty, o.ImagePath); });
    }
}

public sealed partial class PostgresCharacterShopTests
{
    private static CharacterShopCatalog Catalog(AlphaPlayableUnitCatalog units, params CharacterShopOffer[] offers) =>
        new(new CharacterShopOptions { Enabled = true, Offers = offers }, units);
    private static JsonObject Body(int category, int id = 970000001, string? operation = "character-buy", int quantity = 1) => new()
    { ["shop_category"] = category, ["shop_item_id"] = id, ["purchase_num"] = quantity, ["request_id"] = operation };
    private static async Task<JsonObject> Post(ProtocolTestClient protocol, SupportTestSession session,
        string prefix, string route, JsonObject body, string? error = null)
    {
        var response = await protocol.PostEncryptedAsync(prefix + "/shop/" + route, session.Key, body,
            session.UserId, session.Token, session.SessionId);
        if (error is not null)
        {
            Assert.Equal(error, response.Envelope["error"]!["code"]!.ToString());
            return new();
        }
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return protocol.DecryptResponseBody(response, session.Key);
    }
    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task ApprovedAssortmentBuysExactFourCardsAndRemovesOnlyCoinSoulSales(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var catalog = CharacterShopCatalogTests.ApprovedCatalog();
        using var app = scope.Factory(b => b.ConfigureTestServices(s => s.AddSingleton(catalog)));
        using var client = app.CreateClient(); var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user_id,1101,0,200000000,NOW()),(@user_id,5000,0,2000000,NOW()),(@user_id,1002,0,1234,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;", session.Id);
        var list = await Post(protocol, session, prefix, "list", new() { ["shop_categories"] = new JsonArray(1, 3, 4) });
        var rows = list["shop"]!["items"]!.AsArray();
        Assert.DoesNotContain(rows, r => r!["shop_category"]!.ToString() == "3" && r["id"]!.ToString() is "970012001" or "970018002");
        await Post(protocol, session, prefix, "buy_item", Body(3, 970012001, "stale-category"), "character_shop_unavailable");
        Assert.DoesNotContain(rows, r => r!["shop_category"]!.ToString() == "1" && r["sale_any_id"]!.ToString() is "30000032" or "30000042");
        // Current normal-shop policy also withdraws the precious-coin soul mirrors.
        Assert.DoesNotContain(rows, r => r!["shop_category"]!.ToString() == "3" && r["sale_any_id"]!.ToString() is "30000032" or "30000042");
        foreach (var category in new[] { 1, 4 })
            Assert.Equal(catalog.Offers.Where(o => o.Category == category).Select(o => o.UnitId.ToString()),
                rows.Where(r => r!["shop_category"]!.ToString() == category.ToString()).Take(2).Select(r => r!["sale_any_id"]!.ToString()));
        foreach (var offer in catalog.Offers)
        {
            var result = await Post(protocol, session, prefix, "buy_item", Body(offer.Category, offer.Id, "approved-" + offer.Id));
            var acquired = Assert.Single(result["user_units"]!.AsArray(), r => r!["unit_id"]!.ToString() == offer.UnitId.ToString());
            Assert.True(acquired!["skills"]!.AsArray().Count >= 2);
            await Post(protocol, session, prefix, "buy_item", Body(offer.Category, offer.Id, "owned-" + offer.Id), "character_shop_already_owned");
        }
        foreach (var id in new[] { 810025, 810026 })
            await Post(protocol, session, prefix, "buy_item", Body(1, id, "removed-" + id), "normal_shop_item_unavailable");
        Assert.Equal(80000000, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", session.Id));
        Assert.Equal(1400000, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=5000 AND asset_id=0;", session.Id));
        Assert.Equal(1234, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1002 AND asset_id=0;", session.Id));
        // The durable account limit also applies if the owned row is later absent.
        await scope.ExecuteAsync("DELETE FROM player_unit_skills WHERE user_id=@user_id AND unit_id=12001; DELETE FROM player_units WHERE user_id=@user_id AND unit_id=12001;", session.Id);
        await Post(protocol, session, prefix, "buy_item", Body(1, 970012001, "entitlement-repeat"), "character_shop_limit");
        Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='character_shop';", session.Id));
    }
    [Theory]
    [InlineData("/api", 12001)] [InlineData("/api0000", 12001)]
    [InlineData("/api", 18002)] [InlineData("/api0000", 18002)]
    public async Task MovingOfferCategoryPreservesSuccessfulReplayAndLifetimeEntitlement(string prefix, int unitId)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var approved = CharacterShopCatalogTests.ApprovedCatalog();
        var moved = approved.Offers.Single(o => o.UnitId == unitId);
        using var oldApp = scope.Factory(b => b.ConfigureTestServices(s => s.AddSingleton(
            Catalog(CharacterShopCatalogTests.Units(), moved with { Category = 3, Price = 20000000 }))));
        using var oldClient = oldApp.CreateClient(); var oldProtocol = new ProtocolTestClient(oldClient);
        var session = await MercenarySupportTestScope.LoginAsync(oldProtocol, prefix);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user_id,1101,0,100000000,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;", session.Id);
        await Post(oldProtocol, session, prefix, "buy_item", Body(3, moved.Id, "before-move"));
        using var newApp = scope.Factory(b => b.ConfigureTestServices(s => s.AddSingleton(approved)));
        using var newClient = newApp.CreateClient(); var protocol = new ProtocolTestClient(newClient);
        var replay = await Post(protocol, session, prefix, "buy_item", Body(3, moved.Id, "before-move"));
        Assert.Contains(replay["user_units"]!.AsArray(), r => r!["unit_id"]!.ToString() == unitId.ToString());
        await Post(protocol, session, prefix, "buy_item", Body(1, moved.Id, "after-move-owned"), "character_shop_already_owned");
        await scope.ExecuteAsync($"DELETE FROM player_unit_skills WHERE user_id=@user_id AND unit_id={unitId}; DELETE FROM player_units WHERE user_id=@user_id AND unit_id={unitId};", session.Id);
        await Post(protocol, session, prefix, "buy_item", Body(1, moved.Id, "after-move-limit"), "character_shop_limit");
        Assert.Equal(80000000, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='character_shop';", session.Id));
    }
    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task MikotoRequiresExactOneHundredMillionCoins(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var app = scope.Factory(b => b.ConfigureTestServices(s => s.AddSingleton(CharacterShopCatalogTests.ApprovedCatalog())));
        using var client = app.CreateClient(); var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user_id,1101,0,99999999,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;", session.Id);
        await Post(protocol, session, prefix, "buy_item", Body(1, 970018002, "below-100m"), "character_shop_insufficient_currency");
        Assert.Equal(99999999, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", session.Id));
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=100000000 WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", session.Id);
        await Post(protocol, session, prefix, "buy_item", Body(1, 970018002, "exact-100m"));
        Assert.Equal(0, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", session.Id));
    }
    [Theory]
    [InlineData(1, "/api")] [InlineData(1, "/api0000")]
    [InlineData(3, "/api")] [InlineData(3, "/api0000")]
    [InlineData(4, "/api")] [InlineData(4, "/api0000")]
    public async Task NativeListPurchaseReplayRelogKeepCompleteUnitsSkillsAndStamina(int category, string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(b => b.ConfigureTestServices(s =>
            s.AddSingleton(sp => Catalog(sp.GetRequiredService<AlphaPlayableUnitCatalog>(), CharacterShopCatalogTests.Offer(category)))));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var offer = CharacterShopCatalogTests.Offer(category);
        await scope.ExecuteAsync($"INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user_id,{offer.PaymentType},0,1000,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=1000;", session.Id);
        await scope.ExecuteAsync("INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina) VALUES(@user_id,137,7,0) ON CONFLICT(user_id) DO UPDATE SET max_stamina=137,current_stamina=7,reserved_stamina=0;", session.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,level) VALUES(@user_id,101,4,33) ON CONFLICT(user_id,unit_id) DO UPDATE SET level=33;", session.Id);
        var shelf = await Post(protocol, session, prefix, "list", new() { ["shop_categories"] = new JsonArray(1, 3, 4) });
        var item = Assert.Single(shelf["shop"]!["items"]!.AsArray(), row => row!["id"]!.ToString() == "970000001");
        Assert.Equal("2102", item!["sale_any_type"]!.ToString());
        Assert.Equal(string.Empty, item["image_path"]!.ToString());
        Assert.Contains(shelf["shop"]!["items"]!.AsArray(), row => row!["id"]!.ToString() != "970000001");
        var result = await Post(protocol, session, prefix, "buy_item", Body(category));
        Assert.Equal("137", result["user_status"]!["max_stamina"]!.ToString());
        Assert.Equal("7", result["user_status"]!["stamina"]!.ToString());
        Assert.Contains(result["user_units"]!.AsArray(), row => row!["unit_id"]!.ToString() == "101" && row["level"]!.ToString() == "33");
        var acquired = Assert.Single(result["user_units"]!.AsArray(), row => row!["unit_id"]!.ToString() == "702");
        Assert.Equal("1", acquired!["level"]!.ToString());
        Assert.True(acquired["skills"]!.AsArray().Count >= 2);
        Assert.True(JsonNode.DeepEquals(result, await Post(protocol, session, prefix, "buy_item", Body(category))));
        Assert.Equal(900, await scope.ScalarAsync($"SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type={offer.PaymentType} AND asset_id=0;", session.Id));
        await Post(protocol, session, prefix, "buy_item", Body(category, operation: "second-order"), "character_shop_already_owned");
        await Post(protocol, session, prefix, "buy_item", Body(category, 970000002), "character_shop_request_conflict");
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='character-shop/entitlement' AND state='completed';", session.Id));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        var relogged = await Post(protocol, session, prefix, "list", new() { ["shop_categories"] = new JsonArray(category) });
        Assert.DoesNotContain(relogged["shop"]!["enable_item_ids"]!.AsArray(), row => row!.ToString() == "970000001");
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=702;", session.Id));
    }

    [Fact]
    public async Task InsufficientSpoofedAndConcurrentOrdersCannotLoseCurrencyOrGrantTwice()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var offer = CharacterShopCatalogTests.Offer();
        using var factory = scope.Factory(b => b.ConfigureTestServices(s => s.AddSingleton(sp => Catalog(sp.GetRequiredService<AlphaPlayableUnitCatalog>(), offer))));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user_id,1101,0,50,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=50;", session.Id);
        await Post(protocol, session, "/api", "buy_item", Body(1), "character_shop_insufficient_currency");
        await Post(protocol, session, "/api", "buy_item", Body(3), "character_shop_unavailable");
        await Post(protocol, session, "/api", "buy_item", Body(1, quantity: 2), "invalid_character_shop_quantity");
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=702;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='character-shop/entitlement';", session.Id));
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=1000 WHERE user_id=@user_id AND assortment_type=1101;", session.Id);
        var requests = await Task.WhenAll(Enumerable.Range(1, 6).Select(i => protocol.PostEncryptedAsync("/api/shop/buy_item", session.Key, Body(1, operation: "race-" + i), session.UserId, session.Token, session.SessionId)));
        Assert.Single(requests, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(5, requests.Count(r => r.Envelope["error"]?["code"]?.ToString() == "character_shop_already_owned"));
        Assert.Equal(900, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='character_shop';", session.Id));
    }

    [Fact]
    public async Task NativeRequestWithoutOperationIdReplaysWithoutDoubleDebit()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var app = scope.Factory(b => b.ConfigureTestServices(s => s.AddSingleton(sp => Catalog(
            sp.GetRequiredService<AlphaPlayableUnitCatalog>(), CharacterShopCatalogTests.Offer()))));
        using var client = app.CreateClient(); var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user_id,1101,0,1000,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=1000;", session.Id);
        var body = Body(1); body.Remove("request_id");
        var first = await Post(protocol, session, "/api", "buy_item", body);
        Assert.True(JsonNode.DeepEquals(first, await Post(protocol, session, "/api", "buy_item", body)));
        Assert.Equal(900, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='character_shop';", session.Id));
    }

    [Fact]
    public async Task FailedSkillGrantRollsBackAndSuccessfulReceiptSurvivesDisabledCatalog()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var offers = new[] { CharacterShopCatalogTests.Offer(), CharacterShopCatalogTests.Offer(3, id: 970000002) };
        using var app = scope.Factory(b => b.ConfigureTestServices(s => s.AddSingleton(sp => Catalog(sp.GetRequiredService<AlphaPlayableUnitCatalog>(), offers))));
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user_id,1101,0,1000,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=1000;", session.Id);
        await scope.ExecuteAsync("CREATE FUNCTION fail_character_skill() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'test skill failure'; END $$; CREATE TRIGGER fail_character_skill BEFORE INSERT ON player_unit_skills FOR EACH ROW EXECUTE FUNCTION fail_character_skill();", session.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => protocol.PostEncryptedAsync(
            "/api/shop/buy_item", session.Key, Body(1), session.UserId, session.Token, session.SessionId));
        Assert.Equal(1000, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route LIKE 'character-shop/%';", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=702;", session.Id));
        await scope.ExecuteAsync("DROP TRIGGER fail_character_skill ON player_unit_skills; DROP FUNCTION fail_character_skill();", session.Id);
        var receipt = await Post(protocol, session, "/api", "buy_item", Body(1));
        await Post(protocol, session, "/api", "buy_item", Body(3, 970000002, "other-shop"), "character_shop_already_owned");
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,level) VALUES(@user_id,101,4,33) ON CONFLICT(user_id,unit_id) DO UPDATE SET level=33;", session.Id);
        using var rebuilt = scope.Factory(b => b.ConfigureTestServices(s => s.AddSingleton(sp => Catalog(sp.GetRequiredService<AlphaPlayableUnitCatalog>()))));
        using var rebuiltClient = rebuilt.CreateClient();
        var replay = await Post(new ProtocolTestClient(rebuiltClient), session, "/api", "buy_item", Body(1));
        Assert.Contains(replay["user_units"]!.AsArray(), row => row!["unit_id"]!.ToString() == "101" && row["level"]!.ToString() == "33");
        Assert.True(JsonNode.DeepEquals(receipt["shop_item"], replay["shop_item"]));
        Assert.Equal(900, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", session.Id));
        var native = Body(1); native.Remove("request_id");
        await Post(protocol, session, "/api", "buy_item", native, "character_shop_already_owned");
    }
}

public sealed class PostgresCharacterActivityShopTests
{
    [Theory]
    [InlineData(9102, "/api")] [InlineData(9102, "/api0000")]
    [InlineData(2201, "/api")] [InlineData(2201, "/api0000")]
    public async Task ActivityExchangeRequiresPublicationDebitsOnlyItsCurrencyAndRejectsExpiredSales(int paymentType, string prefix)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var group = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(AppContext.BaseDirectory, "Content"))
            .Groups.Single(g => g.EventGroupId == 3);
        var offer = CharacterShopCatalogTests.Offer(5) with { EventGroupId = 3, PaymentType = paymentType, PaymentId = paymentType == 2201 ? 30000020 : 0,
            StartsAtUtc = DateTimeOffset.UtcNow.AddDays(-30), EndsAtUtc = DateTimeOffset.UtcNow.AddDays(-20) };
        using var app = scope.CreateLaunchFactory(3, group.EventTopGroupId, group.Stages.Select(s => s.StageId).ToArray())
            .WithWebHostBuilder(b =>
            {
                b.UseSetting("Events:EnableStaticDefinitionFallback", "false");
                b.ConfigureTestServices(s =>
                {
                    s.RemoveAll<TimeProvider>(); s.AddSingleton(TimeProvider.System);
                    s.AddSingleton(sp => new CharacterShopCatalog(new CharacterShopOptions { Enabled = true, Offers = [offer] }, sp.GetRequiredService<AlphaPlayableUnitCatalog>()));
                });
            });
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        async Task<long> Sql(string sql)
        {
            await using var c = new NpgsqlConnection(scope.ConnectionString); await c.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, c); cmd.Parameters.AddWithValue("user", session.Id);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        await Sql("INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at) VALUES(@user,3,1000,1000,NOW()) ON CONFLICT(user_id,event_group_id) DO UPDATE SET event_point=1000,total_event_point=1000;");
        await Sql("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user,2201,30000020,1000,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=1000;");
        Task<ProtocolHttpResponse> Buy(string operation) => protocol.PostEncryptedAsync(prefix + "/shop/buy_item", session.Key,
            new JsonObject { ["shop_category"] = 5, ["shop_item_id"] = offer.Id, ["purchase_num"] = 1, ["request_id"] = operation }, session.UserId, session.Token, session.SessionId);
        Assert.NotEqual(HttpStatusCode.OK, (await Buy("unpublished")).StatusCode);
        var now = DateTimeOffset.UtcNow;
        var events = app.Services.GetRequiredService<IEventReleaseStore>();
        var revision = await events.CreateProtocolVerifiedRevisionAsync(3, now.AddMinutes(-15), CancellationToken.None,
            publishedStageIds: group.Stages.Select(s => s.StageId).ToArray());
        var deployment = await events.PublishAsync(revision.RevisionId, now.AddDays(-1), now.AddDays(6), now.AddMinutes(-10), CancellationToken.None);
        var shops = app.Services.GetRequiredService<IEventShopStore>();
        var shop = await shops.CreateDraftAsync(3, EventShopPolicy.LaunchEvent3SharedV2, now.AddMinutes(-9), CancellationToken.None);
        await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, now.AddMinutes(-8), CancellationToken.None);
        await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            "character-shop-test", revision.RevisionId.ToString("D"), now.AddMinutes(-6), CancellationToken.None,
            shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId, NormalShopCatalog.ProductLedgerRevisionV2));
        var list = await protocol.PostEncryptedAsync(prefix + "/shop/list", session.Key, new JsonObject { ["shop_categories"] = new JsonArray(5) }, session.UserId, session.Token, session.SessionId);
        Assert.True(list.StatusCode == HttpStatusCode.OK, list.Envelope.ToJsonString());
        var shelf = protocol.DecryptResponseBody(list, session.Key);
        var item = Assert.Single(shelf["event_shop"]!["items"]!.AsArray(), row => row!["id"]!.ToString() == offer.Id.ToString());
        Assert.Equal("2102", item!["sale_any_type"]!.ToString());
        Assert.NotEqual("2037-12-31 23:59:59", item["period_end_time"]!.ToString());
        var paymentTable = paymentType == 9102
            ? "UPDATE player_event_progress SET event_point={0} WHERE user_id=@user AND event_group_id=3;"
            : "UPDATE player_asset_balances SET amount={0} WHERE user_id=@user AND assortment_type=2201 AND asset_id=30000020;";
        await Sql(string.Format(paymentTable, 50));
        Assert.Equal("character_shop_insufficient_currency", (await Buy("shortage")).Envelope["error"]!["code"]!.ToString());
        Assert.Equal(0, await Sql("SELECT COUNT(*) FROM player_operations WHERE user_id=@user AND route='character-shop/entitlement';"));
        Assert.Equal(0, await Sql("SELECT COUNT(*) FROM player_units WHERE user_id=@user AND unit_id=702;"));
        await Sql(string.Format(paymentTable, 1000));
        var bought = await Buy("activity-buy");
        Assert.True(bought.StatusCode == HttpStatusCode.OK, bought.Envelope.ToJsonString());
        var receipt = protocol.DecryptResponseBody(bought, session.Key);
        Assert.True(JsonNode.DeepEquals(receipt["event_item"], receipt["shop_item"]));
        Assert.Contains(receipt["user_units"]!.AsArray(), row => row!["unit_id"]!.ToString() == "702");
        Assert.Equal(paymentType == 9102 ? 900 : 1000, await Sql("SELECT event_point FROM player_event_progress WHERE user_id=@user AND event_group_id=3;"));
        Assert.Equal(paymentType == 2201 ? 900 : 1000, await Sql("SELECT amount FROM player_asset_balances WHERE user_id=@user AND assortment_type=2201 AND asset_id=30000020;"));
        Assert.Equal(1000, await Sql("SELECT total_event_point FROM player_event_progress WHERE user_id=@user AND event_group_id=3;"));
        await Sql("UPDATE event_release_deployments SET starts_at=NOW()-INTERVAL '12 days',ends_at=NOW()-INTERVAL '8 days' WHERE event_group_id=3;");
        Assert.NotEqual(HttpStatusCode.OK, (await Buy("expired")).StatusCode);
        var replay = await Buy("activity-buy");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        // Replays refresh the complete unit cache; acquisition timestamps are projected anew.
        var replayBody = protocol.DecryptResponseBody(replay, session.Key);
        Assert.True(JsonNode.DeepEquals(receipt["shop_item"], replayBody["shop_item"]));
        Assert.Contains(replayBody["user_units"]!.AsArray(), row => row!["unit_id"]!.ToString() == "702");
        Assert.Equal(1, await Sql("SELECT COUNT(*) FROM player_operations WHERE user_id=@user AND route='character-shop/entitlement' AND state='completed';"));
    }
}
