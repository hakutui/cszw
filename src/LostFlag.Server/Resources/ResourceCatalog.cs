using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using LostFlag.Server.Configuration;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Resources;

public sealed partial class ResourceCatalog(
    IHostEnvironment environment,
    IOptions<ResourceCatalogOptions> options,
    ILogger<ResourceCatalog> logger,
    IOptions<GameplayPublicationOptions>? gameplay = null,
    TimeProvider? clock = null,
    IHttpContextAccessor? httpContextAccessor = null,
    IOptions<LostFlagOptions>? lostFlagOptions = null)
{
    private const string OptionalUnitVoiceRemotePathPrefix = "Android/Sound/Voice/";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly object initializeLock = new();
    private IReadOnlyList<ResourcePackage> packages = [];
    private IReadOnlyList<ResourcePackage> overridePackages = [];
    private FrozenDictionary<string, ResourceFile> files =
        FrozenDictionary<string, ResourceFile>.Empty;
    private FrozenSet<string> availableOriginalBaseRemotePaths = FrozenSet<string>.Empty;
    private bool initialized;
    private int missingFilePackageCount;
    private StoryVoiceRelease? storyVoice;
    private TotalWarCalendarRelease? totalWarCalendar;
    private int CalendarEpoch
    {
        get
        {
            const string key = "LostFlag.TotalWarCalendarEpoch";
            var context = httpContextAccessor?.HttpContext;
            if (context?.Items.TryGetValue(key, out var saved) == true && saved is int epoch) return epoch;
            var now = (clock ?? TimeProvider.System).GetUtcNow();
            var current = totalWarCalendar!.SelectEpoch(now, TotalWarCalendar.ResourceEpoch(gameplay!.Value, now));
            if (context is not null) context.Items[key] = current;
            return current;
        }
    }
    public string GetProtocolResourceVersion(string baseVersion) => GetProtocolResourceVersion(baseVersion, 0);

    public string GetProtocolResourceVersion(string baseVersion, int clientVersion)
    {
        var version = totalWarCalendar is null ? baseVersion : TotalWarCalendarRelease.EffectiveResourceVersion(
            baseVersion, CalendarEpoch, totalWarCalendar.StateCount, totalWarCalendar.ResourceVersionStride);
        return version;
    }
    private IReadOnlyDictionary<string, ResourceFile> gachaUiFiles = FrozenDictionary<string, ResourceFile>.Empty;
    private IReadOnlyList<ResourcePackage> reusedGachaUiPackages = [];
    private ApkGachaSeedCatalog? apkGachaSeed;
    public IReadOnlySet<string> ApkGachaSeedPackageNames
    {
        get
        {
            EnsureInitialized();
            return apkGachaSeed?.FileNames ?? FrozenSet<string>.Empty;
        }
    }
    public int GachaUiPackageCount => gachaUiFiles.Count;
    public string ActiveVoiceReleaseId => storyVoice?.ReleaseId ?? string.Empty;
    public int VoiceReleasePackageCount => storyVoice?.Packages.Count ?? 0;
    public bool VoiceReleaseEnabled => storyVoice is not null && options.Value.VoiceReleaseEnabled;

    /// <summary>
    /// Returns true only for a package from the explicitly published gacha UI
    /// manifest or its explicit, verified original-package reuse list.
    /// </summary>
    public bool IsGachaUiPackage(ResourcePackage package)
    {
        EnsureInitialized();
        return gachaUiFiles.ContainsKey(package.RemotePath) ||
            reusedGachaUiPackages.Any(p => p.RemotePath == package.RemotePath);
    }

    public bool SnapshotLoaded { get; private set; }

    public bool OverrideSnapshotLoaded { get; private set; }

    public string ArchiveSha256 { get; private set; } = string.Empty;

    public bool ContentHashesVerified { get; private set; }

    public int AvailablePackageCount => packages.Count;

    public int OverridePackageCount { get; private set; }

    public int SkippedOptionalPackageCount { get; private set; }

    public int SkippedOptionalOverridePackageCount { get; private set; }

    public int MissingFilePackageCount => missingFilePackageCount;

    public IReadOnlySet<string> OverridePackageNames { get; private set; } =
        FrozenSet<string>.Empty;

    public void Initialize()
    {
        lock (initializeLock)
        {
            if (initialized)
            {
                return;
            }


            var seedPath = options.Value.ApkGachaSeedManifestPath;
            var seedDigest = options.Value.ApkGachaSeedManifestSha256;
            if (string.IsNullOrWhiteSpace(seedPath) != string.IsNullOrWhiteSpace(seedDigest))
                throw new InvalidOperationException(
                    "APK gacha seed manifest path and SHA-256 must be configured together.");
            if (!string.IsNullOrWhiteSpace(seedPath))
                apkGachaSeed = ApkGachaSeedCatalog.Load(ResolveConfiguredPath(seedPath), seedDigest);

            var snapshotPath = ResolveConfiguredPath(options.Value.SnapshotPath);
            if (gameplay?.Value.EnableRaidMonthlyCalendar == true &&
                (!gameplay.Value.HasValidRaidCalendar() || !File.Exists(snapshotPath) ||
                 string.IsNullOrWhiteSpace(options.Value.TotalWarCalendarManifestPath)))
                throw new InvalidOperationException("Monthly raid requires its explicit anchor and approved cumulative calendar resources.");
            if (!File.Exists(snapshotPath))
            {
                if (options.Value.RequireSnapshot)
                {
                    throw new InvalidOperationException(
                        $"The required resource snapshot does not exist: {snapshotPath}");
                }

                logger.LogWarning(
                    "Resource snapshot was not found at {SnapshotPath}; the package catalog is empty",
                    snapshotPath);
                initialized = true;
                return;
            }

            var snapshot = ReadSnapshot(snapshotPath);
            LoadSnapshot(snapshot, snapshotPath);
            if (gameplay?.Value.EnableTotalWarMonthlyCalendar == true || gameplay?.Value.EnableRaidMonthlyCalendar == true)
            {
                if (!gameplay.Value.EnforceWindow || string.IsNullOrWhiteSpace(options.Value.TotalWarCalendarManifestPath))
                    throw new InvalidOperationException("Monthly Total War requires its approved calendar resources.");
                totalWarCalendar = TotalWarCalendarRelease.Load(ResolveConfiguredPath(options.Value.TotalWarCalendarManifestPath),
                    options.Value.TotalWarCalendarManifestSha256, TotalWarCalendar.Anchor(gameplay.Value),
                    packages, gameplay.Value.EnableRaidMonthlyCalendar ? gameplay.Value.RaidSequenceStartAtUtc : null,
                    gameplay.Value.EnableRaidMonthlyCalendar ? lostFlagOptions?.Value.CompatibilityServerTime : null,
                    gameplay.Value.EnableRaidMonthlyCalendar ? gameplay.Value.RaidFirstBattleEndAtUtc : null);
            }
            if (!string.IsNullOrWhiteSpace(options.Value.VoiceReleaseManifestPath))
            {
                try
                {
                    storyVoice = StoryVoiceRelease.Load(ResolveConfiguredPath(options.Value.VoiceReleaseManifestPath),
                        options.Value.VoiceReleaseManifestSha256, options.Value.VoiceReleaseEnabled);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or
                    InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException or ArgumentException)
                {
                    // Invalid optional voice must never disable login, battle or subtitle playback.
                    logger.LogError(exception, "Optional VoiceRelease rejected; base content remains available");
                }
            }
            if (options.Value.GachaUiEnabled && !string.IsNullOrWhiteSpace(options.Value.GachaUiManifestPath))
            {
                try
                {
                    var art = LaunchGachaUiRelease.Load(ResolveConfiguredPath(options.Value.GachaUiManifestPath),
                        options.Value.GachaUiManifestSha256, packages.Select(p => p.FileName).ToHashSet(StringComparer.Ordinal));
                    gachaUiFiles = art.Files.ToFrozenDictionary(f => f.Package.RemotePath, StringComparer.Ordinal);
                    reusedGachaUiPackages = packages.Where(p => art.ReusedOriginalFileNames.Contains(p.FileName)).ToArray();
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or
                    InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException or ArgumentException)
                {
                    logger.LogError(exception, "Local gacha UI rejected; affected pools remain gated by resource availability");
                }
            }
            initialized = true;
            SnapshotLoaded = true;
        }
    }

    public IReadOnlyList<ResourcePackage> GetAvailablePackages()
    {
        EnsureInitialized();
        return packages;
    }

    public IReadOnlyList<ResourcePackage> GetAvailableOverridePackages()
    {
        EnsureInitialized();
        return overridePackages;
    }

    internal bool TryGetCalendarSource(ResourcePackage candidate, out ResourcePackage source)
    {
        EnsureInitialized();
        source = default!;
        return totalWarCalendar is not null && totalWarCalendar.TryGetApprovedSource(candidate, out source);
    }

    public IReadOnlyList<ResourcePackage> GetDownloadPackages(bool overridesOnly) => GetDownloadPackages(overridesOnly, 0);

    public IReadOnlyList<ResourcePackage> GetDownloadPackages(bool overridesOnly, int clientVersion)
    {
        EnsureInitialized();
        var basis = overridesOnly ? overridePackages : packages;
        var replacements = (storyVoice?.Packages ?? []).Concat(gachaUiFiles.Values.Select(f => f.Package))
            .Concat(reusedGachaUiPackages)
            .Concat(totalWarCalendar?.GetPackages(CalendarEpoch) ?? [])
            .ToDictionary(p => p.FileName, StringComparer.Ordinal);
        var selected = basis.Where(p => !replacements.ContainsKey(p.FileName)).Concat(replacements.Values)
            .Where(p => apkGachaSeed is null || !apkGachaSeed.FileNames.Contains(p.FileName)).ToArray();
        return selected;
    }

    public bool IsApkGachaSeedPathAvailable(string? path)
    {
        EnsureInitialized();
        return path is not null && apkGachaSeed?.ResourcePaths.Contains(path) == true;
    }

    public bool TryGetStaticFile(string? requestPath, out ResourceFile resource)
    {
        EnsureInitialized();
        resource = default!;
        var normalizedPath = NormalizeRelativePath(requestPath);
        return normalizedPath is not null &&
            ((totalWarCalendar is not null && totalWarCalendar.TryGetStaticFile(normalizedPath, out resource!)) ||
                (storyVoice is not null && storyVoice.Files.TryGetValue(normalizedPath, out resource!)) ||
                gachaUiFiles.TryGetValue(normalizedPath, out resource!) ||
                files.TryGetValue(normalizedPath, out resource!));
    }

    public bool IsSourcePackageAvailable(string? originalRemotePath)
    {
        EnsureInitialized();
        var normalizedPath = NormalizeRelativePath(originalRemotePath);
        return normalizedPath is not null &&
               availableOriginalBaseRemotePaths.Contains(normalizedPath);
    }

    private ResourceSnapshotFile ReadSnapshot(string snapshotPath)
    {
        try
        {
            using var stream = File.OpenRead(snapshotPath);
            return JsonSerializer.Deserialize<ResourceSnapshotFile>(stream, JsonOptions)
                ?? throw new InvalidOperationException(
                    $"The resource snapshot is empty: {snapshotPath}");
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            throw new InvalidOperationException(
                $"Could not load resource snapshot: {snapshotPath}",
                exception);
        }
    }

    private void LoadSnapshot(ResourceSnapshotFile snapshot, string snapshotPath)
    {
        if (snapshot.FormatVersion != 1)
        {
            throw new InvalidOperationException(
                $"Unsupported resource snapshot format {snapshot.FormatVersion} in {snapshotPath}.");
        }

        if (snapshot.Counts is null)
        {
            throw new InvalidOperationException(
                $"The resource snapshot must include a counts object: {snapshotPath}");
        }

        if (snapshot.Packages is null)
        {
            throw new InvalidOperationException(
                $"The resource snapshot must include a packages array: {snapshotPath}");
        }

        if (!IsLowerHex(snapshot.ArchiveSha256, 64))
        {
            throw new InvalidOperationException(
                $"The resource snapshot has an invalid archive SHA-256: {snapshotPath}");
        }

        var expectedArchiveSha256 = options.Value.ExpectedArchiveSha256.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(expectedArchiveSha256) &&
            (!IsLowerHex(expectedArchiveSha256, 64) ||
             !string.Equals(
                 snapshot.ArchiveSha256,
                 expectedArchiveSha256,
                 StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"The resource snapshot archive SHA-256 does not match the configured expectation: {snapshotPath}");
        }

        if (snapshot.Counts.VerifiedPackages != snapshot.Packages.Count ||
            snapshot.Counts.ManifestEntries !=
            snapshot.Counts.VerifiedPackages + snapshot.Counts.MissingPackages ||
            snapshot.Counts.ArchivePackEntries !=
            snapshot.Counts.VerifiedPackages + snapshot.Counts.UnmatchedPackages)
        {
            throw new InvalidOperationException(
                $"The resource snapshot counts are inconsistent: {snapshotPath}");
        }

        var contentRoot = ResolveConfiguredPath(options.Value.ContentRoot);
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var contentPrefix = contentRoot.EndsWith(Path.DirectorySeparatorChar)
            ? contentRoot
            : contentRoot + Path.DirectorySeparatorChar;
        var packageList = new List<ResourcePackage>(snapshot.Packages.Count);
        var resolvedFiles = new Dictionary<string, ResourceFile>(StringComparer.Ordinal);
        var packageIndexes = new Dictionary<string, int>(StringComparer.Ordinal);
        var packageNames = new HashSet<string>(StringComparer.Ordinal);
        var packageHashes = new HashSet<string>(StringComparer.Ordinal);
        var unavailableOptionalPackageIndexes = new HashSet<int>();
        var missingFilePackageIndexes = new HashSet<int>();
        var originalBaseRemotePaths = new Dictionary<string, string>(StringComparer.Ordinal);

        // Catalog-only mode: a base package whose file is absent (or fails
        // verification) keeps its manifest entry so versions, dedup checks and
        // override chains stay intact, but no local file is published for it.
        void AddMissingCatalogEntry(ResourcePackage package, string remotePath)
        {
            if (!packageIndexes.TryGetValue(package.FileName, out var index))
            {
                index = packageList.Count;
                packageIndexes.Add(package.FileName, index);
                originalBaseRemotePaths.Add(package.FileName, remotePath);
                packageList.Add(package);
            }

            packageNames.Add(package.FileName);
            packageHashes.Add(package.FileHash);
            missingFilePackageIndexes.Add(index);
        }

        if (options.Value.AllowMissingPackages)
        {
            logger.LogInformation(
                "Resource catalog is starting in catalog-only mode: missing base packages stay on the manifest and their downloads will 404");
        }

        if (options.Value.VerifyContentHashes)
        {
            logger.LogInformation(
                "Verifying SHA-512 for {PackageCount} resource packages",
                snapshot.Packages.Count);
        }

        foreach (var package in snapshot.Packages)
        {
            var isOptionalUnitVoice = IsOptionalUnitVoicePackage(package);
            var remotePath = NormalizeRelativePath(package.RemotePath);
            var storagePath = NormalizeRelativePath(package.StoragePath);
            var archiveMember = NormalizeRelativePath(package.ArchiveMember);
            var expectedRemotePath = BuildExpectedRemotePath(package);
            if (remotePath is null ||
                storagePath is null ||
                archiveMember is null ||
                !archiveMember.EndsWith($"/files/dl/{storagePath}", StringComparison.Ordinal) ||
                !string.Equals(remotePath, expectedRemotePath, StringComparison.Ordinal) ||
                !IsValidPackage(package))
            {
                if (isOptionalUnitVoice)
                {
                    SkipOptionalUnitVoiceBase(
                        package,
                        "has invalid descriptor metadata");
                    continue;
                }

                throw new InvalidOperationException(
                    $"Invalid package '{package.FileName}' in resource snapshot {snapshotPath}.");
            }

            var absolutePath = Path.GetFullPath(
                Path.Combine(
                    contentRoot,
                    storagePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!absolutePath.StartsWith(contentPrefix, pathComparison))
            {
                if (isOptionalUnitVoice)
                {
                    SkipOptionalUnitVoiceBase(
                        package,
                        "escapes the configured resource content root");
                    continue;
                }

                throw new InvalidOperationException(
                    $"Package '{package.FileName}' escapes the configured resource content root.");
            }

            var file = new FileInfo(absolutePath);
            if (!file.Exists || file.Length != package.FileSize)
            {
                if (isOptionalUnitVoice)
                {
                    SkipOptionalUnitVoiceBase(
                        package,
                        "is missing or has an unexpected length");
                    if (!packageIndexes.ContainsKey(package.FileName))
                    {
                        packageIndexes.Add(package.FileName, packageList.Count);
                        originalBaseRemotePaths.Add(package.FileName, remotePath);
                    }

                    unavailableOptionalPackageIndexes.Add(packageList.Count);
                    packageList.Add(package);
                    continue;
                }

                if (options.Value.AllowMissingPackages)
                {
                    AddMissingCatalogEntry(package, remotePath);
                    continue;
                }

                throw new InvalidOperationException(
                    $"Package '{package.FileName}' is missing or has an unexpected length at {absolutePath}.");
            }

            if (options.Value.VerifyContentHashes)
            {
                using var stream = file.OpenRead();
                var actualHash = Convert
                    .ToHexString(SHA512.HashData(stream))
                    .ToLowerInvariant();
                if (!string.Equals(actualHash, package.FileHash, StringComparison.Ordinal))
                {
                    if (isOptionalUnitVoice)
                    {
                        SkipOptionalUnitVoiceBase(
                            package,
                            "has an unexpected SHA-512");
                        if (!packageIndexes.ContainsKey(package.FileName))
                        {
                            packageIndexes.Add(package.FileName, packageList.Count);
                            originalBaseRemotePaths.Add(package.FileName, remotePath);
                        }

                        unavailableOptionalPackageIndexes.Add(packageList.Count);
                        packageList.Add(package);
                        continue;
                    }

                    if (options.Value.AllowMissingPackages)
                    {
                        AddMissingCatalogEntry(package, remotePath);
                        continue;
                    }

                    throw new InvalidOperationException(
                        $"Package '{package.FileName}' has an unexpected SHA-512 at {absolutePath}.");
                }
            }

            var replacesUnavailableOptionalPackage =
                packageIndexes.TryGetValue(package.FileName, out var packageIndex) &&
                unavailableOptionalPackageIndexes.Contains(packageIndex);
            if ((!replacesUnavailableOptionalPackage &&
                 (packageNames.Contains(package.FileName) ||
                  packageHashes.Contains(package.FileHash))) ||
                (replacesUnavailableOptionalPackage &&
                 packageHashes.Contains(package.FileHash)))
            {
                if (isOptionalUnitVoice)
                {
                    SkipOptionalUnitVoiceBase(
                        package,
                        "duplicates a verified package");
                    continue;
                }

                throw new InvalidOperationException(
                    $"Invalid package '{package.FileName}' in resource snapshot {snapshotPath}.");
            }

            var resource = new ResourceFile(package, absolutePath);
            if (replacesUnavailableOptionalPackage)
            {
                packageList[packageIndex] = package;
                unavailableOptionalPackageIndexes.Remove(packageIndex);
            }
            else
            {
                packageIndexes.Add(package.FileName, packageList.Count);
                packageList.Add(package);
            }

            packageNames.Add(package.FileName);
            packageHashes.Add(package.FileHash);
            originalBaseRemotePaths[package.FileName] = remotePath;
            resolvedFiles[package.FileName] = resource;
        }

        if (options.Value.ExpectedAvailablePackages >= 0 &&
            snapshot.Packages.Count != options.Value.ExpectedAvailablePackages)
        {
            throw new InvalidOperationException(
                $"The resource snapshot declares {snapshot.Packages.Count} packages, but " +
                $"{options.Value.ExpectedAvailablePackages} are expected: {snapshotPath}");
        }

        LoadOverrides(
            packageList,
            packageIndexes,
            resolvedFiles,
            unavailableOptionalPackageIndexes);

        packageList = packageList
            .Where((_, index) => !unavailableOptionalPackageIndexes.Contains(index))
            .ToList();
        SkippedOptionalPackageCount = snapshot.Packages.Count - packageList.Count;

        overridePackages = packageList
            .Where(package => OverridePackageNames.Contains(package.FileName))
            .ToArray();

        var fileMap = new Dictionary<string, ResourceFile>(StringComparer.Ordinal);
        foreach (var package in packageList)
        {
            if (!resolvedFiles.TryGetValue(package.FileName, out var resource))
            {
                // Catalog-only entry without a local file; download endpoints
                // answer 404 for it.
                continue;
            }

            if (!fileMap.TryAdd(package.RemotePath, resource))
            {
                throw new InvalidOperationException(
                    $"Duplicate remote resource path '{package.RemotePath}' after applying resource overrides.");
            }

            if (!fileMap.TryAdd(package.StoragePath, resource))
            {
                throw new InvalidOperationException(
                    $"Duplicate resource path alias '{package.StoragePath}' after applying resource overrides.");
            }
        }

        packages = packageList.AsReadOnly();
        files = fileMap.ToFrozenDictionary(StringComparer.Ordinal);
        availableOriginalBaseRemotePaths = packageList
            .Select(package => originalBaseRemotePaths[package.FileName])
            .ToFrozenSet(StringComparer.Ordinal);
        ArchiveSha256 = snapshot.ArchiveSha256;
        ContentHashesVerified = options.Value.VerifyContentHashes;
        missingFilePackageCount = packageList.Count(package => !resolvedFiles.ContainsKey(package.FileName));

        logger.LogInformation(
            "Loaded {PackageCount} verified resource packages from {SnapshotPath}; overrides={OverrideCount}, skippedOptional={SkippedOptionalCount}, missingPackages={MissingPackageCount}",
            packages.Count,
            snapshotPath,
            OverridePackageCount,
            SkippedOptionalPackageCount,
            missingFilePackageCount);
    }

    private void LoadOverrides(
        List<ResourcePackage> packageList,
        IReadOnlyDictionary<string, int> packageIndexes,
        IDictionary<string, ResourceFile> resolvedFiles,
        ISet<int> unavailableOptionalPackageIndexes)
    {
        if (!options.Value.HasOverride)
        {
            return;
        }

        var snapshotPath = ResolveConfiguredPath(options.Value.OverrideSnapshotPath);
        if (!File.Exists(snapshotPath))
        {
            throw new InvalidOperationException(
                $"The configured resource override snapshot does not exist: {snapshotPath}");
        }

        ResourceOverrideSnapshotFile snapshot;
        try
        {
            using var stream = File.OpenRead(snapshotPath);
            snapshot = JsonSerializer.Deserialize<ResourceOverrideSnapshotFile>(stream, JsonOptions)
                ?? throw new InvalidOperationException(
                    $"The resource override snapshot is empty: {snapshotPath}");
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            throw new InvalidOperationException(
                $"Could not load resource override snapshot: {snapshotPath}",
                exception);
        }

        if (snapshot.FormatVersion != 1 || snapshot.Packages is null)
        {
            throw new InvalidOperationException(
                $"Invalid resource override snapshot: {snapshotPath}");
        }

        var contentRoot = ResolveConfiguredPath(options.Value.OverrideContentRoot);
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var contentPrefix = contentRoot.EndsWith(Path.DirectorySeparatorChar)
            ? contentRoot
            : contentRoot + Path.DirectorySeparatorChar;
        var seenFileNames = new HashSet<string>(StringComparer.Ordinal);
        var appliedFileNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var package in snapshot.Packages)
        {
            var isOptionalUnitVoice = IsOptionalUnitVoicePackage(package);
            var remotePath = NormalizeRelativePath(package.RemotePath);
            var storagePath = NormalizeRelativePath(package.StoragePath);
            if (remotePath is null ||
                storagePath is null ||
                !string.Equals(remotePath, BuildExpectedRemotePath(package), StringComparison.Ordinal) ||
                !IsValidPackage(package))
            {
                if (isOptionalUnitVoice)
                {
                    SkipOptionalUnitVoiceOverride(
                        package,
                        "has invalid descriptor metadata");
                    SkippedOptionalOverridePackageCount++;
                    continue;
                }

                throw new InvalidOperationException(
                    $"Invalid or unmatched resource override '{package.FileName}' in {snapshotPath}.");
            }

            if (!packageIndexes.TryGetValue(package.FileName, out var packageIndex))
            {
                if (isOptionalUnitVoice)
                {
                    SkipOptionalUnitVoiceOverride(
                        package,
                        "does not match an immutable base package");
                    SkippedOptionalOverridePackageCount++;
                    continue;
                }

                throw new InvalidOperationException(
                    $"Invalid or unmatched resource override '{package.FileName}' in {snapshotPath}.");
            }

            var original = packageList[packageIndex];
            if (package.FileName == "shop_pr_prizes" && !IsApprovedFollowupShopPreview(package))
            {
                throw new InvalidOperationException(
                    "The shop preview override is not an approved native detail package.");
            }

            if (!string.Equals(package.FilePath, original.FilePath, StringComparison.Ordinal) ||
                !string.Equals(package.PackageType, original.PackageType, StringComparison.Ordinal) ||
                !string.Equals(package.PackageId, original.PackageId, StringComparison.Ordinal) ||
                !long.TryParse(package.PackageVersion, out var overrideVersion) ||
                !long.TryParse(original.PackageVersion, out var originalVersion) ||
                overrideVersion <= originalVersion)
            {
                if (isOptionalUnitVoice)
                {
                    SkipOptionalUnitVoiceOverride(
                        package,
                        "does not preserve immutable package identity with a higher version");
                    SkippedOptionalOverridePackageCount++;
                    continue;
                }

                throw new InvalidOperationException(
                    $"Resource override '{package.FileName}' must preserve package identity and increase its version.");
            }

            var absolutePath = Path.GetFullPath(
                Path.Combine(
                    contentRoot,
                    storagePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!absolutePath.StartsWith(contentPrefix, pathComparison))
            {
                if (isOptionalUnitVoice)
                {
                    SkipOptionalUnitVoiceOverride(
                        package,
                        "escapes the configured override content root");
                    SkippedOptionalOverridePackageCount++;
                    continue;
                }

                throw new InvalidOperationException(
                    $"Resource override '{package.FileName}' escapes the configured override content root.");
            }

            var file = new FileInfo(absolutePath);
            if (!file.Exists || file.Length != package.FileSize)
            {
                if (isOptionalUnitVoice)
                {
                    SkipOptionalUnitVoiceOverride(
                        package,
                        "is missing or has an unexpected length");
                    SkippedOptionalOverridePackageCount++;
                    continue;
                }

                throw new InvalidOperationException(
                    $"Resource override '{package.FileName}' is missing or has an unexpected length at {absolutePath}.");
            }

            using (var stream = file.OpenRead())
            {
                var actualHash = Convert
                    .ToHexString(SHA512.HashData(stream))
                    .ToLowerInvariant();
                if (!string.Equals(actualHash, package.FileHash, StringComparison.Ordinal))
                {
                    if (isOptionalUnitVoice)
                    {
                        SkipOptionalUnitVoiceOverride(
                            package,
                            "has an unexpected SHA-512");
                        SkippedOptionalOverridePackageCount++;
                        continue;
                    }

                    throw new InvalidOperationException(
                        $"Resource override '{package.FileName}' has an unexpected SHA-512 at {absolutePath}.");
                }
            }

            if (!seenFileNames.Add(package.FileName))
            {
                if (isOptionalUnitVoice)
                {
                    SkipOptionalUnitVoiceOverride(
                        package,
                        "duplicates a verified override");
                    SkippedOptionalOverridePackageCount++;
                    continue;
                }

                throw new InvalidOperationException(
                    $"Invalid or unmatched resource override '{package.FileName}' in {snapshotPath}.");
            }

            // Restoring an offline base file under an override URL does not
            // change its content. Accept the base installation only after the
            // routing identity, length and SHA-512 have all been verified.
            // The promotion override repairs n1 indexes that claimed a file
            // absent from the bundle. Require its published repair version.
            if (!string.Equals(package.FileName, "unit_promotions", StringComparison.Ordinal) &&
                package.FileSize == original.FileSize &&
                string.Equals(package.FileHash, original.FileHash, StringComparison.Ordinal))
            {
                package.IdenticalBaseVersion = original.PackageVersion;
            }

            packageList[packageIndex] = package;
            resolvedFiles[package.FileName] =
                new ResourceFile(package, absolutePath);
            unavailableOptionalPackageIndexes.Remove(packageIndex);
            appliedFileNames.Add(package.FileName);
            OverridePackageCount++;
        }

        OverrideSnapshotLoaded = true;
        OverridePackageNames = appliedFileNames.ToFrozenSet(StringComparer.Ordinal);
    }

    private void SkipOptionalUnitVoiceBase(ResourcePackage package, string reason)
    {
        logger.LogWarning(
            "Optional unit voice package {PackageName} {Reason} and will not be published",
            package.FileName,
            reason);
    }

    private void SkipOptionalUnitVoiceOverride(ResourcePackage package, string reason)
    {
        logger.LogWarning(
            "Optional unit voice override {PackageName} {Reason} and will not replace the base package",
            package.FileName,
            reason);
    }

    private string ResolveConfiguredPath(string configuredPath)
    {
        return Path.GetFullPath(
            Path.IsPathRooted(configuredPath)
                ? configuredPath
                : Path.Combine(environment.ContentRootPath, configuredPath));
    }

    private void EnsureInitialized()
    {
        if (!initialized)
        {
            Initialize();
        }
    }

    private static bool IsValidPackage(ResourcePackage package)
    {
        return !string.IsNullOrWhiteSpace(package.FileName) &&
               !string.IsNullOrWhiteSpace(package.PackageVersion) &&
               package.PackageVersion.All(char.IsAsciiDigit) &&
               !string.IsNullOrWhiteSpace(package.FilePath) &&
               IsLowerHex(package.FileHash, 128) &&
               package.FileSize > 0 &&
               !string.IsNullOrWhiteSpace(package.PackageType) &&
               !string.IsNullOrWhiteSpace(package.PackageId);
    }

    private static bool IsApprovedFollowupShopPreview(ResourcePackage package) =>
        package.FilePath == "Master" && package.PackageType == "1" && package.PackageId == "0" &&
        ((package.PackageVersion == "57602" && package.FileSize == 53262 &&
          package.RemotePath == "Master/shop_pr_prizes_57602.pack" &&
          package.FileHash == "63b784e806a656f9eba3eebaa73609cd6bbd1499205f8fbe6c2984553d3bf0c1b3f1bb26544009dd9b32331bd59ee762a2089a119611070281e99ce0e93c53aa") ||
         (package.PackageVersion == "202610159118" && package.FileSize == 46350 &&
          package.RemotePath == "Master/shop_pr_prizes_202610159118.pack" &&
          package.FileHash == "4d6fb91eb71ca4123897d277f1c9e134a37cbe4dc1b193ab22f44bb28cdcf3fcd274444c5e6006f5c6f0237a6ef822f0c378e52a9adea15a0100770af8c689a4") ||
         // Preserve the live 804 preview rows and append the four character
         // offers. Native character details require shop_item_id lookup rows.
         (package.PackageVersion == "202610180001" && package.FileSize == 46606 &&
          package.RemotePath == "Master/shop_pr_prizes_202610180001.pack" &&
          package.FileHash == "4e300247b48f5e7144ef2243f4a8175a66f5f9f7dbfd415c8a261675f7a93389123238e6505fff008eb0c473aa530bb4b8ca11d556eb48fbacaafd52cd70c428") ||
         (package.PackageVersion == "202610200001" && package.FileSize == 54542 &&
          package.RemotePath == "Master/shop_pr_prizes_202610200001.pack" &&
          package.FileHash == "4f10cbe7c30c5165243847aa646a90c7ddb9c3841dda24abaff157b5cd28407587279db5cf6261a1627fe989dd2ecd481f44b982332fe4aa51bbb0e4070dc77e") ||
         (package.PackageVersion == "202610200002" && package.FileSize == 60942 &&
          package.RemotePath == "Master/shop_pr_prizes_202610200002.pack" &&
          package.FileHash == "8534f5362f1297484aae11522134ef7fc3c8f0c4caab881a8dd02a3ea2cd160132c1b7df05dcee458d460d3c73d678c59d4175bcc40655d5a3952a0180c3e7d4") ||
         (package.PackageVersion == "202610200003" && package.FileSize == 61454 &&
          package.RemotePath == "Master/shop_pr_prizes_202610200003.pack" &&
          package.FileHash == "0aa35326c77f3af787a2c5eb3290eda2152d86efaccfc8eb971c786971b8c474375a5e9f6fc0ac1ecf536a88696eb87311c7ce25830db22a60ab0a77b529b207") ||
         (package.PackageVersion == "202610210001" && package.FileSize == 61966 &&
          package.RemotePath == "Master/shop_pr_prizes_202610210001.pack" &&
          package.FileHash == "9bc269bdc07323a62786121ccb7f9c7464ce879fad1696ec5da4642510deec94579238c14c6f5120b6911b2a32ad5a88521f2a51982dfa8ecad7bf724893144f") ||
         (package.PackageVersion == "202610220001" && package.FileSize == 62222 &&
          package.RemotePath == "Master/shop_pr_prizes_202610220001.pack" &&
          package.FileHash == "1486d3ce1c16e14269570881eef3c227758bc9def24c5b5a6c9e47a365f805b5416c2f9718e78ae0b8d1d35da937a23f12877ba91a88ab3c092c7375d02d8505") ||
         (package.PackageVersion == "202610220002" && package.FileSize == 71694 &&
          package.RemotePath == "Master/shop_pr_prizes_202610220002.pack" &&
          package.FileHash == "39eb73a1ce6af73f335c9664f39224912623cb4e7b16fcf983001064a7308e76762be3f56299a9e1834f0b6e65a5c905643b305c8564d361219b86c372b414a5") ||
         // Native details look up the exact 9708 offer ID for all 30 tube jade characters.
         (package.PackageVersion == "202610300001" && package.FileSize == 73486 &&
          package.RemotePath == "Master/shop_pr_prizes_202610300001.pack" &&
          package.FileHash == "31c662d545df654bc3da45c5cba89c886048d6b9b1d203f32c40dc079c78d728971f2c0e581ae9e8ffd455ef973a4752e65cf0b67c06bf99080e80f2f431090d") ||
           (package.PackageVersion == "202611030101" && package.FileSize == 73486 &&
            package.RemotePath == "Master/shop_pr_prizes_202611030101.pack" &&
            package.FileHash == "b8393d26cfd813534ade88863f0efed182a794a41c208edbc264d6c4d268b608a3fe94c2cf63ce74480121a0ee4ded921c93069c7c3a545829baf0c5bcdfb880") ||
         (package.PackageVersion == "202611120201" && package.FileSize == 73486 &&
          package.RemotePath == "Master/shop_pr_prizes_202611120201.pack" &&
          package.FileHash == "18d91806674e061b7354bb4bdeaef971db254e17aacde46b32e708ffb4f5e45666b8b2ceb4c2c8048d92f1e61f6d2e014b80ccf7f58e1a99527ea6b91c053ebe") ||
         (package.PackageVersion == "202611180301" && package.FileSize == 73998 &&
          package.RemotePath == "Master/shop_pr_prizes_202611180301.pack" &&
          package.FileHash == "fe14eec7b5626dfd31a097f11ed236b066c044fe72371f6412955c1780c2efbf8abc472c151820117a613bc3fd19b0028235715d1ed224caa13efcf4b6a178ac"));

    private static bool IsOptionalUnitVoicePackage(ResourcePackage package)
    {
        var filePath = NormalizeRelativePath(package.FilePath);
        if (filePath is null ||
            !filePath.StartsWith(OptionalUnitVoiceRemotePathPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var unitId = filePath[OptionalUnitVoiceRemotePathPrefix.Length..];
        return unitId.Length == 7 &&
               unitId.All(character => character is >= '0' and <= '9') &&
               string.Equals(
                   package.FileName,
                   $"Sound_Voice_{unitId}",
                   StringComparison.Ordinal);
    }

    private static string? BuildExpectedRemotePath(ResourcePackage package)
    {
        var directory = NormalizeRelativePath(package.FilePath);
        var fileName = NormalizeRelativePath(package.FileName);
        if (directory is null || fileName is null)
        {
            return null;
        }

        return $"{directory}/{fileName}_{package.PackageVersion}.pack";
    }

    private static bool IsLowerHex(string? value, int expectedLength)
    {
        return value is not null &&
               value.Length == expectedLength &&
               value.All(character =>
                   character is >= '0' and <= '9' or >= 'a' and <= 'f');
    }

    private static string? NormalizeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            path.Contains('\\') ||
            path.StartsWith('/'))
        {
            return null;
        }

        var segments = path.Split('/');
        return segments.Length == 0 ||
               segments.Any(segment =>
                   string.IsNullOrEmpty(segment) ||
                   segment is "." or "..")
            ? null
            : string.Join('/', segments);
    }

    private sealed class ResourceSnapshotCounts
    {
        [JsonPropertyName("manifest_entries")]
        public int ManifestEntries { get; init; }

        [JsonPropertyName("archive_pack_entries")]
        public int ArchivePackEntries { get; init; }

        [JsonPropertyName("verified_packages")]
        public int VerifiedPackages { get; init; }

        [JsonPropertyName("missing_packages")]
        public int MissingPackages { get; init; }

        [JsonPropertyName("unmatched_packages")]
        public int UnmatchedPackages { get; init; }
    }

    private sealed class ResourceSnapshotFile
    {
        [JsonPropertyName("format_version")]
        public int FormatVersion { get; init; }

        [JsonPropertyName("archive_sha256")]
        public string ArchiveSha256 { get; init; } = string.Empty;

        [JsonPropertyName("counts")]
        public ResourceSnapshotCounts? Counts { get; init; }

        [JsonPropertyName("packages")]
        public List<ResourcePackage>? Packages { get; init; }
    }

    private sealed class ResourceOverrideSnapshotFile
    {
        [JsonPropertyName("format_version")]
        public int FormatVersion { get; init; }

        [JsonPropertyName("packages")]
        public List<ResourcePackage>? Packages { get; init; }
    }
}

public sealed class ResourcePackage
{
    [JsonIgnore]
    internal string? IdenticalBaseVersion { get; set; }

    [JsonPropertyName("file_name")]
    public string FileName { get; init; } = string.Empty;

    [JsonPropertyName("package_version")]
    public string PackageVersion { get; init; } = string.Empty;

    [JsonPropertyName("file_path")]
    public string FilePath { get; init; } = string.Empty;

    [JsonPropertyName("file_hash")]
    public string FileHash { get; init; } = string.Empty;

    [JsonPropertyName("file_size")]
    public long FileSize { get; init; }

    [JsonPropertyName("package_type")]
    public string PackageType { get; init; } = string.Empty;

    [JsonPropertyName("package_id")]
    public string PackageId { get; init; } = string.Empty;

    [JsonPropertyName("remote_path")]
    public string RemotePath { get; init; } = string.Empty;

    [JsonPropertyName("storage_path")]
    public string StoragePath { get; init; } = string.Empty;

    [JsonPropertyName("archive_member")]
    public string ArchiveMember { get; init; } = string.Empty;
}

public sealed record ResourceFile(
    ResourcePackage Package,
    string AbsolutePath);
