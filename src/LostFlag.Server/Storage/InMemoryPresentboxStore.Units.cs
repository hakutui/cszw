using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

public sealed partial class InMemoryPresentboxStore
{
    private void ValidateUnitDelivery(PresentboxDeliveryCommand delivery)
    {
        PresentboxUnitRewardPolicy.Validate(delivery, units);
        if (delivery.AssortmentType == PresentboxUnitRewardPolicy.AssortmentType &&
            (players is null || assetTransactions is not InMemoryBattleSettlementStore))
            throw new ArgumentException("Character gifts require player and skill stores.", nameof(delivery));
    }

    private string ReceiveUnits(PresentboxReceiveCommand command, IReadOnlyList<PresentboxItem> received,
        IReadOnlyList<int> ignored, IReadOnlyList<int> expired)
    {
        var definitions = received.Where(item => item.AssortmentType == PresentboxUnitRewardPolicy.AssortmentType)
            .Select(item =>
            {
                if (units is null || !units.TryGetUnit(checked((int)item.AssetId), out var unit) || unit is null)
                    throw new InvalidOperationException("Missing present-box character.");
                return unit;
            }).ToArray();
        var battle = (InMemoryBattleSettlementStore)assetTransactions;
        return players!.ReceivePresentboxUnits(command.UserId, definitions, command.RequestedAtUtc, battle,
            (player, skills, _) =>
            {
                string Build(PlayerAssetBalances balances)
                {
                    var body = PresentboxProtocolProjection.BuildReceive(received, ignored, expired, balances);
                    body["user_units"] = PlayerProtocolProjection.BuildUserUnits(player, skillOverrides: skills);
                    return body.ToJsonString();
                }
                var mutations = received.Where(item => item.AssortmentType != PresentboxUnitRewardPolicy.AssortmentType)
                    .GroupBy(item => (item.AssortmentType, item.AssetId))
                    .Select(group => new PlayerAssetMutation(group.Key.AssortmentType, group.Key.AssetId,
                        checked(group.Sum(item => item.Amount)))).ToArray();
                if (mutations.Length == 0)
                    return Build(battle.GetAssetsAsync(command.UserId, CancellationToken.None).GetAwaiter().GetResult());
                var result = battle.TransactAsync(new(command.UserId,
                    PresentboxPolicy.BuildAssetOperationKey(command.OperationId), command.RequestFingerprint,
                    "presentbox_receive", received[0].SlotId, mutations, "{}", command.RequestedAtUtc)
                    { ResponseFactory = Build }, CancellationToken.None).GetAwaiter().GetResult();
                if (result.Status != PlayerAssetTransactionStatus.Completed)
                    throw new InvalidOperationException("The character gift asset receipt did not complete.");
                return result.ResponseJson!;
            });
    }
}
