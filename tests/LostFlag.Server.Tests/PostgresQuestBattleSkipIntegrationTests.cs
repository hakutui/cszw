using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresQuestBattleSkipIntegrationTests
{
    [Theory]
    [InlineData("/api", 110110101, 300)]
    [InlineData("/api0000", 110110101, 300)]
    [InlineData("/api", 110122101, 3500)]
    [InlineData("/api0000", 110122101, 3500)]
    [InlineData("/api", 110130201, 3500)]
    [InlineData("/api0000", 110130201, 3500)]
    public async Task TenMainlineSkipsGuaranteeMasterCoinsAndReplayAfterRebuild(
        string prefix, int stageId, int coinPerRun)
    {
        const int skipCount = 10;
        const string operationId = "postgres-mainline-guaranteed-coin-001";
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        SessionCredentials session;
        long userId;
        long coinBefore;

        using (var setupFactory = scope.CreateFactory())
        {
            await PublishSkipReleaseAsync(setupFactory.Services);
            using var setupClient = setupFactory.CreateClient();
            var setupProtocol = new ProtocolTestClient(setupClient);
            session = await EstablishSessionAsync(setupProtocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await scope.SeedClearedStageAsync(userId, stageId);
            await GrantSkipTicketsAsync(setupFactory.Services, userId, amount: skipCount);
            await setupFactory.Services.GetRequiredService<IBattleSettlementStore>()
                .GetStaminaAsync(userId, CancellationToken.None);
            await scope.SetStaminaAsync(userId, currentStamina: 200);
            coinBefore = (await setupFactory.Services.GetRequiredService<IPlayerAssetReader>()
                .GetAssetsAsync(userId, CancellationToken.None)).OrdinaryCoin;
        }

        // Each run selects a non-coin from the guaranteed box and misses both optional boxes.
        var random = new SequenceRandomSource(Enumerable.Range(0, skipCount)
            .SelectMany(_ => new[] { 0, 0, 9_999, 9_999 }).ToArray());
        string firstResponseJson;
        SkipPersistenceState afterFirst;
        var expectedCoin = (long)skipCount * coinPerRun;
        using (var factory = scope.CreateFactory(random))
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var first = await PostSkipAsync(
                protocol, prefix, session, SkipBody(skipCount, stageId), operationId);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var firstBody = protocol.DecryptResponseBody(first, session.CryptoKey);
            firstResponseJson = firstBody.ToJsonString();
            Assert.Equal(expectedCoin.ToString(CultureInfo.InvariantCulture),
                firstBody["reward"]!["ordinary_coin"]!.GetValue<string>());
            Assert.Equal(0, random.Remaining);
            afterFirst = await ReadStateAsync(factory.Services, userId, stageId);
            Assert.Equal(skipCount + 1, afterFirst.ClearCount);
            Assert.Equal(0L, afterFirst.SkipTicketBalance);
            Assert.Equal(coinBefore + expectedCoin,
                (await factory.Services.GetRequiredService<IPlayerAssetReader>()
                    .GetAssetsAsync(userId, CancellationToken.None)).OrdinaryCoin);

            var replay = await PostSkipAsync(
                protocol, prefix, session, SkipBody(skipCount, stageId), operationId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(firstResponseJson,
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
            Assert.Equal(afterFirst, await ReadStateAsync(factory.Services, userId, stageId));
        }

        using var rebuiltFactory = scope.CreateFactory(new SequenceRandomSource());
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var reauthenticated = await ReauthenticateAsync(rebuiltProtocol, prefix, session.DeviceUuid);
        var rebuiltReplay = await PostSkipAsync(
            rebuiltProtocol, prefix, reauthenticated, SkipBody(skipCount, stageId), operationId);
        Assert.Equal(HttpStatusCode.OK, rebuiltReplay.StatusCode);
        Assert.Equal(firstResponseJson,
            rebuiltProtocol.DecryptResponseBody(rebuiltReplay, reauthenticated.CryptoKey)
                .ToJsonString());
        Assert.Equal(afterFirst, await ReadStateAsync(rebuiltFactory.Services, userId, stageId));
        Assert.Equal(coinBefore + expectedCoin,
            (await rebuiltFactory.Services.GetRequiredService<IPlayerAssetReader>()
                .GetAssetsAsync(userId, CancellationToken.None)).OrdinaryCoin);
        Assert.Equal(skipCount, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'drop' " +
            "AND assortment_type = 1101 AND asset_id = 0;", userId));
        Assert.Equal(expectedCoin, await scope.SumAsync(
            "SELECT COALESCE(SUM(delta), 0) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'drop' " +
            "AND assortment_type = 1101 AND asset_id = 0;", userId));
        Assert.Equal(skipCount, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_runs runs " +
            "JOIN ordinary_battle_skip_operations operations USING (operation_id) " +
            "JOIN battle_tickets tickets ON tickets.ticket_id = runs.ticket_id " +
            "WHERE operations.user_id = @user_id " +
            $"AND tickets.drop_snapshot_json ->> 'mainline_coin_guarantee_revision' = '{OrdinaryBattleDropSnapshotPolicy.CoinGuaranteeRevision}' " +
            "AND (SELECT COUNT(*) FROM jsonb_array_elements(tickets.drop_snapshot_json -> 'grants') grant_item " +
            "WHERE grant_item ->> 'any_type' = '1101' AND grant_item ->> 'any_id' = '0' " +
            $"AND grant_item ->> 'any_num' = '{coinPerRun}') = 1;", userId));
        Assert.Equal(skipCount, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_tickets WHERE user_id = @user_id " +
            $"AND completed_response_json = '{PostgresBattleSettlementStore.OrdinarySkipResponseReference}';",
            userId));
        Assert.Equal(skipCount, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_player_growth_ledger growth " +
            "JOIN ordinary_battle_skip_runs runs USING (ticket_id) " +
            "WHERE growth.user_id = @user_id;", userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM (SELECT before_exp, LAG(after_exp) OVER (ORDER BY runs.run_index) previous_exp " +
            "FROM battle_player_growth_ledger growth JOIN ordinary_battle_skip_runs runs USING (ticket_id) " +
            "WHERE growth.user_id = @user_id) growth WHERE previous_exp IS NOT NULL AND before_exp <> previous_exp;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM (SELECT before_exp, before_level, " +
            "LAG(after_exp) OVER (PARTITION BY unit_id ORDER BY runs.run_index) previous_exp, " +
            "LAG(after_level) OVER (PARTITION BY unit_id ORDER BY runs.run_index) previous_level " +
            "FROM battle_unit_growth_ledger growth JOIN ordinary_battle_skip_runs runs USING (ticket_id) " +
            "WHERE growth.user_id = @user_id) growth " +
            "WHERE previous_exp IS NOT NULL AND (before_exp <> previous_exp OR before_level <> previous_level);",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_unit_growth_ledger growth " +
            "JOIN ordinary_battle_skip_runs runs USING (ticket_id) " +
            "JOIN player_units units ON units.user_id = growth.user_id AND units.unit_id = growth.unit_id " +
            $"WHERE growth.user_id = @user_id AND runs.run_index = {skipCount} " +
            "AND (units.level <> growth.after_level OR units.exp <> growth.after_exp);", userId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SkipBatchWritesFinalGrowthOnceWhilePreservingRankCapAndWastedExperience(string prefix)
    {
        const int stageId = 110110101;
        const int count = 3;
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        using var factory = scope.CreateFactory(new SequenceRandomSource(
            Enumerable.Range(0, count).SelectMany(_ => new[] { 0, 0, 9_999, 9_999 }).ToArray()));
        await PublishSkipReleaseAsync(factory.Services);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.SeedClearedStageAsync(userId, stageId);
        await GrantSkipTicketsAsync(factory.Services, userId, count);
        await factory.Services.GetRequiredService<IBattleSettlementStore>()
            .GetStaminaAsync(userId, CancellationToken.None);
        await scope.SetStaminaAsync(userId, currentStamina: 200);
        var catalog = factory.Services.GetRequiredService<BattleGrowthCatalog>();
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using (var seed = new NpgsqlCommand(
                         "UPDATE players SET user_rank=998,user_exp=@player_exp WHERE user_id=@user; " +
                         "UPDATE player_units SET level=149,exp=@unit_exp WHERE user_id=@user;", connection))
        {
            seed.Parameters.AddWithValue("user", userId);
            seed.Parameters.AddWithValue("player_exp", checked((int)catalog.PlayerRanks[^1].CumulativeExp - 1));
            seed.Parameters.AddWithValue("unit_exp", checked((int)catalog.UnitLevels[^1].CumulativeExp - 1));
            await seed.ExecuteNonQueryAsync();
        }
        await scope.InstallSkipGrowthWriteCounterAsync();
        var response = await PostSkipAsync(protocol, prefix, session, SkipBody(count, stageId), "rank-cap-batch");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM skip_growth_write_count WHERE user_id=@user_id AND kind='players';", userId));
        var recipients = await scope.CountAsync(
            "SELECT COUNT(DISTINCT unit_id) FROM battle_unit_growth_ledger WHERE user_id=@user_id;", userId);
        Assert.True(recipients > 0);
        Assert.Equal(recipients, await scope.CountAsync(
            "SELECT COUNT(*) FROM skip_growth_write_count WHERE user_id=@user_id AND kind='player_units';", userId));
        Assert.Equal(1, await scope.SumAsync(
            "SELECT SUM(user_exp_delta) FROM battle_player_growth_ledger WHERE user_id=@user_id;", userId));
        Assert.Equal(recipients, await scope.SumAsync(
            "SELECT SUM(unit_exp_delta) FROM battle_unit_growth_ledger WHERE user_id=@user_id;", userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_player_growth_ledger growth JOIN ordinary_battle_skip_runs runs USING(ticket_id) " +
            "WHERE growth.user_id=@user_id AND runs.run_index=1 AND before_rank=998 AND after_rank=999 AND user_exp_delta=1;", userId));
        Assert.Equal((count - 1) * recipients, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_unit_growth_ledger growth JOIN ordinary_battle_skip_runs runs USING(ticket_id) " +
            "WHERE growth.user_id=@user_id AND runs.run_index>1 AND after_level=150 AND unit_exp_delta=0;", userId));
        var player = await factory.Services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(userId, CancellationToken.None);
        Assert.Equal(999, player!.UserRank);
        Assert.Equal(catalog.PlayerRanks[^1].CumulativeExp, (long)player.UserExp);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SkipBatchResponseReferenceSupportsNativeFinishLegacyTicketsAndMissingReference(string prefix)
    {
        const int stageId = 110110101;
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        using var factory = scope.CreateFactory(new SequenceRandomSource(0, 0, 9_999, 9_999));
        await PublishSkipReleaseAsync(factory.Services);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.SeedClearedStageAsync(userId, stageId);
        await GrantSkipTicketsAsync(factory.Services, userId, amount: 1);
        await factory.Services.GetRequiredService<IBattleSettlementStore>()
            .GetStaminaAsync(userId, CancellationToken.None);
        await scope.SetStaminaAsync(userId, currentStamina: 200);
        var skip = await PostSkipAsync(protocol, prefix, session, SkipBody(1, stageId), "reference-native-finish");
        Assert.Equal(HttpStatusCode.OK, skip.StatusCode);
        var before = await ReadStateAsync(factory.Services, userId, stageId);
        var store = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var persisted = await scope.ReadLatestTicketAsync(userId, stageId);
        Assert.Equal(PostgresBattleSettlementStore.OrdinarySkipResponseReference, persisted.StoredResponseJson);
        // Exercise a database round trip with canonical JSON whitespace as well.
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using (var canonicalize = new NpgsqlCommand(
                         "UPDATE battle_tickets SET completed_response_json=@reference WHERE ticket_id=@ticket;", connection))
        {
            canonicalize.Parameters.AddWithValue("reference", "{ \"$lostflag_ordinary_skip_response\": 1 }");
            canonicalize.Parameters.AddWithValue("ticket", persisted.TicketId);
            await canonicalize.ExecuteNonQueryAsync();
        }
        var ticket = Assert.IsType<BattleTicketSnapshot>(await store.GetTicketAsync(
            userId, session.SessionId, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.NotEqual(PostgresBattleSettlementStore.OrdinarySkipResponseReference, ticket.StoredResponseJson);
        if (Environment.GetEnvironmentVariable("LOSTFLAG_TEST_COMPATIBLE_RECOVERY_DLL") is { Length: > 0 } recoveryDll)
        {
            // Deployment acceptance runs this against the separately built recovery
            // DLL, not a second instance of the candidate implementation.
            var load = new System.Runtime.Loader.AssemblyLoadContext("skip-recovery", isCollectible: true);
            load.Resolving += (_, name) => AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(assembly => assembly.GetName().Name == name.Name);
            try
            {
                var assembly = load.LoadFromAssemblyPath(Path.GetFullPath(recoveryDll));
                var type = assembly.GetType("LostFlag.Server.Storage.PostgresBattleSettlementStore", throwOnError: true)!;
                var constructor = Assert.Single(type.GetConstructors());
                var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                    { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
                var catalogType = assembly.GetType(typeof(OrdinaryMainlineDropCatalog).FullName!)!;
                var contentRoot = factory.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>().ContentRootPath;
                var ledger = assembly.GetType(typeof(MainlineStageLedgerCatalog).FullName!)!
                    .GetMethod("LoadFromContentRoot")!.Invoke(null, [contentRoot]);
                var recoveryCatalog = catalogType.GetMethod("LoadFromContentRoot")!.Invoke(null,
                    [contentRoot, ledger]);
                var arguments = constructor.GetParameters().Select(parameter =>
                    parameter.ParameterType == typeof(IConfiguration) ? (object)config :
                    parameter.Name == "ordinaryMainlineDropCatalog" ? recoveryCatalog : parameter.DefaultValue).ToArray();
                var recoveryStore = constructor.Invoke(arguments);
                var task = (Task)type.GetMethod("GetTicketAsync")!.Invoke(recoveryStore,
                    [userId, session.SessionId, DateTimeOffset.UtcNow, CancellationToken.None])!;
                await task;
                var restored = task.GetType().GetProperty("Result")!.GetValue(task)!;
                Assert.Equal(ticket.StoredResponseJson, restored.GetType().GetProperty("StoredResponseJson")!.GetValue(restored));
            }
            finally { load.Unload(); }
        }
        var directReplay = await store.FinishAsync(
            userId, session.SessionId, ticket.TicketId, ticket.CompletedRequestFingerprint!, 7,
            DateTimeOffset.UtcNow, _ => throw new InvalidOperationException("Replay must not settle again."),
            CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Replayed, directReplay.Status);
        Assert.Equal(ticket.StoredResponseJson, directReplay.StoredResponseJson);

        // The native finish bridge requires a matching finish-body fingerprint.
        // A skip normally has a different fingerprint, so set only this test row.
        var finishBody = BattleFinishBody(session, resultType: 1, enemyPositions: [1, 3], defeated: false);
        await using (var update = new NpgsqlCommand(
                         "UPDATE battle_tickets SET completed_request_fingerprint=@fingerprint WHERE ticket_id=@ticket;", connection))
        {
            update.Parameters.AddWithValue("fingerprint", JsonSemanticFingerprint.Compute(finishBody));
            update.Parameters.AddWithValue("ticket", ticket.TicketId);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }
        using (var rebuiltFactory = scope.CreateFactory(new SequenceRandomSource()))
        {
            var replayProtocol = new ProtocolTestClient(rebuiltFactory.CreateClient());
            var replay = await PostFinishAsync(replayProtocol, prefix, session, finishBody);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            var replayBody = replayProtocol.DecryptResponseBody(replay, session.CryptoKey);
            replayBody.Remove("opened_event_ids");
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ticket.StoredResponseJson!), replayBody));
        }
        Assert.Equal(before, await ReadStateAsync(factory.Services, userId, stageId));

        // Legacy full responses stay authoritative even without a skip-run link.
        await using (var legacy = new NpgsqlCommand(
                         "UPDATE battle_tickets SET completed_response_json=@response WHERE ticket_id=@ticket; " +
                         "DELETE FROM ordinary_battle_skip_runs WHERE ticket_id=@ticket;", connection))
        {
            legacy.Parameters.AddWithValue("response", ticket.StoredResponseJson!);
            legacy.Parameters.AddWithValue("ticket", ticket.TicketId);
            Assert.Equal(2, await legacy.ExecuteNonQueryAsync());
        }
        Assert.Equal(ticket.StoredResponseJson, (await store.GetTicketAsync(
            userId, session.SessionId, DateTimeOffset.UtcNow, CancellationToken.None))!.StoredResponseJson);
        await using (var corrupt = new NpgsqlCommand(
                         "UPDATE battle_tickets SET completed_response_json=@reference WHERE ticket_id=@ticket;", connection))
        {
            corrupt.Parameters.AddWithValue("reference", PostgresBattleSettlementStore.OrdinarySkipResponseReference);
            corrupt.Parameters.AddWithValue("ticket", ticket.TicketId);
            await corrupt.ExecuteNonQueryAsync();
        }
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetTicketAsync(
            userId, session.SessionId, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Contains("authoritative batch response", failure.Message);
    }

    [Theory]
    [InlineData("/api", 1, false)]
    [InlineData("/api0000", 1, false)]
    [InlineData("/api", 2, false)]
    [InlineData("/api0000", 2, false)]
    [InlineData("/api", 3, false)]
    [InlineData("/api0000", 3, false)]
    [InlineData("/api", 10, false)]
    [InlineData("/api0000", 10, false)]
    [InlineData("/api", 1, true)]
    [InlineData("/api0000", 1, true)]
    [InlineData("/api", 2, true)]
    [InlineData("/api0000", 2, true)]
    [InlineData("/api", 3, true)]
    [InlineData("/api0000", 3, true)]
    [InlineData("/api", 10, true)]
    [InlineData("/api0000", 10, true)]
    public async Task VeryHardSkipSupportsAffordableCountsAndPreservesRejectedBalances(
        string prefix, int skipCount, bool campaignActive)
    {
        const int stageId = 110130801;
        var costEach = campaignActive ? 10 : 20;
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        using var baseFactory = scope.CreateFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.UseSetting(
            "LostFlag:CompatibilityServerTime",
            campaignActive ? "2020-02-27T00:49:37+09:00" : "2026-10-14T00:00:00+09:00"));
        await PublishSkipReleaseAsync(factory.Services);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.SeedClearedStageAsync(userId, stageId);
        await GrantSkipTicketsAsync(factory.Services, userId, 10);
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user;", connection);
            command.Parameters.AddWithValue("user", userId);
            await command.ExecuteNonQueryAsync();
        }
        await factory.Services.GetRequiredService<IBattleSettlementStore>()
            .GetStaminaAsync(userId, CancellationToken.None);
        // The feedback sequence leaves 39 stamina: three native half-cost runs
        // must spend 30, rather than reject against the undiscounted 60.
        await scope.SetStaminaAsync(userId, currentStamina:
            campaignActive && skipCount == 3 ? 39 : skipCount * costEach);
        var before = await ReadStateAsync(factory.Services, userId, stageId);
        var request = SkipBody(skipCount, stageId);
        var first = await PostSkipAsync(protocol, prefix, session, request, "very-hard-affordable");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Null(first.Envelope["error"]);
        var responseBody = protocol.DecryptResponseBody(first, session.CryptoKey);
        var after = await ReadStateAsync(factory.Services, userId, stageId);
        Assert.Equal(before.ClearCount + skipCount, after.ClearCount);
        Assert.Equal(before.CurrentStamina - skipCount * costEach, after.CurrentStamina);
        Assert.Equal(before.SkipTicketBalance - skipCount, after.SkipTicketBalance);
        Assert.Equal(before.PlayerExperience + skipCount * 166, after.PlayerExperience);
        Assert.Equal(skipCount, await scope.CountAsync(
            $"SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id AND stage_id=110130801 AND stamina_cost={costEach};",
            userId));
        var replay = await PostSkipAsync(protocol, prefix, session, request, "very-hard-affordable");
        Assert.True(JsonNode.DeepEquals(responseBody, protocol.DecryptResponseBody(replay, session.CryptoKey)));
        Assert.Equal(after, await ReadStateAsync(factory.Services, userId, stageId));

        var beforeRejection = await ReadDefeatInvariantStateAsync(factory.Services, userId, stageId);
        var insufficient = await PostSkipAsync(protocol, prefix, session, SkipBody(2, stageId), "very-hard-insufficient");
        Assert.Equal(HttpStatusCode.OK, insufficient.StatusCode);
        Assert.Equal("4200", ErrorCode(insufficient));
        Assert.Equal("battle_insufficient_stamina", insufficient.Envelope["error"]!["reason"]!.GetValue<string>());
        Assert.Equal("50", Assert.Single(insufficient.Envelope["error"]!["btns"]!.AsArray())!["type"]!.GetValue<string>());
        Assert.Equal(after, await ReadStateAsync(factory.Services, userId, stageId));
        Assert.Equal(beforeRejection, await ReadDefeatInvariantStateAsync(factory.Services, userId, stageId));

        await scope.SetStaminaAsync(userId, currentStamina: 200);
        beforeRejection = await ReadDefeatInvariantStateAsync(factory.Services, userId, stageId);
        var insufficientTickets = await PostSkipAsync(
            protocol, prefix, session, SkipBody(10, stageId), "very-hard-ticket-insufficient");
        Assert.Equal(HttpStatusCode.OK, insufficientTickets.StatusCode);
        Assert.Equal("4200", ErrorCode(insufficientTickets));
        Assert.Equal("battle_skip_ticket_insufficient", insufficientTickets.Envelope["error"]!["reason"]!.GetValue<string>());
        Assert.Equal("50", Assert.Single(insufficientTickets.Envelope["error"]!["btns"]!.AsArray())!["type"]!.GetValue<string>());
        Assert.Equal(beforeRejection, await ReadDefeatInvariantStateAsync(factory.Services, userId, stageId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_operations WHERE user_id=@user_id;", userId));

        await GrantSkipTicketsAsync(factory.Services, userId, 1);
        await scope.SetStaminaAsync(userId, currentStamina: costEach);
        var beforeRetry = await ReadStateAsync(factory.Services, userId, stageId);
        var retry = await PostSkipAsync(protocol, prefix, session, SkipBody(1, stageId), "very-hard-insufficient");
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Null(retry.Envelope["error"]);
        var afterRetry = await ReadStateAsync(factory.Services, userId, stageId);
        Assert.Equal(beforeRetry.ClearCount + 1, afterRetry.ClearCount);
        Assert.Equal(beforeRetry.CurrentStamina - costEach, afterRetry.CurrentStamina);
        Assert.Equal(beforeRetry.SkipTicketBalance - 1, afterRetry.SkipTicketBalance);
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_operations WHERE user_id=@user_id;", userId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HakuSkipCreditsAndDisplaysDoubleExperienceWithDurableReplay(string prefix)
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        using var factory = scope.CreateFactory();
        await PublishSkipReleaseAsync(factory.Services);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await ClearFirstStageAsync(protocol, prefix, session);
        await scope.SeedClearedStageAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            QuestOptions.FirstNormalStageId);
        await GrantSkipTicketsAsync(factory.Services, userId, 2);
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var q = new NpgsqlCommand("INSERT INTO player_units(user_id,unit_id,unit_rank) " +
                "VALUES(@user,8901,3); INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level,updated_at) " +
                "VALUES(@user,8901,0,2,100890101,1,NOW()); UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user; " +
                "UPDATE player_battle_stamina SET max_stamina=100,current_stamina=100 WHERE user_id=@user;", c);
            q.Parameters.AddWithValue("user", userId);
            await q.ExecuteNonQueryAsync();
        }
        var players = factory.Services.GetRequiredService<IPlayerStore>();
        await players.ReplaceNormalDecksAsync(userId, session.AccessToken, session.SessionId,
            [new(1, [new(1, 101), new(3, 8901)])], CancellationToken.None);
        var before = (await players.GetByUserIdAsync(userId, CancellationToken.None))!;
        var request = SkipBody(2);
        var first = await PostSkipAsync(protocol, prefix, session, request, "haku-skip");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var body = protocol.DecryptResponseBody(first, session.CryptoKey);
        Assert.Equal("48", body["reward"]!["user_exp"]!.GetValue<string>());
        Assert.Equal("48", body["reward"]!["boost_user_exp"]!.GetValue<string>());
        Assert.Equal("48", body["reward"]!["unit_exp"]!.GetValue<string>());
        Assert.Equal("48", body["reward"]!["boost_unit_exp"]!.GetValue<string>());
        var after = (await players.GetByUserIdAsync(userId, CancellationToken.None))!;
        Assert.Equal(before.UserExp + 96, after.UserExp);
        foreach (var unitId in new[] { 101, 8901 })
            Assert.Equal(before.Units.Single(unit => unit.UnitId == unitId).Exp + 96,
                after.Units.Single(unit => unit.UnitId == unitId).Exp);
        using var rebuilt = scope.CreateFactory();
        var replayProtocol = new ProtocolTestClient(rebuilt.CreateClient());
        var replay = await PostSkipAsync(replayProtocol, prefix, session, request, "haku-skip");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(body, replayProtocol.DecryptResponseBody(replay, session.CryptoKey)));
        Assert.Equal(after.UserExp, (await rebuilt.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None))!.UserExp);
    }

    private const int NativeBattleVictoryResultType = 1;

    // The shipped 7.4.0 client sends Battle.Teams.Enemy directly as battle_result_type.
    private const int NativeBattleDefeatResultType = 2;
    private const int Q509NormalStageId = 110110509;
    private const int FourStarDrawingStageId = 110122101;
    private static readonly int[] Q509AndQ510EnemyPositions = [1, 2, 3, 5, 6];

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ReloginAllowsSkipWithoutAwardingOrSpendingAbandonedBattle(string prefix)
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        using var factory = scope.CreateFactory();
        await PublishSkipReleaseAsync(factory.Services);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await ClearFirstStageAsync(protocol, prefix, session);
        await scope.SeedClearedStageAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            QuestOptions.FirstNormalStageId);
        await GrantSkipTicketsAsync(factory.Services, userId, 2);
        var store = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var before = await store.GetStaminaAsync(userId, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, (await PostStartAsync(protocol, prefix, session,
            BattleStartBody(session, QuestOptions.FirstNormalStageId))).StatusCode);
        var ticket = (await store.GetTicketAsync(userId, session.SessionId,
            DateTimeOffset.UtcNow, CancellationToken.None))!;
        Assert.Equal(6, ticket.StaminaCost);
        var blocked = await PostSkipAsync(protocol, prefix, session, SkipBody(1));
        Assert.Equal("battle_already_active", ErrorCode(blocked));
        var fresh = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
        Assert.NotEqual(session.SessionId, fresh.SessionId);
        var skip = await PostSkipAsync(protocol, prefix, fresh, SkipBody(1), "skip-after-relogin");
        Assert.Equal(HttpStatusCode.OK, skip.StatusCode);
        var after = await store.GetStaminaAsync(userId, CancellationToken.None);
        Assert.Equal(0, after.ReservedStamina);
        Assert.Equal(before.CurrentStamina - 6, after.CurrentStamina);
        Assert.Equal(0, await scope.CountTicketRowsAsync("battle_reward_ledger", ticket.TicketId));
        Assert.Equal(0, await scope.CountTicketRowsAsync("player_asset_ledger", ticket.TicketId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id AND state='expired';", userId));
        var replay = await PostSkipAsync(protocol, prefix, fresh, SkipBody(1), "skip-after-relogin");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(protocol.DecryptResponseBody(skip, fresh.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(replay, fresh.CryptoKey).ToJsonString());
    }

    [Fact]
    public async Task PaidStageDefeatReleasesReservationPreservesRecoveryAnchorAndRollsBackFailedResponse()
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        using var factory = scope.CreateFactory();
        await PublishSkipReleaseAsync(factory.Services);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        const string prefix = "/api0000";
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.SeedClearedStageAsync(userId, QuestOptions.FirstNormalStageId);
        var before = await ReadDefeatInvariantStateAsync(
            factory.Services, userId, QuestOptions.FirstNormalStageId);
        var start = await PostStartAsync(
            protocol, prefix, session, BattleStartBody(session, QuestOptions.FirstNormalStageId));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var store = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var ticket = await store.GetTicketAsync(
            userId, session.SessionId, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.NotNull(ticket);
        Assert.Equal(6, ticket!.StaminaCost);
        Assert.Equal(6, (await store.GetStaminaAsync(userId, CancellationToken.None)).ReservedStamina);
        var anchor = await scope.ReadStaminaAnchorAsync(userId);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => store.FinishDefeatAsync(
            userId, session.SessionId, ticket.TicketId, "failed-response", DateTimeOffset.UtcNow,
            outcome =>
            {
                Assert.Equal(6, outcome.BeforeStamina.ReservedStamina);
                Assert.Equal(0, outcome.AfterStamina.ReservedStamina);
                Assert.Equal(outcome.BeforeStamina.CurrentStamina, outcome.AfterStamina.CurrentStamina);
                throw new InvalidOperationException("expected response failure");
            },
            CancellationToken.None));
        Assert.Equal("expected response failure", failure.Message);
        var active = await scope.ReadLatestTicketAsync(userId, QuestOptions.FirstNormalStageId);
        Assert.Equal("active", active.State);
        Assert.Null(active.StoredResponseJson);
        Assert.Equal(6, (await store.GetStaminaAsync(userId, CancellationToken.None)).ReservedStamina);
        Assert.Equal(anchor, await scope.ReadStaminaAnchorAsync(userId));

        var finish = await PostFinishAsync(
            protocol, prefix, session,
            BattleFinishBody(session, NativeBattleDefeatResultType, [1, 3], defeated: true));
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        AssertZeroRewardResponse(protocol.DecryptResponseBody(finish, session.CryptoKey));
        Assert.Equal(before, await ReadDefeatInvariantStateAsync(
            factory.Services, userId, QuestOptions.FirstNormalStageId));
        Assert.Equal(anchor, await scope.ReadStaminaAnchorAsync(userId));
        Assert.Equal("defeated", (await scope.ReadLatestTicketAsync(
            userId, QuestOptions.FirstNormalStageId)).State);
        Assert.Equal(0, await scope.CountTicketRowsAsync("battle_reward_ledger", ticket.TicketId));
        Assert.Equal(0, await scope.CountTicketRowsAsync("player_asset_ledger", ticket.TicketId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ChapterTwoBossCanBeSkippedAfterDirectClearWithoutEarlierStages(
        string prefix)
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        using var factory = scope.CreateFactory();
        await PublishSkipReleaseAsync(factory.Services);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var skippedStageIds = Enumerable.Range(110110201, 7).ToArray();
        await scope.SeedClearedStageAsync(userId, QuestOptions.EighthNormalStageId);

        await WinStageAsync(
            protocol,
            prefix,
            session,
            QuestOptions.Q208NormalStageId,
            [1, 2, 3],
            skippedStageIds);

        foreach (var stageId in Enumerable.Range(110110201, 7))
        {
            var progress = await factory.Services.GetRequiredService<IBattleSettlementStore>()
                .GetStageProgressAsync(userId, stageId, CancellationToken.None);
            Assert.True(progress?.IsCleared);
            Assert.Equal(FirstNormalStageSettlementPolicy.EvaluateMissionMask(2), progress?.MissionMask);
        }

        await scope.SeedClearedStageAsync(userId, QuestOptions.Q208NormalStageId);
        await GrantSkipTicketsAsync(factory.Services, userId, amount: 1);
        var skip = await PostSkipAsync(
            protocol,
            prefix,
            session,
            SkipBody(skipCount: 1, stageId: QuestOptions.Q208NormalStageId));

        Assert.Equal(HttpStatusCode.OK, skip.StatusCode);
        var inventory = protocol.DecryptResponseBody(skip, session.CryptoKey)["user_items"]!.AsArray();
        Assert.Equal("0", Assert.Single(inventory, item =>
            item!["item_id"]!.GetValue<string>() == OrdinaryBattleSkipPolicy.SkipTicketItemId
                .ToString(CultureInfo.InvariantCulture))!["item_num"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeDefeatCompletesTicketReplaysAfterRebuildAndImmediatelyUnblocksSkip(
        string prefix)
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        SessionCredentials session;
        JsonObject defeatBody;
        string defeatResponseJson;
        static JsonObject ReadSettlementResponse(ProtocolTestClient protocol, ProtocolHttpResponse response, string cryptoKey)
        {
            var body = protocol.DecryptResponseBody(response, cryptoKey);
            Assert.IsType<JsonArray>(body["opened_event_ids"]);
            body.Remove("opened_event_ids");
            return body;
        }
        long userId;
        SkipPersistenceState skipBefore;

        using (var factory = scope.CreateFactory())
        {
            await PublishSkipReleaseAsync(factory.Services);
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await scope.SeedClearedStageAsync(userId, QuestOptions.Q410NormalStageId);
            await WinStageAsync(
                protocol,
                prefix,
                session,
                Q509NormalStageId,
                Q509AndQ510EnemyPositions);
            await scope.SeedClearedStageAsync(userId, Q509NormalStageId);
            await GrantSkipTicketsAsync(factory.Services, userId, amount: 1);

            var beforeDefeat = await ReadDefeatInvariantStateAsync(
                factory.Services,
                userId,
                QuestOptions.Q510NormalStageId);
            skipBefore = await ReadStateAsync(factory.Services, userId, Q509NormalStageId);
            var start = await PostStartAsync(
                protocol,
                prefix,
                session,
                BattleStartBody(session, QuestOptions.Q510NormalStageId));
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);

            var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
            var activeTicket = await settlement.GetTicketAsync(
                userId,
                session.SessionId,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            Assert.NotNull(activeTicket);
            Assert.Equal(QuestOptions.Q510NormalStageId, activeTicket!.StageId);
            Assert.False(activeTicket.IsCompleted);
            Assert.Equal(0, activeTicket.StaminaCost);
            Assert.Equal(
                0,
                (await settlement.GetStaminaAsync(userId, CancellationToken.None)).ReservedStamina);

            defeatBody = BattleFinishBody(
                session,
                NativeBattleDefeatResultType,
                Q509AndQ510EnemyPositions,
                defeated: true);
            var defeat = await PostFinishAsync(protocol, prefix, session, defeatBody);
            Assert.Equal(HttpStatusCode.OK, defeat.StatusCode);
            var defeatResponse = protocol.DecryptResponseBody(defeat, session.CryptoKey);
            // Common cache fields are appended after the immutable settlement receipt.
            Assert.IsType<JsonArray>(defeatResponse["opened_event_ids"]);
            defeatResponse.Remove("opened_event_ids");
            defeatResponseJson = defeatResponse.ToJsonString();
            AssertZeroRewardResponse(defeatResponse);
            Assert.Equal("0", defeatResponse["is_first_clear"]!.GetValue<string>());

            var defeatedTicket = await settlement.GetTicketAsync(
                userId,
                session.SessionId,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            Assert.NotNull(defeatedTicket);
            Assert.True(defeatedTicket!.IsCompleted);
            Assert.False(defeatedTicket.IsExpired);
            Assert.True(JsonNode.DeepEquals(
                JsonNode.Parse(defeatResponseJson), JsonNode.Parse(defeatedTicket.StoredResponseJson!)));
            var persistedTicket = await scope.ReadLatestTicketAsync(
                userId,
                QuestOptions.Q510NormalStageId);
            Assert.Equal("defeated", persistedTicket.State);
            Assert.Equal(0, persistedTicket.StaminaCost);
            Assert.True(JsonNode.DeepEquals(
                JsonNode.Parse(defeatResponseJson), JsonNode.Parse(persistedTicket.StoredResponseJson!)));
            Assert.Equal(
                beforeDefeat,
                await ReadDefeatInvariantStateAsync(
                    factory.Services,
                    userId,
                    QuestOptions.Q510NormalStageId));
            foreach (var tableName in new[]
                     {
                         "battle_reward_ledger",
                         "player_asset_ledger",
                         "battle_player_growth_ledger",
                         "battle_unit_growth_ledger"
                     })
            {
                Assert.Equal(
                    0,
                    await scope.CountTicketRowsAsync(tableName, defeatedTicket.TicketId));
            }

            var replay = await PostFinishAsync(
                protocol,
                prefix,
                session,
                defeatBody.DeepClone().AsObject());
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.True(JsonNode.DeepEquals(
                JsonNode.Parse(defeatResponseJson), ReadSettlementResponse(protocol, replay, session.CryptoKey)));

            var conflictingDefeat = defeatBody.DeepClone().AsObject();
            conflictingDefeat["elapsed_time"] = 2;
            var conflict = await PostFinishAsync(
                protocol,
                prefix,
                session,
                conflictingDefeat);
            Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
            Assert.Equal("battle_already_finished", ErrorCode(conflict));

        }

        using var rebuiltFactory = scope.CreateFactory();
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var rebuiltReplay = await PostFinishAsync(
            rebuiltProtocol,
            prefix,
            session,
            defeatBody.DeepClone().AsObject());
        Assert.Equal(HttpStatusCode.OK, rebuiltReplay.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse(defeatResponseJson), ReadSettlementResponse(rebuiltProtocol, rebuiltReplay, session.CryptoKey)));
        var rebuiltTicket = await rebuiltFactory.Services
            .GetRequiredService<IBattleSettlementStore>()
            .GetTicketAsync(
                userId,
                session.SessionId,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
        Assert.NotNull(rebuiltTicket);
        Assert.True(rebuiltTicket!.IsCompleted);
        Assert.Equal(defeatResponseJson, rebuiltTicket.StoredResponseJson);

        var skip = await PostSkipAsync(
            rebuiltProtocol,
            prefix,
            session,
            SkipBody(skipCount: 1, stageId: Q509NormalStageId),
            $"postgres-battle-defeat-skip-{prefix.Trim('/')}");
        Assert.Equal(HttpStatusCode.OK, skip.StatusCode);
        var skipAfter = await ReadStateAsync(
            rebuiltFactory.Services,
            userId,
            Q509NormalStageId);
        Assert.Equal(skipBefore.ClearCount + 1, skipAfter.ClearCount);
        Assert.Equal(skipBefore.CurrentStamina - 16, skipAfter.CurrentStamina);
        Assert.Equal(skipBefore.SkipTicketBalance - 1, skipAfter.SkipTicketBalance);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_operations WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_runs runs " +
            "JOIN ordinary_battle_skip_operations operations ON operations.operation_id = runs.operation_id " +
            "WHERE operations.user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'battle_skip_ticket';",
            userId));
        Assert.Equal(-1L, await scope.SumAsync(
            "SELECT COALESCE(SUM(delta), 0) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'battle_skip_ticket';",
            userId));
    }

    [Theory]
    [InlineData("/api", 3, 4, 5)]
    [InlineData("/api0000", 7, 5, 6)]
    public async Task NativeIncrementalDeckSavesRemainSelectableAcrossConcurrentWritesAndRebuild(
        string prefix,
        int newDeckId,
        int firstConcurrentDeckId,
        int secondConcurrentDeckId)
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        SessionCredentials session;
        long userId;
        var expectedDeckIds = new[]
        {
            1,
            2,
            newDeckId,
            firstConcurrentDeckId,
            secondConcurrentDeckId
        }.Order().ToArray();

        using (var factory = scope.CreateFactory())
        {
            await PublishSkipReleaseAsync(factory.Services);
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await scope.SeedClearedStageAsync(userId, QuestOptions.FirstNormalStageId);
            await GrantSkipTicketsAsync(factory.Services, userId, amount: 2);

            var first = await SaveNativeDecksAsync(
                protocol,
                prefix,
                session,
                NativeSingleUnitDeck(1, 1, 101));
            AssertDeckIds(first["user_decks"]!.AsArray(), 1);

            var second = await SaveNativeDecksAsync(
                protocol,
                prefix,
                session,
                NativeSingleUnitDeck(2, 2, 201));
            AssertDeckIds(second["user_decks"]!.AsArray(), 1, 2);

            var third = await SaveNativeDecksAsync(
                protocol,
                prefix,
                session,
                NativeSingleUnitDeck(newDeckId, 3, 201));
            AssertDeckIds(third["user_decks"]!.AsArray(), 1, 2, newDeckId);

            var noOp = await SaveNativeDecksAsync(protocol, prefix, session);
            AssertDeckIds(noOp["user_decks"]!.AsArray(), 1, 2, newDeckId);

            var beforeSkips = await ReadStateAsync(factory.Services, userId);
            var oldDeckSkip = await PostSkipAsync(
                protocol,
                prefix,
                session,
                SkipBody(skipCount: 1, deckId: 1),
                $"postgres-old-deck-skip-{prefix.Trim('/')}");
            var newDeckSkip = await PostSkipAsync(
                protocol,
                prefix,
                session,
                SkipBody(skipCount: 1, deckId: newDeckId),
                $"postgres-new-deck-skip-{prefix.Trim('/')}");
            Assert.Equal(HttpStatusCode.OK, oldDeckSkip.StatusCode);
            Assert.Equal(HttpStatusCode.OK, newDeckSkip.StatusCode);
            var afterSkips = await ReadStateAsync(factory.Services, userId);
            Assert.Equal(beforeSkips.ClearCount + 2, afterSkips.ClearCount);
            Assert.Equal(beforeSkips.CurrentStamina - 12, afterSkips.CurrentStamina);
            Assert.Equal(beforeSkips.SkipTicketBalance - 2, afterSkips.SkipTicketBalance);

            var store = factory.Services.GetRequiredService<IPlayerStore>();
            var concurrent = await Task.WhenAll(
                store.ReplaceNormalDecksAsync(
                    userId,
                    session.AccessToken,
                    session.SessionId,
                    [new PlayerDeckRecord(
                        firstConcurrentDeckId,
                        [new PlayerDeckPositionRecord(4, 101)])],
                    CancellationToken.None),
                store.ReplaceNormalDecksAsync(
                    userId,
                    session.AccessToken,
                    session.SessionId,
                    [new PlayerDeckRecord(
                        secondConcurrentDeckId,
                        [new PlayerDeckPositionRecord(5, 201)])],
                    CancellationToken.None));
            Assert.All(concurrent, result => Assert.NotNull(result));

            var cleared = await store.ReplaceNormalDecksAsync(
                userId,
                session.AccessToken,
                session.SessionId,
                [new PlayerDeckRecord(2, [])],
                CancellationToken.None);
            Assert.NotNull(cleared);
            Assert.Equal(expectedDeckIds, cleared!.Decks.Select(deck => deck.DeckId));
            Assert.Empty(cleared.Decks.Single(deck => deck.DeckId == 2).Positions);
            Assert.All(
                cleared.Decks.Where(deck => deck.DeckId != 2),
                deck => Assert.NotEmpty(deck.Positions));
        }

        using var rebuiltFactory = scope.CreateFactory();
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var reauthenticated = await ReauthenticateAsync(
            rebuiltProtocol,
            prefix,
            session.DeviceUuid);
        var home = await rebuiltProtocol.PostEncryptedAsync(
            $"{prefix}/user/home",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);

        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var homeBody = rebuiltProtocol.DecryptResponseBody(home, reauthenticated.CryptoKey);
        var decks = homeBody["user_decks"]!.AsArray();
        AssertDeckIds(decks, expectedDeckIds);
        Assert.Empty(DeckById(decks, 2)["positions"]!.AsArray());
        AssertDeckPosition(DeckById(decks, 1), "1", "101");
        AssertDeckPosition(DeckById(decks, newDeckId), "3", "201");
        AssertDeckPosition(DeckById(decks, firstConcurrentDeckId), "4", "101");
        AssertDeckPosition(DeckById(decks, secondConcurrentDeckId), "5", "201");
    }

    [Fact]
    public async Task UnknownFinishResultKeepsTicketActiveAndSkipBlocked()
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        using var factory = scope.CreateFactory();
        await PublishSkipReleaseAsync(factory.Services);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        const string prefix = "/api0000";
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.SeedClearedStageAsync(userId, QuestOptions.Q410NormalStageId);
        await scope.SeedClearedStageAsync(userId, Q509NormalStageId);
        await GrantSkipTicketsAsync(factory.Services, userId, amount: 1);

        var start = await PostStartAsync(
            protocol,
            prefix,
            session,
            BattleStartBody(session, QuestOptions.Q510NormalStageId));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var rejected = await PostFinishAsync(
            protocol,
            prefix,
            session,
            BattleFinishBody(
                session,
                NativeBattleDefeatResultType + 1,
                Q509AndQ510EnemyPositions,
                defeated: true));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("unsupported_battle_finish_result", ErrorCode(rejected));

        var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var activeTicket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.NotNull(activeTicket);
        Assert.False(activeTicket!.IsCompleted);
        Assert.Equal(
            "active",
            (await scope.ReadLatestTicketAsync(userId, QuestOptions.Q510NormalStageId)).State);

        var skip = await PostSkipAsync(
            protocol,
            prefix,
            session,
            SkipBody(skipCount: 1, stageId: Q509NormalStageId));
        Assert.Equal(HttpStatusCode.BadRequest, skip.StatusCode);
        Assert.Equal("battle_already_active", ErrorCode(skip));
    }

    [Fact]
    public async Task IdenticalHeaderlessRequestsEachSettleAgainstPostgres()
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        using var factory = scope.CreateFactory();
        await PublishSkipReleaseAsync(factory.Services);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await ClearFirstStageAsync(protocol, "/api", session);
        await scope.SeedClearedStageAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            QuestOptions.FirstNormalStageId);
        await GrantSkipTicketsAsync(factory.Services, userId, amount: 5);
        var before = await ReadStateAsync(factory.Services, userId);
        var request = SkipBody(skipCount: 1);

        var first = await PostSkipAsync(protocol, "/api", session, request);
        var second = await PostSkipAsync(
            protocol,
            "/api",
            session,
            request.DeepClone().AsObject());

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var firstBody = protocol.DecryptResponseBody(first, session.CryptoKey);
        var secondBody = protocol.DecryptResponseBody(second, session.CryptoKey);
        Assert.Equal("24", firstBody["reward"]!["user_exp"]!.GetValue<string>());
        Assert.Equal("24", secondBody["reward"]!["unit_exp"]!.GetValue<string>());
        Assert.Equal("40", firstBody["before_user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal("34", firstBody["user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal("34", secondBody["before_user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal("28", secondBody["user_status"]!["stamina"]!.GetValue<string>());

        var after = await ReadStateAsync(factory.Services, userId);
        Assert.Equal(before.ClearCount + 2, after.ClearCount);
        Assert.Equal(before.CurrentStamina - 12, after.CurrentStamina);
        Assert.Equal(before.SkipTicketBalance - 2, after.SkipTicketBalance);
        Assert.Equal(before.SkillPoints + 48, after.SkillPoints);
        Assert.True(after.PlayerExperience > before.PlayerExperience);
        Assert.True(after.UnitExperienceTotal > before.UnitExperienceTotal);
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_operations WHERE user_id = @user_id AND client_operation_id IS NULL;",
            userId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_runs runs " +
            "JOIN ordinary_battle_skip_operations operations ON operations.operation_id = runs.operation_id " +
            "WHERE operations.user_id = @user_id;",
            userId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'battle_skip_ticket';",
            userId));
        Assert.Equal(-2L, await scope.SumAsync(
            "SELECT COALESCE(SUM(delta), 0) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'battle_skip_ticket';",
            userId));
    }

    [Fact]
    public async Task SkipPreservesManualOverfillAndSpendsTheStageCost()
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        using var factory = scope.CreateFactory();
        await PublishSkipReleaseAsync(factory.Services);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await ClearFirstStageAsync(protocol, "/api", session);
        await scope.SeedClearedStageAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            QuestOptions.FirstNormalStageId);
        await GrantSkipTicketsAsync(factory.Services, userId, amount: 1);
        await scope.SetStaminaAsync(userId, currentStamina: 111);

        var response = await PostSkipAsync(
            protocol,
            "/api",
            session,
            SkipBody(skipCount: 1),
            "postgres-battle-skip-overfill-001");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal("111", body["before_user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal("105", body["user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal(105, (await ReadStateAsync(factory.Services, userId)).CurrentStamina);
    }

    [Fact]
    public async Task ExplicitOperationIdReplaysAfterApplicationRebuildWithoutAnotherSettlement()
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        const string operationId = "postgres-battle-skip-rebuild-001";
        const string prefix = "/api0000";
        string deviceUuid;
        string firstResponseJson;
        long userId;
        SkipPersistenceState afterFirst;

        using (var factory = scope.CreateFactory())
        {
            await PublishSkipReleaseAsync(factory.Services);
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            deviceUuid = session.DeviceUuid;
            await ClearFirstStageAsync(protocol, prefix, session);
            await scope.SeedClearedStageAsync(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                QuestOptions.FirstNormalStageId);
            await GrantSkipTicketsAsync(factory.Services, userId, amount: 5);
            var before = await ReadStateAsync(factory.Services, userId);
            var request = SkipBody(skipCount: 2);

            var first = await PostSkipAsync(protocol, prefix, session, request, operationId);
            var replay = await PostSkipAsync(
                protocol,
                prefix,
                session,
                request.DeepClone().AsObject(),
                operationId);

            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            var firstBody = protocol.DecryptResponseBody(first, session.CryptoKey);
            firstResponseJson = firstBody.ToJsonString();
            Assert.Equal("48", firstBody["reward"]!["user_exp"]!.GetValue<string>());
            Assert.Equal("48", firstBody["reward"]!["unit_exp"]!.GetValue<string>());
            Assert.Equal("28", firstBody["user_status"]!["stamina"]!.GetValue<string>());
            Assert.Equal(
                firstResponseJson,
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

            afterFirst = await ReadStateAsync(factory.Services, userId);
            Assert.Equal(before.ClearCount + 2, afterFirst.ClearCount);
            Assert.Equal(before.CurrentStamina - 12, afterFirst.CurrentStamina);
            Assert.Equal(before.SkipTicketBalance - 2, afterFirst.SkipTicketBalance);
            Assert.Equal(before.SkillPoints + 48, afterFirst.SkillPoints);
            Assert.True(afterFirst.PlayerExperience > before.PlayerExperience);
            Assert.True(afterFirst.UnitExperienceTotal > before.UnitExperienceTotal);
        }

        using var rebuiltFactory = scope.CreateFactory();
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var reauthenticated = await ReauthenticateAsync(rebuiltProtocol, prefix, deviceUuid);
        var rebuiltReplay = await PostSkipAsync(
            rebuiltProtocol,
            prefix,
            reauthenticated,
            SkipBody(skipCount: 2),
            operationId);

        Assert.Equal(HttpStatusCode.OK, rebuiltReplay.StatusCode);
        Assert.Equal(
            firstResponseJson,
            rebuiltProtocol.DecryptResponseBody(rebuiltReplay, reauthenticated.CryptoKey)
                .ToJsonString());
        Assert.Equal(afterFirst, await ReadStateAsync(rebuiltFactory.Services, userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_operations " +
            "WHERE user_id = @user_id AND client_operation_id = 'postgres-battle-skip-rebuild-001';",
            userId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_runs runs " +
            "JOIN ordinary_battle_skip_operations operations ON operations.operation_id = runs.operation_id " +
            "WHERE operations.user_id = @user_id;",
            userId));
        Assert.Equal(-2L, await scope.SumAsync(
            "SELECT COALESCE(SUM(delta), 0) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'battle_skip_ticket';",
            userId));
    }

    [Fact]
    public async Task ConcurrentRequestsWithTheSameExplicitOperationWriteOneSettlement()
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        const string operationId = "postgres-battle-skip-concurrent-001";
        const string prefix = "/api";

        using var firstFactory = scope.CreateFactory();
        await PublishSkipReleaseAsync(firstFactory.Services);
        using var firstClient = firstFactory.CreateClient();
        var firstProtocol = new ProtocolTestClient(firstClient);
        var session = await EstablishSessionAsync(firstProtocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await ClearFirstStageAsync(firstProtocol, prefix, session);
        await scope.SeedClearedStageAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            QuestOptions.FirstNormalStageId);
        await GrantSkipTicketsAsync(firstFactory.Services, userId, amount: 5);

        using var secondFactory = scope.CreateFactory();
        using var secondClient = secondFactory.CreateClient();
        var secondProtocol = new ProtocolTestClient(secondClient);
        var request = SkipBody(skipCount: 1);
        var results = await Task.WhenAll(
            PostSkipAsync(firstProtocol, prefix, session, request, operationId),
            PostSkipAsync(
                secondProtocol,
                prefix,
                session,
                request.DeepClone().AsObject(),
                operationId));

        Assert.All(results, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(
            firstProtocol.DecryptResponseBody(results[0], session.CryptoKey).ToJsonString(),
            secondProtocol.DecryptResponseBody(results[1], session.CryptoKey).ToJsonString());
        var state = await ReadStateAsync(firstFactory.Services, userId);
        Assert.Equal(2, state.ClearCount);
        Assert.Equal(34, state.CurrentStamina);
        Assert.Equal(4, state.SkipTicketBalance);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_operations " +
            "WHERE user_id = @user_id AND client_operation_id = 'postgres-battle-skip-concurrent-001';",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_runs runs " +
            "JOIN ordinary_battle_skip_operations operations ON operations.operation_id = runs.operation_id " +
            "WHERE operations.user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'battle_skip_ticket';",
            userId));
    }

    [Fact]
    public async Task MultipleSkipDrawingDropsPersistSeparatelyAndListAfterApplicationRebuild()
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        const string prefix = "/api0000";
        SessionCredentials session;
        long userId;

        using (var setupFactory = scope.CreateFactory())
        {
            await PublishSkipReleaseAsync(setupFactory.Services);
            using var setupClient = setupFactory.CreateClient();
            var setupProtocol = new ProtocolTestClient(setupClient);
            session = await EstablishSessionAsync(setupProtocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await ClearFirstStageAsync(setupProtocol, prefix, session);
            await scope.SeedClearedStageAsync(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                QuestOptions.FirstNormalStageId);
            await GrantSkipTicketsAsync(setupFactory.Services, userId, amount: 5);
        }

        var drawingRandom = new SequenceRandomSource(
            0, 39, 0, 50, 0, 0, 119,
            0, 39, 0, 50, 0, 0, 119);
        using (var skipFactory = scope.CreateFactory(drawingRandom))
        {
            using var skipClient = skipFactory.CreateClient();
            var skipProtocol = new ProtocolTestClient(skipClient);
            var response = await PostSkipAsync(
                skipProtocol,
                prefix,
                session,
                SkipBody(skipCount: 2),
                "postgres-battle-skip-drawing-001");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var persisted = await scope.ListSkipDrawingRequestsAsync(userId);
        Assert.Equal(2, persisted.Count);
        Assert.All(persisted, request =>
        {
            Assert.Equal(3, request.SourceDropOrdinal);
            Assert.Equal(13_000_001, request.DrawingItemId);
            Assert.Equal(6, request.RequestId);
        });
        Assert.NotEqual(persisted[0].SourceTicketId, persisted[1].SourceTicketId);

        using var rebuiltFactory = scope.CreateFactory();
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var reauthenticated = await ReauthenticateAsync(
            rebuiltProtocol,
            prefix,
            session.DeviceUuid);
        var listed = await rebuiltProtocol.PostEncryptedAsync(
            $"{prefix}/expedition/list",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);

        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var listedAuthIds = rebuiltProtocol.DecryptResponseBody(listed, reauthenticated.CryptoKey)
            ["user_expedition_requests"]!
            .AsArray()
            .Select(node => node!.AsObject()["auth_id"]!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);
        Assert.All(
            persisted,
            request => Assert.Contains(
                request.AuthId.ToString(CultureInfo.InvariantCulture),
                listedAuthIds));
    }

    [Fact]
    public async Task FourStarMainlineDropPersistsDispatchesAndSettlesExactRewardOnce()
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var random = new SequenceRandomSource(0, 0, 4_000, 0, 90, 0);
        using var factory = scope.CreateFactory(
            random,
            QuestOptions.FirstNormalStageId,
            clock);
        await PublishSkipReleaseAsync(factory.Services);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        const string prefix = "/api0000";
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.SeedClearedStageAsync(userId, FourStarDrawingStageId);
        await GrantSkipTicketsAsync(factory.Services, userId, amount: 1);
        await factory.Services.GetRequiredService<IBattleSettlementStore>()
            .GetStaminaAsync(userId, CancellationToken.None);
        await scope.SetStaminaAsync(userId, currentStamina: 40);
        var level50Exp = checked((int)factory.Services
            .GetRequiredService<BattleGrowthCatalog>()
            .UnitLevels.Single(level => level.Level == 50)
            .CumulativeExp);

        var skip = await PostSkipAsync(
            protocol,
            prefix,
            session,
            SkipBody(skipCount: 1, stageId: FourStarDrawingStageId),
            "postgres-four-star-drawing-001");
        Assert.Equal(HttpStatusCode.OK, skip.StatusCode);
        Assert.Equal(0, random.Remaining);
        await scope.SeedExpeditionGrowthRoomAsync(userId, level50Exp);

        var persisted = Assert.Single(await scope.ListSkipDrawingRequestsAsync(userId));
        Assert.Equal(13_000_029, persisted.DrawingItemId);
        Assert.Equal(25, persisted.RequestId);

        var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
        var beforeAssets = await assets.GetAssetsAsync(userId, CancellationToken.None);
        var accepted = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/accept",
            session.CryptoKey,
            new JsonObject
            {
                ["auth_id"] = persisted.AuthId,
                ["deck_id"] = 1,
                ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 101))
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var acceptedRequest = protocol.DecryptResponseBody(accepted, session.CryptoKey)
            ["user_expedition_requests"]!
            .AsArray()
            .Select(node => node!.AsObject())
            .Single(request => request["auth_id"]!.GetValue<string>() ==
                persisted.AuthId.ToString(CultureInfo.InvariantCulture));
        Assert.Equal("25", acceptedRequest["expedition_request_id"]!.GetValue<string>());
        Assert.Equal("56000", acceptedRequest["strength"]!.GetValue<string>());

        var running = (await factory.Services.GetRequiredService<IExpeditionStore>()
                .ListAsync(userId, clock.GetUtcNow(), CancellationToken.None))
            .Single(request => request.AuthId == persisted.AuthId);
        Assert.Equal(43_200, running.DurationSeconds);
        Assert.Equal(running.ReceivedAtUtc.AddSeconds(43_200), running.EndAtUtc);

        clock.Advance(TimeSpan.FromSeconds(43_200));
        var finishBody = new JsonObject { ["auth_id"] = persisted.AuthId };
        var finished = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/finish",
            session.CryptoKey,
            finishBody,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, finished.StatusCode);
        var finishedBody = protocol.DecryptResponseBody(finished, session.CryptoKey);
        Assert.Equal("640", finishedBody["reward"]!["unit_exp"]!.GetValue<string>());
        Assert.Equal("3200", finishedBody["reward"]!["ordinary_coin"]!.GetValue<string>());
        Assert.Equal("3200", finishedBody["reward"]!["conquest_point"]!.GetValue<string>());
        var reward = Assert.Single(finishedBody["rewards"]!.AsArray())!.AsObject();
        Assert.Equal("2201", reward["any_type"]!.GetValue<string>());
        Assert.Equal("30000020", reward["any_id"]!.GetValue<string>());
        Assert.Equal("1", reward["any_num"]!.GetValue<string>());
        Assert.Equal("1", reward["added_num"]!.GetValue<string>());
        var beforeUnit = Assert.Single(finishedBody["before_user_units"]!.AsArray())!.AsObject();
        var afterUnit = Assert.Single(finishedBody["user_units"]!.AsArray())!.AsObject();
        Assert.Equal("101", beforeUnit["unit_id"]!.GetValue<string>());
        Assert.Equal(level50Exp.ToString(CultureInfo.InvariantCulture),
            beforeUnit["exp"]!.GetValue<string>());
        Assert.Equal((level50Exp + 640).ToString(CultureInfo.InvariantCulture),
            afterUnit["exp"]!.GetValue<string>());

        var afterAssets = await assets.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(3_200, afterAssets.OrdinaryCoin - beforeAssets.OrdinaryCoin);
        Assert.Equal(3_200, afterAssets.ConquestPoint - beforeAssets.ConquestPoint);
        Assert.Equal(
            1,
            afterAssets.Items.Where(item => item.ItemId == 30_000_020).Sum(item => item.Amount) -
            beforeAssets.Items.Where(item => item.ItemId == 30_000_020).Sum(item => item.Amount));

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/finish",
            session.CryptoKey,
            finishBody.DeepClone().AsObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            finishedBody,
            protocol.DecryptResponseBody(replay, session.CryptoKey)));
        Assert.Equal(3, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'expedition' AND source_id = 25;",
            userId));
    }

    [Fact]
    public async Task FourStarMigrationKeepsMissionClaimSourceRestrictedToThreeStarDrawing()
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        await scope.AssertMissionClaimRejectsFourStarDrawingAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task PostgresPersistenceFailureRollsBackTheEntireSkipSettlement()
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        const string prefix = "/api";
        SessionCredentials session;
        long userId;

        using (var setupFactory = scope.CreateFactory())
        {
            await PublishSkipReleaseAsync(setupFactory.Services);
            using var setupClient = setupFactory.CreateClient();
            var setupProtocol = new ProtocolTestClient(setupClient);
            session = await EstablishSessionAsync(setupProtocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await ClearFirstStageAsync(setupProtocol, prefix, session);
            await scope.SeedClearedStageAsync(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                QuestOptions.FirstNormalStageId);
            await GrantSkipTicketsAsync(setupFactory.Services, userId, amount: 5);
        }

        using var baselineFactory = scope.CreateFactory();
        await scope.SetStaminaAsync(userId, currentStamina: 200);
        var before = await ReadStateAsync(baselineFactory.Services, userId);
        var playerAuditBefore = await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_player_growth_ledger WHERE user_id = @user_id;", userId);
        var unitAuditBefore = await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_unit_growth_ledger WHERE user_id = @user_id;", userId);
        await scope.InstallSkipPersistenceFailureAsync();
        using var failingFactory = scope.CreateFactory(
            new SequenceRandomSource(0, 39, 0, 50, 0, 0, 119, 0, 39, 0, 50, 0, 0, 119));
        using var failingClient = failingFactory.CreateClient();
        var failingProtocol = new ProtocolTestClient(failingClient);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostSkipAsync(
                failingProtocol,
                prefix,
                session,
                SkipBody(skipCount: 2),
                "postgres-battle-skip-persistence-failure-001"));
        Assert.Contains("Protocol response was not JSON (HTTP 500)", failure.Message);
        Assert.Equal(before, await ReadStateAsync(failingFactory.Services, userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_operations WHERE user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM ordinary_battle_skip_runs runs " +
            "JOIN ordinary_battle_skip_operations operations ON operations.operation_id = runs.operation_id " +
            "WHERE operations.user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'battle_skip_ticket';",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_tickets WHERE user_id = @user_id " +
            $"AND completed_response_json = '{PostgresBattleSettlementStore.OrdinarySkipResponseReference}';", userId));
        Assert.Equal(playerAuditBefore, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_player_growth_ledger WHERE user_id = @user_id;", userId));
        Assert.Equal(unitAuditBefore, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_unit_growth_ledger WHERE user_id = @user_id;", userId));
    }

    private static async Task<SkipPersistenceState> ReadStateAsync(
        IServiceProvider services,
        long userId,
        int stageId = QuestOptions.FirstNormalStageId)
    {
        var settlement = services.GetRequiredService<IBattleSettlementStore>();
        var progress = await settlement.GetStageProgressAsync(
            userId,
            stageId,
            CancellationToken.None);
        var stamina = await settlement.GetStaminaAsync(userId, CancellationToken.None);
        var assets = await services.GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(userId, CancellationToken.None);
        var player = await services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None)
            ?? throw new InvalidOperationException("The battle skip player no longer exists.");

        return new SkipPersistenceState(
            Assert.IsType<BattleStageProgressState>(progress).ClearCount,
            stamina.CurrentStamina,
            assets.Items.SingleOrDefault(item =>
                item.ItemId == OrdinaryBattleSkipPolicy.SkipTicketItemId)?.Amount ?? 0,
            assets.SkillPoints,
            player.UserRank,
            player.UserExp,
            player.Units.Sum(unit => unit.Exp));
    }

    private static async Task<BattleDefeatInvariantState> ReadDefeatInvariantStateAsync(
        IServiceProvider services,
        long userId,
        int stageId)
    {
        var settlement = services.GetRequiredService<IBattleSettlementStore>();
        var progress = await settlement.GetStageProgressAsync(
            userId,
            stageId,
            CancellationToken.None);
        var stamina = await settlement.GetStaminaAsync(userId, CancellationToken.None);
        var assets = await services.GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(userId, CancellationToken.None);
        var player = await services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None)
            ?? throw new InvalidOperationException("The battle defeat player no longer exists.");
        var winCounts = await services.GetRequiredService<IUnitBattleWinCountStore>()
            .GetAsync(userId, CancellationToken.None);

        return new BattleDefeatInvariantState(
            progress is not null,
            progress?.ClearCount ?? 0,
            progress?.MissionMask ?? 0,
            // This projection advances with wall time; only the persisted balances are invariant.
            stamina with { RecoveryElapsedSeconds = 0 },
            string.Join(
                '|',
                new[]
                {
                    assets.SkillPoints.ToString(CultureInfo.InvariantCulture),
                    assets.OrdinaryCoin.ToString(CultureInfo.InvariantCulture),
                    assets.FreeCoin.ToString(CultureInfo.InvariantCulture),
                    assets.MinigamePoint.ToString(CultureInfo.InvariantCulture),
                    assets.ConquestPoint.ToString(CultureInfo.InvariantCulture),
                    string.Join(',', assets.Items
                        .OrderBy(item => item.ItemId)
                        .Select(item => $"{item.ItemId}:{item.Amount}")),
                    string.Join(',', assets.GrowthEquipments
                        .OrderBy(item => item.EquipmentId)
                        .Select(item => $"{item.EquipmentId}:{item.Amount}")),
                    string.Join(',', assets.RuinAssets
                        .OrderBy(item => item.AssortmentType)
                        .ThenBy(item => item.AssetId)
                        .Select(item => $"{item.AssortmentType}:{item.AssetId}:{item.Amount}"))
                }),
            player.UserRank,
            player.UserExp,
            string.Join(',', player.Units
                .OrderBy(unit => unit.UnitId)
                .Select(unit =>
                    $"{unit.UnitId}:{unit.Level}:{unit.Exp}:{unit.PromotionLevel}:" +
                    $"{unit.UnitRank}:{unit.SkillMaxStep}:{unit.SynonymMaxHp}:" +
                    $"{unit.SynonymAttack}")),
            string.Join(',', winCounts
                .OrderBy(entry => entry.Key)
                .Select(entry => $"{entry.Key}:{entry.Value}")));
    }

    private static async Task PublishSkipReleaseAsync(IServiceProvider services) =>
        await services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            $"postgres-battle-skip-{Guid.NewGuid():N}",
            "activity-test",
            DateTimeOffset.UtcNow.AddMinutes(-10),
            CancellationToken.None,
            mainlineRevision: MainlineReleaseCatalog.Revision,
            playerGrowthRevision: BattleGrowthCatalog.RevisionId);

    private static async Task GrantSkipTicketsAsync(
        IServiceProvider services,
        long userId,
        long amount)
    {
        var result = await services.GetRequiredService<IPlayerAssetTransactionStore>()
            .TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    $"postgres-battle-skip-ticket-seed-{Guid.NewGuid():N}",
                    $"postgres-battle-skip-ticket-seed-{Guid.NewGuid():N}",
                    "postgres_battle_skip_test_seed",
                    1,
                    [new PlayerAssetMutation(
                        OrdinaryBattleSkipPolicy.SkipTicketAssortmentType,
                        OrdinaryBattleSkipPolicy.SkipTicketItemId,
                        amount)],
                    "{}",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static async Task ClearFirstStageAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session) =>
        await WinStageAsync(
            protocol,
            prefix,
            session,
            QuestOptions.FirstNormalStageId,
            [1, 3]);

    private static async Task WinStageAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        int stageId,
        IReadOnlyList<int> enemyPositions,
        IReadOnlyList<int>? skippedStageIds = null)
    {
        var start = await PostStartAsync(
            protocol,
            prefix,
            session,
            BattleStartBody(session, stageId));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);

        var finish = await PostFinishAsync(
            protocol,
            prefix,
            session,
            BattleFinishBody(
                session,
                NativeBattleVictoryResultType,
                enemyPositions,
                defeated: false,
                skippedStageIds: skippedStageIds));
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
    }

    private static JsonObject BattleStartBody(SessionCredentials session, int stageId) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["stage_id"] = stageId,
            ["deck"] = new JsonArray
            {
                new JsonObject
                {
                    ["pos"] = 1,
                    ["unit_id"] = 101,
                    ["equipments"] = new JsonArray
                    {
                        Equipment(1), Equipment(2), Equipment(3), Equipment(4)
                    },
                    ["mercenary"] = null
                },
                new JsonObject
                {
                    ["pos"] = 3,
                    ["unit_id"] = 201,
                    ["equipments"] = new JsonArray
                    {
                        Equipment(1), Equipment(2), Equipment(3), Equipment(4)
                    },
                    ["mercenary"] = null
                }
            },
            ["prologue_unit_id"] = 101
        };

    private static JsonObject BattleFinishBody(
        SessionCredentials session,
        int resultType,
        IReadOnlyList<int> enemyPositions,
        bool defeated,
        IReadOnlyList<int>? skippedStageIds = null) =>
        AddSkipStageIds(new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = resultType,
            ["elapsed_time"] = 1,
            ["total_bring_damage"] = 0,
            ["units"] = new JsonArray
            {
                new JsonObject
                {
                    ["unit_id"] = 101,
                    ["pos"] = 1,
                    ["hp"] = defeated ? 0 : 288,
                    ["life"] = 0
                },
                new JsonObject
                {
                    ["unit_id"] = 201,
                    ["pos"] = 3,
                    ["hp"] = defeated ? 0 : 336,
                    ["life"] = 0
                }
            },
            ["enemies"] = new JsonArray(enemyPositions
                .Select((position, index) => (JsonNode)new JsonObject
                {
                    ["pos"] = position,
                    ["hp"] = defeated && index == 0 ? 1 : 0
                })
                .ToArray()),
            ["summoned_units"] = new JsonArray()
        }, skippedStageIds);

    private static JsonObject AddSkipStageIds(
        JsonObject body,
        IReadOnlyList<int>? skippedStageIds)
    {
        if (skippedStageIds is not null)
        {
            body["skip_stage_ids"] = new JsonArray(
                skippedStageIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        }

        return body;
    }

    private static JsonObject Equipment(int slot) =>
        new()
        {
            ["slot"] = slot,
            ["auth_id"] = 0
        };

    private static Task<ProtocolHttpResponse> PostStartAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        JsonObject body) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_start",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> PostFinishAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        JsonObject body) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_finish",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> PostSkipAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        JsonObject body,
        string? operationId = null) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_skip",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

    private static JsonObject SkipBody(
        int skipCount,
        int stageId = QuestOptions.FirstNormalStageId,
        int deckId = 1) =>
        new()
        {
            ["stage_id"] = stageId,
            ["deck_id"] = deckId,
            ["skip_num"] = skipCount
        };

    private static JsonObject NativeSingleUnitDeck(int deckId, int pos, int unitId) =>
        new()
        {
            ["deck_id"] = deckId,
            ["positions"] = new JsonArray
            {
                new JsonObject
                {
                    ["pos"] = pos,
                    ["unit_id"] = unitId,
                    ["equipments"] = new JsonArray()
                }
            },
            ["auto_settings"] = new JsonObject
            {
                ["auto_timeline"] = new JsonArray(),
                ["auto_loop_start"] = 0,
                ["auto_loop_end"] = 0,
                ["auto_timeline_skip_setting"] = 0
            },
            ["ruin_id"] = 0
        };

    private static async Task<JsonObject> SaveNativeDecksAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        params JsonObject[] decks)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/deck/save_decks",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["uuid"] = session.DeviceUuid,
                ["decks"] = new JsonArray(decks.Select(deck => (JsonNode)deck).ToArray())
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static void AssertDeckIds(JsonArray decks, params int[] expectedDeckIds) =>
        Assert.Equal(
            expectedDeckIds.Order(),
            decks.Select(deck => int.Parse(
                RequiredString(deck!.AsObject(), "deck_id"),
                CultureInfo.InvariantCulture)));

    private static JsonObject DeckById(JsonArray decks, int deckId) =>
        Assert.Single(
            decks.Select(deck => deck!.AsObject()),
            deck => RequiredString(deck, "deck_id") ==
                    deckId.ToString(CultureInfo.InvariantCulture));

    private static void AssertDeckPosition(
        JsonObject deck,
        string expectedPos,
        string expectedUnitId)
    {
        var position = Assert.IsType<JsonObject>(Assert.Single(deck["positions"]!.AsArray()));
        Assert.Equal(expectedPos, RequiredString(position, "pos"));
        Assert.Equal(expectedUnitId, RequiredString(position, "unit_id"));
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"postgres-battle-skip-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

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
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid);
    }

    private static async Task<SessionCredentials> ReauthenticateAsync(
        ProtocolTestClient protocol,
        string prefix,
        string uuid)
    {
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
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
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid);
    }

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private static string ErrorCode(ProtocolHttpResponse response) =>
        response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>();

    private static void AssertZeroRewardResponse(JsonObject body)
    {
        Assert.All(
            body["reward"]!.AsObject(),
            property => Assert.Equal("0", property.Value!.GetValue<string>()));
        Assert.Empty(body["rewards"]!.AsArray());
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed record SkipPersistenceState(
        int ClearCount,
        int CurrentStamina,
        long SkipTicketBalance,
        long SkillPoints,
        int PlayerRank,
        int PlayerExperience,
        int UnitExperienceTotal);

    private sealed record BattleDefeatInvariantState(
        bool HasStageProgress,
        int ClearCount,
        int MissionMask,
        BattleStaminaState Stamina,
        string AssetFingerprint,
        int PlayerRank,
        int PlayerExperience,
        string UnitGrowthFingerprint,
        string UnitWinCountFingerprint);

    private sealed record PersistedBattleTicket(
        Guid TicketId,
        string State,
        int StaminaCost,
        string? StoredResponseJson);

    private sealed record PersistedDrawingRequest(
        int AuthId,
        int RequestId,
        Guid SourceTicketId,
        int SourceDropOrdinal,
        long DrawingItemId);

    private sealed class SequenceRandomSource : IOrdinaryBattleDropRandomSource
    {
        private readonly Queue<int> values;

        public SequenceRandomSource(params int[] values)
        {
            this.values = new Queue<int>(values);
        }

        public int GetInt32(int exclusiveUpperBound)
        {
            if (!values.TryDequeue(out var value))
            {
                throw new InvalidOperationException("The battle skip test random sequence is exhausted.");
            }

            return value;
        }

        public int Remaining => values.Count;
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset current = utcNow;

        public override DateTimeOffset GetUtcNow() => current;

        public void Advance(TimeSpan elapsed) => current = current.Add(elapsed);
    }

    private sealed class PostgresBattleSkipScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresBattleSkipScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresBattleSkipScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_battle_skip_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();

                var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
                {
                    SearchPath = schemaName,
                    ApplicationName = schemaName
                }.ConnectionString;
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = connectionString
                    })
                    .Build();
                await PostgresTestEnvironment.MigrateAsync(
                    configuration,
                    CancellationToken.None);
                return new PostgresBattleSkipScope(
                    schemaConnectionString,
                    schemaName,
                    connectionString);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public WebApplicationFactory<Program> CreateFactory(
            IOrdinaryBattleDropRandomSource? dropRandom = null,
            int publishedStageId = QuestOptions.FirstNormalStageId,
            TimeProvider? timeProvider = null) =>
            new PostgresBattleSkipFactory(
                ConnectionString,
                dropRandom,
                publishedStageId,
                timeProvider);

        public async Task<long> CountAsync(string sql, long userId) =>
            await ExecuteScalarAsync(sql, userId);

        public async Task<long> SumAsync(string sql, long userId) =>
            await ExecuteScalarAsync(sql, userId);

        public async Task<DateTimeOffset> ReadStaminaAnchorAsync(long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT updated_at FROM player_battle_stamina WHERE user_id = @user_id;",
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return reader.GetFieldValue<DateTimeOffset>(0);
        }

        public async Task SetStaminaAsync(long userId, int currentStamina)
        {
            const string sql =
                """
                UPDATE player_battle_stamina
                SET current_stamina = @current_stamina,
                    reserved_stamina = 0,
                    updated_at = NOW()
                WHERE user_id = @user_id;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("current_stamina", currentStamina);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task SeedClearedStageAsync(long userId, int stageId)
        {
            const string sql =
                """
                INSERT INTO player_stage_progress
                    (user_id, stage_id, clear_count, is_cleared, mission_mask,
                     first_cleared_at, last_cleared_at, updated_at)
                VALUES
                    (@user_id, @stage_id, 1, TRUE, 7, NOW(), NOW(), NOW())
                ON CONFLICT (user_id, stage_id) DO UPDATE SET
                    clear_count = GREATEST(player_stage_progress.clear_count, 1),
                    is_cleared = TRUE,
                    mission_mask = player_stage_progress.mission_mask | 7,
                    first_cleared_at = COALESCE(player_stage_progress.first_cleared_at, NOW()),
                    last_cleared_at = COALESCE(player_stage_progress.last_cleared_at, NOW()),
                    updated_at = NOW();
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("stage_id", stageId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task SeedExpeditionGrowthRoomAsync(long userId, int unitExp)
        {
            const string sql =
                """
                UPDATE players
                SET user_rank = 150
                WHERE user_id = @user_id;

                UPDATE player_units
                SET level = 50,
                    exp = @unit_exp
                WHERE user_id = @user_id AND unit_id = 101;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("unit_exp", unitExp);
            Assert.Equal(2, await command.ExecuteNonQueryAsync());
        }

        public async Task AssertMissionClaimRejectsFourStarDrawingAsync(
            long userId,
            DateTimeOffset nowUtc)
        {
            var revisionId = Guid.NewGuid();
            var deploymentId = Guid.NewGuid();
            var claimId = Guid.NewGuid();
            const string setupSql =
                """
                INSERT INTO event_release_revisions
                    (revision_id,event_group_id,event_top_group_id,root_event_id,root_chapter_id,
                     content_state,unlock_policy,published_stage_ids,
                     published_exhibition_stage_ids,published_episode_ids,snapshot_version,created_at)
                VALUES
                    (@revision,1,1,1,1,30,0,ARRAY[]::INTEGER[],ARRAY[]::INTEGER[],
                     ARRAY[]::INTEGER[],1,@now);

                INSERT INTO event_release_deployments
                    (deployment_id,revision_id,event_group_id,starts_at,ends_at,published_at)
                VALUES
                    (@deployment,@revision,1,@starts,@ends,@now);

                INSERT INTO launch_event_mission_claims
                    (claim_id,user_id,mission_id,event_group_id,claim_date,catalog_revision,
                     deployment_id,progress,rewards_json,claimed_at)
                VALUES
                    (@claim,@user_id,999999,1,DATE '1970-01-01',
                     'lostflag-launch-event-missions-master57201/v1',
                     @deployment,1,'[]'::jsonb,@now);
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using (var setup = new NpgsqlCommand(setupSql, connection))
            {
                setup.Parameters.AddWithValue("revision", revisionId);
                setup.Parameters.AddWithValue("deployment", deploymentId);
                setup.Parameters.AddWithValue("claim", claimId);
                setup.Parameters.AddWithValue("user_id", userId);
                setup.Parameters.AddWithValue("starts", nowUtc.AddDays(-1));
                setup.Parameters.AddWithValue("ends", nowUtc.AddDays(1));
                setup.Parameters.AddWithValue("now", nowUtc);
                Assert.Equal(3, await setup.ExecuteNonQueryAsync());
            }

            const string invalidSql =
                """
                INSERT INTO player_expeditions
                    (user_id,auth_id,run_id,request_revision,status,position,event_id,
                     request_id,deck_id,strength,order_available_at,received_at,end_at,
                     duration_seconds,reduced_time,is_expired,deck_json,updated_at,
                     drawing_item_id,source_mission_claim_id)
                VALUES
                    (@user_id,nextval('player_expedition_auth_id_seq'),@run,
                     'expedition-request-local/v2',20,7,0,25,0,0,@deadline,@now,@end,
                     43200,0,FALSE,'[]',@now,13000029,@claim);
                """;
            await using var invalid = new NpgsqlCommand(invalidSql, connection);
            invalid.Parameters.AddWithValue("user_id", userId);
            invalid.Parameters.AddWithValue("run", Guid.NewGuid());
            invalid.Parameters.AddWithValue("deadline", nowUtc.AddDays(1));
            invalid.Parameters.AddWithValue("now", nowUtc);
            invalid.Parameters.AddWithValue("end", nowUtc.AddSeconds(43_200));
            invalid.Parameters.AddWithValue("claim", claimId);
            var exception = await Assert.ThrowsAsync<PostgresException>(
                () => invalid.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
            Assert.Equal("ck_player_expeditions_drop_source", exception.ConstraintName);
        }

        public async Task<PersistedBattleTicket> ReadLatestTicketAsync(
            long userId,
            int stageId)
        {
            const string sql =
                """
                SELECT ticket_id, state, stamina_cost, completed_response_json
                FROM battle_tickets
                WHERE user_id = @user_id AND stage_id = @stage_id
                ORDER BY started_at DESC, ticket_id DESC
                LIMIT 1;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("stage_id", stageId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return new PersistedBattleTicket(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3));
        }

        public async Task<long> CountTicketRowsAsync(string tableName, Guid ticketId)
        {
            var sql = tableName switch
            {
                "battle_reward_ledger" =>
                    "SELECT COUNT(*) FROM battle_reward_ledger WHERE ticket_id = @ticket_id;",
                "player_asset_ledger" =>
                    "SELECT COUNT(*) FROM player_asset_ledger WHERE ticket_id = @ticket_id;",
                "battle_player_growth_ledger" =>
                    "SELECT COUNT(*) FROM battle_player_growth_ledger WHERE ticket_id = @ticket_id;",
                "battle_unit_growth_ledger" =>
                    "SELECT COUNT(*) FROM battle_unit_growth_ledger WHERE ticket_id = @ticket_id;",
                _ => throw new ArgumentOutOfRangeException(nameof(tableName))
            };
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("ticket_id", ticketId);
            return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        public async Task<IReadOnlyList<PersistedDrawingRequest>> ListSkipDrawingRequestsAsync(
            long userId)
        {
            const string sql =
                """
                SELECT expeditions.auth_id, expeditions.request_id,
                       expeditions.source_ticket_id, expeditions.source_drop_ordinal,
                       expeditions.drawing_item_id
                FROM player_expeditions expeditions
                JOIN ordinary_battle_skip_runs runs
                  ON runs.ticket_id = expeditions.source_ticket_id
                JOIN ordinary_battle_skip_operations operations
                  ON operations.operation_id = runs.operation_id
                WHERE operations.user_id = @user_id
                ORDER BY runs.run_index, expeditions.auth_id;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            await using var reader = await command.ExecuteReaderAsync();
            var requests = new List<PersistedDrawingRequest>();
            while (await reader.ReadAsync())
            {
                requests.Add(new PersistedDrawingRequest(
                    reader.GetInt32(0),
                    reader.GetInt32(1),
                    reader.GetGuid(2),
                    reader.GetInt32(3),
                    reader.GetInt64(4)));
            }

            return requests;
        }

        public async Task InstallSkipGrowthWriteCounterAsync()
        {
            const string sql =
                """
                CREATE TABLE skip_growth_write_count (kind text NOT NULL, user_id bigint NOT NULL);
                CREATE FUNCTION count_skip_growth_write() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    INSERT INTO skip_growth_write_count VALUES (TG_TABLE_NAME, NEW.user_id);
                    RETURN NEW;
                END $$;
                CREATE TRIGGER count_skip_player_growth AFTER UPDATE OF user_rank,user_exp ON players
                    FOR EACH ROW EXECUTE FUNCTION count_skip_growth_write();
                CREATE TRIGGER count_skip_unit_growth AFTER UPDATE OF level,exp ON player_units
                    FOR EACH ROW EXECUTE FUNCTION count_skip_growth_write();
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async Task InstallSkipPersistenceFailureAsync()
        {
            const string sql =
                """
                CREATE FUNCTION reject_battle_skip_growth() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM ordinary_battle_skip_runs
                               WHERE ticket_id=NEW.ticket_id AND run_index=2) THEN
                        RAISE EXCEPTION 'forced late ordinary battle skip growth rollback';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER reject_battle_skip_growth_trigger
                BEFORE INSERT ON battle_player_growth_ledger
                FOR EACH ROW EXECUTE FUNCTION reject_battle_skip_growth();
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync() =>
            await DropSchemaAsync(schemaConnectionString, schemaName);

        private async Task<long> ExecuteScalarAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        private static async Task DropSchemaAsync(
            string schemaConnectionString,
            string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class PostgresBattleSkipFactory(
        string connectionString,
        IOrdinaryBattleDropRandomSource? dropRandom,
        int publishedStageId,
        TimeProvider? timeProvider) :
        WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", RuntimeTier.Diagnostic.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip");
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");
            builder.UseSetting("PublicBeta:EventShopEnabled", "false");

            builder.UseSetting("Quest:EnablePublishedStages", "true");
            builder.UseSetting(
                "Quest:PublishedStageIds:0",
                publishedStageId.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("Quest:EnableBattleStartBridge", "true");
            builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
            builder.UseSetting("Quest:EnableBattleSettlement", "true");
            builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
            builder.UseSetting("Quest:EnableBattleSkip", "true");
            builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
            builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
            if (timeProvider is not null)
            {
                builder.UseSetting(
                    "LostFlag:CompatibilityServerTime",
                    timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            }
            if (dropRandom is not null)
            {
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<IOrdinaryBattleDropRandomSource>();
                        services.AddSingleton<IOrdinaryBattleDropRandomSource>(dropRandom);
                    });
            }
            if (timeProvider is not null)
            {
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<TimeProvider>();
                        services.AddSingleton(timeProvider);
                    });
            }
        }
    }
}
