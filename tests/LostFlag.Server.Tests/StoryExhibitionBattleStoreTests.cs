using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class StoryExhibitionBattleStoreTests
{
    private const long UserId = 1001;
    private const int ExhibitionStageId = 300001;
    private const int EpisodeId = 30010002;
    private static readonly IReadOnlyList<StoryExhibitionDeckPosition> Roster =
    [
        new(1, 201),
        new(2, 101),
        new(3, 901)
    ];

    [Fact]
    public async Task InMemorySeparatesCurrentAttemptFromPermanentVictoryAndKeepsRequestsIdempotent()
    {
        var store = new InMemoryStoryExhibitionBattleStore();
        await store.InitializeAsync(CancellationToken.None);
        var firstStartedAt = new DateTimeOffset(2026, 8, 12, 9, 0, 0, TimeSpan.Zero);
        var firstFinishedAt = firstStartedAt.AddMinutes(3);
        var replayStartedAt = firstFinishedAt.AddMinutes(1);

        var firstStart = await store.StartAsync(
            UserId, EpisodeId, ExhibitionStageId, "session-one", Roster, "start-one", firstStartedAt, CancellationToken.None);
        var repeatFirstStart = await store.StartAsync(
            UserId, EpisodeId, ExhibitionStageId, "session-one", Roster, "start-one", firstStartedAt.AddMinutes(1), CancellationToken.None);
        var firstFinish = await store.FinishVictoryAsync(
            UserId, EpisodeId, ExhibitionStageId, "session-one", "finish-one", "{\"result\":\"first\"}", firstFinishedAt, CancellationToken.None);

        var replayStart = await store.StartAsync(
            UserId, EpisodeId, ExhibitionStageId, "session-two", Roster, "start-two", replayStartedAt, CancellationToken.None);
        var repeatReplayStart = await store.StartAsync(
            UserId, EpisodeId, ExhibitionStageId, "session-two", Roster, "start-two", replayStartedAt.AddMinutes(1), CancellationToken.None);
        var staleFinish = await store.FinishVictoryAsync(
            UserId, EpisodeId, ExhibitionStageId, "session-one", "late-finish", "{\"result\":\"stale\"}", replayStartedAt.AddMinutes(2), CancellationToken.None);
        var replayFinish = await store.FinishVictoryAsync(
            UserId, EpisodeId, ExhibitionStageId, "session-two", "finish-two", "{\"result\":\"replay\"}", replayStartedAt.AddMinutes(3), CancellationToken.None);
        var repeatedFinish = await store.FinishVictoryAsync(
            UserId, EpisodeId, ExhibitionStageId, "session-two", "finish-two", "{\"result\":\"ignored\"}", replayStartedAt.AddMinutes(4), CancellationToken.None);
        var conflictingFinish = await store.FinishVictoryAsync(
            UserId, EpisodeId, ExhibitionStageId, "session-two", "finish-other", "{\"result\":\"overwrite\"}", replayStartedAt.AddMinutes(5), CancellationToken.None);
        var record = await store.GetAsync(UserId, EpisodeId, ExhibitionStageId, CancellationToken.None);

        Assert.Equal(StoryExhibitionBattleStartStatus.Started, firstStart.Status);
        Assert.Equal(StoryExhibitionBattleStartStatus.Replayed, repeatFirstStart.Status);
        Assert.Equal(EpisodeId, firstStart.Record.EpisodeId);
        Assert.Equal(Roster, firstStart.Record.CurrentAttempt.Deck);
        Assert.Equal(StoryExhibitionBattleFinishStatus.Victory, firstFinish.Status);
        Assert.True(firstFinish.Record!.HasVictory);
        Assert.Equal(firstFinishedAt, firstFinish.Record.FirstVictoryAtUtc);

        Assert.Equal(StoryExhibitionBattleStartStatus.Started, replayStart.Status);
        Assert.True(replayStart.Record.HasVictory);
        Assert.Equal(firstFinishedAt, replayStart.Record.FirstVictoryAtUtc);
        Assert.Equal(StoryExhibitionBattleState.Pending, replayStart.Record.CurrentAttempt.State);
        Assert.Equal(StoryExhibitionBattleStartStatus.Replayed, repeatReplayStart.Status);
        Assert.Equal(replayStartedAt, repeatReplayStart.Record.CurrentAttempt.StartedAtUtc);
        Assert.Equal(StoryExhibitionBattleFinishStatus.Missing, staleFinish.Status);
        Assert.Equal(StoryExhibitionBattleFinishStatus.Victory, replayFinish.Status);
        Assert.Equal(StoryExhibitionBattleFinishStatus.Replayed, repeatedFinish.Status);
        Assert.Equal("{\"result\":\"replay\"}", repeatedFinish.StoredResponseJson);
        Assert.Equal(StoryExhibitionBattleFinishStatus.AlreadyFinished, conflictingFinish.Status);
        Assert.True(await store.HasVictoryAsync(UserId, EpisodeId, ExhibitionStageId, CancellationToken.None));
        Assert.True(record!.HasVictory);
        Assert.Equal(firstFinishedAt, record.FirstVictoryAtUtc);
        Assert.Equal("finish-two", record.CurrentAttempt.FinishRequestFingerprint);
        Assert.Equal("{\"result\":\"replay\"}", record.CurrentAttempt.StoredResponseJson);
    }

    [Fact]
    public async Task InMemoryExpiresAbandonedAttemptWithoutRemovingPermanentVictory()
    {
        var store = new InMemoryStoryExhibitionBattleStore();
        var startedAt = new DateTimeOffset(2026, 8, 12, 9, 0, 0, TimeSpan.Zero);
        await store.StartAsync(
            UserId,
            EpisodeId,
            ExhibitionStageId,
            "expired-session",
            Roster,
            "start-expired",
            startedAt,
            CancellationToken.None);

        Assert.NotNull(await store.GetCurrentAsync(
            UserId,
            "expired-session",
            startedAt.Add(StoryExhibitionBattleStages.AttemptLifetime).AddTicks(-1),
            CancellationToken.None));
        Assert.Null(await store.GetCurrentAsync(
            UserId,
            "expired-session",
            startedAt.Add(StoryExhibitionBattleStages.AttemptLifetime),
            CancellationToken.None));

        var lateFinish = await store.FinishVictoryAsync(
            UserId,
            EpisodeId,
            ExhibitionStageId,
            "expired-session",
            "finish-expired",
            "{\"result\":\"late\"}",
            startedAt.Add(StoryExhibitionBattleStages.AttemptLifetime),
            CancellationToken.None);
        Assert.Equal(StoryExhibitionBattleFinishStatus.Missing, lateFinish.Status);

        var restarted = await store.StartAsync(
            UserId,
            EpisodeId,
            ExhibitionStageId,
            "expired-session",
            Roster,
            "start-expired",
            startedAt.Add(StoryExhibitionBattleStages.AttemptLifetime).AddMinutes(1),
            CancellationToken.None);
        Assert.Equal(StoryExhibitionBattleStartStatus.Started, restarted.Status);
        Assert.False(restarted.Record.HasVictory);
    }

    [Fact]
    public async Task InMemoryKeepsEachP1EpisodeAndStageRecordSeparateForTheSameUser()
    {
        var store = new InMemoryStoryExhibitionBattleStore();
        await store.InitializeAsync(CancellationToken.None);
        var startedAt = new DateTimeOffset(2026, 8, 12, 10, 0, 0, TimeSpan.Zero);
        var p1Battles = new (int ExhibitionStageId, int EpisodeId)[]
        {
            (300001, 30010002),
            (300002, 30010006),
            (300003, 30010008),
            (300004, 30010016)
        };

        for (var index = 0; index < p1Battles.Length; index++)
        {
            var battle = p1Battles[index];
            var attemptStartedAt = startedAt.AddMinutes(index);
            var responseJson = $"{{\"stage\":{battle.ExhibitionStageId}}}";

            var start = await store.StartAsync(
                UserId,
                battle.EpisodeId,
                battle.ExhibitionStageId,
                $"p1-session-{index}",
                Roster,
                $"p1-start-{index}",
                attemptStartedAt,
                CancellationToken.None);
            var finish = await store.FinishVictoryAsync(
                UserId,
                battle.EpisodeId,
                battle.ExhibitionStageId,
                $"p1-session-{index}",
                $"p1-finish-{index}",
                responseJson,
                attemptStartedAt.AddSeconds(30),
                CancellationToken.None);

            Assert.Equal(StoryExhibitionBattleStartStatus.Started, start.Status);
            Assert.Equal(StoryExhibitionBattleFinishStatus.Victory, finish.Status);
        }

        foreach (var battle in p1Battles)
        {
            var record = await store.GetAsync(
                UserId,
                battle.EpisodeId,
                battle.ExhibitionStageId,
                CancellationToken.None);

            Assert.NotNull(record);
            Assert.Equal(battle.EpisodeId, record.EpisodeId);
            Assert.Equal(battle.ExhibitionStageId, record.ExhibitionStageId);
            Assert.True(record.HasVictory);
            Assert.Equal($"{{\"stage\":{battle.ExhibitionStageId}}}", record.CurrentAttempt.StoredResponseJson);
            Assert.True(await store.HasVictoryAsync(
                UserId,
                battle.EpisodeId,
                battle.ExhibitionStageId,
                CancellationToken.None));
        }

        Assert.Null(await store.GetAsync(UserId, 30010006, 300001, CancellationToken.None));
        Assert.Null(await store.GetAsync(UserId, 30010002, 300002, CancellationToken.None));
    }

    [Fact]
    public async Task PostgresPersistsPermanentVictoryWhileAllowingASeparateCurrentReplayAttempt()
    {
        await using var scope = await PostgresTestScope.CreateAsync();
        await scope.PlayerStore.InitializeAsync(CancellationToken.None);
        var player = await scope.PlayerStore.GetOrCreatePendingAsync(
            $"story-exhibition-{Guid.NewGuid():N}",
            CancellationToken.None);
        var store = new PostgresStoryExhibitionBattleStore(scope.Configuration);
        await store.InitializeAsync(CancellationToken.None);
        var firstStartedAt = new DateTimeOffset(2026, 8, 12, 9, 0, 0, TimeSpan.Zero);
        var firstFinishedAt = firstStartedAt.AddMinutes(3);

        var firstStart = await store.StartAsync(
            player.UserId, EpisodeId, ExhibitionStageId, "session-one", Roster, "start-one", firstStartedAt, CancellationToken.None);
        var firstFinish = await store.FinishVictoryAsync(
            player.UserId, EpisodeId, ExhibitionStageId, "session-one", "finish-one", "{\"result\":\"first\"}", firstFinishedAt, CancellationToken.None);

        var reloaded = new PostgresStoryExhibitionBattleStore(scope.Configuration);
        await reloaded.InitializeAsync(CancellationToken.None);
        var replayStart = await reloaded.StartAsync(
            player.UserId, EpisodeId, ExhibitionStageId, "session-two", Roster, "start-two", firstFinishedAt.AddMinutes(1), CancellationToken.None);
        var staleFinish = await reloaded.FinishVictoryAsync(
            player.UserId, EpisodeId, ExhibitionStageId, "session-one", "late-finish", "{\"result\":\"stale\"}", firstFinishedAt.AddMinutes(2), CancellationToken.None);
        var replayFinish = await reloaded.FinishVictoryAsync(
            player.UserId, EpisodeId, ExhibitionStageId, "session-two", "finish-two", "{\"result\":\"replay\"}", firstFinishedAt.AddMinutes(3), CancellationToken.None);
        var duplicateFinish = await reloaded.FinishVictoryAsync(
            player.UserId, EpisodeId, ExhibitionStageId, "session-two", "finish-two", "{\"result\":\"ignored\"}", firstFinishedAt.AddMinutes(4), CancellationToken.None);
        var conflictingFinish = await reloaded.FinishVictoryAsync(
            player.UserId, EpisodeId, ExhibitionStageId, "session-two", "finish-other", "{\"result\":\"overwrite\"}", firstFinishedAt.AddMinutes(5), CancellationToken.None);
        var record = await reloaded.GetAsync(player.UserId, EpisodeId, ExhibitionStageId, CancellationToken.None);

        Assert.Equal(EpisodeId, firstStart.Record.EpisodeId);
        Assert.Equal(StoryExhibitionBattleFinishStatus.Victory, firstFinish.Status);
        Assert.Equal(StoryExhibitionBattleStartStatus.Started, replayStart.Status);
        Assert.True(replayStart.Record.HasVictory);
        Assert.Equal(firstFinishedAt, replayStart.Record.FirstVictoryAtUtc);
        Assert.Equal(StoryExhibitionBattleState.Pending, replayStart.Record.CurrentAttempt.State);
        Assert.Equal(StoryExhibitionBattleFinishStatus.Missing, staleFinish.Status);
        Assert.Equal(StoryExhibitionBattleFinishStatus.Victory, replayFinish.Status);
        Assert.Equal(StoryExhibitionBattleFinishStatus.Replayed, duplicateFinish.Status);
        Assert.Equal("{\"result\":\"replay\"}", duplicateFinish.StoredResponseJson);
        Assert.Equal(StoryExhibitionBattleFinishStatus.AlreadyFinished, conflictingFinish.Status);
        Assert.True(await reloaded.HasVictoryAsync(player.UserId, EpisodeId, ExhibitionStageId, CancellationToken.None));
        Assert.True(record!.HasVictory);
        Assert.Equal(firstFinishedAt, record.FirstVictoryAtUtc);
        Assert.Equal("{\"result\":\"replay\"}", record.CurrentAttempt.StoredResponseJson);
    }

    [Theory]
    [InlineData(false, 948)]
    [InlineData(false, 3660)]
    [InlineData(false, 7199)]
    [InlineData(true, 948)]
    [InlineData(true, 3660)]
    [InlineData(true, 7199)]
    public async Task LongWallClockStoryBattleFinishesAndReplaysOnce(bool postgres, int elapsedSeconds)
    {
        await using var scope = postgres ? await PostgresTestScope.CreateAsync() : null;
        var user = scope is null ? UserId : await scope.CreatePlayerAsync($"long-story-{Guid.NewGuid():N}");
        IStoryExhibitionBattleStore store = scope is null
            ? new InMemoryStoryExhibitionBattleStore() : new PostgresStoryExhibitionBattleStore(scope.Configuration);
        var started = new DateTimeOffset(2026, 10, 31, 12, 51, 58, TimeSpan.Zero);
        await store.StartAsync(user, EpisodeId, ExhibitionStageId, "long-session", Roster, "long-start", started, CancellationToken.None);
        var finished = started.AddSeconds(elapsedSeconds);
        Assert.NotNull(await store.GetCurrentAsync(user, "long-session", finished, CancellationToken.None));
        var result = await store.FinishVictoryAsync(user, EpisodeId, ExhibitionStageId, "long-session",
            "long-finish", "{}", finished, CancellationToken.None);
        Assert.Equal(StoryExhibitionBattleFinishStatus.Victory, result.Status);
        var replay = await store.FinishVictoryAsync(user, EpisodeId, ExhibitionStageId, "long-session",
            "long-finish", "{}", finished, CancellationToken.None);
        Assert.Equal(StoryExhibitionBattleFinishStatus.Replayed, replay.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoryBattleStillExpiresAtExactlyTwoHours(bool postgres)
    {
        await using var scope = postgres ? await PostgresTestScope.CreateAsync() : null;
        var user = scope is null ? UserId : await scope.CreatePlayerAsync($"story-boundary-{Guid.NewGuid():N}");
        IStoryExhibitionBattleStore store = scope is null
            ? new InMemoryStoryExhibitionBattleStore() : new PostgresStoryExhibitionBattleStore(scope.Configuration);
        var started = new DateTimeOffset(2026, 10, 31, 12, 51, 58, TimeSpan.Zero);
        await store.StartAsync(user, EpisodeId, ExhibitionStageId, "session", Roster, "start", started, CancellationToken.None);
        Assert.NotNull(await store.GetCurrentAsync(user, "session", started.AddSeconds(7199), CancellationToken.None));
        Assert.Null(await store.GetCurrentAsync(user, "session", started.AddHours(2), CancellationToken.None));
        var late = await store.FinishVictoryAsync(user, EpisodeId, ExhibitionStageId, "session",
            "late-finish", "{}", started.AddHours(2), CancellationToken.None);
        Assert.Equal(StoryExhibitionBattleFinishStatus.Missing, late.Status);
        Assert.False(await store.HasVictoryAsync(user, EpisodeId, ExhibitionStageId, CancellationToken.None));
    }

    [Fact]
    public async Task PostgresMigratesLegacyVictoryBeforeTheStoreUsesIt()
    {
        await using var scope = await PostgresTestScope.CreateAsync(maximumMigrationVersion: 7);
        var userId = await scope.CreatePlayerAsync(
            $"story-exhibition-legacy-{Guid.NewGuid():N}");
        var finishedAt = new DateTimeOffset(2026, 8, 12, 9, 3, 0, TimeSpan.Zero);

        await scope.SeedLegacyShapeAsync(userId, finishedAt);
        await PostgresTestEnvironment.MigrateAsync(scope.Configuration, CancellationToken.None);

        var store = new PostgresStoryExhibitionBattleStore(scope.Configuration);
        await store.InitializeAsync(CancellationToken.None);
        var record = await store.GetAsync(
            userId,
            EpisodeId,
            ExhibitionStageId,
            CancellationToken.None);

        Assert.NotNull(record);
        Assert.True(record.HasVictory);
        Assert.Equal(finishedAt, record.FirstVictoryAtUtc);
        Assert.Equal(StoryExhibitionBattleState.Victory, record.CurrentAttempt.State);
    }

    private sealed class PostgresTestScope : IAsyncDisposable
    {
        private readonly string schemaName;
        private readonly string schemaConnectionString;

        private PostgresTestScope(
            string schemaName,
            string schemaConnectionString,
            IConfiguration configuration,
            PostgresPlayerStore playerStore)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            Configuration = configuration;
            PlayerStore = playerStore;
        }

        public IConfiguration Configuration { get; }

        public PostgresPlayerStore PlayerStore { get; }

        public async Task SeedLegacyShapeAsync(long userId, DateTimeOffset finishedAtUtc)
        {
            const string sql =
                """
                CREATE TABLE story_exhibition_battles (
                    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
                    episode_id INTEGER NOT NULL CHECK (episode_id > 0),
                    exhibition_stage_id INTEGER NOT NULL CHECK (exhibition_stage_id > 0),
                    state TEXT NOT NULL CHECK (state IN ('pending', 'victory')),
                    session_fingerprint TEXT NOT NULL,
                    deck_json JSONB NOT NULL,
                    start_request_fingerprint TEXT NOT NULL,
                    finish_request_fingerprint TEXT NULL,
                    stored_response_json TEXT NULL,
                    started_at TIMESTAMPTZ NOT NULL,
                    finished_at TIMESTAMPTZ NULL,
                    PRIMARY KEY (user_id, episode_id, exhibition_stage_id),
                    CHECK (
                        (state = 'pending' AND finish_request_fingerprint IS NULL AND stored_response_json IS NULL AND finished_at IS NULL)
                        OR (state = 'victory' AND finish_request_fingerprint IS NOT NULL AND stored_response_json IS NOT NULL AND finished_at IS NOT NULL))
                );
                INSERT INTO story_exhibition_battles (
                    user_id,
                    episode_id,
                    exhibition_stage_id,
                    state,
                    session_fingerprint,
                    deck_json,
                    start_request_fingerprint,
                    finish_request_fingerprint,
                    stored_response_json,
                    started_at,
                    finished_at)
                VALUES (
                    @user_id,
                    30010002,
                    300001,
                    'victory',
                    'legacy-session',
                    '[]'::jsonb,
                    'legacy-start',
                    'legacy-finish',
                    '{\"result\":\"legacy\"}',
                    @finished_at - INTERVAL '3 minutes',
                    @finished_at);
                """;
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("finished_at", finishedAtUtc);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<long> CreatePlayerAsync(string deviceUuid)
        {
            const string sql =
                """
                INSERT INTO players
                    (device_uuid, alias_id, user_name, crypto_key, access_token)
                VALUES
                    (@device_uuid, @device_uuid, 'legacy', 'legacy-key', 'legacy-token')
                RETURNING user_id;
                """;
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("device_uuid", deviceUuid);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public static async Task<PostgresTestScope> CreateAsync(
            int? maximumMigrationVersion = null)
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_story_exhibition_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }

            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = connectionString
                })
                .Build();
            if (maximumMigrationVersion is { } version)
            {
                await PostgresTestEnvironment.ApplyMigrationsThroughAsync(
                    configuration,
                    version,
                    CancellationToken.None);
            }
            else
            {
                await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
            }
            return new PostgresTestScope(
                schemaName,
                schemaConnectionString,
                configuration,
                new PostgresPlayerStore(configuration));
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
