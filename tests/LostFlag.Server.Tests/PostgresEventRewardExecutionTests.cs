using System.Diagnostics;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;
using Scope = LostFlag.Server.Tests.EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope;

namespace LostFlag.Server.Tests;

public sealed class PostgresEventRewardExecutionTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 30, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task LaunchMissionWaitsForPlayerLockAndRejectsExpiredNewClaimButReplaysCompletedClaim()
    {
        await using var scope = await Scope.CreateAsync();
        var configuration = Configuration(scope);
        var clock = new MutableTimeProvider(Now);
        var deployment = await PublishAsync(configuration, 1, Now.AddHours(-1), Now.AddSeconds(1));
        var user = await CreatePlayerAsync(scope);
        await SeedProgressAsync(scope, user);
        var store = new PostgresLaunchEventMissionStore(configuration,
            new PostgresPlayerAssetStore(configuration), LaunchEventMissionCatalog.Load(), clock);
        var first = await store.ClaimAsync(user, [500110101], "launch-completed", deployment, Now, CancellationToken.None);
        var ledgerCount = await CountAsync(scope, "player_asset_ledger", user);

        await using (var blocker = new NpgsqlConnection(scope.ConnectionString))
        {
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await PostgresPlayerAssetLock.AcquireAsync(blocker, transaction, user, CancellationToken.None);
            var pending = store.ClaimAsync(user, [500110104], "launch-expired", deployment, Now, CancellationToken.None);
            Assert.True(await WaitForPlayerLockAsync(scope));
            clock.Now = deployment.EndsAtUtc;
            await transaction.CommitAsync();
            var rejected = await Assert.ThrowsAsync<ProtocolException>(() => pending);
            Assert.Equal("event_mission_unavailable", rejected.Code);
        }
        var replay = await store.ClaimAsync(user, [500110101], "launch-completed", null,
            clock.Now, CancellationToken.None);
        Assert.True(JsonNode.DeepEquals(first, replay));
        Assert.Equal(1, await CountAsync(scope, "launch_event_mission_claims", user));
        Assert.Equal(1, await CountAsync(scope, "player_operations", user));
        Assert.Equal(ledgerCount, await CountAsync(scope, "player_asset_ledger", user));
    }

    [Fact]
    public async Task EventPointMissionWaitsForPlayerLockAndRejectsExpiredNewClaimButReplaysCompletedClaim()
    {
        await using var scope = await Scope.CreateAsync();
        var configuration = Configuration(scope);
        var clock = new MutableTimeProvider(Now);
        var deployment = await PublishAsync(configuration, 1, Now.AddHours(-1), Now.AddSeconds(1));
        var completedUser = await CreatePlayerAsync(scope);
        var blockedUser = await CreatePlayerAsync(scope);
        await SeedProgressAsync(scope, completedUser);
        await SeedProgressAsync(scope, blockedUser);
        var store = new PostgresMissionRewardClaimStore(configuration, new PostgresPlayerAssetStore(configuration), clock);
        var completedCommand = EventCommand(completedUser, deployment, "event-completed", Now);
        var first = await store.ClaimAsync(completedCommand, EventResponse, CancellationToken.None);
        Assert.Equal(MissionRewardClaimStatus.Completed, first.Status);

        await using (var blocker = new NpgsqlConnection(scope.ConnectionString))
        {
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await PostgresPlayerAssetLock.AcquireAsync(blocker, transaction, blockedUser, CancellationToken.None);
            var pending = store.ClaimAsync(EventCommand(blockedUser, deployment, "event-expired", Now),
                EventResponse, CancellationToken.None);
            Assert.True(await WaitForPlayerLockAsync(scope));
            clock.Now = deployment.EndsAtUtc;
            await transaction.CommitAsync();
            var rejected = await pending;
            Assert.Equal(MissionRewardClaimStatus.Failed, rejected.Status);
            Assert.Equal("event_mission_unavailable", rejected.ErrorCode);
        }
        var replay = await store.ClaimAsync(completedCommand with
        {
            RequestedAtUtc = clock.Now,
            EventDeploymentId = Guid.NewGuid(),
            EventMissionAvailable = false,
            MissionRevision = MissionReleaseCatalog.Q101RewardClaimRevision
        }, (_, _, _) => throw new InvalidOperationException("A replay must use the saved response."), CancellationToken.None);
        Assert.Equal(MissionRewardClaimStatus.Replayed, replay.Status);
        Assert.Equal(first.ResponseJson, replay.ResponseJson);
        foreach (var table in new[] { "event_mission_reward_claims", "player_asset_ledger", "player_operations" })
            Assert.Equal(0, await CountAsync(scope, table, blockedUser));
        Assert.Equal(1, await CountAsync(scope, "event_mission_reward_claims", completedUser));
    }

    [Fact]
    public async Task LoginBonusWaitsForPlayerLockAndDoesNotDeliverAfterDeploymentEnd()
    {
        await using var scope = await Scope.CreateAsync();
        var configuration = Configuration(scope);
        var clock = new MutableTimeProvider(Now);
        var deployment = await PublishAsync(configuration, 1, Now.AddHours(-1), Now.AddSeconds(1));
        var user = await CreatePlayerAsync(scope);
        var store = new PostgresLaunchEventLoginBonusStore(configuration, LaunchEventLoginBonusCatalog.Load(), clock);
        await using var blocker = new NpgsqlConnection(scope.ConnectionString);
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await PostgresPlayerAssetLock.AcquireAsync(blocker, transaction, user, CancellationToken.None);
        var pending = store.DeliverAsync(user, deployment, Now,
            LaunchEventMissionCatalog.BusinessDate(Now), CancellationToken.None);
        Assert.True(await WaitForPlayerLockAsync(scope));
        clock.Now = deployment.EndsAtUtc;
        await transaction.CommitAsync();
        Assert.Equal(0, await pending);
        Assert.Equal(0, await CountAsync(scope, "launch_event_login_deliveries", user));
        Assert.Equal(0, await CountAsync(scope, "player_present_inbox", user));
    }

    [Fact]
    public async Task LoginBonusUsesExecutionBusinessDateAndDelayAfterPlayerLock()
    {
        var reset = new DateTimeOffset(2026, 9, 30, 20, 0, 0, TimeSpan.Zero);
        var requestedAt = reset.AddSeconds(-1);
        await using var scope = await Scope.CreateAsync();
        var configuration = Configuration(scope);
        var clock = new MutableTimeProvider(requestedAt);
        var deployment = await PublishAsync(configuration, 5, reset.AddDays(-20), reset.AddDays(1));
        var user = await CreatePlayerAsync(scope);
        var store = new PostgresLaunchEventLoginBonusStore(configuration, LaunchEventLoginBonusCatalog.Load(), clock);
        await using var blocker = new NpgsqlConnection(scope.ConnectionString);
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await PostgresPlayerAssetLock.AcquireAsync(blocker, transaction, user, CancellationToken.None);
        var pending = store.DeliverAsync(user, deployment, requestedAt,
            LaunchEventMissionCatalog.BusinessDate(requestedAt), CancellationToken.None);
        Assert.True(await WaitForPlayerLockAsync(scope));
        clock.Now = reset;
        await transaction.CommitAsync();
        Assert.Equal(2, await pending);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT login_bonus_id,business_date,delivered_at FROM launch_event_login_deliveries " +
            "WHERE user_id=@user ORDER BY login_bonus_id;", connection);
        command.Parameters.AddWithValue("user", user);
        await using var reader = await command.ExecuteReaderAsync();
        foreach (var bonusId in new[] { 5001, 5004 })
        {
            Assert.True(await reader.ReadAsync());
            Assert.Equal(bonusId, reader.GetInt32(0));
            Assert.Equal(LaunchEventMissionCatalog.BusinessDate(reset), reader.GetFieldValue<DateOnly>(1));
            Assert.Equal(reset, reader.GetFieldValue<DateTimeOffset>(2));
        }
        Assert.False(await reader.ReadAsync());
    }

    [Theory]
    [InlineData("launch", false)]
    [InlineData("event", false)]
    [InlineData("login", false)]
    [InlineData("launch", true)]
    [InlineData("event", true)]
    [InlineData("login", true)]
    public async Task BoundRewardStoresRejectExpiredContentScheduleInsideExtendedDeployment(string kind, bool composed)
    {
        await using var scope = await Scope.CreateAsync();
        var configuration = Configuration(scope);
        var clock = new MutableTimeProvider(Now);
        var deployment = await PublishAsync(configuration, 1, Now.AddHours(-1), Now.AddDays(1));
        var contents = new PostgresContentReleaseStore(configuration, clock);
        var content = await contents.PublishContentReleaseAsync(
            $"reward-schedule-{Guid.NewGuid():N}", deployment.RevisionId.ToString("D"), Now.AddMinutes(-10),
            CancellationToken.None, missionRevision: LaunchEventMissionCatalog.ReleaseRevision);
        var scheduled = composed
            ? await contents.CreateDraftAsync(content.Snapshot.Copy($"reward-template-{Guid.NewGuid():N}"),
                "test", Now.AddMinutes(-10), CancellationToken.None)
            : content;
        await ExecuteAsync(scope,
            "INSERT INTO content_release_schedules(revision_id,starts_at,ends_at,scheduled_at,scheduled_by," +
            "activated_at,activity_only,activated_revision_id) " +
            "VALUES(@id,@starts,@ends,@scheduled,'test',@starts,@activityOnly,@activated);",
            ("id", scheduled.RevisionId), ("activityOnly", composed), ("activated", content.RevisionId),
            ("starts", Now.AddMinutes(-5)), ("ends", Now.AddSeconds(1)),
            ("scheduled", Now.AddMinutes(-6)));
        var user = await CreatePlayerAsync(scope);
        await SeedProgressAsync(scope, user);
        await using var blocker = new NpgsqlConnection(scope.ConnectionString);
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await PostgresPlayerAssetLock.AcquireAsync(blocker, transaction, user, CancellationToken.None);
        var pending = ClaimBoundRewardAsync(kind, configuration, clock, user, deployment, content.RevisionId);
        Assert.True(await WaitForPlayerLockAsync(scope));
        clock.Now = Now.AddSeconds(1);
        await transaction.CommitAsync();
        await pending;
        Assert.True(deployment.IsCurrentAt(clock.Now));
        foreach (var table in new[] { "launch_event_mission_claims", "event_mission_reward_claims",
            "launch_event_login_deliveries", "player_asset_ledger", "player_present_inbox", "player_operations" })
            Assert.Equal(0, await CountAsync(scope, table, user));
    }

    [Fact]
    public async Task SystemClockRejectsExpiredDeploymentDespiteStaleRequestTime()
    {
        await using var scope = await Scope.CreateAsync();
        var configuration = Configuration(scope);
        var actualNow = DateTimeOffset.UtcNow;
        var deployment = await PublishAsync(configuration, 1, actualNow.AddHours(-1), actualNow.AddMinutes(-1));
        var user = await CreatePlayerAsync(scope);
        await SeedProgressAsync(scope, user);
        var store = new PostgresMissionRewardClaimStore(configuration);
        var result = await store.ClaimAsync(EventCommand(user, deployment, "stale-db-clock", deployment.StartsAtUtc),
            EventResponse, CancellationToken.None);
        Assert.Equal(MissionRewardClaimStatus.Failed, result.Status);
        Assert.Equal("event_mission_unavailable", result.ErrorCode);
        Assert.Equal(0, await CountAsync(scope, "event_mission_reward_claims", user));
        Assert.Equal(0, await CountAsync(scope, "player_asset_ledger", user));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShopRejectsExpiredContentScheduleDespiteActiveDeploymentAndStaleRequest(bool composed)
    {
        await using var scope = await Scope.CreateAsync();
        var configuration = Configuration(scope);
        var now = DateTimeOffset.UtcNow;
        var deployment = await PublishAsync(configuration, 1, now.AddHours(-1), now.AddDays(1));
        var shops = new PostgresEventShopStore(configuration);
        var shop = await shops.GetOrCreatePublishedPreparationAsync(1, EventShopPolicy.EventPointV2,
            now.AddMinutes(-10), CancellationToken.None);
        var contents = new PostgresContentReleaseStore(configuration, TimeProvider.System);
        var content = await contents.PublishContentReleaseAsync($"shop-expired-{Guid.NewGuid():N}",
            deployment.RevisionId.ToString("D"), now.AddMinutes(-10), CancellationToken.None);
        var scheduled = composed
            ? await contents.CreateDraftAsync(content.Snapshot.Copy($"shop-template-{Guid.NewGuid():N}"),
                "test", now.AddMinutes(-10), CancellationToken.None)
            : content;
        await ExecuteAsync(scope,
            "INSERT INTO content_release_schedules(revision_id,starts_at,ends_at,scheduled_at,scheduled_by," +
            "activated_at,activity_only,activated_revision_id) " +
            "VALUES(@id,@starts,@ends,@scheduled,'test',@starts,@activityOnly,@activated);",
            ("id", scheduled.RevisionId), ("activityOnly", composed), ("activated", content.RevisionId),
            ("starts", now.AddMinutes(-5)), ("ends", now.AddMinutes(-1)), ("scheduled", now.AddMinutes(-6)));
        var user = await CreatePlayerAsync(scope);
        await SeedProgressAsync(scope, user);
        var result = await shops.PurchaseAsync(new EventShopPurchaseCommand(user, deployment.DeploymentId,
            shop.RevisionId, 1, 910001, 1, "expired-shop", now.AddMinutes(-4), deployment.StartsAtUtc)
        {
            ContentReleaseRevisionId = content.RevisionId
        }, CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.Unavailable, result.Status);
        foreach (var table in new[] { "event_shop_orders", "event_shop_ledger", "player_asset_ledger" })
            Assert.Equal(0, await CountAsync(scope, table, user));
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var points = new NpgsqlCommand(
            "SELECT event_point FROM player_event_progress WHERE user_id=@user AND event_group_id=1;", connection);
        points.Parameters.AddWithValue("user", user);
        Assert.Equal(105L, Convert.ToInt64(await points.ExecuteScalarAsync()));
    }

    private static async Task ClaimBoundRewardAsync(string kind, IConfiguration configuration, TimeProvider clock,
        long user, EventReleaseDeployment deployment, Guid contentRevision)
    {
        var assets = new PostgresPlayerAssetStore(configuration);
        if (kind == "launch")
        {
            var store = new PostgresLaunchEventMissionStore(configuration, assets, LaunchEventMissionCatalog.Load(), clock);
            var rejected = await Assert.ThrowsAsync<ProtocolException>(() => store.ClaimAsync(user, [500110101],
                "bound-launch", deployment, Now, CancellationToken.None, contentRevision));
            Assert.Equal("event_mission_unavailable", rejected.Code);
        }
        else if (kind == "event")
        {
            var store = new PostgresMissionRewardClaimStore(configuration, assets, clock);
            var rejected = await store.ClaimAsync(EventCommand(user, deployment, "bound-event", Now) with
                { ContentReleaseRevisionId = contentRevision }, EventResponse, CancellationToken.None);
            Assert.Equal(MissionRewardClaimStatus.Failed, rejected.Status);
            Assert.Equal("event_mission_unavailable", rejected.ErrorCode);
        }
        else
        {
            var store = new PostgresLaunchEventLoginBonusStore(configuration, LaunchEventLoginBonusCatalog.Load(), clock);
            Assert.Equal(0, await store.DeliverAsync(user, deployment, Now,
                LaunchEventMissionCatalog.BusinessDate(Now), CancellationToken.None, contentRevision));
        }
    }

    private static MissionRewardClaimCommand EventCommand(long user, EventReleaseDeployment deployment,
        string operation, DateTimeOffset requestedAt) => new(user, [500110112], operation, "500110112", requestedAt,
            MissionRevision: MissionReleaseCatalog.Revision, EventMissionAvailable: true,
            EventDeploymentId: deployment.DeploymentId);

    private static string EventResponse(IReadOnlyList<int> ids, long progress, PlayerAssetBalances assets) =>
        MissionFlowService.BuildRewardGainBody(ids, progress).ToJsonString();

    private static IConfiguration Configuration(Scope scope) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = scope.ConnectionString })
        .Build();

    private static async Task<EventReleaseDeployment> PublishAsync(IConfiguration configuration,
        int group, DateTimeOffset starts, DateTimeOffset ends)
    {
        var root = ServerContentRoot();
        var catalog = RecoveredEventCatalog.LoadFromContentRoot(Path.Combine(root, "Content"));
        var launchCatalog = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(root, "Content"));
        var store = new PostgresEventReleaseStore(configuration, catalog,
            EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(root, catalog),
            launchCatalog);
        var stageIds = launchCatalog.Groups.Single(candidate => candidate.EventGroupId == group)
            .Stages.Select(stage => stage.StageId).ToArray();
        var revision = await store.CreateProtocolVerifiedRevisionAsync(group, starts.AddMinutes(-5),
            CancellationToken.None, publishedStageIds: stageIds);
        return await store.PublishAsync(revision.RevisionId, starts, ends, starts.AddMinutes(1), CancellationToken.None);
    }

    private static string ServerContentRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "LostFlag.sln")))
                return Path.Combine(directory.FullName, "src", "LostFlag.Server");
        throw new DirectoryNotFoundException("LostFlag source root was not found.");
    }

    private static async Task<long> CreatePlayerAsync(Scope scope)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO players(device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created) " +
            "VALUES(@key,@key,'Reward Boundary','key','token','session',TRUE) RETURNING user_id;", connection);
        command.Parameters.AddWithValue("key", Guid.NewGuid().ToString("N"));
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task SeedProgressAsync(Scope scope, long user)
    {
        await ExecuteAsync(scope,
            "INSERT INTO player_stage_progress(user_id,stage_id,clear_count,is_cleared,mission_mask,first_cleared_at,last_cleared_at) " +
            "VALUES(@user,5001107,3,TRUE,0,@now,@now); " +
            "INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at) " +
            "VALUES(@user,1,105,105,@now);", ("user", user), ("now", Now));
    }

    private static async Task ExecuteAsync(Scope scope, string sql, params (string Name, object Value)[] values)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    private static Task<long> CountAsync(Scope scope, string table, long user) =>
        scope.CountAsync($"SELECT COUNT(*) FROM {table} WHERE user_id=@user_id;", user);

    private static async Task<bool> WaitForPlayerLockAsync(Scope scope)
    {
        var application = new NpgsqlConnectionStringBuilder(scope.ConnectionString).ApplicationName
            ?? string.Empty;
        var observer = new NpgsqlConnectionStringBuilder(scope.ConnectionString) { ApplicationName = application + "_observer" };
        await using var connection = new NpgsqlConnection(observer.ConnectionString);
        await connection.OpenAsync();
        var stopwatch = Stopwatch.StartNew();
        do
        {
            await using var command = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname=current_database() " +
                "AND application_name=@application AND wait_event_type='Lock' AND wait_event='advisory' " +
                "AND query ILIKE '%pg_advisory_xact_lock%');", connection);
            command.Parameters.AddWithValue("application", application);
            if (await command.ExecuteScalarAsync() is true) return true;
            await Task.Delay(TimeSpan.FromMilliseconds(25));
        } while (stopwatch.Elapsed < TimeSpan.FromSeconds(3));
        return false;
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
