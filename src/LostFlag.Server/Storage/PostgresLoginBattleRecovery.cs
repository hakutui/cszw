using Npgsql;

namespace LostFlag.Server.Storage;

// A fresh authenticated login is the reliable boundary after a killed client.
// Completed results and background exploration are never abandoned here.
internal static class PostgresLoginBattleRecovery
{
    internal static async Task CloseInterruptedAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, CancellationToken ct)
    {
        const string sql = """
            -- Ordinary reads also expire tickets under the stamina row lock.
            -- Match that order before touching tickets to avoid lock inversion.
            SELECT user_id FROM player_battle_stamina WHERE user_id=@user FOR UPDATE;
            WITH expired AS (
                UPDATE battle_tickets SET state='expired',expired_at=NOW()
                WHERE user_id=@user AND state='active' RETURNING stamina_cost
            )
            UPDATE player_battle_stamina SET reserved_stamina=GREATEST(0,
                reserved_stamina-(SELECT COALESCE(SUM(stamina_cost),0)::integer FROM expired))
            WHERE user_id=@user;

            UPDATE training_tickets SET state='expired',expired_at=NOW()
            WHERE user_id=@user AND state='active';

            UPDATE player_ruin_battles SET result_type=0,
                completed_at=GREATEST(started_at,NOW()),
                finish_response='{"reward_event_point":"0","first_achieve_rewards":[],"is_first_clear":"0"}'::jsonb
            WHERE user_id=@user AND completed_at IS NULL AND NOT(snapshot ? 'rescue_auth_id');

            -- Product policy: a new login abandons the entire unfinished raid,
            -- including unclaimed phase rewards, without charging a ticket.
            UPDATE player_raid_boss_battles SET status=3,outcome='retired',
                completed_at=GREATEST(started_at,NOW()),updated_at=GREATEST(started_at,NOW()),
                result_json=result_json || '{"reward_discarded":true,"_login_abandoned":true}'::jsonb
            WHERE user_id=@user AND completed_at IS NULL;

            WITH retired AS (
                UPDATE player_totalwar_battles SET outcome='retired',
                    completed_at=GREATEST(started_at,NOW()),updated_at=GREATEST(started_at,NOW())
                WHERE user_id=@user AND completed_at IS NULL
                RETURNING user_id,totalwar_id,event_phase,stage_id
            ), stages AS (
                UPDATE player_totalwar_stages s SET status=CASE WHEN EXISTS(
                    SELECT 1 FROM player_totalwar_battles b
                    WHERE b.user_id=s.user_id AND b.totalwar_id=s.totalwar_id
                        AND b.event_phase=s.event_phase AND b.stage_id=s.stage_id
                        AND b.outcome='finished'
                        AND COALESCE((b.result_json->>'reward_committed')::boolean,false)=false
                    ) THEN 50 ELSE 90 END,updated_at=NOW()
                FROM retired r WHERE s.user_id=r.user_id AND s.totalwar_id=r.totalwar_id
                    AND s.event_phase=r.event_phase AND s.stage_id=r.stage_id
                RETURNING s.user_id,s.totalwar_id,s.event_phase,s.stage_id,s.status
            )
            DELETE FROM player_totalwar_stage_deck_infos d USING stages s
            WHERE d.user_id=s.user_id AND d.totalwar_id=s.totalwar_id
                AND d.event_phase=s.event_phase AND d.stage_id=s.stage_id
                AND d.deck_type=1 AND s.status=90;

            -- Story exhibition attempts are session-bound and have no abandon
            -- state. Invalidate only their unfinished attempt, retaining wins.
            UPDATE story_exhibition_battles SET session_fingerprint=''
            WHERE user_id=@user AND state='pending';

            UPDATE player_rescue_requests SET status=5,updated_at=GREATEST(created_at,NOW())
            WHERE accepted_user_id=@user AND status=2 AND npc_user_id IS NULL AND target_battle_category<>3;

            -- NPC inventories belong to the commission. A fresh login releases
            -- the abandoned attempt through the normal identity-fencing path.
            UPDATE npc_rescue_commissions n SET lease_expires_at=r.created_at
            FROM player_rescue_requests r WHERE n.request_auth_id=r.auth_id
                AND r.accepted_user_id=@user AND r.status=2 AND n.completed_at IS NULL;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user", userId);
        await command.ExecuteNonQueryAsync(ct);
    }
}
