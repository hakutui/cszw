using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Resources;

public sealed class ResourcePackageService(
    ResourceCatalog catalog,
    IOptions<ResourceCatalogOptions> options,
    IOptions<PublicBetaOptions> publicBetaOptions,
    ReleaseManifestService releaseManifest,
    ILogger<ResourcePackageService> logger,
    IOptionsMonitor<LaunchGachaOptions>? launchGachaOptions = null,
    TimeProvider? timeProvider = null)
{
    public const int MaxPackageTypeIds = 4096;
    public const int MaxInstalledPackages = 20000;

    public JsonObject BuildResponse(JsonObject requestBody) => BuildResponse(requestBody, 0);

    public JsonObject BuildResponse(JsonObject requestBody, int clientVersion)
    {
        var installedVersions = requestBody["package_versions"] as JsonObject
            ?? throw InvalidRequest("package_versions must be an object.");
        if (installedVersions.Count > MaxInstalledPackages)
        {
            throw InvalidRequest(
                $"package_versions cannot contain more than {MaxInstalledPackages} entries.");
        }

        var requestFilter = ParseRequestFilter(requestBody);
        var projectRelease = publicBetaOptions.Value.Enabled;
        var packages = new JsonArray();
        long responseBytes = 0;
        var availablePackages = catalog.GetDownloadPackages(projectRelease, clientVersion);
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var activeGachaPools = ResolveActiveGachaPools(now);
        var candidateCount = availablePackages.Count;
        var availablePackageTypes = availablePackages
            .Select(package => package.PackageType)
            .Where(packageType => !string.IsNullOrEmpty(packageType))
            .ToHashSet(StringComparer.Ordinal);
        var rejectedByType = 0;
        var rejectedCurrent = 0;
        var rejectedBySchedule = 0;
        var rejectedClientBundled = 0;
        foreach (var package in availablePackages)
        {
            // This exact release moves into client 1.9.3. Keep its catalog
            // entries and static URLs for clients already downloading it,
            // but do not advertise the 17 MB batch to other installations.
            // A later script version must remain eligible for normal updates.
            if (package.PackageVersion == "2026102801" &&
                package.FilePath == "Master" &&
                package.FileName.StartsWith("StoryData/", StringComparison.Ordinal) &&
                package.FileName.EndsWith("/direction", StringComparison.Ordinal) &&
                package.StoragePath == "storyvoice-native-20261028/" + package.FileName + "_2026102801.pack")
            {
                rejectedClientBundled++;
                continue;
            }

            // Public Beta installs the verified base snapshot offline. The
            // runtime endpoint may only return explicitly versioned project
            // overrides; never turn a missing native manifest into the full
            // original multi-gigabyte catalog. The top-level resource version
            // selects the project chain; per-package version/hash state still
            // decides whether each override must be downloaded.
            if (!MatchesRequest(package, requestFilter, availablePackageTypes))
            {
                rejectedByType++;
                continue;
            }

            if (catalog.IsGachaUiPackage(package) &&
                activeGachaPools is not null &&
                (!TryGetGachaPoolId(package, out var poolId) || !activeGachaPools.Contains(poolId)))
            {
                rejectedBySchedule++;
                continue;
            }

            if (IsCurrent(package, installedVersions))
            {
                rejectedCurrent++;
                continue;
            }

            packages.Add(ToJson(package));
            responseBytes += package.FileSize;
        }

        logger.LogInformation(
            "Resource diff installed={InstalledCount} types={PackageTypeCount} ids={PackageIdCount} returned={ReturnedCount} bytes={ReturnedBytes} request_types={RequestTypes} request_id_sample={RequestIdSample} installed_sample={InstalledSample} candidates={CandidateCount} rejected_type={RejectedByType} rejected_current={RejectedCurrent} rejected_schedule={RejectedBySchedule} active_gacha={ActiveGacha}",
            installedVersions.Count,
            requestFilter.PackageTypeCount,
            requestFilter.PackageIdCount,
            packages.Count,
            responseBytes,
            FormatRequestTypes(requestFilter),
            FormatSample(requestFilter.Groups.SelectMany(group => group.PackageIds)),
            FormatSample(installedVersions.Select(property => property.Key)),
            candidateCount,
            rejectedByType,
            rejectedCurrent,
            rejectedBySchedule,
            FormatSample(activeGachaPools?.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)) ?? []));

        if (rejectedClientBundled > 0)
        {
            logger.LogInformation("Resource diff client_bundled_directions={Count}", rejectedClientBundled);
        }

        if (packages.Count == 0 && candidateCount > 0 && rejectedBySchedule == 0 && rejectedClientBundled == 0)
        {
            logger.LogWarning(
                "Resource diff returned nothing candidates={CandidateCount} request_types={RequestTypes} candidate_types={CandidateTypes}",
                candidateCount,
                FormatRequestTypes(requestFilter),
                FormatSample(availablePackages.Select(package => package.PackageType)));
        }

        var version = releaseManifest.Current;
        return new JsonObject
        {
            ["product_version"] = version?.ProductVersion ?? publicBetaOptions.Value.ProductVersion,
            ["client_version"] = version?.ClientVersion ?? publicBetaOptions.Value.ClientVersion,
            ["resource_version"] = catalog.GetProtocolResourceVersion(version?.ResourceVersion ?? publicBetaOptions.Value.ResourceVersion, clientVersion),
            ["translation_revision"] = version?.EffectiveTranslationRevision ?? publicBetaOptions.Value.TranslationRevision,
            ["packages"] = packages,
            ["resource_download_url_encrypt_version"] =
                options.Value.DownloadUrlEncryptStartVersion.ToString()
        };
    }

    private static string FormatRequestTypes(ResourceRequestFilter requestFilter)
    {
        return requestFilter.Groups.Count == 0
            ? "-"
            : FormatSample(requestFilter.Groups.Select(group => group.PackageType ?? "*"), "*");
    }

    private static string FormatSample(IEnumerable<string> values, string emptyValue = "-")
    {
        var sample = values
            .Select(value => string.IsNullOrEmpty(value) ? "*" : value)
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToArray();
        return sample.Length == 0 ? emptyValue : string.Join(',', sample);
    }

    private static ResourceRequestFilter ParseRequestFilter(JsonObject requestBody)
    {
        if (requestBody.TryGetPropertyValue("resourceRequest", out var resourceRequestNode))
        {
            var nestedRequest = resourceRequestNode as JsonObject
                ?? throw InvalidRequest("resourceRequest must be an object.");
            var requestedIdValues = nestedRequest["package_type_ids"] as JsonArray
                ?? throw InvalidRequest("resourceRequest.package_type_ids must be an array.");
            ValidateRequestedCount(requestedIdValues);

            var packageType = nestedRequest.ContainsKey("package_type")
                ? ReadRequiredString(
                    nestedRequest["package_type"],
                    "resourceRequest.package_type must be scalar.")
                : null;
            return new ResourceRequestFilter(
                [new ResourceRequestGroup(
                    packageType,
                    ReadRequiredStringSet(
                        requestedIdValues,
                        "resourceRequest.package_type_ids"))]);
        }

        var runtimeRequests = requestBody["package_type_ids"] as JsonArray
            ?? throw InvalidRequest(
                "package_type_ids must be an array when resourceRequest is absent.");
        ValidateRequestedCount(runtimeRequests);

        var requestGroups = new List<ResourceRequestGroup>(runtimeRequests.Count);
        var totalNestedIds = 0;
        foreach (var request in runtimeRequests)
        {
            if (request is not JsonObject requestObject)
            {
                requestGroups.Add(new ResourceRequestGroup(
                    ReadRequiredString(
                        request,
                        "Each package_type_ids entry must contain a scalar type."),
                    new HashSet<string>(StringComparer.Ordinal)));
                continue;
            }

            if (requestObject.ContainsKey("type"))
            {
                // Native 7.4.0 sends { type, ids }, including chapter IDs for
                // optional story voice. Dropping ids turns that chapter query
                // into an unrestricted hot-fix diff and a bogus voice size.
                var nativeIds = requestObject.ContainsKey("ids")
                    ? requestObject["ids"] as JsonArray
                        ?? throw InvalidRequest("Each package_type_ids entry ids must be an array.")
                    : null;
                if (nativeIds is not null)
                {
                    if (totalNestedIds > MaxPackageTypeIds - nativeIds.Count)
                    {
                        throw InvalidRequest(
                            $"Nested package_type_ids cannot contain more than {MaxPackageTypeIds} values in total.");
                    }

                    totalNestedIds += nativeIds.Count;
                }

                requestGroups.Add(new ResourceRequestGroup(
                    ReadRequiredString(
                        requestObject["type"],
                        "Each package_type_ids entry type must be scalar."),
                    nativeIds is null
                        ? new HashSet<string>(StringComparer.Ordinal)
                        : ReadRequiredStringSet(nativeIds, "Each package_type_ids entry ids")));
                continue;
            }

            var packageType = ReadRequiredString(
                requestObject["package_type"],
                "Each package_type_ids entry package_type must be scalar.");
            var packageIds = requestObject["package_type_ids"] as JsonArray
                ?? throw InvalidRequest(
                    "Each package_type_ids entry package_type_ids must be an array.");
            if (totalNestedIds > MaxPackageTypeIds - packageIds.Count)
            {
                throw InvalidRequest(
                    $"Nested package_type_ids cannot contain more than " +
                    $"{MaxPackageTypeIds} values in total.");
            }

            totalNestedIds += packageIds.Count;
            requestGroups.Add(new ResourceRequestGroup(
                packageType,
                ReadRequiredStringSet(
                    packageIds,
                    "Each package_type_ids entry package_type_ids")));
        }

        return new ResourceRequestFilter(requestGroups);
    }

    private static void ValidateRequestedCount(JsonArray requestedValues)
    {
        if (requestedValues.Count > MaxPackageTypeIds)
        {
            throw InvalidRequest(
                $"package_type_ids cannot contain more than {MaxPackageTypeIds} values.");
        }
    }

    private static bool MatchesRequest(
        ResourcePackage package,
        ResourceRequestFilter requestFilter,
        IReadOnlySet<string> availablePackageTypes)
    {
        return requestFilter.Groups.Count == 0 ||
               requestFilter.Groups.Any(group =>
                   MatchesPackageType(
                       group.PackageType,
                       package.PackageType,
                       availablePackageTypes) &&
                   (group.PackageIds.Count == 0 ||
                    group.PackageIds.Contains(package.PackageId)));
    }

    /// <summary>
    /// The resource snapshot labels every package with package_type "1", but
    /// the native 7.4.0 client also asks for type "2" on some screens. Matching
    /// those requests strictly rejected the entire catalog and the client ended
    /// up with no item icons and no hot-fix packages at all. A requested type
    /// the catalog never publishes is therefore treated as "no type
    /// restriction"; a type the catalog does publish is still matched exactly,
    /// so existing type "1" traffic is unaffected.
    /// </summary>
    private static bool MatchesPackageType(
        string? requestedPackageType,
        string packageType,
        IReadOnlySet<string> availablePackageTypes)
    {
        if (string.IsNullOrEmpty(requestedPackageType) ||
            !availablePackageTypes.Contains(requestedPackageType))
        {
            return true;
        }

        return string.Equals(requestedPackageType, packageType, StringComparison.Ordinal);
    }

    private static bool IsCurrent(ResourcePackage package, JsonObject? installedVersions)
    {
        var installed = installedVersions?[package.FileName];
        var installedVersion = installed is JsonObject installedPackage
            ? ReadString(installedPackage["package_version"])
            : ReadString(installed);
        if (installed is JsonObject packageWithHash &&
            !string.Equals(
                ReadString(packageWithHash["file_hash"]),
                package.FileHash,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return long.TryParse(installedVersion, out var parsedInstalledVersion) &&
               long.TryParse(package.IdenticalBaseVersion ?? package.PackageVersion, out var packageVersion) &&
               (package.FilePath == "Master" && package.FileName is
                   "events" or "event_groups" or "banners" or "stages" or "chapters" or "episodes" or
                   "event_effectivenesses" or "missions" or "mission_groups" or "shop_categories" or
                   "drop_boxes" or "totalwars" or "raids" or "items" or "event_stages"
                   ? parsedInstalledVersion == packageVersion || installedVersion == package.PackageVersion
                   : parsedInstalledVersion >= packageVersion);
    }

    private IReadOnlySet<int>? ResolveActiveGachaPools(DateTimeOffset now)
    {
        // The hosted application always registers the monitor. Direct legacy
        // callers may omit it, in which case no schedule gate is applied.
        if (launchGachaOptions is null)
        {
            return null;
        }

        var schedules = launchGachaOptions.CurrentValue.Pools;
        var duplicatePoolIds = schedules
            .GroupBy(schedule => schedule.PoolId)
            .Where(group => group.Count() != 1)
            .Select(group => group.Key)
            .ToHashSet();
        return schedules
            .Where(schedule => schedule.Enabled &&
                !duplicatePoolIds.Contains(schedule.PoolId) &&
                schedule.StartsAtUtc.Offset == TimeSpan.Zero &&
                schedule.EndsAtUtc.Offset == TimeSpan.Zero &&
                schedule.StartsAtUtc < schedule.EndsAtUtc &&
                schedule.StartsAtUtc <= now && now < schedule.EndsAtUtc)
            .Select(schedule => schedule.PoolId)
            .ToHashSet();
    }

    private static bool TryGetGachaPoolId(ResourcePackage package, out int poolId)
    {
        const string prefix = "Gacha_";
        if (!package.FileName.StartsWith(prefix, StringComparison.Ordinal) ||
            !int.TryParse(package.FileName[prefix.Length..], out poolId) ||
            poolId <= 0)
        {
            poolId = 0;
            return false;
        }

        return true;
    }

    private static JsonObject ToJson(ResourcePackage package)
    {
        return new JsonObject
        {
            ["file_name"] = package.FileName,
            ["package_version"] = package.PackageVersion,
            ["file_path"] = package.FilePath,
            ["file_hash"] = package.FileHash,
            ["file_size"] = package.FileSize.ToString(),
            ["package_type"] = package.PackageType,
            ["package_id"] = package.PackageId
        };
    }

    private static HashSet<string> ReadRequiredStringSet(
        JsonArray values,
        string fieldName)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            result.Add(ReadRequiredString(
                value,
                $"{fieldName} values must be scalar."));
        }

        return result;
    }

    private static string ReadRequiredString(JsonNode? value, string message)
    {
        var stringValue = ReadString(value);
        return !string.IsNullOrEmpty(stringValue)
            ? stringValue
            : throw InvalidRequest(message);
    }

    private static string? ReadString(JsonNode? value)
    {
        if (value is not JsonValue jsonValue)
        {
            return null;
        }

        if (jsonValue.TryGetValue<string>(out var stringValue))
        {
            return stringValue;
        }

        if (jsonValue.TryGetValue<long>(out var longValue))
        {
            return longValue.ToString();
        }

        return jsonValue.TryGetValue<double>(out var doubleValue)
            ? doubleValue.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;
    }

    private static ProtocolException InvalidRequest(string message)
    {
        return new ProtocolException("invalid_resource_request", message);
    }

    private sealed record ResourceRequestFilter(
        IReadOnlyList<ResourceRequestGroup> Groups)
    {
        public int PackageTypeCount => Groups.Count(group =>
            !string.IsNullOrEmpty(group.PackageType));

        public int PackageIdCount => Groups.Sum(group => group.PackageIds.Count);
    }

    private sealed record ResourceRequestGroup(
        string? PackageType,
        ISet<string> PackageIds);
}
