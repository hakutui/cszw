using System.Globalization;
using LostFlag.Server.Configuration;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    // Caller holds the same player asset lock used by battles, shops and missions.
    // Each activity period has its own capacity, including locked/socketed pieces.
    internal static async Task EnsurePieceCapacityAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, int eventId, long incoming, CancellationToken ct, Guid? settlingBattle = null)
    {
        if (mode is not ("raid" or "totalwar") || eventId <= 0 || incoming < 0)
            throw new ArgumentOutOfRangeException(nameof(incoming));
        var owned = Convert.ToInt64(await ScalarAsync(c, t,
            $"SELECT COUNT(*) FROM player_{mode}_pieces WHERE user_id=@user AND {mode}_id=@event AND disposed_at IS NULL;",
            ct, ("user", user), ("event", eventId)), CultureInfo.InvariantCulture);
        long reserved = 0;
        if (mode == "raid")
            reserved = Convert.ToInt64(await ScalarAsync(c, t, """
                SELECT COALESCE(SUM(jsonb_array_length(COALESCE(p->'pieces','[]'::jsonb))),0)::bigint
                FROM player_raid_boss_battles b,
                    LATERAL jsonb_array_elements(COALESCE(b.result_json->'phases','[]'::jsonb)) p
                WHERE b.user_id=@user AND b.raid_id=@event AND b.completed_at IS NULL
                    AND NOT COALESCE((b.result_json->>'reward_committed')::boolean,false)
                    AND (@settling=CAST('00000000-0000-0000-0000-000000000000' AS uuid) OR b.battle_id<>@settling);
                """, ct, ("user", user), ("event", eventId), ("settling", settlingBattle ?? Guid.Empty)), CultureInfo.InvariantCulture);
        if (incoming > NativeHoldingCapGameSettingsProjectionPolicy.MaxNumSpecializedPiece - owned - reserved)
            throw Error("specialized_piece_capacity_reached",
                $"{(mode == "raid" ? "调伏" : "封灭")}碎片持有上限为{NativeHoldingCapGameSettingsProjectionPolicy.MaxNumSpecializedPiece}个（含锁定和已镶嵌）。请先整理仓库，或减少扫荡次数后重试；本次未扣除资源。");
    }
}
