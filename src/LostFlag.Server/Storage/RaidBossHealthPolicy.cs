namespace LostFlag.Server.Storage;

internal static class RaidBossHealthPolicy
{
    private sealed record Parameters(long BaseHp, long Growth);
    private static readonly Lazy<Dictionary<long, Parameters>> Table = new(() =>
        CatalogInput.Read<Dictionary<long, Parameters>>("raid-health"));

    internal static long Calculate(RaidChallenge challenge, RaidPhase phase, RecoveredRaidCatalog catalog)
    {
        var unit = catalog.Unit(phase.UnitId);
        if (!Table.Value.TryGetValue(unit.UnitId, out var stats) || stats.BaseHp <= 0 || stats.Growth < 0)
            throw new InvalidOperationException("Raid boss base parameters are not recovered.");
        var growth = catalog.Growth(unit.GrowthGroupId);
        if (challenge.Level < growth.LevelStart || challenge.Level > growth.LevelEnd)
            throw new InvalidOperationException("Raid boss growth range does not cover this challenge.");
        var level = checked((long)challenge.Level + challenge.Zone.InternalLevel);
        return checked(stats.BaseHp + stats.Growth * level / 1000 + growth.GrowthMaxHpValue * level);
    }
}
