using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed class LaunchEventStoryRewardEndpointTests
{
    [Theory]
    [InlineData("/api", 1, 30010018, 4001)]
    [InlineData("/api0000", 3, 30030022, 6201)]
    [InlineData("/api0000", 5, 30050018, 6501)]
    public async Task ArchivedRewardIsAtomicAndOpeningTheActivityDoesNotGrantItAgain(string prefix, int groupId, int finale, int unitId)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var content = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(Root(), "src/LostFlag.Server/Content"));
        var group = content.Groups.Single(g => g.EventGroupId == groupId);
        using var app = scope.CreateLaunchFactory(groupId, group.EventTopGroupId, group.Stages.Select(s => s.StageId).ToArray())
            .WithWebHostBuilder(b =>
            {
                b.UseSetting("Events:EnableStaticDefinitionFallback","false");
                b.UseSetting("Story:EnableEventStoryArchive","true");
                b.UseSetting("Story:EnableAllEventStoryArchiveViewing","true");
                b.UseSetting("Story:EnableDirectEventStoryArchiveViewing","true");
                b.UseSetting("Story:EnableEventStoryArchiveBattles","true");
            });
        using var client=app.CreateClient(); var protocol=new ProtocolTestClient(client);
        var session=await EstablishSessionAsync(protocol,prefix); var user=long.Parse(session.UserId);
        await app.Services.GetRequiredService<IPlayerStore>().AdvanceIntroductionCheckpointAsync(user,session.AccessToken,
            TutorialProgression.CompatibilityInitialCheckpoint,CancellationToken.None);
        var initial=await app.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user,CancellationToken.None);
        var archived=await Finish(finale);
        Assert.Equal(HttpStatusCode.OK,archived.StatusCode);
        var archivedBody=protocol.DecryptResponseBody(archived,session.CryptoKey);
        Assert.Equal(2,archivedBody["rewards"]!.AsArray().Count);
        Assert.Contains((await app.Services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(user,CancellationToken.None))!.Units,u=>u.UnitId==unitId);
        Assert.Equal(initial.FreeCoin+50,(await app.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user,CancellationToken.None)).FreeCoin);
        var now=app.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var events=app.Services.GetRequiredService<IEventReleaseStore>();
        var revision=await events.CreateProtocolVerifiedRevisionAsync(groupId,now.AddMinutes(-10),CancellationToken.None,
            publishedStageIds:group.Stages.Select(s=>s.StageId).ToArray());
        await events.PublishAsync(revision.RevisionId,now.AddDays(-25),now.AddDays(5),now.AddMinutes(-5),CancellationToken.None);
        await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync("story-rewards-"+groupId,
            revision.RevisionId.ToString("D"),now.AddMinutes(-5),CancellationToken.None,
            rewardRevision:RewardReleaseCatalog.LaunchRevision,missionRevision:LaunchEventMissionCatalog.ReleaseRevision);
        var before=await app.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user,CancellationToken.None);
        var live=await Finish(finale); Assert.True(live.StatusCode==HttpStatusCode.OK,live.Envelope.ToJsonString());
        var body=protocol.DecryptResponseBody(live,session.CryptoKey);
        Assert.Equal(2,body["rewards"]!.AsArray().Count);
        var replay=await Finish(finale);
        Assert.Equal(body.ToJsonString(),protocol.DecryptResponseBody(replay,session.CryptoKey).ToJsonString());
        var after=await app.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user,CancellationToken.None);
        Assert.Equal(before.FreeCoin,after.FreeCoin);
        Assert.Equal(archivedBody["rewards"]!.ToJsonString(),body["rewards"]!.ToJsonString());
        Assert.Single((await app.Services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(user,CancellationToken.None))!.Units,u=>u.UnitId==unitId);
        Assert.Equal(1,await scope.CountAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='launch_story/episode_finish';",user));
        Assert.True(await scope.CountAsync("SELECT COUNT(*) FROM player_unit_skills WHERE user_id=@user_id AND unit_id="+unitId+";",user)>=2);
        Assert.True((await app.Services.GetRequiredService<IStoryStore>().GetProgressAsync(user,finale,CancellationToken.None))!.IsCompleted);

        Task<ProtocolHttpResponse> Finish(int episode) => protocol.PostEncryptedAsync(prefix+"/story/episode_finish",session.CryptoKey,
            new JsonObject{["episode_id"]=episode},session.UserId,session.AccessToken,session.SessionId);
    }
    private static string Root()
    {
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (configured is not null && File.Exists(Path.Combine(configured, "LostFlag.sln"))) return configured;
        for(var d=new DirectoryInfo(AppContext.BaseDirectory);d is not null;d=d.Parent)
            if(File.Exists(Path.Combine(d.FullName,"LostFlag.sln")))return d.FullName;
        throw new DirectoryNotFoundException();
    }
}
