using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ActivityRewardPolicyTests
{
    [Fact]
    public void AllNativeRaidShelvesScaleFiniteStocksAndNormalizeTicketsWithoutChangingEconomics()
    {
        using var source = Read("LostFlag.RaidWikiShops");
        var originals = JsonSerializer.Deserialize<SpecializedGameplayShopOffer[]>(
            source.RootElement.GetProperty("offers").GetRawText(), JsonOptions)!;
        var catalog = new SpecializedGameplayShopCatalog();
        var tickets = 0;
        foreach (var original in originals)
        {
            var expected = original with { Limit = checked(original.Limit * 10) };
            if (IsSourceTicket(original.RewardType, original.EquipmentId))
            {
                expected = expected with { EquipmentId = 5000001, Label = "通用招募券" };
                tickets++;
            }
            Assert.True(catalog.TryGet(original.ShopItemId, out var actual));
            Assert.Equal(expected, actual);
            Assert.Equal(expected.Limit.ToString(), actual.ToNativeItem()["limit_count"]!.ToString());
            Assert.Equal(expected.EquipmentId.ToString(), actual.ToNativeItem()["sale_any_id"]!.ToString());
        }
        Assert.Equal(648, originals.Length);
        Assert.Equal(17, tickets);
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public void AllTotalWarOffersKeepTheirIdentityAndRulesExceptRequestedLimitsAndTickets()
    {
        using var source = Read("LostFlag.TotalWarWikiShops");
        var originals = JsonSerializer.Deserialize<SpecializedGameplayShopOffer[]>(
            source.RootElement.GetProperty("offers").GetRawText(), JsonOptions)!;
        var catalog = new SpecializedGameplayShopCatalog();
        var materials = 0;
        var tickets = 0;
        foreach (var original in originals)
        {
            var expected = original;
            if (original.RewardType == 2201 && original.Limit > 0 &&
                original.EquipmentId is 4000803 or 4000903 or 4001003 or 4001603)
            {
                expected = expected with { Limit = original.Limit * 10 };
                materials++;
            }
            if (IsSourceTicket(original.RewardType, original.EquipmentId))
            {
                expected = expected with { EquipmentId = 5000001, Label = "通用招募券" };
                tickets++;
            }
            Assert.True(catalog.TryGet(original.ShopItemId, out var actual));
            Assert.Equal(expected, actual);
            Assert.Equal(expected.Limit.ToString(), actual.ToNativeItem()["limit_count"]!.ToString());
            Assert.Equal(expected.EquipmentId.ToString(), actual.ToNativeItem()["sale_any_id"]!.ToString());
        }
        Assert.Equal(478, originals.Length);
        Assert.Equal(113, materials);
        Assert.Equal(15, tickets);
        foreach (var period in Enumerable.Range(1, 5))
            Assert.Equal(3, catalog.ForTotalWar(period).Count(o => o.EquipmentId == 5000001));
    }

    [Theory]
    [InlineData("LostFlag.LaunchEventMissions", 20)]
    [InlineData("LostFlag.FollowupEventMissions", 225)]
    public void EveryOrdinaryActivityMissionKeepsItsStructureAndRewardQuantity(string resource, int count)
    {
        using var source = Read(resource);
        var catalog = LaunchEventMissionCatalog.Load();
        var converted = 0;
        foreach (var node in source.RootElement.GetProperty("missions").EnumerateArray())
        {
            var original = JsonSerializer.Deserialize<LaunchEventMission>(node.GetRawText(), JsonOptions)!;
            Assert.True(catalog.TryGet(original.MissionId, out var actual));
            var expected = original with { Rewards = Convert(original.Rewards, ref converted) };
            Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
        }
        Assert.Equal(count, converted);
    }

    [Fact]
    public void SpecializedMissionsConvertAllFiveTotalWarsAndRaidWhileKeepingOtherRewards()
    {
        using var source = Read("LostFlag.SpecializedMissions");
        var catalog = SpecializedGameplayMissionCatalog.Load();
        var converted = 0;
        using var raidSource = Read("LostFlag.RaidEventMissions");
        var originals = source.RootElement.GetProperty("missions").EnumerateArray()
            .Select(node => JsonSerializer.Deserialize<SpecializedGameplayMission>(node.GetRawText(), JsonOptions)!)
            .Where(mission => mission.Mode != LostFlag.Server.Configuration.GameplayMode.Raid)
            .Concat(raidSource.RootElement.GetProperty("missions").EnumerateArray()
                .Select(node => JsonSerializer.Deserialize<SpecializedGameplayMission>(node.GetRawText(), JsonOptions)!));
        foreach (var original in originals)
        {
            Assert.True(catalog.TryGet(original.MissionId, out var actual));
            var expected = original with { Rewards = Convert(original.Rewards, ref converted) };
            Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
        }
        Assert.Equal(31, converted);
        foreach (var period in Enumerable.Range(1, 5))
            Assert.Equal(5, catalog.Missions.Where(m => m.Mode == LostFlag.Server.Configuration.GameplayMode.TotalWar &&
                m.TotalWarId == period).SelectMany(m => m.Rewards).Count(r => r.AnyId == 5000001));
    }

    [Theory]
    [InlineData(2201, 5000001)]
    [InlineData(2201, 5000002)]
    [InlineData(2201, 5000003)]
    [InlineData(2201, 5000999)]
    [InlineData(2202, 5000139)]
    [InlineData(2501, 5000139)]
    public void SpecialTicketsAndOtherAssetTypesRemainUnchanged(int anyType, long anyId)
    {
        var original = new LaunchMissionReward(anyType, anyId, 10);
        Assert.Same(original, ActivityRecruitmentTicketPolicy.Normalize(original));
    }

    private static bool IsSourceTicket(int type, long id) => type == 2201 && id is >= 5000004 and < 6000000;
    private static LaunchMissionReward[] Convert(IReadOnlyList<LaunchMissionReward> rewards, ref int converted)
    {
        converted += rewards.Count(r => IsSourceTicket(r.AnyType, r.AnyId));
        return rewards.Select(r => IsSourceTicket(r.AnyType, r.AnyId) ? r with { AnyId = 5000001 } : r).ToArray();
    }

    private static JsonDocument Read(string name) => JsonDocument.Parse(
        typeof(LaunchEventMissionCatalog).Assembly.GetManifestResourceStream(name)!);
}
