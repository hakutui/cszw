using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Creates immutable normal-gacha recovery evidence snapshots. It has no
/// publication capability and is intentionally independent from event release.
/// </summary>
public sealed class NormalGachaRecoveryGateService
{
    private readonly INormalGachaRecoveryGateStore store;
    private readonly Func<string, bool> resourceExists;

    public NormalGachaRecoveryGateService(
        INormalGachaRecoveryGateStore store,
        Func<string, bool> resourceExists)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.resourceExists = resourceExists ?? throw new ArgumentNullException(nameof(resourceExists));
    }

    public Task InitializeAsync(CancellationToken cancellationToken) =>
        store.InitializeAsync(cancellationToken);

    public Task<NormalGachaRecoveryGateCandidate> CreateDraftAsync(
        int poolId,
        int buttonId,
        IReadOnlyCollection<string> requiredResourcePaths,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken) =>
        store.CreateAsync(
            NormalGachaRecoveryGateCandidate.CreateDraft(
                poolId,
                buttonId,
                requiredResourcePaths,
                createdAtUtc),
            cancellationToken);

    public Task<NormalGachaRecoveryGateCandidate> AssessAsync(
        int poolId,
        int buttonId,
        string? protocolEvidenceReference,
        IReadOnlyCollection<string> requiredResourcePaths,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken) =>
        store.CreateAsync(
            NormalGachaRecoveryGateCandidate.Assess(
                poolId,
                buttonId,
                protocolEvidenceReference,
                requiredResourcePaths,
                resourceExists,
                createdAtUtc),
            cancellationToken);
}
