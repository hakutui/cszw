using System.Security.Cryptography;
using System.Text;

namespace LostFlag.Server.Protocol;

/// <summary>A deployment supplies its own message cipher via dependency injection.</summary>
public interface IGameMessageCipher
{
    string Encrypt(ReadOnlySpan<byte> payload, string key);
    string Decrypt(string message, string key);
}

public sealed class ProtocolCrypto(IGameMessageCipher? cipher = null)
{
    public static string FixedKey { get; } = ProtocolMaterial.Read("CSZW_PROTOCOL_KEY");

    private IGameMessageCipher Cipher => cipher ??
        throw new InvalidOperationException("No IGameMessageCipher has been registered.");

    public string Encrypt(string plaintext, string key) =>
        Cipher.Encrypt(Encoding.UTF8.GetBytes(plaintext), key);

    internal string Encrypt(ReadOnlySpan<byte> plaintext, string key) =>
        Cipher.Encrypt(plaintext, key);

    public string Decrypt(string ciphertext, string key) =>
        Cipher.Decrypt(ciphertext, key);

    public string ComputeHash(string value)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    public bool IsValidHash(string value, string suppliedHash)
    {
        if (string.IsNullOrWhiteSpace(suppliedHash))
        {
            return false;
        }

        return string.Equals(
            ComputeHash(value),
            suppliedHash.Trim(),
            StringComparison.OrdinalIgnoreCase);
    }
}
