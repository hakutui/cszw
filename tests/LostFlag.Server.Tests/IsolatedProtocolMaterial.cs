using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace LostFlag.Server.Tests;

internal static class IsolatedProtocolMaterial
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Never load deployment secrets into the test suite.
        Environment.SetEnvironmentVariable("CSZW_PROTOCOL_KEY", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
    }
}
