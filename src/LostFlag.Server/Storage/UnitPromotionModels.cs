using System.Text.Json.Nodes;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal enum UnitPromotionStatus
{
    Completed,
    Replayed,
    Conflict,
    Unauthorized,
    UnitNotOwned,
    InsufficientMaterials,
    PrerequisiteNotMet,
    PromotionCapReached,
    UnitStateConflict,
    Unsupported
}

internal sealed record UnitPromotionCommand(
    long UserId,
    string AccessToken,
    string SessionId,
    string DeviceUuid,
    int UnitId,
    string OperationId,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    bool IsLegacyOperation,
    int? CatalogMaximumPromotionLevel,
    UnitPromotionRule? Rule);

internal sealed record UnitPromotionResult(
    UnitPromotionStatus Status,
    string? StoredResponseJson,
    PlayerUnitRecord? BeforeUnit,
    PlayerUnitRecord? AfterUnit,
    PlayerAssetBalances? BeforeAssets,
    PlayerAssetBalances? AfterAssets,
    UnitPromotionRule? AppliedRule);

internal sealed record StoredUnitPromotionOperation(
    string RequestFingerprint,
    string ResponseJson,
    bool IsLegacyOperation,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ReplayUntilUtc,
    UnitPromotionRule Rule);

internal interface IUnitPromotionStore
{
    Task<UnitPromotionResult> PromoteAsync(
        UnitPromotionCommand command,
        Func<
            UnitPromotionRule,
            PlayerUnitRecord,
            PlayerUnitRecord,
            PlayerAssetBalances,
            PlayerAssetBalances,
            string> responseFactory,
        CancellationToken cancellationToken);
}

internal static class UnitPromotionProgressionPolicy
{
    public const string Operation = "unit_promotion:v2";
    public const int MaxOperationIdLength = 128;
    public static readonly TimeSpan LegacyReplayWindow = TimeSpan.FromSeconds(15);

    public static void Validate(UnitPromotionCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UserId <= 0 || command.UnitId <= 0 ||
            string.IsNullOrWhiteSpace(command.AccessToken) ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            string.IsNullOrWhiteSpace(command.DeviceUuid) ||
            string.IsNullOrWhiteSpace(command.OperationId) ||
            command.OperationId.Length > MaxOperationIdLength ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestedAtUtc == default ||
            command.CatalogMaximumPromotionLevel is <= 0 ||
            (command.Rule is not null &&
             (command.Rule.UnitId != command.UnitId ||
              command.Rule.BeforePromotionLevel < 0 ||
              command.Rule.AfterPromotionLevel != command.Rule.BeforePromotionLevel + 1 ||
              command.Rule.Materials is not { Count: 3 } ||
              command.Rule.Materials.Any(material =>
                  material.AssortmentType != UnitPromotionCatalog.ItemAssortmentType ||
                  material.ItemId <= 0 || material.Count <= 0))))
        {
            throw new ArgumentException("Invalid unit Promotion command.", nameof(command));
        }
    }

    public static UnitPromotionStatus TryApply(
        UnitPromotionCommand command,
        PlayerUnitRecord unit,
        out PlayerUnitRecord afterUnit)
    {
        Validate(command);
        ArgumentNullException.ThrowIfNull(unit);
        afterUnit = unit;
        if (unit.UnitId != command.UnitId || unit.PromotionLevel < 0)
        {
            return UnitPromotionStatus.UnitStateConflict;
        }

        if (command.CatalogMaximumPromotionLevel is null)
        {
            return UnitPromotionStatus.Unsupported;
        }

        var rule = command.Rule;
        if (rule is null)
        {
            return unit.PromotionLevel >= command.CatalogMaximumPromotionLevel.Value
                ? UnitPromotionStatus.PromotionCapReached
                : UnitPromotionStatus.UnitStateConflict;
        }

        if (rule.UnitId != unit.UnitId ||
            rule.BeforePromotionLevel != unit.PromotionLevel)
        {
            return UnitPromotionStatus.UnitStateConflict;
        }

        if (unit.Level < rule.MinimumUnitLevel || unit.UnitRank < rule.MinimumUnitRank)
        {
            return UnitPromotionStatus.PrerequisiteNotMet;
        }

        afterUnit = unit with
        {
            PromotionLevel = rule.AfterPromotionLevel,
            SkillMaxStep = rule.SkillMaxStep
        };
        return UnitPromotionStatus.Completed;
    }

    public static string BuildRequestFingerprint(int unitId) =>
        JsonSemanticFingerprint.Compute(new JsonObject { ["unit_id"] = unitId });

    public static string BuildLegacyOperationId() =>
        $"legacy-unit-promotion:{Guid.NewGuid():N}";

    public static string BuildMaterialAssetSourceKey(string operationId, int itemId) =>
        $"unit_promotion:v2:{operationId}:material:{itemId}";

    public static string SerializeRuleSnapshot(UnitPromotionRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return BuildRuleNode(rule).ToJsonString();
    }

    public static string BuildRuleFingerprint(UnitPromotionRule rule) =>
        JsonSemanticFingerprint.Compute(BuildRuleNode(rule));

    private static JsonObject BuildRuleNode(UnitPromotionRule rule) =>
        new()
        {
            ["revision"] = UnitPromotionCatalog.RevisionId,
            ["source_id"] = rule.SourceId,
            ["unit_id"] = rule.UnitId,
            ["before_promotion_level"] = rule.BeforePromotionLevel,
            ["after_promotion_level"] = rule.AfterPromotionLevel,
            ["minimum_unit_rank"] = rule.MinimumUnitRank,
            ["minimum_unit_level"] = rule.MinimumUnitLevel,
            ["skill_max_step"] = rule.SkillMaxStep,
            ["additional_max_hp"] = rule.AdditionalMaxHp,
            ["additional_attack"] = rule.AdditionalAttack,
            ["additional_defense"] = rule.AdditionalDefense,
            ["additional_skill_step_max_level"] = rule.AdditionalSkillStepMaxLevel,
            ["additional_skill_passive_max_level"] = rule.AdditionalSkillPassiveMaxLevel,
            ["materials"] = new JsonArray(
                rule.Materials
                    .OrderBy(material => material.ItemId)
                    .Select(
                        material => (JsonNode)new JsonObject
                        {
                            ["assortment_type"] = material.AssortmentType,
                            ["item_id"] = material.ItemId,
                            ["count"] = material.Count
                        })
                    .ToArray())
        };
}

/// <summary>
/// Historical constants retained only for migration and old evidence tests.
/// New transactions use <see cref="UnitPromotionProgressionPolicy"/>.
/// </summary>
internal static class PreviewBoundMinagiPromotionPolicy
{
    public const int UnitId = 201;
    public const int BeforePromotionLevel = 0;
    public const int AfterPromotionLevel = 1;
    public const int MinimumLevel = 1;
    public const int ItemAssortmentType = UnitPromotionCatalog.ItemAssortmentType;
    public const string Rule = "minagi_promotion";
    public const int Version = 1;
    public const string Operation = "unit_promotion:v1";

    public static IReadOnlyList<UnitPromotionMaterial> Materials { get; } =
    [
        new(ItemAssortmentType, 4000201, 1),
        new(ItemAssortmentType, 4000301, 1),
        new(ItemAssortmentType, 4000601, 2)
    ];

    public static string BuildRequestFingerprint(int unitId) =>
        JsonSemanticFingerprint.Compute(
            new JsonObject
            {
                ["rule"] = Rule,
                ["version"] = Version,
                ["unit_id"] = unitId,
                ["before"] = new JsonObject
                {
                    ["promotion_level"] = BeforePromotionLevel,
                    ["minimum_level"] = MinimumLevel
                },
                ["after"] = new JsonObject
                {
                    ["promotion_level"] = AfterPromotionLevel
                },
                ["materials"] = new JsonArray(
                    Materials
                        .OrderBy(material => material.ItemId)
                        .Select(
                            material => (JsonNode)new JsonObject
                            {
                                ["assortment_type"] = material.AssortmentType,
                                ["item_id"] = material.ItemId,
                                ["item_num"] = material.Count
                            })
                        .ToArray())
            });

    public static string BuildMaterialAssetSourceKey(
        string requestFingerprint,
        int itemId) =>
        $"{Operation}:{requestFingerprint}:material:{itemId}";
}
