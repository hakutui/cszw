using System.Numerics;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private async Task<List<(Guid Id, int Stage, int Level, JsonObject Deck, BigInteger Score, int BonusDrops, int ExtraSlots)>>
        ReadEngagedTotalWarResultsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, int id, int phase, CancellationToken ct)
    {
        var phases = totalWarCatalog.Phases(id).Where(p => p.EventPhase <= phase).OrderBy(p => p.EventPhase).ToArray();
        var current = phases.Single(p => p.EventPhase == phase);
        var results = new List<(Guid, int, int, JsonObject, BigInteger, int, int)>();
        for (var slot = 0; slot < current.StageIds.Count; slot++)
        {
            // A retained row is accepted only while engaged and backed by its
            // own finished battle (or the same inherited slot in an earlier phase).
            // Never consume unrelated old-phase pending results or a retired slot.
            var sources = phases.Where(p => p.StageIds.Count > slot).Select(p => p.StageIds[slot]).ToArray();
            await using var command = new NpgsqlCommand("""
                SELECT b.battle_id,d.boss_level,b.deck_json::text,d.score_36_25,d.score_24_13,d.score_12_1,
                    d.boost_drop_box_num,COALESCE((b.result_json->>'extended_equipment_slots')::int,0)
                FROM player_totalwar_stage_deck_infos d
                JOIN player_totalwar_stages s USING(user_id,totalwar_id,event_phase,stage_id)
                JOIN LATERAL (
                    SELECT b.battle_id,b.result_json,b.deck_json FROM player_totalwar_battles b
                    WHERE b.user_id=d.user_id AND b.totalwar_id=d.totalwar_id AND b.event_phase<=d.event_phase
                        AND b.stage_id=ANY(@sources) AND b.outcome='finished' AND b.completed_at IS NOT NULL
                        AND (NOT @scorephases OR b.event_phase=d.event_phase OR
                            COALESCE((b.result_json->>'reward_committed')::boolean,false))
                        AND b.boss_level=d.boss_level AND b.score_36_25=d.score_36_25
                        AND b.score_24_13=d.score_24_13 AND b.score_12_1=d.score_12_1
                        AND md5(COALESCE(b.result_json->'stage_deck',b.result_json->'ranking_deck')::text)=md5(d.deck_json::text)
                        AND COALESCE(b.result_json->'stage_deck',b.result_json->'ranking_deck')=d.deck_json
                    ORDER BY b.event_phase DESC,b.completed_at DESC,b.battle_id DESC LIMIT 1
                ) b ON true
                WHERE d.user_id=@user AND d.totalwar_id=@event AND d.event_phase=@phase
                    AND d.stage_id=@stage AND d.deck_type=1 AND s.status=50;
                """, c, t);
            Bind(command, ("user", user), ("event", id), ("phase", phase), ("stage", current.StageIds[slot]), ("sources", sources));
            command.Parameters.AddWithValue("scorephases", Publication().UsesTotalWarScorePhases);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
                results.Add((reader.GetGuid(0), current.StageIds[slot], reader.GetInt32(1),
                    JsonNode.Parse(reader.GetString(2))!.AsObject(),
                    (BigInteger)reader.GetDecimal(3) * BigInteger.Pow(10, 24) +
                    (BigInteger)reader.GetDecimal(4) * BigInteger.Pow(10, 12) + (BigInteger)reader.GetDecimal(5),
                    reader.GetInt32(6), reader.GetInt32(7)));
        }
        return results;
    }

    private static async Task SaveRetainedTotalWarCommitAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        int id, int phase, string operationId, JsonArray snapshot, DateTimeOffset now, CancellationToken ct)
    {
        // An inherited confirmation has no new battle ticket to store its snapshot.
        // Keep an immutable receipt rather than inventing a battle or overwriting
        // the original phase's confirmed history. The outer operation owns replay.
        var receipt = new JsonObject
        {
            ["totalwar_id"] = id, ["event_phase"] = phase, ["snapshot"] = snapshot.DeepClone()
        };
        const string route = "specialized/totalwar_retained_commit";
        var fingerprint = JsonSemanticFingerprint.Compute(receipt);
        var claim = await PostgresPlayerOperationStore.ClaimAsync(c, t, user, route, operationId, fingerprint, now, ct);
        if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
            throw Error("specialized_operation_conflict", "封灭战确认回执已存在。");
        await PostgresPlayerOperationStore.CompleteAsync(c, t, user, route, operationId, fingerprint, receipt.ToJsonString(), now, ct);
    }
}
