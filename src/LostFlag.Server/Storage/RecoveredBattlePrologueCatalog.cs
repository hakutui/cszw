namespace LostFlag.Server.Storage;
public static class RecoveredBattlePrologueCatalog
{
    private sealed record EnemyOpening(int Position, int UnitId, int PerformanceId);

    private static readonly IReadOnlyDictionary<int, IReadOnlyList<int>> PerformanceIdsByUnit =
        CatalogInput.Read<Dictionary<int, IReadOnlyList<int>>>("unit-openings");
    private static readonly IReadOnlyDictionary<int, EnemyOpening> EnemyPerformancesByStage =
        CatalogInput.Read<Dictionary<int, EnemyOpening>>("stage-openings");

    public static bool TryGetDeterministicPerformanceId(
        int unitId,
        out int performanceId)
    {
        if (PerformanceIdsByUnit.TryGetValue(unitId, out var performanceIds) &&
            performanceIds.Count > 0)
        {
            performanceId = performanceIds[0];
            return true;
        }

        performanceId = default;
        return false;
    }

    public static bool TryGetEnemyPerformance(
        int stageId,
        out int position,
        out int unitId,
        out int performanceId)
    {
        if (EnemyPerformancesByStage.TryGetValue(stageId, out var performance))
        {
            position = performance.Position;
            unitId = performance.UnitId;
            performanceId = performance.PerformanceId;
            return true;
        }

        position = default;
        unitId = default;
        performanceId = default;
        return false;
    }
}
