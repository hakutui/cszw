namespace LostFlag.Server.Diagnostics;

// Player identity is supplied by the verified game session, not the report body.
public sealed record AuthenticatedClientDiagnostic(long UserId, string Kind, string Exception, string[] Frames,
    string Log = "")
{
    public const int MaximumLogCharacters = 32768;

    public bool IsValid() => UserId > 0 && (Kind is "error" or "device") &&
        Exception is { Length: <= 160 } && (Exception.Length == 0 || Identifier(Exception)) &&
        Frames is { Length: <= 16 } && Frames.All(frame => frame is { Length: > 0 and <= 160 } && Identifier(frame)) &&
        (Kind != "device" || Exception.Length == 0 && Frames.Length == 0) &&
        Log is { Length: <= MaximumLogCharacters } && SafeLog(Log);

    private static bool Identifier(string value) => value.All(character =>
        char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '+' or '`' or '<' or '>');

    private static bool SafeLog(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (char.IsControl(character) && character is not ('\n' or '\r' or '\t'))
                return false;
            if (char.IsHighSurrogate(character))
            {
                if (++index >= value.Length || !char.IsLowSurrogate(value[index]))
                    return false;
            }
            else if (char.IsLowSurrogate(character))
                return false;
        }
        return !value.Contains("password", StringComparison.OrdinalIgnoreCase) &&
        !value.Contains("access_token", StringComparison.OrdinalIgnoreCase) &&
        !value.Contains("authorization", StringComparison.OrdinalIgnoreCase) &&
        !value.Contains("cookie", StringComparison.OrdinalIgnoreCase);
    }
}
