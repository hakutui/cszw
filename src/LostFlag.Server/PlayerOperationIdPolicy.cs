namespace LostFlag.Server;

internal static class PlayerOperationIdPolicy
{
    public const int MaxLength = 128;

    public static bool IsValid(string? value) =>
        value is { Length: > 0 and <= MaxLength } && value.All(IsAllowedCharacter);

    private static bool IsAllowedCharacter(char value) =>
        value is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or
            '.' or '_' or ':' or '-';
}
