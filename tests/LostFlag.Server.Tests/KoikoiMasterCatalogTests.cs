using System.Globalization;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class KoikoiMasterCatalogTests
{
    /// <summary>
    /// Every game_settings id already published by another server projection.
    /// The Koi-Koi block claims 9601-9611 and must not collide with any of them.
    /// </summary>
    private static readonly HashSet<int> ExistingServerIds = new(
        new[] { 1, 2, 1001, 1002, 3001, 3100, 3101, 3102, 5001, 5002, 7001, 7002, 7003, 7004,
                9001, 9002, 9003, 9004, 9005, 9431, 9432, 9441 }
            .Concat(Enumerable.Range(4001, 99))
            .Concat(Enumerable.Range(9101, 4))
            .Concat(Enumerable.Range(9201, 6))
            .Concat(Enumerable.Range(9301, 12))
            .Concat(Enumerable.Range(9401, 17))
            .Concat(Enumerable.Range(9421, 4))
            .Concat(Enumerable.Range(9501, 11)));

    [Fact]
    public void LoadFromContentRootPublishesEveryOpponentAndItsLines()
    {
        var catalog = KoikoiMasterCatalog.LoadFromContentRoot(ServerContentRoot);

        Assert.Equal(KoikoiMasterCatalog.ExpectedUnitCount, catalog.Units.Count);
        // The ledger is built from Master minigame_koikoi_units; every opponent
        // must carry at least one line or the unlock popup would fire empty.
        Assert.All(catalog.Units, unit => Assert.NotEmpty(catalog.GetUnlockedUnitMessageIds(unit.UnitId)));
        Assert.All(catalog.Units, unit => Assert.InRange(unit.Difficulties.Count, 1, 3));
    }

    [Fact]
    public void CustomisationBucketsAreDisjointAndCoverEveryPublishedItem()
    {
        var catalog = KoikoiMasterCatalog.LoadFromContentRoot(ServerContentRoot);
        var buckets = new[]
        {
            catalog.Backgrounds, catalog.Bgms, catalog.CardFronts, catalog.CardBacks, catalog.Voices
        };

        Assert.All(buckets, bucket => Assert.NotEmpty(bucket));
        // user_item_list has one slot per category; an id in two buckets would
        // make the settings screen contradict itself.
        var all = buckets.SelectMany(bucket => bucket).ToArray();
        Assert.Equal(all.Length, all.Distinct().Count());
        Assert.Equal(
            new[]
            {
                KoikoiMasterCatalog.BackgroundCategory, KoikoiMasterCatalog.BgmCategory,
                KoikoiMasterCatalog.VoiceCategory, KoikoiMasterCatalog.CardFrontCategory,
                KoikoiMasterCatalog.CardBackCategory
            }.Order().ToArray(),
            buckets.Select(bucket => catalog.GetItemCategory(bucket[0])).Order().ToArray());
        Assert.Equal(0, catalog.GetItemCategory(1));
        Assert.False(catalog.IsCustomisationItem(1));
    }

    [Fact]
    public void EveryOpponentHasAVoiceItemAtItsOwnOffset()
    {
        var catalog = KoikoiMasterCatalog.LoadFromContentRoot(ServerContentRoot);

        Assert.Equal(KoikoiMasterCatalog.ExpectedUnitCount, catalog.Voices.Count);
        foreach (var unit in catalog.Units)
        {
            // items.id for a Koi-Koi voice is 18000000 + minigame_koikoi_unit_id.
            Assert.True(catalog.TryGetVoiceItemId(unit.UnitId, out var itemId));
            Assert.Equal(18_000_000L + unit.UnitId, itemId);
        }

        Assert.False(catalog.TryGetVoiceItemId(-1, out _));
    }

    [Fact]
    public void DefaultGrantsResolveEverySlotTheStatusRowMustFill()
    {
        var catalog = KoikoiMasterCatalog.LoadFromContentRoot(ServerContentRoot);

        Assert.Equal(
            KoikoiGameSettingsProjectionPolicy.TutorialCompletedItemsAssortmentGroupId,
            catalog.DefaultAssortmentGroupId);
        Assert.NotEmpty(catalog.DefaultItems);
        Assert.All(catalog.DefaultItems, grant => Assert.True(grant.Amount > 0));

        // A zero here renders a blank mat: user_koikoi_status has no "unset".
        foreach (var slot in new[]
                 {
                     catalog.DefaultBackgroundId, catalog.DefaultBgmId,
                     catalog.DefaultCardFrontId, catalog.DefaultCardBackId
                 })
        {
            Assert.True(slot > 0);
            Assert.True(catalog.IsCustomisationItem(slot));
        }

        Assert.Contains(catalog.DefaultItems, grant =>
            grant.AssortmentType == KoikoiMasterCatalog.MinigamePointAssortmentType &&
            grant.AssetId == 0);
    }

    [Fact]
    public void IsPlayableHonoursDifficultyAndThePublicationWindow()
    {
        var catalog = KoikoiMasterCatalog.LoadFromContentRoot(ServerContentRoot);
        var unit = catalog.Units[0];
        var open = unit.PeriodStart.AddSeconds(1);

        Assert.True(catalog.IsPlayable(unit.UnitId, unit.Difficulties[0], open));
        Assert.False(catalog.IsPlayable(unit.UnitId, 99, open));
        Assert.False(catalog.IsPlayable(-1, unit.Difficulties[0], open));
        Assert.False(catalog.IsPlayable(unit.UnitId, unit.Difficulties[0], unit.PeriodStart.AddSeconds(-1)));
        Assert.False(catalog.IsPlayable(unit.UnitId, unit.Difficulties[0], unit.PeriodEnd.AddSeconds(1)));
        Assert.Empty(catalog.GetOpenUnitIds(unit.PeriodStart.AddYears(-50)));

        // Opponents were added over six years of live operation, so the roster
        // only reaches full size once the newest one's window has opened; every
        // window then runs to 2037, which is why nothing ages back out.
        var lastArrival = catalog.Units.Max(published => published.PeriodStart);
        Assert.True(lastArrival < unit.PeriodEnd);
        Assert.Equal(
            KoikoiMasterCatalog.ExpectedUnitCount,
            catalog.GetOpenUnitIds(lastArrival).Count);
        Assert.InRange(catalog.GetOpenUnitIds(open).Count, 1, KoikoiMasterCatalog.ExpectedUnitCount);
    }

    [Fact]
    public void GameSettingsPublishNativeDifficultyKeysWithoutCollisions()
    {
        var settings = KoikoiGameSettingsProjectionPolicy.BuildGameSettings();
        Assert.Equal(19, settings.Count);
        var ids = settings.Select(s => int.Parse(s!["id"]!.GetValue<string>(), CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.All(ids, id => Assert.DoesNotContain(id, ExistingServerIds));
        Assert.Equal(settings.Count, settings.Select(s => (s!["key_category"]!.ToString(), s["key_id"]!.ToString())).Distinct().Count());
        foreach (var difficulty in new[] { 1, 2, 3 })
        foreach (var duelist in new[] { false, true })
        {
            var category = duelist ? "minigame_koikoi_duelist_point_rate" : "minigame_koikoi_point_rate";
            var setting = settings.Single(s => s!["key_category"]!.ToString() == category && s["key_id"]!.ToString() == difficulty.ToString());
            Assert.Equal(KoikoiGameSettingsProjectionPolicy.GetPointRate(difficulty, duelist).ToString(), setting!["value"]!.ToString());
        }
        Assert.All(settings, s => Assert.NotEmpty(s!["value"]!.GetValue<string>()));
        Assert.Equal("100", settings.Single(s => s!["key_category"]!.ToString() == "minigame_koikoi_fixed_win_skip_reward_point")!["value"]!.ToString());
        Assert.Equal(1, KoikoiGameSettingsProjectionPolicy.ConsumeSkipItemNum);
    }

    private static string ServerContentRoot => Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string FindProjectRoot()
    {
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrEmpty(configured)) return configured;
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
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

        throw new InvalidOperationException("Could not locate the LostFlag.Server project root.");
    }
}
