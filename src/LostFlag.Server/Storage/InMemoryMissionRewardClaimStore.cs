using System.Text.Json;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal sealed class InMemoryMissionRewardClaimStore(
    InMemoryBattleSettlementStore settlement) : IMissionRewardClaimStore
{
    private sealed record StoredOperation(
        string RequestFingerprint,
        MissionRewardClaimStatus Status,
        string? ResponseJson,
        string? ErrorCode);

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HashSet<(long UserId, int MissionId)> claimed = [];
    private readonly Dictionary<(long UserId, string Route, string OperationId), StoredOperation>
        operations = [];

    public string ProviderName => "InMemory";

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public async Task<IReadOnlySet<int>> ListClaimedMissionIdsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            return claimed
                .Where(entry => entry.UserId == userId)
                .Select(entry => entry.MissionId)
                .ToHashSet();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<MissionRewardClaimResult> ClaimAsync(
        MissionRewardClaimCommand command,
        Func<IReadOnlyList<int>, long, PlayerAssetBalances, string> responseFactory,
        CancellationToken cancellationToken)
    {
        MissionRewardClaimPolicy.Validate(command);
        ArgumentNullException.ThrowIfNull(responseFactory);

        await gate.WaitAsync(cancellationToken);
        try
        {
            var operationKey = (command.UserId, MissionRewardClaimPolicy.OperationRoute, command.OperationId);
            if (operations.TryGetValue(operationKey, out var existing))
            {
                if (!string.Equals(
                        existing.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal))
                {
                    return new MissionRewardClaimResult(
                        MissionRewardClaimStatus.Conflict,
                        null,
                        null);
                }

                if (command.IsLegacyOperation && existing.Status == MissionRewardClaimStatus.Failed)
                {
                    operations.Remove(operationKey);
                }
                else
                {
                    return new MissionRewardClaimResult(
                        existing.Status == MissionRewardClaimStatus.Completed
                            ? MissionRewardClaimStatus.Replayed
                            : existing.Status,
                        existing.ResponseJson,
                        existing.ErrorCode);
                }
            }

            var source = MissionRewardClaimPolicy.GetSource(command.MissionIds);
            long responseProgress = 1;
            if (source == MissionRewardSource.EventPoint &&
                (!MissionReleaseCatalog.IncludesEventPointMissions(command.MissionRevision) ||
                 !command.EventMissionAvailable))
            {
                return StoreFailure(
                    operationKey,
                    command,
                    MissionRewardClaimPolicy.EventMissionUnavailableErrorCode,
                    persistFailure: false);
            }

            if (source == MissionRewardSource.NormalStage)
            {
                var progress = await settlement.GetStageProgressAsync(
                    command.UserId,
                    FirstNormalStageSettlementPolicy.StageId,
                    cancellationToken);
                if (!MissionRewardClaimPolicy.IsCompleted(progress, command.MissionIds))
                {
                    return StoreFailure(
                        operationKey,
                        command,
                        MissionRewardClaimPolicy.MissionNotCompletedErrorCode);
                }

                var ledger = await settlement.ListAssetLedgerAsync(
                    command.UserId,
                    cancellationToken);
                if (!HasExactSettlementEvidence(ledger, command.MissionIds))
                {
                    return StoreFailure(
                        operationKey,
                        command,
                        MissionRewardClaimPolicy.RewardUnavailableErrorCode);
                }
            }

            if (command.MissionIds.Any(missionId => claimed.Contains((command.UserId, missionId))))
            {
                return StoreFailure(
                    operationKey,
                    command,
                    MissionRewardClaimPolicy.AlreadyClaimedErrorCode);
            }

            if (source == MissionRewardSource.EventPoint)
            {
                var eventProgress = await settlement.GetEventProgressAsync(
                    command.UserId,
                    Event1PointMissionCatalog.EventGroupId,
                    cancellationToken);
                var claimedMissionIds = claimed
                    .Where(entry => entry.UserId == command.UserId)
                    .Select(entry => entry.MissionId)
                    .ToHashSet();
                if (!MissionRewardClaimPolicy.IsEventPointCompleted(
                        eventProgress,
                        command.MissionIds) ||
                    !MissionRewardClaimPolicy.AreEventPrerequisitesSatisfied(
                        claimedMissionIds,
                        command.MissionIds))
                {
                    return StoreFailure(
                        operationKey,
                        command,
                        MissionRewardClaimPolicy.MissionNotCompletedErrorCode);
                }

                responseProgress = eventProgress!.TotalEventPoint;
            }

            string responseJson;
            if (source == MissionRewardSource.EventPoint)
            {
                var definition = MissionRewardClaimPolicy.GetDefinition(command.MissionIds[0]);
                var assetResult = await settlement.TransactAsync(
                    new PlayerAssetTransactionCommand(
                        command.UserId,
                        $"event-mission-reward:{definition.MissionId}",
                        command.RequestFingerprint,
                        "event_mission",
                        definition.MissionId,
                        [new PlayerAssetMutation(
                            definition.AssortmentType,
                            definition.AssetId,
                            definition.Amount)],
                        "{}",
                        command.RequestedAtUtc)
                    {
                        ResponseFactory = after => responseFactory(command.MissionIds, responseProgress, after)
                    },
                    cancellationToken);
                if (assetResult.Status is not PlayerAssetTransactionStatus.Completed and
                    not PlayerAssetTransactionStatus.Replayed)
                {
                    throw new InvalidOperationException(
                        "The event mission reward transaction could not be completed.");
                }
                responseJson = assetResult.ResponseJson!;
            }
            else
            {
                var afterAssets = await settlement.GetAssetsAsync(command.UserId, cancellationToken);
                responseJson = responseFactory(command.MissionIds, responseProgress, afterAssets);
                ValidateResponseJson(responseJson);
            }

            foreach (var missionId in command.MissionIds)
            {
                claimed.Add((command.UserId, missionId));
            }

            operations[operationKey] = new StoredOperation(
                command.RequestFingerprint,
                MissionRewardClaimStatus.Completed,
                responseJson,
                null);
            return new MissionRewardClaimResult(
                MissionRewardClaimStatus.Completed,
                responseJson,
                null);
        }
        finally
        {
            gate.Release();
        }
    }

    private MissionRewardClaimResult StoreFailure(
        (long UserId, string Route, string OperationId) operationKey,
        MissionRewardClaimCommand command,
        string errorCode,
        bool persistFailure = true)
    {
        var result = new StoredOperation(
            command.RequestFingerprint,
            MissionRewardClaimStatus.Failed,
            "{}",
            errorCode);
        if (persistFailure && !command.IsLegacyOperation)
        {
            operations[operationKey] = result;
        }
        return new MissionRewardClaimResult(
            MissionRewardClaimStatus.Failed,
            result.ResponseJson,
            result.ErrorCode);
    }

    private static bool HasExactSettlementEvidence(
        IReadOnlyList<PlayerAssetLedgerEntry> ledger,
        IReadOnlyList<int> missionIds)
    {
        foreach (var missionId in missionIds)
        {
            var definition = MissionRewardClaimPolicy.GetDefinition(missionId);
            var matches = ledger.Where(entry =>
                    entry.SourceKind == "mission" &&
                    entry.SourceId == definition.MissionId)
                .ToArray();
            if (matches.Length != 1 ||
                matches[0].AssortmentType != definition.AssortmentType ||
                matches[0].AssetId != definition.AssetId ||
                matches[0].Delta != definition.Amount ||
                matches[0].Delta <= 0)
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateResponseJson(string responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new InvalidOperationException(
                "Mission reward claim responses must be stored as non-empty JSON.");
        }

        using var _ = JsonDocument.Parse(responseJson);
    }
}
