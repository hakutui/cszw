using System.Globalization;
using System.Security.Cryptography;
using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresExpeditionStore
{
    internal static async Task<(BattleEventPointSettlement? Settlement, bool Discarded, IReadOnlyList<RedWhiteExpeditionRewards.Reward> Rewards)> SettleEventExpeditionAsync(
        NpgsqlConnection c, NpgsqlTransaction t, ExpeditionRequestState state,
        IReadOnlyList<RedWhiteExpeditionRewards.Reward> rewards, DateTimeOffset now, CancellationToken ct)
    {
        if (!RedWhiteExpeditionRewards.Supports(state.RequestId)) return (null, false, rewards);
        var projected = rewards.Where(reward =>
            !ExpeditionDrawingSelectionPolicy.IsDisabled(reward.AnyType, reward.AnyId)).ToArray();
        if (state.ActivityDeploymentId is not Guid deploymentId)
            throw new InvalidOperationException("Event expedition has no source activity deployment.");
        bool active;
        DateTimeOffset end;
        await using (var cmd = new NpgsqlCommand("SELECT event_group_id=4 AND starts_at<=@now AND ends_at>@now " +
            "AND (retired_at IS NULL OR retired_at>@now),ends_at FROM event_release_deployments WHERE deployment_id=@id FOR SHARE;", c, t))
        {
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("id", deploymentId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new InvalidOperationException("Missing event expedition deployment.");
            active = r.GetBoolean(0);
            end = r.GetFieldValue<DateTimeOffset>(1);
        }
        await using (var init = new NpgsqlCommand("INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at) " +
            "VALUES(@user,4,0,0,@now) ON CONFLICT DO NOTHING;", c, t))
        {
            init.Parameters.AddWithValue("user", state.UserId);
            init.Parameters.AddWithValue("now", now);
            await init.ExecuteNonQueryAsync(ct);
        }
        PlayerEventProgressState before;
        await using (var cmd = new NpgsqlCommand("SELECT event_point,total_event_point FROM player_event_progress WHERE user_id=@user AND event_group_id=4 FOR UPDATE;", c, t))
        {
            cmd.Parameters.AddWithValue("user", state.UserId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new InvalidOperationException("Missing event point account.");
            before = new(4, r.GetInt64(0), r.GetInt64(1));
        }
        var basePoint = RedWhiteExpeditionRewards.Points(state.RequestId);
        var awarded = active ? basePoint : 0;
        var after = new PlayerEventProgressState(4, checked(before.EventPoint + awarded), checked(before.TotalEventPoint + awarded));
        await using (var cmd = new NpgsqlCommand("UPDATE player_event_progress SET event_point=@point,total_event_point=@total,updated_at=@now WHERE user_id=@user AND event_group_id=4; " +
            "INSERT INTO expedition_event_point_ledger(run_id,user_id,auth_id,deployment_id,event_group_id,base_point,awarded_point,before_point,after_point,created_at) " +
            "VALUES(@run,@user,@auth,@deployment,4,@base,@awarded,@before,@point,@now);", c, t))
        {
            cmd.Parameters.AddWithValue("user", state.UserId);
            cmd.Parameters.AddWithValue("auth", state.AuthId);
            cmd.Parameters.AddWithValue("run", state.RunId);
            cmd.Parameters.AddWithValue("deployment", deploymentId);
            cmd.Parameters.AddWithValue("base", basePoint);
            cmd.Parameters.AddWithValue("awarded", awarded);
            cmd.Parameters.AddWithValue("before", before.EventPoint);
            cmd.Parameters.AddWithValue("point", after.EventPoint);
            cmd.Parameters.AddWithValue("total", after.TotalEventPoint);
            cmd.Parameters.AddWithValue("now", now);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        // Chained drawings retain their original event window; an expired event cannot create another offer.
        foreach (var entry in projected.Select((reward, index) => (Reward: reward, Ordinal: index + 1))
                     .Where(entry => active && entry.Reward.AnyType == 2202))
        {
            var occupied = new HashSet<int> { state.Position };
            await using (var positions = new NpgsqlCommand("SELECT position FROM player_expeditions WHERE user_id=@user AND NOT capacity_overflow AND (status IN (20,30,50) OR (status=40 AND is_expired));", c, t))
            {
                positions.Parameters.AddWithValue("user", state.UserId);
                await using var r = await positions.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) occupied.Add(r.GetInt32(0));
            }
            long auth;
            do
            {
                await using var next = new NpgsqlCommand("SELECT nextval('player_expedition_auth_id_seq');", c, t);
                auth = Convert.ToInt64(await next.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            } while (auth == PermanentExpeditionPolicy.ResolveAuthId(state.UserId));
            var request = ExpeditionDrawingSelectionPolicy.SelectRequest(
                entry.Reward.AnyId, RandomNumberGenerator.GetInt32);
            var seconds = ExpeditionRequestCompatibilityPolicy.ResolveDurationSeconds(request);
            var deadline = ExpeditionOfferExpiryPolicy.Deadline(now);
            if (deadline > end) deadline = end;
            await using var insert = new NpgsqlCommand("INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id,request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,reduced_time,is_expired,deck_json,updated_at,drawing_item_id,source_expedition_auth_id,source_drop_ordinal,activity_deployment_id) " +
                "VALUES(@user,@auth,@run,@revision,20,@position,42,@request,0,0,@deadline,@now,@end,@seconds,0,FALSE,'[]',@now,@drawing,@source,@ordinal,@deployment);", c, t);
            insert.Parameters.AddWithValue("user", state.UserId);
            insert.Parameters.AddWithValue("auth", auth);
            insert.Parameters.AddWithValue("run", Guid.NewGuid());
            insert.Parameters.AddWithValue("revision", ExpeditionRequestCompatibilityPolicy.Revision);
            insert.Parameters.AddWithValue("position", ExpeditionDiscardPolicy.TakeFreePosition(occupied));
            insert.Parameters.AddWithValue("request", request);
            insert.Parameters.AddWithValue("deadline", deadline);
            insert.Parameters.AddWithValue("now", now);
            insert.Parameters.AddWithValue("end", now.AddSeconds(seconds));
            insert.Parameters.AddWithValue("seconds", seconds);
            insert.Parameters.AddWithValue("drawing", entry.Reward.AnyId);
            insert.Parameters.AddWithValue("source", state.AuthId);
            insert.Parameters.AddWithValue("ordinal", entry.Ordinal);
            insert.Parameters.AddWithValue("deployment", deploymentId);
            await insert.ExecuteNonQueryAsync(ct);
            projected[entry.Ordinal - 1] = entry.Reward with { GrantedAuthId = auth };
        }
        await RefreshDrawingCapacityAsync(c, t, state.UserId, now, ct);
        return (new(4, basePoint, before, after), !active, projected);
    }
}
