using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal sealed partial class MissionFlowService
{
    public async Task<FlowResponse> CharacterListAsync(ProtocolRequest request, CancellationToken ct)
    {
        await RequireAuthorizedSessionAsync(request, ct);
        throw new ProtocolException("character_board_disabled", "角色任务页已停用，请前往角色详情查看和领取。");
    }

    public async Task<FlowResponse> CharacterRewardGainAsync(ProtocolRequest request, CancellationToken ct)
    {
        await RequireAuthorizedSessionAsync(request, ct);
        throw new ProtocolException("character_batch_claim_disabled", "角色任务一键领取已停用，请前往角色详情领取。");
    }

    private async Task<IReadOnlyList<CharacterMissionClaimCandidate>> ReadCharacterBoardCandidatesAsync(PlayerRecord player, CancellationToken ct)
    {
        var result = new List<CharacterMissionClaimCandidate>();
        if (characterMissionCatalog is null || unitBattleWinCountStore is null || koikoiMissionCountStore is null)
            return result;
        // These stores already return all owned characters' counters. Read once
        // for the board rather than repeating every query for every character.
        var battleWins = await unitBattleWinCountStore.GetAsync(player.UserId, ct);
        var koikoiWins = await koikoiMissionCountStore.GetWinCountsAsync(player.UserId, ct);
        var koikoiYaku = await koikoiMissionCountStore.GetYakuAsync(player.UserId, ct);
        var koikoiPoints = await koikoiMissionCountStore.GetBestWinningPointsAsync(player.UserId, ct);
        var skills = unitSkillReader is null ? Array.Empty<PlayerUnitSkillRecord>()
            : await unitSkillReader.GetUnitSkillsAsync(player.UserId, ct);
        foreach (var unit in player.Units.OrderBy(unit => unit.UnitId))
        {
            var counters = new CharacterMissionCounters(ReadCount(battleWins, unit.UnitId),
                ReadCount(koikoiWins, unit.UnitId), koikoiYaku.TryGetValue(unit.UnitId, out var yaku) ? yaku : new HashSet<int>())
            {
                KoikoiBestWinningPoint = ReadCount(koikoiPoints, unit.UnitId),
                UnitSkillLevelsByTypeAndSlot = unitSkillReader is null ? null : skills.Where(skill => skill.UnitId == unit.UnitId)
                    .GroupBy(skill => (skill.LearningType, skill.SkillSlot))
                    .ToDictionary(group => group.Key, group => group.Last().SkillLevel)
            };
            foreach (var mission in characterMissionCatalog.GetMissionsForUnit(unit.UnitId)
                         .OrderBy(mission => mission.SortNo).ThenBy(mission => mission.MissionId))
            {
                var progress = CharacterMissionEvaluator.ResolveProgress(mission, unit, counters);
                result.Add(new CharacterMissionClaimCandidate(mission.MissionId, progress,
                    CharacterMissionEvaluator.IsAchieved(mission, progress),
                    characterMissionCatalog.GetRewardGrants(mission), unit.UnitId));
            }
        }
        return result;
    }

    private async Task<JsonArray> BuildCharacterBoardAsync(PlayerRecord player, CancellationToken ct)
    {
        var candidates = await ReadCharacterBoardCandidatesAsync(player, ct);
        var unclaimed = new List<CharacterMissionClaimCandidate>();
        if (characterMissionRewardClaims is null) return new JsonArray();
        var claimedByUnit = await characterMissionRewardClaims.ListClaimedMissionIdsByUnitAsync(
            player.UserId, candidates.Select(candidate => candidate.UnitId).ToArray(), ct);
        foreach (var unit in candidates.GroupBy(candidate => candidate.UnitId))
        {
            var claimed = claimedByUnit[unit.Key];
            unclaimed.AddRange(unit.Where(candidate => !claimed.Contains(candidate.MissionId)));
        }
        return new JsonArray(unclaimed.OrderByDescending(candidate => candidate.IsAchieved)
            .ThenBy(candidate => candidate.UnitId).ThenBy(candidate => candidate.MissionId).Select(candidate =>
            {
                var row = BuildMissionRow(candidate.MissionId, candidate.IsAchieved ? "2" : "1", candidate.Progress);
                row["unit_id"] = candidate.UnitId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return (JsonNode?)row;
            }).ToArray());
    }
}

internal static class BatchOperationRequest
{
    internal static string RequireId(JsonObject body, string name)
    {
        if (body[name] is JsonValue value && value.TryGetValue<string>(out var id) &&
            PlayerOperationIdPolicy.IsValid(id)) return id;
        throw new ProtocolException("operation_id_invalid", "操作编号格式无效。");
    }
}
