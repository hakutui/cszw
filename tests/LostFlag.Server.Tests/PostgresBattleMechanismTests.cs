using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresBattleMechanismTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ReducedStaminaCanStartWithLessThanBaseCostAndReplayDoesNotReserveTwice(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,8907,5);", session.Id);
        await scope.ExecuteAsync("INSERT INTO player_stage_progress(user_id,stage_id,clear_count,is_cleared,mission_mask,first_cleared_at,last_cleared_at,updated_at) " +
            "VALUES(@user_id,110110101,1,TRUE,0,NOW(),NOW(),NOW());", session.Id);
        var store = factory.Services.GetRequiredService<IBattleSettlementStore>();
        await store.GetStaminaAsync(session.Id, CancellationToken.None);
        await scope.ExecuteAsync("UPDATE player_battle_stamina SET current_stamina=4,reserved_stamina=0,updated_at=NOW() WHERE user_id=@user_id;", session.Id);
        var now = DateTimeOffset.UtcNow;
        var first = await store.StartAsync(session.Id, session.SessionId, FirstNormalStageSettlementPolicy.StageId,
            [new(1, 8907)], "reduced-cost", now, CancellationToken.None);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, first.Status);
        var ticket = (await store.GetTicketAsync(session.Id, session.SessionId, now, CancellationToken.None))!;
        Assert.Equal(4, ticket.StaminaCost);
        var replay = await store.StartAsync(session.Id, session.SessionId, FirstNormalStageSettlementPolicy.StageId,
            [new(1, 8907)], "reduced-cost", now, CancellationToken.None);
        Assert.Equal(PersistentBattleTicketStartStatus.Replayed, replay.Status);
        Assert.Equal(first.TicketId, replay.TicketId);
        Assert.Equal(4, await scope.ScalarAsync("SELECT reserved_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PrivateSnapshotUsesOwnedSkillsPotentialAndEquipmentWithoutPersistingGrowth(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,promotion_level) VALUES(@user_id,8901,3,0),(@user_id,13102,3,0);" +
            "INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES(@user_id,8901,0,2,100890101,10);", session.Id);
        var auth = checked((int)await scope.ScalarAsync("INSERT INTO player_equipments(user_id,equipment_id,got_at,updated_at) VALUES(@user_id,31102,NOW(),NOW()) RETURNING auth_id;", session.Id));
        var deck = new JsonObject { ["positions"] = new JsonArray(
            new JsonObject { ["pos"] = "1", ["unit_id"] = "8901", ["equipments"] = new JsonArray(
                new JsonObject { ["slot"] = "1", ["auth_id"] = auth.ToString() }) },
            new JsonObject { ["pos"] = "2", ["unit_id"] = "13102", ["equipments"] = new JsonArray() }) };
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var t = await c.BeginTransactionAsync();
        await BattleMechanismSnapshot.FreezeAsync(c, t, session.Id, deck, null, CancellationToken.None);
        var frozen = BattleMechanismSnapshot.Read(deck)!;
        Assert.Equal(10000, frozen.ExperienceBasisPoints);
        Assert.True(frozen.CoinBasisPoints > 0);
        Assert.Equal(20000, frozen.TimeExtensionMilliseconds);
        await t.CommitAsync();
        Assert.Equal(10, await scope.ScalarAsync("SELECT skill_level FROM player_unit_skills WHERE user_id=@user_id AND unit_id=8901 AND skill_slot=2;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT promotion_level FROM player_units WHERE user_id=@user_id AND unit_id=8901;", session.Id));
        BattleMechanismSnapshot.RemovePrivateState(deck);
        Assert.DoesNotContain(BattleMechanismSnapshot.Field, deck.ToJsonString());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task BattleDropCoinsUseFrozenSkillAndReplayNeverCreditsTwice(string prefix, bool guaranteed = false)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,8903,5);" +
            "INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) " +
            "VALUES(@user_id,8903,0,2,100890301,1);", session.Id);
        var store = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var now = DateTimeOffset.UtcNow;
        var catalog = factory.Services.GetRequiredService<OrdinaryMainlineDropCatalog>();
        var coin = catalog.GetBoxesForStage(FirstNormalStageSettlementPolicy.StageId)
            .Select(box => (Box: box, Element: catalog.DropElementGroups.Single(group =>
                group.DropElementGroupId == box.DropElementGroupId).Elements.FirstOrDefault(element =>
                element.ElementType == 1101 && element.Weight > 0)))
            .First(row => row.Element is not null);
        var drop = new OrdinaryBattleDropSnapshot(OrdinaryBattleDropSnapshotPolicy.SchemaVersion,
            OrdinaryBattleDropSnapshotPolicy.RuleRevision, OrdinaryMainlineDropCatalog.RevisionId,
            FirstNormalStageSettlementPolicy.StageId, [new(1, coin.Box.BoxId, coin.Element!.ElementId,
                1101, 0, coin.Element.Amount, null)]);
        if (guaranteed)
            drop = new OrdinaryBattleDropRollService(catalog, new FirstElementRandom())
                .Roll(FirstNormalStageSettlementPolicy.StageId);
        var start = await store.StartAsync(session.Id, session.SessionId, FirstNormalStageSettlementPolicy.StageId,
            [new(1, 8903)], "coin-start", now, CancellationToken.None, dropSnapshotFactory: () => drop);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var ticket = (await store.GetTicketAsync(session.Id, session.SessionId, now, CancellationToken.None))!;
        Assert.Equal(guaranteed ? OrdinaryBattleDropSnapshotPolicy.CoinGuaranteeRevision : null,
            ticket.DropSnapshot!.MainlineCoinGuaranteeRevision);
        Assert.Equal(8000, BattleStartMechanismPolicy.CoinBasisPoints(ticket.Deck));
        await scope.ExecuteAsync("DELETE FROM player_unit_skills WHERE user_id=@user_id AND unit_id=8903;", session.Id);
        BattleSettlementOutcome? settled = null;
        var first = await store.FinishAsync(session.Id, session.SessionId, start.TicketId!.Value, "coin-finish",
            1, now, outcome => { settled = outcome; return "{}"; }, CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, first.Status);
        Assert.NotNull(settled);
        var bonus = Assert.Single(settled.GrantedAssets, row => row.SourceKind == BattleStartMechanismPolicy.CoinBonusSource);
        Assert.Equal(coin.Element.Amount * 8000L / 10000, bonus.Delta);
        Assert.Equal(settled.GrantedAssets.Where(row => row.AssortmentType == 1101 && row.AssetId == 0).Sum(row => row.Delta),
            settled.AfterAssets.OrdinaryCoin - settled.BeforeAssets.OrdinaryCoin);
        var response = QuestBattleFinishFlowService.BuildGrantedBattleRewards(settled.GrantedAssets, drop);
        Assert.Equal(new[] { "50", "70" }, response.Where(row => row!["any_type"]!.ToString() == "1101")
            .Select(row => row!["reward_type"]!.ToString()));
        using var rebuilt = scope.Factory(Enable);
        var replay = await rebuilt.Services.GetRequiredService<IBattleSettlementStore>().FinishAsync(session.Id,
            session.SessionId, start.TicketId.Value, "coin-finish", 1, now, _ => throw new Exception("must replay"), CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Replayed, replay.Status);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='battle-skill-coin';", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PotentialEquipmentSlotSavesAndStartsButRemovingCarrierIsRejected(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,101,3),(@user_id,13102,3) " +
            "ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=3;", session.Id);
        var auth = checked((int)await scope.ScalarAsync("INSERT INTO player_equipments(user_id,equipment_id,got_at,updated_at) VALUES(@user_id,11001,NOW(),NOW()) RETURNING auth_id;", session.Id));
        JsonObject Position(int pos, int unit, bool gear) => new()
        {
            ["pos"] = pos, ["unit_id"] = unit, ["mercenary"] = null,
            ["equipments"] = gear ? new JsonArray(new JsonObject { ["slot"] = 2, ["auth_id"] = auth }) : new JsonArray()
        };
        async Task<ProtocolHttpResponse> Post(string route, JsonObject body) =>
            await protocol.PostEncryptedAsync(prefix + route, session.Key, body, session.UserId, session.Token, session.SessionId);
        var save = await Post("/deck/save_decks", new() { ["user_decks"] = new JsonArray(new JsonObject
            { ["deck_id"] = 1, ["positions"] = new JsonArray(Position(1, 101, true), Position(2, 13102, false)) }) });
        Assert.Equal(System.Net.HttpStatusCode.OK, save.StatusCode);
        Assert.Null(save.Envelope["error"]);
        var start = await Post("/quest/battle_start", new()
        {
            ["user_id"] = session.Id, ["uuid"] = session.Uuid,
            ["stage_id"] = FirstNormalStageSettlementPolicy.StageId, ["prologue_unit_id"] = 101,
            ["deck"] = new JsonArray(Position(1, 101, true), Position(2, 13102, false))
        });
        Assert.Equal(System.Net.HttpStatusCode.OK, start.StatusCode);
        Assert.Null(start.Envelope["error"]);
        var ticket = (await factory.Services.GetRequiredService<IBattleSettlementStore>()
            .GetTicketAsync(session.Id, session.SessionId, DateTimeOffset.UtcNow, CancellationToken.None))!;
        Assert.Equal(3, ticket.Deck.Single(p => p.UnitId == 101).UnitState!.UnitRank);
        Assert.Equal(2, Assert.Single(ticket.Deck.Single(p => p.UnitId == 101).Equipments).Slot);
        var rejected = await Post("/deck/save_decks", new() { ["user_decks"] = new JsonArray(new JsonObject
            { ["deck_id"] = 1, ["positions"] = new JsonArray(Position(1, 101, true)) }) });
        Assert.NotNull(rejected.Envelope["error"]);
        Assert.Equal("invalid_deck_equipment_slot", rejected.Envelope["error"]!["reason"]!.ToString());
        Assert.Equal(3, await scope.ScalarAsync("SELECT unit_rank FROM player_units WHERE user_id=@user_id AND unit_id=101;", session.Id));
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var t = await c.BeginTransactionAsync();
        var catalog = factory.Services.GetRequiredService<AlphaPlayableUnitCatalog>();
        PlayerDeckRecord own = new(1, [new(1, 101, [new(2, auth)]), new(2, 13102, [])]);
        await PostgresDeckOwnershipValidator.ValidateAsync(c, t, session.Id, [own], catalog, CancellationToken.None);
        await Assert.ThrowsAsync<LostFlag.Server.Protocol.ProtocolException>(() =>
            PostgresDeckOwnershipValidator.ValidateAsync(c, t, session.Id,
                [own with { Positions = own.Positions.Take(1).ToArray() }], catalog, CancellationToken.None));
        var targetOnly = own with { Positions = own.Positions.Take(1).ToArray() };
        await Assert.ThrowsAsync<LostFlag.Server.Protocol.ProtocolException>(() =>
            PostgresDeckOwnershipValidator.ValidateAsync(c, t, session.Id,
                [targetOnly, new(2, [new(1, 13102, [])])], catalog, CancellationToken.None));
        await Assert.ThrowsAsync<LostFlag.Server.Protocol.ProtocolException>(() =>
            PostgresDeckOwnershipValidator.ValidateAsync(c, t, session.Id,
                [targetOnly with { Positions = [targetOnly.Positions[0], new(2, 12002, [])] }],
                catalog, CancellationToken.None));
        await PostgresDeckOwnershipValidator.ValidateAsync(c, t, session.Id, [targetOnly], catalog,
            CancellationToken.None, verifiedGuests: new Dictionary<int, int> { [1] = 12002 });
        await Assert.ThrowsAsync<LostFlag.Server.Protocol.ProtocolException>(() =>
            PostgresDeckOwnershipValidator.ValidateAsync(c, t, session.Id, [targetOnly], catalog,
                CancellationToken.None, verifiedGuests: new Dictionary<int, int> { [2] = 12002 }));
        await t.RollbackAsync();
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PotentialSlotAndStaminaCutApplyToSweepWithoutPersistingRank(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await factory.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            "mechanism-sweep-" + Guid.NewGuid().ToString("N"), "activity-test", DateTimeOffset.UtcNow.AddMinutes(-10),
            CancellationToken.None, mainlineRevision: MainlineReleaseCatalog.Revision,
            playerGrowthRevision: BattleGrowthCatalog.RevisionId);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,101,3),(@user_id,13102,3),(@user_id,8907,5) " +
            "ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=EXCLUDED.unit_rank;" +
            "INSERT INTO player_stage_progress(user_id,stage_id,clear_count,is_cleared,mission_mask,first_cleared_at,last_cleared_at,updated_at) " +
            "VALUES(@user_id,110130801,1,TRUE,0,NOW(),NOW(),NOW());" +
            "INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user_id,2201,30000006,2,NOW());", session.Id);
        var auth = checked((int)await scope.ScalarAsync("INSERT INTO player_equipments(user_id,equipment_id,got_at,updated_at) " +
            "VALUES(@user_id,11001,NOW(),NOW()) RETURNING auth_id;", session.Id));
        var save = await protocol.PostEncryptedAsync(prefix + "/deck/save_decks", session.Key, new JsonObject
        {
            ["user_decks"] = new JsonArray(new JsonObject { ["deck_id"] = 1, ["positions"] = new JsonArray(
                new JsonObject { ["pos"] = 1, ["unit_id"] = 101, ["equipments"] = new JsonArray(
                    new JsonObject { ["slot"] = 2, ["auth_id"] = auth }) },
                new JsonObject { ["pos"] = 2, ["unit_id"] = 13102, ["equipments"] = new JsonArray() },
                new JsonObject { ["pos"] = 3, ["unit_id"] = 8907, ["equipments"] = new JsonArray() }) })
        }, session.UserId, session.Token, session.SessionId);
        Assert.Null(save.Envelope["error"]);
        await factory.Services.GetRequiredService<IBattleSettlementStore>().GetStaminaAsync(session.Id, CancellationToken.None);
        await scope.ExecuteAsync("UPDATE player_battle_stamina SET current_stamina=16,reserved_stamina=0,updated_at=NOW() WHERE user_id=@user_id;", session.Id);
        async Task<ProtocolHttpResponse> Sweep() => await protocol.PostEncryptedAsync(prefix + "/quest/battle_skip",
            session.Key, new JsonObject { ["stage_id"] = 110130801, ["deck_id"] = 1, ["skip_num"] = 1 },
            session.UserId, session.Token, session.SessionId, operationId: "potential-sweep");
        var first = await Sweep();
        Assert.Null(first.Envelope["error"]);
        Assert.Equal(16, await scope.ScalarAsync("SELECT stamina_cost FROM battle_tickets WHERE user_id=@user_id AND stage_id=110130801;", session.Id));
        Assert.Equal(3, await scope.ScalarAsync("SELECT unit_rank FROM player_units WHERE user_id=@user_id AND unit_id=101;", session.Id));
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        var replay = await Sweep();
        Assert.True(JsonNode.DeepEquals(protocol.DecryptResponseBody(first, session.Key), protocol.DecryptResponseBody(replay, session.Key)));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
    }

    private sealed class FirstElementRandom : IOrdinaryBattleDropRandomSource
    {
        public int GetInt32(int exclusiveUpperBound) => 0;
    }

    private static void Enable(IWebHostBuilder builder)
    {
        builder.UseEnvironment("GameplayDevelopment");

    }
}
