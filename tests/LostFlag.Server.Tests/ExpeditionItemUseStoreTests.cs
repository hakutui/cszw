using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class ExpeditionItemUseStoreTests
{
    [Theory]
    [InlineData(1, 0, 3_600, false)]
    [InlineData(1, 9_000, 1_800, true)]
    public async Task InMemoryUseItemsAppliesOneHourAndClampsTheFinalUse(
        int amount,
        int usedAfterSeconds,
        int expectedReduction,
        bool expectedClaimable)
    {
        const long userId = 61_001;
        var scope = CreateInMemoryStore(itemCount: 4);
        var store = scope.Store;
        var acceptedAtUtc = new DateTimeOffset(2031, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var accepted = await store.AcceptAsync(
            AcceptCommand(userId, acceptedAtUtc),
            CancellationToken.None);
        var usedAtUtc = acceptedAtUtc.AddSeconds(usedAfterSeconds);

        var result = await store.UseItemsAsync(
            UseCommand(userId, amount, "in-memory-success", usedAtUtc),
            CancellationToken.None);

        Assert.False(result.Replayed);
        using var response = JsonDocument.Parse(result.ResponseJson);
        Assert.True(response.RootElement.TryGetProperty("user_expedition_requests", out _));
        Assert.False(response.RootElement.TryGetProperty("user_items", out _));
        var state = await store.GetAsync(userId, usedAtUtc, CancellationToken.None);
        Assert.NotNull(state);
        Assert.Equal(expectedReduction, state!.ReducedTime);
        Assert.Equal(accepted.State.EndAtUtc.AddSeconds(-expectedReduction), state.EndAtUtc);
        Assert.Equal(expectedClaimable, state.Status == ExpeditionLifecycleStatus.Claimable);
        Assert.Equal(4 - amount, ItemCount(
            await scope.Assets.GetAssetsAsync(userId, CancellationToken.None)));
    }

    [Fact]
    public async Task InMemoryUseItemsReplaysExplicitIdsAndExpiresLegacyRetries()
    {
        const long userId = 61_002;
        var scope = CreateInMemoryStore(itemCount: 4);
        var store = scope.Store;
        var acceptedAtUtc = new DateTimeOffset(2031, 1, 3, 3, 4, 5, TimeSpan.Zero);
        await store.AcceptAsync(AcceptCommand(userId, acceptedAtUtc), CancellationToken.None);

        var first = await store.UseItemsAsync(
            UseCommand(userId, 1, "same-id", acceptedAtUtc),
            CancellationToken.None);
        var replay = await store.UseItemsAsync(
            UseCommand(userId, 1, "same-id", acceptedAtUtc.AddMinutes(5)),
            CancellationToken.None);
        var conflict = await Assert.ThrowsAsync<ExpeditionStateException>(
            () => store.UseItemsAsync(
                UseCommand(userId, 1, "same-id", acceptedAtUtc, "different-fingerprint"),
                CancellationToken.None));
        var second = await store.UseItemsAsync(
            UseCommand(userId, 1, null, acceptedAtUtc.AddMinutes(5), "headerless"),
            CancellationToken.None);
        var immediateRetry = await store.UseItemsAsync(
            UseCommand(userId, 1, null, acceptedAtUtc.AddMinutes(5).AddSeconds(2), "headerless"),
            CancellationToken.None);
        var third = await store.UseItemsAsync(
            UseCommand(userId, 1, null, acceptedAtUtc.AddMinutes(10), "headerless"),
            CancellationToken.None);

        Assert.False(first.Replayed);
        Assert.True(replay.Replayed);
        Assert.Equal(first.ResponseJson, replay.ResponseJson);
        Assert.Equal("expedition_item_use_replay_conflict", conflict.Code);
        Assert.False(second.Replayed);
        Assert.True(immediateRetry.Replayed);
        Assert.Equal(second.ResponseJson, immediateRetry.ResponseJson);
        Assert.False(third.Replayed);
        var state = await store.GetAsync(userId, acceptedAtUtc.AddMinutes(10), CancellationToken.None);
        Assert.NotNull(state);
        Assert.Equal(10_200, state!.ReducedTime);
        Assert.Equal(1, ItemCount(await scope.Assets.GetAssetsAsync(userId, CancellationToken.None)));
    }

    [Theory]
    [InlineData(0, ExpeditionItemUsePolicy.SupportedItemId, 1, "expedition_item_use_invalid")]
    [InlineData(1, 14_000_003, 1, "expedition_item_use_unsupported_item")]
    [InlineData(4, ExpeditionItemUsePolicy.SupportedItemId, 1, "expedition_item_use_excess_quantity")]
    [InlineData(1, ExpeditionItemUsePolicy.SupportedItemId, 0, "expedition_item_use_insufficient_item")]
    public async Task InMemoryUseItemsRejectsInvalidOrInsufficientRequestsWithoutChanges(
        int amount,
        long itemId,
        int itemCount,
        string expectedCode)
    {
        const long userId = 61_003;
        var scope = CreateInMemoryStore(itemCount);
        var store = scope.Store;
        var acceptedAtUtc = new DateTimeOffset(2031, 1, 4, 3, 4, 5, TimeSpan.Zero);
        var accepted = await store.AcceptAsync(
            AcceptCommand(userId, acceptedAtUtc),
            CancellationToken.None);
        var beforeAssets = await scope.Assets.GetAssetsAsync(userId, CancellationToken.None);

        var error = await Assert.ThrowsAsync<ExpeditionStateException>(
            () => store.UseItemsAsync(
                UseCommand(userId, amount, "invalid", acceptedAtUtc, "invalid", itemId),
                CancellationToken.None));

        Assert.Equal(expectedCode, error.Code);
        var state = await store.GetAsync(userId, acceptedAtUtc, CancellationToken.None);
        Assert.Equal(accepted.State.EndAtUtc, state!.EndAtUtc);
        Assert.Equal(0, state.ReducedTime);
        Assert.Equal(
            ItemCount(beforeAssets),
            ItemCount(await scope.Assets.GetAssetsAsync(userId, CancellationToken.None)));
        Assert.Empty(await scope.Assets.ListAssetLedgerAsync(userId, CancellationToken.None));
    }

    [Fact]
    public async Task InMemoryUseItemsRollsBackWhenTheResponseFactoryThrows()
    {
        const long userId = 61_004;
        var scope = CreateInMemoryStore(itemCount: 1);
        var store = scope.Store;
        var acceptedAtUtc = new DateTimeOffset(2031, 1, 5, 3, 4, 5, TimeSpan.Zero);
        var accepted = await store.AcceptAsync(
            AcceptCommand(userId, acceptedAtUtc),
            CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.UseItemsAsync(
                UseCommand(
                    userId,
                    1,
                    "response-failure",
                    acceptedAtUtc,
                    responseFactory: _ => throw new InvalidOperationException("factory failed")),
                CancellationToken.None));

        var unchanged = await store.GetAsync(userId, acceptedAtUtc, CancellationToken.None);
        Assert.Equal(accepted.State.EndAtUtc, unchanged!.EndAtUtc);
        Assert.Equal(1, ItemCount(await scope.Assets.GetAssetsAsync(userId, CancellationToken.None)));
        Assert.Empty(await scope.Assets.ListAssetLedgerAsync(userId, CancellationToken.None));

        var completed = await store.UseItemsAsync(
            UseCommand(userId, 1, "response-failure", acceptedAtUtc),
            CancellationToken.None);
        Assert.False(completed.Replayed);
    }

    private static InMemoryScope CreateInMemoryStore(int itemCount)
    {
        var assets = new InMemoryBattleSettlementStore(
            initialAssetsFactory: _ => new PlayerAssetBalances(
                0,
                0,
                0,
                [new PlayerAssetItemBalance(
                    ExpeditionItemUsePolicy.SupportedItemId,
                    itemCount)]));
        return new InMemoryScope(new InMemoryExpeditionStore(assets), assets);
    }

    private static ExpeditionAcceptCommand AcceptCommand(long userId, DateTimeOffset acceptedAtUtc) =>
        new(
            userId,
            userId,
            1,
            "[]",
            $"accept-{acceptedAtUtc.ToUnixTimeSeconds()}",
            RewardReleaseCatalog.Revision,
            acceptedAtUtc);

    private static ExpeditionUseItemsCommand UseCommand(
        long userId,
        int amount,
        string? operationId,
        DateTimeOffset usedAtUtc,
        string requestFingerprint = "use-items",
        long itemId = ExpeditionItemUsePolicy.SupportedItemId,
        Func<ExpeditionItemUseOutcome, string>? responseFactory = null) =>
        new(
            userId,
            [new ExpeditionItemUseSelection(userId, itemId, amount)],
            operationId,
            requestFingerprint,
            usedAtUtc,
            responseFactory ?? ResponseJson);

    private static string ResponseJson(ExpeditionItemUseOutcome outcome) =>
        JsonSerializer.Serialize(new
        {
            user_expedition_requests = outcome.Requests.Select(request => new
            {
                auth_id = request.AuthId,
                request_id = request.RequestId,
                end_at = request.EndAtUtc,
                reduced_time = request.ReducedTime
            })
        });

    private static long ItemCount(PlayerAssetBalances assets) =>
        assets.Items.SingleOrDefault(item =>
            item.ItemId == ExpeditionItemUsePolicy.SupportedItemId)?.Amount ?? 0;

    private sealed record InMemoryScope(
        InMemoryExpeditionStore Store,
        InMemoryBattleSettlementStore Assets);

    private sealed class PostgresScope : IAsyncDisposable
    {
        private PostgresScope(
            string schemaName,
            string schemaConnectionString,
            IConfiguration configuration,
            PostgresPlayerStore playerStore,
            PostgresPlayerAssetStore assetStore,
            PostgresExpeditionStore store)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            Configuration = configuration;
            PlayerStore = playerStore;
            AssetStore = assetStore;
            Store = store;
        }

        private readonly string schemaName;
        private readonly string schemaConnectionString;

        public IConfiguration Configuration { get; }

        public PostgresPlayerStore PlayerStore { get; }

        public PostgresPlayerAssetStore AssetStore { get; }

        public PostgresExpeditionStore Store { get; }

        public static async Task<PostgresScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_expedition_item_use_{Guid.NewGuid():N}";
            await using (var connection = new NpgsqlConnection(schemaConnectionString))
            {
                await connection.OpenAsync();
                await using var createSchema = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await createSchema.ExecuteNonQueryAsync();
            }

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = new NpgsqlConnectionStringBuilder(
                            schemaConnectionString)
                        {
                            SearchPath = schemaName
                        }.ConnectionString
                    })
                .Build();
            await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
            var playerStore = new PostgresPlayerStore(configuration);
            var assetStore = new PostgresPlayerAssetStore(configuration);
            var store = new PostgresExpeditionStore(configuration, assetStore);
            await playerStore.InitializeAsync(CancellationToken.None);
            await assetStore.InitializeAsync(CancellationToken.None);
            await store.InitializeAsync(CancellationToken.None);
            return new PostgresScope(
                schemaName,
                schemaConnectionString,
                configuration,
                playerStore,
                assetStore,
                store);
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var dropSchema = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await dropSchema.ExecuteNonQueryAsync();
        }
    }
}
