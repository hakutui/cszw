using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

public sealed record PresentboxItem(
    int SlotId,
    long UserId,
    string DeliveryKey,
    string SourceKind,
    long SourceId,
    int AssortmentType,
    long AssetId,
    long Amount,
    string Message,
    DateTimeOffset PostedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? ReceivedAtUtc,
    string? LossReason = null);

public sealed record PresentboxPage(
    IReadOnlyList<PresentboxItem> Items,
    int TotalCount);

public sealed record PresentboxDeliveryCommand(
    long UserId,
    string DeliveryKey,
    string SourceKind,
    long SourceId,
    int AssortmentType,
    long AssetId,
    long Amount,
    string Message,
    DateTimeOffset PostedAtUtc,
    DateTimeOffset? ExpiresAtUtc,
    Guid? SourceActorId,
    string? AuditAction = null,
    string? AuditRequestId = null,
    string? AuditReason = null);

public enum PresentboxDeliveryStatus
{
    Created,
    Replayed,
    Conflict
}

public sealed record PresentboxDeliveryResult(
    PresentboxDeliveryStatus Status,
    PresentboxItem? Item);

public sealed record PresentboxBatchAuditCommand(
    Guid? ActorId,
    string Action,
    string ObjectType,
    string ObjectId,
    string? RequestId,
    string? Reason,
    string? BeforeSummary,
    string? AfterSummary,
    DateTimeOffset CreatedAtUtc);

public sealed record PresentboxReceiveCommand(
    long UserId,
    IReadOnlyList<int> SlotIds,
    DateTimeOffset PostedTimeLatestUtc,
    DateTimeOffset RequestedAtUtc,
    string OperationId,
    string RequestFingerprint)
{
    internal Func<IReadOnlyList<ExpeditionRequestState>, JsonArray>? ExpeditionResponseFactory { get; init; }
}

public enum PresentboxReceiveStatus
{
    Completed,
    Replayed,
    Conflict,
    OperationInProgress
}

public sealed record PresentboxReceiveResult(
    PresentboxReceiveStatus Status,
    string? ResponseJson)
{
    public int PendingCount { get; init; }
    public IReadOnlyList<int> UnreadLossNoticeIds { get; init; } = [];
}

public interface IPresentboxStore
{
    string ProviderName { get; }
    Task<int> CountPendingAsync(long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken);
    // Startup needs drawing overflow and expiry side effects, without a list snapshot or item page.
    Task<int> RefreshAndCountPendingAsync(long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken);
    Task<IReadOnlyList<int>> ListUnreadLossNoticeIdsAsync(long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken);
    Task<IReadOnlyList<PresentboxLossNotice>> ListLossNoticesAsync(long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken);
    Task MarkLossNoticeReadAsync(long userId, int noticeId, DateTimeOffset version, DateTimeOffset nowUtc, CancellationToken cancellationToken);
    Task ExpireAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken);

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<PresentboxPage> ListAsync(
        long userId,
        int offset,
        bool ascending,
        string snapshotId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<PresentboxItem>> ListHolidayLettersAsync(
        long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken);

    Task<PresentboxDeliveryResult> DeliverAsync(
        PresentboxDeliveryCommand command,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<PresentboxItem>> DeliverBatchAsync(
        IReadOnlyList<PresentboxDeliveryCommand> commands,
        PresentboxBatchAuditCommand? audit,
        CancellationToken cancellationToken);

    Task<PresentboxReceiveResult> ReceiveAsync(
        PresentboxReceiveCommand command,
        CancellationToken cancellationToken);
}

internal static class PresentboxPolicy
{
    // Approved login and promotional rewards are ordinary mirrors, although native
    // assortment 2501 is also used by the growth-mirror asset ledger.
    public static bool IsOrdinaryEquipment(int assortmentType, long assetId) =>
        assortmentType == 2501 && assetId is 31383 or 31384 or 31026 or 21009 or 31027;

    public static bool IsSupportedReward(int assortmentType, long assetId) =>
        PlayerAssetPolicy.IsSupported(assortmentType, assetId) ||
        IsOrdinaryEquipment(assortmentType, assetId) ||
        PresentboxUnitRewardPolicy.IsUnit(assortmentType, assetId);

    public const int Capacity = 9_999;
    public const int PageSize = 100;
    public const int MaxReceiveSlots = 100;
    public const string ReceiveOperationRoute = "presentbox/receive";
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(7);
    public static readonly TimeSpan ListSnapshotLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan JapanOffset = TimeSpan.FromHours(9);

    public static PresentboxDeliveryCommand NormalizeDelivery(
        PresentboxDeliveryCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var normalized = command with
        {
            DeliveryKey = command.DeliveryKey?.Trim().ToLowerInvariant() ?? string.Empty,
            SourceKind = command.SourceKind?.Trim().ToLowerInvariant() ?? string.Empty,
            Message = command.Message?.Trim() ?? string.Empty,
            PostedAtUtc = TruncateToProtocolSecond(command.PostedAtUtc),
            ExpiresAtUtc = command.ExpiresAtUtc is null
                ? null
                : TruncateToProtocolSecond(command.ExpiresAtUtc.Value),
            AuditAction = string.IsNullOrWhiteSpace(command.AuditAction)
                ? null
                : command.AuditAction.Trim(),
            AuditRequestId = string.IsNullOrWhiteSpace(command.AuditRequestId)
                ? null
                : command.AuditRequestId.Trim(),
            AuditReason = string.IsNullOrWhiteSpace(command.AuditReason)
                ? null
                : command.AuditReason.Trim()
        };
        var expiresAt = ResolveExpiresAt(normalized);
        if (normalized.SourceKind == PostgresEquipmentPresentbox.SourceKind ||
            normalized.SourceKind == PostgresExpeditionPresentbox.SourceKind ||
            normalized.UserId <= 0 ||
            normalized.DeliveryKey.Length is < 1 or > 160 ||
            normalized.SourceKind.Length is < 1 or > 64 ||
            normalized.Message.Length is < 1 or > 500 ||
            normalized.Amount <= 0 ||
            normalized.AssortmentType == PresentboxUnitRewardPolicy.AssortmentType && normalized.Amount != 1 ||
            !IsSupportedReward(normalized.AssortmentType, normalized.AssetId) ||
            normalized.AuditAction is { Length: < 1 or > 160 } ||
            normalized.AuditRequestId is { Length: > 200 } ||
            normalized.AuditReason is { Length: > 500 } ||
            normalized.AuditAction is not null && string.IsNullOrWhiteSpace(normalized.AuditReason) ||
            expiresAt <= normalized.PostedAtUtc ||
            expiresAt - normalized.PostedAtUtc > TimeSpan.FromDays(366))
        {
            throw new ArgumentException("Invalid present-box delivery.", nameof(command));
        }

        return normalized;
    }

    public static DateTimeOffset ResolveExpiresAt(PresentboxDeliveryCommand command) =>
        (command.ExpiresAtUtc is { } expiry && expiry < command.PostedAtUtc + DefaultLifetime
            ? expiry : command.PostedAtUtc + DefaultLifetime).ToUniversalTime();

    public static PresentboxBatchAuditCommand NormalizeBatchAudit(
        PresentboxBatchAuditCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var normalized = command with
        {
            Action = command.Action?.Trim() ?? string.Empty,
            ObjectType = command.ObjectType?.Trim() ?? string.Empty,
            ObjectId = command.ObjectId?.Trim() ?? string.Empty,
            RequestId = string.IsNullOrWhiteSpace(command.RequestId)
                ? null
                : command.RequestId.Trim(),
            Reason = string.IsNullOrWhiteSpace(command.Reason)
                ? null
                : command.Reason.Trim(),
            BeforeSummary = string.IsNullOrWhiteSpace(command.BeforeSummary)
                ? null
                : command.BeforeSummary.Trim(),
            AfterSummary = string.IsNullOrWhiteSpace(command.AfterSummary)
                ? null
                : command.AfterSummary.Trim(),
            CreatedAtUtc = command.CreatedAtUtc.ToUniversalTime()
        };
        if (normalized.Action.Length is < 1 or > 160 ||
            normalized.ObjectType.Length is < 1 or > 120 ||
            normalized.ObjectId.Length is < 1 or > 200 ||
            normalized.RequestId is { Length: > 200 } ||
            normalized.Reason is { Length: > 500 } ||
            normalized.BeforeSummary is { Length: > 2000 } ||
            normalized.AfterSummary is { Length: > 2000 } ||
            normalized.CreatedAtUtc == default)
        {
            throw new ArgumentException("Invalid present-box batch audit.", nameof(command));
        }

        return normalized;
    }

    public static string DeliveryFingerprint(PresentboxDeliveryCommand command)
    {
        var normalized = NormalizeDelivery(command);
        // Keep the historical identity token: changing retention must not make
        // an already-issued default-lifetime reward conflict when replayed.
        var expiryIdentity = normalized.ExpiresAtUtc is null
            ? "default-30-days"
            : normalized.ExpiresAtUtc.Value.ToString("O", CultureInfo.InvariantCulture);
        var identity = string.Join(
            "\n",
            normalized.UserId.ToString(CultureInfo.InvariantCulture),
            normalized.DeliveryKey,
            normalized.SourceKind,
            normalized.SourceId.ToString(CultureInfo.InvariantCulture),
            normalized.AssortmentType.ToString(CultureInfo.InvariantCulture),
            normalized.AssetId.ToString(CultureInfo.InvariantCulture),
            normalized.Amount.ToString(CultureInfo.InvariantCulture),
            normalized.Message,
            expiryIdentity,
            normalized.AuditAction ?? string.Empty,
            normalized.AuditReason?.Trim() ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))
            .ToLowerInvariant();
    }

    public static void ValidateReceive(PresentboxReceiveCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UserId <= 0 ||
            command.SlotIds is not { Count: > 0 and <= MaxReceiveSlots } ||
            command.SlotIds.Any(slotId => slotId <= 0) ||
            command.SlotIds.Distinct().Count() != command.SlotIds.Count ||
            !PlayerOperationIdPolicy.IsValid(command.OperationId) ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128)
        {
            throw new ArgumentException("Invalid present-box receive request.", nameof(command));
        }
    }

    public static string BuildAssetOperationKey(string operationId) =>
        operationId.Length <= 116
            ? $"presentbox:{operationId}"
            : $"presentbox:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operationId))).ToLowerInvariant()}";

    public static string FormatProtocolTime(DateTimeOffset value) =>
        value.ToUniversalTime()
            .ToOffset(JapanOffset)
            .ToString(ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture);

    internal static DateTimeOffset TruncateToProtocolSecond(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerSecond));
    }

    public static bool TryParseProtocolTime(string? value, out DateTimeOffset parsedUtc)
    {
        parsedUtc = default;
        if (!DateTime.TryParseExact(
                value,
                ProtocolCodec.ServerTimeFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            return false;
        }

        parsedUtc = new DateTimeOffset(
                DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified),
                JapanOffset)
            .ToUniversalTime();
        return true;
    }
}

internal static class PresentboxProtocolProjection
{
    public static JsonObject BuildList(
        PresentboxPage page,
        DateTimeOffset nowUtc,
        DateTimeOffset compatibilityNow) =>
        new()
        {
            ["user_presents"] = new JsonArray(
                page.Items.Select(item => (JsonNode?)new JsonObject
                {
                    ["slot_id"] = item.SlotId.ToString(CultureInfo.InvariantCulture),
                    ["any_type"] = item.AssortmentType.ToString(CultureInfo.InvariantCulture),
                    ["any_id"] = item.AssetId.ToString(CultureInfo.InvariantCulture),
                    ["any_num"] = item.Amount.ToString(CultureInfo.InvariantCulture),
                    ["message"] = HolidayLetterInformation.InboxPreview(item),
                    ["posted_time"] = PresentboxPolicy.FormatProtocolTime(item.PostedAtUtc),
                    // The client subtracts the response header's compatibility clock.
                    // Keep posted_time real: it is also the receive pagination cursor.
                    ["expire_time"] = compatibilityNow.Add(item.ExpiresAtUtc - nowUtc)
                        .ToString(ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture),
                    ["received_time"] = item.ReceivedAtUtc is null
                        ? string.Empty
                        : PresentboxPolicy.FormatProtocolTime(item.ReceivedAtUtc.Value),
                    ["is_activated_now"] = "0",
                    ["is_level_max"] = "0"
                }).ToArray()),
            ["user_presents_num"] = page.TotalCount.ToString(CultureInfo.InvariantCulture)
        };

    public static JsonObject BuildReceive(
        IReadOnlyList<PresentboxItem> received,
        IReadOnlyList<int> ignoredSlotIds,
        IReadOnlyList<int> expiredSlotIds) =>
        new()
        {
            ["received_and_posted_slots"] = new JsonArray(
                received.Select(item => (JsonNode?)new JsonObject
                {
                    ["slot_id"] = item.SlotId.ToString(CultureInfo.InvariantCulture),
                    ["received_num"] = item.Amount.ToString(CultureInfo.InvariantCulture),
                    ["posted_num"] = "0"
                }).ToArray()),
            ["received_slots"] = StringArray(received.Select(item => item.SlotId)),
            ["ignored_slots"] = StringArray(ignoredSlotIds),
            ["expired_slots"] = StringArray(expiredSlotIds),
            ["converted_presents"] = new JsonArray(),
            ["raid_piece_auto_sold_info"] = null,
            ["totalwar_piece_auto_sold_info"] = null
        };

    public static JsonObject BuildReceive(
        IReadOnlyList<PresentboxItem> received,
        IReadOnlyList<int> ignoredSlotIds,
        IReadOnlyList<int> expiredSlotIds,
        PlayerAssetBalances afterAssets)
    {
        var response = BuildReceive(received, ignoredSlotIds, expiredSlotIds);
        response["user_items"] = PlayerProtocolProjection.BuildUserItems(afterAssets);
        response["user_deposit_amount"] =
            PlayerProtocolProjection.BuildUserDepositAmount(afterAssets);
        if (received.Any(item => item.AssortmentType == 10201))
            response["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(afterAssets);
        return response;
    }

    private static JsonArray StringArray(IEnumerable<int> values) =>
        new(values.Select(value => (JsonNode?)JsonValue.Create(
            value.ToString(CultureInfo.InvariantCulture))).ToArray());
}
