using System.Text.Json;
using LostFlag.Server.Resources;

namespace LostFlag.Server.Application;

/// <summary>
/// Projects the verified static equipment Master snapshot for operations use.
/// It intentionally does not represent player-owned equipment.
/// </summary>
public sealed class EquipmentCatalogService
{
    private readonly ResourceCatalog resources;
    private readonly Lazy<EquipmentCatalogDocument> catalog;

    public EquipmentCatalogService(
        IHostEnvironment environment,
        ResourceCatalog resources)
    {
        this.resources = resources;
        var path = Path.Combine(
            environment.ContentRootPath,
            "Content",
            "equipment-catalog-57701.json");
        catalog = new Lazy<EquipmentCatalogDocument>(
            () => LoadCatalog(path),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public EquipmentCatalogProjection GetProjection()
    {
        var document = catalog.Value;
        var availablePackages = resources.GetAvailablePackages()
            .Select(package => package.FileName)
            .ToHashSet(StringComparer.Ordinal);

        var items = document.Equipments
            .OrderBy(item => item.SortNo)
            .ThenBy(item => item.Id)
            .Select(item => new EquipmentCatalogItem(
                item.Id,
                item.Name,
                item.Description,
                item.ImagePath,
                item.ArtistName,
                item.EquipmentType,
                item.Rarity,
                item.SortNo,
                item.ExpAsMaterial,
                item.SaleOrdinaryCoin,
                item.BasicMaxHp,
                item.BasicAttack,
                item.GrowthMaxHp,
                item.GrowthAttack,
                item.SkillIds,
                $"Equipment_{item.Id:D6}",
                availablePackages.Contains($"Equipment_{item.Id:D6}")))
            .ToArray();

        return new EquipmentCatalogProjection(
            document.FormatVersion,
            document.MasterVersion,
            document.Source,
            resources.SnapshotLoaded,
            resources.ContentHashesVerified,
            items);
    }

    public string? FindName(int equipmentId) => catalog.Value.Equipments.SingleOrDefault(x=>x.Id==equipmentId)?.Name;

    public EquipmentEconomyItem? FindEconomyItem(int equipmentId)
    {
        var item = catalog.Value.Equipments.SingleOrDefault(candidate => candidate.Id == equipmentId);
        return item is null
            ? null
            : new EquipmentEconomyItem(
                item.Id,
                item.EquipmentType,
                item.Rarity,
                item.ExpAsMaterial,
                item.SaleOrdinaryCoin);
    }

    public EquipmentBattleMasterItem? FindBattleMasterItem(int equipmentId)
    {
        var document = catalog.Value;
        var item = document.Equipments.SingleOrDefault(candidate => candidate.Id == equipmentId);
        return item is null
            ? null
            : new EquipmentBattleMasterItem(
                item.Id,
                document.MasterVersion,
                item.BasicMaxHp,
                item.BasicAttack,
                item.GrowthMaxHp,
                item.GrowthAttack,
                item.SkillIds.ToArray());
    }

    private static EquipmentCatalogDocument LoadCatalog(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<EquipmentCatalogDocument>(
                   stream,
                   new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new InvalidOperationException("The equipment catalog is empty.");
    }

    private sealed record EquipmentCatalogDocument(
        int FormatVersion,
        string MasterVersion,
        string Source,
        IReadOnlyList<EquipmentCatalogMasterItem> Equipments);

    private sealed record EquipmentCatalogMasterItem(
        int Id,
        string Name,
        string Description,
        string ImagePath,
        string ArtistName,
        int EquipmentType,
        int Rarity,
        int SortNo,
        int ExpAsMaterial,
        int SaleOrdinaryCoin,
        int BasicMaxHp,
        int BasicAttack,
        int GrowthMaxHp,
        int GrowthAttack,
        IReadOnlyList<long> SkillIds);
}

public sealed record EquipmentCatalogProjection(
    int FormatVersion,
    string MasterVersion,
    string Source,
    bool SnapshotLoaded,
    bool ContentHashesVerified,
    IReadOnlyList<EquipmentCatalogItem> Items);

public sealed record EquipmentCatalogItem(
    int Id,
    string Name,
    string Description,
    string ImagePath,
    string ArtistName,
    int EquipmentType,
    int Rarity,
    int SortNo,
    int ExpAsMaterial,
    int SaleOrdinaryCoin,
    int BasicMaxHp,
    int BasicAttack,
    int GrowthMaxHp,
    int GrowthAttack,
    IReadOnlyList<long> SkillIds,
    string ResourcePackage,
    bool ResourceAvailable);

public sealed record EquipmentEconomyItem(
    int Id,
    int EquipmentType,
    int Rarity,
    int ExpAsMaterial,
    int SaleOrdinaryCoin);

public sealed record EquipmentBattleMasterItem(
    int EquipmentId,
    string MasterRevision,
    int BasicMaxHp,
    int BasicAttack,
    int GrowthMaxHp,
    int GrowthAttack,
    IReadOnlyList<long> SkillIds);
