using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;
public sealed partial class PostgresCharacterShopTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RinneRequiresExactThirtyMillionAndReplaysAcrossApplicationRebuild(string prefix)
    {
        var path = Environment.GetEnvironmentVariable("LOSTFLAG_RINNE_SETTINGS")!;
        var config = new ConfigurationBuilder().AddJsonFile(path).Build();
        var catalog = new CharacterShopCatalog(config, CharacterShopCatalogTests.Units());
        var offer = catalog.Find(970011801)!;
        Assert.Equal(11801, offer.UnitId);
        Assert.Equal(30000000, offer.Price);
        Assert.Equal(1101, offer.PaymentType);
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var app = scope.Factory(b => b.ConfigureTestServices(x => x.AddSingleton(catalog)));
        using var client = app.CreateClient(); var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user_id,1101,0,29999999,NOW()),(@user_id,1002,0,1234,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;", session.Id);
        await Post(protocol, session, prefix, "buy_item", Body(1, offer.Id, "below-30m"), "character_shop_insufficient_currency");
        Assert.Equal(29999999, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", session.Id));
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=30000000 WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", session.Id);
        var purchase = await Post(protocol, session, prefix, "buy_item", Body(1, offer.Id, "exact-30m"));
        var unit = Assert.Single(purchase["user_units"]!.AsArray(), r => r!["unit_id"]!.ToString() == "11801")!;
        Assert.True(unit["skills"]!.AsArray().Count >= 2);
        Assert.Equal(0, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", session.Id));
        Assert.Equal(1234, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1002 AND asset_id=0;", session.Id));
        await Post(protocol, session, prefix, "buy_item", Body(1, offer.Id, "owned-rinne"), "character_shop_already_owned");
        using var rebuilt = scope.Factory(b => b.ConfigureTestServices(x => x.AddSingleton(catalog)));
        using var rebuiltClient = rebuilt.CreateClient(); var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var replay = await Post(rebuiltProtocol, session, prefix, "buy_item", Body(1, offer.Id, "exact-30m"));
        Assert.Contains(replay["user_units"]!.AsArray(), r => r!["unit_id"]!.ToString() == "11801");
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='character_shop' AND source_id=970011801;", session.Id));
        await scope.ExecuteAsync("DELETE FROM player_unit_skills WHERE user_id=@user_id AND unit_id=11801; DELETE FROM player_units WHERE user_id=@user_id AND unit_id=11801;", session.Id);
        await Post(rebuiltProtocol, session, prefix, "buy_item", Body(1, offer.Id, "repeat-rinne"), "character_shop_limit");
    }
}
