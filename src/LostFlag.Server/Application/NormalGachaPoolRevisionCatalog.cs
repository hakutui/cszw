using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable ordinary-gacha snapshots derived from the approved prize catalog.
/// This catalog only describes historical pool contents; it never draws or grants prizes.
/// </summary>
public sealed class NormalGachaPoolRevisionCatalog
{
    public const string LegacyRevision = "lostflag-normal-gacha-master-57201/v1";

    private const string RevisionPrefix = "lostflag-normal-gacha-master-57201/";
    private static readonly TimeSpan MasterTimeOffset = TimeSpan.FromHours(9);
    private static readonly DateTimeOffset LegacyContentTime =
        new(2026, 4, 23, 13, 59, 59, MasterTimeOffset);
    private static readonly NormalGachaPrizeTier[] RequiredTiers =
    [
        NormalGachaPrizeTier.CharacterThreeStar,
        NormalGachaPrizeTier.CharacterTwoStar,
        NormalGachaPrizeTier.CharacterOneStar,
        NormalGachaPrizeTier.EquipmentThreeStar,
        NormalGachaPrizeTier.EquipmentTwoStar,
        NormalGachaPrizeTier.EquipmentOneStar
    ];

    private readonly IReadOnlyDictionary<string, NormalGachaPoolRevision> revisionsById;
    private readonly IReadOnlyList<NormalGachaPoolRevision> revisions;

    public NormalGachaPoolRevisionCatalog(NormalGachaPrizeCatalog prizeCatalog, LaunchGachaCatalog? launch = null)
    {
        ArgumentNullException.ThrowIfNull(prizeCatalog);

        var timedPrizes = prizeCatalog.Prizes
            .Select(prize => new TimedPrize(prize, ParseMasterTime(prize.PeriodStartTime)))
            .OrderBy(timedPrize => timedPrize.ContentTime)
            .ThenBy(timedPrize => timedPrize.Prize.GachaPrizeId)
            .ToArray();
        var builtRevisions = new List<NormalGachaPoolRevision>();
        var includedPrizes = new List<NormalGachaPrize>();

        foreach (var period in timedPrizes.GroupBy(timedPrize => timedPrize.ContentTime))
        {
            includedPrizes.AddRange(period.Select(timedPrize => timedPrize.Prize));
            builtRevisions.Add(CreateRevision(
                CreateRevisionId(period.Key),
                period.Key,
                includedPrizes));
        }

        if (builtRevisions.Count == 0)
        {
            throw new InvalidOperationException("The normal gacha prize catalog has no revision periods.");
        }

        revisions = ReadOnly(builtRevisions);
        var indexedRevisions = builtRevisions.ToDictionary(revision => revision.Id, StringComparer.Ordinal);
        indexedRevisions.Add(
            LegacyRevision,
            CreateRevision(LegacyRevision, LegacyContentTime, timedPrizes.Select(timedPrize => timedPrize.Prize)));
        if (launch is not null)
            foreach (var pool in launch.Pools)
                indexedRevisions.Add(pool.PoolRevision, pool.ToRevision());
        revisionsById = new ReadOnlyDictionary<string, NormalGachaPoolRevision>(indexedRevisions);
    }

    public bool TryGet(
        string? revisionId,
        [NotNullWhen(true)] out NormalGachaPoolRevision? revision)
    {
        if (string.IsNullOrWhiteSpace(revisionId))
        {
            revision = null;
            return false;
        }

        if (revisionsById.TryGetValue(revisionId, out var found))
        {
            revision = found;
            return true;
        }

        revision = null;
        return false;
    }

    public NormalGachaPoolRevision Require(string revisionId)
    {
        if (TryGet(revisionId, out var revision))
        {
            return revision;
        }

        throw new InvalidOperationException($"The normal gacha pool revision '{revisionId}' is not available.");
    }

    public IReadOnlyList<NormalGachaPoolRevision> List() => revisions;

    private static NormalGachaPoolRevision CreateRevision(
        string id,
        DateTimeOffset contentTime,
        IEnumerable<NormalGachaPrize> prizes)
    {
        var snapshot = prizes.ToArray();
        var tierCounts = RequiredTiers.ToDictionary(
            tier => tier,
            tier => snapshot.Count(prize => prize.Tier == tier));
        if (tierCounts.Any(entry => entry.Value == 0))
        {
            throw new InvalidOperationException(
                $"The normal gacha pool revision '{id}' is missing a required prize tier.");
        }

        return new NormalGachaPoolRevision(id, contentTime, snapshot, tierCounts);
    }

    private static string CreateRevisionId(DateTimeOffset contentTime)
    {
        var id = RevisionPrefix + contentTime.ToString(
            "yyyy-MM-dd'T'HH:mm:sszzz",
            CultureInfo.InvariantCulture);
        if (id.Length > 120 || id.Any(character => character > 0x7f))
        {
            throw new InvalidOperationException("The normal gacha pool revision ID is not portable.");
        }

        return id;
    }

    private static DateTimeOffset ParseMasterTime(string value)
    {
        var parsed = DateTime.ParseExact(
            value,
            "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None);
        return new DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified), MasterTimeOffset);
    }

    private static IReadOnlyList<T> ReadOnly<T>(IReadOnlyList<T> source) =>
        new ReadOnlyCollection<T>(source.ToArray());

    private sealed record TimedPrize(NormalGachaPrize Prize, DateTimeOffset ContentTime);
}

public sealed class NormalGachaPoolRevision
{
    internal NormalGachaPoolRevision(
        string id,
        DateTimeOffset contentTime,
        IReadOnlyList<NormalGachaPrize> prizes,
        IReadOnlyDictionary<NormalGachaPrizeTier, int> tierCounts,
        int poolId = 10001, LaunchGachaPool? launchPool = null)
    {
        Id = id;
        PoolId = poolId;
        LaunchPool = launchPool;
        ContentTime = contentTime;
        Prizes = new ReadOnlyCollection<NormalGachaPrize>(prizes.ToArray());
        PrizeCount = Prizes.Count;
        TierCounts = new ReadOnlyDictionary<NormalGachaPrizeTier, int>(
            tierCounts.ToDictionary(entry => entry.Key, entry => entry.Value));
    }

    public int PoolId { get; }

    public LaunchGachaPool? LaunchPool { get; }

    public string Id { get; }

    public DateTimeOffset ContentTime { get; }

    public int PrizeCount { get; }

    public IReadOnlyList<NormalGachaPrize> Prizes { get; }

    public IReadOnlyDictionary<NormalGachaPrizeTier, int> TierCounts { get; }
}
