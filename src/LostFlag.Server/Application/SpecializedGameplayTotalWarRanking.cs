using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private async Task<int> ReadScorePhaseAsync(NpgsqlConnection c, NpgsqlTransaction t,
        int id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT alliance_score::text,event_phase FROM specialized_totalwar_global_status WHERE totalwar_id=@id;
            """, c, t);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? Publication().TotalWarScorePhase(BigInteger.Parse(reader.GetString(0), CultureInfo.InvariantCulture), reader.GetInt32(1), id)
            : 1;
    }

    private async Task<JsonObject> ReadTotalWarRankingAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int id, string route, JsonObject body, CancellationToken ct)
    {
        var range = PieceRankingRange(body);
        var detail = route.EndsWith("_detail", StringComparison.Ordinal);
        var total = route.Contains("_total_score_", StringComparison.Ordinal);
        var phase = body["event_phase"] is null
            ? Publication().UsesTotalWarScorePhases
                ? await ReadScorePhaseAsync(c, t, id, ct) : CurrentTotalWarPhase(id)
            : Number(body, "event_phase");
        if (!totalWarCatalog.Phases(id).Any(p => p.EventPhase == phase))
            throw Error("invalid_totalwar_phase", "封灭战阶段不正确。");
        var scoreExpression = total
            ? "phase_totals.score"
            : "best.score";
        // Ranking reads one compact row per player. Large snapshots are loaded
        // only for the requested page below.
        var query = $"""
            WITH best AS (
                SELECT * FROM totalwar_ranking_best WHERE totalwar_id=@id AND phase=@phase AND include_prior=@total
            ), phase_totals AS (
                SELECT user_id,SUM(score) score,MAX(updated_at) updated_at
                FROM totalwar_ranking_totals WHERE totalwar_id=@id AND phase<=@phase GROUP BY user_id
            ), ranked AS MATERIALIZED (
                SELECT best.user_id,{scoreExpression} score,best.completed_at,best.battle_id,best.operation_id,
                    ROW_NUMBER() OVER(ORDER BY {scoreExpression} DESC,best.completed_at,best.user_id) rank,
                    CASE WHEN @total THEN phase_totals.updated_at ELSE best.completed_at END last_updated
                FROM best LEFT JOIN phase_totals ON phase_totals.user_id=best.user_id
                JOIN players ON players.user_id=best.user_id AND players.is_created
                WHERE NOT @total OR phase_totals.user_id IS NOT NULL
            )
            """;
        var records = new JsonArray();
        var users = new List<long>();
        long count = 0;
        DateTimeOffset? latest = null;
        await using (var command = new NpgsqlCommand(query + """
            SELECT page.user_id,page.score::text,page.rank,page.completed_at,
                CASE WHEN NOT @total AND @detail THEN COALESCE(b.result_json->'commit_snapshot',o.response_json::jsonb->'snapshot')::text ELSE NULL END,
                totals.record_num,totals.last_updated
            FROM (SELECT COUNT(*) record_num,MAX(last_updated) last_updated FROM ranked) totals
            LEFT JOIN LATERAL (
                SELECT * FROM ranked
                WHERE rank BETWEEN @top AND @bottom OR (@self AND user_id=@user)
            ) page ON true
            LEFT JOIN player_totalwar_battles b ON NOT @total AND @detail AND b.battle_id=page.battle_id
            LEFT JOIN player_operations o ON NOT @total AND @detail AND o.user_id=page.user_id
                AND o.operation_id=page.operation_id AND o.route='specialized/totalwar_retained_commit'
            ORDER BY page.rank;
            """, c, t))
        {
            Bind(command, ("id", id), ("phase", phase), ("total", total), ("top", range.Top), ("bottom", range.Bottom),
                ("self", !detail && range.IncludeSelf), ("user", user), ("detail", detail));
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                count = reader.GetInt64(5);
                latest = reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6);
                if (reader.IsDBNull(0)) continue;
                var rankedUser = reader.GetInt64(0);
                users.Add(rankedUser);
                var record = new JsonObject
                {
                    ["user_id"] = PieceText(rankedUser), ["rank"] = PieceText(reader.GetInt64(2)),
                    ["score"] = ScoreJson(BigInteger.Parse(reader.GetString(1), CultureInfo.InvariantCulture)),
                    ["achieved_time"] = RankingTime(reader.GetFieldValue<DateTimeOffset>(3))
                };
                if (detail && !total)
                {
                    var decks = new JsonArray();
                    foreach (var row in JsonNode.Parse(reader.GetString(4))!.AsArray().OfType<JsonObject>())
                    {
                        var deck = row["ranking_deck"]?.DeepClone() as JsonObject
                            ?? throw Error("totalwar_ranking_detail_not_recovered", "该次封灭战记录未保存完整编队快照，暂不能查看详情。");
                        var owner = totalWarCatalog.Phases(id).Single(p => p.StageIds.Contains(Number(row, "stage_id")));
                        deck["stage_slot"] = PieceText(owner.StageIds.ToList().IndexOf(Number(row, "stage_id")) + 1);
                        deck["score"] = row["score"]!.DeepClone();
                        decks.Add(deck);
                    }
                    record["deck_infos"] = decks;
                }
                records.Add(record);
            }
        }
        var response = new JsonObject
        {
            ["ranking_user_infos"] = await RankingUsersAsync(c, t, user, users.ToArray(), detail, "totalwar", ct)
        };
        if (detail)
        {
            if (!total) response["high_score_ranking"] = new JsonObject
                { ["last_update_time"] = RankingTime(latest), ["records"] = records };
            return response;
        }
        response[total ? "total_score_ranking" : "high_score_ranking"] = new JsonObject
        {
            ["last_updated_time"] = RankingTime(latest), ["record_num"] = PieceText(count),
            ["overflow_record_num"] = "0", ["records"] = records
        };
        await AddRankingFriendInfoAsync(c, t, user, response, ct);
        return response;
    }
}
