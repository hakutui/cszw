namespace LostFlag.Server.Configuration;

public sealed class LaunchGachaOptions
{
    public const string SectionName = "LaunchGacha";
    public List<LaunchGachaSchedule> Pools { get; init; } = [];
}
public sealed record LaunchGachaSchedule
{
    public int PoolId { get; init; }
    public bool Enabled { get; init; }
    public int MinimumClientVersionCode { get; init; }
    public DateTimeOffset StartsAtUtc { get; init; }
    public DateTimeOffset EndsAtUtc { get; init; }
    public Guid ActivityRevisionId { get; init; }
    public bool IndependentOfActivity { get; init; }
    public string ContentReleaseId { get; init; } = "";
    public string GachaRevision { get; init; } = "";
    public string PoolRevision { get; init; } = "";
    public string ResourceRevision { get; init; } = "";
    public string MasterRevision { get; init; } = "";
}
