using System.Reflection;
using LostFlag.Server.Resources;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PoolShopPreviewApprovalTests
{
    [Theory]
    [InlineData("none", true)]
    [InlineData("version", false)]
    [InlineData("size", false)]
    [InlineData("hash", false)]
    [InlineData("path", false)]
    [InlineData("directory", false)]
    [InlineData("type", false)]
    [InlineData("id", false)]
    public void OnlyExactRescuePreviewIsAccepted(string change, bool approved)
    {
        var package = new ResourcePackage
        {
            FileName = "shop_pr_prizes", FilePath = change == "directory" ? "Other" : "Master",
            PackageType = change == "type" ? "2" : "1", PackageId = change == "id" ? "1" : "0",
            PackageVersion = change == "version" ? "202611120202" : "202611120201",
            FileSize = change == "size" ? 73487 : 73486,
            RemotePath = change == "path" ? "Master/shop_pr_prizes_202611120202.pack" : "Master/shop_pr_prizes_202611120201.pack",
            FileHash = change == "hash" ? new string('0', 128) : "18d91806674e061b7354bb4bdeaef971db254e17aacde46b32e708ffb4f5e45666b8b2ceb4c2c8048d92f1e61f6d2e014b80ccf7f58e1a99527ea6b91c053ebe"
        };
        var method = typeof(ResourceCatalog).GetMethod("IsApprovedFollowupShopPreview", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(approved, (bool)method.Invoke(null, new object[] { package })!);
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("version", false)]
    [InlineData("size", false)]
    [InlineData("hash", false)]
    [InlineData("path", false)]
    [InlineData("type", false)]
    [InlineData("id", false)]
    public void OnlyExactTubeJadePreviewIsAccepted(string change, bool approved)
    {
        var package = new ResourcePackage
        {
            FileName = "shop_pr_prizes", FilePath = "Master", PackageType = change == "type" ? "2" : "1",
            PackageId = change == "id" ? "1" : "0",
            PackageVersion = change == "version" ? "202610300002" : "202610300001",
            FileSize = change == "size" ? 73487 : 73486,
            RemotePath = change == "path" ? "Master/shop_pr_prizes_202610300002.pack" : "Master/shop_pr_prizes_202610300001.pack",
            FileHash = change == "hash" ? new string('0',128) : "31c662d545df654bc3da45c5cba89c886048d6b9b1d203f32c40dc079c78d728971f2c0e581ae9e8ffd455ef973a4752e65cf0b67c06bf99080e80f2f431090d"
        };
        var method = typeof(ResourceCatalog).GetMethod("IsApprovedFollowupShopPreview", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(approved, (bool)method.Invoke(null, new object[] {package})!);
    }
    [Theory]
    [InlineData("none", true)]
    [InlineData("version", false)]
    [InlineData("size", false)]
    [InlineData("hash", false)]
    [InlineData("path", false)]
    [InlineData("type", false)]
    [InlineData("id", false)]
    public void OnlyExactAllShardPreviewIsAccepted(string change, bool approved)
    {
        var package = new ResourcePackage
        {
            FileName = "shop_pr_prizes", FilePath = "Master", PackageType = change == "type" ? "2" : "1",
            PackageId = change == "id" ? "1" : "0",
            PackageVersion = change == "version" ? "202610220003" : "202610220002",
            FileSize = change == "size" ? 71695 : 71694,
            RemotePath = change == "path" ? "Master/shop_pr_prizes_202610220003.pack" : "Master/shop_pr_prizes_202610220002.pack",
            FileHash = change == "hash" ? new string('0',128) : "39eb73a1ce6af73f335c9664f39224912623cb4e7b16fcf983001064a7308e76762be3f56299a9e1834f0b6e65a5c905643b305c8564d361219b86c372b414a5"
        };
        var method = typeof(ResourceCatalog).GetMethod("IsApprovedFollowupShopPreview", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(approved, (bool)method.Invoke(null, new object[] {package})!);
    }
    [Theory]
    [InlineData("none", true)]
    [InlineData("version", false)]
    [InlineData("size", false)]
    [InlineData("hash", false)]
    [InlineData("path", false)]
    [InlineData("type", false)]
    [InlineData("id", false)]
    public void OnlyExactRuinShardPreviewIsAccepted(string change, bool approved)
    {
        var package = new ResourcePackage
        {
            FileName = "shop_pr_prizes", FilePath = "Master", PackageType = change == "type" ? "2" : "1",
            PackageId = change == "id" ? "1" : "0",
            PackageVersion = change == "version" ? "202610210002" : "202610210001",
            FileSize = change == "size" ? 61967 : 61966,
            RemotePath = change == "path" ? "Master/shop_pr_prizes_202610210002.pack" : "Master/shop_pr_prizes_202610210001.pack",
            FileHash = change == "hash" ? new string('0',128) : "9bc269bdc07323a62786121ccb7f9c7464ce879fad1696ec5da4642510deec94579238c14c6f5120b6911b2a32ad5a88521f2a51982dfa8ecad7bf724893144f"
        };
        var method = typeof(ResourceCatalog).GetMethod("IsApprovedFollowupShopPreview", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(approved, (bool)method.Invoke(null, new object[] {package})!);
    }
    [Theory]
    [InlineData("none", true)]
    [InlineData("version", false)]
    [InlineData("size", false)]
    [InlineData("hash", false)]
    [InlineData("path", false)]
    public void OnlyExactApprovedPreviewIsAccepted(string change, bool approved)
    {
        var package = new ResourcePackage
        {
            FileName = "shop_pr_prizes", FilePath = "Master", PackageType = "1", PackageId = "0",
            PackageVersion = change == "version" ? "202610200004" : "202610200003",
            FileSize = change == "size" ? 61455 : 61454,
            RemotePath = change == "path" ? "Master/shop_pr_prizes_202610200004.pack" : "Master/shop_pr_prizes_202610200003.pack",
            FileHash = change == "hash" ? new string('0', 128) : "0aa35326c77f3af787a2c5eb3290eda2152d86efaccfc8eb971c786971b8c474375a5e9f6fc0ac1ecf536a88696eb87311c7ce25830db22a60ab0a77b529b207"
        };
        var method = typeof(ResourceCatalog).GetMethod("IsApprovedFollowupShopPreview", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal(approved, (bool)method.Invoke(null, new object[] { package })!);
    }
}
