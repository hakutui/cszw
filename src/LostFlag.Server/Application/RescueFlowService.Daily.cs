using System.Globalization;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class RescueFlowService
{
    private const int DailyRewardLimit = 5;
    private const long HumanRescueRewardPoint = 100;

    private static string RescueSuccessTable(bool npc) => npc ? "npc_rescue_successes" : "human_rescue_successes";

    private static async Task<int> RescueRewardRemainingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long user, bool npc, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var reserved = await ScalarAsync(connection, transaction,
            $"SELECT COUNT(*) FROM {RescueSuccessTable(npc)} WHERE user_id=@user AND business_date=@date AND reward_point>0;",
            cancellationToken, ("user", user), ("date", GameBusinessCalendar.GetBusinessDate(now)));
        return Math.Max(0, DailyRewardLimit - Convert.ToInt32(reserved, CultureInfo.InvariantCulture));
    }

    // Under the helper's asset lock, freeze the reward at victory. Over-quota victories still get a success row.
    private static async Task RecordRescueSuccessAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long user, long request, bool npc, long rewardPoint, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var table = RescueSuccessTable(npc);
        await ExecuteAsync(connection, transaction, $"""
            INSERT INTO {table}(request_auth_id,user_id,business_date,ordinal,reward_point,completed_at)
            SELECT @request,@user,@date,COALESCE(MAX(ordinal),0)+1,
                CASE WHEN COUNT(*) FILTER (WHERE reward_point>0)<@limit THEN @point ELSE 0 END,@now
            FROM {table} WHERE user_id=@user AND business_date=@date
            ON CONFLICT(request_auth_id) DO NOTHING;
            """, cancellationToken, ("request", request), ("user", user), ("date", GameBusinessCalendar.GetBusinessDate(now)),
            ("limit", DailyRewardLimit), ("point", rewardPoint), ("now", now));
    }
}
