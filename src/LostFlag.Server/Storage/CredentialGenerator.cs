using System.Security.Cryptography;

namespace LostFlag.Server.Storage;

internal static class CredentialGenerator
{
    public static string CryptoKey()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
    }

    public static string AccessToken()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public static string SessionId()
    {
        return Guid.NewGuid().ToString("N");
    }
}
