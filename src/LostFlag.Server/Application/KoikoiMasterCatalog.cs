using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Application;

/// <summary>
/// Read-only projection of the Koi-Koi (花札) opponent master tables. The match
/// itself — dealing, yaku scoring and the AI — runs entirely on the client from
/// the Master resource packages, so the server only needs the parts it has to
/// validate or echo back: which (unit, difficulty) pairs exist, whether the
/// opponent is inside its publication window, the unit message ids that
/// <c>/minigamekoikoi/start</c> reports as unlocked, and the customisation item
/// ids each <c>user_item_list</c> bucket is allowed to contain.
/// </summary>
public sealed class KoikoiMasterCatalog
{
    public const string FileName = "koikoi-master-57002-v1.json";
    public const string LedgerId = "lostflag-koikoi-master-57002/v1";
    public const int ExpectedUnitCount = 245;
    public const int ExpectedNpcCount = 735;
    public const int MinDifficulty = 1;
    public const int MaxDifficulty = 3;

    /// <summary>Master/items.item_category for each Koi-Koi customisation bucket.</summary>
    public const int BackgroundCategory = 150;

    public const int BgmCategory = 160;
    public const int VoiceCategory = 170;
    public const int CardFrontCategory = 210;
    public const int CardBackCategory = 211;

    /// <summary>AssortmentTypeID.Item — every customisation item is granted as one.</summary>
    public const int ItemAssortmentType = 2201;

    /// <summary>AssortmentTypeID.MinigamePoint — the Koi-Koi currency.</summary>
    public const int MinigamePointAssortmentType = 6000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly IReadOnlyDictionary<int, KoikoiMasterUnit> unitsById;
    private readonly IReadOnlyDictionary<long, int> itemCategoriesById;

    private KoikoiMasterCatalog(CatalogDocument document)
    {
        Source = document.Source!;
        NpcCount = document.NpcCount;
        Units = new ReadOnlyCollection<KoikoiMasterUnit>(
            document.Units!
                .Select(Snapshot)
                .OrderBy(unit => unit.UnitId)
                .ToArray());
        unitsById = new ReadOnlyDictionary<int, KoikoiMasterUnit>(
            Units.ToDictionary(unit => unit.UnitId));

        var items = document.Items!;
        Backgrounds = Freeze(items.Background);
        Bgms = Freeze(items.Bgm);
        CardFronts = Freeze(items.CardFront);
        CardBacks = Freeze(items.CardBack);
        Voices = Freeze(items.Voice);
        itemCategoriesById = new ReadOnlyDictionary<long, int>(
            Backgrounds.Select(id => (id, category: BackgroundCategory))
                .Concat(Bgms.Select(id => (id, category: BgmCategory)))
                .Concat(CardFronts.Select(id => (id, category: CardFrontCategory)))
                .Concat(CardBacks.Select(id => (id, category: CardBackCategory)))
                .Concat(Voices.Select(id => (id, category: VoiceCategory)))
                .ToDictionary(entry => entry.id, entry => entry.category));

        DefaultAssortmentGroupId = document.DefaultAssortmentGroupId;
        DefaultItems = new ReadOnlyCollection<KoikoiMasterGrant>(
            document.DefaultItems!
                .Select(grant => new KoikoiMasterGrant(
                    grant.AssortmentType, grant.AssetId, grant.Amount))
                .ToArray());
        DefaultBackgroundId = DefaultItemOf(BackgroundCategory);
        DefaultBgmId = DefaultItemOf(BgmCategory);
        DefaultCardFrontId = DefaultItemOf(CardFrontCategory);
        DefaultCardBackId = DefaultItemOf(CardBackCategory);
    }

    public string Source { get; }

    public int NpcCount { get; }

    public IReadOnlyList<KoikoiMasterUnit> Units { get; }

    /// <summary>Item ids each <c>user_item_list</c> bucket may contain.</summary>
    public IReadOnlyList<long> Backgrounds { get; }

    public IReadOnlyList<long> Bgms { get; }

    public IReadOnlyList<long> CardFronts { get; }

    public IReadOnlyList<long> CardBacks { get; }

    /// <summary>
    /// Character voice items. These are owned like any other customisation item
    /// but are not one of the four <c>user_item_list</c> buckets, so they reach
    /// the client through the common <c>user_items</c> inventory instead.
    /// </summary>
    public IReadOnlyList<long> Voices { get; }

    /// <summary>Master assortment group handed out on first entry.</summary>
    public int DefaultAssortmentGroupId { get; }

    public IReadOnlyList<KoikoiMasterGrant> DefaultItems { get; }

    /// <summary>
    /// The four customisation ids <c>user_koikoi_status</c> starts on. They come
    /// from the same assortment group the client hands out, so a fresh account
    /// never renders an empty mat.
    /// </summary>
    public long DefaultBackgroundId { get; }

    public long DefaultBgmId { get; }

    public long DefaultCardFrontId { get; }

    public long DefaultCardBackId { get; }

    public static KoikoiMasterCatalog LoadFromContentRoot(string contentRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, "Content", FileName));
    }

    public static KoikoiMasterCatalog Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var document = JsonSerializer.Deserialize<CatalogDocument>(
            File.ReadAllText(path),
            JsonOptions) ?? throw new InvalidOperationException(
            "The Koi-Koi master ledger is empty.");
        Validate(document);
        return new KoikoiMasterCatalog(document);
    }

    public bool TryGetUnit(int unitId, out KoikoiMasterUnit? unit) =>
        unitsById.TryGetValue(unitId, out unit);

    /// <summary>
    /// True when the opponent exists, offers the requested difficulty and is
    /// inside its publication window.
    /// </summary>
    public bool IsPlayable(int unitId, int difficulty, DateTimeOffset now) =>
        unitsById.TryGetValue(unitId, out var unit) &&
        unit.Difficulties.Contains(difficulty) &&
        unit.IsOpen(now);

    public IReadOnlyList<int> GetUnlockedUnitMessageIds(int unitId) =>
        unitsById.TryGetValue(unitId, out var unit) ? unit.UnitMessageIds : [];

    /// <summary>
    /// Opponents playable right now, ordered by id. Used to seed the unlock
    /// table for accounts that have never opened the mini-game.
    /// </summary>
    public IReadOnlyList<int> GetOpenUnitIds(DateTimeOffset now) =>
        Units.Where(unit => unit.IsOpen(now)).Select(unit => unit.UnitId).ToArray();

    /// <summary>
    /// Master/items.item_category for a Koi-Koi customisation item, or 0 when the
    /// id is not one. Used to reject <c>/minigamekoikoi/setting</c> payloads that
    /// name an item outside the mini-game.
    /// </summary>
    public int GetItemCategory(long itemId) =>
        itemCategoriesById.TryGetValue(itemId, out var category) ? category : 0;

    public bool IsCustomisationItem(long itemId) => itemCategoriesById.ContainsKey(itemId);

    /// <summary>
    /// The character voice item paired with an opponent. Master allocates these
    /// as <c>18000000 + unit_id</c>, one per Koi-Koi unit.
    /// </summary>
    public bool TryGetVoiceItemId(int unitId, out long itemId)
    {
        itemId = 18_000_000L + unitId;
        return itemCategoriesById.TryGetValue(itemId, out var category) &&
            category == VoiceCategory;
    }

    private long DefaultItemOf(int category) => DefaultItems
        .Where(grant => grant.AssortmentType == ItemAssortmentType &&
            itemCategoriesById.TryGetValue(grant.AssetId, out var owned) && owned == category)
        .Select(grant => grant.AssetId)
        .FirstOrDefault();

    private static ReadOnlyCollection<long> Freeze(IReadOnlyList<long>? ids) =>
        new(ids!.Order().ToArray());

    private static void Validate(CatalogDocument document)
    {
        if (!string.Equals(document.LedgerId, LedgerId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(document.Source) ||
            document.Units is null ||
            document.Units.Count != ExpectedUnitCount ||
            document.UnitCount != ExpectedUnitCount ||
            document.NpcCount != ExpectedNpcCount)
        {
            throw new InvalidOperationException(
                "The Koi-Koi master ledger does not match the approved revision.");
        }

        ValidateItems(document);

        var ids = new HashSet<int>();
        foreach (var unit in document.Units)
        {
            if (unit is null || unit.UnitId <= 0 || !ids.Add(unit.UnitId) ||
                unit.Difficulties is null || unit.Difficulties.Count == 0 ||
                unit.Difficulties.Any(difficulty =>
                    difficulty < MinDifficulty || difficulty > MaxDifficulty) ||
                unit.UnitMessageIds is null ||
                unit.UnitMessageIds.Any(messageId => messageId <= 0) ||
                !TryParseMasterTime(unit.PeriodStartTime, out var start) ||
                !TryParseMasterTime(unit.PeriodEndTime, out var end) ||
                start >= end)
            {
                throw new InvalidOperationException(
                    "The Koi-Koi master ledger contains an invalid opponent record.");
            }
        }
    }

    private static void ValidateItems(CatalogDocument document)
    {
        var items = document.Items;
        if (items?.Background is null || items.Bgm is null || items.CardFront is null ||
            items.CardBack is null || items.Voice is null ||
            document.DefaultAssortmentGroupId <= 0 ||
            document.DefaultItems is null || document.DefaultItems.Count == 0)
        {
            throw new InvalidOperationException(
                "The Koi-Koi master ledger is missing its customisation item index.");
        }

        var seen = new HashSet<long>();
        var buckets = new[]
        {
            items.Background, items.Bgm, items.CardFront, items.CardBack, items.Voice
        };
        foreach (var bucket in buckets)
        {
            if (bucket.Count == 0 || bucket.Any(id => id <= 0 || !seen.Add(id)))
            {
                throw new InvalidOperationException(
                    "The Koi-Koi master ledger has an empty or overlapping item bucket.");
            }
        }

        // Master allocates one character voice item per opponent as 18000000 + unit_id.
        // A drift here would silently hand out a voice that belongs to nobody.
        if (items.Voice.Count != ExpectedUnitCount ||
            document.Units!.Any(unit => !seen.Contains(18_000_000L + unit.UnitId)))
        {
            throw new InvalidOperationException(
                "The Koi-Koi master ledger does not pair every opponent with a voice item.");
        }

        foreach (var grant in document.DefaultItems)
        {
            var valid = grant.Amount > 0 && grant.AssortmentType switch
            {
                ItemAssortmentType => seen.Contains(grant.AssetId),
                MinigamePointAssortmentType => grant.AssetId == 0,
                _ => false
            };
            if (!valid)
            {
                throw new InvalidOperationException(
                    "The Koi-Koi master ledger grants an asset the mini-game cannot own.");
            }
        }
    }

    internal static bool TryParseMasterTime(string? value, out DateTimeOffset parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (!DateTime.TryParseExact(
                value,
                "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var naive))
        {
            return false;
        }

        // Koikoi master windows are authored in JST, the same wall clock as every
        // other Master timestamp; treating them as UTC shifted them nine hours.
        parsed = new DateTimeOffset(naive, ProtocolTime.JapanOffset);
        return true;
    }

    private static KoikoiMasterUnit Snapshot(KoikoiMasterUnitDocument document)
    {
        TryParseMasterTime(document.PeriodStartTime, out var start);
        TryParseMasterTime(document.PeriodEndTime, out var end);
        return new KoikoiMasterUnit(
            document.UnitId,
            new ReadOnlyCollection<int>(document.Difficulties!.Order().ToArray()),
            document.IsDuelist != 0,
            document.IsUnlimited != 0,
            document.IsAutoPlayer != 0,
            start,
            end,
            new ReadOnlyCollection<int>(document.UnitMessageIds!.Order().ToArray()));
    }

    private sealed record CatalogDocument(
        string? LedgerId,
        string? Source,
        int UnitCount,
        int NpcCount,
        int DefaultAssortmentGroupId,
        IReadOnlyList<KoikoiMasterGrantDocument>? DefaultItems,
        KoikoiMasterItemDocument? Items,
        IReadOnlyList<KoikoiMasterUnitDocument>? Units);

    private sealed record KoikoiMasterItemDocument(
        IReadOnlyList<long>? Background,
        IReadOnlyList<long>? Bgm,
        IReadOnlyList<long>? CardFront,
        IReadOnlyList<long>? CardBack,
        IReadOnlyList<long>? Voice);

    private sealed record KoikoiMasterGrantDocument(
        int AssortmentId,
        int AssortmentType,
        long AssetId,
        long Amount);

    private sealed record KoikoiMasterUnitDocument(
        int UnitId,
        IReadOnlyList<int>? Difficulties,
        int IsDuelist,
        int IsUnlimited,
        int IsAutoPlayer,
        string? PeriodStartTime,
        string? PeriodEndTime,
        IReadOnlyList<int>? UnitMessageIds);
}

/// <summary>One Master assortment row: what to grant and how much of it.</summary>
public sealed record KoikoiMasterGrant(int AssortmentType, long AssetId, long Amount);

public sealed record KoikoiMasterUnit(
    int UnitId,
    IReadOnlyList<int> Difficulties,
    bool IsDuelist,
    bool IsUnlimited,
    bool IsAutoPlayer,
    DateTimeOffset PeriodStart,
    DateTimeOffset PeriodEnd,
    IReadOnlyList<int> UnitMessageIds)
{
    public bool IsOpen(DateTimeOffset now) => now >= PeriodStart && now <= PeriodEnd;
}
