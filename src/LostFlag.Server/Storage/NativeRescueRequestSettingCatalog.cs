using System.Text.Json;

namespace LostFlag.Server.Storage;

internal sealed class NativeRescueRequestSettingCatalog
{
    internal static NativeRescueRequestSettingCatalog Instance { get; } = Load();
    internal static NativeRescueRequestSettingCatalog CompatibilityInstance { get; } = LoadCompatibility();
    internal static NativeRescueRequestSettingCatalog RuinCompatibilityInstance { get; } = LoadRuinCompatibility();
    private readonly IReadOnlyDictionary<int, NativeRescueRequestSetting> byId;
    internal IReadOnlyList<NativeRescueRequestSetting> Settings { get; }

    private NativeRescueRequestSettingCatalog(Document document, bool validateNative = true)
    {
        Settings = document.Settings;
        byId = Settings.ToDictionary(row => row.Id);
        if (validateNative && (document.Revision != "native-rescue-request-settings-57601-v1" || Settings.Count != 326 ||
            Settings.Count(row => row.BattleCategory == 1) != 146 || Settings.Count(row => row.BattleCategory == 3) != 180 ||
            Settings.Any(row => row.Id <= 0 || row.EventId <= 0 || row.BattleId <= 0 ||
                row.BattleCategory is not (1 or 3) || row.LevelMin < 0 || row.LevelMax < row.LevelMin || row.RequestLimitCount is < 0 or > 1 ||
                row.BattleCategory == 1 && (row.LevelMin != 0 || row.LevelMax != 0))))
            throw new InvalidDataException("Native rescue request settings differ from Master 57601.");
    }

    internal bool TryGet(int id, out NativeRescueRequestSetting? setting) => byId.TryGetValue(id, out setting);

    // The current Ruin Master projects activity IDs while rescue settings retain
    // their original event IDs. Resolve only the approved same-ruin projection.
    internal int ResolveRuinDiscoveryEventId(int eventId)
    {
        var events = PublishedSettings(false, includeRuin: true)
            .Where(row => row.BattleCategory == 3 && row.BattleId is >= 101 and <= 122 &&
                eventId == 9_000_001 + row.BattleId * 10)
            .Select(row => row.EventId).Distinct().ToArray();
        return events.Length == 1 ? events[0] : eventId;
    }

    internal bool TryResolveTarget(
        int battleCategory, int battleId, int battleLevel,
        out NativeRescueRequestSetting? setting)
    {
        var matches = Settings.Where(row =>
                row.BattleCategory == battleCategory &&
                row.BattleId == battleId &&
                (row.BattleCategory == 1 ||
                 battleLevel >= row.LevelMin && battleLevel <= row.LevelMax))
            .ToArray();
        setting = matches.Length == 1 ? matches[0] : null;
        return setting is not null;
    }

    internal IEnumerable<NativeRescueRequestSetting> PublishedSettings(bool includeCompatibility, bool includeRuin = false) =>
        (includeCompatibility ? Settings.Concat(CompatibilityInstance.Settings) : Settings)
            .Concat(includeRuin ? RuinCompatibilityInstance.Settings : []);

    internal bool TryGetPublished(bool includeCompatibility, int id, out NativeRescueRequestSetting? setting, bool includeRuin = false)
    {
        if (byId.TryGetValue(id, out setting)) return true;
        if (includeCompatibility && CompatibilityInstance.byId.TryGetValue(id, out setting)) return true;
        return includeRuin && RuinCompatibilityInstance.byId.TryGetValue(id, out setting);
    }

    internal bool TryResolvePublishedTarget(bool includeCompatibility, int battleCategory, int battleId, int battleLevel,
        out NativeRescueRequestSetting? setting, bool includeRuin = false)
    {
        var matches = PublishedSettings(includeCompatibility, includeRuin).Where(row =>
                row.BattleCategory == battleCategory &&
                row.BattleId == battleId &&
                (row.BattleCategory == 1 ||
                 battleLevel >= row.LevelMin && battleLevel <= row.LevelMax))
            .ToArray();
        setting = matches.Length == 1 ? matches[0] : null;
        return setting is not null;
    }

    private static NativeRescueRequestSettingCatalog Load()
    {
        using var stream = typeof(NativeRescueRequestSettingCatalog).Assembly.GetManifestResourceStream("LostFlag.NativeRescueRequestSettings")
            ?? throw new InvalidDataException("Native rescue request settings are missing.");
        return new(JsonSerializer.Deserialize<Document>(stream)
            ?? throw new InvalidDataException("Native rescue request settings are empty."));
    }

    private static NativeRescueRequestSettingCatalog LoadCompatibility()
    {
        using var stream = typeof(NativeRescueRequestSettingCatalog).Assembly.GetManifestResourceStream("LostFlag.LocalRescueRequestSettings")
            ?? throw new InvalidDataException("Local rescue request settings are missing.");
        var document = JsonSerializer.Deserialize<Document>(stream)
            ?? throw new InvalidDataException("Local rescue request settings are empty.");
        var catalog = new NativeRescueRequestSettingCatalog(document, validateNative: false);
        if (document.Revision != "local-rescue-request-settings-event-v2" ||
            catalog.Settings.Count != 182 || catalog.Settings.Select(row => row.BattleId).Distinct().Count() != 182 ||
            catalog.Settings.Any(row =>
                row.Id != 90_000_000 + row.BattleId || row.EventId <= 0 ||
                row.BattleCategory != 1 || row.BattleId <= 0 || row.LevelMin != 0 || row.LevelMax != 0 ||
                row.RequestLimitCount != 0))
            throw new InvalidDataException("Local rescue request settings differ from the approved activity compatibility map.");
        return catalog;
    }

    private static NativeRescueRequestSettingCatalog LoadRuinCompatibility()
    {
        using var stream = typeof(NativeRescueRequestSettingCatalog).Assembly.GetManifestResourceStream(
            "LostFlag.LocalRuinRescueRequestSettings")
            ?? throw new InvalidDataException("Local ruin rescue request settings are missing.");
        var document = JsonSerializer.Deserialize<Document>(stream)
            ?? throw new InvalidDataException("Local ruin rescue request settings are empty.");
        var catalog = new NativeRescueRequestSettingCatalog(document, validateNative: false);
        var expected = Enumerable.Range(1, 6).SelectMany(ruin => Enumerable.Range(1, 6)
                .Select(band => new NativeRescueRequestSetting(91_000_000 + ruin * 100 + band,
                    0, 3, ruin, (band - 1) * 10 + 1, band * 10, 0)))
            .Concat(new[] { (Ruin: 101, Event: 451), (Ruin: 102, Event: 491) }
                .SelectMany(target => Enumerable.Range(1, 4).Select(band =>
                    new NativeRescueRequestSetting(91_000_000 + target.Ruin * 100 + band,
                        target.Event, 3, target.Ruin, (band - 1) * 10 + 1, band * 10, 0))));
        if (document.Revision != "local-rescue-request-settings-ruin-v1" ||
            !catalog.Settings.OrderBy(row => row.Id).SequenceEqual(expected.OrderBy(row => row.Id)))
            throw new InvalidDataException("Local ruin rescue settings differ from the approved 28-ruin coverage map.");
        return catalog;
    }

    private sealed record Document(string Revision, NativeRescueRequestSetting[] Settings);
}

internal sealed record NativeRescueRequestSetting(int Id, int EventId, int BattleCategory, int BattleId, int LevelMin, int LevelMax, int RequestLimitCount)
{
    internal bool Matches(int eventId, int battleCategory, int battleId, int battleLevel) =>
        EventId == eventId && BattleCategory == battleCategory && BattleId == battleId &&
        (BattleCategory == 1 || battleLevel >= LevelMin && battleLevel <= LevelMax);
}
