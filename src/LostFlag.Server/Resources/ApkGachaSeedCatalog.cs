using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace LostFlag.Server.Resources;

// Identity evidence shipped inside the APK; no server files are loaded or registered.
internal sealed class ApkGachaSeedCatalog
{
    public IReadOnlySet<string> FileNames { get; private init; } = FrozenSet<string>.Empty;
    public IReadOnlySet<string> ResourcePaths { get; private init; } = FrozenSet<string>.Empty;

    public static ApkGachaSeedCatalog Load(string manifestPath, string expectedDigest)
    {
        var raw = File.ReadAllBytes(manifestPath);
        if (!IsHex(expectedDigest, 64) || !string.Equals(
                Convert.ToHexString(SHA256.HashData(raw)), expectedDigest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("APK gacha seed manifest SHA-256 mismatch.");
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            RequireUniqueObject(root);
            if (ReadString(root, "schema_version") != "lostflag-apk-gacha-seed-candidate/v1" ||
                !root.TryGetProperty("package_count", out var count) || count.ValueKind != JsonValueKind.Number ||
                !count.TryGetInt32(out var expectedCount) ||
                expectedCount <= 0 || !root.TryGetProperty("resources", out var resources) ||
                resources.ValueKind != JsonValueKind.Array || resources.GetArrayLength() != expectedCount)
                throw new InvalidDataException("Unsupported or incomplete APK gacha seed manifest.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in resources.EnumerateArray())
            {
                RequireUniqueObject(entry);
                if (!entry.TryGetProperty("pool_id", out var pool) || pool.ValueKind != JsonValueKind.Number ||
                    !pool.TryGetInt32(out var poolId) || poolId <= 0)
                    throw new InvalidDataException("Invalid APK gacha seed pool identity.");
                var id = poolId.ToString(CultureInfo.InvariantCulture);
                var name = $"Gacha_{id}";
                var storage = $"Gacha/{id}/{name}.pack";
                var version = ReadString(entry, "package_version");
                if (ReadString(entry, "file_name") != name ||
                    ReadString(entry, "package_versions_key") != name ||
                    ReadString(entry, "cache_relative_path") != storage ||
                    ReadString(entry, "apk_asset_path") != $"lostflag-gacha-seed/{storage}" ||
                    string.IsNullOrEmpty(version) || version.Any(c => c is < '0' or > '9') ||
                    !long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var numericVersion) ||
                    numericVersion <= 0 || !IsHex(ReadString(entry, "file_hash"), 128) ||
                    !entry.TryGetProperty("file_size", out var size) || size.ValueKind != JsonValueKind.Number ||
                    !size.TryGetInt64(out var fileSize) || fileSize <= 0 ||
                    !names.Add(name) || !paths.Add($"Android/Gacha/{id}"))
                    throw new InvalidDataException("Invalid or duplicate APK gacha seed resource identity.");
            }
            return new ApkGachaSeedCatalog
            {
                FileNames = names.ToFrozenSet(StringComparer.Ordinal),
                ResourcePaths = paths.ToFrozenSet(StringComparer.Ordinal)
            };
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Invalid APK gacha seed manifest JSON.", exception);
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsHex(string? value, int length) => value is not null && value.Length == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private static void RequireUniqueObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            element.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() !=
            element.EnumerateObject().Count())
            throw new InvalidDataException("APK gacha seed manifest must contain unambiguous objects.");
    }
}
