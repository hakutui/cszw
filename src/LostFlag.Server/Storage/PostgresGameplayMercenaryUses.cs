using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Npgsql;

namespace LostFlag.Server.Storage;

internal static class PostgresGameplayMercenaryUses
{
    // Preserve the existing server's explicit compatibility reward policy. This
    // value is not claimed to be a recovered official-server economic constant.
    internal const string Revision = "mercenary-gameplay-local/v1";

    internal static async Task RecordAsync(NpgsqlConnection c, NpgsqlTransaction t, long borrower,
        string mode, Guid battle, JsonObject guest, DateTimeOffset now, CancellationToken ct,
        bool enableDailyBorrowLimit = true)
    {
        static int Number(JsonNode? n) => int.Parse(n!.ToString(), CultureInfo.InvariantCulture);
        var owner = (long)Number(guest["user_id"]);
        var slot = Number(guest["mercenary_id"]);
        // Starting reserves an active battle; only victory consumes a borrow.
        // Paid partial raid retreats retain owner rewards without slot cooldown.
        if (enableDailyBorrowLimit && (mode is "raid" or "ruin"))
        {
            await using var check = new NpgsqlCommand("""
                SELECT EXISTS(SELECT 1 FROM mercenary_gameplay_uses u WHERE u.mode=@mode
                    AND u.borrower_user_id=@user AND u.owner_user_id=@owner AND u.mercenary_id=@slot
                    AND u.battle_id<>@battle AND (
                        (u.settled_at>@cutoff AND (u.mode='ruin' OR EXISTS(
                            SELECT 1 FROM player_raid_boss_battles b WHERE b.battle_id=u.battle_id
                                AND b.user_id=u.borrower_user_id AND b.outcome='finished')))
                        OR (u.mode='ruin' AND EXISTS(SELECT 1 FROM player_ruin_battles b
                            WHERE b.ticket_id=u.battle_id AND b.user_id=u.borrower_user_id AND b.completed_at IS NULL))
                        OR (u.mode='raid' AND EXISTS(SELECT 1 FROM player_raid_boss_battles b
                            WHERE b.battle_id=u.battle_id AND b.user_id=u.borrower_user_id AND b.completed_at IS NULL))));
                """, c, t);
            check.Parameters.AddWithValue("mode", mode); check.Parameters.AddWithValue("user", borrower);
            check.Parameters.AddWithValue("owner", owner); check.Parameters.AddWithValue("slot", slot);
            check.Parameters.AddWithValue("cutoff", (now - MercenaryBorrowCooldownPolicy.Duration).ToUniversalTime());
            check.Parameters.AddWithValue("battle", battle);
            if (await check.ExecuteScalarAsync(ct) is true)
                throw new ProtocolException(mode + "_mercenary_used", "此支援槽正在战斗中或仍在通关后2小时冷却中，请稍后重试或选择其他支援。");
        }
        await using var q = new NpgsqlCommand("""
            INSERT INTO mercenary_gameplay_uses(use_id,mode,battle_id,borrower_user_id,owner_user_id,
                mercenary_id,auth_id,business_date,started_at,mercenary_json,rule_revision,reward_ordinary_coin)
            VALUES(@id,@mode,@battle,@user,@owner,@slot,@auth,@day,@now,@guest::jsonb,@revision,@coin)
            ON CONFLICT(mode,battle_id,owner_user_id,mercenary_id) DO NOTHING;
            """, c, t);
        q.Parameters.AddWithValue("id", Guid.NewGuid()); q.Parameters.AddWithValue("mode", mode);
        q.Parameters.AddWithValue("battle", battle); q.Parameters.AddWithValue("user", borrower);
        q.Parameters.AddWithValue("owner", owner); q.Parameters.AddWithValue("slot", slot);
        q.Parameters.AddWithValue("auth", Number(guest["auth_id"]));
        q.Parameters.AddWithValue("day", GameBusinessCalendar.GetBusinessDate(now));
        q.Parameters.AddWithValue("now", now.ToUniversalTime());
        q.Parameters.AddWithValue("guest", guest.ToJsonString()); q.Parameters.AddWithValue("revision", Revision);
        q.Parameters.AddWithValue("coin", MercenaryRewardPolicy.VictoryOrdinaryCoin);
        await q.ExecuteNonQueryAsync(ct);
    }

    internal static async Task SettleAsync(NpgsqlConnection c, NpgsqlTransaction t, long borrower,
        string mode, Guid battle, DateTimeOffset now, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            UPDATE mercenary_gameplay_uses SET settled_at=@now
            WHERE borrower_user_id=@user AND mode=@mode AND battle_id=@battle AND settled_at IS NULL;
            """, c, t);
        q.Parameters.AddWithValue("user", borrower); q.Parameters.AddWithValue("mode", mode);
        q.Parameters.AddWithValue("battle", battle); q.Parameters.AddWithValue("now", now.ToUniversalTime());
        await q.ExecuteNonQueryAsync(ct);
    }
}
