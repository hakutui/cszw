using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class QuestBattleStartPrologueRegressionTests : IClassFixture<LostFlagFactory>
{
    // All 245 currently playable units are mapped. Synthetic owned IDs exercise
    // the future/incomplete-catalog boundary without changing the shared catalog.
    private const int UnmappedUnitId = 999001;
    private readonly LostFlagFactory factory;

    public QuestBattleStartPrologueRegressionTests(LostFlagFactory factory) => this.factory = factory;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MappedRequestedSpeakerIsPreservedOnInitialAndReplay(bool persistent)
    {
        using var app = CreateApp(persistent);
        var player = await CreatePlayerAsync(app.Services, 101, 201);
        var request = Request(player, 201, (1, 101), (3, 201));
        var service = app.Services.GetRequiredService<QuestBattleStartFlowService>();

        var initial = await service.StartAsync(request, CancellationToken.None);
        AssertAlly(initial, 3, 201, 200201);
        Assert.Null(initial.Body["prologues"]!["enemy"]);
        var stamina = await StaminaAsync(app.Services, player);
        var replay = await service.StartAsync(request, CancellationToken.None);

        Assert.Equal(initial.Body.ToJsonString(), replay.Body.ToJsonString());
        Assert.Equal(stamina, await StaminaAsync(app.Services, player));
        await AssertTicketExistsAsync(app.Services, player, persistent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnmappedSpeakerUsesFirstMappedPositionAndReplaysFrozenDeck(bool persistent)
    {
        using var app = CreateApp(persistent);
        var player = await CreatePlayerAsync(app.Services, UnmappedUnitId, 101, 201);
        var request = Request(player, UnmappedUnitId, (9, UnmappedUnitId), (3, 101), (1, 201));
        var service = app.Services.GetRequiredService<QuestBattleStartFlowService>();

        var initial = await service.StartAsync(request, CancellationToken.None);
        AssertAlly(initial, 1, 201, 200201);
        var stamina = await StaminaAsync(app.Services, player);
        // A retry must use the accepted ticket, not today's player roster.
        ReplacePlayer(app.Services, player with { Units = [] });
        var replay = await service.StartAsync(request, CancellationToken.None);

        Assert.Equal(initial.Body.ToJsonString(), replay.Body.ToJsonString());
        Assert.Equal(stamina, await StaminaAsync(app.Services, player));
        await AssertTicketExistsAsync(app.Services, player, persistent);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InvalidInitialSpeakerRejectsWithoutTicketOrStaminaChange(
        bool persistent, bool speakerOutsideDeck)
    {
        using var app = CreateApp(persistent);
        var player = await CreatePlayerAsync(app.Services, UnmappedUnitId, UnmappedUnitId + 1, 101, 201);
        var request = speakerOutsideDeck
            ? Request(player, 501, (1, 101), (3, 201))
            : Request(player, UnmappedUnitId, (1, UnmappedUnitId), (3, UnmappedUnitId + 1));
        var stamina = await StaminaAsync(app.Services, player);
        var assets = await AssetsAsync(app.Services, player);
        var error = await Assert.ThrowsAsync<ProtocolException>(() => app.Services
            .GetRequiredService<QuestBattleStartFlowService>().StartAsync(request, CancellationToken.None));

        Assert.Equal(speakerOutsideDeck ? "invalid_battle_start_prologue_unit" :
            "unsupported_battle_start_prologue", error.Code);
        Assert.Equal(stamina, await StaminaAsync(app.Services, player));
        Assert.Equal(assets, await AssetsAsync(app.Services, player));
        Assert.False(app.Services.GetRequiredService<ActiveBattleTicketStore>().TryGet(
            player.UserId, player.SessionId, DateTimeOffset.UtcNow, out _));
        Assert.Null(await app.Services.GetRequiredService<IBattleSettlementStore>().GetTicketAsync(
            player.UserId, player.SessionId, DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LegacyInvalidFrozenSpeakerRejectsReplayWithoutAdditionalSpend(
        bool persistent, bool speakerOutsideDeck)
    {
        using var app = CreateApp(persistent);
        var player = await CreatePlayerAsync(app.Services, UnmappedUnitId, 101, 201);
        var request = speakerOutsideDeck
            ? Request(player, 501, (1, 101), (3, 201))
            : Request(player, UnmappedUnitId, (1, UnmappedUnitId));
        BattleDeckPositionSnapshot[] frozenDeck = speakerOutsideDeck
            ? [new(1, 101), new(3, 201)] : [new(1, UnmappedUnitId)];
        var fingerprint = JsonSemanticFingerprint.Compute(request.Body);
        if (persistent)
        {
            var created = await app.Services.GetRequiredService<IBattleSettlementStore>().StartAsync(
                player.UserId, player.SessionId, 110110101, frozenDeck, fingerprint,
                DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Equal(PersistentBattleTicketStartStatus.Created, created.Status);
        }
        else
        {
            Assert.Equal(ActiveBattleTicketStartResult.Created,
                app.Services.GetRequiredService<ActiveBattleTicketStore>().Start(
                    player.UserId, player.SessionId, 110110101, frozenDeck, fingerprint,
                    DateTimeOffset.UtcNow));
        }
        var stamina = await StaminaAsync(app.Services, player);
        var assets = await AssetsAsync(app.Services, player);

        var error = await Assert.ThrowsAsync<ProtocolException>(() => app.Services
            .GetRequiredService<QuestBattleStartFlowService>().StartAsync(request, CancellationToken.None));

        Assert.Equal(speakerOutsideDeck ? "invalid_battle_start_prologue_unit" :
            "unsupported_battle_start_prologue", error.Code);
        Assert.Equal(stamina, await StaminaAsync(app.Services, player));
        Assert.Equal(assets, await AssetsAsync(app.Services, player));
        await AssertTicketExistsAsync(app.Services, player, persistent);
    }

    private WebApplicationFactory<Program> CreateApp(bool persistent) => factory.WithWebHostBuilder(builder =>
    {
        builder.ConfigureServices(services =>
        {

        });
        builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip");
        builder.UseSetting("Quest:EnablePublishedStages", "true");
        builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
        builder.UseSetting("Quest:EnableBattleStartBridge", "true");
        builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
        builder.UseSetting("Quest:EnableBattleSettlement", persistent.ToString());
        builder.UseSetting("Quest:EnableStarterSkillCompatibilityProjection", "true");
        builder.UseSetting("Story:EnablePublishedEpisodes", "true");
        builder.UseSetting("Story:PublishedEpisodeIds:0", "10010001");
        builder.UseSetting("Story:PublishedEpisodeIds:1", "10010002");
    });

    private static async Task<PlayerRecord> CreatePlayerAsync(IServiceProvider services, params int[] unitIds)
    {
        var store = services.GetRequiredService<IPlayerStore>();
        var player = await store.GetOrCreatePendingAsync(Guid.NewGuid().ToString("N"), CancellationToken.None);
        player = await store.LoginAsync(player.UserId, CancellationToken.None);
        player = player with
        {
            IntroductionCheckpoint = 20,
            Units = unitIds.Select(id => new PlayerUnitRecord(
                id, DateTimeOffset.UtcNow, 1, 0, 0, 1, 1, false, 0, 0)).ToArray()
        };
        ReplacePlayer(services, player);
        return player;
    }

    private static void ReplacePlayer(IServiceProvider services, PlayerRecord player)
    {
        var store = Assert.IsType<InMemoryPlayerStore>(services.GetRequiredService<IPlayerStore>());
        var players = Assert.IsType<ConcurrentDictionary<long, PlayerRecord>>(typeof(InMemoryPlayerStore)
            .GetField("playersById", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store));
        players[player.UserId] = player;
    }

    private static ProtocolRequest Request(PlayerRecord player, int speaker, params (int Position, int UnitId)[] deck) =>
        new(new ProtocolHeader
        {
            UserId = player.UserId.ToString(CultureInfo.InvariantCulture),
            AccessToken = player.AccessToken,
            SessionId = player.SessionId
        }, new JsonObject
        {
            ["user_id"] = checked((int)player.UserId),
            ["uuid"] = player.DeviceUuid,
            ["stage_id"] = 110110101,
            ["prologue_unit_id"] = speaker,
            ["deck"] = new JsonArray(deck.Select(entry => (JsonNode)new JsonObject
            {
                ["pos"] = entry.Position,
                ["unit_id"] = entry.UnitId,
                ["equipments"] = new JsonArray(),
                ["mercenary"] = null
            }).ToArray())
        }, false, player.CryptoKey, player);

    private static Task<BattleStaminaState> StaminaAsync(IServiceProvider services, PlayerRecord player) =>
        services.GetRequiredService<IBattleSettlementStore>().GetStaminaAsync(player.UserId, CancellationToken.None);

    private static async Task<string> AssetsAsync(IServiceProvider services, PlayerRecord player) =>
        System.Text.Json.JsonSerializer.Serialize(await services.GetRequiredService<IBattleSettlementStore>()
            .GetAssetsAsync(player.UserId, CancellationToken.None));

    private static async Task AssertTicketExistsAsync(IServiceProvider services, PlayerRecord player, bool persistent)
    {
        Assert.Equal(!persistent, services.GetRequiredService<ActiveBattleTicketStore>().TryGet(
            player.UserId, player.SessionId, DateTimeOffset.UtcNow, out _));
        var ticket = await services.GetRequiredService<IBattleSettlementStore>().GetTicketAsync(
            player.UserId, player.SessionId, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(persistent, ticket is not null);
    }

    private static void AssertAlly(FlowResponse response, int position, int unitId, int performanceId)
    {
        var ally = response.Body["prologues"]!["ally"]!.AsObject();
        Assert.Equal(position.ToString(CultureInfo.InvariantCulture), ally["pos"]!.GetValue<string>());
        Assert.Equal(unitId.ToString(CultureInfo.InvariantCulture), ally["unit_id"]!.GetValue<string>());
        Assert.Equal(performanceId.ToString(CultureInfo.InvariantCulture),
            ally["prologue_performance_id"]!.GetValue<string>());
    }
}
