using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// Every expectation in this file was measured against the shipped snapshot
/// before it was written. Two traits of the treasure data drive most of the
/// interesting cases: element groups are one-to-one with containers (95 of
/// each), and a single group can list the same asset on several rows at
/// different amounts, so opening a container has to merge rewards while still
/// reporting one element id per draw.
/// </summary>
public sealed class RecoveredTreasureCatalogTests
{
    [Fact]
    public void SealedTreasureTicketsPayTheVerifiedTenDrawValueAndPreserveSingleDraws()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());
        var tenDraws = 0;var singleDraws = new List<int>();
        foreach (var row in catalog.Treasures)
        {
            var definition = catalog.Resolve(Number(row, "id"));
            long boundary = 0;
            foreach (var element in definition.Contents)
            {
                if (element.AssortmentType == 2201 && element.AssetId == 5000001)
                {
                    Assert.Equal(1, definition.PickNum);
                    var result = catalog.Open(definition, 1, _ => checked((int)boundary));
                    Assert.Equal(element.Id, Assert.Single(result.ElementIds));
                    Assert.Equal(new PlayerAssetMutation(2201, 5000001, element.Amount), Assert.Single(result.Rewards));
                    if (element.Amount == 10) tenDraws++;
                    else { Assert.Equal(1, element.Amount);singleDraws.Add(element.Id); }
                    TreasureOpenRewardContractAssertions.AssertNativePairing(
                        PostgresRuinInventoryMutationStore.BuildTreasureOpenResponse(result), definition);
                }
                boundary += element.Weight;
            }
        }
        Assert.Equal(62, tenDraws);
        Assert.Equal(new[] { 293101002, 293102002 }, singleDraws.Order());
    }

    [Fact]
    public void LoadsEveryRecoveredTableAndPassesValidation()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());

        Assert.Equal(95, catalog.Treasures.Count);

        var elementRows = 0;
        foreach (var row in catalog.Treasures)
        {
            var treasureId = Number(row, "id");
            Assert.True(catalog.HasTreasure(treasureId));
            var definition = catalog.Resolve(treasureId);
            Assert.Equal(treasureId, definition.Id);
            Assert.Equal(treasureId, definition.ElementGroupId);
            Assert.Contains(definition.PickNum, new[] { 1, 4 });
            Assert.Equal(100001, definition.ImportanceGroupId);
            Assert.NotEmpty(definition.Contents);
            elementRows += definition.Contents.Count;
        }

        // Every element row belongs to exactly one container, so summing the
        // resolved contents has to reproduce the whole table.
        Assert.Equal(1191, elementRows);
    }

    /// <summary>
    /// Half the element rows carry element_type 101 (AssortmentTypeID.AssortmentGroup):
    /// they name a Master/assortments group instead of an asset. Expanding them is
    /// what makes those draws payable at all — an unexpanded 101 is rejected by
    /// PlayerAssetPolicy, so the open would only blow up once a player drew one.
    /// </summary>
    [Fact]
    public void ExpandsEveryAssortmentGroupElementIntoPayableAssets()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());

        var indirect = 0;
        var direct = 0;
        var payouts = 0;
        var assortmentTypes = new SortedSet<int>();
        foreach (var row in catalog.Treasures)
        {
            foreach (var element in catalog.Resolve(Number(row, "id")).Contents)
            {
                Assert.NotEmpty(element.Payouts);
                foreach (var payout in element.Payouts)
                {
                    // One expansion has to be enough, and every result has to be
                    // an asset kind the player store accepts.
                    Assert.NotEqual(101, payout.AssortmentType);
                    Assert.NotEqual(102, payout.AssortmentType);
                    Assert.True(payout.Delta > 0);
                    assortmentTypes.Add(payout.AssortmentType);
                    payouts++;
                }

                if (element.AssortmentType == 101)
                {
                    Assert.InRange(element.Payouts.Count, 2, 3);
                    indirect++;
                }
                else
                {
                    Assert.Equal(
                        new PlayerAssetMutation(
                            element.AssortmentType,
                            element.AssetId,
                            element.Amount),
                        Assert.Single(element.Payouts));
                    direct++;
                }
            }
        }

        Assert.Equal(594, indirect);
        Assert.Equal(597, direct);
        Assert.Equal(2159, payouts);
        Assert.Equal([2201, 2501, 2601, 2602], assortmentTypes);
    }

    [Fact]
    public void ConstructsFromTheContentRootTheWayProductionDoes()
    {
        var catalog = new RecoveredTreasureCatalog(
            new TestWebHostEnvironment(ServerContentRoot));

        Assert.Equal(95, catalog.Treasures.Count);
        Assert.False(string.IsNullOrWhiteSpace(catalog.Resolve(100001).Name));
        Assert.Equal(4, catalog.Resolve(100001).PickNum);
    }

    [Fact]
    public void ResolvesTheFourDrawContainerAndItsWeightedContents()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());
        var definition = catalog.Resolve(100001);

        Assert.False(string.IsNullOrWhiteSpace(definition.Name));
        Assert.Equal(100001, definition.ElementGroupId);
        Assert.Equal(4, definition.PickNum);
        Assert.Equal(100001, definition.ImportanceGroupId);
        Assert.Equal(0, definition.Rarity);
        Assert.Equal(36, definition.Contents.Count);
        Assert.Equal(6281L, definition.Contents.Sum(element => element.Weight));

        // Rows 1 and 25 are AssortmentGroup indirections: the Master row names a
        // group, and the group's rows are what the draw actually pays out.
        AssertElement(
            definition.Contents[0], 100001001, 101, 80001L, 1L, 1300L, 1,
            new PlayerAssetMutation(2201, 24000001L, 1L),
            new PlayerAssetMutation(2201, 21000002L, 10L));
        AssertElement(
            definition.Contents[24], 100001025, 101, 80025L, 1L, 2500L, 1,
            new PlayerAssetMutation(2201, 24000001L, 1L),
            new PlayerAssetMutation(2201, 3000004L, 3L));

        // The last three rows all award the same asset at different amounts —
        // this is what forces Open to merge. A direct row pays out itself.
        var tail = definition.Contents.TakeLast(3).ToArray();
        AssertElement(
            tail[0], 100001034, 2201, 24000001L, 5L, 200L, 2,
            new PlayerAssetMutation(2201, 24000001L, 5L));
        AssertElement(
            tail[1], 100001035, 2201, 24000001L, 8L, 80L, 2,
            new PlayerAssetMutation(2201, 24000001L, 8L));
        AssertElement(
            tail[2], 100001036, 2201, 24000001L, 20L, 20L, 3,
            new PlayerAssetMutation(2201, 24000001L, 20L));

        Assert.Equal([1, 2, 3], definition.Contents.Select(e => e.Importance).Distinct().Order());
    }

    [Fact]
    public void ResolvesTheSingleDrawContainer()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());
        var definition = catalog.Resolve(100003);

        Assert.False(string.IsNullOrWhiteSpace(definition.Name));
        Assert.Equal(1, definition.PickNum);
        Assert.Equal(10700L, definition.Contents.Sum(element => element.Weight));

        // Every row here is direct, so each pays out exactly itself.
        var expected = new (int Id, long AssetId, long Amount, long Weight, int Importance)[]
        {
            (100003001, 1000002L, 7L, 4000L, 1),
            (100003002, 1000003L, 2L, 3000L, 1),
            (100003003, 1000004L, 1L, 2000L, 2),
            (100003004, 1000007L, 1L, 800L, 2),
            (100003005, 1000005L, 1L, 600L, 3),
            (100003006, 1000006L, 2L, 300L, 3),
        };

        Assert.Equal(expected.Length, definition.Contents.Count);
        foreach (var (row, element) in expected.Zip(definition.Contents))
        {
            AssertElement(
                element, row.Id, 2201, row.AssetId, row.Amount, row.Weight, row.Importance,
                new PlayerAssetMutation(2201, row.AssetId, row.Amount));
        }
    }

    [Fact]
    public void OpensAContainerAtEveryWeightBoundary()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());
        var definition = catalog.Resolve(100003);

        // Cumulative weights: 0, 4000, 7000, 9000, 9800, 10400, total 10700.
        var boundaries = new (int Selected, int ElementId, long AssetId, long Amount)[]
        {
            (0, 100003001, 1000002L, 7L),
            (3999, 100003001, 1000002L, 7L),
            (4000, 100003002, 1000003L, 2L),
            (6999, 100003002, 1000003L, 2L),
            (7000, 100003003, 1000004L, 1L),
            (8999, 100003003, 1000004L, 1L),
            (9000, 100003004, 1000007L, 1L),
            (9799, 100003004, 1000007L, 1L),
            (9800, 100003005, 1000005L, 1L),
            (10399, 100003005, 1000005L, 1L),
            (10400, 100003006, 1000006L, 2L),
            (10699, 100003006, 1000006L, 2L),
        };

        foreach (var (selected, elementId, assetId, amount) in boundaries)
        {
            var scales = new HashSet<int>();
            var result = catalog.Open(definition, 1, scale =>
            {
                scales.Add(scale);
                return selected;
            });

            Assert.Equal([10700], scales);
            Assert.Equal([elementId], result.ElementIds);
            Assert.Equal(
                new PlayerAssetMutation(2201, assetId, amount),
                Assert.Single(result.Rewards));
        }
    }

    [Fact]
    public void MergesRepeatedDrawsIntoOneRewardPerAsset()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());
        var definition = catalog.Resolve(100003);

        var result = catalog.Open(definition, 3, _ => 0);

        // One element id per draw, duplicates included — the client renders the
        // opening animation off this list.
        Assert.Equal([100003001, 100003001, 100003001], result.ElementIds);
        Assert.Equal(
            new PlayerAssetMutation(2201, 1000002L, 21L),
            Assert.Single(result.Rewards));
        Assert.Equal(3, result.ElementRewards.Count);
        TreasureOpenRewardContractAssertions.AssertNativePairing(
            PostgresRuinInventoryMutationStore.BuildTreasureOpenResponse(result), definition);
    }

    [Fact]
    public void MergesDuplicateElementRowsThatShareAnAssetAndSortsTheRewards()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());
        var definition = catalog.Resolve(100001);

        // Rows 34/35/36 award 5/8/20 of the same asset; row 1 is an
        // AssortmentGroup whose expansion adds one more of that same asset plus
        // a second one, so the merge spans both the direct and indirect paths.
        var picks = new Queue<int>([5981, 6181, 6261, 0]);
        var result = catalog.Open(definition, 1, _ => picks.Dequeue());

        Assert.Empty(picks);
        Assert.Equal([100001034, 100001035, 100001036, 100001001], result.ElementIds);
        Assert.Equal(
            [
                new PlayerAssetMutation(2201, 21000002L, 10L),
                new PlayerAssetMutation(2201, 24000001L, 34L),
            ],
            result.Rewards);
        TreasureOpenRewardContractAssertions.AssertNativePairing(
            PostgresRuinInventoryMutationStore.BuildTreasureOpenResponse(result), definition);
    }

    [Fact]
    public void RecordedSealedTreasureDrawsRetainTheirNativeRewardAssociations()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());
        var definition = catalog.Resolve(245201);
        int[] elementIds = [245201017, 245201010, 245201001, 245201010];
        var selections = new Queue<int>(elementIds.Select(id => checked((int)definition.Contents
            .TakeWhile(element => element.Id != id).Sum(element => element.Weight))));
        var result = catalog.Open(definition, 1, _ => selections.Dequeue());

        Assert.Empty(selections);
        Assert.Equal(elementIds, result.ElementIds);
        Assert.Equal(
            [
                new PlayerAssetMutation(2201, 3000004L, 6L),
                new PlayerAssetMutation(2201, 21000002L, 10L),
                new PlayerAssetMutation(2201, 24010101L, 66L)
            ], result.Rewards);
        Assert.Equal(7, result.ElementRewards.Count);
        var repeatedGroupRows = result.ElementRewards.Where(reward => reward.ElementId == 245201010).ToArray();
        Assert.Equal([2, 2, 4, 4], repeatedGroupRows.Select(reward => reward.OriginalUq));
        Assert.All(repeatedGroupRows, reward => Assert.Equal(81010, reward.AssortmentGroupId));
        Assert.Equal([810101, 810102, 810101, 810102], repeatedGroupRows.Select(reward => reward.AssortmentId));

        var response = PostgresRuinInventoryMutationStore.BuildTreasureOpenResponse(result);
        Assert.Equal(elementIds.Select(id => id.ToString(CultureInfo.InvariantCulture)),
            response["reward_treasure_element_ids"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.All(response["rewards"]!.AsArray(), row =>
        {
            foreach (var key in new[] { "treasure_element_id", "assortment_group_id", "assortment_id", "original_uq",
                                       "any_type", "any_id", "any_num", "added_num" })
                Assert.NotEmpty(row![key]!.GetValue<string>());
        });
        TreasureOpenRewardContractAssertions.AssertNativePairing(response, definition);
    }

    [Fact]
    public void EveryAssortmentGroupDrawKeepsItsNativeGroupingAndAllPayoutRows()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());
        var expanded = 0;
        foreach (var treasure in catalog.Treasures)
        {
            var definition = catalog.Resolve(Number(treasure, "id")) with { PickNum = 1 };
            var selected = 0;
            foreach (var element in definition.Contents)
            {
                if (element.AssortmentType == 101)
                {
                    var result = catalog.Open(definition, 2, _ => selected);
                    Assert.Equal([element.Id, element.Id], result.ElementIds);
                    Assert.Equal(2 * element.Payouts.Count, result.ElementRewards.Count);
                    Assert.Equal([1, 2], result.ElementRewards.Select(reward => reward.OriginalUq).Distinct());
                    Assert.All(result.ElementRewards, reward =>
                    {
                        Assert.Equal(element.AssetId, (long)reward.AssortmentGroupId);
                        Assert.True(reward.AssortmentId > 0);
                        Assert.NotEqual(101, reward.Grant.AssortmentType);
                        Assert.NotEqual(102, reward.Grant.AssortmentType);
                    });
                    TreasureOpenRewardContractAssertions.AssertNativePairing(
                        PostgresRuinInventoryMutationStore.BuildTreasureOpenResponse(result), definition);
                    expanded++;
                }
                selected = checked(selected + (int)element.Weight);
            }
        }
        Assert.Equal(594, expanded);
    }

    [Fact]
    public void EveryContainerCanBeOpenedAtBothEndsOfItsWeightRange()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());

        var opened = 0;
        var expanded = 0;
        var largestRange = 0L;
        var smallestRange = long.MaxValue;
        foreach (var row in catalog.Treasures)
        {
            var definition = catalog.Resolve(Number(row, "id"));
            var total = definition.Contents.Sum(element => element.Weight);
            Assert.InRange(total, 1L, int.MaxValue);
            largestRange = Math.Max(largestRange, total);
            smallestRange = Math.Min(smallestRange, total);

            foreach (var selected in new[] { 0, (int)total - 1 })
            {
                var result = catalog.Open(definition, 1, _ => selected);
                Assert.Equal(definition.PickNum, result.ElementIds.Count);
                // Both ends pick the same row every draw, so the merge collapses
                // to one reward per distinct asset that row pays out: one for a
                // direct row, two or three for an AssortmentGroup row.
                Assert.NotEmpty(result.Rewards);
                Assert.All(
                    result.Rewards,
                    reward => Assert.True(reward.Delta >= definition.PickNum));
                Assert.All(
                    result.ElementIds,
                    elementId => Assert.Contains(
                        definition.Contents,
                        element => element.Id == elementId));
                if (result.Rewards.Count > 1)
                {
                    expanded++;
                }

                opened++;
            }
        }

        Assert.Equal(190, opened);
        Assert.Equal(30, expanded);
        Assert.Equal(36670L, largestRange);
        Assert.Equal(600L, smallestRange);
    }

    [Fact]
    public void RejectsNonPositiveCountsAndOutOfRangeChoosers()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());
        var definition = catalog.Resolve(100001);

        Assert.Throws<ArgumentOutOfRangeException>(() => catalog.Open(definition, 0, _ => 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => catalog.Open(definition, -1, _ => 0));
        Assert.Throws<OverflowException>(() => catalog.Open(definition, int.MaxValue, _ => 0));

        Assert.Contains(
            "out-of-range",
            Assert.Throws<InvalidOperationException>(
                () => catalog.Open(definition, 1, scale => scale)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "out-of-range",
            Assert.Throws<InvalidOperationException>(
                () => catalog.Open(definition, 1, _ => -1)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsUnknownIdsInsteadOfReturningEmptyResults()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());

        Assert.False(catalog.HasTreasure(999999));
        Assert.Contains(
            "has no treasure 999999",
            Assert.Throws<KeyNotFoundException>(() => catalog.Resolve(999999)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no treasure 0",
            Assert.Throws<KeyNotFoundException>(() => catalog.Resolve(0)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ConstructionRejectsBrokenReferencesAndGaps()
    {
        var noDraws = LoadRoot();
        noDraws["treasures"]!.AsArray()[0]!.AsObject()["pick_num"] = "0";
        Assert.Contains(
            "treasure 100001 draws 0 elements",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(noDraws)).Message,
            StringComparison.Ordinal);

        var unknownGroup = LoadRoot();
        unknownGroup["treasures"]!.AsArray()[0]!.AsObject()["treasure_element_group_id"] = "999999";
        Assert.Contains(
            "references unknown element group 999999",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(unknownGroup)).Message,
            StringComparison.Ordinal);

        var unknownImportance = LoadRoot();
        unknownImportance["treasures"]!.AsArray()[0]!.AsObject()["treasure_importance_group_id"] = "999999";
        Assert.Contains(
            "references unknown importance group 999999",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(unknownImportance)).Message,
            StringComparison.Ordinal);

        var zeroWeightGroup = LoadRoot();
        foreach (var node in zeroWeightGroup["elements"]!.AsArray())
        {
            var element = node!.AsObject();
            if (element["treasure_element_group_id"]!.ToString() == "100003")
            {
                element["weight"] = "0";
            }
        }

        Assert.Contains(
            "element group 100003 has no positive weight",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(zeroWeightGroup)).Message,
            StringComparison.Ordinal);

        var zeroAmount = LoadRoot();
        zeroAmount["elements"]!.AsArray()[0]!.AsObject()["element_num"] = "0";
        Assert.Contains(
            "element 100001001 grants 0 of its asset",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(zeroAmount)).Message,
            StringComparison.Ordinal);

        var negativeWeight = LoadRoot();
        negativeWeight["elements"]!.AsArray()[0]!.AsObject()["weight"] = "-1";
        Assert.Contains(
            "element 100001001 has a negative weight",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(negativeWeight)).Message,
            StringComparison.Ordinal);

        var noTreasures = LoadRoot();
        noTreasures["treasures"] = new JsonArray();
        Assert.Contains(
            "contains no treasures",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(noTreasures)).Message,
            StringComparison.Ordinal);

        var missingTable = LoadRoot();
        missingTable.Remove("importances");
        Assert.Contains(
            "snapshot is missing importances",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(missingTable)).Message,
            StringComparison.Ordinal);

        var missingAssortments = LoadRoot();
        missingAssortments.Remove("assortments");
        Assert.Contains(
            "snapshot is missing assortments",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(missingAssortments)).Message,
            StringComparison.Ordinal);

        // Element 100001001 is an AssortmentGroup row, so breaking its group
        // reference has to surface at construction, not at open time.
        var unknownAssortmentGroup = LoadRoot();
        unknownAssortmentGroup["elements"]!.AsArray()[0]!.AsObject()["element_id"] = "999999";
        Assert.Contains(
            "element 100001001 references unknown assortment group 999999",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(unknownAssortmentGroup)).Message,
            StringComparison.Ordinal);

        var nestedIndirection = LoadRoot();
        nestedIndirection["assortments"]!.AsArray()[0]!.AsObject()["any_type"] = "101";
        Assert.Contains(
            "element 100001001 nests an assortment indirection",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(nestedIndirection)).Message,
            StringComparison.Ordinal);

        var zeroPayout = LoadRoot();
        zeroPayout["assortments"]!.AsArray()[0]!.AsObject()["any_num"] = "0";
        Assert.Contains(
            "element 100001001 has a non-positive payout",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(zeroPayout)).Message,
            StringComparison.Ordinal);

        var duplicateTreasure = LoadRoot();
        var treasures = duplicateTreasure["treasures"]!.AsArray();
        treasures.Add(treasures[0]!.DeepClone());
        Assert.Contains(
            "duplicate id 100001",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTreasureCatalog(duplicateTreasure)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PublishedRowsAreCopiesSoCallersCannotMutateTheSnapshot()
    {
        var catalog = new RecoveredTreasureCatalog(LoadRoot());

        catalog.Treasures[0]["pick_num"] = "999";
        catalog.Resolve(100001).Row["rarity"] = "999";

        Assert.Equal("4", catalog.Treasures[0]["pick_num"]!.ToString());
        Assert.Equal(4, catalog.Resolve(100001).PickNum);
        Assert.Equal(0, catalog.Resolve(100001).Rarity);
    }

    private static void AssertElement(
        TreasureElement element,
        int id,
        int assortmentType,
        long assetId,
        long amount,
        long weight,
        int importance,
        params PlayerAssetMutation[] payouts)
    {
        Assert.Equal(
            (id, assortmentType, assetId, amount, weight, importance),
            (element.Id,
             element.AssortmentType,
             element.AssetId,
             element.Amount,
             element.Weight,
             element.Importance));
        Assert.Equal(payouts, element.Payouts);
    }

    private static int Number(JsonObject row, string property) =>
        int.Parse(row[property]!.ToString());

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static JsonObject LoadRoot() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(
            ServerContentRoot, "Content", RecoveredTreasureCatalog.FileName)))!.AsObject();

    private static string FindProjectRoot()
    {
        foreach (var startingDirectory in new[] {
                     Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH") ?? Directory.GetCurrentDirectory(),
                     AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(
                        directory.FullName, "src", "LostFlag.Server", "LostFlag.Server.csproj")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
    }

    private sealed class TestWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = contentRootPath;

        public string EnvironmentName { get; set; } = "Testing";

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = contentRootPath;
    }
}
