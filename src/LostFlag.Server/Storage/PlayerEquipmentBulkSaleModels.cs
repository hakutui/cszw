using LostFlag.Server.Application;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Storage;

public sealed record PlayerEquipmentBulkSaleCommand(long UserId, string AccessToken, string SessionId,
    string DeviceUuid, DateTimeOffset RequestedAtUtc,
    Func<int, EquipmentEconomyItem?> MasterResolver, Func<PlayerEquipmentSaleSettlement, string> ResponseFactory,
    string? OperationId);

public interface IPlayerEquipmentBulkSaleStore
{
    Task<string> PreviewBulkSaleAsync(PlayerEquipmentBulkSaleCommand command, int[] rarities, CancellationToken ct);
    Task<string> SellBulkAsync(PlayerEquipmentBulkSaleCommand command, string token, CancellationToken ct);
}

internal sealed record EquipmentBulkSaleInstance(PlayerEquipmentRecord Equipment, int Rarity, int Price);
internal sealed record EquipmentBulkSaleMaterial(int EquipmentId, int Rarity, int Num, int Price);
internal sealed record EquipmentBulkSaleSnapshot(int[] Rarities, EquipmentBulkSaleInstance[] Equipments,
    EquipmentBulkSaleMaterial[] Materials, int SkippedLocked, int SkippedInUse, int SkippedWarehouse)
{
    public long TotalMaterialNum => Materials.Sum(item => (long)item.Num);
    public long MikujiPoint => Equipments.Sum(item =>
        (long)PlayerEquipmentSalePolicy.MikujiPointForMirror(1, item.Rarity));
    public long TotalCoin => checked(Equipments.Sum(item => (long)item.Price) +
        Materials.Sum(item => checked((long)item.Num * item.Price)));

    public JsonObject Projection(string token) => new()
    {
        ["preview_token"] = token,
        ["lines"] = new JsonArray(Rarities.Select(rarity => (JsonNode)new JsonObject
        {
            ["rarity"] = rarity,
            ["equipment_num"] = Equipments.Count(item => item.Rarity == rarity),
            ["material_num"] = Materials.Where(item => item.Rarity == rarity).Sum(item => (long)item.Num),
            ["ordinary_coin"] = checked(Equipments.Where(item => item.Rarity == rarity).Sum(item => (long)item.Price) +
                Materials.Where(item => item.Rarity == rarity).Sum(item => checked((long)item.Num * item.Price)))
        }).ToArray()),
        ["total_equipment_num"] = Equipments.Length,
        ["total_material_num"] = TotalMaterialNum,
        ["total_ordinary_coin"] = TotalCoin,
        ["total_mikuji_point"] = MikujiPoint,
        ["skipped_locked_num"] = SkippedLocked,
        ["skipped_in_use_num"] = SkippedInUse,
        ["skipped_warehouse_num"] = SkippedWarehouse
    };
}

internal static class EquipmentBulkSalePolicy
{
    public static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(10);
    public static bool ValidRarities(int[] rarities) => rarities.Length is >= 1 and <= 3 &&
        rarities.All(rarity => rarity is >= 1 and <= 3) && rarities.Distinct().Count() == rarities.Length;

    public static EquipmentBulkSaleSnapshot Select(int[] rarities, IReadOnlyList<PlayerEquipmentRecord> equipments,
        IReadOnlyList<PlayerGrowthEquipmentRecord> materials, ISet<int> inUse, Func<int, EquipmentEconomyItem?> resolve)
    {
        var selected = new List<EquipmentBulkSaleInstance>();
        var growth = new List<EquipmentBulkSaleMaterial>();
        int locked = 0, used = 0, warehouse = 0;
        foreach (var equipment in equipments.OrderBy(item => item.AuthId))
        {
            var master = resolve(equipment.EquipmentId);
            if (master is null || !rarities.Contains(master.Rarity) || master.EquipmentType != 1 || master.SaleOrdinaryCoin <= 0)
                continue;
            // Counts are disjoint: warehouse, then locked, then any assignment/runtime use.
            if (equipment.WarehouseId is not null) { warehouse++; continue; }
            if (equipment.Status != PlayerEquipmentLockPolicy.UnlockedStatus) { locked++; continue; }
            if (inUse.Contains(equipment.AuthId)) { used++; continue; }
            selected.Add(new(equipment, master.Rarity, master.SaleOrdinaryCoin));
        }
        foreach (var material in materials.OrderBy(item => item.EquipmentId))
        {
            var master = resolve(material.EquipmentId);
            if (material.Num <= 0 || master is null || !rarities.Contains(master.Rarity) ||
                !PlayerEquipmentSalePolicy.IsSupportedGrowth(new(master.Id, master.EquipmentType, master.SaleOrdinaryCoin))) continue;
            growth.Add(new(material.EquipmentId, master.Rarity, material.Num, master.SaleOrdinaryCoin));
        }
        return new(rarities.Order().ToArray(), selected.ToArray(), growth.ToArray(), locked, used, warehouse);
    }
}
