using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

public sealed partial class InMemoryPresentboxStore(
    IPlayerAssetTransactionStore assetTransactions,
    InMemoryAuditStore? auditStore = null,
    InMemoryPlayerStore? players = null,
    AlphaPlayableUnitCatalog? units = null) : IPresentboxStore
{
    private sealed record StoredOperation(string RequestFingerprint, string ResponseJson);
    private sealed record ListSnapshot(
        bool Ascending,
        IReadOnlyList<int> SlotIds,
        DateTimeOffset ExpiresAtUtc);

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<int, PresentboxItem> items = [];
    private readonly Dictionary<(long UserId, string DeliveryKey), (string Fingerprint, int SlotId)>
        deliveries = [];
    private readonly Dictionary<(long UserId, string Route, string OperationId), StoredOperation>
        operations = [];
    private readonly Dictionary<(long UserId, string SnapshotId), ListSnapshot> listSnapshots = [];
    private int nextSlotId = 1;

    public string ProviderName => "InMemory";

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<PresentboxItem>> ListHolidayLettersAsync(
        long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return items.Values.Where(item => item.UserId == userId &&
                    item.SourceKind == "holiday_letter" &&
                    item.DeliveryKey.StartsWith("holiday-letter:", StringComparison.Ordinal) &&
                    item.PostedAtUtc <= nowUtc && HolidayLetterInformation.ReadingExpiresAtUtc(item) > nowUtc)
                .OrderByDescending(item => item.PostedAtUtc).ThenByDescending(item => item.SlotId)
                .ToArray();
        }
        finally { gate.Release(); }
    }

    public async Task<PresentboxPage> ListAsync(
        long userId,
        int offset,
        bool ascending,
        string snapshotId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (userId <= 0 ||
            offset < 0 ||
            string.IsNullOrWhiteSpace(snapshotId) ||
            snapshotId.Length > 160)
        {
            throw new ArgumentOutOfRangeException();
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            var expiredSnapshots = listSnapshots
                .Where(entry => entry.Value.ExpiresAtUtc <= nowUtc)
                .Select(entry => entry.Key)
                .ToArray();
            foreach (var expiredIdentity in expiredSnapshots)
            {
                listSnapshots.Remove(expiredIdentity);
            }

            ExpireCore(userId,nowUtc);
            var all = CurrentItems(userId, ascending, nowUtc).ToArray();
            var identity = (userId, snapshotId);
            if (offset == 0 ||
                !listSnapshots.TryGetValue(identity, out var snapshot) ||
                snapshot.ExpiresAtUtc <= nowUtc ||
                snapshot.Ascending != ascending)
            {
                snapshot = new ListSnapshot(
                    ascending,
                    all.Select(item => item.SlotId).ToArray(),
                    nowUtc + PresentboxPolicy.ListSnapshotLifetime);
                listSnapshots[identity] = snapshot;
            }

            var pageIds = snapshot.SlotIds
                .Skip(offset)
                .Take(PresentboxPolicy.PageSize)
                .ToHashSet();
            var page = all.Where(item => pageIds.Contains(item.SlotId)).ToArray();
            return new PresentboxPage(
                page,
                all.Length);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PresentboxDeliveryResult> DeliverAsync(
        PresentboxDeliveryCommand command,
        CancellationToken cancellationToken)
    {
        ValidateUnitDelivery(command);
        var normalized = PresentboxPolicy.NormalizeDelivery(command);
        var fingerprint = PresentboxPolicy.DeliveryFingerprint(normalized);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var deliveryIdentity = (normalized.UserId, normalized.DeliveryKey);
            if (deliveries.TryGetValue(deliveryIdentity, out var existing))
            {
                return string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal)
                    ? new PresentboxDeliveryResult(
                        PresentboxDeliveryStatus.Replayed,
                        items[existing.SlotId])
                    : new PresentboxDeliveryResult(PresentboxDeliveryStatus.Conflict, null);
            }

            var slotId = checked(nextSlotId++);
            var item = new PresentboxItem(
                slotId,
                normalized.UserId,
                normalized.DeliveryKey,
                normalized.SourceKind,
                normalized.SourceId,
                normalized.AssortmentType,
                normalized.AssetId,
                normalized.Amount,
                normalized.Message,
                normalized.PostedAtUtc,
                PresentboxPolicy.ResolveExpiresAt(normalized),
                null);
            var oldItems=items.ToDictionary(x=>x.Key,x=>x.Value);
            var oldNotices=lossNotices.ToDictionary(x=>x.Key,x=>x.Value);
            item=ApplyRetention(item,normalized.PostedAtUtc);
            items.Add(slotId, item);
            deliveries.Add(deliveryIdentity, (fingerprint, slotId));
            try
            {
                if (normalized.AuditAction is not null)
                {
                    if (auditStore is null)
                    {
                        throw new InvalidOperationException(
                            "Present-box audit storage is not configured.");
                    }

                    await auditStore.AppendAuditAsync(
                        normalized.SourceActorId,
                        normalized.AuditAction,
                        "presentbox_delivery",
                        slotId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        normalized.AuditRequestId,
                        normalized.AuditReason,
                        null,
                        AuditSummary(item),
                        cancellationToken);
                }
            }
            catch
            {
                items.Clear();foreach(var pair in oldItems) items.Add(pair.Key,pair.Value);
                lossNotices.Clear();foreach(var pair in oldNotices) lossNotices.Add(pair.Key,pair.Value);
                deliveries.Remove(deliveryIdentity);
                throw;
            }

            return new PresentboxDeliveryResult(PresentboxDeliveryStatus.Created, item);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<PresentboxItem>> DeliverBatchAsync(
        IReadOnlyList<PresentboxDeliveryCommand> commands,
        PresentboxBatchAuditCommand? audit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (commands.Count is < 1 or > 20 ||
            commands.Any(command => command.AuditAction is not null))
        {
            throw new ArgumentException(
                "An in-memory present-box batch must contain unaudited deliveries.",
                nameof(commands));
        }

        foreach (var delivery in commands) ValidateUnitDelivery(delivery);
        var normalizedAudit = audit is null
            ? null
            : PresentboxPolicy.NormalizeBatchAudit(audit);

        var normalized = commands
            .Select(command =>
            {
                var value = PresentboxPolicy.NormalizeDelivery(command);
                return (Command: value, Fingerprint: PresentboxPolicy.DeliveryFingerprint(value));
            })
            .ToArray();
        if (normalized
                .Select(item => (item.Command.UserId, item.Command.DeliveryKey))
                .Distinct()
                .Count() != normalized.Length)
        {
            throw new ArgumentException(
                "A present-box batch contains duplicate delivery keys.",
                nameof(commands));
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            var result = new PresentboxItem?[normalized.Length];
            for (var index = 0; index < normalized.Length; index++)
            {
                var candidate = normalized[index];
                var identity = (candidate.Command.UserId, candidate.Command.DeliveryKey);
                if (!deliveries.TryGetValue(identity, out var existing))
                {
                    continue;
                }

                if (!string.Equals(
                        existing.Fingerprint,
                        candidate.Fingerprint,
                        StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "A present-box batch contains a conflicting delivery key.");
                }

                result[index] = items[existing.SlotId];
            }

            var oldItems=items.ToDictionary(x=>x.Key,x=>x.Value);
            var oldNotices=lossNotices.ToDictionary(x=>x.Key,x=>x.Value);
            var createdSlots = new List<int>();
            try
            {
                for (var index = 0; index < normalized.Length; index++)
                {
                    if (result[index] is not null)
                    {
                        continue;
                    }

                    var candidate = normalized[index];
                    var slotId = checked(nextSlotId++);
                    var item = new PresentboxItem(
                        slotId,
                        candidate.Command.UserId,
                        candidate.Command.DeliveryKey,
                        candidate.Command.SourceKind,
                        candidate.Command.SourceId,
                        candidate.Command.AssortmentType,
                        candidate.Command.AssetId,
                        candidate.Command.Amount,
                        candidate.Command.Message,
                        candidate.Command.PostedAtUtc,
                        PresentboxPolicy.ResolveExpiresAt(candidate.Command),
                        null);
                    item=ApplyRetention(item,candidate.Command.PostedAtUtc);
                    items.Add(slotId, item);
                    deliveries.Add(
                        (candidate.Command.UserId, candidate.Command.DeliveryKey),
                        (candidate.Fingerprint, slotId));
                    createdSlots.Add(slotId);
                    result[index] = item;
                }

                if (createdSlots.Count > 0 && normalizedAudit is not null)
                {
                    if (auditStore is null)
                    {
                        throw new InvalidOperationException(
                            "Present-box audit storage is not configured.");
                    }

                    await auditStore.AppendAuditAsync(
                        normalizedAudit.ActorId,
                        normalizedAudit.Action,
                        normalizedAudit.ObjectType,
                        normalizedAudit.ObjectId,
                        normalizedAudit.RequestId,
                        normalizedAudit.Reason,
                        normalizedAudit.BeforeSummary,
                        normalizedAudit.AfterSummary,
                        cancellationToken);
                }
            }
            catch
            {
                foreach (var slotId in createdSlots)
                {
                    var item = items[slotId];
                    items.Remove(slotId);
                    deliveries.Remove((item.UserId, item.DeliveryKey));
                }
                items.Clear();foreach(var pair in oldItems) items.Add(pair.Key,pair.Value);
                lossNotices.Clear();foreach(var pair in oldNotices) lossNotices.Add(pair.Key,pair.Value);
                throw;
            }

            return result.Select(item => item!).ToArray();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PresentboxReceiveResult> ReceiveAsync(
        PresentboxReceiveCommand command,
        CancellationToken cancellationToken)
    {
        PresentboxPolicy.ValidateReceive(command);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var operationIdentity = (
                command.UserId,
                PresentboxPolicy.ReceiveOperationRoute,
                command.OperationId);
            if (operations.TryGetValue(operationIdentity, out var operation))
            {
                return string.Equals(
                        operation.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal)
                    ? BuildReceiveResult(PresentboxReceiveStatus.Replayed, operation.ResponseJson, command)
                    : new PresentboxReceiveResult(PresentboxReceiveStatus.Conflict, null);
            }

            ExpireCore(command.UserId,command.RequestedAtUtc);
            var received = new List<PresentboxItem>();
            var ignored = new List<int>();
            var expired = new List<int>();
            foreach (var slotId in command.SlotIds)
            {
                if (!items.TryGetValue(slotId, out var item) ||
                    item.UserId != command.UserId ||
                    PresentboxPolicy.TruncateToProtocolSecond(item.PostedAtUtc) > command.PostedTimeLatestUtc ||
                    item.ReceivedAtUtc is not null || item.LossReason == "capacity")
                {
                    ignored.Add(slotId);
                    continue;
                }

                if (item.LossReason == "expired" || item.ExpiresAtUtc <= command.RequestedAtUtc)
                {
                    expired.Add(slotId);
                    continue;
                }

                received.Add(item);
            }

            if (received.Any(item => item.AssortmentType == PresentboxUnitRewardPolicy.AssortmentType))
            {
                var characterResponse = ReceiveUnits(command, received, ignored, expired);
                foreach (var item in received)
                    items[item.SlotId] = item with { ReceivedAtUtc = command.RequestedAtUtc };
                operations.Add(operationIdentity, new StoredOperation(command.RequestFingerprint, characterResponse));
                return BuildReceiveResult(PresentboxReceiveStatus.Completed, characterResponse, command);
            }

            var assetResponseJson = PresentboxProtocolProjection
                .BuildReceive(received, ignored, expired)
                .ToJsonString();
            PlayerAssetBalances afterAssets;
            if (received.Count > 0)
            {
                var mutations = received
                    .GroupBy(item => (item.AssortmentType, item.AssetId))
                    .Select(group => new PlayerAssetMutation(
                        group.Key.AssortmentType,
                        group.Key.AssetId,
                        checked(group.Sum(item => item.Amount))))
                    .ToArray();
                var assetResult = await assetTransactions.TransactAsync(
                    new PlayerAssetTransactionCommand(
                        command.UserId,
                        PresentboxPolicy.BuildAssetOperationKey(command.OperationId),
                        command.RequestFingerprint,
                        "presentbox_receive",
                        received[0].SlotId,
                        mutations,
                        assetResponseJson,
                        command.RequestedAtUtc),
                    cancellationToken);
                if (assetResult.Status == PlayerAssetTransactionStatus.Conflict)
                {
                    return new PresentboxReceiveResult(PresentboxReceiveStatus.Conflict, null);
                }

                if (assetResult.Status is not (
                    PlayerAssetTransactionStatus.Completed or PlayerAssetTransactionStatus.Replayed))
                {
                    throw new InvalidOperationException(
                        "A present-box credit did not complete atomically.");
                }

                afterAssets = assetResult.AfterAssets;
            }
            else
            {
                afterAssets = await assetTransactions.GetAssetsAsync(
                    command.UserId,
                    cancellationToken);
            }

            var responseJson = PresentboxProtocolProjection
                .BuildReceive(received, ignored, expired, afterAssets)
                .ToJsonString();

            foreach (var item in received)
            {
                items[item.SlotId] = item with { ReceivedAtUtc = command.RequestedAtUtc };
            }

            operations.Add(
                operationIdentity,
                new StoredOperation(command.RequestFingerprint, responseJson));
            return BuildReceiveResult(PresentboxReceiveStatus.Completed, responseJson, command);
        }
        finally
        {
            gate.Release();
        }
    }

    private PresentboxReceiveResult BuildReceiveResult(PresentboxReceiveStatus status,
        string responseJson, PresentboxReceiveCommand command)
    {
        ExpireCore(command.UserId, command.RequestedAtUtc);
        return new(status, responseJson)
        {
            PendingCount = CurrentItems(command.UserId, false, command.RequestedAtUtc).Count(),
            UnreadLossNoticeIds = lossNotices.Values.Where(x => x.UserId == command.UserId &&
                x.ReadAtUtc is null && x.ExpiresAtUtc > command.RequestedAtUtc)
                .OrderByDescending(x => x.UpdatedAtUtc).ThenByDescending(x => x.Id)
                .Take(64).Select(x => x.Id).ToArray()
        };
    }

    private IEnumerable<PresentboxItem> CurrentItems(
        long userId,
        bool ascending,
        DateTimeOffset nowUtc)
    {
        var query = items.Values.Where(item =>
            item.UserId == userId &&
            item.ReceivedAtUtc is null && item.LossReason is null &&
            item.PostedAtUtc <= nowUtc &&
            item.ExpiresAtUtc > nowUtc);
        return ascending
            ? query.OrderBy(item => item.PostedAtUtc).ThenBy(item => item.SlotId)
            : query.OrderByDescending(item => item.PostedAtUtc)
                .ThenByDescending(item => item.SlotId);
    }

    private static string AuditSummary(PresentboxItem item) =>
        $"user_id={item.UserId};delivery_key={item.DeliveryKey};asset={item.AssortmentType}/{item.AssetId};amount={item.Amount}";
}
