using LostFlag.Server.Application;
using LostFlag.Server.Resources;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NativeSkillEffectsRefreshTests
{
    private const string ApprovedHash = "4310bf60b3599db6e359b58bcf2888f934e71ea567dcf0f18473e4aed8098b4c633b02df0ea315102b358e98c1a6154bffcc6b6eea36665503bcd7654773360b";
    private static readonly NativeCombatDependencySourcePackage Source = new(
        "skill_effects", "Master/skill_effects_57402.pack", "57402",
        "a8b5d61fec5085090b1cf8f0441d256c1566386afb6d5cd1d7d0612a514e5f8365d96e561937db97913b8f991160e0ed660f6990bdaa7209d4bb16aa18672b82", 3870222);

    [Theory]
    [InlineData("2026092801")]
    [InlineData("2026100803")]
    public void BothPublishedAndRefreshVersionsRequireTheSameApprovedBytes(string version)
    {
        Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(Source, Package(version: version), out var hash));
        Assert.Equal(ApprovedHash, hash);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("version")]
    [InlineData("path")]
    [InlineData("hash")]
    [InlineData("size")]
    public void RefreshRejectsEachIndependentIdentityOrByteDrift(string drift)
    {
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(Source, Package(drift), out _));
    }

    private static ResourcePackage Package(string? drift = null, string version = "2026100803") => new()
    {
        FileName = drift == "name" ? "passive_skills" : "skill_effects",
        PackageVersion = drift == "version" ? "2026092802" : version,
        RemotePath = drift == "path" ? "Master/other.pack" : $"Master/skill_effects_{version}.pack",
        FilePath = "Master", StoragePath = $"skill_effects_{version}.pack",
        FileHash = drift == "hash" ? new string('0', 128) : ApprovedHash,
        FileSize = drift == "size" ? 2424079 : 2424078,
        PackageType = "1", PackageId = "0"
    };
}
