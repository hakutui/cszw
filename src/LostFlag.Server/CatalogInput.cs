using System.Text.Json;

namespace LostFlag.Server;

internal static class CatalogInput
{
    // Deployment-owned tables live outside the source tree.
    public static T Read<T>(string key) where T : class
    {
        if (string.IsNullOrEmpty(key) || !key.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new ArgumentException("Invalid catalog key.", nameof(key));
        var path = Path.Combine(AppContext.BaseDirectory, "Content", "Rules", key + ".json");
        if (!File.Exists(path))
            throw new InvalidDataException($"Missing deployment table: {key}.");
        return Parse<T>(File.ReadAllBytes(path));
    }

    internal static T Parse<T>(ReadOnlySpan<byte> data) where T : class =>
        JsonSerializer.Deserialize<T>(data, JsonSerializerOptions.Default) ??
        throw new InvalidDataException("Null catalog.");
}
