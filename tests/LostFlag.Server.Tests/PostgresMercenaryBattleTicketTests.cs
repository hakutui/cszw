using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

// Internal battle-store acceptance, not publication of the still-gated native borrow endpoint.
public sealed class PostgresMercenaryBattleTicketTests
{
    [Fact]
    public async Task StartFreezesActualOwnerAndMasterThenReplaysAfterOwnerChangeAndAppRebuild()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api0000");
        var ownGear = (await scope.SeedAsync(borrower.Id))[0];
        await scope.ExecuteAsync("DELETE FROM player_units WHERE user_id=@user_id AND unit_id=201;", borrower.Id);
        var guestGear = (await scope.SeedAsync(owner.Id))[0];
        var support = await SaveSupportAsync(factory.Services, owner, "select", 201, guestGear);
        await scope.ExecuteAsync("UPDATE player_units SET level=77,exp=456,promotion_level=3," +
            "skill_max_step=2,is_view_promotion=TRUE,synonym_max_hp=123,synonym_attack=45 " +
            "WHERE user_id=@user_id AND unit_id=201;", owner.Id);
        await scope.ExecuteAsync("UPDATE player_equipments SET status=1,level=9,exp=88,extended_count=3 " +
            "WHERE user_id=@user_id AND auth_id=@auth_id;", owner.Id, guestGear);
        await scope.ExecuteAsync("INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) " +
            "VALUES(@user_id,201,0,1,400020101,4) ON CONFLICT(user_id,unit_id,learning_type,skill_slot) " +
            "DO UPDATE SET skill_level=EXCLUDED.skill_level;", owner.Id);
        var before = await AssetCountsAsync(scope, borrower.Id);
        var store = factory.Services.GetRequiredService<PostgresBattleSettlementStore>();
        var deck = new[]
        {
            OwnedWithGear(factory.Services, ownGear),
            Guest(borrower, owner, support) with
            {
                // Even a forged internal caller snapshot is discarded; only selection survives.
                UnitState = new(201, 9999, 9999, 9999, 9999, 9999),
                Equipments = [new(4, ownGear) { EquipmentId = 999999, Level = 9999 }]
            }
        };
        var startedAt = DateTimeOffset.UtcNow;
        var start = await StartAsync(store, borrower, deck, "frozen-support", startedAt);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var ticket = Assert.IsType<BattleTicketSnapshot>(await store.GetTicketAsync(
            borrower.Id, borrower.SessionId, startedAt, CancellationToken.None));
        var guest = Assert.Single(ticket.Deck, position => position.Mercenary is not null);
        var unit = Assert.IsType<BattleUnitStateSnapshot>(guest.UnitState);
        Assert.Equal((201, 77, 456, 3, 4, 2, true, 123, 45),
            (unit.UnitId, unit.Level, unit.Exp, unit.PromotionLevel, unit.UnitRank,
                unit.SkillMaxStep, unit.IsViewPromotion, unit.SynonymMaxHp, unit.SynonymAttack));
        Assert.Equal([new BattleUnitSkillSnapshot(0, 1, 400020101, 4)], unit.SkillOverrides);
        var gear = Assert.Single(guest.Equipments);
        Assert.Equal((guestGear, 11001, 1, 9, 88, 3, "57701"),
            (gear.AuthId, gear.EquipmentId, gear.Status, gear.Level, gear.Exp, gear.ExtendedCount, gear.MasterRevision));
        Assert.Equal((1274, 54, 7770, 333),
            (gear.BasicMaxHp, gear.BasicAttack, gear.GrowthMaxHp, gear.GrowthAttack));
        Assert.Equal([301100101L], gear.SkillIds);
        Assert.Equal(ownGear, Assert.Single(ticket.Deck.Single(position => position.Mercenary is null).Equipments).AuthId);
        Assert.Equal(before, await AssetCountsAsync(scope, borrower.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=201;", borrower.Id));
        var frozenJson = JsonSerializer.Serialize(ticket.Deck);

        await SaveSupportAsync(factory.Services, owner, "clear", 0, 0);
        await scope.ExecuteAsync("UPDATE player_units SET level=78 WHERE user_id=@user_id AND unit_id=201;", owner.Id);
        using var rebuilt = scope.Factory();
        var reloaded = rebuilt.Services.GetRequiredService<PostgresBattleSettlementStore>();
        var replay = await StartAsync(reloaded, borrower, deck, "frozen-support", startedAt.AddSeconds(1));
        Assert.Equal(PersistentBattleTicketStartStatus.Replayed, replay.Status);
        Assert.Equal(start.TicketId, replay.TicketId);
        Assert.Equal(frozenJson, JsonSerializer.Serialize((await reloaded.GetTicketAsync(
            borrower.Id, borrower.SessionId, startedAt.AddSeconds(1), CancellationToken.None))!.Deck));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id;", borrower.Id));
        Assert.Equal(before, await AssetCountsAsync(scope, borrower.Id));
    }

    [Fact]
    public async Task StalePrivateWarehouseAndWrongOwnerSelectionsCreateNoTicketOrReservation()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await scope.SeedAsync(borrower.Id);
        var gear = (await scope.SeedAsync(owner.Id))[0];
        var support = await SaveSupportAsync(factory.Services, owner, "select", 201, gear);
        var guest = Guest(borrower, owner, support);
        var store = factory.Services.GetRequiredService<PostgresBattleSettlementStore>();
        var beforeStamina = await store.GetStaminaAsync(borrower.Id, CancellationToken.None);
        var beforeAssets = await AssetCountsAsync(scope, borrower.Id);
        async Task RejectAsync(BattleDeckPositionSnapshot candidate)
        {
            var result = await StartAsync(store, borrower, [new(1, 101), candidate], Guid.NewGuid().ToString(), DateTimeOffset.UtcNow);
            Assert.Equal(PersistentBattleTicketStartStatus.UnitStateUnavailable, result.Status);
            Assert.Null(result.TicketId);
        }
        await RejectAsync(guest with { Mercenary = guest.Mercenary! with { AuthId = int.MaxValue } });
        await RejectAsync(guest with { Mercenary = guest.Mercenary! with { OwnerUserId = borrower.Id } });
        await RejectAsync(guest with { Mercenary = guest.Mercenary! with { RuleRevision = "unverified" } });
        await RejectAsync(guest with { UnitId = 101 });
        await scope.ExecuteAsync("INSERT INTO friend_social_settings(user_id,profile_settings,friend_request_settings) " +
            "VALUES(@user_id,1,0) ON CONFLICT(user_id) DO UPDATE SET profile_settings=1;", owner.Id);
        await RejectAsync(guest);
        await scope.ExecuteAsync("UPDATE friend_social_settings SET profile_settings=0 WHERE user_id=@user_id;", owner.Id);
        await scope.ExecuteAsync("UPDATE player_equipments SET warehouse_id=1 WHERE user_id=@user_id AND auth_id=@auth_id;", owner.Id, gear);
        await RejectAsync(guest);
        await scope.ExecuteAsync("UPDATE player_equipments SET warehouse_id=NULL WHERE user_id=@user_id AND auth_id=@auth_id;", owner.Id, gear);
        var ownGearForged = await StartAsync(store, borrower,
            [OwnedWithGear(factory.Services, gear), guest], "foreign-own-gear", DateTimeOffset.UtcNow);
        Assert.Equal(PersistentBattleTicketStartStatus.EquipmentUnavailable, ownGearForged.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.StartAsync(
            borrower.Id, borrower.SessionId, FirstNormalStageSettlementPolicy.StageId,
            [new(1, 101), guest], "rollback-after-freeze", DateTimeOffset.UtcNow, CancellationToken.None,
            dropSnapshotFactory: () => throw new InvalidOperationException("Injected frozen-drop failure")));
        await SaveSupportAsync(factory.Services, owner, "clear", 0, 0);
        await RejectAsync(guest);
        Assert.Equal(beforeStamina, await store.GetStaminaAsync(borrower.Id, CancellationToken.None));
        Assert.Equal(beforeAssets, await AssetCountsAsync(scope, borrower.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id;", borrower.Id));
    }

    [Fact]
    public async Task OppositeDirectionBattleStartsAndSameRequestRaceFreezeExactlyOneTicketPerPlayer()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var first = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var second = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var firstGear = (await scope.SeedAsync(first.Id))[0];
        var secondGear = (await scope.SeedAsync(second.Id))[0];
        var firstSupport = await SaveSupportAsync(factory.Services, first, "first", 201, firstGear);
        var secondSupport = await SaveSupportAsync(factory.Services, second, "second", 201, secondGear);
        var store = factory.Services.GetRequiredService<PostgresBattleSettlementStore>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var now = DateTimeOffset.UtcNow;
        Task<PersistentBattleTicketStartResult> StartFirstAsync() => StartAsync(store, first,
            [new(1, 101), Guest(first, second, secondSupport)], "first-borrow", now, timeout.Token);
        var results = await Task.WhenAll(StartFirstAsync(), StartAsync(store, second,
            [new(1, 101), Guest(second, first, firstSupport)], "second-borrow", now, timeout.Token), StartFirstAsync());
        Assert.Equal(2, results.Count(result => result.Status == PersistentBattleTicketStartStatus.Created));
        Assert.Single(results, result => result.Status == PersistentBattleTicketStartStatus.Replayed);
        Assert.Equal(results[0].TicketId, results[2].TicketId);
        foreach (var player in new[] { first, second })
        {
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id;", player.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.Id));
        }
    }

    [Fact]
    public async Task SettlementGrowsOnlyOwnDeployedUnitAndReplaysWithoutGrowingEitherGuestCopy()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await scope.SeedAsync(borrower.Id); // Owns 201 too, but deploys the friend's 201.
        var gear = (await scope.SeedAsync(owner.Id))[0];
        var support = await SaveSupportAsync(factory.Services, owner, "select", 201, gear);
        var store = factory.Services.GetRequiredService<PostgresBattleSettlementStore>();
        var playerStore = factory.Services.GetRequiredService<IPlayerStore>();
        var player = (await playerStore.GetByUserIdAsync(borrower.Id, CancellationToken.None))!;
        var now = DateTimeOffset.UtcNow;
        var start = await store.StartAsync(borrower.Id, borrower.SessionId, FirstNormalStageSettlementPolicy.StageId,
            [new(1, 101), Guest(borrower, owner, support)], "borrow-growth", now, CancellationToken.None,
            growthRevision: BattleGrowthCatalog.RevisionId, playerSnapshot: player);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var responseCalls = 0;
        Task<PersistentBattleFinishResult> FinishAsync(PostgresBattleSettlementStore target) => target.FinishAsync(
            borrower.Id, borrower.SessionId, start.TicketId!.Value, "borrow-finish", 1, now.AddSeconds(30),
            _ => { Interlocked.Increment(ref responseCalls); return "{\"settled\":true}"; }, CancellationToken.None, player);
        var finished = await Task.WhenAll(FinishAsync(store), FinishAsync(store));
        Assert.Single(finished, result => result.Status == PersistentBattleFinishStatus.Completed);
        Assert.Single(finished, result => result.Status == PersistentBattleFinishStatus.Replayed);
        using var rebuilt = scope.Factory();
        Assert.Equal(PersistentBattleFinishStatus.Replayed,
            (await FinishAsync(rebuilt.Services.GetRequiredService<PostgresBattleSettlementStore>())).Status);
        Assert.Equal(1, responseCalls);
        Assert.Equal(24, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", borrower.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", borrower.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", owner.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM battle_unit_growth_ledger WHERE user_id=@user_id;", borrower.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM battle_unit_growth_ledger WHERE user_id=@user_id;", owner.Id));
    }

    private static Task<PersistentBattleTicketStartResult> StartAsync(
        PostgresBattleSettlementStore store, SupportTestSession player,
        IReadOnlyList<BattleDeckPositionSnapshot> deck, string fingerprint, DateTimeOffset now,
        CancellationToken cancellationToken = default) => store.StartAsync(
            player.Id, player.SessionId, FirstNormalStageSettlementPolicy.StageId,
            deck, fingerprint, now, cancellationToken);

    private static BattleDeckPositionSnapshot Guest(
        SupportTestSession borrower, SupportTestSession owner, MercenarySupportRecord support)
    {
        var selection = MercenaryBattleSelectionParser.Parse(new JsonObject
        {
            ["pos"] = 2, ["unit_id"] = 0, ["equipments"] = new JsonArray(),
            ["mercenary"] = new JsonObject
            {
                ["user_id"] = checked((int)owner.Id), ["mercenary_id"] = support.MercenaryId,
                ["auth_id"] = support.AuthId,
                ["mercenary_info"] = new JsonObject { ["unit_id"] = support.UnitId, ["level"] = 9999 }
            }
        }, borrower.Id);
        return new(selection.Position, selection.UnitId)
        {
            Mercenary = new(selection.OwnerUserId, selection.MercenaryId, selection.AuthId,
                PostgresMercenaryBorrowSnapshotLoader.Revision)
        };
    }

    private static BattleDeckPositionSnapshot OwnedWithGear(IServiceProvider services, int authId)
    {
        var master = services.GetRequiredService<EquipmentCatalogService>().FindBattleMasterItem(11001)!;
        return new(1, 101)
        {
            Equipments = [new(1, authId)
            {
                EquipmentId = 11001, Level = 1, MasterRevision = master.MasterRevision,
                BasicMaxHp = master.BasicMaxHp, BasicAttack = master.BasicAttack,
                GrowthMaxHp = master.GrowthMaxHp, GrowthAttack = master.GrowthAttack,
                SkillIds = master.SkillIds.ToArray()
            }]
        };
    }

    private static async Task<MercenarySupportRecord> SaveSupportAsync(
        IServiceProvider services, SupportTestSession owner, string operation, int unitId, int equipmentAuthId)
    {
        var selections = unitId == 0 ? Array.Empty<MercenarySupportSelection>()
            : [new MercenarySupportSelection(1, unitId, [new(1, equipmentAuthId)])];
        var store = services.GetRequiredService<IMercenarySupportStore>();
        var result = await store.SaveAsync(new MercenarySupportCommand(owner.StoreSession, selections,
            operation, MercenarySupportPolicy.Fingerprint(selections), DateTimeOffset.UtcNow),
            rows => MercenarySupportFlowService.BuildResponse(owner.Id, rows, saving: true).ToJsonString(), CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Completed, result.Status);
        var rows = (await store.ReadAsync(owner.StoreSession, CancellationToken.None))!;
        return unitId == 0 ? new(1, 0, 0, []) : Assert.Single(rows);
    }

    private static async Task<(long Units, long Gear, long Ledger)> AssetCountsAsync(MercenarySupportTestScope scope, long userId) =>
        (await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id;", userId),
         await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id;", userId),
         await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", userId));
}
