using System.Collections.ObjectModel;
using System.Text.Json;

namespace LostFlag.Server.Storage;

/// <summary>
/// Historical Wiki rows and immutable shared launch-shop configurations.
/// IDs are deliberately local: historical Master shop-offer IDs are absent.
/// </summary>
public static class LaunchEventShopCatalog
{
    public const string FileName = "launch-event-shops-wiki-v1.json";

    // The client resolves the shop-item detail window through
    // ShopPrPrizesDataManager.GetShopPrPrizesData(itemData.id), i.e. by
    // shop_pr_prizes.shop_item_id. The historical Wiki rows did not preserve the
    // original shop-offer IDs, so the local 9000xxx identities have no client
    // Master row; that lookup returns null and GachaDetailEquipmentController
    // .SetData(null) throws NullReferenceException when the player opens 詳細.
    //
    // The recovered Master does still carry the original offer row for the
    // ordinary equipment instances these launch rows hand out, so those offers
    // are rebound to the Master shop_item_id below. Keys are reward_asset_id
    // (equipment id), values are shop_pr_prizes.shop_item_id. The same four
    // identities are the native equipment instances in
    // EventShopPolicy.IsNativeEquipmentInstance.
    private const int EquipmentAssortmentType = 2501;
    private const long UniversalRecruitmentTicketAssetId = 5_000_001;

    private static readonly Lazy<Dictionary<long, int>> EquipmentOffers = new(() =>
        CatalogInput.Read<Dictionary<long, int>>("equipment-shop-links"));
    private static IReadOnlyDictionary<long, int> MasterEquipmentOfferIds => EquipmentOffers.Value;
    private static readonly Lazy<IReadOnlyDictionary<string, EventShopConfig>> Configurations =
        new(LoadConfigurations);
    private static readonly Lazy<IReadOnlySet<long>> FollowupMappedEquipmentAssets =
        new(LoadFollowupMappedEquipmentAssets);

    public static bool IsFollowupMappedEquipmentAsset(long assetId) =>
        FollowupMappedEquipmentAssets.Value.Contains(assetId);

    public static bool IsKnownConfigVersion(string? configVersion) =>
        configVersion is not null && Configurations.Value.ContainsKey(configVersion);

    public static string GetSharedConfigVersion(int eventGroupId) => eventGroupId switch
    {
        1 => EventShopPolicy.LaunchEvent1SharedV2,
        2 => EventShopPolicy.LaunchEvent2SharedV2,
        3 => EventShopPolicy.LaunchEvent3SharedV2,
        4 => EventShopPolicy.LaunchEvent4SharedV2,
        5 => EventShopPolicy.LaunchEvent5SharedV2,
        _ => throw new ArgumentOutOfRangeException(nameof(eventGroupId))
    };

    public static string GetFollowupConfigVersion(int eventGroupId) =>
        EventReleasePolicy.IsFollowupEventGroup(eventGroupId)
            ? $"followup-event-{eventGroupId}-shared-v1"
            : throw new ArgumentOutOfRangeException(nameof(eventGroupId));

    public static bool IsKnownEventGroup(int eventGroupId) =>
        Configurations.Value.Values.Any(config => config.EventGroupId == eventGroupId);

    internal static int? FindOfferGroup(int itemId) => Configurations.Value.Values
        .Where(config => config.Offers.Any(offer => offer.ShopItemId == itemId))
        .Select(config => (int?)config.EventGroupId).Distinct().Take(2).ToArray() is { Length: 1 } groups
            ? groups[0] : null;

    public static EventShopConfig GetConfig(string configVersion) =>
        Configurations.Value.TryGetValue(configVersion, out var config)
            ? config
            : throw new ArgumentOutOfRangeException(nameof(configVersion));

    private static IReadOnlyDictionary<string, EventShopConfig> LoadConfigurations()
    {
        using var stream = typeof(LaunchEventShopCatalog).Assembly.GetManifestResourceStream("LostFlag.LaunchEventShops")
            ?? throw new InvalidDataException("The launch event-shop catalog was not embedded.");
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.GetProperty("schema_version").GetString() != "lostflag-launch-event-shops-wiki/v1")
            throw new InvalidDataException("Unsupported launch event-shop schema.");
        var result = new Dictionary<string, EventShopConfig>(StringComparer.Ordinal);
        foreach (var eventNode in document.RootElement.GetProperty("events").EnumerateArray())
        {
            var eventGroupId = eventNode.GetProperty("event_group_id").GetInt32();
            var configVersion = eventNode.GetProperty("config_version").GetString()
                ?? throw new InvalidDataException("Launch event-shop config version is missing.");
            var offers = eventNode.GetProperty("offers").EnumerateArray()
                .Select((offer, index) => ToOffer(offer, index + 1))
                .ToArray();
            foreach (var offer in offers) ValidateReward(offer);
            if (eventGroupId is < 1 or > 5 ||
                configVersion != $"launch-event-{eventGroupId}-wiki-v1" ||
                offers.Length != (eventGroupId is 4 or 5 ? 33 : 32) ||
                offers.Select(o => o.ShopItemId).Distinct().Count() != offers.Length ||
                offers.Where((o, i) => o.ShopItemId != 9000000 + eventGroupId * 100 + i + 1).Any() ||
                offers.Any(o => o.PriceAmount <= 0 || o.RewardAmount <= 0 || o.RewardAssetId < 0 ||
                    o.RewardAssortmentType is not (1002 or 1101 or 2201 or 2501) ||
                    o.HasAccountLimit && o.AccountLimit <= 0 ||
                    o.AvailableAfterDeploymentStart < TimeSpan.Zero ||
                    o.PrerequisiteShopItemId is int id && !offers.Any(p => p.ShopItemId == id && p.SortNo < o.SortNo && p.HasAccountLimit)))
                throw new InvalidDataException($"Invalid source binding for launch event-shop group {eventGroupId}.");
            if (!result.TryAdd(configVersion, new EventShopConfig(
                    configVersion,
                    EventShopPolicy.EventPointCurrencyType,
                    0,
                    Array.AsReadOnly(offers),
                    eventGroupId)))
            {
                throw new InvalidDataException($"Duplicate launch event-shop config '{configVersion}'.");
            }
        }

        if (result.Count != 5) throw new InvalidDataException("The launch shop catalog must include five events.");

        // Snapshot the validated v1 set before deriving the normalized configs.
        // This avoids enumerating and mutating the same dictionary at once.
        var sourceConfigurations = result.Values.ToArray();
        var template = result[EventShopPolicy.LaunchEvent3WikiV1];
        foreach (var source in sourceConfigurations)
        {
            var shared = source.EventGroupId == 4
                ? source with { ConfigVersion = GetSharedConfigVersion(4) }
                : DeriveSharedConfiguration(template, source);
            if (!result.TryAdd(shared.ConfigVersion, shared))
            {
                throw new InvalidDataException($"Duplicate launch event-shop config '{shared.ConfigVersion}'.");
            }
        }

        var wikiFollowupConfigs = LoadWikiFollowupConfigurations();
        foreach (var eventGroupId in EventReleaseFollowupGroups)
        {
            if (!wikiFollowupConfigs.TryGetValue(eventGroupId, out var wikiConfig))
                throw new InvalidDataException($"Missing exact shop mapping for ordinary activity {eventGroupId}.");
            result.Add(wikiConfig.ConfigVersion, wikiConfig);
        }

        var rebound = result.ToDictionary(
            pair => pair.Key,
            pair => EventPtShopSupplements.Apply(BindMasterOfferIds(NormalizeRecruitmentTickets(EnsureContractKaiOffer(pair.Value)))),
            StringComparer.Ordinal);
        return new ReadOnlyDictionary<string, EventShopConfig>(rebound);
    }

    private static EventShopConfig EnsureContractKaiOffer(EventShopConfig config)
    {
        // Keep the historical Wiki snapshots and existing offer identities intact.
        // Current deployments apply the economy's x10 stock rule to this base limit.
        if (config.ConfigVersion.EndsWith("-wiki-v1", StringComparison.Ordinal) ||
            config.Offers.Any(offer => offer.RewardAssortmentType == 2201 && offer.RewardAssetId == 4_001_603))
            return config;

        var offer = new EventShopOffer(
            ShopItemId: checked(99_000_000 + config.EventGroupId * 100 + 99),
            Name: "契约的代价：界×1",
            Description: "用于角色契约的代价。活动积分兑换。",
            SortNo: config.Offers.Max(item => item.SortNo) + 1,
            ImagePath: "Item/04001603/itm04001603.png",
            RewardAssortmentType: 2201,
            RewardAssetId: 4_001_603,
            RewardAmount: 1,
            PriceAssortmentType: EventShopPolicy.LocalEventPointLedgerAssortmentType,
            PriceAssetId: 0,
            PriceAmount: 3_000,
            AccountLimit: 1);
        ValidateReward(offer);
        if (config.Offers.Any(item => item.ShopItemId == offer.ShopItemId))
            throw new InvalidDataException($"Contract Kai offer ID collides for event group {config.EventGroupId}.");
        return config with { Offers = Array.AsReadOnly(config.Offers.Append(offer).ToArray()) };
    }

    private static EventShopConfig NormalizeRecruitmentTickets(EventShopConfig config) => config with
    {
        Offers = Array.AsReadOnly(config.Offers.Select(offer =>
            offer.RewardAssortmentType == 2201 &&
                (offer.RewardAssetId == UniversalRecruitmentTicketAssetId || IsPoolRecruitmentTicket(offer.RewardAssetId))
                ? offer with { RewardAssetId = UniversalRecruitmentTicketAssetId,
                    ImagePath = "Item/05000001/itm05000001.png", Name = "通用招募券",
                    Description = "可用于任意招募池的招募券。" }
                : offer).ToArray())
    };

    private static IReadOnlyDictionary<int, EventShopConfig> LoadWikiFollowupConfigurations()
    {
        using var stream = typeof(LaunchEventShopCatalog).Assembly
            .GetManifestResourceStream("LostFlag.FollowupEventShops")
            ?? throw new InvalidDataException("The follow-up Wiki shop mapping was not embedded.");
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.GetProperty("schema_version").GetString() !=
            "lostflag-followup-event-shop-mapping/v1")
        {
            throw new InvalidDataException("Unsupported follow-up Wiki shop mapping schema.");
        }

        var result = new Dictionary<int, EventShopConfig>();
        foreach (var eventNode in document.RootElement.GetProperty("events").EnumerateArray())
        {
            var eventGroupId = eventNode.GetProperty("event_group_id").GetInt32();
            if (!EventReleasePolicy.IsFollowupEventGroup(eventGroupId))
            {
                continue;
            }

            var offers = new List<EventShopOffer>();
            foreach (var table in eventNode.GetProperty("tables").EnumerateArray())
            foreach (var row in table.GetProperty("rows").EnumerateArray())
            {
                if (row.TryGetProperty("executable", out var executable) && !executable.GetBoolean())
                {
                    if (row.GetProperty("resolution_status").GetString() != "excluded_wiki_template")
                        throw new InvalidDataException("Unapproved shop-row exclusion.");
                    continue;
                }
                if (!row.TryGetProperty("asset_id", out var asset) ||
                    asset.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ||
                    !row.TryGetProperty("assortment_type", out var type) ||
                    type.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    throw new InvalidDataException($"Unresolved shop row in ordinary activity {eventGroupId}.");
                }

                var sortNo = offers.Count + 1;
                var shopItemId = row.GetProperty("shop_item_id").GetInt32();
                var wikiName = row.GetProperty("wiki_name").GetString() ?? string.Empty;
                var rewardAssetId = asset.GetInt64();
                if (type.GetInt32() == 2201 &&
                    (wikiName.Contains("結糸", StringComparison.Ordinal) ||
                     wikiName.Contains("招募", StringComparison.Ordinal) ||
                     wikiName.Contains("召集", StringComparison.Ordinal)))
                {
                    rewardAssetId = UniversalRecruitmentTicketAssetId;
                }
                var accountLimit = row.TryGetProperty("stock", out var stock) &&
                    stock.ValueKind != JsonValueKind.Null ? stock.GetInt32() : 0;
                var unlimited = row.TryGetProperty("unlimited_stock", out var unlimitedNode) &&
                    unlimitedNode.GetBoolean();
                int? prerequisite = row.GetProperty("prerequisite_shop_item_id").ValueKind == JsonValueKind.Null
                    ? null : row.GetProperty("prerequisite_shop_item_id").GetInt32();
                var offer = new EventShopOffer(
                    shopItemId,
                    wikiName,
                    row.GetProperty("wiki_description").GetString() ?? string.Empty,
                    sortNo,
                    ResolveImagePath(
                        row.GetProperty("image_path").GetString(),
                        type.GetInt32(),
                        rewardAssetId),
                    type.GetInt32(),
                    rewardAssetId,
                    row.GetProperty("reward_amount").GetInt64(),
                    EventShopPolicy.LocalEventPointLedgerAssortmentType,
                    0,
                    row.GetProperty("event_point_price").GetInt64(),
                    accountLimit,
                    unlimited,
                    prerequisite,
                    TimeSpan.FromSeconds(row.GetProperty("available_after_seconds").GetInt64()),
                    ResetsDaily: row.GetProperty("stock_reset").GetString() == "daily",
                    StockResetsAfter: row.GetProperty("stock_reset_after_seconds").ValueKind == JsonValueKind.Null
                        ? null : TimeSpan.FromSeconds(row.GetProperty("stock_reset_after_seconds").GetInt64()));
                if (offer.RewardAssortmentType == 2501 && offer.RewardAssetId == 21018)
                    offer = offer with { Description = offer.Description + "\n兑换获得等级 1、未突破的灯幻镜，第二特性需突破解锁；详情为特性说明。" };
                ValidateReward(offer);
                offers.Add(offer);
            }

            if (offers.Count == 0)
            {
                throw new InvalidDataException(
                    $"Wiki shop mapping has no executable rows for follow-up group {eventGroupId}.");
            }
            if (offers.Select(o => o.ShopItemId).Distinct().Count() != offers.Count || offers.Any(o =>
                    o.PriceAmount <= 0 || o.HasAccountLimit && o.AccountLimit <= 0 ||
                    o.PrerequisiteShopItemId is int id && !offers.Any(p => p.ShopItemId == id && p.HasAccountLimit)))
                throw new InvalidDataException($"Invalid shop offer closure for activity {eventGroupId}.");

            var configVersion = GetFollowupConfigVersion(eventGroupId);
            result.Add(eventGroupId, new EventShopConfig(
                configVersion,
                EventShopPolicy.EventPointCurrencyType,
                0,
                Array.AsReadOnly(offers.ToArray()),
                eventGroupId));
        }

        return new ReadOnlyDictionary<int, EventShopConfig>(result);
    }

    private static IReadOnlySet<long> LoadFollowupMappedEquipmentAssets()
    {
        using var stream = typeof(LaunchEventShopCatalog).Assembly
            .GetManifestResourceStream("LostFlag.FollowupEventShops")
            ?? throw new InvalidDataException("The follow-up Wiki shop mapping was not embedded.");
        using var document = JsonDocument.Parse(stream);
        var assets = new HashSet<long>();
        foreach (var eventNode in document.RootElement.GetProperty("events").EnumerateArray())
        foreach (var table in eventNode.GetProperty("tables").EnumerateArray())
        foreach (var row in table.GetProperty("rows").EnumerateArray())
        {
            if (row.TryGetProperty("assortment_type", out var type) &&
                type.ValueKind != JsonValueKind.Null && type.GetInt32() == EquipmentAssortmentType &&
                row.TryGetProperty("asset_id", out var asset) &&
                asset.ValueKind != JsonValueKind.Null &&
                asset.GetInt64() is not (12_001 or 22_001 or 32_001 or 13_001 or 23_001 or 33_001))
            {
                assets.Add(asset.GetInt64());
            }
        }

        return assets;
    }

    private static readonly int[] EventReleaseFollowupGroups = CatalogInput.Read<int[]>("event-shop-groups");

    private static bool IsPoolRecruitmentTicket(long assetId) =>
        assetId is >= 5_000_004 and <= 5_000_009;

    internal static void ValidateReward(EventShopOffer offer)
    {
        if (offer.RewardAmount <= 0 ||
            !EventShopPolicy.IsNativeEquipmentInstance(offer.RewardAssortmentType, offer.RewardAssetId) &&
            !PlayerAssetPolicy.IsSupported(offer.RewardAssortmentType, offer.RewardAssetId))
        {
            throw new InvalidDataException(
                $"Unsupported event-shop reward {offer.RewardAssortmentType}/{offer.RewardAssetId} for offer {offer.ShopItemId}.");
        }
    }

    // Rebinds the local 9000xxx offer identities of the equipment rewards to the
    // original Master shop_item_id so the client's detail window can resolve a
    // shop_pr_prizes row. Purchase limits, prerequisites, orders and ledgers all
    // key off EventShopOffer.ShopItemId, so the rebinding is applied to every
    // config (the Wiki v1 rows and the derived shared rows) before anything can
    // observe an offer identity.
    private static EventShopConfig BindMasterOfferIds(EventShopConfig config)
    {
        if (config.EventGroupId > 5) return config;
        var rebinding = config.Offers
            .Where(offer => offer.RewardAssortmentType == EquipmentAssortmentType &&
                MasterEquipmentOfferIds.ContainsKey(offer.RewardAssetId))
            .ToDictionary(
                offer => offer.ShopItemId,
                offer => MasterEquipmentOfferIds[offer.RewardAssetId]);

        if (rebinding.Count == 0)
        {
            return config;
        }

        var offers = config.Offers.Select(offer => offer with
        {
            ShopItemId = rebinding.GetValueOrDefault(offer.ShopItemId, offer.ShopItemId),
            PrerequisiteShopItemId = offer.PrerequisiteShopItemId is int prerequisite
                ? rebinding.GetValueOrDefault(prerequisite, prerequisite)
                : null
        }).ToArray();

        if (offers.Select(offer => offer.ShopItemId).Distinct().Count() != offers.Length)
        {
            throw new InvalidDataException(
                $"Master shop-offer rebinding collides for launch event-shop group {config.EventGroupId}.");
        }

        return config with { Offers = Array.AsReadOnly(offers) };
    }

    private static EventShopConfig DeriveSharedConfiguration(EventShopConfig template, EventShopConfig source)
    {
        var sourceOffers = source.Offers.ToDictionary(offer => offer.ShopItemId);
        var templateToTargetIds = template.Offers.ToDictionary(
            offer => offer.ShopItemId,
            offer => GetSharedShopItemId(source.EventGroupId, offer.SortNo));
        var offers = template.Offers.Select(templateOffer =>
        {
            var targetShopItemId = templateToTargetIds[templateOffer.ShopItemId];
            var sourceRow = GetSourceRowForSharedTemplateRow(source.EventGroupId, templateOffer.SortNo);
            var sourceOffer = sourceRow is int row
                ? sourceOffers[GetSourceShopItemId(source.EventGroupId, row)]
                : null;

            return templateOffer with
            {
                ShopItemId = targetShopItemId,
                Name = sourceOffer?.Name ?? templateOffer.Name,
                Description = templateOffer.Description,
                ImagePath = sourceOffer?.ImagePath ?? templateOffer.ImagePath,
                RewardAssortmentType = sourceOffer?.RewardAssortmentType ?? templateOffer.RewardAssortmentType,
                RewardAssetId = sourceOffer?.RewardAssetId ?? templateOffer.RewardAssetId,
                PrerequisiteShopItemId = templateOffer.PrerequisiteShopItemId is int prerequisiteId
                    ? templateToTargetIds[prerequisiteId]
                    : null
            };
        }).ToArray();

        if (offers.Length != template.Offers.Count ||
            offers.Select(offer => offer.ShopItemId).Distinct().Count() != offers.Length)
        {
            throw new InvalidDataException($"Invalid shared launch event-shop bindings for group {source.EventGroupId}.");
        }

        return new EventShopConfig(
            GetSharedConfigVersion(source.EventGroupId),
            template.CurrencyType,
            template.InitialCurrencyBalance,
            Array.AsReadOnly(offers),
            source.EventGroupId);
    }

    private static int GetSharedShopItemId(int eventGroupId, int templateRow) =>
        eventGroupId is 1 or 2 && templateRow == 24
            ? 9_000_000 + eventGroupId * 100 + 90
            : GetSourceShopItemId(eventGroupId, GetSourceRowForSharedTemplateRow(eventGroupId, templateRow)
                ?? throw new InvalidDataException($"Missing shared launch event-shop row {templateRow}."));

    private static int? GetSourceRowForSharedTemplateRow(int eventGroupId, int templateRow) => eventGroupId switch
    {
        1 or 2 when templateRow is >= 11 and <= 23 => templateRow + 1,
        1 or 2 when templateRow == 24 => null,
        5 when templateRow >= 11 => templateRow + 1,
        1 or 2 or 3 or 5 => templateRow,
        _ => throw new ArgumentOutOfRangeException(nameof(eventGroupId))
    };

    private static int GetSourceShopItemId(int eventGroupId, int sourceRow) =>
        9_000_000 + eventGroupId * 100 + sourceRow;

    private static EventShopOffer ToOffer(JsonElement node, int sortNo)
    {
        var availability = node.GetProperty("availability");
        var kind = availability.GetProperty("kind").GetString();
        var unavailable = kind == "unavailable_evidence_gap"
            ? availability.GetProperty("unavailable_reason").GetString()
            : null;
        var afterSeconds = availability.GetProperty("after_deployment_start_seconds");
        var stock = node.GetProperty("stock");
        return new EventShopOffer(
            node.GetProperty("shop_item_id").GetInt32(),
            node.GetProperty("name").GetString() ?? string.Empty,
            node.GetProperty("description").GetString() ?? string.Empty,
            sortNo,
            ResolveImagePath(
                node.GetProperty("image_path").GetString(),
                node.GetProperty("reward_assortment_type").GetInt32(),
                node.GetProperty("reward_asset_id").GetInt64()),
            node.GetProperty("reward_assortment_type").GetInt32(),
            node.GetProperty("reward_asset_id").GetInt64(),
            node.GetProperty("reward_amount").GetInt64(),
            EventShopPolicy.LocalEventPointLedgerAssortmentType,
            0,
            node.GetProperty("event_point_price").GetInt64(),
            stock.ValueKind == JsonValueKind.Null ? 0 : stock.GetInt32(),
            node.GetProperty("unlimited_stock").GetBoolean(),
            node.GetProperty("tier_prerequisite_shop_item_id").ValueKind == JsonValueKind.Null
                ? null
                : node.GetProperty("tier_prerequisite_shop_item_id").GetInt32(),
            afterSeconds.ValueKind == JsonValueKind.Null
                ? null
                : TimeSpan.FromSeconds(afterSeconds.GetInt64()),
            unavailable);
    }

    // Historical shop rows did not preserve the presentation path, but the
    // reward IDs are exact local Master identities. Reconstruct the Master
    // items.icon_image_path shape from those identities so catalog views and
    // ledgers keep a non-empty presentation hint.
    //
    // This value is NOT what the client loads. Item bundles only carry the
    // size-suffixed sprites (itm<id>_m.png / itm<id>_s.png), so the size-less
    // shape below cannot be resolved by CommonRewardIconBase.SetupImage and
    // would render a blank white square. ShopImagePathPolicy.ForWire blanks
    // it on the wire so the client falls back to its native GetSprite() path
    // derived from sale_any_type / sale_any_id.
    private static string ResolveImagePath(string? sourcePath, int assortmentType, long assetId)
    {
        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            return sourcePath;
        }

        if (assetId <= 0)
        {
            return string.Empty;
        }

        return assortmentType == 2501
            ? $"Equipment/{assetId:D6}/equ{assetId:D6}.png"
            : $"Item/{assetId:D8}/itm{assetId:D8}.png";
    }

}
