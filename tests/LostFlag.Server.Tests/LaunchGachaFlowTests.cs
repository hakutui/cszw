using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class EventBackendControlIntegrationTests
{
    [Theory]
    [InlineData("/api", 30001)] [InlineData("/api0000", 30001)]
    [InlineData("/api", 30002)] [InlineData("/api0000", 30003)]
    [InlineData("/api", 30003)]
    [InlineData("/api", 30008)] [InlineData("/api0000", 30009)]
    [InlineData("/api", 30011)] [InlineData("/api0000", 30012)]
    [InlineData("/api", 30019)] [InlineData("/api0000", 30020)]
    [InlineData("/api", 90010)] [InlineData("/api0000", 90010)]
    public async Task LaunchGachaEncryptedTopPrizePlayRetireAndReplay(string prefix, int poolId)
    {
        // Protocol fixture only: real economics/concurrency are covered separately in PG.
        var monitor = new LaunchOptionsMonitor();
        var pityMonitor = new PickupPityOptionsMonitor();
        var store = new LaunchProtocolStore();
        var jadeBalance = new TubeJadeBalanceReader();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            ConfigureBackendControlledEventFixture(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IOptionsMonitor<GachaOptions>>();
                services.AddSingleton<IOptionsMonitor<GachaOptions>>(pityMonitor);
                // This gacha fixture does not exercise registration gifts.

                services.RemoveAll<LaunchGachaPublicationService>();
                services.AddSingleton(sp => new LaunchGachaPublicationService(
                    sp.GetRequiredService<LaunchGachaCatalog>(), monitor, _ => true));
                services.RemoveAll<INormalGachaAlphaStore>();
                services.AddSingleton<INormalGachaAlphaStore>(store);
                services.RemoveAll<IPlayerAssetReader>();
                services.AddSingleton<IPlayerAssetReader>(jadeBalance);
            });
        });
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var tutorial = await protocol.PostEncryptedAsync(prefix + "/gacha/play", session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 }, session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, tutorial.StatusCode);
        var pool = app.Services.GetRequiredService<LaunchGachaCatalog>().Find(poolId)!;
        var now = DateTimeOffset.UtcNow;
        var releases = app.Services.GetRequiredService<IEventReleaseStore>();
        var eventGroupId = pool.EventGroupId == 0 ? 1 : pool.EventGroupId;
        var stages = app.Services.GetRequiredService<RecoveredEventCatalog>().Groups.Single(g => g.EventGroupId == eventGroupId).Stages.Select(s => s.StageId).ToArray();
        if (eventGroupId == 1)
            stages = app.Services.GetRequiredService<EventNativeCombatDependencyLedgerCatalog>().RuntimePublishedStageIds.ToArray();
        var eventRevision = await releases.CreateProtocolVerifiedRevisionAsync(eventGroupId, now.AddMinutes(-20), CancellationToken.None, publishedStageIds: stages);
        var deployment = await releases.PublishAsync(eventRevision.RevisionId, now.AddMinutes(-10), now.AddHours(2), now.AddMinutes(-5), CancellationToken.None);
        var content = await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            "launch-protocol-" + poolId, eventRevision.RevisionId.ToString("D"), now.AddMinutes(-4), CancellationToken.None);
        monitor.Value = new LaunchGachaOptions { Pools = [new LaunchGachaSchedule
        {
            PoolId = poolId, Enabled = true, StartsAtUtc = now.AddMinutes(-3), EndsAtUtc = now.AddHours(1),
            ActivityRevisionId = pool.EventGroupId == 0 ? Guid.Empty : eventRevision.RevisionId, PoolRevision = pool.PoolRevision,
            IndependentOfActivity = pool.EventGroupId == 0, ContentReleaseId = content.Snapshot.ReleaseId,
            MasterRevision = content.Snapshot.MasterRevision, ResourceRevision = content.Snapshot.ResourceRevision
        }] };
        async Task<ProtocolHttpResponse> Send(string route, JsonObject body, string? operation = null) =>
            await protocol.PostEncryptedAsync(prefix + "/gacha/" + route, session.CryptoKey,
                body, session.UserId, session.AccessToken, session.SessionId, operationId: operation);
        var top = await Send("top", new());
        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        var topRow = protocol.DecryptResponseBody(top, session.CryptoKey)["gachas"]!.AsArray()
            .Single(g => g!["gacha_id"]!.GetValue<string>() == poolId.ToString(CultureInfo.InvariantCulture))!;
        Assert.Equal(new[] { (poolId * 100 + 1).ToString(), (poolId * 100 + 2).ToString() },
            topRow["buttons"]!.AsArray().Select(b => b!["id"]!.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(topRow["override_period_end_time"]!.GetValue<string>()));
        var list = await Send("prize_list", new() { ["user_id"] = int.Parse(session.UserId), ["gacha_id"] = poolId });
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var group = Assert.Single(protocol.DecryptResponseBody(list, session.CryptoKey)["box_groups"]!.AsArray())!;
        Assert.Equal(pool.BoxGroupId.ToString(), group["gacha_box_group_id"]!.GetValue<string>());
        Assert.Equal(pool.Boxes.Count, group["boxes"]!.AsArray().Count);
        Assert.Equal(100m, group["boxes"]!.AsArray().Sum(b => decimal.Parse(b!["percent"]!.GetValue<string>(), CultureInfo.InvariantCulture)));
        if (poolId == 30001)
        {
            var boxes = group["boxes"]!.AsArray();
            Assert.Equal(new[] { "3.0000", "8.0000", "29.0000", "4.0000", "12.0000", "44.0000" },
                boxes.Select(b => b!["percent"]!.GetValue<string>()));
            Assert.Equal(47, boxes.Sum(b => b!["prizes"]!.AsArray().Count));
            var pickup = boxes[0]!["prizes"]!.AsArray().Where(p => p!["any_id"]!.GetValue<string>() is "701" or "1801").ToArray();
            Assert.Equal(2, pickup.Length);
            Assert.All(pickup, p => Assert.Equal("0.6667", p!["percent"]!.GetValue<string>()));
        }
        var drawBody = new JsonObject { ["gacha_button_id"] = poolId * 100 + 1 };
        pityMonitor.Value = new GachaOptions { EnablePickupPity = true };
        var draw = await Send("play", drawBody, "launch-first");
        Assert.Equal(HttpStatusCode.OK, draw.StatusCode);
        Assert.True(store.LastPityEnabled);
        var first = protocol.DecryptResponseBody(draw, session.CryptoKey);
        Assert.Single(first["prizes"]!.AsArray());
        Assert.Equal("5700", first["user_deposit_amount"]!["free_coin"]!.GetValue<string>());
        Assert.False(first.ContainsKey("lf_gacha_presentation"));
        pityMonitor.Value = new GachaOptions { EnablePickupPity = false };
        store.WithTubeJade = poolId == 30003;
        jadeBalance.Amount = store.WithTubeJade ? 900 : 0;
        var ten = await Send("play", new() { ["gacha_button_id"] = poolId * 100 + 2 }, "launch-ten");
        Assert.Equal(HttpStatusCode.OK, ten.StatusCode);
        Assert.False(store.LastPityEnabled);
        var tenBody = protocol.DecryptResponseBody(ten, session.CryptoKey);
        var nativePrizes = tenBody["prizes"]!.AsArray();
        Assert.Equal(10, nativePrizes.Count(p => p!["original_uq"]!.ToString() == string.Empty));
        Assert.Equal(store.WithTubeJade ? 28 : 10, nativePrizes.Count);
        Assert.Equal(store.WithTubeJade ? 9 : 0, nativePrizes.Count(p => p!["any_type"]!.ToString() == "1050"));
        Assert.Equal(store.WithTubeJade ? "900" : "0", tenBody["user_status"]!["gacha_reduction_point"]!.ToString());
        jadeBalance.Amount = 0;
        Assert.Equal("3000", tenBody["user_deposit_amount"]!["free_coin"]!.GetValue<string>());
        var cross = await Send("play", new() { ["gacha_button_id"] = poolId * 100 + 2 }, "launch-first");
        Assert.Equal(HttpStatusCode.BadRequest, cross.StatusCode);
        monitor.Value = new LaunchGachaOptions();
        Assert.DoesNotContain(protocol.DecryptResponseBody(await Send("top", new()), session.CryptoKey)["gachas"]!.AsArray(),
            p => p!["gacha_id"]!.GetValue<string>() == poolId.ToString());
        Assert.Equal(HttpStatusCode.BadRequest, (await Send("play", drawBody, "new-after-close")).StatusCode);
        await releases.RetireAsync(deployment.DeploymentId, DateTimeOffset.UtcNow, CancellationToken.None);
        var replay = await Send("play", drawBody, "launch-first");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayBody = protocol.DecryptResponseBody(replay, session.CryptoKey);
        // Availability of event entrypoints is a live common response field;
        // the frozen draw itself must remain identical after the event retires.
        Assert.Empty(replayBody["opened_event_ids"]!.AsArray());
        var frozen = first.DeepClone().AsObject();
        frozen.Remove("opened_event_ids");
        replayBody.Remove("opened_event_ids");
        Assert.True(JsonNode.DeepEquals(frozen, replayBody));
        Assert.Equal(2, store.NewOrders);
        if (store.WithTubeJade)
        {
            jadeBalance.Amount = 500;
            var jadeReplay = protocol.DecryptResponseBody(await Send("play",
                new() { ["gacha_button_id"] = poolId * 100 + 2 }, "launch-ten"), session.CryptoKey);
            Assert.True(JsonNode.DeepEquals(tenBody["prizes"], jadeReplay["prizes"]));
            Assert.Equal("500", jadeReplay["user_status"]!["gacha_reduction_point"]!.ToString());
        }
        jadeBalance.Amount = 1700;
        var laterBalance = protocol.DecryptResponseBody(await Send("play", drawBody, "launch-first"), session.CryptoKey);
        Assert.Equal("1700", laterBalance["user_status"]!["gacha_reduction_point"]!.ToString());
        jadeBalance.Amount = 0;
        var spent = protocol.DecryptResponseBody(await Send("play", drawBody, "launch-first"), session.CryptoKey);
        Assert.Equal("0", spent["user_status"]!["gacha_reduction_point"]!.ToString());
        Assert.Equal(2, store.NewOrders);
    }

    private sealed class TubeJadeBalanceReader : IPlayerAssetReader
    {
        public long Amount { get; set; }
        public Task<PlayerAssetBalances> GetAssetsAsync(long userId, CancellationToken ct) =>
            Task.FromResult(PlayerAssetBalances.Empty with { GachaReductionPoint = Amount });
    }

    private sealed class PickupPityOptionsMonitor : IOptionsMonitor<GachaOptions>
    {
        public GachaOptions Value { get; set; } = new();
        public GachaOptions CurrentValue => Value;
        public GachaOptions Get(string? name) => Value;
        public IDisposable? OnChange(Action<GachaOptions, string?> listener) => null;
    }

    private sealed class LaunchOptionsMonitor : IOptionsMonitor<LaunchGachaOptions>
    {
        public LaunchGachaOptions Value { get; set; } = new();
        public LaunchGachaOptions CurrentValue => Value;
        public LaunchGachaOptions Get(string? name) => Value;
        public IDisposable? OnChange(Action<LaunchGachaOptions, string?> listener) => null;
    }
    private sealed class LaunchProtocolStore : INormalGachaAlphaStore
    {
        private readonly Dictionary<string, NormalGachaAlphaSettlementResult> orders = [];
        public int NewOrders { get; private set; }
        public bool LastPityEnabled { get; private set; }
        public bool WithTubeJade { get; set; }
        public string ProviderName => "ProtocolTestOnly";
        public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<NormalGachaAlphaSettlementResult?> ReplayAsync(NormalGachaReplayRequest request, CancellationToken ct)
        {
            if (request.OperationId is null || !orders.TryGetValue(request.OperationId, out var saved))
                return Task.FromResult<NormalGachaAlphaSettlementResult?>(null);
            return Task.FromResult<NormalGachaAlphaSettlementResult?>(saved.Settlement!.ButtonId == request.ButtonId
                ? saved with { Status = NormalGachaAlphaSettlementStatus.Replayed }
                : new(NormalGachaAlphaSettlementStatus.Conflict, null, null));
        }
        public Task<NormalGachaAlphaSettlementResult> SettleAsync(NormalGachaAlphaSettleCommand command, CancellationToken ct)
        {
            NormalGachaAlphaPolicy.ValidateCommand(command);
            LastPityEnabled = command.EnablePickupPity;
            Assert.Equal(command.EnablePickupPity, command.PickupDrawFactory is not null);
            var prizes = NormalGachaAlphaPolicy.ResolveDrawPrizes(command).Select((p, i) => new NormalGachaAlphaPrizeAcquisition(
                i, p.SourcePrizeId, p.Rarity, p.UnitId == 0 ? null : p.UnitId,
                p.CharacterVariationId == 0 ? null : p.CharacterVariationId, p.EquipmentId == 0 ? null : i + 1,
                p.EquipmentId == 0 ? null : p.EquipmentId,
                p.PrizeKind == NormalGachaAlphaPrizeKind.Unit ? NormalGachaAlphaAcquisitionKind.Unit : NormalGachaAlphaAcquisitionKind.Equipment,
                p.AwardAnyType, p.AwardAnyId, 1, null)).ToArray();
            var button = NormalGachaAlphaPolicy.GetButton(command.ButtonId);
            var assets = PlayerAssetPolicy.ApplyMutations(PlayerAssetBalances.Empty, [new(1002, 0, 6000 - button.FreePreciousCoinCost)]);
            TubeJadeAward? jade = null;
            if (WithTubeJade)
            {
                var up = TubeJadeTests.Prize(true);
                prizes = Enumerable.Range(0, 10).Select(i => new NormalGachaAlphaPrizeAcquisition(
                    i, up.SourcePrizeId, up.Rarity, up.UnitId, up.CharacterVariationId, null, null,
                    i == 0 ? NormalGachaAlphaAcquisitionKind.Unit : NormalGachaAlphaAcquisitionKind.DuplicateSegment,
                    i == 0 ? 2102 : 2201, i == 0 ? up.AwardAnyId : 2000001, i == 0 ? 1 : 40, null)).ToArray();
                jade = new("current-pool-duplicate-up-100/v1", 900, Enumerable.Range(2, 9).ToArray(), [up.UnitId]);
                assets = assets with { GachaReductionPoint = 900 };
            }
            var settled = new NormalGachaAlphaSettlement(command.UserId, command.PoolId, command.PoolRevision, command.ButtonId,
                button.FreePreciousCoinCost, command.RequestedAtUtc, PlayerAssetBalances.Empty, assets, prizes);
            settled = settled with { TubeJade = jade };
            var result = new NormalGachaAlphaSettlementResult(NormalGachaAlphaSettlementStatus.Completed, settled, command.ResponseFactory(settled));
            orders.Add(command.OperationId!, result);
            NewOrders++;
            return Task.FromResult(result);
        }
    }
}
