using System.Numerics;
using System.Text.Json;

namespace LostFlag.Server.Storage;

internal sealed class TotalWarEventBoostCatalog
{
    internal const string Revision = "native-totalwar-event-boosts-740/v1";
    internal IReadOnlyList<TotalWarEventBoost> Effects { get; }

    private TotalWarEventBoostCatalog(Document document)
    {
        Effects = document.Effects;
        if (document.Revision != Revision || Effects.Count != 141 || Effects.Select(e => e.Id).Distinct().Count() != 141 ||
            !Effects.GroupBy(e => e.Period).OrderBy(g => g.Key).Select(g => (g.Key, g.Count()))
                .SequenceEqual(new[] { (1, 27), (2, 27), (3, 27), (4, 30), (5, 30) }) ||
            Effects.Any(e => e.AnyType is not (10 or 20) || e.AnyId <= 0 || e.EffectId <= 0 ||
                e.EffectType is not (20 or 30 or 40 or 50) || e.Value < 10000))
            throw new InvalidDataException("The native Total War effect catalog is invalid.");
    }

    internal static TotalWarEventBoostCatalog Load()
    {
        using var stream = typeof(TotalWarEventBoostCatalog).Assembly.GetManifestResourceStream("LostFlag.TotalWarEventBoosts")
            ?? throw new InvalidDataException("Native Total War effects are missing.");
        return new(JsonSerializer.Deserialize<Document>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!);
    }

    internal IEnumerable<TotalWarEventBoost> For(int period, int anyType, int anyId, int effectType) =>
        Effects.Where(e => e.Period == period && e.AnyType == anyType && e.AnyId == anyId && e.EffectType == effectType);

    internal int ExtraDrops(int period, IEnumerable<int> units, IEnumerable<int> equipments) => checked(
        units.Sum(id => For(period, 10, id, 30).Sum(e => e.Value / 10000)) +
        equipments.Sum(id => For(period, 20, id, 30).Sum(e => e.Value / 10000)));

    // Native TotalWarRewardConfirmWindow selects owned point effects, separately
    // from the actual field roster used for extra drop boxes.
    internal long ContributionBasisPoints(int period, IEnumerable<int> units, IEnumerable<int> equipments,
        int fieldCount, int extraEquipmentSlots = 0, int? guestUnit = null, IEnumerable<int>? guestEquipments = null)
    {
        static long Best(IEnumerable<TotalWarEventBoost> effects, int limit) => effects
            .OrderByDescending(e => e.Grade).ThenByDescending(e => e.Value).ThenBy(e => e.AnyId)
            .Take(limit).Sum(e => (long)e.Value - 10000);
        var unitEffects = units.Distinct().SelectMany(id => For(period, 10, id, 20));
        if (guestUnit is { } guest) unitEffects = unitEffects.Concat(For(period, 10, guest, 20));
        return checked(Best(unitEffects, fieldCount * 5 + 1) +
            Best(equipments.Concat(guestEquipments ?? []).SelectMany(id => For(period, 20, id, 20)), fieldCount * 10 + extraEquipmentSlots + 2));
    }

    internal static long ApplyContribution(long basic, long bonusBasisPoints) =>
        checked(basic + (long)((BigInteger)basic * bonusBasisPoints / 10000));

    // Character/actual equipment combat containers floor after each multiplier;
    // the displayed character container floors after the full float32 sequence.
    internal long ApplyStat(int period, int anyType, int anyId, int effectType, long value, bool perStep)
    {
        var applicable = For(period, anyType, anyId, effectType).ToArray();
        if (applicable.Length == 0) return value;
        float result = value;
        foreach (var effect in applicable)
        {
            result *= effect.Value / 10000f;
            if (perStep) result = MathF.Floor(result);
        }
        return checked((long)MathF.Floor(result));
    }

    private sealed record Document(string Revision, TotalWarEventBoost[] Effects);
}

internal sealed record TotalWarEventBoost(int Id, int Period, int AnyType, int AnyId,
    int EffectId, int EffectType, int Value, int Grade);
