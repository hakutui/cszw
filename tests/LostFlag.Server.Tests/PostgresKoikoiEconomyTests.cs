using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresKoikoiEconomyTests
{
    [Theory]
    [InlineData(6501, 1, 1)]
    [InlineData(6501, 2, 5)]
    [InlineData(6501, 3, 10)]
    [InlineData(8301, 1, 5)]
    [InlineData(8301, 2, 10)]
    [InlineData(8301, 3, 25)]
    public async Task NativeGrossAndEntryFeeUseFrozenDifficultyRate(int unit, int difficulty, int rate)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString);
        var before = await game.Balance();
        var start = await game.Start(unit, difficulty, "entry");
        Assert.Equal(before - 30 * rate, await game.Balance());
        Assert.Equal("3000", start["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        Assert.Equal(start.ToJsonString(), (await game.Start(unit, difficulty, "entry")).ToJsonString());
        var body = FinishBody(70, -10);
        var results = await Task.WhenAll(game.Call("finish", body, "settle"), game.Call("finish", body, "settle"));
        Assert.Equal(results[0].ToJsonString(), results[1].ToJsonString());
        Assert.Equal((70 * rate).ToString(), results[0]["koikoi_point"]!.ToString());
        Assert.Equal(before + 40 * rate, await game.Balance());
        Assert.Equal((3000 - 40 * rate).ToString(), results[0]["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        var rebuilt = new PostgresKoikoiStore(game.Configuration, game.Master, KoikoiShopCatalog.LoadEmbedded(game.Master), game.Assets);
        Assert.Equal(results[0].ToJsonString(), (await rebuilt.ExecuteAsync(game.Session, "finish", body, "settle", game.Now, CancellationToken.None)).ToJsonString());
        var points = await new PostgresKoikoiMissionCountStore(game.Configuration).GetBestWinningPointsAsync(game.Session.UserId, CancellationToken.None);
        Assert.Equal(70, points[unit]);
    }

    [Theory]
    [InlineData(101, 1, 5)]
    [InlineData(101, 2, 10)]
    [InlineData(101, 3, 25)]
    [InlineData(8301, 1, 5)]
    [InlineData(8301, 2, 10)]
    [InlineData(8301, 3, 25)]
    public async Task DuelistAutomaticSkipChargesOneTicketAndPreservesRate(int unit, int difficulty, int rate)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString, tickets: 1);
        var before = await game.Balance();
        var starts = await Task.WhenAll(game.Start(unit, difficulty, "duelist-auto", skip: true),
            game.Start(unit, difficulty, "duelist-auto", skip: true));
        Assert.Equal(starts[0].ToJsonString(), starts[1].ToJsonString());
        Assert.Equal(before - 30 * rate, await game.Balance());
        Assert.Equal("0", starts[0]["user_items"]!.AsArray().Single(x => x!["item_id"]!.ToString() == "30000006")!["item_num"]!.ToString());
        var finished = await game.Call("finish", FinishBody(70, -10), "duelist-settle");
        Assert.Equal(finished.ToJsonString(), (await game.Call("finish", FinishBody(70, -10), "duelist-settle")).ToJsonString());
        Assert.Equal((70 * rate).ToString(), finished["koikoi_point"]!.ToString());
        Assert.Equal(before + 40 * rate, await game.Balance());
        Assert.Equal((3000 - 40 * rate).ToString(), finished["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        var counts = await new PostgresKoikoiMissionCountStore(game.Configuration).GetWinCountsAsync(game.Session.UserId, CancellationToken.None);
        Assert.Equal(1, counts[unit]);
    }

    [Theory]
    [InlineData(101, 1)]
    [InlineData(101, 10)]
    [InlineData(8301, 1)]
    [InlineData(8301, 10)]
    public async Task DuelistFixedSkipUsesNormalRewardAndReplaysOnce(int unit, int count)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString, tickets: count);
        var before = await game.Balance();
        var results = await Task.WhenAll(game.Skip(unit, count, "duelist-fixed"), game.Skip(unit, count, "duelist-fixed"));
        Assert.Equal(results[0].ToJsonString(), results[1].ToJsonString());
        Assert.Equal((100 * count).ToString(), results[0]["get_minigame_point"]!.ToString());
        Assert.Equal(before + 100 * count, await game.Balance());
        Assert.Equal((3000 - 100 * count).ToString(), results[0]["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        Assert.Equal("0", results[0]["user_items"]!.AsArray().Single(x => x!["item_id"]!.ToString() == "30000006")!["item_num"]!.ToString());
        var counts = await new PostgresKoikoiMissionCountStore(game.Configuration).GetWinCountsAsync(game.Session.UserId, CancellationToken.None);
        Assert.Equal(count, counts[unit]);
        Assert.Equal("koikoi_insufficient_assets", (await Assert.ThrowsAsync<ProtocolException>(() => game.Skip(unit, 1))).Code);
        Assert.Equal(before + 100 * count, await game.Balance());
    }

    [Theory]
    [InlineData(101)]
    [InlineData(8301)]
    public async Task DuelistSkipFailuresKeepExistingMatchAndAssets(int unit)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString, tickets: 0);
        await game.Start(6501, 1);
        var before = await game.Balance();
        Assert.Equal("koikoi_insufficient_assets", (await Assert.ThrowsAsync<ProtocolException>(() => game.Skip(unit, 1))).Code);
        Assert.Equal("koikoi_insufficient_assets", (await Assert.ThrowsAsync<ProtocolException>(() => game.Start(unit, 3, skip: true))).Code);
        Assert.Equal(before, await game.Balance());
        Assert.Equal("70", (await game.Call("finish", FinishBody(70, -10)))["koikoi_point"]!.ToString());
        await game.SetUsed(3000);
        Assert.Equal("koikoi_skip_limit", (await Assert.ThrowsAsync<ProtocolException>(() => game.Skip(unit, 1))).Code);
    }

    [Fact]
    public async Task LossDrawRetireAndAbandonedEntryAreChargedExactlyOnce()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString);
        await game.SetUsed(500);
        var before = await game.Balance();
        await game.Start(6501, 2);
        await game.Call("finish", FinishBody(0, 60));
        Assert.Equal(before - 150, await game.Balance());
        Assert.Equal("2650", (await game.Call("top", new()))["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        await game.Start(6501, 2);
        await game.Call("finish", FinishBody(30, 30));
        Assert.Equal(before - 150, await game.Balance());
        await game.Start(6501, 2);
        await game.Call("retire", new(), "retire");
        await game.Call("retire", new(), "retire");
        Assert.Equal(before - 300, await game.Balance());
        await game.Start(6501, 1);
        await game.Start(6501, 1);
        Assert.Equal(before - 360, await game.Balance());
    }

    [Fact]
    public async Task LastWinMayExceedDailyCapThenPracticeIsFreeEvenAcrossReset()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString);
        await game.SetUsed(2950);
        var before = await game.Balance();
        await game.Start(8301, 3);
        var won = await game.Call("finish", FinishBody(70, -10));
        Assert.Equal("1750", won["koikoi_point"]!.ToString());
        Assert.Equal(before + 1000, await game.Balance());
        Assert.Equal("0", won["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        await game.Start(8301, 3);
        Assert.Equal(before + 1000, await game.Balance());
        game.Now = game.Now.AddDays(1);
        var practice = await game.Call("finish", FinishBody(90, -30));
        Assert.Equal("0", practice["koikoi_point"]!.ToString());
        Assert.Equal("3000", practice["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        Assert.Equal(before + 1000, await game.Balance());
    }

    [Fact]
    public async Task FixedSkipConsumesTicketsAndFinalWholeRewardWithoutDuplicateWins()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString, tickets: 1);
        await game.SetUsed(2950);
        var before = await game.Balance();
        var skipped = await game.Skip(6501, 1, "fixed");
        Assert.Equal(skipped.ToJsonString(), (await game.Skip(6501, 1, "fixed")).ToJsonString());
        Assert.Equal("100", skipped["get_minigame_point"]!.ToString());
        Assert.Equal(before + 100, await game.Balance());
        Assert.Equal("0", skipped["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        Assert.Equal("0", skipped["user_items"]!.AsArray().Single(x => x!["item_id"]!.ToString() == "30000006")!["item_num"]!.ToString());
        var counts = await new PostgresKoikoiMissionCountStore(game.Configuration).GetWinCountsAsync(game.Session.UserId, CancellationToken.None);
        Assert.Equal(1, counts[6501]);
        Assert.Equal("koikoi_skip_limit", (await Assert.ThrowsAsync<ProtocolException>(() => game.Skip(6501, 1))).Code);
    }

    [Fact]
    public async Task InsufficientTicketOrStakeRollsBackAndKeepsPreviousMatch()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString, tickets: 0, points: 0);
        await game.Start(6501, 1);
        var before = await game.Balance();
        Assert.Equal("koikoi_insufficient_assets", (await Assert.ThrowsAsync<ProtocolException>(() => game.Skip(6501, 1))).Code);
        Assert.Equal("koikoi_insufficient_assets", (await Assert.ThrowsAsync<ProtocolException>(() => game.Start(8301, 3))).Code);
        Assert.Equal(before, await game.Balance());
        Assert.Equal("70", (await game.Call("finish", FinishBody(70, -10)))["koikoi_point"]!.ToString());
    }

    [Fact]
    public async Task AutomaticSkipConsumesOneTicketOnStartAndReplaysOnce()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString, tickets: 1);
        var first = await game.Start(6501, 3, "auto", skip: true);
        Assert.Equal(first.ToJsonString(), (await game.Start(6501, 3, "auto", skip: true)).ToJsonString());
        Assert.Equal("0", first["user_items"]!.AsArray().Single(x => x!["item_id"]!.ToString() == "30000006")!["item_num"]!.ToString());
        Assert.Equal("700", (await game.Call("finish", FinishBody(70, -10)))["koikoi_point"]!.ToString());
    }

    [Fact]
    public async Task InconsistentFinalPointsAreRejectedWhileMalformedLogsRemainOptional()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString);
        await game.Start(6501, 1);
        var before = await game.Balance();
        Assert.Equal("invalid_koikoi_result", (await Assert.ThrowsAsync<ProtocolException>(() => game.Call("finish", FinishBody(70, 20)))).Code);
        Assert.Equal(before, await game.Balance());
        var valid = FinishBody(70, -10);
        valid["round_logs"] = "malformed";
        valid["hand_card_list"] = new JsonArray();
        Assert.Equal("70", (await game.Call("finish", valid))["koikoi_point"]!.ToString());
    }

    [Fact]
    public async Task FirstLossAndRetireRestoreFullAllowanceBelowZeroNetEarnings()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString);
        var before = await game.Balance();
        await game.Start(6501, 3);
        var lost = await game.Call("finish", FinishBody(0, 60));
        Assert.Equal(before - 300, await game.Balance());
        Assert.Equal("3300", lost["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        await game.Start(6501, 3);
        var retired = await game.Call("retire", new(), "first-retire");
        Assert.Equal(before - 600, await game.Balance());
        Assert.Equal("3600", retired["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        Assert.Equal(retired.ToJsonString(), (await game.Call("retire", new(), "first-retire")).ToJsonString());
        await game.Start(6501, 3);
        var recovered = await game.Call("finish", FinishBody(90, -30));
        Assert.Equal(before, await game.Balance());
        Assert.Equal("3000", recovered["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
    }

    [Fact]
    public async Task StaleDayStartAndFixedSkipRequireRefreshWithoutSpendingOrRetiring()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateAsync(scope.ConnectionString);
        await game.SetUsed(3000);
        await game.Start(8301, 3);
        var before = await game.Balance();
        game.Now = game.Now.AddDays(1);
        Assert.Equal("koikoi_allowance_refresh_required",
            (await Assert.ThrowsAsync<ProtocolException>(() => game.Start(8301, 3))).Code);
        Assert.Equal("koikoi_allowance_refresh_required",
            (await Assert.ThrowsAsync<ProtocolException>(() => game.Skip(6501, 1))).Code);
        Assert.Equal(before, await game.Balance());
        // Rejected entries leave the old free-practice match available to finish.
        Assert.Equal("0", (await game.Call("finish", FinishBody(90, -30)))["koikoi_point"]!.ToString());
        Assert.Equal("3000", (await game.Call("top", new()))["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        await game.Start(8301, 3);
        Assert.Equal(before - 750, await game.Balance());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedFinishAcceptsNativeNegativeRivalAndReplaysWithoutDoubleBonus(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        using var app = scope.CreateFactory();
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId);
        var assets = app.Services.GetRequiredService<PostgresPlayerAssetStore>();
        await Post("top", new(), "native-top");
        var before = (await assets.GetAssetsAsync(user, CancellationToken.None)).MinigamePoint;
        await Post("start", new()
        { ["minigame_koikoi_unit_id"] = 6501, ["difficulty"] = 2, ["is_skip"] = 0 }, "native-entry");
        Assert.Equal(before - 150, (await assets.GetAssetsAsync(user, CancellationToken.None)).MinigamePoint);
        var body = FinishBody(90, -30);
        body["hand_card_list"] = new JsonArray();
        var first = await Post("finish", body, "native-finish");
        var replay = await Post("finish", body, "native-finish");
        Assert.Equal("450", first["koikoi_point"]!.ToString());
        Assert.Equal(first["koikoi_point"]!.ToString(), replay["koikoi_point"]!.ToString());
        Assert.Equal("2700", first["user_koikoi_status"]!["daily_stock_minigame_point"]!.ToString());
        Assert.Equal(before + 300, (await assets.GetAssetsAsync(user, CancellationToken.None)).MinigamePoint);
        var points = await app.Services.GetRequiredService<IKoikoiMissionCountStore>()
            .GetBestWinningPointsAsync(user, CancellationToken.None);
        Assert.Equal(90, points[6501]);

        async Task<JsonObject> Post(string route, JsonObject body, string operation)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/minigamekoikoi/" + route,
                session.CryptoKey, body, session.UserId, session.AccessToken, session.SessionId,
                operationId: operation);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, session.CryptoKey);
        }
    }

    private static JsonObject FinishBody(long user, long rival) => new()
    { ["result"] = new JsonObject { ["point_user"] = user, ["point_rival"] = rival } };

    private static async Task<Game> CreateAsync(string connection, int tickets = 5, long points = 10_000)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = connection }).Build();
        var players = new PostgresPlayerStore(configuration);
        await players.InitializeAsync(CancellationToken.None);
        var pending = await players.GetOrCreatePendingAsync($"koikoi-{Guid.NewGuid():N}", CancellationToken.None);
        await players.MarkCreatedAsync(pending.UserId, pending.AccessToken, CancellationToken.None);
        var assets = new PostgresPlayerAssetStore(configuration);
        await assets.InitializeAsync(CancellationToken.None);
        var master = KoikoiMasterCatalog.LoadFromContentRoot(Path.Combine(
            Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH") ?? Directory.GetCurrentDirectory(), "src", "LostFlag.Server"));
        var game = new Game(configuration, master, assets,
            new(pending.UserId, pending.AccessToken, Guid.NewGuid().ToString("N"), pending.DeviceUuid));
        await game.Call("top", new());
        var grants = new List<PlayerAssetMutation>();
        if (points > 0) grants.Add(new(6000, 0, points));
        if (tickets > 0) grants.Add(new(2201, OrdinaryBattleSkipGameSettingsProjectionPolicy.SkipTicketItemId, tickets));
        if (grants.Count > 0)
            await assets.TransactAsync(new(pending.UserId, "test-seed", "test-seed", "test", 0, grants, "{}", game.Now), CancellationToken.None);
        return game;
    }

    private sealed class Game(IConfiguration configuration, KoikoiMasterCatalog master, PostgresPlayerAssetStore assets, FriendSession session)
    {
        public IConfiguration Configuration => configuration;
        public KoikoiMasterCatalog Master => master;
        public PostgresPlayerAssetStore Assets => assets;
        public FriendSession Session => session;
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public TimeProvider? ShopClock { get; set; }
        public Task<JsonObject> Call(string route, JsonObject body, string? operation = null) =>
            new PostgresKoikoiStore(configuration, master, KoikoiShopCatalog.LoadEmbedded(master), assets, ShopClock)
                .ExecuteAsync(session, route, body, operation, Now, CancellationToken.None);
        public Task<JsonObject> Start(int unit, int difficulty, string? operation = null, bool skip = false) => Call("start", new()
        { ["minigame_koikoi_unit_id"] = (long)unit, ["difficulty"] = (long)difficulty, ["is_skip"] = skip ? 1L : 0L }, operation);
        public Task<JsonObject> Skip(int unit, int count, string? operation = null) => Call("fixed_win_skip", new()
        { ["minigame_koikoi_unit_id"] = (long)unit, ["skip_num"] = (long)count }, operation);
        public async Task<long> Balance() => (await assets.GetAssetsAsync(session.UserId, CancellationToken.None)).MinigamePoint;
        public async Task SetUsed(long amount)
        {
            await using var connection = new NpgsqlConnection(configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("UPDATE player_koikoi_status SET daily_stock_minigame_point=@amount WHERE user_id=@u", connection);
            command.Parameters.AddWithValue("amount", amount);
            command.Parameters.AddWithValue("u", session.UserId);
            await command.ExecuteNonQueryAsync();
        }
    }
}
