using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class KoikoiMissionCountTests
{
    [Fact]
    public async Task CountsFinishedWinsAndUnionsYakuByOpponentAndPlayer()
    {
        await using var scope = await KoikoiMissionCountScope.CreateAsync();
        var players = new PostgresPlayerStore(scope.Configuration);
        await players.InitializeAsync(CancellationToken.None);
        var player = await CreatePlayerAsync(players);
        var otherPlayer = await CreatePlayerAsync(players);
        var firstId = Random.Shared.Next(1, int.MaxValue - 8);
        var firstOpponent = firstId;
        var secondOpponent = firstId + 1;
        var winYaku = firstId + 2;
        var sharedYaku = firstId + 3;
        var lossYaku = firstId + 4;
        var retiredYaku = firstId + 5;
        var otherPlayerYaku = firstId + 6;

        await scope.InsertMatchAsync(
            player, firstOpponent, "finished", 20, 10, [winYaku, sharedYaku, winYaku]);
        await scope.InsertMatchAsync(
            player, firstOpponent, "finished", 10, 20, [lossYaku, sharedYaku]);
        await scope.InsertMatchAsync(player, secondOpponent, "finished", 10, 10, []);
        await scope.InsertMatchAsync(
            player, secondOpponent, "retired", 20, 10, [retiredYaku]);
        await scope.InsertMatchAsync(
            otherPlayer, firstOpponent, "finished", 20, 10, [otherPlayerYaku]);

        var store = new PostgresKoikoiMissionCountStore(scope.Configuration);
        var wins = await store.GetWinCountsAsync(player, CancellationToken.None);
        var yaku = await store.GetYakuAsync(player, CancellationToken.None);

        var win = Assert.Single(wins);
        Assert.Equal(firstOpponent, win.Key);
        Assert.Equal(1L, win.Value);
        Assert.True(yaku[firstOpponent].SetEquals([winYaku, sharedYaku, lossYaku]));
        Assert.DoesNotContain(secondOpponent, wins.Keys);
        Assert.DoesNotContain(secondOpponent, yaku.Keys);
        Assert.DoesNotContain(otherPlayerYaku, yaku[firstOpponent]);
        Assert.DoesNotContain(retiredYaku, yaku[firstOpponent]);
    }

    [Fact]
    public async Task ReplayedWinningFinishAddsOnlyOneWinForItsOpponent()
    {
        await using var scope = await KoikoiMissionCountScope.CreateAsync();
        var players = new PostgresPlayerStore(scope.Configuration);
        await players.InitializeAsync(CancellationToken.None);
        var userId = await CreatePlayerAsync(players);
        var assets = new PostgresPlayerAssetStore(scope.Configuration);
        await assets.InitializeAsync(CancellationToken.None);

        var master = KoikoiMasterCatalog.LoadFromContentRoot(ServerContentRoot);
        var store = new PostgresKoikoiStore(
            scope.Configuration,
            master,
            KoikoiShopCatalog.LoadEmbedded(master),
            assets);
        var opponentUnitId = master.Units[0].UnitId;
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new FriendSession(
            userId,
            $"test-access-{Guid.NewGuid():N}",
            sessionId,
            $"test-device-{Guid.NewGuid():N}");
        await scope.InsertActiveMatchAsync(userId, sessionId, opponentUnitId);

        var body = new JsonObject
        {
            ["result"] = new JsonObject
            {
                ["point_user"] = 20L,
                ["point_rival"] = 10L
            },
            ["round_logs"] = new JsonArray()
        };
        const string operationId = "koikoi-mission-finish-idempotency";
        var now = DateTimeOffset.UtcNow;
        var first = await store.ExecuteAsync(
            session, "finish", body, operationId, now, CancellationToken.None);
        var replay = await store.ExecuteAsync(
            session, "finish", body, operationId, now, CancellationToken.None);

        var counts = new PostgresKoikoiMissionCountStore(scope.Configuration);
        var wins = await counts.GetWinCountsAsync(userId, CancellationToken.None);
        Assert.Equal(first.ToJsonString(), replay.ToJsonString());
        // The row was created without the v2 columns: preserve its former
        // duelist differential payout, without an entry debit or new validation.
        Assert.Equal("20", first["koikoi_point"]!.ToString());
        Assert.Equal(1L, wins[opponentUnitId]);
        Assert.Single(wins);
    }

    [Fact]
    public async Task FinishStoresYakuForThePlayersSideForEitherTurnOrderAndReplaysOnce()
    {
        await using var scope = await KoikoiMissionCountScope.CreateAsync();
        var players = new PostgresPlayerStore(scope.Configuration);
        await players.InitializeAsync(CancellationToken.None);
        var userId = await CreatePlayerAsync(players);
        var assets = new PostgresPlayerAssetStore(scope.Configuration);
        await assets.InitializeAsync(CancellationToken.None);

        var master = KoikoiMasterCatalog.LoadFromContentRoot(ServerContentRoot);
        var store = new PostgresKoikoiStore(
            scope.Configuration,
            master,
            KoikoiShopCatalog.LoadEmbedded(master),
            assets);
        var opponentUnitId = master.Units[0].UnitId;
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new FriendSession(
            userId,
            $"test-access-{Guid.NewGuid():N}",
            sessionId,
            $"test-device-{Guid.NewGuid():N}");
        await scope.InsertActiveMatchAsync(userId, sessionId, opponentUnitId);

        var firstPlayerYaku = Random.Shared.Next(1, int.MaxValue - 8);
        var latterPlayerYaku = firstPlayerYaku + 1;
        var firstOpponentYaku = firstPlayerYaku + 2;
        var latterOpponentYaku = firstPlayerYaku + 3;
        var body = new JsonObject
        {
            ["result"] = new JsonObject
            {
                ["point_user"] = 30L,
                ["point_rival"] = 10L
            },
            ["round_logs"] = new JsonArray
            {
                new JsonObject
                {
                    ["is_user_first"] = 1,
                    ["logs"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["first_player"] = PlayerAction(firstPlayerYaku, firstPlayerYaku, 0, -1),
                            ["latter_player"] = PlayerAction(firstOpponentYaku)
                        }
                    }
                },
                new JsonObject
                {
                    ["is_user_first"] = 0,
                    ["logs"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["first_player"] = PlayerAction(latterOpponentYaku),
                            ["latter_player"] = PlayerAction(latterPlayerYaku, firstPlayerYaku)
                        }
                    }
                }
            }
        };
        const string operationId = "koikoi-mission-yaku-sides-idempotency";
        var now = DateTimeOffset.UtcNow;

        var first = await store.ExecuteAsync(
            session, "finish", body, operationId, now, CancellationToken.None);
        var replay = await store.ExecuteAsync(
            session, "finish", body, operationId, now, CancellationToken.None);

        var counts = new PostgresKoikoiMissionCountStore(scope.Configuration);
        var yaku = await counts.GetYakuAsync(userId, CancellationToken.None);
        Assert.Equal(first.ToJsonString(), replay.ToJsonString());
        Assert.True(yaku[opponentUnitId].SetEquals([firstPlayerYaku, latterPlayerYaku]));
        Assert.DoesNotContain(firstOpponentYaku, yaku[opponentUnitId]);
        Assert.DoesNotContain(latterOpponentYaku, yaku[opponentUnitId]);
    }

    [Fact]
    public async Task MalformedRoundLogsDoNotRollBackTheWinningCurrencySettlement()
    {
        await using var scope = await KoikoiMissionCountScope.CreateAsync();
        var players = new PostgresPlayerStore(scope.Configuration);
        await players.InitializeAsync(CancellationToken.None);
        var userId = await CreatePlayerAsync(players);
        var assets = new PostgresPlayerAssetStore(scope.Configuration);
        await assets.InitializeAsync(CancellationToken.None);

        var master = KoikoiMasterCatalog.LoadFromContentRoot(ServerContentRoot);
        var store = new PostgresKoikoiStore(
            scope.Configuration,
            master,
            KoikoiShopCatalog.LoadEmbedded(master),
            assets);
        var opponentUnitId = master.Units[0].UnitId;
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new FriendSession(
            userId,
            $"test-access-{Guid.NewGuid():N}",
            sessionId,
            $"test-device-{Guid.NewGuid():N}");
        await scope.InsertActiveMatchAsync(userId, sessionId, opponentUnitId);

        var response = await store.ExecuteAsync(
            session,
            "finish",
            new JsonObject
            {
                ["result"] = new JsonObject
                {
                    ["point_user"] = 100L,
                    ["point_rival"] = 0L
                },
                ["round_logs"] = "malformed-round-logs"
            },
            null,
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        var balances = await assets.GetAssetsAsync(userId, CancellationToken.None);
        var counts = new PostgresKoikoiMissionCountStore(scope.Configuration);
        var wins = await counts.GetWinCountsAsync(userId, CancellationToken.None);
        var yaku = await counts.GetYakuAsync(userId, CancellationToken.None);
        Assert.True(long.Parse(response["koikoi_point"]!.GetValue<string>()) > 0);
        Assert.True(balances.MinigamePoint > 0);
        Assert.Equal(1L, wins[opponentUnitId]);
        Assert.DoesNotContain(opponentUnitId, yaku.Keys);
    }

    [Fact]
    public async Task FixedWinSkipCountsEverySkippedWinAndDoesNotReplayTwice()
    {
        await using var scope = await KoikoiMissionCountScope.CreateAsync();
        var players = new PostgresPlayerStore(scope.Configuration);
        await players.InitializeAsync(CancellationToken.None);
        var userId = await CreatePlayerAsync(players);
        var assets = new PostgresPlayerAssetStore(scope.Configuration);
        await assets.InitializeAsync(CancellationToken.None);

        var master = KoikoiMasterCatalog.LoadFromContentRoot(ServerContentRoot);
        var store = new PostgresKoikoiStore(
            scope.Configuration,
            master,
            KoikoiShopCatalog.LoadEmbedded(master),
            assets);
        var now = DateTimeOffset.UtcNow;
        var unitId = master.Units.First(unit => unit.IsOpen(now) && !unit.IsDuelist).UnitId;
        var session = new FriendSession(
            userId,
            $"test-access-{Guid.NewGuid():N}",
            $"test-{Guid.NewGuid():N}",
            $"test-device-{Guid.NewGuid():N}");
        await scope.InsertMatchAsync(userId, unitId, "finished", 15, 5, []);
        await store.ExecuteAsync(session, "top", new JsonObject(), null, now, CancellationToken.None);
        await scope.SetDailyStockAsync(
            userId,
            KoikoiGameSettingsProjectionPolicy.MaxDailyAmountMinigamePoint - 300);

        await assets.TransactAsync(new(userId, "koikoi-test-tickets", "tickets", "test", 0,
            [new(2201, OrdinaryBattleSkipGameSettingsProjectionPolicy.SkipTicketItemId, 3)], "{}", now), CancellationToken.None);

        var body = new JsonObject
        {
            ["minigame_koikoi_unit_id"] = (long)unitId,
            ["skip_num"] = 3L
        };
        const string operationId = "koikoi-mission-fixed-skip-idempotency";
        var first = await store.ExecuteAsync(
            session, "fixed_win_skip", body, operationId, now, CancellationToken.None);
        var replay = await store.ExecuteAsync(
            session, "fixed_win_skip", body, operationId, now, CancellationToken.None);

        var counts = new PostgresKoikoiMissionCountStore(scope.Configuration);
        var wins = await counts.GetWinCountsAsync(userId, CancellationToken.None);
        var bestPoints = await counts.GetBestWinningPointsAsync(userId, CancellationToken.None);
        Assert.Equal(first.ToJsonString(), replay.ToJsonString());
        Assert.Equal("300", first["get_minigame_point"]!.GetValue<string>());
        Assert.Equal(4L, wins[unitId]);
        Assert.Equal(45L, bestPoints[unitId]);
    }

    private static JsonObject PlayerAction(params int[] yakuIds) => new()
    {
        ["enabled_hands"] = new JsonArray(yakuIds
            .Select(id => (JsonNode?)new JsonObject { ["hand_id"] = id })
            .ToArray())
    };

    private static async Task<long> CreatePlayerAsync(PostgresPlayerStore players)
    {
        var pending = await players.GetOrCreatePendingAsync(
            $"koikoi-mission-{Guid.NewGuid():N}",
            CancellationToken.None);
        await players.MarkCreatedAsync(
            pending.UserId,
            pending.AccessToken,
            CancellationToken.None);
        var player = await players.LoginAsync(pending.UserId, CancellationToken.None);
        return player.UserId;
    }

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string FindProjectRoot()
    {
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrEmpty(configured)) return configured;
        foreach (var startingDirectory in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory()
                 })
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

        throw new DirectoryNotFoundException(
            "Could not locate the Lost Flag repository root from the test process.");
    }

    private sealed class KoikoiMissionCountScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private KoikoiMissionCountScope(
            string schemaConnectionString,
            string schemaName,
            IConfiguration configuration)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        public static async Task<KoikoiMissionCountScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_koikoi_mission_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var createSchema = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await createSchema.ExecuteNonQueryAsync();

                var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
                {
                    SearchPath = schemaName,
                    ApplicationName = schemaName
                }.ConnectionString;
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = connectionString
                    })
                    .Build();
                await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
                return new KoikoiMissionCountScope(
                    schemaConnectionString,
                    schemaName,
                    configuration);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public async Task InsertMatchAsync(
            long userId,
            int opponentUnitId,
            string outcome,
            int pointUser,
            int pointRival,
            int[] yakuIds)
        {
            var connectionString = Configuration.GetConnectionString("LostFlag")
                ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "INSERT INTO player_koikoi_matches (" +
                "match_id,user_id,session_id,minigame_koikoi_unit_id,difficulty,is_skip,is_first," +
                "deal_seed_x,deal_seed_y,deal_seed_z,deal_seed_w,ai_seed_x,ai_seed_y,ai_seed_z,ai_seed_w," +
                "started_at,completed_at,outcome,point_user,point_rival,granted_minigame_point,mission_yaku_ids) " +
                "VALUES (@match_id,@user_id,@session_id,@unit_id,1,FALSE,TRUE,1,2,3,4,5,6,7,8," +
                "@started_at,@completed_at,@outcome,@point_user,@point_rival,0,@yaku_ids);",
                connection);
            var completedAt = DateTimeOffset.UtcNow;
            command.Parameters.AddWithValue("match_id", Guid.NewGuid());
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("session_id", $"test-{Guid.NewGuid():N}");
            command.Parameters.AddWithValue("unit_id", opponentUnitId);
            command.Parameters.AddWithValue("started_at", completedAt.AddMinutes(-1));
            command.Parameters.AddWithValue("completed_at", completedAt);
            command.Parameters.AddWithValue("outcome", outcome);
            command.Parameters.AddWithValue("point_user", pointUser);
            command.Parameters.AddWithValue("point_rival", pointRival);
            command.Parameters.AddWithValue("yaku_ids", yakuIds);
            await command.ExecuteNonQueryAsync();
        }

        public async Task InsertActiveMatchAsync(
            long userId,
            string sessionId,
            int opponentUnitId)
        {
            var connectionString = Configuration.GetConnectionString("LostFlag")
                ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "INSERT INTO player_koikoi_matches (" +
                "match_id,user_id,session_id,minigame_koikoi_unit_id,difficulty,is_skip,is_first," +
                "deal_seed_x,deal_seed_y,deal_seed_z,deal_seed_w,ai_seed_x,ai_seed_y,ai_seed_z,ai_seed_w," +
                "started_at) " +
                "VALUES (@match_id,@user_id,@session_id,@unit_id,1,FALSE,TRUE,1,2,3,4,5,6,7,8,@started_at);",
                connection);
            command.Parameters.AddWithValue("match_id", Guid.NewGuid());
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("session_id", sessionId);
            command.Parameters.AddWithValue("unit_id", opponentUnitId);
            command.Parameters.AddWithValue("started_at", DateTimeOffset.UtcNow);
            await command.ExecuteNonQueryAsync();
        }

        public async Task SetDailyStockAsync(long userId, long amount)
        {
            var connectionString = Configuration.GetConnectionString("LostFlag")
                ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE player_koikoi_status SET daily_stock_minigame_point=@amount " +
                "WHERE user_id=@user_id;",
                connection);
            command.Parameters.AddWithValue("amount", amount);
            command.Parameters.AddWithValue("user_id", userId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async ValueTask DisposeAsync() =>
            await DropSchemaAsync(schemaConnectionString, schemaName);

        private static async Task DropSchemaAsync(
            string schemaConnectionString,
            string schemaName)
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
