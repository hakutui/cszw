using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

public sealed record PlayerEquipmentEnhancementMasterItem(
    int EquipmentId,
    int EquipmentType,
    int Rarity,
    int ExpAsMaterial);

public sealed record PlayerEquipmentEnhancementMaterialLine(
    PlayerEquipmentRecord Equipment,
    int MaterialExp);

public sealed record PlayerEquipmentEnhancementGrowthRequest(
    int EquipmentId,
    int Num);

public sealed record PlayerEquipmentEnhancementGrowthMaterialLine(
    int EquipmentId,
    int BeforeNum,
    int ConsumedNum,
    int AfterNum,
    int MaterialExp);

public sealed record PlayerEquipmentEnhancementSettlement(
    Guid EnhancementId,
    long UserId,
    PlayerEquipmentRecord BeforeTarget,
    PlayerEquipmentRecord AfterTarget,
    IReadOnlyList<PlayerEquipmentEnhancementMaterialLine> Materials,
    IReadOnlyList<PlayerEquipmentRecord> RemainingEquipments,
    EquipmentEnhancementRule Rule,
    DateTimeOffset CompletedAtUtc)
{
    public string? GrowthAssetOperationKey { get; init; }

    public IReadOnlyList<PlayerEquipmentEnhancementGrowthMaterialLine> GrowthMaterials
        { get; init; } = [];

    public IReadOnlyList<PlayerGrowthEquipmentRecord> RemainingGrowthEquipments
        { get; init; } = [];
}

public sealed record PlayerEquipmentEnhancementCommand(
    long UserId,
    string AccessToken,
    string SessionId,
    string DeviceUuid,
    int BaseAuthId,
    IReadOnlyList<int> MaterialAuthIds,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    Func<int, PlayerEquipmentEnhancementMasterItem?> MasterResolver,
    Func<PlayerEquipmentRecord, PlayerEquipmentEnhancementMasterItem, long,
        EquipmentEnhancementRuleResolution> RuleResolver,
    Func<PlayerEquipmentEnhancementSettlement, string> ResponseFactory,
    string? OperationId)
{
    public IReadOnlyList<PlayerEquipmentEnhancementGrowthRequest> GrowthMaterials
        { get; init; } = [];
}

public enum PlayerEquipmentEnhancementStatus
{
    Completed,
    Replayed,
    StoredFailure,
    Unauthorized,
    NotOwned,
    InWarehouse,
    MaterialLocked,
    MaterialEquipped,
    UnsupportedTargetState,
    TargetAtLevelCap,
    UnsupportedMaterialState,
    UnsupportedEquipment,
    UnsupportedGrowthEquipment,
    InsufficientGrowthEquipment,
    Conflict,
    OperationInProgress
}

public sealed record PlayerEquipmentEnhancementResult(
    PlayerEquipmentEnhancementStatus Status,
    PlayerEquipmentEnhancementSettlement? Settlement,
    string? ResponseJson,
    string? ErrorCode = null);

public interface IPlayerEquipmentEnhancementStore
{
    Task<PlayerEquipmentEnhancementResult> EnhanceAsync(
        PlayerEquipmentEnhancementCommand command,
        CancellationToken cancellationToken);
}

internal sealed record PlayerEquipmentEnhancementFailure(
    string Code,
    string Message);

internal static class PlayerEquipmentEnhancementPolicy
{
    public const string LegacyRuleRevision =
        "lostflag-equipment-enhance-master-57701-levels/v1";
    public const string LocalRuleRevision =
        "lostflag-equipment-enhance-master-57701-levels/v2";
    public const int OrdinaryEquipmentType = 1;
    public const int GrowthEnhancementEquipmentType = 2;
    public const int MinimumMaterialCount = 1;
    // Instance deltas are bounded by the stored response size; stacked growth
    // quantities are native Int32 values and do not add response entries.
    public const int MaximumMaterialCount = PlayerEquipmentBatchLimits.MaximumInstances;
    public const int MaximumGrowthMaterialKinds = 3;
    public static readonly TimeSpan TransportReplayWindow = TimeSpan.FromSeconds(15);

    public static void Validate(PlayerEquipmentEnhancementCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UserId <= 0 ||
            string.IsNullOrWhiteSpace(command.AccessToken) ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            string.IsNullOrWhiteSpace(command.DeviceUuid) ||
            command.BaseAuthId <= 0 ||
            command.MaterialAuthIds is not { Count: <= MaximumMaterialCount } ||
            command.MaterialAuthIds.Any(authId => authId <= 0) ||
            command.MaterialAuthIds.Contains(command.BaseAuthId) ||
            command.MaterialAuthIds.Distinct().Count() != command.MaterialAuthIds.Count ||
            !command.MaterialAuthIds.SequenceEqual(command.MaterialAuthIds.Order()) ||
            command.GrowthMaterials is not { Count: <= MaximumGrowthMaterialKinds } ||
            command.GrowthMaterials.Any(item =>
                item.EquipmentId <= 0 || item.Num <= 0) ||
            command.GrowthMaterials.Select(item => item.EquipmentId).Distinct().Count() !=
                command.GrowthMaterials.Count ||
            !command.GrowthMaterials.SequenceEqual(
                command.GrowthMaterials.OrderBy(item => item.EquipmentId)) ||
            command.MaterialAuthIds.Count +
                command.GrowthMaterials.Sum(item => (long)item.Num) is
                    < MinimumMaterialCount ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128 ||
            command.RequestedAtUtc == default ||
            command.MasterResolver is null ||
            command.RuleResolver is null ||
            command.ResponseFactory is null ||
            command.OperationId is not null &&
            !PlayerOperationIdPolicy.IsValid(command.OperationId))
        {
            throw new ArgumentException(
                "Invalid equipment enhancement command.",
                nameof(command));
        }
    }

    public static bool IsInitialTarget(PlayerEquipmentRecord equipment) =>
        equipment.Level >= 1 && equipment.Exp >= 0 && equipment.ExtendedCount >= 0;

    public static bool IsSupportedMaterialState(PlayerEquipmentRecord equipment) =>
        equipment.Level >= 1 &&
        equipment.Exp >= 0 &&
        equipment.ExtendedCount >= 0;

    public static bool IsSupportedTarget(PlayerEquipmentEnhancementMasterItem item) =>
        item.EquipmentId > 0 && item.EquipmentType == OrdinaryEquipmentType &&
        item.Rarity is >= 1 and <= 3;

    public static bool IsSupportedMaterial(PlayerEquipmentEnhancementMasterItem item) =>
        IsSupportedTarget(item) && item.ExpAsMaterial > 0;

    public static bool IsSupportedGrowthMaterial(
        PlayerEquipmentEnhancementMasterItem item) =>
        item.EquipmentId > 0 &&
        item.EquipmentType == GrowthEnhancementEquipmentType &&
        item.Rarity is >= 1 and <= 3 &&
        item.ExpAsMaterial > 0 &&
        PlayerAssetPolicy.IsSupported(
            PlayerAssetPolicy.GrowthEquipmentAssortmentType,
            item.EquipmentId);

    public static string BuildRequestFingerprint(
        int baseAuthId,
        IReadOnlyList<int> materialAuthIds,
        IReadOnlyList<PlayerEquipmentEnhancementGrowthRequest>? growthMaterials = null)
    {
        ArgumentNullException.ThrowIfNull(materialAuthIds);
        var canonical = $"{baseAuthId}:{string.Join(',', materialAuthIds.Order())}";
        if (growthMaterials is { Count: > 0 })
        {
            canonical += "|" + string.Join(
                ',',
                growthMaterials
                    .OrderBy(item => item.EquipmentId)
                    .Select(item => $"{item.EquipmentId}x{item.Num}"));
        }

        var digest = Convert.ToHexString(
            SHA256.HashData(Encoding.ASCII.GetBytes(canonical))).ToLowerInvariant();
        var fingerprintRevision = growthMaterials is not { Count: > 0 } &&
                                  materialAuthIds.Count == 1
            ? LegacyRuleRevision
            : LocalRuleRevision;
        return $"{fingerprintRevision}:auth:{digest}";
    }

    public static string BuildAssetOperationKey(Guid enhancementId) =>
        $"equipment_enhance:{enhancementId:N}";

    public static PlayerEquipmentEnhancementFailure GetFailure(
        PlayerEquipmentEnhancementStatus status) =>
        status switch
        {
            PlayerEquipmentEnhancementStatus.NotOwned => new(
                "equipment_enhance_not_owned",
                "未找到目标装备或素材，可能已被处理或不属于当前账号。"),
            PlayerEquipmentEnhancementStatus.InWarehouse => new(
                "equipment_enhance_in_warehouse",
                "仓库中的装备不能用于强化，请先取出。"),
            PlayerEquipmentEnhancementStatus.MaterialLocked => new(
                "equipment_enhance_material_locked",
                "已锁定的装备不能作为强化素材，请先解除锁定。"),
            PlayerEquipmentEnhancementStatus.MaterialEquipped => new(
                "equipment_enhance_material_equipped",
                "编队或支援中正在使用的装备不能作为强化素材，请先卸下。"),
            PlayerEquipmentEnhancementStatus.UnsupportedTargetState => new(
                "equipment_enhance_target_state_unsupported",
                "目标装备的等级、经验或突破状态与强化规则不一致。"),
            PlayerEquipmentEnhancementStatus.TargetAtLevelCap => new(
                "equipment_enhance_target_at_cap",
                "目标装备已达到当前突破阶段的等级上限。"),
            PlayerEquipmentEnhancementStatus.UnsupportedMaterialState => new(
                "equipment_enhance_material_state_unsupported",
                "装备状态不合法，不能作为强化素材。"),
            PlayerEquipmentEnhancementStatus.UnsupportedEquipment => new(
                "equipment_enhance_master_unsupported",
                "该装备组合缺少可核验的强化规则，暂时不能强化。"),
            PlayerEquipmentEnhancementStatus.UnsupportedGrowthEquipment => new(
                "equipment_enhance_growth_unsupported",
                "写镜不能用于强化，请选择研镜。"),
            PlayerEquipmentEnhancementStatus.InsufficientGrowthEquipment => new(
                "equipment_enhance_growth_insufficient",
                "研镜数量不足，请调整强化素材数量。"),
            PlayerEquipmentEnhancementStatus.Conflict => new(
                "equipment_enhance_request_conflict",
                "装备强化请求与已保存的操作不一致。"),
            PlayerEquipmentEnhancementStatus.OperationInProgress => new(
                "equipment_enhance_operation_in_progress",
                "装备强化请求正在处理中，请稍后重试。"),
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        };

    public static bool TryGetFailureStatus(
        string? code,
        out PlayerEquipmentEnhancementStatus status)
    {
        foreach (var candidate in new[]
                 {
                     PlayerEquipmentEnhancementStatus.NotOwned,
                     PlayerEquipmentEnhancementStatus.InWarehouse,
                     PlayerEquipmentEnhancementStatus.MaterialLocked,
                     PlayerEquipmentEnhancementStatus.MaterialEquipped,
                     PlayerEquipmentEnhancementStatus.UnsupportedTargetState,
                     PlayerEquipmentEnhancementStatus.TargetAtLevelCap,
                     PlayerEquipmentEnhancementStatus.UnsupportedMaterialState,
                     PlayerEquipmentEnhancementStatus.UnsupportedEquipment,
                     PlayerEquipmentEnhancementStatus.UnsupportedGrowthEquipment,
                     PlayerEquipmentEnhancementStatus.InsufficientGrowthEquipment
                 })
        {
            if (string.Equals(GetFailure(candidate).Code, code, StringComparison.Ordinal))
            {
                status = candidate;
                return true;
            }
        }

        status = default;
        return false;
    }

    public static string BuildFailureResponse(PlayerEquipmentEnhancementStatus status)
    {
        var failure = GetFailure(status);
        return new JsonObject
        {
            ["code"] = failure.Code,
            ["mes"] = failure.Message
        }.ToJsonString();
    }
}
