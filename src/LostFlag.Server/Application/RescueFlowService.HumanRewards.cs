using System.Globalization;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class RescueFlowService
{
    // Called after validated final victory under the player asset transaction lock.
    // Freeze entitlement at success time, never when a delayed report is claimed.
    private static async Task RecordHumanSuccessAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, long auth, DateTimeOffset now, CancellationToken ct)
    {
        if (await ScalarAsync(c, t, "SELECT 1 FROM human_rescue_successes WHERE request_auth_id=@auth;", ct, ("auth", auth)) is not null) return;
        await RecordRescueSuccessAsync(c, t, user, auth, npc: false, HumanRescueRewardPoint, now, ct);
        await RecordRequesterSuccessAsync(c, t, auth, now, ct);
    }
}
