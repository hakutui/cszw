using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Globalization;
using System.Net;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class AnnualHolidayLetterTests
{
    private static string CatalogPath([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!,
            "../../src/LostFlag.Server/Content/holiday-letters-annual-2026-2037.json"));
    internal static HolidayLetterOptions AnnualOptions() => new()
    {
        Enabled = true, AnnualCatalogPath = CatalogPath(),
        AnnualCatalogSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(CatalogPath())))
    };
    internal static HolidayLetterCatalog Catalog() => new(HolidayLetterTests.Units(), Options.Create(AnnualOptions()));

    [Fact]
    public void PreparedAnnualCatalogCoversEveryHolidayEveryCardAndRetainsPublishedChongyangExactly()
    {
        var catalog = Catalog();
        Assert.True(catalog.AnnualCatalogLoaded);
        Assert.Equal(156, catalog.Events.Count);
        Assert.Equal(156, catalog.Events.Select(h => h.Id).Distinct().Count());
        Assert.Equal(13, catalog.Events.Select(h => h.Name).Distinct().Count());
        Assert.Equal(12, catalog.Events.Select(h => h.StartsAt.Year).Distinct().Count());
        foreach (var holiday in catalog.Events)
        {
            Assert.Equal(245, holiday.Letters.Count);
            Assert.Equal(245, holiday.Letters.Select(l => l.Body).Distinct().Count());
            Assert.Equal(TimeSpan.FromHours(8), holiday.StartsAt.Offset);
            Assert.Equal(TimeSpan.Zero, holiday.StartsAt.TimeOfDay);
            Assert.Equal(holiday.StartsAt.AddDays(1), holiday.EndsAt);
            Assert.Throws<ArgumentOutOfRangeException>(() => catalog.BuildDelivery(
                holiday, 201, 1, holiday.StartsAt.AddTicks(-1)));
            Assert.Throws<ArgumentOutOfRangeException>(() => catalog.BuildDelivery(
                holiday, 201, 1, holiday.EndsAt));
            foreach (var letter in holiday.Letters)
            {
                var delivery = catalog.BuildDelivery(holiday, letter.UnitId, 1, holiday.StartsAt);
                Assert.Equal(holiday.Id == "chongyang-2026" ? 50_000 : 20_000, delivery.Amount);
                Assert.Equal(holiday.StartsAt.AddDays(30), delivery.ExpiresAtUtc);
                Assert.EndsWith("——" + letter.Signature, delivery.Message);
                Assert.Contains(holiday.Name, letter.Body);
                Assert.InRange(delivery.Message.Length, 1, 500);
                PresentboxPolicy.NormalizeDelivery(delivery);
            }
        }
        var original = Assert.Single(HolidayLetterTests.Catalog().Events);
        Assert.Equal(50_000, original.Amount);
        Assert.Equal(20_000, catalog.Events.Single(h => h.Id == "chongyang-2027").Amount);
        Assert.Equal(JsonSerializer.Serialize(original),
            JsonSerializer.Serialize(Assert.Single(catalog.Events, h => h.Id == original.Id)));
        foreach (var year in Enumerable.Range(2026, 12))
            Assert.Equal(13, catalog.Events.Count(h => h.StartsAt.Year == year));
    }

    [Fact]
    public async Task OnlyDueHolidayIsSynchronizedAtCivilMidnightWithoutSendingFutureCatalog()
    {
        var catalog = Catalog();
        var clock = new MutableClock(catalog.Events[0].StartsAt);
        var store = new CapturingStore();
        var service = new HolidayLetterService(catalog, store, Options.Create(AnnualOptions()), clock,
            NullLogger<HolidayLetterService>.Instance);
        foreach (var holiday in catalog.Events)
            foreach (var at in new[] { holiday.StartsAt.AddTicks(-1), holiday.StartsAt,
                         holiday.EndsAt.AddTicks(-1), holiday.EndsAt })
            {
                store.Events.Clear(); clock.Now = at;
                await service.DeliverDueAsync(42, CancellationToken.None);
                Assert.Equal(catalog.Events.Where(h => h.StartsAt <= at && at < h.EndsAt)
                    .Select(h => h.Id).Order(), store.Events.Order());
            }
    }

    [Fact]
    public async Task SameCivilDateStillDeliversEachDistinctHolidayOnceWithoutMergingKeys()
    {
        var catalog = Catalog();
        var overlap = catalog.Events.GroupBy(h => h.StartsAt).First(g => g.Count() > 1);
        var store = new CapturingStore();
        var service = new HolidayLetterService(catalog, store, Options.Create(AnnualOptions()),
            new MutableClock(overlap.Key), NullLogger<HolidayLetterService>.Instance);
        await service.DeliverDueAsync(1, CancellationToken.None);
        Assert.Equal(overlap.Select(h => h.Id).Order(), store.Events.Order());
        Assert.Equal(overlap.Count(), overlap.Select(HolidayLetterCatalog.Key).Distinct().Count());
    }

    [Fact]
    public void FixedDateHolidaysAndQingmingUseApprovedCivilDates()
    {
        var catalog = Catalog();
        var fixedDates = new Dictionary<string, (int Month, int Day)>
        { ["new-year"] = (1,1), ["valentine"] = (2,14), ["national-day"] = (10,1),
          ["halloween"] = (10,31), ["christmas"] = (12,25) };
        var qingmingDays = new[] { 5,5,4,4,5,5,4,4,5,5,4,4 };
        foreach (var year in Enumerable.Range(2026, 12))
        {
            foreach (var (id, (month, day)) in fixedDates)
                Assert.Equal(new DateTime(year, month, day), catalog.Events.Single(
                    h => h.Id == $"{id}-{year}").StartsAt.Date);
            Assert.Equal(new DateTime(year, 4, qingmingDays[year-2026]),
                catalog.Events.Single(h => h.Id == $"qingming-{year}").StartsAt.Date);
        }
    }

    [Fact]
    public void DigestMismatchCannotSilentlyEnableUnverifiedLetters()
    {
        var options = AnnualOptions(); options.AnnualCatalogSha256 = new string('0', 64);
        Assert.Throws<InvalidOperationException>(() =>
            new HolidayLetterCatalog(HolidayLetterTests.Units(), Options.Create(options)));
    }

    [Fact]
    public void LunarDatesMatchNativeCalendarIncludingLeapMonthsAndNewYearsEve()
    {
        var lunar = new ChineseLunisolarCalendar();
        var catalog = Catalog();
        var expected = new Dictionary<string, (int Month, int Day)>
        { ["spring-festival"] = (1,1), ["lantern"] = (1,15), ["dragon-boat"] = (5,5),
          ["qixi"] = (7,7), ["mid-autumn"] = (8,15), ["chongyang"] = (9,9) };
        foreach (var year in Enumerable.Range(2026, 12))
        {
            foreach (var (name, (month, day)) in expected)
            {
                var date = catalog.Events.Single(h => h.Id == $"{name}-{year}").StartsAt.Date;
                var actualMonth = lunar.GetMonth(date); var leap = lunar.GetLeapMonth(year);
                Assert.True(leap == 0 || actualMonth != leap);
                if (leap > 0 && actualMonth > leap) actualMonth--;
                Assert.Equal(month, actualMonth); Assert.Equal(day, lunar.GetDayOfMonth(date));
            }
            Assert.Equal(catalog.Events.Single(h => h.Id == $"spring-festival-{year}").StartsAt.AddDays(-1),
                catalog.Events.Single(h => h.Id == $"chuxi-{year}").StartsAt);
        }
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("published-letter")]
    [InlineData("missing-card")]
    [InlineData("missing-date")]
    [InlineData("duplicate-date")]
    [InlineData("duplicate-kind")]
    [InlineData("missing-year")]
    public void InvalidOrIncompletePreparedCatalogFailsBeforeFirstLogin(string kind)
    {
        var json = JsonNode.Parse(File.ReadAllText(CatalogPath()))!.AsObject();
        var templates = json["holidays"]!.AsArray();
        var occurrences = json["occurrences"]!.AsArray();
        if (kind == "identity") templates[0]!["letters"]![0]!["characterName"] = "错误身份";
        if (kind == "published-letter")
            templates.Single(t => t!["id"]!.GetValue<string>() == "chongyang")!["letters"]![0]!["body"] = "重阳已改";
        if (kind == "missing-card") templates[0]!["letters"]!.AsArray().RemoveAt(0);
        if (kind == "missing-date") occurrences.RemoveAt(0);
        if (kind == "duplicate-date") occurrences.Add(occurrences[0]!.DeepClone());
        if (kind == "duplicate-kind") templates[1]!["id"] = templates[0]!["id"]!.GetValue<string>();
        if (kind == "missing-year")
            foreach (var item in occurrences.Where(o => o!["date"]!.GetValue<string>().StartsWith("2037-")).ToArray())
                occurrences.Remove(item);
        var directory = Path.Combine(Path.GetTempPath(), "lostflag-annual-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "catalog.json"); File.WriteAllText(path, json.ToJsonString());
            var options = new HolidayLetterOptions { AnnualCatalogPath = path,
                AnnualCatalogSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) };
            Assert.Throws<InvalidOperationException>(() =>
                new HolidayLetterCatalog(HolidayLetterTests.Units(), Options.Create(options)));
        }
        finally { Directory.Delete(directory, true); }
    }

    private sealed class CapturingStore : IHolidayLetterStore
    {
        public List<string> Events { get; } = [];
        public Task<PresentboxDeliveryResult?> DeliverAsync(long userId, HolidayLetterEvent holiday,
            DateTimeOffset now, CancellationToken ct)
        { Events.Add(holiday.Id); return Task.FromResult<PresentboxDeliveryResult?>(null); }
    }
    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    { public DateTimeOffset Now = now; public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime(); }
}

public sealed class PostgresAnnualHolidayLetterTests
{
    [Theory]
    [InlineData("/api", "halloween-2026")]
    [InlineData("/api0000", "christmas-2037")]
    [InlineData("/api", "national-day-2031")]
    public async Task FutureHolidayUsesSavedCardAndOnlyCurrentLettersReachExistingInbox(string prefix, string eventId)
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests.PostgresNormalShopEndpointScope.CreateAsync();
        var catalog = AnnualHolidayLetterTests.Catalog();
        var holiday = catalog.Events.Single(h => h.Id == eventId);
        var clock = new MutableClock(holiday.StartsAt.AddTicks(-1));
        var settings = AnnualHolidayLetterTests.AnnualOptions();
        using var root = scope.CreateFactory();
        using var app = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(clock);
            services.PostConfigure<HolidayLetterOptions>(o => { o.Enabled = true;
                o.AnnualCatalogPath = settings.AnnualCatalogPath; o.AnnualCatalogSha256 = settings.AnnualCatalogSha256; });
        }));
        using var client = app.CreateClient(); var protocol = new ProtocolTestClient(client);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var players = app.Services.GetRequiredService<IPlayerStore>();
        await players.SetFavoriteUnitAsync(userId, session.AccessToken, session.SessionId, 8906, CancellationToken.None);
        async Task Home()
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/user/home", session.CryptoKey, new JsonObject(),
                session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        await Home();
        var inbox = app.Services.GetRequiredService<IPresentboxStore>();
        Assert.DoesNotContain((await inbox.ListAsync(userId,0,false,"annual-before",clock.Now,CancellationToken.None)).Items,
            i => i.SourceKind == "holiday_letter");
        clock.Now = holiday.StartsAt;
        await Task.WhenAll(Enumerable.Range(0,8).Select(_ => Home()));
        await players.SetFavoriteUnitAsync(userId,session.AccessToken,session.SessionId,201,CancellationToken.None);
        await Home();
        var due = catalog.Events.Where(h => h.StartsAt == holiday.StartsAt).ToArray();
        var delivered = (await inbox.ListAsync(userId,0,false,"annual-current",clock.Now,CancellationToken.None)).Items
            .Where(i => i.SourceKind == "holiday_letter").ToArray();
        Assert.Equal(due.Length, delivered.Length);
        Assert.All(delivered, item => { Assert.Equal(8906,item.SourceId); Assert.EndsWith("——朝人",item.Message); });
        foreach (var current in due)
            Assert.Contains(delivered, item => item.Message == HolidayLetterCatalog.BuildMessage(current,
                current.Letters.Single(l => l.UnitId == 8906)));
        var before = await scope.ReadAssetsAsync(userId);
        var command = new PresentboxReceiveCommand(userId,delivered.Select(i=>i.SlotId).ToArray(),
            delivered.Max(i=>i.PostedAtUtc),clock.GetUtcNow().AddSeconds(1),"annual-receive-"+Guid.NewGuid().ToString("N"),"annual-fingerprint");
        Assert.Equal(PresentboxReceiveStatus.Completed,(await inbox.ReceiveAsync(command,CancellationToken.None)).Status);
        Assert.Equal(PresentboxReceiveStatus.Replayed,(await inbox.ReceiveAsync(command,CancellationToken.None)).Status);
        Assert.All(due, current => Assert.Equal(20_000, current.Amount));
        Assert.Equal(before.FreeCoin + due.Sum(current => current.Amount),(await scope.ReadAssetsAsync(userId)).FreeCoin);
        clock.Now = holiday.EndsAt; await Home();
        var rebuilt = new PostgresHolidayLetterStore(new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string,string?> { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build(), catalog);
        foreach (var current in due) Assert.Null(await rebuilt.DeliverAsync(userId,current,holiday.StartsAt,CancellationToken.None));
    }
    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    { public DateTimeOffset Now=now; public override DateTimeOffset GetUtcNow()=>Now.ToUniversalTime(); }
}
