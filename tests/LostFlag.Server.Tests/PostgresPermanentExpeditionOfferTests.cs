using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresPermanentExpeditionOfferTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FixedOfferHorizonSurvivesLongReadsAndKeepsTheRealTripLifecycle(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        var expectedHorizon = FormatHorizon(clock.Now);
        SupportTestSession session;
        DateTimeOffset actualEndAtUtc;

        using (var factory = scope.Factory(clock.Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var gear = (await scope.SeedAsync(session.Id))[0];

            var firstOffer = Request(Ok(protocol, session, await Post(protocol, prefix, session, "list")));
            Assert.Equal("20", firstOffer["status"]!.GetValue<string>());
            Assert.Equal(expectedHorizon, firstOffer["order_available_time"]!.GetValue<string>());

            var repeatedOffer = Request(Ok(protocol, session, await Post(protocol, prefix, session, "list")));
            Assert.Equal(expectedHorizon, repeatedOffer["order_available_time"]!.GetValue<string>());

            clock.Now = clock.Now.AddHours(25);
            var delayedOffer = Request(Ok(protocol, session, await Post(protocol, prefix, session, "list")));
            Assert.Equal("20", delayedOffer["status"]!.GetValue<string>());
            Assert.Equal(expectedHorizon, delayedOffer["order_available_time"]!.GetValue<string>());

            var accepted = Request(Ok(protocol, session, await Post(protocol, prefix, session, "accept", new()
            {
                ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(session.Id),
                ["deck_id"] = 1,
                ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 201, gear))
            })));
            actualEndAtUtc = clock.Now.AddSeconds(PermanentExpeditionPolicy.DurationSeconds);
            Assert.Equal("30", accepted["status"]!.GetValue<string>());
            Assert.Equal(
                actualEndAtUtc.ToString(ProtocolCodec.ServerTimeFormat, System.Globalization.CultureInfo.InvariantCulture),
                accepted["end_time"]!.GetValue<string>());
            Assert.NotEqual(expectedHorizon, accepted["end_time"]!.GetValue<string>());
            var storedRunning = Assert.Single(await factory.Services
                .GetRequiredService<IExpeditionStore>()
                .ListAsync(session.Id, clock.Now, CancellationToken.None));
            Assert.Equal(ExpeditionLifecycleStatus.Running, storedRunning.Status);
            Assert.Equal(actualEndAtUtc, storedRunning.EndAtUtc);
            Assert.Equal(0, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'",
                session.Id));
        }

        using (var factory = scope.Factory(clock.Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);

            var running = Request(Ok(protocol, session, await Post(protocol, prefix, session, "list")));
            Assert.Equal("30", running["status"]!.GetValue<string>());
            Assert.Equal(
                actualEndAtUtc.ToString(ProtocolCodec.ServerTimeFormat, System.Globalization.CultureInfo.InvariantCulture),
                running["end_time"]!.GetValue<string>());

            var earlyFinish = await Post(protocol, prefix, session, "finish", new()
            {
                ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(session.Id)
            });
            Assert.Equal(HttpStatusCode.BadRequest, earlyFinish.StatusCode);
            Assert.Equal(0, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'",
                session.Id));

            clock.Now = actualEndAtUtc;
            var finished = Ok(protocol, session, await Post(protocol, prefix, session, "finish", new()
            {
                ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(session.Id)
            }));
            Assert.Equal("200", finished["reward"]!["ordinary_coin"]!.GetValue<string>());
            Assert.Equal(3, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'",
                session.Id));

            var nextOffer = Request(Ok(protocol, session, await Post(protocol, prefix, session, "list")));
            Assert.Equal("20", nextOffer["status"]!.GetValue<string>());
            Assert.Equal(expectedHorizon, nextOffer["order_available_time"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData(2019, 4, 23)]
    [InlineData(2030, 5, 6)]
    public void FixedOfferHorizonFitsNativeSignedInt32SecondsForCompatibilityClocks(
        int year,
        int month,
        int day)
    {
        var compatibilityClock = new DateTimeOffset(
            year,
            month,
            day,
            0,
            0,
            0,
            TimeSpan.FromHours(9));
        var horizon = new DateTimeOffset(2050, 1, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.InRange((horizon - compatibilityClock).TotalSeconds, 0, int.MaxValue);
    }

    private static Task<ProtocolHttpResponse> Post(
        ProtocolTestClient protocol,
        string prefix,
        SupportTestSession session,
        string route,
        JsonObject? body = null) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/expedition/{route}",
            session.Key,
            body ?? new JsonObject(),
            session.UserId,
            session.Token,
            session.SessionId);

    private static JsonObject Ok(
        ProtocolTestClient protocol,
        SupportTestSession session,
        ProtocolHttpResponse response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return protocol.DecryptResponseBody(response, session.Key);
    }

    private static JsonObject Request(JsonObject body) =>
        Assert.Single(body["user_expedition_requests"]!.AsArray())!.AsObject();

    private static string FormatHorizon(DateTimeOffset compatibilityClock) =>
        new DateTimeOffset(2050, 1, 1, 0, 0, 0, TimeSpan.Zero)
            .ToOffset(compatibilityClock.Offset)
            .ToString(ProtocolCodec.ServerTimeFormat, System.Globalization.CultureInfo.InvariantCulture);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2030, 5, 6, 3, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;

        public void Configure(IWebHostBuilder builder)
        {
            builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
            builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
            // Keep the compatibility origin fixed when rebuilding with the persisted clock anchor.
            builder.UseSetting("LostFlag:CompatibilityServerTime", "2030-05-06T03:00:00+00:00");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(this);
            });
        }
    }
}
