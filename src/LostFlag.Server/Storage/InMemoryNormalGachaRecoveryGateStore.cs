namespace LostFlag.Server.Storage;

public sealed class InMemoryNormalGachaRecoveryGateStore : INormalGachaRecoveryGateStore
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<NormalGachaRecoveryGateCandidate> candidates = [];

    public string ProviderName => "InMemory";

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public async Task<NormalGachaRecoveryGateCandidate> CreateAsync(
        NormalGachaRecoveryGateCandidate candidate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var snapshot = candidate.Snapshot();
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (candidates.Any(item => item.CandidateId == snapshot.CandidateId))
            {
                throw new InvalidOperationException("Normal-gacha recovery candidate already exists.");
            }

            candidates.Add(snapshot);
            return snapshot;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<NormalGachaRecoveryGateCandidate?> GetAsync(
        Guid candidateId,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            return candidates.SingleOrDefault(candidate => candidate.CandidateId == candidateId);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<NormalGachaRecoveryGateCandidate>> ListAsync(
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            return candidates
                .OrderByDescending(candidate => candidate.CreatedAtUtc)
                .ThenByDescending(candidate => candidate.CandidateId)
                .ToArray();
        }
        finally
        {
            gate.Release();
        }
    }
}
