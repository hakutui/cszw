using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace LostFlag.Server.Resources;

// Every transition is prebuilt; retain earlier files for downloads already in flight.
internal sealed class TotalWarCalendarRelease
{
    private const int EpochCount = 12;
    private static readonly string[] LegacyTableNames = ["events", "event_groups", "totalwars"];
    internal static readonly string[] TableNames = ["events", "event_groups", "totalwars", "shop_categories"];
    private static readonly string[] MissionTableNames = [.. TableNames, "missions", "mission_groups"];
    private readonly IReadOnlyList<ResourcePackage>[] packagesByEpoch;
    public int ResourceVersionStride { get; private init; } = 100;
    private readonly IReadOnlyDictionary<string, ResourceFile> files;
    private readonly DateTimeOffset[]? boundaries;
    private readonly IReadOnlyDictionary<string, ResourcePackage> sources;

    private TotalWarCalendarRelease(IReadOnlyList<ResourcePackage>[] packagesByEpoch,
        IReadOnlyDictionary<string, ResourceFile> files, DateTimeOffset[]? boundaries,
        IReadOnlyDictionary<string, ResourcePackage> sources)
    {
        this.packagesByEpoch = packagesByEpoch;
        this.files = files;
        this.boundaries = boundaries;
        this.sources = sources;
    }

    public static TotalWarCalendarRelease Load(string manifestPath, string expectedSHA256,
        DateTimeOffset expectedAnchor, IReadOnlyList<ResourcePackage>? expectedSources = null,
        DateTimeOffset? expectedRaidAnchor = null, DateTimeOffset? expectedRaidFallbackOrigin = null,
        DateTimeOffset? expectedRaidFirstBattleEnd = null)
    {
        var raw = File.ReadAllBytes(manifestPath);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(raw)), expectedSHA256,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Total War calendar manifest digest mismatch.");
        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;
        var tableNames = root.TryGetProperty("include_shop_categories", out var includeShops) && includeShops.GetBoolean()
            ? TableNames : LegacyTableNames;
        var missionWindows = root.TryGetProperty("include_mission_windows", out var includeMissions) && includeMissions.GetBoolean();
        var eventWindows = root.TryGetProperty("include_event_windows", out var includeEvents) && includeEvents.GetBoolean();
        var raidWindows = root.TryGetProperty("include_raid_windows", out var includeRaids) && includeRaids.GetBoolean();
        if (missionWindows)
        {
            if (tableNames != TableNames) throw new InvalidDataException("Mission calendar requires shop categories.");
            tableNames = MissionTableNames;
        }
        if (eventWindows)
        {
            if (!missionWindows) throw new InvalidDataException("Event calendar requires the approved mission calendar.");
            tableNames = [.. tableNames, "banners", "stages", "chapters", "episodes", "event_effectivenesses"];
        }
        if (root.TryGetProperty("include_drop_previews", out var includeDrops) && includeDrops.GetBoolean())
        {
            if (!eventWindows) throw new InvalidDataException("Drop preview calendar requires event windows.");
            tableNames = [.. tableNames, "drop_boxes"];
        }
        if (root.TryGetProperty("include_gacha_tables", out var includeGacha) && includeGacha.GetBoolean())
        {
            if (!eventWindows) throw new InvalidDataException("Gacha calendar requires event windows.");
            tableNames = [.. tableNames, "gachas", "gacha_buttons", "gacha_box_groups", "gacha_boxes", "gacha_prizes"];
        }
        if (raidWindows)
        {
            if (!eventWindows) throw new InvalidDataException("Raid calendar requires cumulative event and mission resources.");
            tableNames = [.. tableNames, "raids", "items"];
        }
        if (root.TryGetProperty("include_raid_ticket_connections", out var includeConnections) && includeConnections.GetBoolean())
        {
            if (!raidWindows) throw new InvalidDataException("Raid ticket connections require the cumulative raid calendar.");
            tableNames = [.. tableNames, "event_top_group_connections"];
        }
        if (expectedRaidAnchor.HasValue && (!raidWindows ||
            root.GetProperty("raid_anchor_utc").GetDateTimeOffset() != expectedRaidAnchor.Value ||
            root.GetProperty("raid_fallback_origin").GetDateTimeOffset() != expectedRaidFallbackOrigin))
            throw new InvalidDataException("Raid calendar anchor or fallback clock mismatch.");
        var stride = root.TryGetProperty("resource_version_stride", out var strideValue) ? strideValue.GetInt32() : 100;
        if (stride != 100 && stride != 1000) throw new InvalidDataException("Invalid calendar resource version stride.");
        var maxStates = stride == 1000 ? 256 : 100;
        if (root.GetProperty("scope").GetString() != "totalwar-monthly-calendar/v1" ||
            root.GetProperty("format_version").GetInt32() != 1)
            throw new InvalidDataException("Unsupported Total War calendar manifest.");
        var anchor = root.GetProperty("anchor_utc").GetDateTimeOffset();
        if (anchor.Offset != TimeSpan.Zero || anchor != expectedAnchor)
            throw new InvalidDataException("Total War calendar anchor mismatch.");
        DateTimeOffset[]? boundaries = null;
        if (missionWindows || eventWindows)
        {
            boundaries = root.GetProperty("boundaries_utc").EnumerateArray().Select(n => n.GetDateTimeOffset()).ToArray();
            if (boundaries.Length < 1 || boundaries.Length >= maxStates || boundaries[0] != anchor ||
                boundaries.Any(b => b.Offset != TimeSpan.Zero) ||
                boundaries.Zip(boundaries.Skip(1)).Any(pair => pair.First >= pair.Second) ||
                boundaries[^1] < anchor.AddMonths(5).AddDays(7) ||
                Enumerable.Range(1, 5).Any(m => !boundaries.Contains(anchor.AddMonths(m)) ||
                    !boundaries.Contains(anchor.AddMonths(m).AddDays(7))))
                throw new InvalidDataException("Invalid Total War mission calendar boundaries.");
            if (!eventWindows && boundaries[^1] != anchor.AddMonths(5).AddDays(7))
                throw new InvalidDataException("Invalid Total War mission calendar horizon.");
            if (eventWindows)
            {
                var events = root.GetProperty("event_windows").EnumerateArray().ToArray();
                if (events.Length is < 1 or > 48 ||
                    events.Select(e => e.GetProperty("event_group_id").GetInt32()).Distinct().Count() != events.Length ||
                    events.Any(e => e.GetProperty("event_group_id").GetInt32() <= 0 ||
                        e.GetProperty("starts_at_utc").GetDateTimeOffset().Offset != TimeSpan.Zero ||
                        e.GetProperty("ends_at_utc").GetDateTimeOffset().Offset != TimeSpan.Zero ||
                        e.GetProperty("exchange_ends_at_utc").GetDateTimeOffset().Offset != TimeSpan.Zero ||
                        e.GetProperty("starts_at_utc").GetDateTimeOffset() >= e.GetProperty("ends_at_utc").GetDateTimeOffset() ||
                        e.GetProperty("ends_at_utc").GetDateTimeOffset() >= e.GetProperty("exchange_ends_at_utc").GetDateTimeOffset() ||
                        new[] { "starts_at_utc", "ends_at_utc", "exchange_ends_at_utc" }.Any(k =>
                            e.GetProperty(k).GetDateTimeOffset() >= anchor && !boundaries.Contains(e.GetProperty(k).GetDateTimeOffset()))))
                    throw new InvalidDataException("Invalid event calendar windows.");
            }
        }
        else if (root.TryGetProperty("boundaries_utc", out _))
            throw new InvalidDataException("Custom boundaries require the mission calendar.");
        if (raidWindows)
        {
            var raidAnchor = root.GetProperty("raid_anchor_utc").GetDateTimeOffset();
            var firstBattleEnd = root.TryGetProperty("raid_first_battle_end_utc", out var firstEnd)
                ? firstEnd.GetDateTimeOffset() : (DateTimeOffset?)null;
            if (firstBattleEnd != expectedRaidFirstBattleEnd || firstBattleEnd.HasValue &&
                (firstBattleEnd.Value.Offset != TimeSpan.Zero || firstBattleEnd.Value < raidAnchor.AddMonths(1)))
                throw new InvalidDataException("Raid first battle deadline mismatch.");
            var raidOptions = new LostFlag.Server.Configuration.GameplayPublicationOptions
                { RaidSequenceStartAtUtc = raidAnchor, RaidFirstBattleEndAtUtc = firstBattleEnd };
            var windows = root.GetProperty("raid_windows").EnumerateArray().ToArray();
            int[] groups = [16, 20, 24, 28, 32, 36, 40, 44, 48, 52, 56, 60, 64, 68, 86, 90, 94];
            if (raidAnchor.Offset != TimeSpan.Zero || raidAnchor < anchor || boundaries is null || windows.Length != 17 ||
                windows.Where((w, index) => w.GetProperty("raid_id").GetInt32() != index + 1 ||
                    w.GetProperty("event_group_id").GetInt32() != groups[index] ||
                    w.GetProperty("starts_at_utc").GetDateTimeOffset() != LostFlag.Server.Configuration.RaidCalendar.Window(raidOptions, index + 1).Start ||
                    w.GetProperty("ends_at_utc").GetDateTimeOffset() != LostFlag.Server.Configuration.RaidCalendar.Window(raidOptions, index + 1).BattleEnd ||
                    w.GetProperty("exchange_ends_at_utc").GetDateTimeOffset() != LostFlag.Server.Configuration.RaidCalendar.Window(raidOptions, index + 1).ExchangeEnd ||
                    new[] { "starts_at_utc", "ends_at_utc", "exchange_ends_at_utc" }.Any(k =>
                        !boundaries.Contains(w.GetProperty(k).GetDateTimeOffset()))).Any())
                throw new InvalidDataException("Invalid monthly raid resource windows.");
        }
        var epochCount = boundaries is null ? EpochCount : boundaries.Length + 1;
        // This association table is not time-projected. Its previous download
        // may still be in flight when an event gains compatibility stages.
        var retainedEventStagesSource = expectedSources?.SingleOrDefault(p => p.FileName == "event_stages");
        if (expectedSources is not null)
        {
            var sources = root.GetProperty("source_packages").Deserialize<List<ResourcePackage>>()
                ?? throw new InvalidDataException("Calendar source bindings are missing.");
            expectedSources = expectedSources.Where(p => tableNames.Contains(p.FileName, StringComparer.Ordinal)).ToArray();
            if (sources.Count != tableNames.Length || expectedSources.Count != tableNames.Length ||
                !tableNames.ToHashSet(StringComparer.Ordinal).SetEquals(sources.Select(p => p.FileName)) ||
                sources.Any(p => !expectedSources.Any(s => p.FileName == s.FileName && p.FilePath == s.FilePath &&
                    p.PackageType == s.PackageType && p.PackageId == s.PackageId && p.PackageVersion == s.PackageVersion &&
                    p.FileSize == s.FileSize && string.Equals(p.FileHash, s.FileHash, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException("Calendar sources changed; regenerate all calendar states from the cumulative tables.");
        }
        var states = root.GetProperty("states");
        if (states.GetArrayLength() != epochCount)
            throw new InvalidDataException("Total War calendar state count does not match its boundaries.");

        var packagesByEpoch = new IReadOnlyList<ResourcePackage>[epochCount];
        var seen = new HashSet<int>();
        foreach (var state in states.EnumerateArray())
        {
            var epoch = state.GetProperty("epoch").GetInt32();
            if (epoch < 0 || epoch >= epochCount || !seen.Add(epoch))
                throw new InvalidDataException("Invalid or duplicate Total War calendar epoch.");
            var packages = state.GetProperty("resources").Deserialize<List<ResourcePackage>>()
                ?? throw new InvalidDataException("Missing Total War calendar resources.");
            if (packages.Count != tableNames.Length || packages.Any(p => p is null) ||
                !tableNames.ToHashSet(StringComparer.Ordinal).SetEquals(packages.Select(p => p.FileName)))
                throw new InvalidDataException("Every calendar state must contain the approved distinct Total War tables.");
            packagesByEpoch[epoch] = packages.AsReadOnly();
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var files = new Dictionary<string, ResourceFile>(StringComparer.Ordinal);
        var previous = new Dictionary<string, ResourcePackage>(StringComparer.Ordinal);
        for (var epoch = 0; epoch < epochCount; epoch++)
        {
            foreach (var package in packagesByEpoch[epoch])
            {
                var version = ValidatePackageIdentity(package, tableNames);
                if (previous.TryGetValue(package.FileName, out var prior))
                {
                    if (package.FilePath != prior.FilePath || package.PackageType != prior.PackageType ||
                        package.PackageId != prior.PackageId)
                        throw new InvalidDataException("Total War calendar package identity changed between epochs.");
                    // Mission-only transitions reuse unchanged tables. The complete
                    // descriptor must match; a same-version replacement is rejected.
                    if ((missionWindows || eventWindows) && SamePackage(package, prior))
                    {
                        package.IdenticalBaseVersion = prior.IdenticalBaseVersion;
                        continue;
                    }
                    if (version <= long.Parse(prior.PackageVersion, CultureInfo.InvariantCulture))
                        throw new InvalidDataException("Total War calendar table versions must increase with each epoch.");
                }
                previous[package.FileName] = package;
                if (files.ContainsKey(package.RemotePath))
                    throw new InvalidDataException("Duplicate Total War calendar remote path.");
                var file = VerifyFile(directory, package);
                // Source bindings were matched against the loaded cumulative
                // catalog above, and the selected file has just been verified.
                // Reissuing identical bytes with a calendar version must not
                // make native scalar-version clients download them again.
                var identicalSource = expectedSources?.SingleOrDefault(source =>
                    source.FileName == package.FileName && source.FilePath == package.FilePath &&
                    source.PackageType == package.PackageType && source.PackageId == package.PackageId &&
                    source.FileSize == package.FileSize &&
                    string.Equals(source.FileHash, package.FileHash, StringComparison.OrdinalIgnoreCase));
                if (identicalSource is not null)
                    package.IdenticalBaseVersion = identicalSource.IdenticalBaseVersion ?? identicalSource.PackageVersion;
                files.Add(package.RemotePath, new ResourceFile(package, file.FullName));
            }
        }
        // A manifest rebuild must not invalidate URLs handed to clients by an
        // earlier release. Retained files never enter epoch selection. Exact projection validation
        // may still bind their identity so previously published URLs stay reachable.
        if (root.TryGetProperty("retained_resources", out var retainedNode))
        {
            if (retainedNode.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Retained calendar resources must be an array.");
            var retained = retainedNode.Deserialize<List<ResourcePackage>>()!;
            var latest = packagesByEpoch.SelectMany(p => p).GroupBy(p => p.FileName)
                .ToDictionary(g => g.Key, g => g.MaxBy(p => long.Parse(p.PackageVersion, CultureInfo.InvariantCulture))!, StringComparer.Ordinal);
            var versions = new HashSet<(string Name, long Version)>();
            foreach (var package in retained)
            {
                var version = ValidatePackageIdentity(package, retainedEventStagesSource is null
                    ? tableNames : [.. tableNames, "event_stages"]);
                // A future epoch can be revised before it opens. Retain its old
                // URL below the final current version, without selecting it in
                // any epoch; duplicate active paths and versions still fail.
                var current = package.FileName == "event_stages"
                    ? retainedEventStagesSource! : latest[package.FileName];
                if (package.FilePath != current.FilePath || package.PackageType != current.PackageType ||
                    package.PackageId != current.PackageId || version >= long.Parse(current.PackageVersion, CultureInfo.InvariantCulture))
                    throw new InvalidDataException("Retained calendar identity or version conflicts with the current release.");
                if (!versions.Add((package.FileName, version)) || files.ContainsKey(package.RemotePath))
                    throw new InvalidDataException("Duplicate retained calendar package.");
                var file = VerifyFile(directory, package);
                files.Add(package.RemotePath, new ResourceFile(package, file.FullName));
            }
        }
        var sourcePackages = eventWindows
            ? root.GetProperty("source_packages").Deserialize<List<ResourcePackage>>()!
            : [];
        return new TotalWarCalendarRelease(packagesByEpoch, files, boundaries,
            sourcePackages.ToDictionary(p => p.FileName, StringComparer.Ordinal)) { ResourceVersionStride = stride };
    }

    public IReadOnlyList<ResourcePackage> GetPackages(int epoch)
    {
        ValidateEpoch(epoch, packagesByEpoch.Length);
        return packagesByEpoch[epoch];
    }

    // Validation inputs only: selection still uses GetPackages(epoch).
    internal IEnumerable<ResourcePackage> GetProjectionSources() => files.Values.Select(file => file.Package);

    public int StateCount => packagesByEpoch.Length;

    public int SelectEpoch(DateTimeOffset now, int legacyEpoch) => boundaries is null ? legacyEpoch :
        boundaries.Count(boundary => boundary <= now);

    public bool TryGetStaticFile(string normalizedPath, out ResourceFile resource) =>
        files.TryGetValue(normalizedPath, out resource!);

    // Calendar candidates inherit combat approval only through their exact
    // hash-bound cumulative source. No version prefix or table-name bypass.
    internal bool TryGetApprovedSource(ResourcePackage candidate, out ResourcePackage source)
    {
        source = default!;
        return sources.TryGetValue(candidate.FileName, out source!) &&
            packagesByEpoch.Any(state => state.Any(package => SamePackage(package, candidate)));
    }

    public static string EffectiveResourceVersion(string baseVersion, int epoch, int stateCount = EpochCount, int stride = 100)
    {
        ValidateEpoch(epoch, stateCount);
        if (!TryVersion(baseVersion, out var version))
            throw new ArgumentException("Resource version must be a positive integer.", nameof(baseVersion));
        if ((stride != 100 && stride != 1000) || stateCount > stride)
            throw new ArgumentOutOfRangeException(nameof(stride));
        return checked(version * stride + epoch).ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryVersion(string? value, out long version) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out version) && version > 0;

    private static long ValidatePackageIdentity(ResourcePackage? package, string[] tableNames)
    {
        if (package is null || !tableNames.Contains(package.FileName, StringComparer.Ordinal) ||
            !TryVersion(package.PackageVersion, out var version) || package.FileSize <= 0 ||
            string.IsNullOrWhiteSpace(package.PackageType) || string.IsNullOrWhiteSpace(package.PackageId) ||
            !IsRelativePath(package.FilePath) || !IsRelativePath(package.RemotePath) ||
            package.RemotePath != $"{package.FilePath}/{package.FileName}_{package.PackageVersion}.pack" ||
            package.FileHash is null || package.FileHash.Length != 128 || !package.FileHash.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid Total War calendar package identity.");
        return version;
    }

    private static bool SamePackage(ResourcePackage a, ResourcePackage b) =>
        a.FileName == b.FileName && a.FilePath == b.FilePath && a.PackageType == b.PackageType &&
        a.PackageId == b.PackageId && a.PackageVersion == b.PackageVersion && a.RemotePath == b.RemotePath &&
        a.StoragePath == b.StoragePath && a.FileSize == b.FileSize &&
        string.Equals(a.FileHash, b.FileHash, StringComparison.OrdinalIgnoreCase);

    private static void ValidateEpoch(int epoch, int stateCount)
    {
        if (stateCount is < 1 or > 256 || epoch < 0 || epoch >= stateCount) throw new ArgumentOutOfRangeException(nameof(epoch));
    }

    private static bool IsRelativePath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path) && !path.Contains(':') &&
        !path.Contains('\\') && !path.Any(char.IsControl) &&
        path.Split('/').All(segment => segment is not ("" or "." or ".."));

    private static FileInfo VerifyFile(string directory, ResourcePackage package)
    {
        if (!IsRelativePath(package.StoragePath))
            throw new InvalidDataException("Unsafe Total War calendar storage path.");
        var path = Path.GetFullPath(Path.Combine(directory,
            package.StoragePath.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = directory.EndsWith(Path.DirectorySeparatorChar) ? directory : directory + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, comparison))
            throw new InvalidDataException("Total War calendar path leaves its root.");
        for (var current = path; !string.Equals(current, directory, comparison); current = Path.GetDirectoryName(current)!)
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Total War calendar path contains a link.");
        var file = new FileInfo(path);
        if (file.Length != package.FileSize) throw new InvalidDataException("Total War calendar size mismatch.");
        using var stream = file.OpenRead();
        if (!string.Equals(Convert.ToHexString(SHA512.HashData(stream)), package.FileHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Total War calendar file digest mismatch.");
        return file;
    }
}
