using System.Text.Json.Nodes;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

public sealed record PlayerUnitSkillRecord(
    int UnitId,
    int LearningType,
    int SkillSlot,
    int SkillId,
    int SkillLevel);

public interface IPlayerUnitSkillReader
{
    Task<IReadOnlyList<PlayerUnitSkillRecord>> GetUnitSkillsAsync(
        long userId,
        CancellationToken cancellationToken);
}

internal enum UnitSkillLevelUpStatus
{
    Completed,
    Replayed,
    Conflict,
    Unauthorized,
    UnitNotOwned,
    InsufficientSkillPoints,
    SkillCapReached,
    SkillLocked,
    UnitStateConflict,
    SkillStateConflict,
    Unsupported
}

internal sealed record UnitSkillLevelUpCommand(
    long UserId,
    string AccessToken,
    string SessionId,
    string DeviceUuid,
    int UnitId,
    int LearningType,
    int SkillSlot,
    int SkillId,
    int BeforeLevel,
    int AfterLevel,
    int UseSkillPoints,
    string OperationId,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    bool IsLegacyOperation,
    UnitSkillLevelUpRule Rule);

internal sealed record UnitSkillLevelUpEntry(
    int LearningType,
    int SkillSlot,
    int SkillId,
    int BeforeLevel,
    int AfterLevel,
    int UseSkillPoints,
    UnitSkillLevelUpRule Rule);

internal sealed record UnitSkillLevelUpBatchCommand(
    long UserId,
    string AccessToken,
    string SessionId,
    string DeviceUuid,
    int UnitId,
    IReadOnlyList<UnitSkillLevelUpEntry> Entries,
    string OperationId,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    bool IsLegacyOperation)
{
    public int TotalSkillPoints => Entries.Aggregate(
        0, (total, entry) => checked(total + entry.UseSkillPoints));

    public int AssetSourceId => Entries.Count == 1 ? Entries[0].SkillId : UnitId;

    public UnitSkillLevelUpCommand ToSingle(UnitSkillLevelUpEntry entry) => new(
        UserId, AccessToken, SessionId, DeviceUuid, UnitId,
        entry.LearningType, entry.SkillSlot, entry.SkillId,
        entry.BeforeLevel, entry.AfterLevel, entry.UseSkillPoints,
        OperationId, RequestFingerprint, RequestedAtUtc, IsLegacyOperation, entry.Rule);

    public static UnitSkillLevelUpBatchCommand FromSingle(UnitSkillLevelUpCommand command) => new(
        command.UserId, command.AccessToken, command.SessionId, command.DeviceUuid, command.UnitId,
        [new(command.LearningType, command.SkillSlot, command.SkillId,
            command.BeforeLevel, command.AfterLevel, command.UseSkillPoints, command.Rule)],
        command.OperationId, command.RequestFingerprint, command.RequestedAtUtc, command.IsLegacyOperation);
}

internal sealed record UnitSkillLevelUpResult(
    UnitSkillLevelUpStatus Status,
    string? StoredResponseJson,
    PlayerAssetBalances? AfterAssets,
    IReadOnlyList<PlayerUnitSkillRecord>? Skills);

internal sealed record StoredUnitSkillLevelUpOperation(
    string RequestFingerprint,
    string ResponseJson,
    bool IsLegacyOperation,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ReplayUntilUtc,
    string RuleSnapshotJson);

internal interface IUnitSkillLevelUpStore : IPlayerUnitSkillReader
{
    Task<UnitSkillLevelUpResult> LevelUpAsync(
        UnitSkillLevelUpCommand command,
        Func<PlayerAssetBalances, IReadOnlyList<PlayerUnitSkillRecord>, string> responseFactory,
        CancellationToken cancellationToken);

    Task<UnitSkillLevelUpResult> LevelUpBatchAsync(
        UnitSkillLevelUpBatchCommand command,
        Func<PlayerAssetBalances, IReadOnlyList<PlayerUnitSkillRecord>, string> responseFactory,
        CancellationToken cancellationToken);
}

internal static class UnitSkillLevelUpBatchPolicy
{
    public static void Validate(
        UnitSkillLevelUpBatchCommand command,
        UnitSkillLevelUpCatalog? skillCatalog = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Entries is null || command.Entries.Count is < 1 or > 3 ||
            command.Entries.Any(entry => entry is null || entry.Rule is null))
        {
            throw new ArgumentException("A skill batch requires one to three published skill entries.", nameof(command));
        }

        var slots = new HashSet<(int LearningType, int Slot)>();
        var skillIds = new HashSet<int>();
        var firstRule = command.Entries[0].Rule;
        foreach (var entry in command.Entries)
        {
            if (!slots.Add((entry.LearningType, entry.SkillSlot)) || !skillIds.Add(entry.SkillId) ||
                entry.Rule.UnitRank != firstRule.UnitRank ||
                entry.Rule.PromotionLevel != firstRule.PromotionLevel)
            {
                throw new ArgumentException("Skill batches require distinct skills and one frozen unit state.", nameof(command));
            }
            UnitSkillLevelUpProgressionPolicy.Validate(command.ToSingle(entry), skillCatalog);
        }

        try
        {
            _ = command.TotalSkillPoints;
        }
        catch (OverflowException exception)
        {
            throw new ArgumentException("The total skill point cost is too large.", nameof(command), exception);
        }
    }

    public static string BuildRequestFingerprint(
        int unitId,
        IReadOnlyList<UnitSkillLevelUpEntry> entries)
    {
        var skills = new JsonArray();
        foreach (var entry in entries)
        {
            skills.Add(new JsonObject
            {
                ["learning_type"] = entry.LearningType,
                ["skill_slot"] = entry.SkillSlot,
                ["use_skill_pt"] = entry.UseSkillPoints,
                ["before_level"] = entry.BeforeLevel,
                ["after_level"] = entry.AfterLevel
            });
        }

        return JsonSemanticFingerprint.Compute(new JsonObject
        {
            ["unit_id"] = unitId,
            ["unit_skills"] = skills
        });
    }

    public static string SerializeRuleSnapshot(UnitSkillLevelUpBatchCommand command) =>
        command.Entries.Count == 1
            ? UnitSkillLevelUpProgressionPolicy.SerializeRuleSnapshot(command.Entries[0].Rule)
            : BuildBatchRuleNode(command).ToJsonString();

    public static string BuildRuleFingerprint(UnitSkillLevelUpBatchCommand command) =>
        command.Entries.Count == 1
            ? UnitSkillLevelUpProgressionPolicy.BuildRuleFingerprint(command.Entries[0].Rule)
            : JsonSemanticFingerprint.Compute(BuildBatchRuleNode(command));

    private static JsonObject BuildBatchRuleNode(UnitSkillLevelUpBatchCommand command)
    {
        var skills = new JsonArray();
        foreach (var entry in command.Entries)
        {
            skills.Add(JsonNode.Parse(UnitSkillLevelUpProgressionPolicy.SerializeRuleSnapshot(entry.Rule)));
        }

        return new JsonObject
        {
            ["revision"] = UnitSkillLevelUpCatalog.RevisionId,
            ["unit_id"] = command.UnitId,
            ["skill_point_cost"] = command.TotalSkillPoints,
            ["skills"] = skills
        };
    }
}

internal static class UnitSkillLevelUpProgressionPolicy
{
    public const string Operation = "unit_skill_level_up";
    public const int SkillPointAssortmentType =
        FirstNormalStageSettlementPolicy.SkillPointAssortmentType;
    public const int MaxOperationIdLength = 128;
    public static readonly TimeSpan LegacyReplayWindow = TimeSpan.FromSeconds(15);

    public static void Validate(
        UnitSkillLevelUpCommand command,
        UnitSkillLevelUpCatalog? skillCatalog = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        var rule = command.Rule;
        if (command.UserId <= 0 || command.UnitId <= 0 || command.LearningType < 0 ||
            command.SkillSlot <= 0 || command.SkillId <= 0 || command.BeforeLevel < 1 ||
            command.AfterLevel <= command.BeforeLevel || command.UseSkillPoints <= 0 ||
            string.IsNullOrWhiteSpace(command.AccessToken) ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            string.IsNullOrWhiteSpace(command.DeviceUuid) ||
            string.IsNullOrWhiteSpace(command.OperationId) ||
            command.OperationId.Length > MaxOperationIdLength ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestedAtUtc == default ||
            rule.UnitId != command.UnitId ||
            rule.LearningType != command.LearningType ||
            rule.SkillSlot != command.SkillSlot ||
            rule.SkillId != command.SkillId ||
            rule.BeforeLevel != command.BeforeLevel ||
            rule.AfterLevel != command.AfterLevel ||
            rule.SkillPointCost != command.UseSkillPoints ||
            rule.UnitRank is < 1 or > 5 || rule.PromotionLevel is < 0 or > 15 ||
            rule.MaximumLevel is < 2 or > 15 || rule.AfterLevel > rule.MaximumLevel ||
            rule.SourceId <= 0 ||
            rule.Role is not (
                UnitSkillRole.Active or UnitSkillRole.BasePassive or UnitSkillRole.RankPassive))
        {
            throw new ArgumentException("Invalid unit skill level-up command.", nameof(command));
        }

        if (rule.Role == UnitSkillRole.RankPassive &&
            (rule.UnitRank < UnitSkillLevelUpCatalog.RankPassiveUnlockRank ||
             rule.LearningType != UnitSkillLevelUpCatalog.LearningType ||
             rule.SkillSlot != UnitSkillLevelUpCatalog.RankPassiveSlot ||
             !rule.RequiresExistingSkill ||
             !(skillCatalog ?? UnitSkillLevelUpCatalog.EmbeddedDefault).TryResolve(
                 command.UnitId,
                 command.LearningType,
                 command.SkillSlot,
                 command.BeforeLevel,
                 command.AfterLevel,
                 rule.UnitRank,
                 rule.PromotionLevel,
                 out var resolvedRule) ||
             resolvedRule is null ||
             resolvedRule != rule))
        {
            throw new ArgumentException("Invalid Rank passive unit skill level-up command.", nameof(command));
        }
    }

    public static UnitSkillLevelUpStatus TryApply(
        UnitSkillLevelUpCommand command,
        PlayerUnitRecord unit,
        PlayerUnitSkillRecord? currentSkill,
        out PlayerUnitSkillRecord afterSkill,
        UnitSkillLevelUpCatalog? skillCatalog = null)
    {
        Validate(command, skillCatalog);
        ArgumentNullException.ThrowIfNull(unit);
        var rule = command.Rule;
        afterSkill = currentSkill ?? new PlayerUnitSkillRecord(
            command.UnitId,
            command.LearningType,
            command.SkillSlot,
            command.SkillId,
            command.BeforeLevel);

        if (unit.UnitId != command.UnitId || unit.UnitRank != rule.UnitRank ||
            unit.PromotionLevel != rule.PromotionLevel)
        {
            return UnitSkillLevelUpStatus.UnitStateConflict;
        }

        if (rule.Role == UnitSkillRole.RankPassive &&
            unit.UnitRank < UnitSkillLevelUpCatalog.RankPassiveUnlockRank)
        {
            return UnitSkillLevelUpStatus.SkillLocked;
        }

        if (command.BeforeLevel >= rule.MaximumLevel || command.AfterLevel > rule.MaximumLevel)
        {
            return UnitSkillLevelUpStatus.SkillCapReached;
        }

        if (currentSkill is null && rule.RequiresExistingSkill)
        {
            return UnitSkillLevelUpStatus.SkillLocked;
        }

        if (currentSkill is null && command.BeforeLevel != 1)
        {
            return UnitSkillLevelUpStatus.SkillStateConflict;
        }

        if (currentSkill is not null &&
            (currentSkill.UnitId != command.UnitId ||
             currentSkill.LearningType != command.LearningType ||
             currentSkill.SkillSlot != command.SkillSlot ||
             currentSkill.SkillId != command.SkillId ||
             currentSkill.SkillLevel != command.BeforeLevel))
        {
            return UnitSkillLevelUpStatus.SkillStateConflict;
        }

        afterSkill = afterSkill with { SkillLevel = command.AfterLevel };
        return UnitSkillLevelUpStatus.Completed;
    }

    public static string BuildRequestFingerprint(
        int unitId,
        int learningType,
        int skillSlot,
        int beforeLevel,
        int afterLevel,
        int useSkillPoints) =>
        JsonSemanticFingerprint.Compute(
            new JsonObject
            {
                ["unit_id"] = unitId,
                ["unit_skills"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["learning_type"] = learningType,
                        ["skill_slot"] = skillSlot,
                        ["use_skill_pt"] = useSkillPoints,
                        ["before_level"] = beforeLevel,
                        ["after_level"] = afterLevel
                    }
                }
            });

    public static string BuildLegacyOperationId() =>
        $"legacy-unit-skill-level-up:{Guid.NewGuid():N}";

    public static string BuildAssetSourceKey(string operationId) =>
        $"unit_skill_level_up:v2:{operationId}:skill_points";

    public static string SerializeRuleSnapshot(UnitSkillLevelUpRule rule) =>
        BuildRuleNode(rule).ToJsonString();

    public static string BuildRuleFingerprint(UnitSkillLevelUpRule rule) =>
        JsonSemanticFingerprint.Compute(BuildRuleNode(rule));

    private static JsonObject BuildRuleNode(UnitSkillLevelUpRule rule) =>
        new()
        {
            ["revision"] = UnitSkillLevelUpCatalog.RevisionId,
            ["source_id"] = rule.SourceId,
            ["unit_id"] = rule.UnitId,
            ["learning_type"] = rule.LearningType,
            ["skill_slot"] = rule.SkillSlot,
            ["skill_id"] = rule.SkillId,
            ["role"] = rule.Role,
            ["before_level"] = rule.BeforeLevel,
            ["after_level"] = rule.AfterLevel,
            ["skill_point_cost"] = rule.SkillPointCost,
            ["unit_rank"] = rule.UnitRank,
            ["promotion_level"] = rule.PromotionLevel,
            ["maximum_level"] = rule.MaximumLevel,
            ["requires_existing_skill"] = rule.RequiresExistingSkill
        };
}

// Historical exact captures are retained for old database rows and protocol fixtures.
internal static class FirstUnitSkillLevelUpPolicy
{
    public const int UnitId = 201;
    public const int LearningType = 0;
    public const int SkillSlot = 1;
    public const int SkillId = 400020101;
    public const int BeforeLevel = 1;
    public const int AfterLevel = 2;
    public const int SkillPointCost = 240;
    public const int SkillPointAssortmentType =
        UnitSkillLevelUpProgressionPolicy.SkillPointAssortmentType;

    public static bool IsExact(UnitSkillLevelUpCommand command) =>
        command.UnitId == UnitId && command.LearningType == LearningType &&
        command.SkillSlot == SkillSlot && command.SkillId == SkillId &&
        command.BeforeLevel == BeforeLevel && command.AfterLevel == AfterLevel &&
        command.UseSkillPoints == SkillPointCost;
}

internal static class SecondUnitSkillLevelUpPolicy
{
    public const int UnitId = 201;
    public const int LearningType = 0;
    public const int SkillSlot = 2;
    public const int SkillId = 100020101;
    public const int BeforeLevel = 1;
    public const int AfterLevel = 2;
    public const int SkillPointCost = 240;

    public static bool IsExact(UnitSkillLevelUpCommand command) =>
        command.UnitId == UnitId && command.LearningType == LearningType &&
        command.SkillSlot == SkillSlot && command.SkillId == SkillId &&
        command.BeforeLevel == BeforeLevel && command.AfterLevel == AfterLevel &&
        command.UseSkillPoints == SkillPointCost;
}

internal static class CapturedUnitSkillLevelUpPolicies
{
    public static bool IsExact(UnitSkillLevelUpCommand command) =>
        FirstUnitSkillLevelUpPolicy.IsExact(command) ||
        SecondUnitSkillLevelUpPolicy.IsExact(command);

    public static int ResolveSkillId(
        int unitId,
        int learningType,
        int skillSlot,
        int beforeLevel,
        int afterLevel,
        int useSkillPoints) =>
        (unitId, learningType, skillSlot, beforeLevel, afterLevel, useSkillPoints) switch
        {
            (FirstUnitSkillLevelUpPolicy.UnitId,
                FirstUnitSkillLevelUpPolicy.LearningType,
                FirstUnitSkillLevelUpPolicy.SkillSlot,
                FirstUnitSkillLevelUpPolicy.BeforeLevel,
                FirstUnitSkillLevelUpPolicy.AfterLevel,
                FirstUnitSkillLevelUpPolicy.SkillPointCost) => FirstUnitSkillLevelUpPolicy.SkillId,
            (SecondUnitSkillLevelUpPolicy.UnitId,
                SecondUnitSkillLevelUpPolicy.LearningType,
                SecondUnitSkillLevelUpPolicy.SkillSlot,
                SecondUnitSkillLevelUpPolicy.BeforeLevel,
                SecondUnitSkillLevelUpPolicy.AfterLevel,
                SecondUnitSkillLevelUpPolicy.SkillPointCost) => SecondUnitSkillLevelUpPolicy.SkillId,
            _ => 0
        };

    public static string BuildAssetSourceKey(string requestFingerprint) =>
        $"unit_skill:v1:{requestFingerprint}";
}
