using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostCommitProjectionTests(LostFlagFactory baseFactory) : IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task OpenedDirectoryFailureAfterHandlerCannotInvalidateCommittedResponse(string prefix)
    {
        var projectionClock = new FailingClock();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<OpenedEventIdsProjectionService>();
            services.AddSingleton(sp => new OpenedEventIdsProjectionService(
                sp.GetRequiredService<RecoveredRaidCatalog>(), sp.GetRequiredService<RecoveredTotalWarCatalog>(),
                sp.GetRequiredService<RecoveredEventCatalog>(), sp.GetRequiredService<EventReleaseProjectionService>(),
                sp.GetRequiredService<IOptions<EventOptions>>(), sp.GetRequiredService<IOptions<GameplayPublicationOptions>>(),
                projectionClock));
        }));
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var pending = await store.GetOrCreatePendingAsync("post-commit-" + Guid.NewGuid(), default);
        await store.MarkCreatedAsync(pending.UserId, pending.AccessToken, default);
        var player = await store.LoginAsync(pending.UserId, default);
        var expected = await factory.Services.GetRequiredService<OpenedEventIdsProjectionService>().BuildAsync(default);
        var committed = false;
        var context = Context(factory.Services, prefix, player);
        var result = await ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session,
            factory.Services.GetRequiredService<ProtocolCodec>(), store, (_, _) =>
            {
                committed = true;
                projectionClock.Unavailable = true;
                return Task.FromResult(new FlowResponse(new JsonObject { ["committed"] = "1" }, player));
            }, NullLoggerFactory.Instance);
        await result.ExecuteAsync(context);
        Assert.True(committed);
        context.Response.Body.Position = 0;
        var envelope = JsonNode.Parse(await new StreamReader(context.Response.Body).ReadToEndAsync())!.AsObject();
        var body = JsonNode.Parse(new ProtocolCrypto(TestMessageCipher.Instance).Decrypt(envelope["body"]!.GetValue<string>(), player.CryptoKey))!;
        Assert.Equal("1", body["committed"]!.ToString());
        Assert.True(JsonNode.DeepEquals(expected, body["opened_event_ids"]));

        // The next request must reject before its handler can mutate, while
        // retaining the directory dependency instead of silently dropping it.
        committed = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ProtocolEndpointExecutor.ExecuteAsync(
            Context(factory.Services, prefix, player), ProtocolKeyMode.Session,
            factory.Services.GetRequiredService<ProtocolCodec>(), store, (_, _) =>
            {
                committed = true;
                return Task.FromResult(new FlowResponse(new JsonObject(), player));
            }, NullLoggerFactory.Instance));
        Assert.False(committed);
    }

    [Fact]
    public async Task PresentReceiptAndReplayUseCurrentCountsWithoutDownstreamQueries()
    {
        var players = new InMemoryPlayerStore();
        var pending = await players.GetOrCreatePendingAsync("receipt-projection", default);
        await players.MarkCreatedAsync(pending.UserId, pending.AccessToken, default);
        var player = await players.LoginAsync(pending.UserId, default);
        var now = PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        var assets = new InMemoryBattleSettlementStore();
        var inner = new InMemoryPresentboxStore(assets);
        var gift = (await inner.DeliverAsync(Gift(player.UserId, "first", now), default)).Item!;
        var flow = new PresentboxFlowService(players, new NoPostReceiveReads(inner), TimeProvider.System);
        var request = new ProtocolRequest(new ProtocolHeader
        {
            SessionId = player.SessionId, AccessToken = player.AccessToken
        }, new JsonObject { ["slots"] = new JsonArray(gift.SlotId),
            ["posted_time_latest"] = PresentboxPolicy.FormatProtocolTime(now) }, true, player.CryptoKey, player)
        { OperationId = "receive-once" };
        var first = await flow.ReceiveAsync(request, default);
        Assert.Equal("0", first.Body["notifications"]![0]!["data"]![0]!["count"]!.ToString());
        await inner.DeliverAsync(Gift(player.UserId, "second", now), default);
        var replay = await flow.ReceiveAsync(request, default);
        Assert.Equal("1", replay.Body["notifications"]![0]!["data"]![0]!["count"]!.ToString());
        Assert.True(JsonNode.DeepEquals(first.Body["received_slots"], replay.Body["received_slots"]));
        Assert.IsType<JsonArray>(replay.Body["information_ids"]);
        Assert.Equal(10, (await assets.GetAssetsAsync(player.UserId, default)).FreeCoin);
    }

    private static PresentboxDeliveryCommand Gift(long user, string key, DateTimeOffset now) =>
        new(user, key, "test", 1, 1002, 0, 10, "gift", now, now.AddDays(1), null);

    private static DefaultHttpContext Context(IServiceProvider services, string prefix, PlayerRecord player)
    {
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var encrypted = crypto.Encrypt("{}", player.CryptoKey);
        var bytes = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0", ["res_version"] = "test", ["user_id"] = player.UserId.ToString(),
                ["access_token"] = player.AccessToken, ["session_id"] = player.SessionId,
                ["crypto_key"] = player.CryptoKey, ["device_type"] = "1", ["hash"] = crypto.ComputeHash(encrypted)
            }, ["body"] = encrypted
        }.ToJsonString());
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = prefix + "/test/committed";
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class FailingClock : TimeProvider
    {
        public bool Unavailable { get; set; }
        public override DateTimeOffset GetUtcNow() => Unavailable
            ? throw new InvalidOperationException("projection unavailable") : DateTimeOffset.UtcNow;
    }

    private sealed class NoPostReceiveReads(IPresentboxStore inner) : IPresentboxStore
    {
        public string ProviderName => inner.ProviderName;
        public Task<PresentboxReceiveResult> ReceiveAsync(PresentboxReceiveCommand command, CancellationToken ct) => inner.ReceiveAsync(command, ct);
        public Task<int> CountPendingAsync(long user, DateTimeOffset now, CancellationToken ct) => throw new InvalidOperationException("downstream count unavailable");
        public Task<IReadOnlyList<int>> ListUnreadLossNoticeIdsAsync(long user, DateTimeOffset now, CancellationToken ct) => throw new InvalidOperationException("downstream notices unavailable");
        public Task InitializeAsync(CancellationToken ct) => inner.InitializeAsync(ct);
        public Task<int> RefreshAndCountPendingAsync(long user, DateTimeOffset now, CancellationToken ct) => inner.RefreshAndCountPendingAsync(user, now, ct);
        public Task<IReadOnlyList<PresentboxLossNotice>> ListLossNoticesAsync(long user, DateTimeOffset now, CancellationToken ct) => inner.ListLossNoticesAsync(user, now, ct);
        public Task MarkLossNoticeReadAsync(long user, int id, DateTimeOffset version, DateTimeOffset now, CancellationToken ct) => inner.MarkLossNoticeReadAsync(user, id, version, now, ct);
        public Task ExpireAsync(DateTimeOffset now, CancellationToken ct) => inner.ExpireAsync(now, ct);
        public Task<PresentboxPage> ListAsync(long user, int offset, bool asc, string snapshot, DateTimeOffset now, CancellationToken ct) => inner.ListAsync(user, offset, asc, snapshot, now, ct);
        public Task<IReadOnlyList<PresentboxItem>> ListHolidayLettersAsync(long user, DateTimeOffset now, CancellationToken ct) => inner.ListHolidayLettersAsync(user, now, ct);
        public Task<PresentboxDeliveryResult> DeliverAsync(PresentboxDeliveryCommand command, CancellationToken ct) => inner.DeliverAsync(command, ct);
        public Task<IReadOnlyList<PresentboxItem>> DeliverBatchAsync(IReadOnlyList<PresentboxDeliveryCommand> commands, PresentboxBatchAuditCommand? audit, CancellationToken ct) => inner.DeliverBatchAsync(commands, audit, ct);
    }
}
