namespace LostFlag.Server.Configuration;

public enum RuntimeTier
{
    Formal,
    Diagnostic,
    ReleaseCandidate,
    PublicBeta
}

public sealed class RuntimeOptions
{
    public const string SectionName = "Runtime";

    public RuntimeTier Tier { get; init; } = RuntimeTier.Formal;
}
