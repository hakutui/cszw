using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal static class TutorialCompletionRewardPolicy
{
    // Keep the policy-facing name for callers, but use the aggregate revision
    // consumed by every reward-bearing flow.
    public const string ReleaseRevision = RewardReleaseCatalog.Revision;
    public const string RewardComponentRevision = "tutorial-completion-6000-free-jewels/v1";
    public const string OperationKey = "tutorial_completion_reward:v1";
    public const string TransactionFingerprint =
        OperationKey + ":reward:" + RewardComponentRevision;
    public const string SourceKind = "tutorial_completion_reward";
    public const long SourceId = 40001;
    public const int FreeJewelAssortmentType = 1002;
    public const long FreeJewelAssetId = 0;
    public const long FreeJewelAmount = 6000;

    public static void RequireCurrentRewardRevision(string rewardRevision)
    {
        if (!RewardReleaseCatalog.IsCurrent(rewardRevision))
        {
            throw new TutorialCompletionRewardRevisionUnavailableException();
        }
    }

    public static PlayerAssetTransactionCommand CreateTransaction(
        long userId,
        string rewardRevision,
        DateTimeOffset createdAtUtc)
    {
        RequireCurrentRewardRevision(rewardRevision);
        return new PlayerAssetTransactionCommand(
            userId,
            OperationKey,
            TransactionFingerprint,
            SourceKind,
            SourceId,
            [new PlayerAssetMutation(
                FreeJewelAssortmentType,
                FreeJewelAssetId,
                FreeJewelAmount)],
            "{}",
            createdAtUtc.ToUniversalTime());
    }
}

internal sealed class TutorialCompletionRewardRevisionUnavailableException : InvalidOperationException
{
    public TutorialCompletionRewardRevisionUnavailableException()
        : base("The tutorial completion reward revision is not available.")
    {
    }
}
