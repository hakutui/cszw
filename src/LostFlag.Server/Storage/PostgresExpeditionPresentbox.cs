using Npgsql;

namespace LostFlag.Server.Storage;

// The inbox holds original drawings, never stack balances or newly rolled requests.
internal static class PostgresExpeditionPresentbox
{
    internal const string SourceKind = "expedition_overflow";
    internal static bool IsInstancePresent(PresentboxItem item) => item.SourceKind == SourceKind;

    internal static async Task SyncAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        DateTimeOffset now, CancellationToken ct)
    {
        await PostgresPlayerAssetLock.AcquireAsync(c,t,user,ct);
        await PostgresPresentboxStore.SetClockAsync(c,t,now,ct);
        const string sql = """
            UPDATE player_expeditions e SET status=40,is_expired=FALSE,capacity_overflow=TRUE,updated_at=@now
            FROM player_expedition_presents p WHERE p.user_id=@u AND p.discarded_at IS NOT NULL
                AND e.user_id=p.user_id AND e.auth_id=p.expedition_auth_id AND e.status=20;
            WITH occupied AS (
                SELECT COUNT(*) FILTER(WHERE status IN(30,50) OR (status=20 AND drawing_item_id IS NULL)) running
                FROM player_expeditions WHERE user_id=@u
            ), ranked AS (
                SELECT auth_id,ROW_NUMBER() OVER(ORDER BY received_at,auth_id) rn,
                    GREATEST(0,5-(SELECT running FROM occupied)) slots
                FROM player_expeditions e WHERE user_id=@u AND status=20 AND drawing_item_id IS NOT NULL
                    AND NOT EXISTS(SELECT 1 FROM player_expedition_presents p
                        WHERE p.user_id=e.user_id AND p.expedition_auth_id=e.auth_id AND p.released_at IS NULL)
            )
            UPDATE player_expeditions e SET capacity_overflow=TRUE FROM ranked r
            WHERE e.user_id=@u AND e.auth_id=r.auth_id AND r.rn>r.slots AND NOT e.capacity_overflow;

            WITH gifts AS (
                INSERT INTO player_present_inbox(user_id,delivery_key,delivery_fingerprint,source_kind,source_id,
                    assortment_type,asset_id,amount,message,posted_at,expires_at,state,created_at)
                SELECT user_id,'expedition-overflow:'||auth_id,
                    md5('expedition-overflow:'||auth_id)||md5('original:'||auth_id),'expedition_overflow',auth_id,
                    2202,drawing_item_id,1,'远征栏已满，整理空位后可选择领取此绘马。原委托与有效期保持。',
                    LEAST(received_at,order_available_at-INTERVAL '1 second'),LEAST(order_available_at,received_at+INTERVAL '7 days'),
                    CASE WHEN order_available_at<=@now THEN 'expired' ELSE 'pending' END,@now
                FROM player_expeditions e WHERE user_id=@u AND status=20 AND drawing_item_id IS NOT NULL
                    AND capacity_overflow AND NOT EXISTS(SELECT 1 FROM player_expedition_presents p
                        WHERE p.user_id=e.user_id AND p.expedition_auth_id=e.auth_id)
                RETURNING slot_id,user_id,source_id
            )
            INSERT INTO player_expedition_presents(slot_id,user_id,expedition_auth_id)
            SELECT slot_id,user_id,source_id FROM gifts;

            UPDATE player_expeditions e SET status=40,is_expired=FALSE,capacity_overflow=TRUE,updated_at=@now
            FROM player_expedition_presents p WHERE p.user_id=@u AND p.discarded_at IS NOT NULL
                AND e.user_id=p.user_id AND e.auth_id=p.expedition_auth_id AND e.status=20;

            UPDATE player_present_inbox i SET
                expires_at=GREATEST(i.posted_at+INTERVAL '1 microsecond',LEAST(i.expires_at,e.order_available_at)),
                loss_reason=CASE WHEN e.status<>20 OR e.order_available_at<=@now THEN 'expired' ELSE i.loss_reason END,
                state=CASE WHEN e.status<>20 OR e.order_available_at<=@now THEN 'expired' ELSE i.state END
            FROM player_expedition_presents p JOIN player_expeditions e
                ON e.user_id=p.user_id AND e.auth_id=p.expedition_auth_id
            WHERE p.user_id=@u AND p.released_at IS NULL AND i.slot_id=p.slot_id AND i.state='pending'
                AND (i.expires_at>e.order_available_at OR e.status<>20 OR e.order_available_at<=@now);
            """;
        await using var q = new NpgsqlCommand(sql,c,t);
        q.Parameters.AddWithValue("u",user);q.Parameters.AddWithValue("now",now);
        await q.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<int> AvailableAsync(NpgsqlConnection c,NpgsqlTransaction t,long user,CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT GREATEST(0,5-COUNT(*) FILTER(WHERE status IN(20,30,50) AND NOT capacity_overflow))
            FROM player_expeditions WHERE user_id=@u;
            """,c,t);
        q.Parameters.AddWithValue("u",user);
        return Convert.ToInt32(await q.ExecuteScalarAsync(ct));
    }

    internal static async Task ReleaseAsync(NpgsqlConnection c,NpgsqlTransaction t,long user,
        PresentboxItem gift,DateTimeOffset now,CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            WITH released AS (
                UPDATE player_expedition_presents p SET released_at=@now
                FROM player_expeditions e WHERE p.user_id=@u AND p.slot_id=@slot
                    AND p.expedition_auth_id=@auth AND p.released_at IS NULL AND p.discarded_at IS NULL
                    AND e.user_id=p.user_id AND e.auth_id=p.expedition_auth_id AND e.status=20
                    AND e.capacity_overflow AND e.drawing_item_id=@drawing AND e.order_available_at>@now
                RETURNING p.expedition_auth_id
            )
            UPDATE player_expeditions e SET capacity_overflow=FALSE,
                position=(SELECT COALESCE(MAX(position),1)+1 FROM player_expeditions live
                    WHERE live.user_id=@u AND NOT live.capacity_overflow AND live.status IN(20,30,50))
            FROM released r
            WHERE e.user_id=@u AND e.auth_id=r.expedition_auth_id;
            """,c,t);
        q.Parameters.AddWithValue("u",user);q.Parameters.AddWithValue("slot",gift.SlotId);
        q.Parameters.AddWithValue("auth",gift.SourceId);q.Parameters.AddWithValue("drawing",gift.AssetId);
        q.Parameters.AddWithValue("now",now);
        if(await q.ExecuteNonQueryAsync(ct)!=1)
            throw new InvalidOperationException("Original present-box drawing is unavailable.");
    }
}
