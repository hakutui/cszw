using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PresentboxCharacterTests
{
    internal static AlphaPlayableUnitCatalog Catalog => AlphaPlayableUnitCatalog.LoadFromContentRoot(
        Path.Combine(Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH") ?? Directory.GetCurrentDirectory(),
            "src", "LostFlag.Server"));

    internal static PresentboxDeliveryCommand Gift(long user, string key, int unitId, DateTimeOffset now) =>
        new(user, key, "reward", 0, 2102, unitId, 1, "角色赠礼", now, null, null);

    [Theory]
    [InlineData(4001)]
    [InlineData(6201)]
    [InlineData(6501)]
    [InlineData(14801)]
    public async Task CharacterGiftUsesNativeIconIdentityAndGrantsInitialSkillsExactlyOnce(int id)
    {
        var players = new InMemoryPlayerStore();
        var player = await players.GetOrCreatePendingAsync(Guid.NewGuid().ToString(), default);
        var assets = new InMemoryBattleSettlementStore();
        var store = new InMemoryPresentboxStore(assets, players: players, units: Catalog);
        var now = PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        var gift = (await store.DeliverAsync(Gift(player.UserId, "role", id, now), default)).Item!;
        Assert.DoesNotContain((await players.GetByUserIdAsync(player.UserId, default))!.Units, unit => unit.UnitId == id);
        var list = PresentboxProtocolProjection.BuildList(
            await store.ListAsync(player.UserId, 0, true, "list", now, default), now, now);
        var listed = Assert.Single(list["user_presents"]!.AsArray())!;
        Assert.Equal("2102", listed["any_type"]!.GetValue<string>());
        Assert.Equal(id.ToString(), listed["any_id"]!.GetValue<string>());
        Assert.Equal("1", listed["any_num"]!.GetValue<string>());
        var command = new PresentboxReceiveCommand(player.UserId, [gift.SlotId], now, now, "claim", "claim");
        var receipts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => store.ReceiveAsync(command, default)));
        var receipt = Assert.Single(receipts, result => result.Status == PresentboxReceiveStatus.Completed);
        Assert.All(receipts, result => Assert.Equal(receipt.ResponseJson, result.ResponseJson));
        var response = JsonNode.Parse(receipt.ResponseJson!)!;
        var row = Assert.Single(response["user_units"]!.AsArray(), unit => unit!["unit_id"]!.GetValue<string>() == id.ToString())!;
        Catalog.TryGetUnit(id, out var definition);
        Assert.Equal(definition!.BasicRank.ToString(), row["unit_rank"]!.GetValue<string>());
        Assert.Equal("1", row["level"]!.GetValue<string>());
        Assert.Equal(definition.BasicRank >= 3 ? 3 : 2, row["skills"]!.AsArray().Count);
        Assert.Empty(response["converted_presents"]!.AsArray());
        Assert.Single((await players.GetByUserIdAsync(player.UserId, default))!.Units, unit => unit.UnitId == id);
        Assert.Equal(0, await store.CountPendingAsync(player.UserId, now, default));
    }

    [Fact]
    public async Task OwnedCharacterGiftPreservesProgressAndMixedCurrencyCreditsOnce()
    {
        var players = new InMemoryPlayerStore();
        var player = await players.GetOrCreatePendingAsync(Guid.NewGuid().ToString(), default);
        var assets = new InMemoryBattleSettlementStore();
        var store = new InMemoryPresentboxStore(assets, players: players, units: Catalog);
        var now = PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        var gift = (await store.DeliverAsync(Gift(player.UserId, "role", 4001, now), default)).Item!;
        await store.ReceiveAsync(new(player.UserId, [gift.SlotId], now, now, "first", "first"), default);
        var before = (await players.GetByUserIdAsync(player.UserId, default))!.Units.Single(unit => unit.UnitId == 4001);
        var duplicate = (await store.DeliverAsync(Gift(player.UserId, "duplicate", 4001, now.AddMinutes(1)), default)).Item!;
        var coin = (await store.DeliverAsync(Gift(player.UserId, "coin", 4001, now.AddMinutes(1)) with
            { AssortmentType = 1002, AssetId = 0, Amount = 70 }, default)).Item!;
        var result = await store.ReceiveAsync(new(player.UserId, [duplicate.SlotId, coin.SlotId], now.AddMinutes(1),
            now.AddMinutes(1), "mixed", "mixed"), default);
        Assert.Equal(before, (await players.GetByUserIdAsync(player.UserId, default))!.Units.Single(unit => unit.UnitId == 4001));
        Assert.Equal(70, (await assets.GetAssetsAsync(player.UserId, default)).FreeCoin);
        Assert.Equal(2, JsonNode.Parse(result.ResponseJson!)!["received_slots"]!.AsArray().Count);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-1, 1)]
    [InlineData(999999, 1)]
    [InlineData(4001, 2)]
    [InlineData(4001, 0)]
    public async Task InvalidCharactersAreRejectedBeforeDelivery(int unitId, int amount)
    {
        var store = new InMemoryPresentboxStore(new InMemoryBattleSettlementStore(), players: new InMemoryPlayerStore(), units: Catalog);
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeliverAsync(
            Gift(123, "invalid", unitId, DateTimeOffset.UtcNow) with { Amount = amount }, default));
        Assert.Equal(0, await store.CountPendingAsync(123, DateTimeOffset.UtcNow, default));
    }

    [Fact]
    public async Task InvalidMixedReceiptRollsBackCharacterSkillsAndLeavesGiftsPending()
    {
        var players = new InMemoryPlayerStore();
        var player = await players.GetOrCreatePendingAsync(Guid.NewGuid().ToString(), default);
        var assets = new InMemoryBattleSettlementStore();
        var store = new InMemoryPresentboxStore(assets, players: players, units: Catalog);
        var now = PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        var role = (await store.DeliverAsync(Gift(player.UserId, "role-failure", 14801, now), default)).Item!;
        var large = (await store.DeliverAsync(Gift(player.UserId, "large", 14801, now) with
            { AssortmentType = 1002, AssetId = 0, Amount = long.MaxValue }, default)).Item!;
        var extra = (await store.DeliverAsync(Gift(player.UserId, "extra", 14801, now) with
            { AssortmentType = 1002, AssetId = 0, Amount = 1 }, default)).Item!;
        await Assert.ThrowsAsync<OverflowException>(() => store.ReceiveAsync(
            new(player.UserId, [role.SlotId, large.SlotId, extra.SlotId], now, now, "failure", "failure"), default));
        Assert.DoesNotContain((await players.GetByUserIdAsync(player.UserId, default))!.Units, unit => unit.UnitId == 14801);
        Assert.DoesNotContain(await assets.GetUnitSkillsAsync(player.UserId, default), skill => skill.UnitId == 14801);
        Assert.Equal(0, (await assets.GetAssetsAsync(player.UserId, default)).FreeCoin);
        Assert.Equal(3, await store.CountPendingAsync(player.UserId, now, default));
    }

    [Fact]
    public async Task InvalidCharacterBatchCannotPartiallyDeliverOrdinaryRewards()
    {
        var store = new InMemoryPresentboxStore(new InMemoryBattleSettlementStore(), players: new InMemoryPlayerStore(), units: Catalog);
        var now = DateTimeOffset.UtcNow;
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeliverBatchAsync(
            [Gift(123, "coin", 4001, now) with { AssortmentType = 1002, AssetId = 0 },
             Gift(123, "invalid", 999999, now)], null, default));
        Assert.Equal(0, await store.CountPendingAsync(123, now, default));
    }

    [Fact]
    public async Task ExpiredAndForeignCharacterGiftsCannotGrantOwnership()
    {
        var players = new InMemoryPlayerStore();
        var player = await players.GetOrCreatePendingAsync(Guid.NewGuid().ToString(), default);
        var store = new InMemoryPresentboxStore(new InMemoryBattleSettlementStore(), players: players, units: Catalog);
        var now = PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        var expired = (await store.DeliverAsync(Gift(player.UserId, "expired", 4001, now.AddDays(-8)), default)).Item!;
        var foreign = (await store.DeliverAsync(Gift(player.UserId + 1, "foreign", 6201, now), default)).Item!;
        var result = await store.ReceiveAsync(new(player.UserId, [expired.SlotId, foreign.SlotId], now, now, "bad", "bad"), default);
        Assert.Empty(JsonNode.Parse(result.ResponseJson!)!["received_slots"]!.AsArray());
        Assert.DoesNotContain((await players.GetByUserIdAsync(player.UserId, default))!.Units, unit => unit.UnitId is 4001 or 6201);
    }
}
