namespace LostFlag.Server.Storage;

/// <summary>
/// Readiness of a recovered normal-gacha candidate. This is deliberately a
/// recovery record only: it cannot represent a published pool.
/// </summary>
public enum NormalGachaRecoveryGateState
{
    Draft = 10,
    Blocked = 20,
    EvidenceComplete = 30
}

/// <summary>
/// Immutable evidence snapshot for one recovered normal-gacha pool/button
/// pairing. The model intentionally stores only a protocol evidence reference;
/// it does not infer any gameplay or economy behavior.
/// </summary>
public sealed class NormalGachaRecoveryGateCandidate
{
    private NormalGachaRecoveryGateCandidate(
        Guid candidateId,
        int poolId,
        int buttonId,
        NormalGachaRecoveryGateState state,
        string? protocolEvidenceReference,
        IReadOnlyList<string> requiredResourcePaths,
        IReadOnlyList<string> missingResourcePaths,
        string? blockingReason,
        DateTimeOffset createdAtUtc)
    {
        CandidateId = candidateId;
        PoolId = poolId;
        ButtonId = buttonId;
        State = state;
        ProtocolEvidenceReference = protocolEvidenceReference;
        RequiredResourcePaths = requiredResourcePaths;
        MissingResourcePaths = missingResourcePaths;
        BlockingReason = blockingReason;
        CreatedAtUtc = createdAtUtc;
    }

    public Guid CandidateId { get; }

    public int PoolId { get; }

    public int ButtonId { get; }

    public NormalGachaRecoveryGateState State { get; }

    public string? ProtocolEvidenceReference { get; }

    public IReadOnlyList<string> RequiredResourcePaths { get; }

    public IReadOnlyList<string> MissingResourcePaths { get; }

    public string? BlockingReason { get; }

    public DateTimeOffset CreatedAtUtc { get; }

    public static NormalGachaRecoveryGateCandidate CreateDraft(
        int poolId,
        int buttonId,
        IReadOnlyCollection<string> requiredResourcePaths,
        DateTimeOffset createdAtUtc) =>
        Create(
            Guid.NewGuid(),
            poolId,
            buttonId,
            NormalGachaRecoveryGateState.Draft,
            null,
            requiredResourcePaths,
            [],
            null,
            createdAtUtc);

    public static NormalGachaRecoveryGateCandidate Assess(
        int poolId,
        int buttonId,
        string? protocolEvidenceReference,
        IReadOnlyCollection<string> requiredResourcePaths,
        Func<string, bool> resourceExists,
        DateTimeOffset createdAtUtc)
    {
        ArgumentNullException.ThrowIfNull(resourceExists);
        var required = NormalizePaths(requiredResourcePaths, nameof(requiredResourcePaths));
        var missing = required.Where(path => !resourceExists(path)).ToArray();
        var protocolReference = NormalizeOptionalText(protocolEvidenceReference);
        var reasons = new List<string>();
        if (protocolReference is null)
        {
            reasons.Add("Protocol evidence reference is required.");
        }

        if (missing.Length > 0)
        {
            reasons.Add("Required resource paths are missing.");
        }

        if (required.Count == 0)
        {
            reasons.Add("At least one required resource path is required.");
        }

        return Create(
            Guid.NewGuid(),
            poolId,
            buttonId,
            reasons.Count == 0
                ? NormalGachaRecoveryGateState.EvidenceComplete
                : NormalGachaRecoveryGateState.Blocked,
            protocolReference,
            required,
            missing,
            reasons.Count == 0 ? null : string.Join(" ", reasons),
            createdAtUtc);
    }

    internal static NormalGachaRecoveryGateCandidate Rehydrate(
        Guid candidateId,
        int poolId,
        int buttonId,
        NormalGachaRecoveryGateState state,
        string? protocolEvidenceReference,
        IReadOnlyCollection<string> requiredResourcePaths,
        IReadOnlyCollection<string> missingResourcePaths,
        string? blockingReason,
        DateTimeOffset createdAtUtc) =>
        Create(
            candidateId,
            poolId,
            buttonId,
            state,
            protocolEvidenceReference,
            requiredResourcePaths,
            missingResourcePaths,
            blockingReason,
            createdAtUtc);

    internal NormalGachaRecoveryGateCandidate Snapshot() =>
        Rehydrate(
            CandidateId,
            PoolId,
            ButtonId,
            State,
            ProtocolEvidenceReference,
            RequiredResourcePaths,
            MissingResourcePaths,
            BlockingReason,
            CreatedAtUtc);

    private static NormalGachaRecoveryGateCandidate Create(
        Guid candidateId,
        int poolId,
        int buttonId,
        NormalGachaRecoveryGateState state,
        string? protocolEvidenceReference,
        IReadOnlyCollection<string> requiredResourcePaths,
        IReadOnlyCollection<string> missingResourcePaths,
        string? blockingReason,
        DateTimeOffset createdAtUtc)
    {
        if (candidateId == Guid.Empty)
        {
            throw new ArgumentException("Candidate ID is required.", nameof(candidateId));
        }

        if (poolId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(poolId));
        }

        if (buttonId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(buttonId));
        }

        if (!Enum.IsDefined(state))
        {
            throw new ArgumentOutOfRangeException(nameof(state));
        }

        if (createdAtUtc == default || createdAtUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException(
                "Created timestamp must be a non-default UTC value.",
                nameof(createdAtUtc));
        }

        var normalizedProtocolReference = NormalizeOptionalText(protocolEvidenceReference);
        var required = NormalizePaths(requiredResourcePaths, nameof(requiredResourcePaths));
        var missing = NormalizePaths(missingResourcePaths, nameof(missingResourcePaths));
        if (missing.Any(path => !required.Contains(path, StringComparer.Ordinal)))
        {
            throw new ArgumentException(
                "Missing resource paths must be included in required resource paths.",
                nameof(missingResourcePaths));
        }

        var normalizedBlockingReason = NormalizeOptionalText(blockingReason);
        switch (state)
        {
            case NormalGachaRecoveryGateState.Draft:
                if (normalizedProtocolReference is not null || missing.Count > 0 || normalizedBlockingReason is not null)
                {
                    throw new ArgumentException("Draft candidates cannot contain assessment results.");
                }

                break;
            case NormalGachaRecoveryGateState.Blocked:
                if (normalizedBlockingReason is null)
                {
                    throw new ArgumentException("Blocked candidates require a blocking reason.");
                }

                break;
            case NormalGachaRecoveryGateState.EvidenceComplete:
                if (normalizedProtocolReference is null ||
                    required.Count == 0 ||
                    missing.Count > 0 ||
                    normalizedBlockingReason is not null)
                {
                    throw new ArgumentException(
                        "Evidence-complete candidates require protocol evidence and no blockers.");
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state));
        }

        return new NormalGachaRecoveryGateCandidate(
            candidateId,
            poolId,
            buttonId,
            state,
            normalizedProtocolReference,
            Array.AsReadOnly(required.ToArray()),
            Array.AsReadOnly(missing.ToArray()),
            normalizedBlockingReason,
            createdAtUtc);
    }

    private static IReadOnlyList<string> NormalizePaths(
        IReadOnlyCollection<string> paths,
        string parameterName)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var normalized = paths.Select(path => path?.Trim() ?? string.Empty).ToArray();
        if (normalized.Any(string.IsNullOrWhiteSpace) ||
            normalized.Distinct(StringComparer.Ordinal).Count() != normalized.Length)
        {
            throw new ArgumentException(
                "Resource paths must be non-empty and unique.",
                parameterName);
        }

        return normalized;
    }

    private static string? NormalizeOptionalText(string? value)
    {
        var normalized = value?.Trim();
        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }
}

public interface INormalGachaRecoveryGateStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<NormalGachaRecoveryGateCandidate> CreateAsync(
        NormalGachaRecoveryGateCandidate candidate,
        CancellationToken cancellationToken);

    Task<NormalGachaRecoveryGateCandidate?> GetAsync(
        Guid candidateId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<NormalGachaRecoveryGateCandidate>> ListAsync(
        CancellationToken cancellationToken);
}
