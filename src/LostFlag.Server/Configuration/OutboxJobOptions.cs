using LostFlag.Server.Storage;

namespace LostFlag.Server.Configuration;

public sealed class OutboxJobOptions
{
    public const string SectionName = "OutboxJobs";

    public bool Enabled { get; init; }

    public int PollIntervalMilliseconds { get; init; } = 1000;

    public int LeaseSeconds { get; init; } = 30;

    public int BatchSize { get; init; } = 20;

    public bool IsValid() =>
        PollIntervalMilliseconds is >= 100 and <= 60_000 &&
        LeaseSeconds is >= 1 and <= 3_600 &&
        BatchSize is >= 1 and <= OutboxJobLimits.MaxBatchSize;
}
