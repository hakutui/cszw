namespace LostFlag.Server.Protocol;

internal static class ProtocolMaterial
{
    internal static string Read(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Missing or invalid protocol material: {name}.");
        return value;
    }
}
