using System.Globalization;
using System.Text.Json.Nodes;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    internal static async Task EnsureKaleidoscopeNotAssessedAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, int id, CancellationToken ct)
    {
        // Native IsSublimation is status > 49. Preserve legacy assessed rows
        // even when they predate the independent assessment receipt.
        if (await ScalarAsync(c, t, $"""
                SELECT EXISTS(SELECT 1 FROM player_kaleidoscope_assessments
                    WHERE user_id=@user AND mode=@mode AND event_id=@id)
                    OR EXISTS(SELECT 1 FROM player_{mode}_statuses
                        WHERE user_id=@user AND {mode}_id=@id AND status>=50);
                """, ct, ("user", user), ("mode", mode), ("id", id)) is true)
            throw Error("kaleidoscope_already_assessed", "本次活动的万华镜已经昇华，不能再次兑换或修改装饰。");
    }

    private async Task<JsonObject> AssessKaleidoscopeAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, int id, string operationId, DateTimeOffset now, CancellationToken ct)
    {
        await EnsurePieceBattleIdleAsync(c, t, user, mode, ct);
        await EnsureKaleidoscopeNotAssessedAsync(c, t, user, mode, id, ct);
        var pieces = await ReadOwnedPiecesAsync(c, t, user, mode, id, ct);
        var rows = pieces.Select(node => node!.AsObject()).ToArray();
        var decorated = rows.Where(row => row["is_in_kaleidoscope"]!.GetValue<string>() == "1").ToArray();
        var undecorated = rows.Where(row => row["is_in_kaleidoscope"]!.GetValue<string>() == "0").ToArray();
        var balance = await PieceSaleBalanceAsync(c, t, user, mode, id, ct);
        var gross = mode == "totalwar"
            ? undecorated.Sum(row => (long)TotalWarPieceSaleValue(Number(row, "rarity")))
            : undecorated.Sum(row => (long)RaidPieceSaleValue(Number(row, "rarity")));
        var disposalReward = PieceSaleCredit(mode, balance, gross);
        var maxCost = mode == "raid" ? RaidKaleidoscopeCapacity(id, decorated)
            : TotalWarKaleidoscopeCapacity(id, decorated);
        var board = ProjectKaleidoscope(mode, id, maxCost, decorated);
        var score = Number(board, "assessment_score");
        var rewardType = mode == "raid" ? SpecializedGameplayShopCatalog.RaidPointAssortmentType
            : SpecializedGameplayShopCatalog.TotalWarPointAssortmentType;
        var disposalType = mode == "raid" ? 1101 : SpecializedGameplayShopCatalog.TotalWarAnotherPointAssortmentType;
        var source = $"specialized/{mode}_assess_kaleidoscope:{id}";

        if (mode == "raid")
            await ExecuteAsync(c, t, """
                INSERT INTO player_raid_statuses(user_id,raid_id,status,raid_point,total_raid_point,created_at,updated_at)
                VALUES(@user,@id,50,@score,@score,@now,@now)
                ON CONFLICT(user_id,raid_id) DO UPDATE SET status=50,
                    raid_point=player_raid_statuses.raid_point+EXCLUDED.raid_point,
                    total_raid_point=player_raid_statuses.total_raid_point+EXCLUDED.total_raid_point,updated_at=@now;
                """, ct, ("user", user), ("id", id), ("score", score), ("now", now));
        else
            await ExecuteAsync(c, t, """
                INSERT INTO player_totalwar_statuses(user_id,totalwar_id,status,another_point,total_another_point,
                    totalwar_point,total_totalwar_point,created_at,updated_at)
                VALUES(@user,@id,50,@sale,@sale,@score,@score,@now,@now)
                ON CONFLICT(user_id,totalwar_id) DO UPDATE SET status=50,
                    another_point=player_totalwar_statuses.another_point+EXCLUDED.another_point,
                    total_another_point=player_totalwar_statuses.total_another_point+EXCLUDED.total_another_point,
                    totalwar_point=player_totalwar_statuses.totalwar_point+EXCLUDED.totalwar_point,
                    total_totalwar_point=player_totalwar_statuses.total_totalwar_point+EXCLUDED.total_totalwar_point,
                    updated_at=@now;
                """, ct, ("user", user), ("id", id), ("score", score), ("sale", disposalReward), ("now", now));

        if (score > 0)
            await WriteAssessmentLedgerAsync(c, t, user, id, source + ":score", rewardType, score, now, ct);
        if (disposalReward > 0)
        {
            if (mode == "raid")
                await CreditRaidPieceCoinsAsync(c, t, user, id, source + ":pieces", "specialized-kaleidoscope",
                    disposalReward, now, ct);
            else
                await WriteAssessmentLedgerAsync(c, t, user, id, source + ":pieces", disposalType, disposalReward, now, ct);
        }
        // Sublimation consumes the entire collection. Only undecorated pieces
        // contribute the disposal reward; the receipt retains the scored board.
        await ExecuteAsync(c, t, $"""
            UPDATE player_{mode}_pieces SET status=0,is_in_kaleidoscope=false,disposed_at=@now,updated_at=@now
            WHERE user_id=@user AND {mode}_id=@id AND disposed_at IS NULL;
            """, ct, ("user", user), ("id", id), ("now", now));
        var response = new JsonObject
        {
            ["user_" + mode + "_status"] = mode == "raid"
                ? await ReadRaidStatusAsync(c, t, user, id, ct)
                : await ReadTotalWarStatusAsync(c, t, user, id, ct)
        };
        await ExecuteAsync(c, t, """
            INSERT INTO player_kaleidoscope_assessments(user_id,mode,event_id,operation_id,assessment_score,
                reward_assortment_type,reward_amount,disposal_assortment_type,disposal_reward,disposed_count,
                kaleidoscope_json,pieces_json,response_json,assessed_at)
            VALUES(@user,@mode,@id,@operation,@score,@reward_type,@score,@disposal_type,@sale,@disposed_count,
                @board::jsonb,@pieces::jsonb,@response::jsonb,@now);
            """, ct, ("user", user), ("mode", mode), ("id", id), ("operation", operationId),
            ("score", score), ("reward_type", rewardType), ("disposal_type", disposalType),
            ("sale", disposalReward), ("disposed_count", rows.Length), ("board", board.ToJsonString()),
            ("pieces", pieces.ToJsonString()), ("response", response.ToJsonString()), ("now", now));
        return response;
    }

    private static Task WriteAssessmentLedgerAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int id, string source, int assortmentType, long amount, DateTimeOffset now, CancellationToken ct) =>
        ExecuteAsync(c, t, """
            INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            VALUES(@user,@source,'specialized-kaleidoscope',@id,@type,0,@amount,@now);
            """, ct, ("user", user), ("id", id), ("source", source), ("type", assortmentType),
            ("amount", amount), ("now", now));
}
