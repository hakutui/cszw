using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

internal static class TreasureOpenRewardContractAssertions
{
    public static void AssertNativePairing(JsonObject response, TreasureDefinition definition)
    {
        var contents = definition.Contents.ToDictionary(element => element.Id);
        var items = response["reward_treasure_element_ids"]!.AsArray()
            .Select(node => new NativeItem(contents[int.Parse(node!.GetValue<string>(), CultureInfo.InvariantCulture)]))
            .ToArray();
        var rewards = response["rewards"]!.AsArray().Select(node => node!.AsObject()).ToArray();

        // AnalyzeTreasureOpenResponse selects the first item with the same element id.
        // Direct rows need an empty assortmentData; group rows need an empty group list
        // or the same original_uq as its first row (native lambdas 66_6, 66_7, 66_9).
        foreach (var reward in rewards)
        {
            Assert.Equal(0, Number(reward, "is_hidden"));
            var matches = items.Where(item => item.Element.Id == Number(reward, "treasure_element_id"));
            if (Number(reward, "assortment_group_id") > 0)
            {
                var item = matches.FirstOrDefault(item => item.GroupRewards.Count == 0 ||
                    Number(item.GroupRewards[0], "original_uq") == Number(reward, "original_uq"));
                Assert.NotNull(item);
                Assert.Equal(101, item.Element.AssortmentType);
                Assert.Equal(item.Element.AssetId, Number(reward, "assortment_group_id"));
                Assert.True(Number(reward, "original_uq") > 0);
                item.GroupRewards.Add(reward);
            }
            else
            {
                var item = matches.FirstOrDefault(item => item.DirectReward is null);
                Assert.NotNull(item);
                Assert.NotEqual(101, item.Element.AssortmentType);
                item.DirectReward = reward;
            }
        }

        var displayedRewards = new List<JsonObject>();
        foreach (var item in items)
        {
            // InitializeItemIcon uses groupRewards.DefaultIfEmpty(assortmentData),
            // then dereferences each result while sorting by assortment_id (25_7).
            var paired = item.GroupRewards.DefaultIfEmpty(item.DirectReward!).ToArray();
            Assert.All(paired, reward => Assert.NotNull(reward));
            Assert.Equal(item.Element.Payouts.Count, paired.Length);
            Assert.Equal(
                item.Element.Payouts.Select(grant => (grant.AssortmentType, grant.AssetId, grant.Delta)).Order(),
                paired.Select(reward => ((int)Number(reward, "any_type"), Number(reward, "any_id"),
                    Number(reward, "any_num"))).Order());
            Assert.Equal(item.Element.RewardRows.Select(reward => reward.AssortmentId).Order(),
                paired.Select(reward => checked((int)Number(reward, "assortment_id"))).Order());
            displayedRewards.AddRange(paired);
        }

        // The native window groups icons by asset and sums any_num/added_num (25_5).
        // Pairing every draw must neither lose nor duplicate the actual asset grant.
        var expected = items.SelectMany(item => item.Element.Payouts)
            .GroupBy(grant => (grant.AssortmentType, grant.AssetId))
            .Select(group => (group.Key, group.Sum(grant => grant.Delta))).Order().ToArray();
        var displayed = displayedRewards.GroupBy(reward =>
                ((int)Number(reward, "any_type"), Number(reward, "any_id")))
            .Select(group => (group.Key, group.Sum(reward => Number(reward, "any_num")))).Order().ToArray();
        Assert.Equal(expected, displayed);
        Assert.All(rewards, reward => Assert.Equal(Number(reward, "any_num"), Number(reward, "added_num")));
    }

    private static long Number(JsonObject row, string key) =>
        long.Parse(row[key]!.GetValue<string>(), CultureInfo.InvariantCulture);

    private sealed class NativeItem(TreasureElement element)
    {
        public TreasureElement Element { get; } = element;
        public JsonObject? DirectReward { get; set; }
        public List<JsonObject> GroupRewards { get; } = new();
    }
}
