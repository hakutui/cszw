using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalGachaEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api", 30001)]
    [InlineData("/api0000", 30001)]
    [InlineData("/api", 30009)]
    [InlineData("/api0000", 30012)]
    public async Task EncryptedPickupPityGuaranteesAndLiveSwitchUseRealSettlement(string prefix, int poolId)
    {
        await using var scope = await PostgresGachaEndpointScope.CreateAsync();
        var pity = new PityMonitor<GachaOptions>(new() { EnablePickupPity = true });
        var schedule = new PityMonitor<LaunchGachaOptions>(new());
        using var baseFactory = scope.CreateFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IOptionsMonitor<GachaOptions>>();
            services.AddSingleton<IOptionsMonitor<GachaOptions>>(pity);
            services.RemoveAll<INormalGachaRandomSource>();
            services.AddSingleton<INormalGachaRandomSource>(new PityMissRandom());
            services.RemoveAll<LaunchGachaPublicationService>();
            services.AddSingleton(sp => new LaunchGachaPublicationService(
                sp.GetRequiredService<LaunchGachaCatalog>(), schedule, _ => true));
        }));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await EstablishSessionAsync(protocol);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        Assert.Equal(HttpStatusCode.OK, (await Send(4000101, "tutorial")).StatusCode);
        var release = (await factory.Services.GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync("pity-endpoint", Guid.Empty.ToString("D"), DateTimeOffset.UtcNow.AddMinutes(-10),
                CancellationToken.None, gachaRevision: NormalGachaAlphaPolicy.PoolRevision)).Snapshot;
        var pool = factory.Services.GetRequiredService<LaunchGachaCatalog>().Find(poolId)!;
        var now = DateTimeOffset.UtcNow;
        bool shared = now >= DateTimeOffset.Parse("2026-12-17T16:00:00Z");
        schedule.Value = new() { Pools = [new() { PoolId = pool.PoolId, PoolRevision = pool.PoolRevision,
            Enabled = true, StartsAtUtc = now.AddMinutes(-1), EndsAtUtc = now.AddHours(1),
            IndependentOfActivity = true, ActivityRevisionId = Guid.Empty, ContentReleaseId = release.ReleaseId,
            MasterRevision = release.MasterRevision, ResourceRevision = release.ResourceRevision }] };
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var query = new NpgsqlCommand("INSERT INTO player_gacha_pickup_pity VALUES (@u,@p,@m,@c,now())", connection);
            query.Parameters.AddWithValue("u", user);
            query.Parameters.AddWithValue("p", shared ? int.MaxValue : poolId);
            query.Parameters.AddWithValue("m", shared ? 65 : 115);
            query.Parameters.AddWithValue("c", shared ? 140 : 240);
            await query.ExecuteNonQueryAsync();
        }

        var ten = await Send(poolId * 100 + 2, "pity-ten");
        Assert.Equal(HttpStatusCode.OK, ten.StatusCode);
        Assert.Null(ten.Envelope["error"]);
        var body = protocol.DecryptResponseBody(ten, session.CryptoKey);
        Assert.Equal(10, body["prizes"]!.AsArray().Count);
        var store = factory.Services.GetRequiredService<INormalGachaAlphaStore>();
        var receipt = await store.ReplayAsync(new(user, poolId * 100 + 2, "pity-ten", now), CancellationToken.None);
        Assert.Equal(new[] { 9, 10 }, receipt!.Settlement!.Pity!.GuaranteedDrawIndexes);
        Assert.Equal(shared ? "shared-mirror75-character150/v4" : "pickup-mirror125-character250/v3", receipt.Settlement.Pity.Policy);
        Assert.Equal(new GachaPityState(1, 0), receipt.Settlement.Pity.After);
        Assert.Equal(NormalGachaAlphaAcquisitionKind.Equipment, receipt.Settlement.PrizeAcquisitions[8].Kind);
        Assert.Equal(NormalGachaAlphaAcquisitionKind.Unit, receipt.Settlement.PrizeAcquisitions[9].Kind);
        Assert.Equal(3000, receipt.Settlement.AfterAssets.FreeCoin);

        pity.Value = new() { EnablePickupPity = false };
        Assert.Equal(HttpStatusCode.OK, (await Send(poolId * 100 + 1, "paused-single")).StatusCode);
        Assert.Equal(new GachaPityState(1, 0), await Counters());
        var replay = await Send(poolId * 100 + 2, "pity-ten");
        Assert.True(JsonNode.DeepEquals(body["prizes"], protocol.DecryptResponseBody(replay, session.CryptoKey)["prizes"]));
        pity.Value = new() { EnablePickupPity = true };
        Assert.Equal(HttpStatusCode.OK, (await Send(poolId * 100 + 1, "resumed-single")).StatusCode);
        Assert.Equal(new GachaPityState(2, 1), await Counters());
        Assert.Equal(2400, (await factory.Services.GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(user, CancellationToken.None)).FreeCoin);

        Task<ProtocolHttpResponse> Send(int button, string operation) => protocol.PostEncryptedAsync(
            prefix + "/gacha/play", session.CryptoKey, new() { ["gacha_button_id"] = button, ["request_id"] = operation },
            session.UserId, session.AccessToken, session.SessionId);
        async Task<GachaPityState> Counters()
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var query = new NpgsqlCommand("SELECT mirror_misses, character_misses FROM player_gacha_pickup_pity WHERE user_id=@u AND pool_id=@p", connection);
            query.Parameters.AddWithValue("u", user);
            query.Parameters.AddWithValue("p", shared ? int.MaxValue : poolId);
            await using var reader = await query.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return new(reader.GetInt32(0), reader.GetInt32(1));
        }
    }

    private sealed class PityMissRandom : INormalGachaRandomSource
    {
        // Final ordinary box is bronze mirror; hard pity still selects an eligible UP.
        public int GetInt32(int bound) => bound - 1;
    }
    private sealed class PityMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T Value { get; set; } = value;
        public T CurrentValue => Value;
        public T Get(string? name) => Value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
