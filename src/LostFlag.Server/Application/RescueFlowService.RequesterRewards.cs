using System.Globalization;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class RescueFlowService
{
    private async Task<Guid> RequireRequesterTargetAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int eventId, int battleId, CancellationToken ct)
    {
        var policy = services?.GetService<EventStageBattlePolicy>();
        var active = compatibilityEnabled && policy is not null
            ? await policy.ResolveActivePublishedStageAsync(battleId, ct) : null;
        if (active?.Definition.DeploymentId is not { } deployment || active.Group.RootEvent.EventId != eventId)
            throw Error("rescue_target_unavailable", "这个活动采配目标尚未开放或已结束。");
        var veryHard = FollowupEventBonusCatalog.Default.TryGetStage(battleId, out var bonus)
            ? bonus!.Difficulty == 3
            : active.Group.StageTypeDifficultyIndex.Where(rule => rule.StageType == active.Stage.StageType &&
                active.Stage.Cost >= rule.UseStaminaMin && active.Stage.Cost <= rule.UseStaminaMax)
                .Select(rule => rule.Difficulty).Distinct().SequenceEqual(new[] { 3 });
        if (!veryHard)
            throw Error("rescue_target_not_veryhard", "只能发布普通活动的极难关卡。");
        if (!await policy!.IsUnlockedAsync(user, active, ct))
            throw Error("rescue_target_locked", "请先解锁这个活动关卡，再发布采配委托。");
        if (Convert.ToBoolean(await ScalarAsync(c, t,
                "SELECT EXISTS(SELECT 1 FROM player_stage_progress WHERE user_id=@user AND stage_id=@battle AND is_cleared);",
                ct, ("user", user), ("battle", battleId)), CultureInfo.InvariantCulture))
            throw Error("rescue_target_already_cleared", "这个关卡已经通关，不能发布采配委托。");
        return deployment;
    }

    // Both players' asset locks and the request lock are already held. The
    // immutable deployment freezes the period even if completion happens later.
    private static async Task RecordRequesterSuccessAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long auth, DateTimeOffset now, CancellationToken ct)
    {
        var requester = await ScalarAsync(c, t, """
            INSERT INTO requester_rescue_entitlements(request_auth_id,requester_user_id,deployment_id,
                target_battle_category,target_battle_id,target_battle_level,completed_at)
            SELECT auth_id,requester_user_id,requester_deployment_id,1,target_battle_id,0,@now
            FROM player_rescue_requests WHERE auth_id=@auth AND requester_user_id IS NOT NULL
                AND requester_deployment_id IS NOT NULL AND target_battle_category=1 AND status=3
            ON CONFLICT DO NOTHING RETURNING requester_user_id;
            """, ct, ("auth", auth), ("now", now));
        // Accepted ruin battles settle from their frozen definition, even when
        // publication settings change before victory. Ordinary entitlements
        // retain their deployment identity and once-per-stage rules.
        requester ??= await ScalarAsync(c, t, """
            SELECT requester_user_id FROM player_rescue_requests
            WHERE auth_id=@auth AND requester_user_id IS NOT NULL
                AND target_battle_category=3 AND status=3
                AND requester_snapshot #>> '{ruin_info,definition,BattleZone,is_deep}' = '1';
            """, ct, ("auth", auth));
        if (requester is null) return;
        var gift = await PostgresPresentboxStore.DeliverInTransactionAsync(c, t,
            new PresentboxDeliveryCommand(Convert.ToInt64(requester, CultureInfo.InvariantCulture),
                "rescue-requester:" + auth.ToString(CultureInfo.InvariantCulture), "rescue_requester", auth,
                1002, 0, 500, "采配委托成功奖励", now, null, null), ct);
        if (gift.Status == PresentboxDeliveryStatus.Conflict || gift.Item is null)
            throw new InvalidOperationException("Requester rescue present-box delivery conflicted.");
        await ExecuteAsync(c, t,
            "UPDATE requester_rescue_entitlements SET presentbox_slot_id=@slot WHERE request_auth_id=@auth;",
            ct, ("slot", gift.Item.SlotId), ("auth", auth));
    }
}
