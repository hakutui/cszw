using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// Preload and home are the two responses that seed a fresh client, and the client
/// binds both to a declared DTO with Newtonsoft — a field the server never sends,
/// or sends as a bare null, lands on the client as null and throws at the first
/// dereference rather than at parse time. These tests pin the response against the
/// field list decompiled from PreloadResponseData / HomeResponseData so a dropped
/// field fails here instead of on a device.
/// </summary>
public sealed class StartupResponseShapeIntegrationTests(LostFlagFactory baseFactory) :
    IClassFixture<LostFlagFactory>
{
    private readonly WebApplicationFactory<Program> factory = baseFactory.WithWebHostBuilder(
        builder => builder.ConfigureServices(services =>
        {
            // Response-shape checks do not exercise registration gifts.

        }));

    /// <summary>Fields of PreloadResponseData (TypeDefIndex 5351).</summary>
    private static readonly string[] PreloadDtoFields =
    [
        "game_settings", "user_status", "user_deposit_amount", "opened_event_ids",
        "stamina_recovery_use_precious_coin_num", "stamina_recovery_precious_coin_num",
        "friend_code", "user_units", "user_items", "user_stages", "user_episodes",
        "user_equipments", "user_ornaments", "user_auto_words", "user_training_statuses",
        "user_trainings", "campaign_ids", "user_missions", "profile_settings",
        "friend_request_settings", "profile", "sent_user_ids",
        "latest_purchase_item_period_start_time", "user_rescue_status",
        "user_rescue_requests", "user_raid_decks", "user_totalwar_decks",
        "user_totalwar_stage_deck_infos", "user_totalwar_stages"
    ];

    /// <summary>Fields of HomeResponseData (TypeDefIndex 5302).</summary>
    private static readonly string[] HomeDtoFields =
    [
        "user_status", "user_deposit_amount", "opened_event_ids", "stamina_recovery_use_precious_coin_num",
        "stamina_recovery_precious_coin_num", "user_units", "user_items", "user_stages",
        "user_episodes", "user_equipments", "user_auto_words", "user_training_statuses",
        "user_trainings", "received_login_bonuses", "enable_premium_login_bonuses",
        "unlocked_unit_message_ids", "user_decks", "gone_unit_ids", "released_stage_ids",
        "released_episode_ids", "released_training_ids", "information_ids",
        "converted_items", "battle_in_progress_raid_info",
        "unchecked_user_raid_jackpot_results", "user_home_setting",
        "is_regulated_username", "is_regulated_profile", "suspended_rescue_accept_info",
        "totalwar_info"
    ];

    /// <summary>The four lists of JsonMissionCategoryData (TypeDefIndex 5334).</summary>
    private static readonly string[] MissionCategories =
        ["daily_missions", "normal_missions", "campaign_missions", "event_missions"];

    /// <summary>
    /// The modes these containers describe are not built in this deployment. The
    /// client reads a null here as "no raid in progress / no pending rescue / no
    /// total war", which is what keeps those entry points quiet — filling them with
    /// empty objects would announce the modes as live. This asserts the nulls stay.
    /// </summary>
    private static readonly string[] HomeUnbuiltModeContainers =
        ["battle_in_progress_raid_info", "suspended_rescue_accept_info", "totalwar_info"];

    /// <summary>
    /// The profile scene is null until the player authors one, and the client is
    /// built for exactly that: ProfileSettingData carries both IsNullOrEmpty(...)
    /// and DefaultResponseData(). MissionResponseData carries neither — that is
    /// what separates a null the client absorbs from one that crashes it.
    /// </summary>
    private const string PlayerAuthoredProfile = "profile";

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PreloadCarriesEveryFieldTheClientDtoDeclares(string prefix)
    {
        var body = await GetStartupBodyAsync(prefix, "user/preload");

        AssertCarriesAll(body, PreloadDtoFields);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeSalePreviewMatchesBronzeSilverAndGoldSettlement(string prefix)
    {
        var body = await GetStartupBodyAsync(prefix, "user/preload");
        var settings = body["game_settings"]!.AsArray().Select(x => x!.AsObject()).ToArray();
        Assert.Equal(settings.Length, settings.Select(x => x["id"]!.GetValue<string>()).Distinct().Count());
        int Read(string category, int index) => int.Parse(settings.SingleOrDefault(x =>
            x["key_category"]!.GetValue<string>() == category &&
            x["key_id"]!.GetValue<string>() == index.ToString())?["value"]?.GetValue<string>() ?? "0");
        // Mirror the native consumer: type != 1 returns zero before consulting settings.
        int Preview(int type, int rarity, int extended) => type == 1 ? Read($"dust_num_rarity_{rarity}", extended) : 0;
        Assert.Equal(10, Preview(1, 3, 0));
        Assert.Equal(20, Preview(1, 3, 0) + Preview(1, 3, 5));
        for (var extended = 0; extended <= 5; extended++)
        {
            Assert.Equal(10, Preview(1, 3, extended));
            Assert.Equal(1, Preview(1, 1, extended));
            Assert.Equal(2, Preview(1, 2, extended));
            Assert.Equal(0, Preview(3, 3, extended));
        }
        Assert.True(Read("max_num_dust", 0) > 100);
        Assert.True(Read("dust_start_date", 0) > 0);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PreloadUsesEmptyRescueDatesWhenNoHistoryExists(string prefix)
    {
        var body = await GetStartupBodyAsync(prefix, "user/preload");
        var status = Assert.IsType<JsonObject>(body["user_rescue_status"]);

        foreach (var field in new[] { "last_reward_received_time", "last_requested_time" })
            Assert.Equal(string.Empty, status[field]!.GetValue<string>());
        foreach (var field in new[] { "rescue_point", "accept_point", "reward_received_count", "requested_count" })
            Assert.Equal("0", status[field]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HomeCarriesEveryFieldTheClientDtoDeclares(string prefix)
    {
        var body = await GetStartupBodyAsync(prefix, "user/home");

        AssertCarriesAll(body, HomeDtoFields);
    }

    /// <summary>
    /// UserMissionData.Init projects missions.daily/normal/campaign/event straight
    /// out of this field with no null check, so a null board is a crash the moment
    /// the client caches preload — not a quiet "no missions".
    /// </summary>
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PreloadSendsTheMissionBoardAsAnObjectRatherThanNull(string prefix)
    {
        var body = await GetStartupBodyAsync(prefix, "user/preload");

        var board = Assert.IsType<JsonObject>(body["user_missions"]);
        var missions = Assert.IsType<JsonObject>(board["missions"]);
        foreach (var category in MissionCategories)
        {
            Assert.True(missions.ContainsKey(category), $"Board is missing '{category}'.");
            Assert.IsType<JsonArray>(missions[category]);
        }
    }

    /// <summary>
    /// Both routes answer the same MissionResponseData, so preload has to agree with
    /// the route that has always built the board correctly. Comparing the whole board
    /// rather than its keys is deliberate: a preload that quietly fell back to an
    /// empty board would still carry the right keys, and the client would open on a
    /// board that disagrees with the one /mission/list hands it moments later.
    /// </summary>
    [Fact]
    public async Task ThePreloadMissionBoardIsTheBoardMissionListSends()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var preload = await PostAsync(protocol, session, "/api/user/preload");
        var list = await PostAsync(protocol, session, "/api/mission/list");

        Assert.Equal(
            list["missions"]!.ToJsonString(),
            preload["user_missions"]!["missions"]!.ToJsonString());
    }

    /// <summary>
    /// A player who has cleared nothing still gets the full board, with every
    /// category present and empty. This is the state every new account starts in,
    /// so it is the one the mission cache is built from most often.
    /// </summary>
    [Fact]
    public async Task ANewPlayerGetsEveryMissionCategoryEmptyRatherThanAbsent()
    {
        var body = await GetStartupBodyAsync("/api", "user/preload");

        var missions = body["user_missions"]!["missions"]!.AsObject();
        foreach (var category in MissionCategories)
        {
            Assert.Empty(missions[category]!.AsArray());
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HomeLeavesTheUnbuiltModeContainersNull(string prefix)
    {
        var body = await GetStartupBodyAsync(prefix, "user/home");

        foreach (var field in HomeUnbuiltModeContainers)
        {
            Assert.True(body.ContainsKey(field), $"Response is missing '{field}'.");
            Assert.Null(body[field]);
        }
    }

    private static void AssertCarriesAll(JsonObject body, string[] fields)
    {
        foreach (var field in fields)
        {
            Assert.True(body.ContainsKey(field), $"Response is missing '{field}'.");
            if (!HomeUnbuiltModeContainers.Contains(field) && field != PlayerAuthoredProfile)
            {
                Assert.True(body[field] is not null, $"Response sends '{field}' as null.");
            }
        }
    }

    private async Task<JsonObject> GetStartupBodyAsync(string prefix, string route)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        return await PostAsync(protocol, session, $"{prefix}/{route}");
    }

    private static async Task<JsonObject> PostAsync(
        ProtocolTestClient protocol,
        SessionCredentials session,
        string path)
    {
        var response = await protocol.PostEncryptedAsync(
            path,
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"startup-shape-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!
            .GetValue<string>();

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);

        return new SessionCredentials(
            userId,
            cryptoKey,
            login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>());
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId);
}
