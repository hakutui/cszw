using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class GachaOptionsTests
{
    [Fact]
    public void NormalGachaIsFailClosedByDefault()
    {
        Assert.True(new GachaOptions().CanEnablePublishedNormalGacha());
    }

    [Fact]
    public void TutorialTupleCannotBePromotedAsANormalPool()
    {
        var fixture = CompleteLookingFixture(40001, 4000101);

        Assert.False(fixture.HasCompleteEvidenceTuple());
    }

    [Fact]
    public void HistoricalTupleAloneCannotEnableTheAlphaPublication()
    {
        var options = new GachaOptions
        {
            EnablePublishedNormalGacha = true,
            PublishedFixture = CompleteLookingFixture(10001, 1000101)
        };

        Assert.True(options.PublishedFixture.HasCompleteEvidenceTuple());
        Assert.False(options.CanEnablePublishedNormalGacha());
    }

    [Fact]
    public void ApprovedAlphaRevisionEnablesTheImplementedPublication()
    {
        var options = new GachaOptions
        {
            EnablePublishedNormalGacha = true,
            PublishedAlphaRevision = GachaOptions.AlphaRevision
        };

        Assert.True(options.CanEnablePublishedNormalGacha());
        Assert.True(options.IsAlphaPublicationEnabled);
    }

    [Fact]
    public void PortableRevisionPassesTheOptionsShapeGate()
    {
        var options = new GachaOptions
        {
            EnablePublishedNormalGacha = true,
            PublishedAlphaRevision = "lostflag-normal-gacha-master-57201/2018-08-01T00:00:00+09:00"
        };

        Assert.True(options.CanEnablePublishedNormalGacha());
    }

    [Theory]
    [InlineData("")]
    [InlineData("\u666e\u901a\u6c60\u7248\u672c")]
    public void MissingOrNonPortableRevisionFailsTheOptionsShapeGate(string revision)
    {
        var options = new GachaOptions
        {
            EnablePublishedNormalGacha = true,
            PublishedAlphaRevision = revision
        };

        Assert.False(options.CanEnablePublishedNormalGacha());
    }

    private static NormalGachaFixtureDefinition CompleteLookingFixture(
        int gachaId,
        int buttonId) =>
        new()
        {
            Revision = "captured-fixture-1",
            GachaId = gachaId,
            GachaButtonId = buttonId,
            CostAnyType = 2201,
            CostAnyId = 1,
            CostAmount = 1,
            CapturedTopResponseFixture = "evidence/gacha/top.json",
            CapturedPlayRequestFixture = "evidence/gacha/play-request.json",
            CapturedPlayResponseFixture = "evidence/gacha/play-response.json",
            ResourcePackagePaths = ["Android/Gacha/example.pack"]
        };
}
