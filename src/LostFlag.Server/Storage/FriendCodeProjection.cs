namespace LostFlag.Server.Storage;

internal static class FriendCodeProjection
{
    // FriendView in the shipped client accepts exactly 14 ASCII letters/digits.
    public static string FromAlias(string aliasId)
    {
        if (aliasId.Length is >= 2 and < 14 && aliasId[0] == 'L' &&
            aliasId[1] is >= '1' and <= '9' && IsDigits(aliasId.AsSpan(1)))
        {
            return "L" + aliasId[1..].PadLeft(13, '0');
        }

        return aliasId;
    }

    public static string ToLegacyAlias(string friendCode)
    {
        if (friendCode.Length == 14 && friendCode[0] == 'L' &&
            friendCode[1] == '0' && IsDigits(friendCode.AsSpan(1)))
        {
            var digits = friendCode[1..].TrimStart('0');
            if (digits.Length > 0)
            {
                return "L" + digits;
            }
        }

        return friendCode;
    }

    private static bool IsDigits(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if (character is < '0' or > '9') return false;
        }

        return true;
    }
}
