using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class HomeCustomizationOptionsTests
{
    [Fact]
    public void PublicAlphaCatalogContainsTheClosedBackgroundAndBgmDirectories()
    {
        var backgrounds = HomeCustomizationOptions.PublicAlphaBackgroundItemIds;
        var bgms = HomeCustomizationOptions.PublicAlphaBgmItemIds;

        Assert.Equal(HomeCustomizationOptions.PublicAlphaBackgroundItemCount, backgrounds.Count);
        Assert.Equal(HomeCustomizationOptions.FirstPublicAlphaBackgroundItemId, backgrounds.First());
        Assert.Equal(HomeCustomizationOptions.LastPublicAlphaBackgroundItemId, backgrounds.Last());
        Assert.Equal(HomeCustomizationOptions.PublicAlphaBgmItemCount, bgms.Count);
        Assert.Equal(HomeCustomizationOptions.FirstPublicAlphaBgmItemId, bgms.First());
        Assert.Equal(HomeCustomizationOptions.LastPublicAlphaBgmItemId, bgms.Last());
        Assert.DoesNotContain(17000002, bgms);
        Assert.All(
            backgrounds,
            itemId => Assert.True(HomeCustomizationOptions.IsVerifiedBackgroundItemId(itemId)));
        Assert.All(
            bgms,
            itemId => Assert.True(HomeCustomizationOptions.IsVerifiedBgmItemId(itemId)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16000118)]
    [InlineData(17000002)]
    [InlineData(17000121)]
    public void UnknownItemsFailClosed(int itemId)
    {
        Assert.False(HomeCustomizationOptions.TryClassifyVerifiedItemId(itemId, out _));
    }

    [Fact]
    public void InitialSeedsKeepEveryValidConfiguredItemAndFilterOnlyUnknownIds()
    {
        var options = new HomeCustomizationOptions
        {
            LocalCompatibilityInitialBackgroundItemIds = [16000117, 16000118, 16000001],
            LocalCompatibilityInitialBgmItemIds = [17000120, 17000002, 17000001, 17000003]
        };

        Assert.False(options.HasOnlyVerifiedDistinctItemIds());
        Assert.Equal(new[] { 16000001, 16000117 }, options.GetInitialBackgroundItemIds());
        Assert.Equal(new[] { 17000001, 17000003, 17000120 }, options.GetInitialBgmItemIds());
    }

    [Fact]
    public void EmptySeedsFallBackToTheCompletePublicAlphaCatalog()
    {
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
            HomeCustomizationOptions.GetSafeInitialBackgroundItemIds(null));
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBgmItemIds,
            HomeCustomizationOptions.GetSafeInitialBgmItemIds([]));
    }

    [Fact]
    public void DuplicateVerifiedIdsAreRejectedByHostValidation()
    {
        var options = new HomeCustomizationOptions
        {
            LocalCompatibilityInitialBackgroundItemIds = [16000001, 16000001],
            LocalCompatibilityInitialBgmItemIds = [17000001, 17000001]
        };

        Assert.False(options.HasOnlyVerifiedDistinctItemIds());
    }

    [Fact]
    public void InvalidSelectionsFallBackToFixedDefaultsInsteadOfTheFirstGrantedItem()
    {
        Assert.Equal(
            HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId,
            HomeCustomizationOptions.ResolveClientBackgroundSelectionItemId(
                16000118,
                [16000001, 16000117]));
        Assert.Equal(
            HomeCustomizationOptions.VerifiedCompatibilityBgmItemId,
            HomeCustomizationOptions.ResolveClientBgmSelectionItemId(
                17000002,
                [17000001, 17000003, 17000120]));
        Assert.Equal(
            17000001,
            HomeCustomizationOptions.ResolveClientBgmSelectionItemId(
                17000001,
                [17000001, 17000003]));
    }
}
