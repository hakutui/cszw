using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class HomeCustomizationProtocolProjectionTests
{
    [Fact]
    public void PublicAlphaSelectionsAndAllEntitlementsAreProjected()
    {
        var player = CreatePlayer() with
        {
            HomeBackgroundId = 16000117,
            HomeBgmId = 17000001,
            HomeBackgroundEntitlementItemIds = HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
            HomeBgmEntitlementItemIds = HomeCustomizationOptions.PublicAlphaBgmItemIds
        };

        var setting = PlayerProtocolProjection.BuildUserHomeSetting(player);
        Assert.Equal("16000117", setting["background_id"]!.GetValue<string>());
        Assert.Equal("17000001", setting["bgm_id"]!.GetValue<string>());

        var itemIds = PlayerProtocolProjection.BuildHomeCustomizationUserItems(player)
            .Select(item => item!["item_id"]!.GetValue<string>())
            .ToArray();
        Assert.Equal(
            HomeCustomizationOptions.PublicAlphaBackgroundItemCount +
            HomeCustomizationOptions.PublicAlphaBgmItemCount,
            itemIds.Length);
        Assert.Contains("16000001", itemIds);
        Assert.Contains("16000117", itemIds);
        Assert.Contains("17000001", itemIds);
        Assert.Contains("17000120", itemIds);
        Assert.DoesNotContain("17000002", itemIds);
    }

    [Fact]
    public void VerifiedSelectionsStillRequireTheirMatchingEntitlement()
    {
        var player = CreatePlayer() with
        {
            HomeBackgroundId = HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId,
            HomeBgmId = HomeCustomizationOptions.VerifiedCompatibilityBgmItemId
        };

        var withoutEntitlements = PlayerProtocolProjection.BuildUserHomeSetting(player);
        Assert.Equal("0", withoutEntitlements["background_id"]!.GetValue<string>());
        Assert.Equal("0", withoutEntitlements["bgm_id"]!.GetValue<string>());

        var entitled = player with
        {
            HomeBackgroundEntitlementItemIds =
                [HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId],
            HomeBgmEntitlementItemIds =
                [HomeCustomizationOptions.VerifiedCompatibilityBgmItemId]
        };
        var projected = PlayerProtocolProjection.BuildUserHomeSetting(entitled);
        Assert.Equal("16000001", projected["background_id"]!.GetValue<string>());
        Assert.Equal("17000003", projected["bgm_id"]!.GetValue<string>());
    }

    [Fact]
    public void StaleSelectionsFallBackToFixedDefaultsWhenThoseDefaultsAreGranted()
    {
        var player = CreatePlayer() with
        {
            HomeBackgroundId = 16000118,
            HomeBgmId = 17000002,
            HomeBackgroundEntitlementItemIds = [16000001, 16000117],
            HomeBgmEntitlementItemIds = [17000001, 17000003, 17000120],
            AllowLegacyHomeBgmSelectionReadThrough = true
        };

        var setting = PlayerProtocolProjection.BuildUserHomeSetting(player);
        Assert.Equal("16000001", setting["background_id"]!.GetValue<string>());
        Assert.Equal("17000003", setting["bgm_id"]!.GetValue<string>());
    }

    [Fact]
    public void OrdinaryInventoryAndHomeEntitlementsMergeWithoutDuplicateRows()
    {
        var player = CreatePlayer() with
        {
            HomeBackgroundEntitlementItemIds =
                [HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId],
            HomeBgmEntitlementItemIds =
                [HomeCustomizationOptions.VerifiedCompatibilityBgmItemId]
        };
        var assets = new PlayerAssetBalances(
            24,
            5000,
            50,
            [
                new PlayerAssetItemBalance(
                    HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId,
                    4),
                new PlayerAssetItemBalance(
                    FirstNormalStageSettlementPolicy.FourSurvivorsMissionRewardItemId,
                    5)
            ]);

        var items = PlayerProtocolProjection.BuildUserItems(player, assets)
            .Select(item => item!.AsObject())
            .ToArray();

        Assert.Equal(3, items.Length);
        Assert.Equal(3, items.Select(item => item["item_id"]!.GetValue<string>()).Distinct().Count());
        Assert.Equal(
            new[]
            {
                ("16000001", "4"),
                ("17000003", "1"),
                ("30000006", "5")
            },
            items.Select(item => (
                item["item_id"]!.GetValue<string>(),
                item["item_num"]!.GetValue<string>())));
    }

    private static PlayerRecord CreatePlayer() =>
        new(
            12,
            "device",
            "L12",
            "Local Player",
            "crypto-key",
            "access-token",
            "session-id",
            true,
            1,
            DateTimeOffset.UtcNow,
            72,
            true,
            []);
}
