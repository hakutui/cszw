using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LostFlag.Server.Application;

/// <summary>
/// Verified 41802 unit and player curves with additional player ranks through 999.
/// </summary>
public sealed class BattleGrowthCatalog
{
    public const string FileName = "battle-growth-41802.json";
    public const string SchemaVersion = "lostflag-battle-growth-catalog/v1";
    public const string RevisionId = "battle-growth-41802";
    public const string CatalogState = "immutable_static_content_only";
    public const int ExpectedUnitLevelCount = 150;
    private const int OfficialPlayerRankCount = 150;
    public const int ExpectedPlayerRankCount = 999;

    private const string ExpectedCatalogFileSha256 =
        "a4aaa954ff7a0c6da21751ffa8f91f247786a81510bbf8a426bcad834f065a4b";
    private const string ExpectedResourceSnapshotArchiveSha256 =
        "af1ff006a07d32acf536c8c3d6a9543bdf453aba392588a06703771ae98c6431";
    private const string ExpectedUnitLevelsPackageSha512 =
        "34d65502944b1518225daa50176e8a4e483d6d773f2c84359af900d3d537fd6c5a60bf60938ae5763e7b5bbb9a5ed80fe7ccd24da7d3f97d2929f7f0f1051573";
    private const string ExpectedUserRanksPackageSha512 =
        "31cdaa0212737db6728ba8b48ad41d67e88cc9140f31d1bc96e4845ab8320fa0bf5b1a465a5f10b173a1b2a697b98ea218f10139d7b77744b0ac7dc9a82614e0";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly IReadOnlyDictionary<int, BattleGrowthUnitLevel> unitLevelsByLevel;
    private readonly IReadOnlyDictionary<int, BattleGrowthPlayerRank> playerRanksByRank;

    private BattleGrowthCatalog(CatalogDocument document)
    {
        SourceRevision = document.SourceRevision!;
        Counts = document.Counts! with { PlayerRanks = ExpectedPlayerRankCount };
        UnitLevels = ReadOnly(document.UnitLevels!);
        PlayerRanks = ExtendRanks(document.PlayerRanks!);
        unitLevelsByLevel = new ReadOnlyDictionary<int, BattleGrowthUnitLevel>(
            UnitLevels.ToDictionary(level => level.Level));
        playerRanksByRank = new ReadOnlyDictionary<int, BattleGrowthPlayerRank>(
            PlayerRanks.ToDictionary(rank => rank.Rank));
    }

    // Preserve the hash-verified original rows, including the independent unit curve.
    private static IReadOnlyList<BattleGrowthPlayerRank> ExtendRanks(IReadOnlyList<BattleGrowthPlayerRank> original)
    {
        var ranks = new List<BattleGrowthPlayerRank>(original);
        var exp = checked((int)original[^1].CumulativeExp);
        for (var rank = OfficialPlayerRankCount + 1; rank <= ExpectedPlayerRankCount; rank++)
        {
            var offset = rank - OfficialPlayerRankCount;
            var cost = Math.Min(2_400_000, 1_580_000 + (offset - 1) / 10 * 100_000);
            exp = checked(exp + cost);
            ranks.Add(new(rank, exp, original[^1].MaxStamina + offset / 2));
        }
        return ranks.AsReadOnly();
    }

    public BattleGrowthCatalogSourceRevision SourceRevision { get; }

    public BattleGrowthCatalogCounts Counts { get; }

    public IReadOnlyList<BattleGrowthUnitLevel> UnitLevels { get; }

    public IReadOnlyList<BattleGrowthPlayerRank> PlayerRanks { get; }

    public static BattleGrowthCatalog LoadFromContentRoot(string contentRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, "Content", FileName));
    }

    public static BattleGrowthCatalog Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var bytes = File.ReadAllBytes(path);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var document = JsonSerializer.Deserialize<CatalogDocument>(utf8.GetString(bytes), JsonOptions)
            ?? throw new InvalidOperationException("The battle growth catalog is empty.");
        Validate(document);

        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(actualHash, ExpectedCatalogFileSha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The battle growth catalog file does not match the approved immutable artifact.");
        }

        return new BattleGrowthCatalog(document);
    }

    public bool TryGetUnitLevel(int level, out BattleGrowthUnitLevel? unitLevel) =>
        unitLevelsByLevel.TryGetValue(level, out unitLevel);

    public bool TryGetPlayerRank(int rank, out BattleGrowthPlayerRank? playerRank) =>
        playerRanksByRank.TryGetValue(rank, out playerRank);

    private static void Validate(CatalogDocument document)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.RevisionId, RevisionId, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The battle growth catalog schema or state is not approved.");
        }

        ValidateSourceRevision(document.SourceRevision);
        if (document.Counts is null ||
            document.Counts.UnitLevels != ExpectedUnitLevelCount ||
            document.Counts.PlayerRanks != OfficialPlayerRankCount)
        {
            throw new InvalidOperationException("The battle growth catalog counts are not approved.");
        }

        ValidateUnitLevels(document.UnitLevels);
        ValidatePlayerRanks(document.PlayerRanks);
    }

    private static void ValidateSourceRevision(BattleGrowthCatalogSourceRevision? sourceRevision)
    {
        if (sourceRevision is null ||
            !string.Equals(
                sourceRevision.ResourceSnapshotArchiveSha256,
                ExpectedResourceSnapshotArchiveSha256,
                StringComparison.Ordinal) ||
            !IsExpectedSourceAsset(
                sourceRevision.UnitLevels,
                "Master/unit_levels_41802.pack",
                ExpectedUnitLevelsPackageSha512) ||
            !IsExpectedSourceAsset(
                sourceRevision.UserRanks,
                "Master/user_ranks_41802.pack",
                ExpectedUserRanksPackageSha512))
        {
            throw new InvalidOperationException("The battle growth catalog source revision is not approved.");
        }
    }

    private static bool IsExpectedSourceAsset(
        BattleGrowthCatalogSourceAsset? asset,
        string remotePath,
        string packageSha512) =>
        asset is not null &&
        string.Equals(asset.RemotePath, remotePath, StringComparison.Ordinal) &&
        string.Equals(asset.PackageVersion, "41802", StringComparison.Ordinal) &&
        string.Equals(asset.PackageSha512, packageSha512, StringComparison.Ordinal);

    private static void ValidateUnitLevels(IReadOnlyList<BattleGrowthUnitLevel>? levels)
    {
        if (levels is null || levels.Count != ExpectedUnitLevelCount ||
            levels.Any(level => level is null || level.CumulativeExp < 0) ||
            !levels.Select(level => level.Level).SequenceEqual(Enumerable.Range(1, ExpectedUnitLevelCount)))
        {
            throw new InvalidOperationException(
                "The battle growth catalog unit levels must be contiguous from 1 through 150.");
        }

        if (levels.Skip(1).Zip(levels, (current, previous) => current.CumulativeExp > previous.CumulativeExp)
            .Any(isIncreasing => !isIncreasing))
        {
            throw new InvalidOperationException(
                "The battle growth catalog unit cumulative EXP must be strictly increasing.");
        }

        if (levels[0].CumulativeExp != 0 || levels[1].CumulativeExp != 24 ||
            levels[2].CumulativeExp != 48 || levels[49].CumulativeExp != 95064 ||
            levels[149].CumulativeExp != 34066483)
        {
            throw new InvalidOperationException(
                "The battle growth catalog unit cumulative EXP landmarks are not official.");
        }
    }

    private static void ValidatePlayerRanks(IReadOnlyList<BattleGrowthPlayerRank>? ranks)
    {
        if (ranks is null || ranks.Count != OfficialPlayerRankCount ||
            ranks.Any(rank => rank is null || rank.CumulativeExp < 0 || rank.MaxStamina <= 0) ||
            !ranks.Select(rank => rank.Rank).SequenceEqual(Enumerable.Range(1, OfficialPlayerRankCount)))
        {
            throw new InvalidOperationException(
                "The battle growth catalog player ranks must be contiguous from 1 through 150.");
        }

        if (ranks.Skip(1).Zip(ranks, (current, previous) => current.CumulativeExp > previous.CumulativeExp)
            .Any(isIncreasing => !isIncreasing))
        {
            throw new InvalidOperationException(
                "The battle growth catalog player cumulative EXP must be strictly increasing.");
        }

        if (ranks.Skip(1).Zip(ranks, (current, previous) => current.MaxStamina >= previous.MaxStamina)
            .Any(isMonotonic => !isMonotonic))
        {
            throw new InvalidOperationException(
                "The battle growth catalog player max stamina must be monotonic.");
        }

        if (ranks[0].CumulativeExp != 0 || ranks[0].MaxStamina != 40 ||
            ranks[1].CumulativeExp != 1000 || ranks[1].MaxStamina != 42 ||
            ranks[30].CumulativeExp != 145000 || ranks[30].MaxStamina != 100 ||
            ranks[149].CumulativeExp != 62584000 || ranks[149].MaxStamina != 338)
        {
            throw new InvalidOperationException(
                "The battle growth catalog player rank landmarks are not official.");
        }
    }

    private static IReadOnlyList<T> ReadOnly<T>(IReadOnlyList<T> source) =>
        new ReadOnlyCollection<T>(source.ToArray());

    private sealed record CatalogDocument(
        string SchemaVersion,
        string RevisionId,
        string CatalogState,
        BattleGrowthCatalogSourceRevision? SourceRevision,
        BattleGrowthCatalogCounts? Counts,
        IReadOnlyList<BattleGrowthUnitLevel>? UnitLevels,
        IReadOnlyList<BattleGrowthPlayerRank>? PlayerRanks);
}

public sealed record BattleGrowthCatalogSourceRevision(
    string ResourceSnapshotArchiveSha256,
    BattleGrowthCatalogSourceAsset UnitLevels,
    BattleGrowthCatalogSourceAsset UserRanks);

public sealed record BattleGrowthCatalogSourceAsset(
    string RemotePath,
    string PackageVersion,
    string PackageSha512);

public sealed record BattleGrowthCatalogCounts(int UnitLevels, int PlayerRanks);

public sealed record BattleGrowthUnitLevel(int Level, long CumulativeExp);

public sealed record BattleGrowthPlayerRank(int Rank, long CumulativeExp, int MaxStamina);
