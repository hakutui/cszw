using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LostFlag.Server.Resources;

// A separate overlay: no changes to base/translated resource counts or ContentRelease gates.
internal sealed partial class StoryVoiceRelease
{
    public string ReleaseId { get; private init; } = "";
    public IReadOnlyList<ResourcePackage> Packages { get; private init; } = [];
    public IReadOnlyDictionary<string, ResourceFile> Files { get; private init; } =
        new Dictionary<string, ResourceFile>(StringComparer.Ordinal);

    public static StoryVoiceRelease Load(string manifestPath, string expectedSha256, bool enabled)
    {
        var raw = File.ReadAllBytes(manifestPath);
        if (!Hash256().IsMatch(expectedSha256) ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(raw)), expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("VoiceRelease manifest digest mismatch.");
        using var json = JsonDocument.Parse(raw);
        var root = json.RootElement;
        if (root.GetProperty("schema_version").GetString() != "lostflag-synthetic-voice-release/v2" ||
            root.GetProperty("audio_origin").GetString() != "gpt_sovits_synthetic_not_official_source" ||
            root.GetProperty("content_release_mutated").GetBoolean())
            throw new InvalidDataException("Unsupported synthetic VoiceRelease.");
        var releaseId = root.GetProperty("release_id").GetString() ?? "";
        var sourceHash = root.GetProperty("source_sha256").GetString() ?? "";
        if (!Hash256().IsMatch(sourceHash) || !releaseId.EndsWith("-" + sourceHash[..16], StringComparison.Ordinal))
            throw new InvalidDataException("VoiceRelease identity is not bound to its source content.");
        var directory = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var active = ReadPackages(root.GetProperty("packages"), directory, false, enabled);
        var silent = ReadPackages(root.GetProperty("rollback_packages"), directory, true);
        var activeDirections = active.Where(p => DirectionName().IsMatch(p.Package.FileName))
            .Select(p => p.Package.FileName).ToHashSet(StringComparer.Ordinal);
        if (!activeDirections.SetEquals(silent.Select(p => p.Package.FileName)))
            throw new InvalidDataException("VoiceRelease rollback does not cover every active direction.");
        var audioEpisodes = active.Where(p => VoiceName().IsMatch(p.Package.FileName))
            .Select(p => VoiceName().Match(p.Package.FileName).Groups[1].Value);
        if (audioEpisodes.Any(id => !activeDirections.Contains($"StoryData/{id}/direction")))
            throw new InvalidDataException("StoryVoice bundle has no matching safe direction overlay.");
        var files = new Dictionary<string, ResourceFile>(StringComparer.Ordinal);
        foreach (var item in enabled ? active : silent)
            if (!files.TryAdd(item.Package.RemotePath, item))
                throw new InvalidDataException("Duplicate VoiceRelease remote path.");
        return new StoryVoiceRelease { ReleaseId = releaseId,
            Packages = (enabled ? active : silent).Select(f => f.Package).ToArray(), Files = files };
    }

    private static IReadOnlyList<ResourceFile> ReadPackages(JsonElement element, string directory, bool silent, bool verifyContent = true)
    {
        var packages = element.Deserialize<List<ResourcePackage>>() ?? throw new InvalidDataException("Missing voice packages.");
        if (packages.Count == 0 || packages.Count > 4096)
            throw new InvalidDataException("Invalid voice package count.");
        var files = new List<ResourceFile>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in packages)
        {
            var voice = VoiceName().Match(package.FileName);
            var direction = DirectionName().Match(package.FileName);
            if ((!voice.Success && !direction.Success) || (silent && !direction.Success) ||
                !names.Add(package.FileName) || !long.TryParse(package.PackageVersion, out var version) || version <= 0 ||
                package.PackageType != "1" || package.PackageId != "0" || package.FileSize <= 0 ||
                !Hash512().IsMatch(package.FileHash))
                throw new InvalidDataException("Invalid or duplicate VoiceRelease package identity.");
            var filePath = voice.Success ? $"Android/Sound/StoryVoice/{voice.Groups[1].Value}" : "Master";
            if (package.FilePath != filePath || package.RemotePath != $"{filePath}/{package.FileName}_{package.PackageVersion}.pack")
                throw new InvalidDataException("VoiceRelease package path does not match native identity.");
            if (Path.IsPathRooted(package.StoragePath) || package.StoragePath.Contains(':') ||
                package.StoragePath.Replace('\\', '/').Split('/').Any(p => p is ".." or "." or ""))
                throw new InvalidDataException("Unsafe VoiceRelease storage path.");
            var path = Path.GetFullPath(Path.Combine(directory, package.StoragePath.Replace('/', Path.DirectorySeparatorChar)));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!path.StartsWith(directory + Path.DirectorySeparatorChar, comparison))
                throw new InvalidDataException("VoiceRelease path leaves its root.");
            if (!verifyContent)
            {
                files.Add(new ResourceFile(package, path));
                continue;
            }
            // Reject links anywhere in the package path, not just a linked final file.
            for (var current = path; !string.Equals(current, directory, comparison); current = Path.GetDirectoryName(current)!)
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("VoiceRelease package path contains a link.");
            var info = new FileInfo(path);
            if (info.Length != package.FileSize) throw new InvalidDataException("VoiceRelease file size mismatch.");
            using var stream = info.OpenRead();
            if (!string.Equals(Convert.ToHexString(SHA512.HashData(stream)), package.FileHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("VoiceRelease file digest mismatch.");
            files.Add(new ResourceFile(package, path));
        }
        return files;
    }

    [GeneratedRegex("^Sound_StoryVoice_([1-9][0-9]*)$")]
    private static partial Regex VoiceName();
    [GeneratedRegex("^StoryData/([1-9][0-9]*)/direction$")]
    private static partial Regex DirectionName();
    [GeneratedRegex("^[a-f0-9]{64}$")]
    private static partial Regex Hash256();
    [GeneratedRegex("^[a-f0-9]{128}$")]
    private static partial Regex Hash512();
}
