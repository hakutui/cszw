using System.Numerics;
using System.Text.Json;
using LostFlag.Server.Configuration;

namespace LostFlag.Server.Storage;

// Wiki p0940/p0429: only the team that clears each phase earns its point effects.
internal sealed class RaidContributionCatalog
{
    private readonly Effect[] effects;
    private RaidContributionCatalog(Document document)
    {
        effects = document.Effects;
        if (document.Revision != "raid-contribution-effects-740/v1" || effects.Length != 153 ||
            effects.Select(e => e.Id).Distinct().Count() != 153 ||
            effects.Select(e => (e.RaidId, e.AnyType, e.AnyId)).Distinct().Count() != 153 ||
            effects.Any(e => e.RaidId is < 1 or > 17 || e.AnyType is not (10 or 20) || e.AnyId <= 0 ||
                e.BonusBasisPoints is not (2000 or 5000) || e.StartsAfterSeconds < 0 ||
                e.EndsAfterSeconds <= e.StartsAfterSeconds || e.EndsAfterSeconds > e.NativePeriodSeconds))
            throw new InvalidDataException("Native raid contribution effects are invalid.");
    }

    internal static RaidContributionCatalog Load()
    {
        using var stream = typeof(RaidContributionCatalog).Assembly.GetManifestResourceStream("LostFlag.RaidContributionEffects")
            ?? throw new InvalidDataException("Native raid contribution effects are missing.");
        return new(JsonSerializer.Deserialize<Document>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!);
    }

    internal long Bonus(int raidId, IEnumerable<int> units, IEnumerable<int> equipment,
        RaidWindow? window = null, DateTimeOffset now = default)
    {
        bool Active(Effect e) => window is null || now >= window.Start && now < window.BattleEnd &&
            (BigInteger)(now - window.Start).Ticks * e.NativePeriodSeconds >= (BigInteger)e.StartsAfterSeconds * (window.BattleEnd - window.Start).Ticks &&
            (BigInteger)(now - window.Start).Ticks * e.NativePeriodSeconds < (BigInteger)e.EndsAfterSeconds * (window.BattleEnd - window.Start).Ticks;
        var selected = effects.Where(e => e.RaidId == raidId && Active(e)).ToArray();
        return checked(units.Distinct().Sum(id => selected.Where(e => e.AnyType == 10 && e.AnyId == id).Sum(e => (long)e.BonusBasisPoints)) +
            equipment.Sum(id => selected.Where(e => e.AnyType == 20 && e.AnyId == id).Sum(e => (long)e.BonusBasisPoints)));
    }

    internal static long Apply(long basic, long bonus) => checked(basic + (long)((BigInteger)basic * bonus / 10000));
    private sealed record Document(string Revision, Effect[] Effects);
    private sealed record Effect(int Id, int RaidId, int AnyType, int AnyId, int BonusBasisPoints,
        int StartsAfterSeconds, int EndsAfterSeconds, int NativePeriodSeconds);
}
