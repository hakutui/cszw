namespace LostFlag.Server.Protocol;

public sealed class ProtocolException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    // Static validation rule only; never attach request values or credentials.
    public string? DiagnosticRule { get; init; }

    public ProtocolErrorResponseContext? ErrorResponseContext { get; private set; }

    public void SetErrorResponseContext(ProtocolErrorResponseContext context)
    {
        ErrorResponseContext ??= context;
    }
}

public sealed record ProtocolErrorResponseContext(
    ProtocolHeader Header,
    string EncryptionKey);
