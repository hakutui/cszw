using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class HolidayLetterTests
{
    internal static AlphaPlayableUnitCatalog Units([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
        AlphaPlayableUnitCatalog.LoadFromContentRoot(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "../../src/LostFlag.Server")));
    internal static HolidayLetterCatalog Catalog() => new(Units());
    [Fact]
    public void EverySelectableCardHasDistinctAuthoredBodyAndCorrectSourceIdentityAndSignature()
    {
        var catalog = Catalog(); var units = Units(); var holiday = Assert.Single(catalog.Events);
        Assert.Equal(245, holiday.Letters.Count);
        Assert.Equal(245, holiday.Letters.Select(l => l.Body).Distinct().Count());
        Assert.Equal(144, units.Units.Select(u => u.CharacterPersonId).Distinct().Count());
        foreach (var unit in units.Units)
        {
            var letter = Assert.Single(holiday.Letters, l => l.UnitId == unit.UnitId);
            Assert.Equal(unit.ApprovedChineseName.Trim(), letter.CharacterName);
            var delivery = catalog.BuildDelivery(holiday, unit.UnitId, 123, holiday.StartsAt.AddHours(1));
            Assert.Equal(50_000, delivery.Amount); Assert.Equal(1002, delivery.AssortmentType);
            Assert.Equal(0, delivery.AssetId); Assert.Equal(unit.UnitId, delivery.SourceId);
            Assert.Contains("重阳", letter.Body); Assert.Contains("宝珠 × 50,000（无偿）", delivery.Message);
            Assert.EndsWith("——" + letter.Signature, delivery.Message);
            Assert.InRange(delivery.Message.Length, 1, 500);
            Assert.Equal(delivery.PostedAtUtc.AddDays(30), delivery.ExpiresAtUtc);
            Assert.NotEmpty(letter.SourceMessageIds);
            Assert.All(letter.SourceMessageIds, id =>
            {
                Assert.True(units.TryGetUnit(id / 1000, out var source));
                Assert.Equal(unit.CharacterPersonId, source!.CharacterPersonId);
            });
            PresentboxPolicy.NormalizeDelivery(delivery);
        }
        Assert.Equal("朝人", holiday.Letters.Single(l => l.UnitId == 8906).Signature);
        Assert.Equal("纯白", holiday.Letters.Single(l => l.UnitId == 15401).Signature);
        Assert.Contains("呼噜", holiday.Letters.Single(l => l.UnitId == 6101).Body);
    }
    [Fact]
    public void ChongyangUsesBeijingCivilDayAndMatchesLunarNinthDay()
    {
        var holiday = Assert.Single(Catalog().Events);
        Assert.Equal(DateTimeOffset.Parse("2026-10-17T16:00:00Z"), holiday.StartsAt);
        Assert.Equal(DateTimeOffset.Parse("2026-10-18T16:00:00Z"), holiday.EndsAt);
        var date = new DateTime(2026, 10, 18); var lunar = new ChineseLunisolarCalendar();
        Assert.Equal(9, lunar.GetMonth(date)); Assert.Equal(9, lunar.GetDayOfMonth(date));
        Assert.Throws<ArgumentOutOfRangeException>(() => Catalog().BuildDelivery(holiday, 201, 1, holiday.StartsAt.AddTicks(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Catalog().BuildDelivery(holiday, 201, 1, holiday.EndsAt));
    }
    [Fact]
    public async Task DisabledCandidateCannotIssueEvenInsideHolidayWindow()
    {
        var catalog = Catalog(); var store = new CountingStore();
        var service = new HolidayLetterService(catalog, store, Options.Create(new HolidayLetterOptions()),
            new FixedClock(catalog.Events[0].StartsAt.AddHours(1)), NullLogger<HolidayLetterService>.Instance);
        await service.DeliverDueAsync(1, CancellationToken.None); Assert.Equal(0, store.Calls);
    }
    private sealed class CountingStore : IHolidayLetterStore
    {
        public int Calls;
        public Task<PresentboxDeliveryResult?> DeliverAsync(long user, HolidayLetterEvent holiday,
            DateTimeOffset now, CancellationToken ct) { Calls++; return Task.FromResult<PresentboxDeliveryResult?>(null); }
    }
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => now.ToUniversalTime(); }
}

public sealed class InMemoryHolidayLetterTests(LostFlagFactory baseFactory) : IClassFixture<LostFlagFactory>
{
    [Fact]
    public async Task EnabledHomeDeliveryUsesAlternateCardAndDoesNotRepeatAfterSelectionChanges()
    {
        var holiday = HolidayLetterTests.Catalog().Events[0];
        using var app = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {

            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(new HolidayClock(holiday.StartsAt.AddHours(2)));
            services.PostConfigure<HolidayLetterOptions>(o => o.Enabled = true);
        }));
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var players = app.Services.GetRequiredService<IPlayerStore>();
        await players.SetFavoriteUnitAsync(userId, session.AccessToken, session.SessionId, 4803, CancellationToken.None);
        var service = app.Services.GetRequiredService<HolidayLetterService>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.DeliverDueAsync(userId, CancellationToken.None)));
        await players.SetFavoriteUnitAsync(userId, session.AccessToken, session.SessionId, 8906, CancellationToken.None);
        await service.DeliverDueAsync(userId, CancellationToken.None);
        var inbox = await app.Services.GetRequiredService<IPresentboxStore>().ListAsync(
            userId, 0, false, "holiday-memory", holiday.StartsAt.AddHours(3), CancellationToken.None);
        var item = Assert.Single(inbox.Items, i => i.SourceKind == "holiday_letter");
        Assert.Equal(4803, item.SourceId);
        Assert.Equal(50_000, item.Amount);
        Assert.Equal(HolidayLetterCatalog.BuildMessage(holiday, holiday.Letters.Single(l => l.UnitId == 4803)), item.Message);
    }

    private sealed class HolidayClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();
    }
}

public sealed class PostgresHolidayLetterTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HomeDeliversConfiguredHomeUnitAndInboxRetainsCompleteAuthoredMessage(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests.PostgresNormalShopEndpointScope.CreateAsync();
        var holiday = HolidayLetterTests.Catalog().Events[0];
        var clock = new MutableClock(holiday.StartsAt.AddMinutes(-1));
        using var root = scope.CreateFactory();
        using var app = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(clock);
            services.PostConfigure<HolidayLetterOptions>(o => o.Enabled = true);
        }));
        using var client = app.CreateClient(); var protocol = new ProtocolTestClient(client);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var players = app.Services.GetRequiredService<IPlayerStore>();
        await players.SetFavoriteUnitAsync(user, session.AccessToken, session.SessionId, 6101, CancellationToken.None);
        async Task<JsonObject> Home()
        {
            var response = await protocol.PostEncryptedAsync(prefix+"/user/home",session.CryptoKey,new JsonObject(),
                session.UserId,session.AccessToken,session.SessionId);
            Assert.True(response.StatusCode==HttpStatusCode.OK,response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response,session.CryptoKey);
        }
        await Home();
        var inbox = app.Services.GetRequiredService<IPresentboxStore>();
        var before = await inbox.ListAsync(user,0,false,"holiday-before",clock.Now,CancellationToken.None);
        Assert.DoesNotContain(before.Items,i=>i.SourceKind=="holiday_letter");
        clock.Now=holiday.StartsAt;
        var firstHome=await Home(); Assert.True(int.Parse(firstHome["user_presents_num"]!.GetValue<string>())>0);
        var listResponse=await protocol.PostEncryptedAsync(prefix+"/presentbox/get_inbox_list",session.CryptoKey,
            new JsonObject{["offset"]=0,["is_asc"]=0},session.UserId,session.AccessToken,session.SessionId);
        Assert.Equal(HttpStatusCode.OK,listResponse.StatusCode);
        var list=protocol.DecryptResponseBody(listResponse,session.CryptoKey);
        var expected=HolidayLetterCatalog.BuildMessage(holiday,holiday.Letters.Single(l=>l.UnitId==6101));
        var item=Assert.Single(list["user_presents"]!.AsArray(),n=>n!["message"]!.GetValue<string>().Contains("全文请到「公告」查看"))!;
        Assert.Equal("50000",item["any_num"]!.GetValue<string>());Assert.Equal("1002",item["any_type"]!.GetValue<string>());
        var notices = await protocol.PostEncryptedAsync(prefix+"/information/list",session.CryptoKey,
            new JsonObject(),session.UserId,session.AccessToken,session.SessionId);
        var notice = Assert.Single(protocol.DecryptResponseBody(notices,session.CryptoKey)["informations"]!.AsArray(),
            n => n!["headline"]!.GetValue<string>().Contains("重阳来信"))!;
        var detail = await protocol.PostEncryptedAsync(prefix+"/information/details",session.CryptoKey,
            new JsonObject{["ids"]=new JsonArray(notice["id"]!.GetValue<string>())},session.UserId,session.AccessToken,session.SessionId);
        Assert.Equal(expected, Assert.Single(protocol.DecryptResponseBody(detail,session.CryptoKey)["information_bodies"]!.AsArray())!["message"]!.GetValue<string>());
        await players.SetFavoriteUnitAsync(user,session.AccessToken,session.SessionId,201,CancellationToken.None);
        await Home();clock.Now=holiday.EndsAt;await Home();
        var delivered=await inbox.ListAsync(user,0,false,"holiday-after",clock.Now,CancellationToken.None);
        Assert.Equal(expected,Assert.Single(delivered.Items,i=>i.SourceKind=="holiday_letter").Message);
    }
    [Fact]
    public async Task DeliveryAuditFailureRollsBackGiftAndCanRetryWithoutChangingCharacter()
    {
        await using var scope=await PostgresNormalShopEndpointIntegrationTests.PostgresNormalShopEndpointScope.CreateAsync();
        using var factory=scope.CreateFactory();using var client=factory.CreateClient();
        var players=factory.Services.GetRequiredService<IPlayerStore>();
        var pending=await players.GetOrCreatePendingAsync("holiday-rollback-"+Guid.NewGuid().ToString("N"),CancellationToken.None);
        await players.MarkCreatedAsync(pending.UserId,pending.AccessToken,CancellationToken.None);
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["ConnectionStrings:LostFlag"]=scope.ConnectionString}).Build();
        var catalog=HolidayLetterTests.Catalog();var holiday=catalog.Events[0];var now=holiday.StartsAt.AddHours(1);
        await using var c=new NpgsqlConnection(scope.ConnectionString);await c.OpenAsync();
        await using(var trigger=new NpgsqlCommand("CREATE FUNCTION reject_holiday_audit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.action='holiday_letter.deliver' THEN RAISE EXCEPTION 'forced audit failure'; END IF; RETURN NEW; END $$; CREATE TRIGGER reject_holiday_audit BEFORE INSERT ON audit_events FOR EACH ROW EXECUTE FUNCTION reject_holiday_audit();",c))await trigger.ExecuteNonQueryAsync();
        var store=new PostgresHolidayLetterStore(config,catalog);
        await Assert.ThrowsAsync<PostgresException>(()=>store.DeliverAsync(pending.UserId,holiday,now,CancellationToken.None));
        await using(var count=new NpgsqlCommand("SELECT count(*)::int FROM player_present_inbox WHERE source_kind='holiday_letter';",c))Assert.Equal(0,(int)(await count.ExecuteScalarAsync())!);
        await using(var drop=new NpgsqlCommand("DROP TRIGGER reject_holiday_audit ON audit_events;",c))await drop.ExecuteNonQueryAsync();
        var result=await store.DeliverAsync(pending.UserId,holiday,now,CancellationToken.None);
        Assert.Equal(PresentboxDeliveryStatus.Created,result!.Status);
    }
    private sealed class MutableClock(DateTimeOffset now):TimeProvider
    { public DateTimeOffset Now=now;public override DateTimeOffset GetUtcNow()=>Now.ToUniversalTime(); }

    [Fact]
    public async Task AtomicDeliveryFreezesSavedHomeSelectionAndSurvivesRebuildSwitchAndReceiveReplay()
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests.PostgresNormalShopEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory(); using var client = factory.CreateClient();
        var players = factory.Services.GetRequiredService<IPlayerStore>();
        var pending = await players.GetOrCreatePendingAsync("holiday-"+Guid.NewGuid().ToString("N"), CancellationToken.None);
        await players.MarkCreatedAsync(pending.UserId, pending.AccessToken, CancellationToken.None);
        var player = await players.LoginAsync(pending.UserId, CancellationToken.None);
        await players.SetFavoriteUnitAsync(player.UserId, player.AccessToken, player.SessionId, 8906, CancellationToken.None);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        var catalog = HolidayLetterTests.Catalog(); var holiday = catalog.Events[0]; var now = holiday.StartsAt.AddHours(8).ToUniversalTime();
        var store = new PostgresHolidayLetterStore(config, catalog);
        Assert.Null(await store.DeliverAsync(player.UserId, holiday, holiday.StartsAt.AddTicks(-1), CancellationToken.None));
        var results = await Task.WhenAll(Enumerable.Range(0,8).Select(_ => store.DeliverAsync(player.UserId, holiday, now, CancellationToken.None)));
        var result = Assert.Single(results, r => r is not null)!;
        Assert.Equal(PresentboxDeliveryStatus.Created, result.Status);
        var item = Assert.IsType<PresentboxItem>(result.Item);
        Assert.Equal(8906, item.SourceId); Assert.EndsWith("——朝人", item.Message);
        await players.SetFavoriteUnitAsync(player.UserId, player.AccessToken, player.SessionId, 21101, CancellationToken.None);
        Assert.Null(await new PostgresHolidayLetterStore(config, catalog).DeliverAsync(player.UserId, holiday, now.AddHours(2), CancellationToken.None));
        Assert.Null(await store.DeliverAsync(player.UserId, holiday, holiday.EndsAt, CancellationToken.None));
        var inbox = factory.Services.GetRequiredService<IPresentboxStore>();
        var before = await scope.ReadAssetsAsync(player.UserId);
        var command = new PresentboxReceiveCommand(player.UserId, new[]{item.SlotId}, item.PostedAtUtc,
            now.AddSeconds(1), "holiday-receive-"+Guid.NewGuid().ToString("N"), "holiday-fingerprint");
        var received = await inbox.ReceiveAsync(command, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Completed, received.Status);
        var replay = await inbox.ReceiveAsync(command, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Replayed, replay.Status); Assert.Equal(received.ResponseJson,replay.ResponseJson);
        Assert.Equal(before.FreeCoin + 50_000, (await scope.ReadAssetsAsync(player.UserId)).FreeCoin);
        Assert.Equal(item.Message, Assert.Single(await inbox.ListHolidayLettersAsync(
            player.UserId, now.AddHours(3), CancellationToken.None)).Message);
        Assert.Null(await store.DeliverAsync(player.UserId, holiday, now.AddHours(3), CancellationToken.None));
        await using var connection = new NpgsqlConnection(scope.ConnectionString); await connection.OpenAsync();
        await using var count = new NpgsqlCommand("SELECT count(*)::int FROM player_present_inbox WHERE user_id=@u AND source_kind='holiday_letter';", connection);
        count.Parameters.AddWithValue("u",player.UserId); Assert.Equal(1, (int)(await count.ExecuteScalarAsync())!);
    }
}
