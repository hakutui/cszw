using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class HolidayLetterLongTermReadingTests
{
    [Theory]
    [InlineData("2024-02-29T15:30:00+00:00", "2054-02-28T15:30:00+00:00")]
    [InlineData("2024-02-29T00:30:00+09:00", "2054-02-28T15:30:00+00:00")]
    public void ReadingDeadlineAddsThirtyCalendarYearsInUtc(string posted, string expected)
    {
        var command = Letter(1001, "deadline", DateTimeOffset.Parse(posted, CultureInfo.InvariantCulture));
        var item = new PresentboxItem(1, command.UserId, command.DeliveryKey, command.SourceKind,
            command.SourceId, command.AssortmentType, command.AssetId, command.Amount, command.Message,
            command.PostedAtUtc, command.ExpiresAtUtc!.Value, null);
        var deadline = DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture);

        Assert.Equal(deadline, HolidayLetterInformation.ReadingExpiresAtUtc(item));
        Assert.Equal(TimeSpan.Zero, HolidayLetterInformation.ReadingExpiresAtUtc(item).Offset);
        foreach (var includeBody in new[] { false, true })
        {
            var information = HolidayLetterInformation.Build(item, includeBody);
            Assert.Equal(PresentboxPolicy.FormatProtocolTime(deadline), information["period_end_time"]!.GetValue<string>());
            Assert.Equal(includeBody ? item.Message : "", information["message"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task InMemoryKeepsReceivedAndExpiredLettersWithoutReissuingRewards()
    {
        var assets = new InMemoryBattleSettlementStore();
        var inbox = new InMemoryPresentboxStore(assets);
        await VerifyStoreAsync(inbox, 1001, 1002,
            async () => (await assets.GetAssetsAsync(1001, CancellationToken.None)).FreeCoin);
    }

    internal static PresentboxDeliveryCommand Letter(long userId, string key, DateTimeOffset postedAt) =>
        new(userId, "holiday-letter:" + key, "holiday_letter", 6101, 1002, 0, 37,
            "【节日来信】\n冻结的完整正文\n——可可啵", postedAt, postedAt.AddDays(7), null);

    internal static async Task<(PresentboxItem Received, PresentboxItem Expired)> VerifyStoreAsync(
        IPresentboxStore inbox, long userId, long otherUserId, Func<Task<long>> balance)
    {
        // UTC is February 28; adding years in Tokyo's February 29 would expire a day early.
        var postedAt = new DateTimeOffset(2024, 2, 29, 0, 30, 0, TimeSpan.FromHours(9)).ToUniversalTime();
        var initialBalance = await balance();
        var receivedCommand = Letter(userId, "received", postedAt);
        var received = Assert.IsType<PresentboxItem>((await inbox.DeliverAsync(receivedCommand, CancellationToken.None)).Item);
        var receiveCommand = new PresentboxReceiveCommand(userId, [received.SlotId], postedAt,
            postedAt.AddSeconds(1), "longterm-receive", "longterm-receive");
        var firstReceipt = await inbox.ReceiveAsync(receiveCommand, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Completed, firstReceipt.Status);
        var replay = await inbox.ReceiveAsync(receiveCommand, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Replayed, replay.Status);
        Assert.Equal(firstReceipt.ResponseJson, replay.ResponseJson);
        Assert.Equal(initialBalance + received.Amount, await balance());

        var expiredCommand = Letter(userId, "expired", postedAt);
        var expired = Assert.IsType<PresentboxItem>((await inbox.DeliverAsync(expiredCommand, CancellationToken.None)).Item);
        await inbox.DeliverAsync(Letter(otherUserId, "foreign", postedAt), CancellationToken.None);
        await inbox.DeliverAsync(Letter(userId, "wrong-source", postedAt) with { SourceKind = "reward" }, CancellationToken.None);
        await inbox.DeliverAsync(Letter(userId, "wrong-key", postedAt) with { DeliveryKey = "reward:letter" }, CancellationToken.None);
        await inbox.DeliverAsync(Letter(userId, "future", postedAt.AddDays(9)), CancellationToken.None);

        var afterGiftExpiry = postedAt.AddDays(8);
        await inbox.RefreshAndCountPendingAsync(userId, afterGiftExpiry, CancellationToken.None);
        var letters = await inbox.ListHolidayLettersAsync(userId, afterGiftExpiry, CancellationToken.None);
        Assert.Equal(new[] { received.SlotId, expired.SlotId }.Order(), letters.Select(item => item.SlotId).Order());
        Assert.All(letters, item =>
        {
            Assert.Equal(received.Message, item.Message);
            Assert.Equal(postedAt.ToUniversalTime().AddDays(7), item.ExpiresAtUtc);
        });
        Assert.NotNull(Assert.Single(letters, item => item.SlotId == received.SlotId).ReceivedAtUtc);
        Assert.Equal("expired", Assert.Single(letters, item => item.SlotId == expired.SlotId).LossReason);
        Assert.Empty(await inbox.ListHolidayLettersAsync(userId, postedAt.AddTicks(-1), CancellationToken.None));

        var retry = await inbox.ReceiveAsync(receiveCommand with
        {
            SlotIds = [received.SlotId, expired.SlotId], RequestedAtUtc = afterGiftExpiry,
            OperationId = "longterm-new-receive", RequestFingerprint = "longterm-new-receive"
        }, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Completed, retry.Status);
        var retryBody = JsonNode.Parse(retry.ResponseJson!)!;
        Assert.Empty(retryBody["received_slots"]!.AsArray());
        Assert.Equal(new[] { expired.SlotId.ToString(CultureInfo.InvariantCulture) },
            retryBody["expired_slots"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Equal(PresentboxDeliveryStatus.Replayed,
            (await inbox.DeliverAsync(expiredCommand, CancellationToken.None)).Status);
        Assert.Equal(initialBalance + received.Amount, await balance());

        var deadline = new DateTimeOffset(2054, 2, 28, 15, 30, 0, TimeSpan.Zero);
        var beforeDeadline = await inbox.ListHolidayLettersAsync(userId, deadline.AddTicks(-1), CancellationToken.None);
        var atDeadline = await inbox.ListHolidayLettersAsync(userId, deadline, CancellationToken.None);
        foreach (var item in new[] { received, expired })
        {
            Assert.Contains(beforeDeadline, letter => letter.SlotId == item.SlotId);
            Assert.DoesNotContain(atDeadline, letter => letter.SlotId == item.SlotId);
        }
        Assert.Equal(initialBalance + received.Amount, await balance());
        return (received, expired);
    }
}

public sealed class PostgresHolidayLetterLongTermReadingTests
{
    [Fact]
    public async Task RealStoreKeepsLostLettersAndUsesUtcDeadlineInTokyoSession()
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests.PostgresNormalShopEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var players = factory.Services.GetRequiredService<IPlayerStore>();
        async Task<long> CreatePlayer()
        {
            var player = await players.GetOrCreatePendingAsync("letter-" + Guid.NewGuid().ToString("N"), CancellationToken.None);
            await players.MarkCreatedAsync(player.UserId, player.AccessToken, CancellationToken.None);
            return player.UserId;
        }
        var userId = await CreatePlayer();
        var otherUserId = await CreatePlayer();
        var connectionString = new NpgsqlConnectionStringBuilder(scope.ConnectionString) { ["Timezone"] = "Asia/Tokyo" }.ConnectionString;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = connectionString }).Build();
        var inbox = new PostgresPresentboxStore(configuration, new PostgresPlayerAssetStore(configuration),
            factory.Services.GetRequiredService<EquipmentProtocolProjection>());
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var timezone = new NpgsqlCommand("SHOW TIME ZONE;", connection))
            Assert.Equal("Asia/Tokyo", (string)(await timezone.ExecuteScalarAsync())!);

        var (_, expired) = await HolidayLetterLongTermReadingTests.VerifyStoreAsync(inbox, userId, otherUserId,
            async () => (await scope.ReadAssetsAsync(userId)).FreeCoin);
        var leapDayCommand = HolidayLetterLongTermReadingTests.Letter(userId, "utc-leap-day",
            new DateTimeOffset(2024, 2, 29, 15, 30, 0, TimeSpan.Zero));
        var leapDayLetter = Assert.IsType<PresentboxItem>(
            (await inbox.DeliverAsync(leapDayCommand, CancellationToken.None)).Item);
        await using (var loss = new NpgsqlCommand("UPDATE player_present_inbox SET loss_reason='capacity' WHERE slot_id=@slot;", connection))
        {
            loss.Parameters.AddWithValue("slot", expired.SlotId);
            Assert.Equal(1, await loss.ExecuteNonQueryAsync());
        }
        var now = expired.PostedAtUtc.AddDays(8);
        var tokyoLetters = await inbox.ListHolidayLettersAsync(userId, now, CancellationToken.None);
        Assert.Equal("capacity", Assert.Single(tokyoLetters, item => item.SlotId == expired.SlotId).LossReason);
        var utcConnectionString = new NpgsqlConnectionStringBuilder(scope.ConnectionString) { ["Timezone"] = "UTC" }.ConnectionString;
        var utcConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = utcConnectionString }).Build();
        var utcInbox = new PostgresPresentboxStore(utcConfiguration, new PostgresPlayerAssetStore(utcConfiguration),
            factory.Services.GetRequiredService<EquipmentProtocolProjection>());
        var deadline = new DateTimeOffset(2054, 2, 28, 15, 30, 0, TimeSpan.Zero);
        foreach (var instant in new[] { now, deadline.AddTicks(-1), deadline })
        {
            var expected = await inbox.ListHolidayLettersAsync(userId, instant, CancellationToken.None);
            Assert.Equal(instant < deadline, expected.Any(item => item.SlotId == leapDayLetter.SlotId));
            var utcLetters = await utcInbox.ListHolidayLettersAsync(userId,
                instant.ToOffset(TimeSpan.FromHours(-5)), CancellationToken.None);
            Assert.Equal(expected.Select(item => item.SlotId), utcLetters.Select(item => item.SlotId));
        }
    }
}
