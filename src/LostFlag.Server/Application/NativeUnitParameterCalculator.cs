using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

// Ordinary-mode CharacterDataBase Net* display inputs, not a replacement combat simulator.
// Equipment, active effects and mode-specific corrections are intentionally NOT Net* parameters.
internal sealed class NativeUnitParameterCalculator
{
    internal const string Revision =
        "native-unit-net-740/v2;units_57202;unit-ranks_57201;unit-promotions_57201";

    private readonly AlphaPlayableUnitCatalog units;
    internal AlphaPlayableUnitCatalog UnitCatalog => units;
    private readonly UnitRankUpCatalog ranks;
    private readonly UnitPromotionCatalog promotions;

    public NativeUnitParameterCalculator(
        AlphaPlayableUnitCatalog units, UnitRankUpCatalog ranks, UnitPromotionCatalog promotions)
    {
        ArgumentNullException.ThrowIfNull(units);
        ArgumentNullException.ThrowIfNull(ranks);
        ArgumentNullException.ThrowIfNull(promotions);
        if (units.SourceRevision.ResourceSnapshotArchiveSha256 != ranks.SourceRevision.ResourceSnapshotArchiveSha256 ||
            units.SourceRevision.ResourceSnapshotArchiveSha256 != promotions.SourceRevision.ResourceSnapshotArchiveSha256)
        {
            throw new InvalidOperationException("Native unit parameter catalogs must share the frozen resource snapshot.");
        }
        this.units = units;
        this.ranks = ranks;
        this.promotions = promotions;
    }

    public bool TryCalculate(PlayerUnitRecord unit, out NativeUnitParameters? result)
    {
        ArgumentNullException.ThrowIfNull(unit);
        result = null;
        if (unit.Level < 1 || unit.PromotionLevel < 0 ||
            !units.TryGetUnit(unit.UnitId, out var master) || master is null ||
            !ranks.TryGetState(unit.UnitId, unit.UnitRank, out var rank) || rank is null ||
            !promotions.TryGetUnit(unit.UnitId, out var promotionUnit) || promotionUnit is null ||
            unit.PromotionLevel > promotionUnit.MaximumPromotionLevel)
        {
            return false;
        }

        // The CURRENT promotion row contains the total bonus; do not sum transition history.
        if (!promotions.TryGetCurrentState(unit.UnitId, unit.PromotionLevel, out var promotion) ||
            promotion is null) return false;

        var stats = CalculateCore(master.BasicStats, master.GrowthStats, master.GrowthLevel,
            unit.Level, rank.StatAdditions, promotion.AdditionalMaxHp,
            promotion.AdditionalAttack, unit.SynonymMaxHp, unit.SynonymAttack);
        result = stats;
        return true;
    }

    internal static NativeUnitParameters CalculateCore(
        AlphaPlayableUnitStats basic, AlphaPlayableUnitStats growth, int growthLevel, int level,
        UnitRankStatAdditions rank, int promotionHp, int promotionAttack, int synonymHp, int synonymAttack)
    {
        // ARM64 BaseMaxHP uses signed 64-bit integer division; GrowthAttack uses float32 and floor.
        var growthHp = growthLevel == 0 ? 0 : checked((long)growth.MaxHp * level) / growthLevel;
        float growthAttack = (float)growth.Attack * level;
        growthAttack = growthLevel == 0 ? 0 : growthAttack / growthLevel;
        var baseHp = checked((long)basic.MaxHp + growthHp);
        var baseAttack = checked(basic.Attack + (int)MathF.Floor(growthAttack));
        // Preserve native operation order (ratio * 0.0001, then subtotal); decimal/integer division
        // or multiplying the subtotal by ratio first is not the same binary floating-point operation.
        var ratio = rank.Ratio * 0.0001d;
        var netHp = checked((long)Math.Floor(ratio * checked(baseHp + rank.MaxHp + promotionHp)) + synonymHp);
        var netAttack = checked((int)Math.Floor(ratio * checked(baseAttack + rank.Attack + promotionAttack)) + synonymAttack);
        return new NativeUnitParameters(baseHp, baseAttack, netHp, netAttack, Revision);
    }
}

internal sealed record NativeUnitParameters(
    long BaseMaxHp, int BaseAttack, long NetMaxHp, int NetAttack, string Revision);
