using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal static class KoikoiSettlementRule
{
    internal sealed record Score(long RewardPoint, int? WinningPoint);

    // Finish.result is the possession AFTER the actual victory transfer.
    // Native GameResult.earnedPoints + victoryBonus equals this final value.
    // Round logs can contain raw (unclamped) transfers and are not a substitute.
    public static Score Resolve(long pointUser, long pointRival)
    {
        var initial = KoikoiGameSettingsProjectionPolicy.InitPoint;
        if (pointUser < 0 || pointUser > 9_999 || pointRival < -9_999 ||
            pointUser + pointRival != 2L * initial)
            throw Invalid();
        return new(pointUser, pointUser > pointRival ? checked((int)pointUser) : null);
    }

    private static ProtocolException Invalid() =>
        new("invalid_koikoi_result", "花札双方结算点数不一致，请重新进入。");
}
