using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;

namespace LostFlag.Server.Application;

/// <summary>Immutable native entry facts for the twenty recovered ruin key exchanges.</summary>
internal sealed class RuinKeyExchangeEntryCatalog
{
    public const string ResourceName = "LostFlag.RuinKeyExchangeEntries";
    public const string Revision = "lf-ruin-key-exchange-entries-native-v2";
    public const int ExpectedCount = 20;

    private readonly IReadOnlyDictionary<int, RuinKeyExchangeEntry> byTopGroup;

    private RuinKeyExchangeEntryCatalog(RuinKeyExchangeEntry[] entries)
    {
        Entries = Array.AsReadOnly(entries);
        byTopGroup = new ReadOnlyDictionary<int, RuinKeyExchangeEntry>(
            entries.ToDictionary(entry => entry.EventTopGroupId));
    }

    public IReadOnlyList<RuinKeyExchangeEntry> Entries { get; }

    public RuinKeyExchangeEntry? FindByTopGroup(int eventTopGroupId) =>
        byTopGroup.GetValueOrDefault(eventTopGroupId);

    public static RuinKeyExchangeEntryCatalog LoadEmbedded()
    {
        using var stream = typeof(RuinKeyExchangeEntryCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The ruin key exchange entry catalog is missing from the assembly.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Load(buffer.ToArray());
    }

    internal static RuinKeyExchangeEntryCatalog Load(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.GetProperty("revision").GetString() != Revision ||
                root.GetProperty("catalogState").GetString() != "immutable_static_evidence_only")
                throw InvalidCatalog();
            var publication = root.GetProperty("publication");
            if (publication.GetProperty("published").GetBoolean() ||
                publication.GetProperty("storiesPublished").GetBoolean() ||
                publication.GetProperty("battlesPublished").GetBoolean())
                throw InvalidCatalog();

            var expectedGroups = new RuinKeyShopCatalog().Offers.Select(offer => offer.EventGroupId).ToArray();
            var declaredGroups = root.GetProperty("expectedEventGroupIds").EnumerateArray()
                .Select(value => value.GetInt32()).ToArray();
            var rows = root.GetProperty("entries").EnumerateArray().ToArray();
            if (expectedGroups.Length != ExpectedCount || rows.Length != ExpectedCount ||
                !declaredGroups.SequenceEqual(expectedGroups))
                throw InvalidCatalog();

            var entries = rows.Select(row => new RuinKeyExchangeEntry(
                row.GetProperty("eventGroupId").GetInt32(), row.GetProperty("eventId").GetInt32(),
                row.GetProperty("eventTopGroupId").GetInt32(), row.GetProperty("chapterId").GetInt32(),
                row.GetProperty("backgroundImagePath").GetString()!, row.GetProperty("bgmPath").GetString()!))
                .ToArray();
            if (!entries.Select(entry => entry.EventGroupId).SequenceEqual(expectedGroups))
                throw InvalidCatalog();
            for (var index = 0; index < entries.Length; index++)
            {
                var entry = entries[index];
                var row = rows[index];
                // Native groups 66 and 74 have no chapter; their specialized layouts use zero.
                var specializedLayout = entry.EventGroupId is 66 or 74;
                if (entry.EventGroupId <= 0 || entry.EventId != entry.EventGroupId * 10 + 1 ||
                    entry.EventTopGroupId != entry.EventGroupId * 100 + 1 ||
                    (specializedLayout ? entry.ChapterId != 0 : entry.ChapterId <= 0) ||
                    string.IsNullOrWhiteSpace(entry.BackgroundImagePath) ||
                    !int.TryParse(entry.BgmPath, NumberStyles.None, CultureInfo.InvariantCulture, out var bgmId) || bgmId <= 0 ||
                    row.GetProperty("shopCategoryId").GetInt32() != 5000 + entry.EventGroupId ||
                    row.GetProperty("eventType").GetInt32() != (specializedLayout ? 20 : 10) ||
                    row.GetProperty("layoutType").GetInt32() != (specializedLayout ? 20 : 10))
                    throw InvalidCatalog();
                var nativeIds = row.GetProperty("nativeEventIds").EnumerateArray().Select(value => value.GetInt32());
                int[] expectedNativeIds = specializedLayout ? [entry.EventId, entry.EventId + 1] : [entry.EventId];
                var switching = row.GetProperty("eventTopSwitching");
                if (!nativeIds.SequenceEqual(expectedNativeIds) ||
                    switching.GetProperty("bg_image_path").GetString() != entry.BackgroundImagePath ||
                    switching.GetProperty("bgm_path").GetString() != entry.BgmPath ||
                    switching.GetProperty("chapter_id").GetString() != entry.ChapterId.ToString(CultureInfo.InvariantCulture))
                    throw InvalidCatalog();
            }
            return new RuinKeyExchangeEntryCatalog(entries);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new InvalidOperationException("The ruin key exchange entry catalog failed its native schema validation.", exception);
        }
    }

    private static InvalidOperationException InvalidCatalog() =>
        new("The ruin key exchange entry catalog does not match the verified native entries.");
}

internal sealed record RuinKeyExchangeEntry(
    int EventGroupId, int EventId, int EventTopGroupId, int ChapterId,
    string BackgroundImagePath, string BgmPath);
