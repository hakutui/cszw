using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class DirectArchiveActiveExhibitionTests
{
    private static readonly string ContentRoot = Path.Combine(
        Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH")
            ?? Directory.GetCurrentDirectory(), "src", "LostFlag.Server", "Content");
    private static readonly RecoveredEventCatalog Catalog = RecoveredEventCatalog.Load(
        Path.Combine(ContentRoot, "recovered-followup-events-740.json"));
    private static readonly RecoveredEventStoryArchive Archive =
        RecoveredEventStoryArchive.LoadFromContentRoot(ContentRoot);

    public static IEnumerable<object[]> ExhibitionCases => Catalog.Groups
        .Where(group => group.EventGroupId >= 7)
        .SelectMany(group => group.ExhibitionStages.Select(stage =>
            new object[] { group.EventGroupId, stage.ExhibitionStageId }));

    [Theory]
    [MemberData(nameof(ExhibitionCases))]
    public async Task ActiveExhibitionsRespectDirectArchiveCompletion(int groupId, int stageId)
    {
        var group = Catalog.Groups.Single(group => group.EventGroupId == groupId);
        var stage = group.ExhibitionStages.Single(stage => stage.ExhibitionStageId == stageId);
        var (flow, stories, battles, assets, player) = Create(group);
        var beforeAssets = await assets.GetAssetsAsync(player.UserId, CancellationToken.None);
        var request = Request(player, stage.EpisodeId);

        var completed = await flow.FinishEpisodeAsync(request, CancellationToken.None);
        Assert.Equal(stage.EpisodeId.ToString(), completed.Body["episode_id"]!.ToString());
        Assert.True((await stories.GetProgressAsync(player.UserId, stage.EpisodeId,
            CancellationToken.None))!.IsCompleted);
        Assert.Null(await battles.GetAsync(player.UserId, stage.EpisodeId, stageId, CancellationToken.None));
        Assert.Empty(completed.Body["released_stage_ids"]!.AsArray());

        await flow.FinishEpisodeAsync(request, CancellationToken.None);
        Assert.Equal(beforeAssets, await assets.GetAssetsAsync(player.UserId, CancellationToken.None));
        Assert.Null(await battles.GetAsync(player.UserId, stage.EpisodeId, stageId, CancellationToken.None));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public async Task ActiveBattleStillRequiresVictoryOutsidePublishedArchivePlayback(
        bool directViewing, bool archiveBattles, bool archivePublished)
    {
        var group = Catalog.Groups.Single(group => group.EventGroupId == 9);
        var (flow, stories, _, _, player) = Create(group, directViewing, archiveBattles, archivePublished);
        var error = await Assert.ThrowsAsync<ProtocolException>(() =>
            flow.FinishEpisodeAsync(Request(player, 30090003), CancellationToken.None));
        Assert.Equal("story_exhibition_battle_required", error.Code);
        Assert.Null(await stories.GetProgressAsync(player.UserId, 30090003, CancellationToken.None));
    }

    [Fact]
    public void CasesCoverEveryNativeExhibitionAndBothOriginalAndRerunBindings()
    {
        var cases = ExhibitionCases.ToArray();
        Assert.Equal(67, cases.Length);
        Assert.Equal(Enumerable.Range(300001, 51), cases.Select(row => (int)row[1]).Distinct().Order());
        Assert.Contains(cases, row => (int)row[0] == 9 && (int)row[1] == 300019);
        Assert.Contains(cases, row => (int)row[0] == 23 && (int)row[1] == 300019);
    }

    private static (StoryFlowService Flow, InMemoryStoryStore Stories,
        InMemoryStoryExhibitionBattleStore Battles, InMemoryBattleSettlementStore Assets,
        PlayerRecord Player) Create(RecoveredEventGroup group, bool directViewing = true,
        bool archiveBattles = false, bool archivePublished = true)
    {
        var storyOptions = Options.Create(new StoryOptions
        {
            EnableEventStoryArchive = archivePublished,
            EnableAllEventStoryArchiveViewing = archivePublished,
            EnableDirectEventStoryArchiveViewing = directViewing,
            EnableEventStoryArchiveBattles = archiveBattles
        });
        var assets = new InMemoryBattleSettlementStore();
        var stories = new InMemoryStoryStore(
            storyOptions.Value.GetPublishedEventArchiveEpisodeIds(Archive), Archive, assets);
        var now = new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.FromHours(8));
        var events = Options.Create(new EventOptions
        {
            EnablePublishedEvents = true,
            ScheduleTime = now,
            Definitions = [new EventDefinition
            {
                EventGroupId = group.EventGroupId, EventTopGroupId = group.EventTopGroupId,
                Key = "active-archive-overlap", Template = "StoryEvent",
                StartsAt = now.AddDays(-1), EndsAt = now.AddDays(1),
                UnlockPolicy = EventUnlockPolicy.DirectView,
                PublishedEpisodeIds = group.Episodes.Select(episode => episode.EpisodeId).ToList(),
                PublishedExhibitionStageIds = group.ExhibitionStages.Select(stage => stage.ExhibitionStageId).ToList()
            }]
        });
        var lostFlag = Options.Create(new LostFlagOptions());
        var battles = new InMemoryStoryExhibitionBattleStore();
        var unlocks = new StoryUnlockService(stories, new EmptyStageProgressReader(),
            storyOptions, events, lostFlag, Catalog, Archive);
        var flow = new StoryFlowService(stories, unlocks, Catalog, events, lostFlag,
            battles, storyOptions, Archive);
        var player = new PlayerRecord(1, "test-device", "test-alias", "test-player",
            "test-crypto", "test-access", "test-session", true, 1, null, 20, false, []);
        return (flow, stories, battles, assets, player);
    }

    private static ProtocolRequest Request(PlayerRecord player, int episodeId) => new(
        new ProtocolHeader { SessionId = player.SessionId },
        new JsonObject { ["episode_id"] = episodeId }, true, player.CryptoKey, player);

    private sealed class EmptyStageProgressReader : IStageProgressReader
    {
        public Task<IReadOnlySet<int>> ListClearedStageIdsAsync(long userId,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlySet<int>>(new HashSet<int>());
    }
}
