using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PlayerProtocolProjectionTests
{
    [Fact]
    public void UserStatusDefaultsToTheStarterCompatibilityRank()
    {
        var player = CreatePlayer();

        var status = LostFlag.Server.Application.PlayerProtocolProjection.BuildUserStatus(
            player,
            DateTimeOffset.UnixEpoch);

        Assert.Equal(
            CompatibilityPlayerRankPolicy.DefaultRank.ToString(),
            status["rank"]!.GetValue<string>());
    }

    [Fact]
    public void UserStatusProjectsTheConfiguredCompatibilityPlayerRank()
    {
        var player = CreatePlayer();

        var status = LostFlag.Server.Application.PlayerProtocolProjection.BuildUserStatus(
            player,
            new DateTimeOffset(2026, 4, 23, 13, 59, 59, TimeSpan.FromHours(9)),
            playerRank: CompatibilityPlayerRankPolicy.ExpCaptureProjectionRank);

        Assert.Equal(
            CompatibilityPlayerRankPolicy.ExpCaptureProjectionRank.ToString(),
            status["rank"]!.GetValue<string>());
        Assert.Equal("0", status["exp"]!.GetValue<string>());
    }

    [Fact]
    public void UserStatusProjectsPersistedGrowthWhenTheCompatibilityRankIsDefault()
    {
        var player = CreatePlayer() with { UserRank = 7, UserExp = 4321 };

        var status = LostFlag.Server.Application.PlayerProtocolProjection.BuildUserStatus(
            player,
            DateTimeOffset.UnixEpoch,
            playerRank: CompatibilityPlayerRankPolicy.DefaultRank);

        Assert.Equal("7", status["rank"]!.GetValue<string>());
        Assert.Equal("4321", status["exp"]!.GetValue<string>());
    }

    [Fact]
    public void UserStatusProjectsThePersistedUserComment()
    {
        var status = LostFlag.Server.Application.PlayerProtocolProjection.BuildUserStatus(
            CreatePlayer() with { UserComment = "Local comment" },
            DateTimeOffset.UnixEpoch);

        Assert.Equal("Local comment", status["user_comment"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(0, TutorialProgression.CreateUserGamePhase)]
    [InlineData(1, TutorialProgression.CreateUserGamePhase)]
    [InlineData(2, TutorialProgression.UserNameRegistrationGamePhase)]
    [InlineData(5, TutorialProgression.UserNameRegistrationGamePhase)]
    [InlineData(19, TutorialProgression.UserNameRegistrationGamePhase)]
    [InlineData(20, TutorialProgression.FinishAllTutorialGamePhase)]
    [InlineData(75, TutorialProgression.FinishAllTutorialGamePhase)]
    public void UserStatusProjectsTheTutorialGamePhase(
        int introductionCheckpoint,
        int expectedGamePhase)
    {
        var player = CreatePlayer() with
        {
            IntroductionCheckpoint = introductionCheckpoint,
            TutorialGachaPlayed = false
        };

        var status = LostFlag.Server.Application.PlayerProtocolProjection.BuildUserStatus(
            player,
            DateTimeOffset.UnixEpoch);

        Assert.Equal(
            expectedGamePhase.ToString(),
            status["game_phase"]!.GetValue<string>());
    }

    [Fact]
    public void LegacyPlayedGachaStateProjectsThePostGachaTutorialBoundary()
    {
        var player = CreatePlayer() with
        {
            IntroductionCheckpoint = 20,
            TutorialGachaPlayed = true
        };

        var status = LostFlag.Server.Application.PlayerProtocolProjection.BuildUserStatus(
            player,
            DateTimeOffset.UnixEpoch);
        var tutorial = LostFlag.Server.Application.PlayerProtocolProjection.BuildUserTutorial(
            player);

        Assert.Equal(
            TutorialProgression.FinishAllTutorialGamePhase.ToString(),
            status["game_phase"]!.GetValue<string>());
        Assert.Equal(
            TutorialProgress.CompatibilityPostGachaCheckpoint.ToString(),
            tutorial["introduction_checkpoint"]!.GetValue<string>());
    }

    [Fact]
    public void UserStatusRejectsANegativeTutorialCheckpoint()
    {
        var player = CreatePlayer() with
        {
            IntroductionCheckpoint = -1,
            TutorialGachaPlayed = false
        };

        Assert.Throws<ArgumentOutOfRangeException>(
            () => LostFlag.Server.Application.PlayerProtocolProjection.BuildUserStatus(
                player,
                DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void UserStatusRejectsAnInvalidCompatibilityPlayerRank()
    {
        var player = CreatePlayer();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => LostFlag.Server.Application.PlayerProtocolProjection.BuildUserStatus(
                player,
                DateTimeOffset.UnixEpoch,
                playerRank: CompatibilityPlayerRankPolicy.MinimumRank - 1));

        Assert.Throws<ArgumentOutOfRangeException>(
            () => LostFlag.Server.Application.PlayerProtocolProjection.BuildUserStatus(
                player,
                DateTimeOffset.UnixEpoch,
                playerRank: CompatibilityPlayerRankPolicy.MaximumRank + 1));
    }

    [Theory]
    [InlineData(0, 80)]
    [InlineData(79, 80)]
    [InlineData(80, 80)]
    public void StaminaRecoveryTimestampsStayOnTheServerTimeTheHeaderReports(
        int current,
        int max)
    {
        // The native client renders the refill timer as
        // stamina_full_recovery_time minus the response header's server_time.
        // Emitting a timestamp frozen at the configured compatibility origin
        // made that difference grow more negative by one day for every day the
        // deployment stayed up, and the client clamped the overflow to
        // 99:59:59. Whatever "now" the caller passes, the countdown has to be
        // measured from it.
        var serverTime = new DateTimeOffset(2026, 5, 1, 8, 59, 59, TimeSpan.FromHours(9));
        var status = LostFlag.Server.Application.PlayerProtocolProjection.BuildUserStatus(
            CreatePlayer(),
            serverTime,
            new BattleStaminaState(max, current, ReservedStamina: 0));

        var fullRecovery = ParseProjectedTime(status, "stamina_full_recovery_time", serverTime.Offset);
        var lastRecovery = ParseProjectedTime(status, "stamina_last_recovery_time", serverTime.Offset);

        Assert.True(fullRecovery >= serverTime, "the refill timer must never run backwards");
        Assert.True(lastRecovery <= serverTime, "the last refill cannot be in the future");
        Assert.True(
            fullRecovery - serverTime < TimeSpan.FromHours(100),
            "a countdown the native widget cannot format renders as 99:59:59");
        Assert.Equal(current >= max, fullRecovery == serverTime);
    }

    [Fact]
    public void StaminaRefillCountdownMatchesTheMissingPointsAndTheirPartialInterval()
    {
        var serverTime = new DateTimeOffset(2026, 5, 1, 8, 59, 59, TimeSpan.FromHours(9));
        var interval = LostFlag.Server.Configuration
            .NativeBattleGameSettingsProjectionPolicy.StaminaAutoRecoveryIntervalSeconds;
        var perInterval = LostFlag.Server.Configuration
            .NativeBattleGameSettingsProjectionPolicy.StaminaAutoRecoveryValue;
        const int elapsed = 42;

        var status = LostFlag.Server.Application.PlayerProtocolProjection.BuildUserStatus(
            CreatePlayer(),
            serverTime,
            new BattleStaminaState(80, 80 - (2 * perInterval), ReservedStamina: 0, elapsed));

        // Two points missing, so two intervals minus the progress already made
        // toward the next one.
        Assert.Equal(
            serverTime.AddSeconds((2 * interval) - elapsed),
            ParseProjectedTime(status, "stamina_full_recovery_time", serverTime.Offset));
        Assert.Equal(
            serverTime.AddSeconds(-elapsed),
            ParseProjectedTime(status, "stamina_last_recovery_time", serverTime.Offset));
    }

    /// <summary>
    /// The protocol wire format carries no offset, so these timestamps are
    /// wall-clock in whatever zone the caller's server time used. Reattaching
    /// that offset is what makes them comparable to it.
    /// </summary>
    private static DateTimeOffset ParseProjectedTime(
        System.Text.Json.Nodes.JsonObject status,
        string propertyName,
        TimeSpan offset) =>
        new(
            DateTime.ParseExact(
                status[propertyName]!.GetValue<string>(),
                LostFlag.Server.Protocol.ProtocolCodec.ServerTimeFormat,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None),
            offset);

    private static PlayerRecord CreatePlayer() =>
        new(
            UserId: 1,
            DeviceUuid: "device",
            AliasId: "alias",
            UserName: "player",
            CryptoKey: "crypto",
            AccessToken: "access",
            SessionId: "session",
            IsCreated: true,
            TotalLoginCount: 1,
            LastLoginAt: null,
            IntroductionCheckpoint: 20,
            TutorialGachaPlayed: true,
            CheckedFunctionIds: [])
        {
            FavoriteUnitId = CompatibilityPlayerDefaults.FavoriteUnitId
        };
}
