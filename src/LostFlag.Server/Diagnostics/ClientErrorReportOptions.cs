namespace LostFlag.Server.Diagnostics;

public sealed class ClientErrorReportOptions
{
    public const string SectionName = "ClientErrorReports";
    public const long DefaultStorageBudgetBytes = 3L * 1024 * 1024 * 1024;

    public bool Enabled { get; set; }
    public string StorageDirectory { get; set; } = "";
    public long MaximumStorageBytes { get; set; } = DefaultStorageBudgetBytes;
    public int MaximumFiles { get; set; } = 50_000;
    public long MinimumFreeBytes { get; set; } = 0;
    public int GlobalRequestsPerMinute { get; set; } = 30;
    public int PerIpRequestsPerMinute { get; set; } = 6;
    public int RateBucketCount { get; set; } = 1024;
    public int MaximumInFlight { get; set; } = 4;
    public int RequestTimeoutSeconds { get; set; } = 5;
    public int CleanupIntervalSeconds { get; set; } = 30;
    internal bool ConfigurationBindingFailed { get; set; }

    // A bad diagnostics setting disables this receiver; it must not stop the game.
    public bool IsValid() => !ConfigurationBindingFailed &&
        MaximumStorageBytes >= ClientErrorReportStore.PerFileReserveBytes + ClientErrorReport.MaximumBodyBytes &&
        MaximumStorageBytes <= DefaultStorageBudgetBytes &&
        MaximumFiles is >= 1 and <= 100_000 &&
        MinimumFreeBytes >= 0 &&
        GlobalRequestsPerMinute is >= 1 and <= 600 &&
        PerIpRequestsPerMinute >= 1 && PerIpRequestsPerMinute <= Math.Min(60, GlobalRequestsPerMinute) &&
        RateBucketCount is >= 64 and <= 4096 &&
        MaximumInFlight is >= 1 and <= 16 &&
        RequestTimeoutSeconds is >= 1 and <= 15 &&
        CleanupIntervalSeconds is >= 1 and <= 60 &&
        (!Enabled || !string.IsNullOrWhiteSpace(StorageDirectory) && Path.IsPathFullyQualified(StorageDirectory));
}
