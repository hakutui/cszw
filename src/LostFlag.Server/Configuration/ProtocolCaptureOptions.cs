namespace LostFlag.Server.Configuration;

public sealed class ProtocolCaptureOptions
{
    public const string SectionName = "Protocol";

    public bool EnableDecryptedResponseCapture { get; init; }

    public string DecryptedResponseCaptureDirectory { get; init; } = string.Empty;

    public string[] DecryptedResponseCapturePaths { get; init; } = [];

    public long[] DecryptedResponseCaptureUserIds { get; init; } = [];

    public int MaxFilesPerPath { get; init; } = 20;

    public int MaxBodyBytes { get; init; } = 4_000_000;
}
