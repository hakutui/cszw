using System.Globalization;
using System.Security.Cryptography;
using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresExpeditionStore
{
    internal static async Task<long> GrantSpecializedDrawingAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, long drawingItem, string rewardKey, int ordinal, DateTimeOffset now, CancellationToken ct)
    {
        var request = ExpeditionDrawingSelectionPolicy.SelectRequest(
            drawingItem, RandomNumberGenerator.GetInt32);
        if (RedWhiteExpeditionRewards.Supports(request))
            throw new InvalidOperationException("A specialized drawing cannot bind a red-white activity.");
        var occupied = new HashSet<int>();
        await using (var positions = new NpgsqlCommand("SELECT position FROM player_expeditions WHERE user_id=@user AND NOT capacity_overflow AND (status IN (20,30,50) OR (status=40 AND is_expired));", c, t))
        {
            positions.Parameters.AddWithValue("user", user);
            await using var r = await positions.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) occupied.Add(r.GetInt32(0));
        }
        long auth;
        do
        {
            await using var next = new NpgsqlCommand("SELECT nextval('player_expedition_auth_id_seq');", c, t);
            auth = Convert.ToInt64(await next.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            if (auth is < 1 or > int.MaxValue) throw new InvalidOperationException("Expedition identifier overflow.");
        } while (auth == PermanentExpeditionPolicy.ResolveAuthId(user));
        var seconds = ExpeditionRequestCompatibilityPolicy.ResolveDurationSeconds(request);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id,
                request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,reduced_time,
                is_expired,deck_json,updated_at,drawing_item_id,source_specialized_reward_key,source_drop_ordinal)
            VALUES(@user,@auth,@run,@revision,20,@position,0,@request,0,0,@deadline,@now,@end,@seconds,
                0,FALSE,'[]',@now,@drawing,@source,@ordinal);
            """, c, t);
        insert.Parameters.AddWithValue("user", user);
        insert.Parameters.AddWithValue("auth", auth);
        insert.Parameters.AddWithValue("run", Guid.NewGuid());
        insert.Parameters.AddWithValue("revision", ExpeditionRequestCompatibilityPolicy.Revision);
        insert.Parameters.AddWithValue("position", ExpeditionDiscardPolicy.TakeFreePosition(occupied));
        insert.Parameters.AddWithValue("request", request);
        insert.Parameters.AddWithValue("deadline", ExpeditionOfferExpiryPolicy.Deadline(now));
        insert.Parameters.AddWithValue("now", now);
        insert.Parameters.AddWithValue("end", now.AddSeconds(seconds));
        insert.Parameters.AddWithValue("seconds", seconds);
        insert.Parameters.AddWithValue("drawing", drawingItem);
        insert.Parameters.AddWithValue("source", rewardKey);
        insert.Parameters.AddWithValue("ordinal", ordinal);
        await insert.ExecuteNonQueryAsync(ct);
        await RefreshDrawingCapacityAsync(c, t, user, now, ct);
        return auth;
    }
}
