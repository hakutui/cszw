using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    internal async Task<JsonObject?> ReadRaidRecoveryAsync(
        FriendSession session, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await GameplayMercenarySelection.LockAsync(c, t, session.UserId, [], ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(c, t, session, ct);
        await RecoverExpiredRaidAsync(c, t, session.UserId, now, ct);
        var battle = await ReadRaidBattleRowAsync(c, t, session.UserId, ct);
        if (battle is null)
        {
            await t.CommitAsync(ct);
            return null;
        }
        var previousSession = await ScalarAsync(c, t, """
            SELECT CASE WHEN b.result_json ? '_raid_attempt_session'
                THEN b.result_json->>'_raid_attempt_session' <> @session
                ELSE b.updated_at < p.last_login_at END
            FROM player_raid_boss_battles b JOIN players p ON p.user_id=b.user_id
            WHERE b.battle_id=@battle;
            """, ct, ("battle", battle.BattleId), ("session", RaidSessionDigest(session)));
        if (battle.Status == 10)
        {
            // Native recovery resumes at the phase break, not inside combat.
            // Only a new authenticated login may abandon the interrupted team.
            // Keep its use, frozen HP and cleared rewards; never award a victory.
            if (previousSession is not true)
            {
                await t.CommitAsync(ct);
                return null;
            }
            await ExecuteAsync(c, t, """
                UPDATE player_raid_boss_battles SET status=20,updated_at=@now,
                    result_json=result_json || jsonb_build_object('_raid_interrupted_out_nos',
                        COALESCE(result_json->'_raid_interrupted_out_nos','[]'::jsonb) ||
                        (SELECT jsonb_agg(r->>'out_no') FROM jsonb_array_elements(sorted_out_decks_info_json) r
                            WHERE r->>'is_committed'='0')),
                    sorted_out_decks_info_json=(SELECT jsonb_agg(
                        CASE WHEN r->>'is_committed'='0'
                        THEN r || '{"is_committed":"1"}'::jsonb ELSE r END ORDER BY n)
                        FROM jsonb_array_elements(sorted_out_decks_info_json) WITH ORDINALITY e(r,n))
                WHERE battle_id=@battle AND completed_at IS NULL AND status=10;
                """, ct, ("battle", battle.BattleId), ("now", now));
        }
        else if (battle.Status != 20)
        {
            await t.CommitAsync(ct);
            return null;
        }
        var decks = await PostgresSpecializedDeckStore.ReadInTransactionAsync(c, t, session.UserId, ct);
        var response = new JsonObject
        {
            ["user_raid_boss_battle"] = await ReadRaidBattleAsync(c, t, session.UserId, battle.RaidId, ct),
            ["user_raid_status"] = await ReadRaidStatusAsync(c, t, session.UserId, battle.RaidId, ct),
            ["user_raid_kaleidoscope"] = await ReadKaleidoscopeAsync(c, t, session.UserId, "raid", battle.RaidId, ct),
            ["user_raid_pieces"] = await ReadOwnedPiecesAsync(c, t, session.UserId, "raid", battle.RaidId, ct),
            ["user_raid_decks"] = SpecializedDeckFlowService.BuildRaidGroups(decks),
            ["achieved_max_level"] = await ReadRaidAchievedMaxLevelAsync(c, t, session.UserId, battle.RaidId, ct),
            ["reward"] = EmptyRaidReward(),
            ["extends_rewards"] = new JsonObject { ["event_point"] = new JsonObject
                { ["base_reward"] = "0", ["effective_reward"] = "0" } }
        };
        BattleMechanismSnapshot.RemovePrivateState(response);
        await t.CommitAsync(ct);
        return response;
    }

    private static string RaidSessionDigest(FriendSession session) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session.SessionId)));

    private static async Task ValidateRaidStartReplayAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonObject response, CancellationToken ct)
    {
        if (response["user_raid_boss_battle"] is not JsonObject battle ||
            !Guid.TryParse(battle["battle_id"]?.ToString(), out var battleId)) return;
        if (await ScalarAsync(c, t, """
            SELECT EXISTS(SELECT 1 FROM player_raid_boss_battles
                WHERE user_id=@user AND battle_id=@battle
                    AND result_json->>'_login_abandoned'='true');
            """, ct, ("user", user), ("battle", battleId)) is true)
            throw Error("raid_battle_interrupted", "该次出战已在重新登录时撤退，请重新开始。");
        var attempt = battle["sorted_out_decks_info"]?.AsArray().OfType<JsonObject>()
            .SingleOrDefault(row => row["is_committed"]?.ToString() == "0");
        if (attempt is null) return;
        if (await ScalarAsync(c, t, """
            SELECT EXISTS(SELECT 1 FROM player_raid_boss_battles
                WHERE user_id=@user AND battle_id=@battle
                AND (result_json->'_raid_interrupted_out_nos') ? @out);
            """, ct, ("user", user), ("battle", battleId), ("out", attempt["out_no"]!.ToString())) is true)
            throw Error("raid_battle_interrupted", "该次出战已中断，请返回恢复战局。");
    }
}
