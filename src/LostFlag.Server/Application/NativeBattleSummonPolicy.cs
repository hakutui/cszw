namespace LostFlag.Server.Application;

internal static class NativeBattleSummonPolicy
{
    // Native 7.4.0 Master: playable units -> active_skills -> skill_steps ->
    // skill_effects(detail_type=21, detail_id=summoned unit). Enemy-only links
    // must not authorize player summons. No ownership or reward is added here.
    public static bool IsAllowed(int summonerUnitId, int summonedUnitId) =>
        (summonerUnitId, summonedUnitId) is
            (4803, 8701) or (4807, 8703) or (5101, 7701) or (5201, 15301) or
            (11401, 11402) or (15203, 15205) or (22601, 7404);
}
