using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace LostFlag.Server.Tests;

// In-memory test double. Only messages created in this process can be read.
internal sealed class TestMessageCipher : IGameMessageCipher
{
    internal static readonly TestMessageCipher Instance = new();
    private readonly ConcurrentDictionary<string, (string Key, string Text)> messages = new();

    internal static void Register(IWebHostBuilder builder) =>
        builder.ConfigureServices(services => services.AddSingleton<IGameMessageCipher>(Instance));

    public string Encrypt(ReadOnlySpan<byte> payload, string key)
    {
        var text = Encoding.UTF8.GetString(payload);
        var id = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), payload));
        messages[id] = (key, text);
        return id;
    }

    public string Decrypt(string message, string key) =>
        messages.TryGetValue(message, out var value) && value.Key == key
            ? value.Text
            : throw new ProtocolException("invalid_ciphertext", "Unknown fixture message.");
}
