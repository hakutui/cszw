using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace LostFlag.Server.Storage;

/// <summary>
/// Immutable deterministic stage-settlement values recovered from the 7.4.0
/// event_stages, stages, and stage_missions Master tables. This catalog
/// intentionally excludes random drops, bonuses, thresholds, currencies,
/// shops, and reward claims.
/// </summary>
public sealed class RecoveredEventPointCatalog
{
    public const string FileName = "recovered-event-stage-points-740.json";

    private readonly IReadOnlyDictionary<int, RecoveredEventPointRule> rulesByStageId;
    private readonly IReadOnlyDictionary<int, RecoveredEventPointRule> followupRulesByStageId;

    private RecoveredEventPointCatalog(
        IReadOnlyList<RecoveredEventPointRule> rules,
        IReadOnlyDictionary<int, RecoveredEventPointRule> followupRules)
    {
        Rules = rules;
        rulesByStageId = new ReadOnlyDictionary<int, RecoveredEventPointRule>(
            rules.ToDictionary(rule => rule.StageId));
        followupRulesByStageId = new ReadOnlyDictionary<int, RecoveredEventPointRule>(
            followupRules.ToDictionary(pair => pair.Key, pair => pair.Value));
    }

    public IReadOnlyList<RecoveredEventPointRule> Rules { get; }

    public static RecoveredEventPointCatalog LoadFromContentRoot(string contentRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, FileName));
    }

    public static RecoveredEventPointCatalog Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var json = utf8.GetString(File.ReadAllBytes(path));
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (root.GetProperty("schema_version").GetString() != "recovered-event-stage-points-740/v2" ||
            root.GetProperty("source").GetString() !=
            "verified-7.4.0 event_stages.csv + stages.csv + stage_missions.csv")
        {
            throw new InvalidOperationException("The recovered event-point catalog has invalid provenance.");
        }

        ValidateSharedMissionRewards(root);

        var rules = root.GetProperty("stages")
            .EnumerateArray()
            .Select(element => new RecoveredEventPointRule(
                element.GetProperty("event_group_id").GetInt32(),
                element.GetProperty("stage_id").GetInt32(),
                element.GetProperty("base_event_point").GetInt32(),
                element.GetProperty("reward_user_exp").GetInt32(),
                element.GetProperty("first_clear_reward_user_exp").GetInt32(),
                element.GetProperty("reward_unit_exp").GetInt32(),
                element.GetProperty("reward_skill_point").GetInt32()))
            .ToArray();

        if (rules.Length != 63 ||
            rules.Any(rule =>
                rule.EventGroupId is < 1 or > 5 ||
                rule.BaseEventPoint <= 0 ||
                rule.RewardUserExperience <= 0 ||
                rule.FirstClearRewardUserExperience != 1000 ||
                rule.RewardUnitExperience <= 0 ||
                rule.RewardSkillPoint != 10) ||
            rules.Select(rule => rule.StageId).Distinct().Count() != rules.Length ||
            !HasExactStageMapping(rules))
        {
            throw new InvalidOperationException("The recovered event-point catalog must contain 63 unique positive stage rules.");
        }

        var followupPath = Path.Combine(
            Path.GetDirectoryName(path) ?? string.Empty,
            "followup-event-stage-rewards-740.json");
        return new RecoveredEventPointCatalog(rules, File.Exists(followupPath)
            ? LoadFollowupRules(followupPath)
            : new Dictionary<int, RecoveredEventPointRule>());
    }

    public bool TryGetStage(int stageId, out RecoveredEventPointRule? rule)
    {
        if (rulesByStageId.TryGetValue(stageId, out rule) ||
            followupRulesByStageId.TryGetValue(stageId, out rule))
        {
            return true;
        }

        rule = null;
        return false;
    }

    private static IReadOnlyDictionary<int, RecoveredEventPointRule> LoadFollowupRules(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        if (root.GetProperty("schema_version").GetString() != "lostflag-followup-stage-rewards/v1")
        {
            throw new InvalidOperationException("The follow-up event-point catalog has an unsupported schema version.");
        }

        var rows = root.GetProperty("stages").EnumerateArray().Select(row => new RecoveredEventPointRule(
            row.GetProperty("event_group_id").GetInt32(),
            row.GetProperty("stage_id").GetInt32(),
            row.GetProperty("base_event_point").GetInt32(),
            row.GetProperty("reward_user_exp").GetInt32(),
            row.GetProperty("first_clear_reward_user_exp").GetInt32(),
            row.GetProperty("reward_unit_exp").GetInt32(),
            row.GetProperty("reward_skill_point").GetInt32()))
            // The recovery artifact also carries the deployed 1–5 slice for
            // comparison. Their authoritative rules remain in the base catalog.
            .Where(row => row.EventGroupId >= 7).ToArray();
        if (rows.Length != 586 ||
            rows.Select(row => row.StageId).Distinct().Count() != rows.Length ||
            rows.Any(row => row.EventGroupId < 7 || (row.StageId == 5093101
                ? row.EventGroupId != 93 || row.BaseEventPoint != 0 || row.RewardUserExperience != 0 ||
                  row.FirstClearRewardUserExperience != 0 || row.RewardUnitExperience != 0 || row.RewardSkillPoint != 0
                : row.BaseEventPoint <= 0 ||
                row.RewardUserExperience <= 0 ||
                row.FirstClearRewardUserExperience != 1000 ||
                row.RewardUnitExperience <= 0 ||
                row.RewardSkillPoint != 10)))
        {
            throw new InvalidOperationException("The follow-up event-point catalog does not cover the approved stage reward scope.");
        }

        return rows.ToDictionary(row => row.StageId);
    }

    private static void ValidateSharedMissionRewards(JsonElement root)
    {
        var missions = root.GetProperty("shared_stage_missions")
            .EnumerateArray()
            .ToDictionary(element => element.GetProperty("id").GetInt32());
        var all = root.GetProperty("all_missions_reward");
        if (missions.Count != 3 ||
            !Matches(missions, 20011, 1002, 0, 20) ||
            !Matches(missions, 20012, 1101, 0, 5000) ||
            !Matches(missions, 20013, 2201, 30000006, 5) ||
            all.GetProperty("reward_type").GetInt32() != 1002 ||
            all.GetProperty("reward_id").GetInt32() != 0 ||
            all.GetProperty("reward_num").GetInt32() != 30)
        {
            throw new InvalidOperationException("The recovered event-stage mission rewards are invalid.");
        }
    }

    private static bool Matches(
        IReadOnlyDictionary<int, JsonElement> missions,
        int missionId,
        int rewardType,
        int rewardId,
        int rewardNum) =>
        missions.TryGetValue(missionId, out var mission) &&
        mission.GetProperty("reward_type").GetInt32() == rewardType &&
        mission.GetProperty("reward_id").GetInt32() == rewardId &&
        mission.GetProperty("reward_num").GetInt32() == rewardNum;

    private static bool HasExactStageMapping(IReadOnlyList<RecoveredEventPointRule> rules)
    {
        var actual = rules
            .Select(rule => (rule.EventGroupId, rule.StageId))
            .ToHashSet();
        var expected = new HashSet<(int EventGroupId, int StageId)>();
        AddRange(expected, 1, 5001101, 5001115);
        AddRange(expected, 2, 5002101, 5002109);
        AddRange(expected, 3, 5003101, 5003115);
        AddRange(expected, 4, 5004101, 5004109);
        AddRange(expected, 5, 5005101, 5005115);
        return actual.SetEquals(expected);
    }

    private static void AddRange(
        ISet<(int EventGroupId, int StageId)> target,
        int eventGroupId,
        int firstStageId,
        int lastStageId)
    {
        for (var stageId = firstStageId; stageId <= lastStageId; stageId++)
        {
            target.Add((eventGroupId, stageId));
        }
    }
}

public sealed record RecoveredEventPointRule(
    int EventGroupId,
    int StageId,
    int BaseEventPoint,
    int RewardUserExperience,
    int FirstClearRewardUserExperience,
    int RewardUnitExperience,
    int RewardSkillPoint);
