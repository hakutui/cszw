using System.Security.Cryptography;
using System.Text.Json;

namespace LostFlag.Server.Resources;

// Explicit local art additions; never mark the missing historical archives as recovered.
internal sealed class LaunchGachaUiRelease
{
    internal static readonly int[] PoolIds = CatalogInput.Read<int[]>("launch-pools");
    internal static readonly int[] Year2026PoolIds = CatalogInput.Read<int[]>("season-pools");
    internal static readonly int[] PlannedPoolIds = CatalogInput.Read<int[]>("scheduled-pools");
    public IReadOnlyList<ResourceFile> Files { get; private init; } = [];
    public IReadOnlySet<string> ReusedOriginalFileNames { get; private init; } = new HashSet<string>(StringComparer.Ordinal);

    public static LaunchGachaUiRelease Load(string manifestPath, string expectedDigest,
        IReadOnlySet<string> originalNames)
    {
        var raw = File.ReadAllBytes(manifestPath);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(raw)), expectedDigest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Gacha UI manifest digest mismatch.");
        using var document = JsonDocument.Parse(raw);
        var root = document.RootElement;
        var legacy = root.GetProperty("scope").GetString() == "bounded_offline_eight_gacha_ui_bundle_builder" &&
            root.GetProperty("provenance").GetString() == "local_chinese_synthetic_not_official_art";
        var expanded = root.GetProperty("scope").GetString() == "bounded_nine_gacha_ui_release" &&
            root.GetProperty("provenance").GetString() == "local_composite_original_characters_and_localized_titles";
        var withFestival = root.GetProperty("scope").GetString() == "bounded_ten_gacha_ui_release" &&
            root.GetProperty("provenance").GetString() == "local_composite_original_characters_and_localized_titles";
        var followup = root.GetProperty("scope").GetString() == "cumulative_followup_106_gacha_ui_release" &&
            root.GetProperty("provenance").GetString() == "local_composite_original_characters_and_localized_titles";
        var year2026 = root.GetProperty("scope").GetString() == "cumulative_year2026_gacha_ui_release" &&
            root.GetProperty("provenance").GetString() == "local_composite_original_characters_and_localized_titles";
        var rebalance = root.GetProperty("scope").GetString() == "cumulative_scheduled_92_gacha_ui_release" &&
            root.GetProperty("provenance").GetString() == "local_composite_original_characters_and_localized_titles";
        var scheduled = (root.GetProperty("scope").GetString() == "cumulative_scheduled_91_gacha_ui_release" || rebalance) &&
            root.GetProperty("provenance").GetString() == "local_composite_original_characters_and_localized_titles";
        if (root.GetProperty("format_version").GetInt32() != 1 || (!legacy && !expanded && !withFestival && !followup && !year2026 && !scheduled))
            throw new InvalidDataException("Unsupported local gacha UI manifest.");
        var packages = root.GetProperty("resources").Deserialize<List<ResourcePackage>>()
            ?? throw new InvalidDataException("Missing local gacha UI resources.");
        var requiredNames = PoolIds.Select(id => $"Gacha_{id}").ToHashSet(StringComparer.Ordinal);
        if (expanded || withFestival || followup || year2026 || scheduled) requiredNames.Add("Gacha_30001");
        if (withFestival || followup || year2026 || scheduled) requiredNames.Add("Gacha_90010");
        if (year2026) requiredNames.UnionWith(Year2026PoolIds.Select(id => $"Gacha_{id}"));
        if (scheduled) requiredNames.UnionWith(PlannedPoolIds.Select(id => $"Gacha_{id}"));
        if (rebalance) requiredNames.Add("Gacha_30199");
        var reusedNames = new HashSet<string>(StringComparer.Ordinal);
        if (followup || scheduled)
        {
            if (followup) requiredNames.UnionWith(Application.FollowupGachaCatalog.PoolIds.Select(id => $"Gacha_{id}"));
            // Original archives (including 30538/30539) remain owned by the
            // base snapshot. The cumulative addition must explicitly reuse them.
            var reused = root.GetProperty("reused_original_pool_ids").Deserialize<List<int>>()
                ?? throw new InvalidDataException("Missing original gacha reuse identities.");
            var expectedReuse = requiredNames.Where(originalNames.Contains).ToHashSet(StringComparer.Ordinal);
            if (reused.Count != expectedReuse.Count || !expectedReuse.SetEquals(reused.Select(id => $"Gacha_{id}")))
                throw new InvalidDataException("Invalid original gacha reuse identities.");
            requiredNames.ExceptWith(expectedReuse);
            reusedNames.UnionWith(expectedReuse);
        }
        if (packages.Count != requiredNames.Count || !requiredNames.SetEquals(packages.Select(p => p.FileName)))
            throw new InvalidDataException("Local gacha UI release must contain every distinct pool declared by its format.");
        var directory = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var files = new List<ResourceFile>();
        foreach (var package in packages)
        {
            var id = package.FileName["Gacha_".Length..];
            var path = $"Android/Gacha/{id}";
            if (originalNames.Contains(package.FileName) || package.FilePath != path ||
                package.StoragePath != $"Gacha/{id}/{package.FileName}.pack" ||
                package.RemotePath != $"{path}/{package.FileName}_{package.PackageVersion}.pack" ||
                package.PackageType != "1" || package.PackageId != "0" ||
                !long.TryParse(package.PackageVersion, out var version) || version <= 0 || package.FileSize <= 0)
                throw new InvalidDataException("Local gacha UI must preserve native addition identity.");
            var file = new FileInfo(Path.Combine(directory, package.StoragePath.Replace('/', Path.DirectorySeparatorChar)));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            for (var current = file.FullName; !string.Equals(current, directory, comparison); current = Path.GetDirectoryName(current)!)
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Local gacha UI path contains a link.");
            if (file.Length != package.FileSize) throw new InvalidDataException("Local gacha UI size mismatch.");
            using var stream = file.OpenRead();
            if (!string.Equals(Convert.ToHexString(SHA512.HashData(stream)), package.FileHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Local gacha UI digest mismatch.");
            files.Add(new ResourceFile(package, file.FullName));
        }
        return new LaunchGachaUiRelease { Files = files, ReusedOriginalFileNames = reusedNames };
    }
}
