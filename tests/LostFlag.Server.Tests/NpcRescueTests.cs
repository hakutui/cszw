using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Scope = LostFlag.Server.Tests.EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope;

namespace LostFlag.Server.Tests;

public sealed class NpcRescueTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PublishedPoolsRotateTheSharedBoardAndPreserveAcceptedBattles(string prefix)
    {
        await using var scope = await Scope.CreateAsync();
        var catalog = RecoveredEventCatalog.LoadFromContentRoot(Path.Combine(AppContext.BaseDirectory, "Content"),
            LaunchEventStageCatalog.CandidateCatalogFileName);
        var group = Assert.Single(catalog.Groups, candidate => candidate.EventGroupId == 1);
        var stages = group.Stages.Select(stage => stage.StageId).ToArray();
        var clock = new Clock(new DateTimeOffset(2026, 11, 21, 2, 10, 0, TimeSpan.FromHours(8)));
        var switchAt = clock.GetUtcNow().AddMinutes(10);
        using var factory = scope.CreateLaunchFactory(group.EventGroupId, group.EventTopGroupId, stages).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Events:EnableStaticDefinitionFallback", "false");
            builder.UseSetting("GameplayPublication:EnableRescueCompatibility", "true");
            builder.UseSetting("GameplayPublication:EnforceWindow", "false");
            builder.UseSetting("NpcRescue:Enabled", "true");
            builder.UseSetting("NpcRescue:UnitCount", "15");
            builder.UseSetting("NpcRescue:MirrorCount", "16");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
                services.RemoveAll<LaunchGachaPublicationService>();
                services.AddSingleton(provider => new LaunchGachaPublicationService(provider.GetRequiredService<LaunchGachaCatalog>(),
                    provider.GetRequiredService<IOptionsMonitor<LaunchGachaOptions>>(), _ => true));
            });
        });
        var services = factory.Services;
        var releases = services.GetRequiredService<IEventReleaseStore>();
        var revision = await releases.CreateProtocolVerifiedRevisionAsync(group.EventGroupId, clock.GetUtcNow().AddDays(-10),
            CancellationToken.None, publishedStageIds: stages,
            publishedExhibitionStageIds: group.ExhibitionStages.Select(stage => stage.ExhibitionStageId).ToArray(),
            publishedEpisodeIds: group.Episodes.Select(episode => episode.EpisodeId).ToArray());
        await releases.PublishAsync(revision.RevisionId, clock.GetUtcNow().AddDays(-7), clock.GetUtcNow().AddDays(15),
            clock.GetUtcNow().AddDays(-7), CancellationToken.None);
        var release = await services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync("npc-rescue-tests",
            revision.RevisionId.ToString("D"), clock.GetUtcNow().AddDays(-6), CancellationToken.None,
            rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
            playerGrowthRevision: BattleGrowthCatalog.RevisionId);
        var gacha = services.GetRequiredService<LaunchGachaCatalog>();
        var schedules = services.GetRequiredService<IOptionsMonitor<LaunchGachaOptions>>().CurrentValue.Pools;
        schedules.Clear();
        void Schedule(int id, DateTimeOffset start, DateTimeOffset end)
        {
            var pool = gacha.Find(id)!;
            schedules.Add(new LaunchGachaSchedule
            {
                PoolId = id, Enabled = true, ActivityRevisionId = revision.RevisionId,
                StartsAtUtc = start, EndsAtUtc = end, PoolRevision = pool.PoolRevision,
                ResourceRevision = release.Snapshot.ResourceRevision, MasterRevision = release.Snapshot.MasterRevision
            });
        }
        Schedule(30002, switchAt.AddDays(-1), switchAt);
        Schedule(30003, switchAt, switchAt.AddDays(1));
        // An open pool from another activity never leaks characters into this activity.
        Schedule(30008, switchAt.AddDays(-1), switchAt.AddDays(1));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client, clientVersion: 222);
        protocol.SetNpcRescueVersion(Client195PatchCompatibility.NpcMarker);
        var firstPlayer = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var secondPlayer = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var flow = services.GetRequiredService<RescueFlowService>();
        var playable = services.GetRequiredService<AlphaPlayableUnitCatalog>();
        var sequence = 0;
        async Task<JsonObject> Run(SupportTestSession player, string route, JsonObject body, string? operation = null)
        {
            var contentAccessor = services.GetRequiredService<ContentReleaseRequestSnapshotAccessor>();
            var eventAccessor = services.GetRequiredService<EventCompatibilitySnapshotAccessor>();
            contentAccessor.Current = await services.GetRequiredService<ContentReleaseRequestSnapshotResolver>().ResolveAsync(CancellationToken.None);
            eventAccessor.Current = await services.GetRequiredService<EventCompatibilityTimeResolver>().ResolveAsync(CancellationToken.None);
            return await flow.ExecuteAsync(new(player.Id, player.Token, player.SessionId, player.Uuid), route, body,
                operation ?? $"npc-test-{Interlocked.Increment(ref sequence)}", clock.GetUtcNow(), CancellationToken.None);
        }
        JsonObject Filter() => new()
        {
            ["target_event_id"] = group.RootEvent.EventId, ["target_battle_category"] = 1,
            ["filter_condition"] = new JsonObject { ["public_types"] = new JsonArray(1), ["rescue_request_setting_ids"] = new JsonArray() }
        };
        static JsonObject Identity(JsonNode row) => new()
        {
            ["auth_id"] = row["auth_id"]!.DeepClone(), ["request_user_id"] = row["user_id"]!.DeepClone()
        };
        Task<JsonObject> Board(SupportTestSession player) => Run(player, "acceptable_request_list", Filter());
        async Task<JsonArray> List(SupportTestSession player) => (await Board(player))["rescue_requests"]!.AsArray();
        async Task<long> Scalar(string sql)
        {
            await using var db = new NpgsqlConnection(scope.ConnectionString);
            await db.OpenAsync();
            await using var command = new NpgsqlCommand(sql, db);
            return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }
        var wireFilter = Filter();
        wireFilter["user_id"] = firstPlayer.Id;
        wireFilter["uuid"] = firstPlayer.Uuid;
        var wire = await protocol.PostEncryptedAsync(prefix + "/rescue/acceptable_request_list", firstPlayer.Key, wireFilter,
            firstPlayer.UserId, firstPlayer.Token, firstPlayer.SessionId);
        Assert.Equal(System.Net.HttpStatusCode.OK, wire.StatusCode);
        var wireBody = protocol.DecryptResponseBody(wire, firstPlayer.Key);
        Assert.Equal(15, wireBody["rescue_requests"]!.AsArray().Count);
        foreach (var row in wireBody["rescue_requests"]!.AsArray())
        {
            var auth = long.Parse(row!["auth_id"]!.ToString(), CultureInfo.InvariantCulture);
            Assert.True(long.Parse(row["server_time"]!.ToString(), CultureInfo.InvariantCulture) > 1700000000);
            Assert.Equal(await Scalar($"SELECT EXTRACT(EPOCH FROM expires_at)::bigint FROM npc_rescue_commissions WHERE request_auth_id={auth}"),
                long.Parse(row["expires_at"]!.ToString(), CultureInfo.InvariantCulture));
        }
        var legacyBoard = wireBody["npc_rescue_board"]!;
        Assert.Equal(3, Id(legacyBoard["daily_limit"]));
        Assert.Equal(3, Id(legacyBoard["daily_remaining"]));
        Assert.Equal(5, Id(legacyBoard["reward_daily_limit"]));
        Assert.Equal(5, Id(legacyBoard["reward_daily_remaining"]));
        Assert.Equal(5, Id(legacyBoard["human_reward_daily_limit"]));
        Assert.Equal(5, Id(legacyBoard["human_reward_daily_remaining"]));
        Assert.Equal(switchAt.ToUnixTimeSeconds(), long.Parse(legacyBoard["next_batch_at"]!.ToString(), CultureInfo.InvariantCulture));
        Assert.Equal(0L, long.Parse(legacyBoard["refresh_at"]!.ToString(), CultureInfo.InvariantCulture) % 3600);
        var first = await List(firstPlayer);
        var same = await List(secondPlayer);
        Assert.Equal(first.Select(row => row!["auth_id"]!.ToString()), same.Select(row => row!["auth_id"]!.ToString()));
        Assert.Equal(1, await Scalar("SELECT COUNT(*) FROM npc_rescue_batches"));
        Assert.Equal(new[] { 5, 5, 5 }, first.GroupBy(row => Id(row!["additional_info"]!["npc_commission"]!["quality"]))
            .OrderBy(quality => quality.Key).Select(quality => quality.Count()));
        Assert.All(first, row =>
        {
            var marker = row!["user_name"]!.GetValue<string>().Split('\n')[1].Split('|');
            Assert.Equal("LFNC1", marker[0]);
            Assert.Equal("3", marker[4]);
            Assert.Equal(0L, long.Parse(marker[3], CultureInfo.InvariantCulture) % 3600);
            var npc = row["additional_info"]!["npc_commission"]!;
            Assert.Equal(30002, Assert.Single(npc["pool_ids"]!.AsArray())!.GetValue<int>());
            Assert.Equal(5001115, int.Parse(row["target_battle_id"]!.ToString(), CultureInfo.InvariantCulture));
        });
        var acceptedId = Identity(first[0]!);
        async Task<bool> Race(SupportTestSession player)
        {
            try { await Run(player, "accept", acceptedId); return true; }
            catch (ProtocolException exception) { Assert.Equal("rescue_request_unavailable", exception.Code); return false; }
        }
        var race = await Task.WhenAll(Race(firstPlayer), Race(secondPlayer));
        Assert.Single(race, won => won);
        var winner = race[0] ? firstPlayer : secondPlayer;
        var other = race[0] ? secondPlayer : firstPlayer;
        var frozen = await Run(winner, "accepted_request_detail", acceptedId);
        Assert.Equal(await Scalar($"SELECT EXTRACT(EPOCH FROM lease_expires_at)::bigint FROM npc_rescue_commissions WHERE request_auth_id={long.Parse(acceptedId["auth_id"]!.ToString(), CultureInfo.InvariantCulture)}"),
            long.Parse(frozen["rescue_request"]!["expires_at"]!.ToString(), CultureInfo.InvariantCulture));
        AssertFormation(frozen["decks"]!.AsArray(), playable, [901]);
        Assert.Equal(15, frozen["request_user_units"]!.AsArray().Count);
        Assert.Equal(16, frozen["request_user_equipments"]!.AsArray().Count);
        var template = NpcRescueCatalog.Load();
        var skills = services.GetRequiredService<UnitSkillLevelUpCatalog>();
        var projection = services.GetRequiredService<EquipmentProtocolProjection>();
        var startingPeriod = new NpcRescuePeriod(Guid.Empty, revision.RevisionId, group.EventGroupId, [], 1);
        var unitIds = frozen["request_user_units"]!.AsArray().Select(unit => Id(unit!["unit_id"])).ToArray();
        var mirrorIds = template.Mirrors.Select(mirror => mirror.EquipmentId).ToArray();
        JsonObject Snapshot(NpcRescuePeriod period) => template.BuildSnapshot(template.Actors[0], 1, 50, unitIds, mirrorIds,
            projection, skills, period);
        var early = Snapshot(startingPeriod);
        var later = Snapshot(startingPeriod with { EventGroupId = 15, OrdinaryEventOrdinal = 10 });
        var cappedGrowth = Snapshot(startingPeriod with { EventGroupId = 93, OrdinaryEventOrdinal = 51 });
        Assert.All(cappedGrowth["units"]!.AsArray(), unit => Assert.Equal(150, Id(unit!["level"])));
        Assert.True(JsonNode.DeepEquals(cappedGrowth["units"], Snapshot(startingPeriod with { EventGroupId = 200, OrdinaryEventOrdinal = 100 })["units"]));
        foreach (var (startUnit, grownUnit) in early["units"]!.AsArray().Zip(later["units"]!.AsArray()))
        {
            Assert.True(Id(grownUnit!["level"]) > Id(startUnit!["level"]));
            Assert.True(Id(grownUnit["promotion_level"]) >= Id(startUnit["promotion_level"]));
        }
        foreach (var (startMirror, grownMirror) in early["equipments"]!.AsArray().Zip(later["equipments"]!.AsArray()))
        {
            Assert.True(Id(grownMirror!["level"]) > Id(startMirror!["level"]));
            Assert.True(Id(grownMirror["extended_count"]) >= Id(startMirror["extended_count"]));
        }
        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM player_rescue_request_stats"));

        clock.Now = switchAt;
        var second = await List(other);
        Assert.Equal(15, second.Count);
        Assert.Equal(2, await Scalar("SELECT COUNT(*) FROM npc_rescue_batches"));
        Assert.All(second, row => Assert.Equal(30003,
            Assert.Single(row!["additional_info"]!["npc_commission"]!["pool_ids"]!.AsArray())!.GetValue<int>()));
        var oldOffer = await Assert.ThrowsAsync<ProtocolException>(() => Run(other, "accept", Identity(first[1]!)));
        Assert.Equal("npc_rescue_expired", oldOffer.Code);
        var stillFrozen = await Run(winner, "accepted_request_detail", acceptedId);
        Assert.True(JsonNode.DeepEquals(frozen["request_user_units"], stillFrozen["request_user_units"]));
        Assert.True(JsonNode.DeepEquals(frozen["decks"], stillFrozen["decks"]));
        await Run(winner, "cancel_accept", acceptedId);
        Assert.Equal(15, (await List(other)).Count);

        var failed = Identity(second[0]!);
        await Run(other, "accept", failed);
        var attempt = await Run(other, "battle_start", failed);
        AssertFormation(attempt["decks"]!.AsArray(), playable, [901, 1401]);
        var defeated = await Run(other, "battle_finish", Finish(failed, attempt, survivors: 0));
        Assert.Equal("2", defeated["rescue_result_type"]!.ToString());
        Assert.Empty((await Run(other, "commit_rescue_result", failed))["rewards"]!.AsArray());
        Assert.Equal(15, (await List(winner)).Count);
        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM npc_rescue_successes"));

        long earned = 0;
        var oldDayEnd = new DateTimeOffset(2026, 11, 21, 4, 0, 0, TimeSpan.FromHours(8));
        clock.Now = oldDayEnd.AddMinutes(-1);
        JsonObject? crossing = null;
        JsonObject? crossingAttempt = null;
        for (var i = 0; i < 6; i++)
        {
            var row = (await List(winner))[0]!;
            var id = Identity(row);
            await Run(winner, "accept", id);
            attempt = await Run(winner, "battle_start", id);
            var finish = Finish(id, attempt, survivors: 1);
            finish["battle_result_type"] = 2;
            var win = await Run(winner, "battle_finish", finish, $"win-{i}");
            Assert.Equal("1", win["rescue_result_type"]!.ToString());
            await Run(winner, "battle_finish", finish, $"win-{i}");
            Assert.Equal(i + 1, await Scalar("SELECT COUNT(*) FROM npc_rescue_successes"));
            var reward = row["additional_info"]!["npc_commission"]!["reward_point"]!.GetValue<long>();
            var board = (await Board(winner))["npc_rescue_board"]!;
            Assert.Equal(Math.Max(0, 4 - i), Id(board["reward_daily_remaining"]));
            Assert.Equal(5, Id(board["human_reward_daily_remaining"]));
            if (i == 5)
            {
                crossing = Identity((await List(other))[0]!);
                await Run(other, "accept", crossing);
                crossingAttempt = await Run(other, "battle_start", crossing);
                // The sixth win belongs to the old day even when its report is filed after reset.
                clock.Now = oldDayEnd;
            }
            var report = await Run(winner, "commit_rescue_result", id, $"report-{i}");
            if (i < 5)
            {
                earned += reward;
                Assert.Equal(reward.ToString(CultureInfo.InvariantCulture), Assert.Single(report["rewards"]!.AsArray())!["any_num"]!.ToString());
            }
            else Assert.Empty(report["rewards"]!.AsArray());
            var replay = await Run(winner, "commit_rescue_result", id, $"report-{i}");
            Assert.Equal(report.ToJsonString(), replay.ToJsonString());
            Assert.Empty((await Run(winner, "commit_rescue_result", id, $"report-again-{i}"))["rewards"]!.AsArray());
        }
        Assert.Equal(5, await Scalar("SELECT COUNT(*) FROM npc_rescue_successes WHERE reward_point>0"));
        Assert.Equal(1, await Scalar("SELECT COUNT(*) FROM npc_rescue_successes WHERE ordinal=6 AND reward_point=0"));
        Assert.Equal(earned, await Scalar("SELECT SUM(amount) FROM player_asset_balances WHERE assortment_type=1040 AND asset_id=0"));
        await Run(other, "battle_finish", Finish(crossing!, crossingAttempt!, survivors: 1));
        Assert.Equal(5, (await Board(winner))["npc_rescue_board"]!["reward_daily_remaining"]!.GetValue<int>());
        Assert.Equal(4, (await Board(other))["npc_rescue_board"]!["reward_daily_remaining"]!.GetValue<int>());
    }

    [Fact]
    public void GrowthCapsAndFallbackKeepEveryFivePersonTeamUsable()
    {
        var playable = AlphaPlayableUnitCatalog.LoadFromContentRoot(AppContext.BaseDirectory);
        var skills = UnitSkillLevelUpCatalog.EmbeddedDefault;
        var template = NpcRescueCatalog.Load();
        var early = new NpcRescuePeriod(Guid.Empty, Guid.Empty, 1, [], 1);
        var late = early with { EventGroupId = 15, OrdinaryEventOrdinal = 10 };
        var future = early with { EventGroupId = 100, OrdinaryEventOrdinal = 100 };
        Assert.Equal(0, early.GrowthTier);
        Assert.Equal(1, late.GrowthTier);
        Assert.Equal(6, future.GrowthTier);
        Assert.Equal(new[] { 70, 74, 79, 84, 89, 94, 98, 150, 150 },
            new[] { 1, 4, 7, 10, 13, 16, 19, 51, 100 }
                .Select(ordinal => (early with { OrdinaryEventOrdinal = ordinal }).UnitLevel));
        var roster = template.CreateRoster(early, playable, skills);
        for (var run = 0; run < 20; run++)
        {
            var units = roster.PickUnits(5);
            Assert.Equal(5, units.Distinct().Count());
            Assert.Contains(units.Take(3), unit => IsSupport(playable, unit));
            Assert.Contains(units.Skip(3), unit => IsSupport(playable, unit));
        }
    }

    [Theory]
    [InlineData(int.MinValue, 70, 0)]
    [InlineData(0, 70, 0)]
    [InlineData(1, 70, 0)]
    [InlineData(10, 84, 1)]
    [InlineData(50, 148, 5)]
    [InlineData(51, 150, 6)]
    [InlineData(int.MaxValue, 150, 6)]
    public void GrowthUsesOrdinaryEventOrderAndClampsAtBothEnds(int ordinal, int level, int tier)
    {
        var period = new NpcRescuePeriod(Guid.Empty, Guid.Empty, 15, [], ordinal);
        Assert.Equal(level, period.UnitLevel);
        Assert.Equal(tier, period.GrowthTier);
        Assert.Equal(level, (period with { EventGroupId = 999 }).UnitLevel);
        Assert.Equal(tier, (period with { EventGroupId = 999 }).GrowthTier);
    }

    [Fact]
    public void PublishedOrdinaryEventsGrowGraduallyAndOnlyTheLastReachesTheCap()
    {
        var catalog = RecoveredEventCatalog.LoadFromContentRoot(Path.Combine(AppContext.BaseDirectory, "Content"),
            "recovered-followup-events-740.json");
        var groups = catalog.Groups.Where(group => group.RootEvent.EventType == 10)
            .OrderBy(group => group.EventGroupId).ToArray();
        Assert.Equal(NpcRescuePeriod.MaximumGrowthOrdinal, groups.Length);
        var levels = groups.Select((group, index) =>
            new NpcRescuePeriod(Guid.Empty, Guid.Empty, group.EventGroupId, [], index + 1).UnitLevel).ToArray();
        Assert.Equal(84, levels[Array.FindIndex(groups, group => group.EventGroupId == 15)]);
        Assert.Equal(87, levels[Array.FindIndex(groups, group => group.EventGroupId == 19)]);
        Assert.All(levels[..^1], level => Assert.InRange(level, 70, 149));
        Assert.Equal(150, levels[^1]);
        Assert.All(levels.Zip(levels.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, 1, 2));
    }

    [Fact]
    public async Task CurrentProductionGroup15BuildsAnEligibleBoardFromPool90013()
    {
        var root = Environment.GetEnvironmentVariable("LOSTFLAG_PROBE_LIVE_CONTENT")
            ?? throw new InvalidOperationException("Supply the checked production content directory.");
        var catalog = RecoveredEventCatalog.LoadFromContentRoot(root, "recovered-followup-events-740.json");
        var group = Assert.Single(catalog.Groups, candidate => candidate.EventGroupId == 15);
        var schedule = System.Text.Json.JsonSerializer.Deserialize<LaunchGachaSchedule>(
            JsonNode.Parse(File.ReadAllText(Path.Combine(root, "Content", "launch-gacha-schedule.json")))!
                ["LaunchGacha"]!["Pools"]!.AsArray().Single(p => Id(p!["PoolId"]) == 90013)!.ToJsonString())!;
        Assert.Equal(202, schedule.MinimumClientVersionCode);
        var stages = group.Stages.Select(stage => stage.StageId).ToArray();
        var clock = new Clock(DateTimeOffset.Parse("2026-11-20T19:00:00Z", CultureInfo.InvariantCulture));
        await using var scope = await Scope.CreateAsync();
        using var factory = scope.CreateLaunchFactory(group.EventGroupId, group.EventTopGroupId, stages).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Events:EnableStaticDefinitionFallback", "false");
            builder.UseSetting("GameplayPublication:EnableRescueCompatibility", "true");
            builder.UseSetting("GameplayPublication:EnforceWindow", "false");
            builder.UseSetting("NpcRescue:Enabled", "true");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
                services.RemoveAll<RecoveredEventCatalog>();
                services.AddSingleton(catalog);
                services.RemoveAll<LaunchEventStageCatalog>();
                services.AddSingleton(LaunchEventStageCatalog.LoadFromContentRoot(
                    Path.Combine(root, "Content"), "launch-event-stage-closure-followup-v1.json"));
                services.RemoveAll<LaunchGachaCatalog>();
                services.AddSingleton(LaunchGachaCatalog.LoadFromContentRoot(root));
                services.RemoveAll<LaunchGachaPublicationService>();
                services.AddSingleton(provider => new LaunchGachaPublicationService(provider.GetRequiredService<LaunchGachaCatalog>(),
                    provider.GetRequiredService<IOptionsMonitor<LaunchGachaOptions>>(), _ => true));
            });
        });
        var services = factory.Services;
        var releaseStore = services.GetRequiredService<IEventReleaseStore>();
        var at = clock.GetUtcNow();
        var revision = await releaseStore.CreateProtocolVerifiedRevisionAsync(group.EventGroupId, at.AddDays(-2),
            CancellationToken.None, publishedStageIds: stages,
            publishedExhibitionStageIds: group.ExhibitionStages.Select(stage => stage.ExhibitionStageId).ToArray(),
            publishedEpisodeIds: group.Episodes.Select(episode => episode.EpisodeId).ToArray());
        await releaseStore.PublishAsync(revision.RevisionId, schedule.StartsAtUtc, schedule.EndsAtUtc, at.AddDays(-1), CancellationToken.None);
        var release = await services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync("npc-live-15-probe",
            revision.RevisionId.ToString("D"), at.AddHours(-4), CancellationToken.None, gachaRevision: schedule.GachaRevision!,
            rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
            playerGrowthRevision: BattleGrowthCatalog.RevisionId);
        var schedules = services.GetRequiredService<IOptionsMonitor<LaunchGachaOptions>>().CurrentValue.Pools;
        schedules.Clear();
        schedules.Add(new LaunchGachaSchedule
        {
            PoolId = schedule.PoolId, Enabled = schedule.Enabled, MinimumClientVersionCode = schedule.MinimumClientVersionCode,
            IndependentOfActivity = schedule.IndependentOfActivity, GachaRevision = schedule.GachaRevision,
            PoolRevision = schedule.PoolRevision, ActivityRevisionId = schedule.ActivityRevisionId,
            StartsAtUtc = schedule.StartsAtUtc, EndsAtUtc = schedule.EndsAtUtc,
            ResourceRevision = release.Snapshot.ResourceRevision, MasterRevision = release.Snapshot.MasterRevision
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client, clientVersion: 222);
        var player = await MercenarySupportTestScope.LoginAsync(protocol, "/api0000");
        services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["ServerProtection:MinimumClientVersionCode"] = "222";
        services.GetRequiredService<ContentReleaseRequestSnapshotAccessor>().Current =
            await services.GetRequiredService<ContentReleaseRequestSnapshotResolver>().ResolveAsync(CancellationToken.None);
        services.GetRequiredService<EventCompatibilitySnapshotAccessor>().Current =
            await services.GetRequiredService<EventCompatibilityTimeResolver>().ResolveAsync(CancellationToken.None);
        var flow = services.GetRequiredService<RescueFlowService>();
        var board = await flow.ExecuteAsync(player.StoreSession, "acceptable_request_list", new JsonObject
        {
            ["target_event_id"] = group.RootEvent.EventId, ["target_battle_category"] = 1,
            ["filter_condition"] = new JsonObject { ["public_types"] = new JsonArray(1), ["rescue_request_setting_ids"] = new JsonArray() }
        }, null, at, CancellationToken.None);
        var rows = board["rescue_requests"]!.AsArray();
        Assert.Equal(15, rows.Count);
        Assert.All(rows, row =>
        {
            var info = row!["additional_info"]!["npc_commission"]!;
            Assert.Equal(90013, Id(Assert.Single(info["pool_ids"]!.AsArray())));
            Assert.Equal(1, Id(info["growth_tier"]));
            Assert.Equal(10, Id(info["ordinary_event_ordinal"]));
            Assert.InRange(Id(row["target_battle_id"]), 5015108, 5015112);
        });
        var chosen = rows[0]!;
        var identity = new JsonObject { ["auth_id"] = chosen["auth_id"]!.DeepClone(), ["request_user_id"] = chosen["user_id"]!.DeepClone() };
        await flow.ExecuteAsync(player.StoreSession, "accept", identity, "group15-accept", at, CancellationToken.None);
        var detail = await flow.ExecuteAsync(player.StoreSession, "accepted_request_detail", identity, "group15-detail", at, CancellationToken.None);
        Assert.All(detail["request_user_units"]!.AsArray(), unit =>
        {
            Assert.Equal(84, Id(unit!["level"]));
            Assert.InRange(Id(unit["promotion_level"]), 0, 11);
        });
        Assert.All(detail["request_user_equipments"]!.AsArray(), mirror => Assert.Equal(30, Id(mirror!["level"])));
        var started = await flow.ExecuteAsync(player.StoreSession, "battle_start", identity, "group15-start", at, CancellationToken.None);
        var playable = services.GetRequiredService<AlphaPlayableUnitCatalog>();
        var picks = playable.Units.Where(u => u.CharacterVariationId is 304 or 405).Select(u => u.UnitId).ToArray();
        Assert.Equal(2, picks.Length);
        AssertFormation(started["decks"]!.AsArray(), playable, picks);
        var finish = await flow.ExecuteAsync(player.StoreSession, "battle_finish", Finish(identity, started, 1), "group15-finish", at, CancellationToken.None);
        Assert.Equal("1", finish["rescue_result_type"]!.ToString());
    }
    private static bool IsSupport(AlphaPlayableUnitCatalog playable, int unitId) =>
        playable.TryGetUnit(unitId, out var unit) && unit!.AttackRange.RangeType == 4;

    private static void AssertFormation(JsonArray decks, AlphaPlayableUnitCatalog playable, int[] featured)
    {
        var deck = Assert.Single(decks)!["positions"]!.AsArray().OrderBy(position => Id(position!["pos"])).ToArray();
        var ids = deck.Select(position => Id(position!["unit_id"])).ToArray();
        Assert.Equal(5, ids.Distinct().Count());
        Assert.All(featured, id => Assert.Contains(id, ids));
        Assert.Contains(ids.Take(3), unit => IsSupport(playable, unit));
        Assert.Contains(ids.Skip(3), unit => IsSupport(playable, unit));
    }

    private static int Id(JsonNode? node) => int.Parse(node!.ToString(), CultureInfo.InvariantCulture);

    private static JsonObject Finish(JsonObject identity, JsonObject attempt, int survivors)
    {
        var finish = identity.DeepClone().AsObject();
        finish["battle_result_type"] = 1;
        finish["boss_info"] = new JsonObject { ["hp"] = 0 };
        finish["units"] = new JsonArray(attempt["decks"]![0]!["positions"]!.AsArray().Select((position, index) => (JsonNode?)new JsonObject
        {
            ["pos"] = position!["pos"]!.DeepClone(), ["unit_id"] = position["unit_id"]!.DeepClone(),
            ["hp"] = index < survivors ? 1 : 0
        }).ToArray());
        finish["summoned_units"] = new JsonArray();
        return finish;
    }

    private sealed class Clock(DateTimeOffset initial) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = initial;
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }
}
