using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private async Task InheritTotalWarStagesAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int id, int phase, CancellationToken ct)
    {
        var phases = totalWarCatalog.Phases(id).OrderBy(p => p.EventPhase).ToArray();
        await using var batch = new NpgsqlBatch(c, t);
        for (var index = 1; index < phases.Length && phases[index].EventPhase <= phase; index++)
        {
            var previous = phases[index - 1];
            var current = phases[index];
            for (var slot = 0; slot < Math.Min(previous.StageIds.Count, current.StageIds.Count); slot++)
            {
                var command = new NpgsqlBatchCommand("""
                    WITH inherited AS (
                        INSERT INTO player_totalwar_stages(user_id,totalwar_id,event_phase,stage_id,status,created_at,updated_at)
                        SELECT user_id,totalwar_id,@phase,@stage,status,created_at,updated_at
                        FROM player_totalwar_stages WHERE user_id=@user AND totalwar_id=@event
                            AND event_phase=@oldphase AND stage_id=@oldstage AND status=50
                            AND (NOT @scorephases OR NOT EXISTS (
                                SELECT 1 FROM player_totalwar_battles b
                                WHERE b.user_id=@user AND b.totalwar_id=@event
                                    AND b.event_phase=@oldphase AND b.stage_id=@oldstage
                                    AND (b.completed_at IS NULL OR (b.outcome='finished'
                                        AND COALESCE((b.result_json->>'reward_committed')::boolean,false)=false))))
                        ON CONFLICT DO NOTHING RETURNING user_id
                    )
                    INSERT INTO player_totalwar_stage_deck_infos
                        (user_id,totalwar_id,event_phase,stage_id,deck_type,deck_id,deck_json,
                         score_36_25,score_24_13,score_12_1,boss_level,remaining_time_limit,
                         mvp_unit_id,cleared_at,updated_at,drop_box_rank,drop_box_num,boost_drop_box_num)
                    SELECT d.user_id,d.totalwar_id,@phase,@stage,d.deck_type,d.deck_id,d.deck_json,
                        d.score_36_25,d.score_24_13,d.score_12_1,d.boss_level,d.remaining_time_limit,
                        d.mvp_unit_id,d.cleared_at,d.updated_at,d.drop_box_rank,d.drop_box_num,d.boost_drop_box_num
                    FROM player_totalwar_stage_deck_infos d JOIN inherited i ON i.user_id=d.user_id
                    WHERE d.user_id=@user AND d.totalwar_id=@event AND d.event_phase=@oldphase AND d.stage_id=@oldstage;
                    """);
                command.Parameters.AddWithValue("user", user);
                command.Parameters.AddWithValue("event", id);
                command.Parameters.AddWithValue("oldphase", previous.EventPhase);
                command.Parameters.AddWithValue("phase", current.EventPhase);
                command.Parameters.AddWithValue("oldstage", previous.StageIds[slot]);
                command.Parameters.AddWithValue("stage", current.StageIds[slot]);
                command.Parameters.AddWithValue("scorephases", Publication().UsesTotalWarScorePhases);
                batch.BatchCommands.Add(command);
            }
        }
        // Commands remain ordered: later phases inherit rows inserted earlier
        // in this same transaction, with one database round trip.
        if (batch.BatchCommands.Count > 0)
            await batch.ExecuteNonQueryAsync(ct);
    }
}
