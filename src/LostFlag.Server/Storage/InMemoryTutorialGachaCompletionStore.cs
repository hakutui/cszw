namespace LostFlag.Server.Storage;

internal sealed class InMemoryTutorialGachaCompletionStore(
    IInMemoryPlayerMutationSessionGate playerMutationGate,
    IPlayerAssetTransactionStore assetTransactions) : ITutorialGachaCompletionStore
{
    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<TutorialGachaRewardCompletion> CompleteAsync(
        TutorialGachaCompletionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        TutorialCompletionRewardPolicy.RequireCurrentRewardRevision(request.RewardRevision);

        return playerMutationGate.ExecuteAuthorizedPlayerMutationAsync(
            request.UserId,
            request.AccessToken,
            request.SessionId,
            request.DeviceUuid,
            player => CompleteAuthorized(request, player, cancellationToken),
            TutorialGachaRewardCompletion.Unauthorized,
            cancellationToken);
    }

    private InMemoryAuthorizedPlayerMutation<TutorialGachaRewardCompletion> CompleteAuthorized(
        TutorialGachaCompletionRequest request,
        PlayerRecord player,
        CancellationToken cancellationToken)
    {
        var firstCompletion =
            !player.TutorialGachaPlayed &&
            player.IntroductionCheckpoint < TutorialProgress.CompatibilityPostGachaCheckpoint;
        var shouldRecordReward = player.TutorialCompletionRewardEligible &&
            player.TutorialCompletionRewardRevision is null &&
            player.TutorialCompletionRewardGrantedAtUtc is null;
        var granted = false;
        var grantedAtUtc = player.TutorialCompletionRewardGrantedAtUtc;

        if (shouldRecordReward)
        {
            var settlement = assetTransactions.TransactAsync(
                    TutorialCompletionRewardPolicy.CreateTransaction(
                        player.UserId,
                        request.RewardRevision,
                        request.RequestedAtUtc),
                    cancellationToken)
                .GetAwaiter()
                .GetResult();
            if (settlement.Status is not PlayerAssetTransactionStatus.Completed and
                not PlayerAssetTransactionStatus.Replayed)
            {
                throw new InvalidOperationException(
                    $"Tutorial completion reward could not be settled: {settlement.Status}.");
            }

            granted = settlement.Status == PlayerAssetTransactionStatus.Completed;
            grantedAtUtc = request.RequestedAtUtc.ToUniversalTime();
        }

        var updated = player with
        {
            IntroductionCheckpoint = Math.Max(
                player.IntroductionCheckpoint,
                TutorialProgress.CompatibilityPostGachaCheckpoint),
            TutorialGachaPlayed = true,
            TutorialCompletionRewardRevision = shouldRecordReward
                ? request.RewardRevision
                : player.TutorialCompletionRewardRevision,
            TutorialCompletionRewardGrantedAtUtc = grantedAtUtc
        };
        return new InMemoryAuthorizedPlayerMutation<TutorialGachaRewardCompletion>(
            updated,
            new TutorialGachaRewardCompletion(
                updated,
                firstCompletion,
                granted,
                true));
    }
}
