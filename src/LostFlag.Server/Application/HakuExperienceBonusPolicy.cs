namespace LostFlag.Server.Application;

internal static class HakuExperienceBonusPolicy
{
    // 8901's innate passive 100890101: effect 100890101 has detail type 27,
    // value 10000 (100% additional EXP). It does not require the rank passive.
    internal const int UnitId = 8901;

    public static int Boost(int baseExperience, IEnumerable<int> participatingUnitIds) =>
        participatingUnitIds.Contains(UnitId) ? baseExperience : 0;
}
