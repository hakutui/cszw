using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Protocol;

public enum ProtocolKeyMode
{
    Fixed,
    FixedAccount,
    Account,
    FixedSession,
    Session,
    FixedOrSession
}

public sealed class ProtocolHeader
{
    [JsonPropertyName("app_version")]
    public string AppVersion { get; init; } = string.Empty;

    [JsonPropertyName("npc_rescue_version")]
    public string NpcRescueVersion { get; init; } = string.Empty;

    [JsonPropertyName("res_version")]
    public string ResourceVersion { get; init; } = string.Empty;

    [JsonPropertyName("user_id")]
    public string UserId { get; init; } = string.Empty;

    [JsonPropertyName("access_token")]
    public string AccessToken { get; init; } = string.Empty;

    [JsonPropertyName("device_type")]
    public string DeviceType { get; init; } = string.Empty;

    [JsonPropertyName("session_id")]
    public string SessionId { get; init; } = string.Empty;

    [JsonPropertyName("crypto_key")]
    public string CryptoKey { get; init; } = string.Empty;

    [JsonPropertyName("hash")]
    public string Hash { get; init; } = string.Empty;
}

public sealed record ProtocolRequest(
    ProtocolHeader Header,
    JsonObject Body,
    bool IsEncrypted,
    string EncryptionKey,
    PlayerRecord? Player)
{
    public string RequestPath { get; init; } = string.Empty;
    public int ClientVersion { get; init; }

    public string? OperationId { get; init; }

    /// <summary>
    /// The exact plaintext returned by protocol decryption. It is retained
    /// separately from <see cref="Body"/> so diagnostics do not need to
    /// reserialize the parsed JSON object.
    /// </summary>
    public string? DecryptedBody { get; init; }
}

public sealed record FlowResponse(JsonObject Body, PlayerRecord? Player = null);
