using System.ComponentModel.DataAnnotations;

namespace LostFlag.Server.Configuration;

public sealed class ServerProtectionOptions
{
    public const string SectionName = "ServerProtection";
    public bool Enabled { get; set; }
    public bool RequireEncryptedApiTransport { get; set; }
    // Deployment secret; never supplied by the client or included in snapshots.
    public string TransportPrivateKeyPkcs8Base64 { get; set; } = string.Empty;
    public string TransportPrivateKeyFilePath { get; set; } = string.Empty;
    [Range(0, int.MaxValue)] public int MinimumClientVersionCode { get; set; }
    public string LatestClientVersion { get; set; } = "1.8.3";
    public string UpdateMessage => "客户端版本过旧，请更新客户端后再登录。";
    [Range(10, 10000)] public int IpRequestsPerMinute { get; set; } = 600;
    [Range(1, 1000)] public int MaxConcurrentRequests { get; set; } = 64;
    [Range(1, 1000)] public int AccountBurst { get; set; } = 80;
    [Range(1, 1000)] public int AccountTokensPerTenSeconds { get; set; } = 40;
}
