using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class HolidayLetterInformationTests(LostFlagFactory factory) : IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NoticeShowsFrozenFullLetterAfterReceiptWithoutLeakingOtherAccounts(string prefix)
    {
        var catalog = HolidayLetterTests.Catalog();
        var holiday = Assert.Single(catalog.Events);
        var now = holiday.StartsAt.AddHours(2).ToUniversalTime();
        var clock = new Clock(now);
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {

                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var inbox = app.Services.GetRequiredService<IPresentboxStore>();
        var item = (await inbox.DeliverAsync(catalog.BuildDelivery(holiday, 6101, userId, now), CancellationToken.None)).Item!;
        var other = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, prefix);
        var otherId = long.Parse(other.UserId, CultureInfo.InvariantCulture);
        var foreign = (await inbox.DeliverAsync(catalog.BuildDelivery(holiday, 201, otherId, now), CancellationToken.None)).Item!;

        var preview = HolidayLetterInformation.InboxPreview(item);
        Assert.Equal(2, preview.Split('\n').Length);
        Assert.Contains("——可可啵", preview);
        Assert.Contains("全文请到「公告」查看", preview);
        Assert.DoesNotContain("随信礼物", preview);
        Assert.Equal("ordinary message", HolidayLetterInformation.InboxPreview(item with { SourceKind = "reward", Message = "ordinary message" }));

        await inbox.ReceiveAsync(new PresentboxReceiveCommand(userId, [item.SlotId], now.AddSeconds(1),
            now.AddSeconds(1), "letter-read-receive", "letter-read-receive"), CancellationToken.None);
        Assert.Equal(item.Message, Assert.Single(await inbox.ListHolidayLettersAsync(userId, now, CancellationToken.None)).Message);
        var response = await protocol.PostEncryptedAsync(prefix+"/information/list", session.CryptoKey,
            new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        var summaries = protocol.DecryptResponseBody(response, session.CryptoKey)["informations"]!.AsArray();
        Assert.Equal(
            new[] { HolidayLetterInformation.Id(item), "990000001" },
            summaries.Select(n => n!["id"]!.GetValue<string>()));
        var summary = Assert.Single(summaries, n => n!["id"]!.GetValue<string>() == HolidayLetterInformation.Id(item))!;
        Assert.Contains("可可啵", summary["headline"]!.GetValue<string>());
        Assert.Equal("", summary["message"]!.GetValue<string>());
        var readingExpiresAt = item.PostedAtUtc.ToUniversalTime().AddYears(30);
        Assert.Equal(PresentboxPolicy.FormatProtocolTime(readingExpiresAt),
            summary["period_end_time"]!.GetValue<string>());
        Assert.DoesNotContain(summaries, n => n!["id"]!.GetValue<string>() == HolidayLetterInformation.Id(foreign));
        response = await protocol.PostEncryptedAsync(prefix+"/information/details", session.CryptoKey,
            new JsonObject{["ids"]=new JsonArray(HolidayLetterInformation.Id(item),HolidayLetterInformation.Id(foreign))},
            session.UserId, session.AccessToken, session.SessionId);
        var details = protocol.DecryptResponseBody(response, session.CryptoKey)["information_bodies"]!.AsArray();
        Assert.Equal(item.Message, Assert.Single(details)!["message"]!.GetValue<string>());
        Assert.Equal(PresentboxPolicy.FormatProtocolTime(readingExpiresAt),
            Assert.Single(details)!["period_end_time"]!.GetValue<string>());
        Assert.Empty(await inbox.ListHolidayLettersAsync(userId, now.AddTicks(-1), CancellationToken.None));
        clock.Now = item.ExpiresAtUtc;
        Assert.Equal(item.Message, Assert.Single(await inbox.ListHolidayLettersAsync(userId, clock.Now, CancellationToken.None)).Message);
        response = await protocol.PostEncryptedAsync(prefix+"/information/details", session.CryptoKey,
            new JsonObject{["ids"]=new JsonArray(HolidayLetterInformation.Id(item))},session.UserId,session.AccessToken,session.SessionId);
        Assert.Equal(item.Message, Assert.Single(protocol.DecryptResponseBody(response,session.CryptoKey)["information_bodies"]!.AsArray())!["message"]!.GetValue<string>());
        clock.Now = readingExpiresAt.AddTicks(-1);
        Assert.Single(await inbox.ListHolidayLettersAsync(userId, clock.Now, CancellationToken.None));
        clock.Now = readingExpiresAt;
        Assert.Empty(await inbox.ListHolidayLettersAsync(userId, clock.Now, CancellationToken.None));
        response = await protocol.PostEncryptedAsync(prefix+"/information/details", session.CryptoKey,
            new JsonObject{["ids"]=new JsonArray(HolidayLetterInformation.Id(item))},session.UserId,session.AccessToken,session.SessionId);
        Assert.Empty(protocol.DecryptResponseBody(response,session.CryptoKey)["information_bodies"]!.AsArray());
    }
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }
}
