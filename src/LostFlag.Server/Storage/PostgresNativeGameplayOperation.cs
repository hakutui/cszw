using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace LostFlag.Server.Storage;

internal static class PostgresNativeGameplayOperation
{
    private static readonly TimeSpan ReplayWindow = TimeSpan.FromSeconds(15);

    // Call under the player's asset lock. The cursor only remembers the last mutation;
    // a finish/return/commit therefore permits another identical start immediately.
    public static async Task<string> ResolveAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, FriendSession session, string group, string route,
        string? operationId, string fingerprint, DateTimeOffset now, CancellationToken ct) =>
        await ResolveAsync(connection, transaction, session, group, route, operationId, fingerprint, now, ct, null);

    public static async Task<string> ResolveAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, FriendSession session, string group, string route,
        string? operationId, string fingerprint, DateTimeOffset now, CancellationToken ct,
        string? confirmationScope)
    {
        var cursorRoute = "native-transport/" + group;
        var cursorId = "session:" + Digest(session.SessionId);
        var cursorFingerprint = Digest($"{(operationId is null ? "native" : "explicit")}:{route}:{fingerprint}" +
            (confirmationScope is null ? string.Empty : ":" + confirmationScope));
        if (operationId is null)
        {
            await using var read = new NpgsqlCommand("""
                SELECT response_json FROM player_operations
                WHERE user_id=@user AND route=@route AND operation_id=@cursor
                    AND request_fingerprint=@fingerprint AND state='completed'
                    AND (@confirmation OR updated_at>=@since) AND updated_at<=@now;
                """, connection, transaction);
            read.Parameters.AddWithValue("user", session.UserId);
            read.Parameters.AddWithValue("route", cursorRoute);
            read.Parameters.AddWithValue("cursor", cursorId);
            read.Parameters.AddWithValue("fingerprint", cursorFingerprint);
            // A slow native result page can retry confirmation after the normal
            // transport window. Reuse its durable receipt until a new mutation
            // moves the cursor. Purchases and skips retain the short window.
            read.Parameters.AddWithValue("confirmation", group == "totalwar" && route == "totalwar_commit_score" ||
                group == "rescue" && route == "battle_finish" && confirmationScope is not null);
            read.Parameters.AddWithValue("since", now - ReplayWindow);
            // Requests sample time before waiting for the player lock. Concurrent
            // arrivals may acquire that lock in reverse order; tolerate that small
            // inversion while retaining a bounded replay window.
            read.Parameters.AddWithValue("now", now + ReplayWindow);
            if (await read.ExecuteScalarAsync(ct) is string receipt)
                return JsonSerializer.Deserialize<string>(receipt)
                    ?? throw new InvalidOperationException("The native operation cursor is invalid.");
            operationId = "native:" + Guid.NewGuid().ToString("N");
        }

        await using var write = new NpgsqlCommand("""
            INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,
                response_json,created_at,updated_at,completed_at)
            VALUES(@user,@route,@cursor,@fingerprint,'completed',@receipt,@now,@now,@now)
            ON CONFLICT(user_id,route,operation_id) DO UPDATE SET
                request_fingerprint=EXCLUDED.request_fingerprint,response_json=EXCLUDED.response_json,
                updated_at=EXCLUDED.updated_at,completed_at=EXCLUDED.completed_at;
            """, connection, transaction);
        write.Parameters.AddWithValue("user", session.UserId);
        write.Parameters.AddWithValue("route", cursorRoute);
        write.Parameters.AddWithValue("cursor", cursorId);
        write.Parameters.AddWithValue("fingerprint", cursorFingerprint);
        write.Parameters.AddWithValue("receipt", JsonSerializer.Serialize(operationId));
        write.Parameters.AddWithValue("now", now);
        await write.ExecuteNonQueryAsync(ct);
        return operationId;
    }

    internal static async Task BindLegacyRescueFinishAsync(NpgsqlConnection c, NpgsqlTransaction t,
        FriendSession session, long auth, Guid battle, string fingerprint, DateTimeOffset now, CancellationToken ct)
    {
        // Upgrade only the same session's last, already completed finish. Its
        // persisted result, commission and completion instant must still be the
        // current attempt. Never search historical matching bodies globally.
        await using var command = new NpgsqlCommand("""
            UPDATE player_operations cursor SET request_fingerprint=@bound
            FROM player_operations receipt,player_rescue_requests request
            WHERE cursor.user_id=@user AND cursor.route='native-transport/rescue'
              AND cursor.operation_id=@cursor AND cursor.state='completed'
              AND cursor.request_fingerprint=@legacy AND cursor.updated_at<=@now
              AND receipt.user_id=@user AND receipt.route='rescue/battle_finish'
              AND receipt.operation_id=(cursor.response_json::jsonb #>> '{}')
              AND receipt.state='completed' AND receipt.request_fingerprint=@fingerprint
              AND request.auth_id=@auth AND request.accepted_user_id=@user
              AND request.battle_id=@battle AND request.status IN (3,4) AND NOT request.reward_committed
              AND receipt.completed_at=request.completed_at AND receipt.completed_at=cursor.completed_at
              AND receipt.response_json::jsonb->>'auth_id'=@auth_text
              AND receipt.response_json::jsonb->'rescue_info'=request.result_json;
            """,c,t);
        command.Parameters.AddWithValue("user",session.UserId);
        command.Parameters.AddWithValue("cursor","session:"+Digest(session.SessionId));
        command.Parameters.AddWithValue("legacy",Digest("native:battle_finish:"+fingerprint));
        command.Parameters.AddWithValue("bound",Digest("native:battle_finish:"+fingerprint+":"+auth.ToString(System.Globalization.CultureInfo.InvariantCulture)+":"+battle.ToString("D")));
        command.Parameters.AddWithValue("auth",auth);command.Parameters.AddWithValue("auth_text",auth.ToString(System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("battle",battle);command.Parameters.AddWithValue("fingerprint",fingerprint);
        command.Parameters.AddWithValue("now",now+ReplayWindow);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
