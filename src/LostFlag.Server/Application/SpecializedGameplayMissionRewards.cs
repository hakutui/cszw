using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    internal async Task AppendMissionPlayerStatusAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        PlayerAssetBalances balances, DateTimeOffset now, CancellationToken ct, JsonObject response)
    {
        var stamina = await SpendStaminaAsync(c, t, user, 0, now, ct);
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct);
        response["user_status"] = PlayerProtocolProjection.BuildUserStatus(player, now, stamina, balances);
    }

    internal async Task GrantMissionRewardsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        SpecializedGameplayMission mission, DateTimeOffset now, CancellationToken ct, JsonObject response)
    {
        var totalWar = mission.Mode == Configuration.GameplayMode.TotalWar
            ? totalWarCatalog.TotalWar(mission.EventTotalWarId > 0 ? mission.EventTotalWarId : mission.ConditionType == 1703
                ? totalWarCatalog.TotalWarIds.Single(id => totalWarCatalog.TotalWar(id).EventGroupId == mission.ConditionId)
                : mission.ConditionId)
            : null;
        if (totalWar is not null && !SpecializedGameplayMissionCatalog.IsForTotalWar(mission, totalWar))
            throw Error("specialized_reward_unrecovered", "任务活动身份无效。");
        var ordinary = mission.Rewards.Where(r => r.AnyType is not (1032 or 1033 or 7011)).ToArray();
        foreach (var batch in ordinary.Chunk(20))
        {
            var native = new JsonArray();
            await GrantAssetsAsync(c, t, user, "specialized-mission", mission.MissionId,
                batch.Select(r => new PlayerAssetMutation(r.AnyType, r.AnyId, r.Amount)).ToArray(), now, ct, native);
            var drawings = new Queue<long>(native.OfType<JsonObject>()
                .Where(r => r["any_type"]?.ToString() == "2202")
                .Select(r => long.Parse(r["any_id"]!.ToString(), CultureInfo.InvariantCulture)));
            foreach (var reward in batch.Where(reward =>
                !ExpeditionDrawingSelectionPolicy.IsDisabled(reward.AnyType, reward.AnyId)))
                response["rewards"]!.AsArray().Add(LaunchEventMissionProjection.Reward(reward,
                    reward.AnyType == 2202 ? drawings.Dequeue() : mission.MissionId));
            await PostgresRuinInventoryStore.RecordGrantsAsync(c, t, user,
                batch.Where(r => r.AnyType is 10101 or 10201 or 2601 or 2602)
                    .Select(r => new PlayerAssetMutation(r.AnyType, r.AnyId, r.Amount)).ToArray(), now, ct);
        }
        foreach (var reward in mission.Rewards.Where(r => r.AnyType is 1032 or 1033 or 7011))
        {
            long uniqueId = mission.MissionId;
            if (reward.AnyType == 1032)
            {
                if (reward.AnyId != totalWar?.EventGroupId) throw Error("specialized_reward_unrecovered", "任务货币身份无效。");
                await ExecuteAsync(c, t, """
                    INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
                    VALUES(@user,@event,@amount,@amount,@now) ON CONFLICT(user_id,event_group_id) DO UPDATE SET
                        event_point=player_event_progress.event_point+EXCLUDED.event_point,
                        total_event_point=player_event_progress.total_event_point+EXCLUDED.total_event_point,updated_at=@now;
                    """, ct, ("user", user), ("event", reward.AnyId), ("amount", reward.Amount), ("now", now));
            }
            else if (reward.AnyType == 1033)
            {
                if (reward.AnyId != totalWar?.Id) throw Error("specialized_reward_unrecovered", "任务货币身份无效。");
                await ExecuteAsync(c, t, """
                    INSERT INTO player_totalwar_statuses(user_id,totalwar_id,another_point,total_another_point,created_at,updated_at)
                    VALUES(@user,@event,@amount,@amount,@now,@now) ON CONFLICT(user_id,totalwar_id) DO UPDATE SET
                        another_point=player_totalwar_statuses.another_point+EXCLUDED.another_point,
                        total_another_point=player_totalwar_statuses.total_another_point+EXCLUDED.total_another_point,updated_at=@now;
                    """, ct, ("user", user), ("event", reward.AnyId), ("amount", reward.Amount), ("now", now));
            }
            else
            {
                if (reward.Amount <= 0) throw Error("specialized_reward_unrecovered", "任务跡形数量无效。");
                var fixedPiece = raidCatalog.PieceFixedGenerators.SingleOrDefault(p => Number(p, "id") == reward.AnyId)
                    ?? throw Error("specialized_reward_unrecovered", "任务固定跡形规则未恢复。");
                var id = Number(fixedPiece, "raid_id");
                if (id != (mission.EventRaidId > 0 ? mission.EventRaidId : 17))
                    throw Error("specialized_reward_unrecovered", "任务跡形活动身份无效。");
                var element = Number(fixedPiece, "raid_piece_element_id");
                var rarity = Number(fixedPiece, "rarity"); var cost = Number(fixedPiece, "cost");
                var effect = Number(fixedPiece, "raid_piece_effect_id"); var size = Number(fixedPiece, "effect_size");
                if (response["user_raid_pieces"] is not JsonArray pieces) response["user_raid_pieces"] = pieces = new JsonArray();
                for (var index = 0; index < reward.Amount; index++)
                {
                    uniqueId = await InsertPieceAsync(c, t, "player_raid_pieces", "raid_id", "raid_piece_element_id",
                        "raid_piece_effect_id", user, id, element, rarity, cost, effect, size, checked(cost * size), now, ct);
                    pieces.Add(PieceJson(uniqueId, id, element, rarity, cost, effect, size, checked(cost * size), "raid"));
                    response["rewards"]!.AsArray().Add(LaunchEventMissionProjection.Reward(reward with { Amount = 1 }, uniqueId));
                }
            }
            await ExecuteAsync(c, t, """
                INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
                VALUES(@user,@key,'specialized-mission',@source,@type,@id,@amount,@now);
                """, ct, ("user", user), ("key", "specialized-mission:" + Guid.NewGuid().ToString("N")),
                ("source", mission.MissionId), ("type", reward.AnyType), ("id", reward.AnyId), ("amount", reward.Amount), ("now", now));
            if (reward.AnyType != 7011)
                response["rewards"]!.AsArray().Add(LaunchEventMissionProjection.Reward(reward, uniqueId));
        }
        if (totalWar is not null)
        {
            await using (var command = new NpgsqlCommand("SELECT event_point,total_event_point FROM player_event_progress WHERE user_id=@user AND event_group_id=@event;", c, t))
            {
                command.Parameters.AddWithValue("user", user);
                command.Parameters.AddWithValue("event", totalWar.EventGroupId);
                await using var reader = await command.ExecuteReaderAsync(ct);
                var found = await reader.ReadAsync(ct);
                response["user_events"] = new JsonArray(new JsonObject
                {
                    ["event_group_id"] = totalWar.EventGroupId.ToString(CultureInfo.InvariantCulture), ["status"] = EventProgressProtocolProjection.ActiveCompatibilityStatus,
                    ["event_point"] = (found ? reader.GetInt64(0) : 0).ToString(CultureInfo.InvariantCulture),
                    ["total_event_point"] = (found ? reader.GetInt64(1) : 0).ToString(CultureInfo.InvariantCulture)
                });
            }
            response["user_totalwar_status"] = await ReadTotalWarStatusAsync(c, t, user, totalWar.Id, ct);
        }
    }

    private async Task RecordMissionCommitAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        string route, JsonObject body, JsonObject response, BigInteger scoreBefore,
        string operation, DateTimeOffset now, CancellationToken ct)
    {
        if (route is not ("totalwar_commit_score" or "totalwar_commit_score_skip")) return;
        var id = Number(body, "totalwar_id");
        var count = body["skip_num"] is null ? 1 : Number(body, "skip_num");
        var gained = ParseScore(response["updated_user_data"]?["user_totalwar_status"]?["total_score"]) - scoreBefore;
        if (count <= 0 || gained < 0 || gained % count != 0)
            throw Error("specialized_commit_missing", "任务战果回执未保存。");
        var score = gained / count;
        await ExecuteAsync(c, t, """
            INSERT INTO player_totalwar_mission_commits(user_id,operation_id,totalwar_id,event_phase,commit_count,single_score,committed_at)
            VALUES(@user,@operation,@event,@phase,@count,@score::numeric,@now);
            """, ct, ("user", user), ("operation", operation), ("event", id), ("count", count),
            ("score", score.ToString(CultureInfo.InvariantCulture)), ("now", now), ("phase", Number(body, "event_phase")));
    }
}
