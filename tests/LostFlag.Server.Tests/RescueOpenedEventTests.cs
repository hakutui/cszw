using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RescueOpenedEventTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 11, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CurrentBossRescueAddsOnlyTheOrdinaryRootAndPreservesSpecializedEntries()
    {
        using var root = new LostFlagFactory();
        using var factory = root.WithWebHostBuilder(builder => Configure(builder));
        var ids = await factory.Services.GetRequiredService<OpenedEventIdsProjectionService>().BuildAsync(CancellationToken.None);
        Assert.Equal(new[] { "161", "701", "31" }, ids.Select(node => node!.ToString()));
        // The native sortie menu sorts by ID and uses three slots.
        Assert.Equal(new[] { "31", "161", "701" }, ids.Select(node => node!.ToString()).OrderBy(int.Parse));
    }

    [Fact]
    public async Task PublishedOrdinaryActivityIsReachableFromSortieWhenRescueIsDisabled()
    {
        using var root = new LostFlagFactory();
        using var factory = root.WithWebHostBuilder(builder =>
        {
            Configure(builder);
            builder.UseSetting("GameplayPublication:EnableRescueCompatibility", "false");
            builder.UseSetting("GameplayPublication:EnableRescue", "false");
        });

        var ids = await factory.Services.GetRequiredService<OpenedEventIdsProjectionService>()
            .BuildAsync(CancellationToken.None);

        Assert.Equal(new[] { "161", "701", "31" }, ids.Select(node => node!.ToString()));
    }

    [Theory]
    [InlineData("compatibility-off")]
    [InlineData("rescue-off")]
    [InlineData("rescue-expired")]
    [InlineData("rescue-future")]
    [InlineData("battles-off")]
    [InlineData("events-off")]
    [InlineData("event-expired")]
    [InlineData("event-future")]
    [InlineData("no-published-boss")]
    public async Task RescueAvailabilityDoesNotHideTheActiveOrdinaryActivity(string scenario)
    {
        using var root = new LostFlagFactory();
        using var factory = root.WithWebHostBuilder(builder =>
        {
            Configure(builder, publishBoss: scenario != "no-published-boss");
            switch (scenario)
            {
                case "compatibility-off": builder.UseSetting("GameplayPublication:EnableRescueCompatibility", "false"); break;
                case "rescue-off": builder.UseSetting("GameplayPublication:EnableRescue", "false"); break;
                case "rescue-expired":
                    builder.UseSetting("GameplayPublication:StartsAtUtc", Now.AddMonths(-1).ToString("O"));
                    builder.UseSetting("GameplayPublication:EndsAtUtc", Now.ToString("O")); break;
                case "rescue-future":
                    builder.UseSetting("GameplayPublication:StartsAtUtc", Now.AddDays(1).ToString("O"));
                    builder.UseSetting("GameplayPublication:EndsAtUtc", Now.AddDays(1).AddMonths(1).ToString("O")); break;
                case "battles-off": builder.UseSetting("Events:EnableEventStageBattles", "false"); break;
                case "events-off":
                    builder.UseSetting("Events:EnableEventStageBattles", "false");
                    builder.UseSetting("Events:EnablePublishedEvents", "false");
                    builder.UseSetting("Events:EnableReadOnlyEventTop", "false"); break;
                case "event-expired": builder.UseSetting("Events:ScheduleTime", "2026-09-01T00:00:00+08:00"); break;
                case "event-future": builder.UseSetting("Events:ScheduleTime", "2026-07-31T00:00:00+08:00"); break;
            }
        });
        var ids = await factory.Services.GetRequiredService<OpenedEventIdsProjectionService>().BuildAsync(CancellationToken.None);
        var expected = scenario is "rescue-expired" or "rescue-future"
            ? new[] { "31" }
            : scenario is "battles-off" or "events-off" or "event-expired" or "event-future" or "no-published-boss"
                ? new[] { "161", "701" }
                : new[] { "161", "701", "31" };
        Assert.Equal(expected, ids.Select(node => node!.ToString()));
    }

    [Fact]
    public async Task MonthlyCalendarGraceAndCurrentPeriodBothFitWithTheOrdinaryRoot()
    {
        using var root = new LostFlagFactory();
        using var factory = root.WithWebHostBuilder(builder =>
        {
            Configure(builder);
            builder.UseSetting("GameplayPublication:EnableRaid", "false");
            builder.UseSetting("GameplayPublication:EnableTotalWarMonthlyCalendar", "true");
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc", "2026-09-06T00:00:00Z");
        });
        var ids = await factory.Services.GetRequiredService<OpenedEventIdsProjectionService>().BuildAsync(CancellationToken.None);
        Assert.Equal(new[] { "31", "701", "731" }, ids.Select(node => node!.ToString()).OrderBy(int.Parse));
    }

    [Theory]
    [InlineData(false, "161")]
    [InlineData(true, "201")]
    public async Task CurrentActivitiesKeepAllThreeNativeSlotsDuringCalendarGrace(
        bool monthlyRaid, string currentRaidEventId)
    {
        using var root = new LostFlagFactory();
        using var factory = root.WithWebHostBuilder(builder =>
        {
            Configure(builder);
            builder.UseSetting("GameplayPublication:RaidSequenceStartAtUtc", "2026-09-06T00:00:00Z");
            builder.UseSetting("GameplayPublication:EnableTotalWarMonthlyCalendar", "true");
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc", "2026-09-06T00:00:00Z");
        });

        // Exercise directory selection independently of calendar asset initialization.
        factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value
            .EnableRaidMonthlyCalendar = monthlyRaid;
        var ids = await factory.Services.GetRequiredService<OpenedEventIdsProjectionService>()
            .BuildAsync(CancellationToken.None);

        Assert.Equal(new[] { "31", currentRaidEventId, "731" },
            ids.Select(node => node!.ToString()).OrderBy(int.Parse));
    }

    internal static void Configure(IWebHostBuilder builder, bool publishBoss = true)
    {
        builder.UseSetting("Events:EnablePublishedEvents", "true");
        builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
        builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
        builder.UseSetting("Events:EnableEventStageBattles", "true");
        builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-events-740-master-candidate-v2.json");
        builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-v1.json");
        builder.UseSetting("Events:ScheduleTime", "2026-08-10T12:00:00+08:00");
        builder.UseSetting("Events:Definitions:0:EventTopGroupId", "303");
        builder.UseSetting("Events:Definitions:0:EventGroupId", "3");
        builder.UseSetting("Events:Definitions:0:Key", "two-princesses");
        builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
        builder.UseSetting("Events:Definitions:0:Enabled", "true");
        builder.UseSetting("Events:Definitions:0:StartsAt", "2026-08-01T00:00:00+08:00");
        builder.UseSetting("Events:Definitions:0:EndsAt", "2026-09-01T00:00:00+08:00");
        for (var index = 0; index < (publishBoss ? 15 : 0); index++)
            builder.UseSetting($"Events:Definitions:0:PublishedStageIds:{index}", (5003101 + index).ToString(CultureInfo.InvariantCulture));
        builder.UseSetting("Quest:EnablePublishedStages", "true");
        builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
        builder.UseSetting("Quest:EnableBattleStartBridge", "true");
        builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
        builder.UseSetting("Quest:EnableBattleSettlement", "true");
        builder.UseSetting("GameplayPublication:EnforceWindow", "true");
        builder.UseSetting("GameplayPublication:StartsAtUtc", Now.AddDays(-1).ToString("O", CultureInfo.InvariantCulture));
        builder.UseSetting("GameplayPublication:EndsAtUtc", Now.AddDays(-1).AddMonths(1).ToString("O", CultureInfo.InvariantCulture));
        builder.UseSetting("GameplayPublication:EnableRescueCompatibility", "true");
        builder.UseSetting("GameplayPublication:EnableRescue", "true");
        builder.UseSetting("GameplayPublication:EnableRaid", "true");
        builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
        builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(new FixedClock()));
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

public sealed class PostgresRescueOpenedEventTests
{
    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task PreloadHomeAndRescueResponsesKeepTheNativeDirectoryAcrossRelogin(
        string prefix, bool overlappingCalendars)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder => RescueOpenedEventTests.Configure(builder));
        var publication = factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value;
        if (overlappingCalendars)
        {
            publication.EnableRaidMonthlyCalendar = publication.EnableTotalWarMonthlyCalendar = true;
            publication.RaidSequenceStartAtUtc = publication.SequenceStartAtUtc =
                DateTimeOffset.Parse("2026-09-06T00:00:00Z", CultureInfo.InvariantCulture);
            var configuration = factory.Services.GetRequiredService<IConfiguration>();
            configuration["GameplayPublication:EnableRaidMonthlyCalendar"] = "true";
            configuration["GameplayPublication:EnableTotalWarMonthlyCalendar"] = "true";
            configuration["GameplayPublication:RaidSequenceStartAtUtc"] = publication.RaidSequenceStartAtUtc.ToString("O");
            configuration["GameplayPublication:SequenceStartAtUtc"] = publication.SequenceStartAtUtc.ToString("O");
        }
        var expectedIds = overlappingCalendars ? new[] { "201", "731", "31" } : new[] { "161", "701", "31" };
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var user = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        for (var login = 0; login < 2; login++)
        {
            foreach (var route in new[] { "/user/preload", "/user/home", "/rescue/request_list" })
            {
                var response = await protocol.PostEncryptedAsync(prefix + route, user.Key, new JsonObject(), user.UserId, user.Token, user.SessionId);
                Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
                var body = protocol.DecryptResponseBody(response, user.Key);
                Assert.Equal(expectedIds, body["opened_event_ids"]!.AsArray().Select(node => node!.ToString()));
            }
            if (overlappingCalendars)
                foreach (var topId in new[] { 1601, 7001 })
                {
                    var response = await protocol.PostEncryptedAsync(prefix + "/event/top", user.Key,
                        new JsonObject { ["user_id"] = user.Id, ["uuid"] = user.Uuid, ["event_top_group_id"] = topId },
                        user.UserId, user.Token, user.SessionId);
                    Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
                    var body = protocol.DecryptResponseBody(response, user.Key);
                    Assert.Equal(expectedIds, body["opened_event_ids"]!.AsArray().Select(node => node!.ToString()));
                    Assert.Equal((topId / 100 * 10 + 1).ToString(CultureInfo.InvariantCulture),
                        body["join_event_ids"]![0]!.ToString());
                }
            if (login == 0) user = await MercenarySupportTestScope.LoginAsync(protocol, prefix, user.Uuid);
        }
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id;", user.Id));
    }
}
