namespace LostFlag.Server.Configuration;

internal static class TotalWarSettlementPolicy
{
    // User-approved compatibility rule, not a recovered original-server value.
    // Later recovered periods already charge 24; periods 1 and 2 contain zero.
    internal const int EarlyPeriodScoreCommitCost = 24;

    internal static int ScoreCommitCost(int totalWarId, int recoveredCost) =>
        totalWarId is 1 or 2 && recoveredCost == 0 ? EarlyPeriodScoreCommitCost : recoveredCost;
}
