using System.Security.Cryptography;
using System.Text;
using LostFlag.Server.Configuration;
using Npgsql;

namespace LostFlag.Server.Storage;

// Pending presents reference original equipment rows. Never regenerate their progression.
internal static class PostgresEquipmentPresentbox
{
    internal const string SourceKind = "equipment_overflow";
    internal static bool IsInstancePresent(PresentboxItem item) => item.SourceKind == SourceKind;

    internal static async Task<long> CountBackpackAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, CancellationToken ct)
    {
        await PostgresPlayerAssetLock.AcquireAsync(c, t, user, ct);
        await using var q = new NpgsqlCommand("SELECT COUNT(*) FROM player_equipments WHERE user_id=@u " +
            "AND sold_at IS NULL AND consumed_at IS NULL AND warehouse_id IS NULL;", c, t);
        q.Parameters.AddWithValue("u", user);
        return Convert.ToInt64(await q.ExecuteScalarAsync(ct));
    }

    internal static async Task HoldAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        int auth, int equipmentId, DateTimeOffset now, CancellationToken ct)
    {
        var key = $"equipment-overflow:{auth}";
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        await PostgresPlayerAssetLock.AcquireAsync(c,t,user,ct);
        await PostgresPresentboxStore.SetClockAsync(c,t,now,ct);
        await using var q = new NpgsqlCommand("""
            UPDATE player_equipments SET warehouse_id=1
            WHERE user_id=@u AND auth_id=@auth AND equipment_id=@equipment
                AND warehouse_id IS NULL AND sold_at IS NULL AND consumed_at IS NULL;
            WITH gift AS (
                INSERT INTO player_present_inbox(user_id,delivery_key,delivery_fingerprint,source_kind,
                    source_id,assortment_type,asset_id,amount,message,posted_at,expires_at,state,created_at)
                VALUES(@u,@key,@fingerprint,'equipment_overflow',@auth,2501,@equipment,1,
                    '镜子背包已满，原镜子暂存于礼物箱；整理背包后可领取。',@now,
                    @now+INTERVAL '7 days','pending',@now)
                RETURNING slot_id
            )
            INSERT INTO player_equipment_presents(slot_id,user_id,equipment_auth_id)
            SELECT slot_id,@u,@auth FROM gift;
            """, c, t);
        q.Parameters.AddWithValue("u", user); q.Parameters.AddWithValue("key", key);
        q.Parameters.AddWithValue("fingerprint", fingerprint); q.Parameters.AddWithValue("auth", auth);
        q.Parameters.AddWithValue("equipment", equipmentId); q.Parameters.AddWithValue("now", now);
        if (await q.ExecuteNonQueryAsync(ct) != 2)
            throw new InvalidOperationException("Original mirror could not be retained in the present box.");
    }

    internal static async Task<PlayerEquipmentRecord> ReleaseAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, PresentboxItem gift, DateTimeOffset now, CancellationToken ct)
    {
        // Caller owns the common player lock and reserved one available backpack slot.
        await using var q = new NpgsqlCommand("""
            WITH released AS (
                UPDATE player_equipment_presents SET released_at=@now
                WHERE user_id=@u AND slot_id=@slot AND released_at IS NULL AND discarded_at IS NULL
                    AND equipment_auth_id=@auth
                RETURNING equipment_auth_id
            )
            UPDATE player_equipments e SET warehouse_id=NULL
            FROM released r WHERE e.user_id=@u AND e.auth_id=r.equipment_auth_id
                AND e.equipment_id=@equipment AND e.warehouse_id=1
                AND e.sold_at IS NULL AND e.consumed_at IS NULL
            RETURNING e.auth_id,e.equipment_id,e.status,e.level,e.exp,e.extended_count,e.got_at;
            """, c, t);
        q.Parameters.AddWithValue("u", user); q.Parameters.AddWithValue("slot", gift.SlotId);
        q.Parameters.AddWithValue("auth", checked((int)gift.SourceId)); q.Parameters.AddWithValue("now", now);
        q.Parameters.AddWithValue("equipment", checked((int)gift.AssetId));
        await using var reader = await q.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Original present-box mirror is unavailable.");
        return new(reader.GetInt32(0),reader.GetInt32(1),reader.GetInt32(2),reader.GetInt32(3),
            reader.GetInt32(4),reader.GetInt32(5),reader.GetFieldValue<DateTimeOffset>(6));
    }

    internal static async Task PreserveExistingOverflowAsync(NpgsqlConnection c, CancellationToken ct)
    {
        var users = new List<long>();
        await using (var q = new NpgsqlCommand("SELECT user_id FROM player_equipments " +
            "WHERE sold_at IS NULL AND consumed_at IS NULL AND warehouse_id IS NULL " +
            "GROUP BY user_id HAVING COUNT(*)>@cap ORDER BY user_id;", c))
        {
            q.Parameters.AddWithValue("cap", NativeHoldingCapGameSettingsProjectionPolicy.MaxNumEquipment);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) users.Add(r.GetInt64(0));
        }
        foreach (var user in users)
        {
            await using var t = await c.BeginTransactionAsync(ct);
            await PostgresPlayerAssetLock.AcquireAsync(c,t,user,ct);
            var now=DateTimeOffset.UtcNow;
            var keep = checked((int)NativeHoldingCapGameSettingsProjectionPolicy.MaxNumEquipment);
            var candidates = new List<(int Auth,int Equipment,bool InUse)>();
            var sql = $"""
                SELECT e.auth_id,e.equipment_id,{PostgresEquipmentUsageGuard.ExistsFor("e.auth_id")} AS in_use
                FROM player_equipments e WHERE e.user_id=@user_id
                    AND e.sold_at IS NULL AND e.consumed_at IS NULL AND e.warehouse_id IS NULL
                ORDER BY in_use DESC,e.status DESC,e.extended_count DESC,e.level DESC,e.exp DESC,
                    e.got_at,e.auth_id FOR UPDATE OF e;
                """;
            await using (var q = new NpgsqlCommand(sql,c,t))
            {
                q.Parameters.AddWithValue("user_id",user); PostgresEquipmentUsageGuard.BindTime(q,now);
                await using var r = await q.ExecuteReaderAsync(ct);
                while(await r.ReadAsync(ct)) candidates.Add((r.GetInt32(0),r.GetInt32(1),r.GetBoolean(2)));
            }
            if (candidates.Skip(keep).Any(x=>x.InUse))
                throw new InvalidOperationException("More than 3000 mirrors are in use; preserve all instances for operator review.");
            foreach(var item in candidates.Skip(keep)) await HoldAsync(c,t,user,item.Auth,item.Equipment,now,ct);
            await t.CommitAsync(ct);
        }
    }
}
