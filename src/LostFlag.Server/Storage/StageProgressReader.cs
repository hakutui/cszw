namespace LostFlag.Server.Storage;

public interface IStageProgressReader
{
    Task<IReadOnlySet<int>> ListClearedStageIdsAsync(
        long userId,
        CancellationToken cancellationToken);
}

public sealed class EmptyStageProgressReader : IStageProgressReader
{
    private static readonly IReadOnlySet<int> NoClearedStages = new HashSet<int>();

    public Task<IReadOnlySet<int>> ListClearedStageIdsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(NoClearedStages);
    }
}
