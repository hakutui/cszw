using LostFlag.Server.Application;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Storage;
using System.Text.Json;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EquipmentBulkSalePolicyTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-21T00:00:00Z");
    private static EquipmentEconomyItem? Master(int id) => id switch
    {
        1 => new(id, 1, 1, 10, 100),
        2 => new(id, 1, 2, 20, 200),
        3 => new(id, 1, 3, 30, 300),
        12001 => new(id, 2, 1, 10, 50),
        33001 => new(id, 3, 3, 30, 150),
        _ => null
    };
    private static PlayerEquipmentRecord Mirror(int authId, int equipmentId = 1, int status = 0, int? warehouse = null) =>
        new(authId, equipmentId, status, 15, 1234, 4, Now, warehouse);

    [Fact]
    public void MixedBulkAwardsPerInstanceAndExcludesMaterialsAndUnavailableMirrors()
    {
        var snapshot = EquipmentBulkSalePolicy.Select([1, 2, 3],
            [Mirror(1), Mirror(2, 2), Mirror(3, 3), Mirror(4, 3, status: 1),
             Mirror(5, 2, warehouse: 1), Mirror(6)],
            [new(12001, 100), new(33001, 100)], new HashSet<int> { 6 }, Master);
        Assert.Equal(13, snapshot.MikujiPoint);
        Assert.Equal(13, snapshot.Projection("token")["total_mikuji_point"]!.GetValue<long>());
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(1, 2, 2)]
    [InlineData(1, 3, 10)]
    [InlineData(1, 0, 0)]
    [InlineData(1, 4, 0)]
    [InlineData(2, 1, 0)]
    [InlineData(2, 2, 0)]
    [InlineData(2, 3, 0)]
    [InlineData(3, 1, 0)]
    [InlineData(3, 2, 0)]
    [InlineData(3, 3, 0)]
    public void MirrorCurrencyExcludesGrowthMaterials(int type, int rarity, int expected) =>
        Assert.Equal(expected, PlayerEquipmentSalePolicy.MikujiPointForMirror(type, rarity));

    [Fact]
    public void BulkIncludesEveryInstanceOverNativeLimitAndUpgradedExtendedState()
    {
        var stock = Enumerable.Range(1, 701).Select(id => Mirror(id)).ToArray();
        var snapshot = EquipmentBulkSalePolicy.Select([1, 2, 3], stock, [], new HashSet<int>(), Master);
        Assert.Equal(701, snapshot.Equipments.Length);
        Assert.Equal(70100, snapshot.TotalCoin);
        Assert.True(PlayerEquipmentSalePolicy.IsSaleableState(stock[0]));
        Assert.Equal(500, PlayerEquipmentSalePolicy.MaximumSelection);
    }

    [Fact]
    public void ExclusionsAreVisibleAndMaterialCountsAreQuantities()
    {
        var snapshot = EquipmentBulkSalePolicy.Select([1, 2, 3],
            [Mirror(1), Mirror(2, status: 1), Mirror(3), Mirror(4, warehouse: 1), Mirror(5, 2)],
            [new(12001, int.MaxValue), new(33001, 21)], new HashSet<int> { 3 }, Master);
        Assert.Equal(2, snapshot.Equipments.Length);
        Assert.Equal(1, snapshot.SkippedLocked);
        Assert.Equal(1, snapshot.SkippedInUse);
        Assert.Equal(1, snapshot.SkippedWarehouse);
        Assert.Equal((long)int.MaxValue + 21, snapshot.TotalMaterialNum);
        Assert.Equal(checked(300L + (long)int.MaxValue * 50 + 21 * 150), snapshot.TotalCoin);
        var body = snapshot.Projection("token");
        Assert.Equal((long)int.MaxValue, body["lines"]![0]!["material_num"]!.GetValue<long>());
        Assert.Equal(21, body["lines"]![2]!["material_num"]!.GetValue<long>());
        Assert.Equal(JsonSerializer.Serialize(snapshot), JsonSerializer.Serialize(
            JsonSerializer.Deserialize<EquipmentBulkSaleSnapshot>(JsonSerializer.Serialize(snapshot))));
    }

    [Theory]
    [InlineData("/api/equipment/bulk_sale")]
    [InlineData("/api0000/equipment/bulk_sale")]
    public void RefreshAndEmptyAreRecoverable(string route)
    {
        Assert.True(MirrorBusinessError.IsRecoverable(route, "equipment_bulk_sale_refresh"));
        Assert.True(MirrorBusinessError.IsRecoverable(route, "equipment_bulk_sale_empty"));
        Assert.False(MirrorBusinessError.IsRecoverable(route, "unauthorized"));
    }

    [Fact]
    public void RaritiesAreBoundedAndUnique()
    {
        Assert.True(EquipmentBulkSalePolicy.ValidRarities([1, 2, 3]));
        Assert.False(EquipmentBulkSalePolicy.ValidRarities([]));
        Assert.False(EquipmentBulkSalePolicy.ValidRarities([1, 1]));
        Assert.False(EquipmentBulkSalePolicy.ValidRarities([4]));
    }

    [Fact]
    public void ExactFrozenSnapshotChangesWithPricesStateAndQuantities()
    {
        var stock = new[] { Mirror(1), Mirror(2, 3) };
        var materials = new[] { new PlayerGrowthEquipmentRecord(12001, 7) };
        string Snapshot(IReadOnlyList<PlayerEquipmentRecord> mirrors, IReadOnlyList<PlayerGrowthEquipmentRecord> growth,
            ISet<int> used, Func<int, EquipmentEconomyItem?> resolve) =>
            JsonSerializer.Serialize(EquipmentBulkSalePolicy.Select([1,3], mirrors, growth, used, resolve));
        var frozen = Snapshot(stock, materials, new HashSet<int>(), Master);
        Assert.NotEqual(frozen, Snapshot([stock[0] with { Level = 16 },stock[1]], materials, new HashSet<int>(), Master));
        Assert.NotEqual(frozen, Snapshot(stock, [new(12001,8)], new HashSet<int>(), Master));
        Assert.NotEqual(frozen, Snapshot(stock, materials, new HashSet<int>{1}, Master));
        Assert.NotEqual(frozen, Snapshot(stock, materials, new HashSet<int>(), id => Master(id) is { } item ?
            item with { SaleOrdinaryCoin = item.SaleOrdinaryCoin + 1 } : null));
        Assert.Single(EquipmentBulkSalePolicy.Select([3], stock, materials, new HashSet<int>(), Master).Equipments);
        Assert.Empty(EquipmentBulkSalePolicy.Select([3], stock, materials, new HashSet<int>(), Master).Materials);
    }
}
