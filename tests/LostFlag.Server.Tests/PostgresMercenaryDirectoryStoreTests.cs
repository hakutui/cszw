using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresMercenaryDirectoryStoreTests
{
    [Fact]
    public async Task DirectoryCountsVisibleHistoryAndRetainsHiddenActiveExpeditions()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var viewer = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var visible = await PrepareOwnerAsync(scope, factory, protocol, "visible-history");
        var hidden = await PrepareOwnerAsync(scope, factory, protocol, "hidden-history");
        await SetProfileAsync(scope, hidden.Id, 1);
        await scope.ExecuteAsync($$"""
            INSERT INTO mercenary_expedition_uses
                (run_id,borrower_user_id,owner_user_id,mercenary_id,auth_id,rule_revision,business_date,started_at,mercenary_json,reward_ordinary_coin,settled_at)
            VALUES (gen_random_uuid(),@user_id,{{visible.Id}},1,100,'mercenary-expedition-local/v1',DATE '2026-01-01',TIMESTAMPTZ '2026-01-01 00:00:00Z','{}',1,TIMESTAMPTZ '2026-01-01 01:00:00Z'),
                   (gen_random_uuid(),@user_id,{{hidden.Id}},1,100,'mercenary-expedition-local/v1',DATE '2026-01-02',TIMESTAMPTZ '2026-01-02 00:00:00Z','{}',1,NULL);
            INSERT INTO mercenary_gameplay_uses
                (use_id,mode,battle_id,borrower_user_id,owner_user_id,mercenary_id,auth_id,business_date,started_at,mercenary_json,rule_revision,reward_ordinary_coin,settled_at)
            VALUES (gen_random_uuid(),'ruin',gen_random_uuid(),@user_id,{{visible.Id}},1,100,DATE '2026-01-03',TIMESTAMPTZ '2026-01-03 00:00:00Z','{}','test',1,TIMESTAMPTZ '2026-01-03 01:00:00Z'),
                   (gen_random_uuid(),'raid',gen_random_uuid(),@user_id,{{visible.Id}},1,100,DATE '2026-01-03',TIMESTAMPTZ '2026-01-03 00:00:00Z','{}','test',1,NULL),
                   (gen_random_uuid(),'ruin',gen_random_uuid(),@user_id,{{hidden.Id}},1,100,DATE '2026-01-04',TIMESTAMPTZ '2026-01-04 00:00:00Z','{}','test',1,TIMESTAMPTZ '2026-01-04 01:00:00Z');
            """, viewer.Id);

        var result = await CreateStore(scope, factory).ReadAsync(viewer.StoreSession, CancellationToken.None);
        var count = Assert.Single(result.UseCounts);
        Assert.Equal(visible.Id, count.OwnerUserId);
        Assert.Equal(2, count.UseCount);
        Assert.Equal(DateTimeOffset.Parse("2026-01-01T00:00:00Z"), count.LastExpeditionAt);
        Assert.Null(count.LastRaidAt);
        Assert.Equal(DateTimeOffset.Parse("2026-01-03T01:00:00Z"), count.LastRuinAt);
        Assert.Equal(hidden.Id, Assert.Single(result.ExpeditionUses).OwnerUserId);
    }

    [Fact]
    public async Task InjectedDirectoryExcludesInvalidWholeSupportWithoutGrantingViewerAssets()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var viewer = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var gears = await scope.SeedAsync(owner.Id);
        await SaveAsync(factory.Services.GetRequiredService<IMercenarySupportStore>(), owner, "two-slots",
            new MercenarySupportSelection(1, 101, [new(1, gears[0]), new(2, gears[1])]));
        var directory = factory.Services.GetRequiredService<IMercenaryDirectoryStore>();
        var beforeUnits = await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id", viewer.Id);
        var beforeGear = await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id", viewer.Id);
        var beforeLedger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", viewer.Id);
        Assert.Equal(2, Assert.Single(Assert.Single(
            (await directory.ReadAsync(viewer.StoreSession, CancellationToken.None)).Entries).Supports).Equipments.Count);
        // Deliberately inconsistent fixture: do not silently drop gear2 and publish a different support.
        await scope.ExecuteAsync("UPDATE player_units SET unit_rank=1 WHERE user_id=@user_id AND unit_id=101", owner.Id);
        Assert.Empty((await directory.ReadAsync(viewer.StoreSession, CancellationToken.None)).Entries);
        await scope.ExecuteAsync("UPDATE player_units SET unit_rank=4 WHERE user_id=@user_id AND unit_id=101", owner.Id);
        Assert.Single((await directory.ReadAsync(viewer.StoreSession, CancellationToken.None)).Entries);
        Assert.Equal(beforeUnits, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id", viewer.Id));
        Assert.Equal(beforeGear, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id", viewer.Id));
        Assert.Equal(beforeLedger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", viewer.Id));
        Assert.False((await directory.ReadAsync(viewer.StoreSession with { DeviceUuid = "forged" }, CancellationToken.None)).Authorized);
    }

    [Fact]
    public async Task ReadAsyncReturnsRealFriendAndPublicOwnerSnapshotsWithoutWrites()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var viewer = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var friend = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var publicOwner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var supportStore = factory.Services.GetRequiredService<IMercenarySupportStore>();
        var friendGear = (await scope.SeedAsync(friend.Id))[0];
        var publicGear = (await scope.SeedAsync(publicOwner.Id))[1];
        await SaveAsync(supportStore, friend, "friend-support", new MercenarySupportSelection(1, 101, [new(1, friendGear)]));
        await SaveAsync(supportStore, publicOwner, "public-support", new MercenarySupportSelection(2, 201, [new(1, publicGear)]));
        await SetRelationshipAsync(scope, viewer.Id, friend.Id, isFriend: true);
        await SetProfileAsync(scope, friend.Id, profileSettings: 1);
        await scope.ExecuteAsync(
            "UPDATE player_units SET level=77, exp=456, promotion_level=3, skill_max_step=2, " +
            "is_view_promotion=TRUE, synonym_max_hp=123, synonym_attack=45 " +
            "WHERE user_id=@user_id AND unit_id=101;", friend.Id);
        await scope.ExecuteAsync(
            "UPDATE player_equipments SET status=1, level=9, exp=88, extended_count=3 " +
            "WHERE user_id=@user_id AND auth_id=@auth_id;", friend.Id, friendGear);
        await scope.ExecuteAsync(
            "INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) " +
            $"VALUES(@user_id,101,0,1,400010101,4),(@user_id,101,0,3,{TestCatalogLookup.RankPassive(101)},2) " +
            "ON CONFLICT(user_id,unit_id,learning_type,skill_slot) DO UPDATE SET skill_level=EXCLUDED.skill_level;", friend.Id);

        var before = await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id;", viewer.Id);
        var snapshot = await CreateStore(scope, factory).ReadAsync(viewer.StoreSession, CancellationToken.None);
        var after = await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id;", viewer.Id);

        Assert.True(snapshot.Authorized);
        Assert.Equal([friend.Id, publicOwner.Id], snapshot.Entries.Select(entry => entry.Owner.UserId));
        var unit = Assert.Single(snapshot.Entries[0].Supports);
        Assert.Equal((101, 77, 456, 3, 4, 2, true, 123, 45),
            (unit.Unit.UnitId, unit.Unit.Level, unit.Unit.Exp, unit.Unit.PromotionLevel, unit.Unit.UnitRank,
                unit.Unit.SkillMaxStep, unit.Unit.IsViewPromotion, unit.Unit.SynonymMaxHp, unit.Unit.SynonymAttack));
        Assert.Equal([(0, 1, 400010101, 4), (0, 3, TestCatalogLookup.RankPassive(101), 2)],
            unit.Skills.Select(skill => (skill.LearningType, skill.SkillSlot, skill.SkillId, skill.SkillLevel)));
        var equipment = Assert.Single(unit.Equipments);
        Assert.Equal((1, friendGear, 11001, 1, 9, 88, 3),
            (equipment.Slot, equipment.Equipment.AuthId, equipment.Equipment.EquipmentId, equipment.Equipment.Status,
                equipment.Equipment.Level, equipment.Equipment.Exp, equipment.Equipment.ExtendedCount));
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task ReadAsyncHonorsPrivacyBlocksPendingAndPublicRecommendationLimit()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var viewer = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var friend = await PrepareOwnerAsync(scope, factory, protocol, "friend");
        var publicEarly = await PrepareOwnerAsync(scope, factory, protocol, "public-early");
        var privateOwner = await PrepareOwnerAsync(scope, factory, protocol, "private");
        var pendingPublic = await PrepareOwnerAsync(scope, factory, protocol, "pending-public");
        var publicLate = await PrepareOwnerAsync(scope, factory, protocol, "public-late");
        var blockedByViewer = await PrepareOwnerAsync(scope, factory, protocol, "blocked-viewer");
        var blockedByOwner = await PrepareOwnerAsync(scope, factory, protocol, "blocked-owner");
        await SetRelationshipAsync(scope, viewer.Id, friend.Id, isFriend: true);
        await SetProfileAsync(scope, friend.Id, profileSettings: 1);
        await SetProfileAsync(scope, privateOwner.Id, profileSettings: 1);
        await SetRelationshipAsync(scope, viewer.Id, privateOwner.Id, requesterUserId: privateOwner.Id);
        await SetRelationshipAsync(scope, viewer.Id, pendingPublic.Id, requesterUserId: pendingPublic.Id);
        await SetRelationshipAsync(scope, viewer.Id, blockedByViewer.Id, lowBlocked: viewer.Id < blockedByViewer.Id);
        await SetRelationshipAsync(scope, viewer.Id, blockedByOwner.Id, highBlocked: viewer.Id < blockedByOwner.Id);
        await SetLastLoginAsync(scope, publicEarly.Id, "2026-01-01T00:00:00Z");
        await SetLastLoginAsync(scope, pendingPublic.Id, "2026-01-03T00:00:00Z");
        await SetLastLoginAsync(scope, publicLate.Id, "2026-01-02T00:00:00Z");

        var store = CreateStore(scope, factory, new FriendSocialLimits(100, 30, 30, 100, 2));
        var snapshot = await store.ReadAsync(viewer.StoreSession, CancellationToken.None);

        Assert.True(snapshot.Authorized);
        Assert.Equal([friend.Id, pendingPublic.Id, publicLate.Id], snapshot.Entries.Select(entry => entry.Owner.UserId));
        Assert.DoesNotContain(snapshot.Entries, entry => entry.Owner.UserId == privateOwner.Id);
        Assert.DoesNotContain(snapshot.Entries, entry => entry.Owner.UserId == publicEarly.Id);
        Assert.DoesNotContain(snapshot.Entries, entry => entry.Owner.UserId == blockedByViewer.Id);
        Assert.DoesNotContain(snapshot.Entries, entry => entry.Owner.UserId == blockedByOwner.Id);
        Assert.Equal(snapshot.Entries.Count, snapshot.Entries.Select(entry => entry.Owner.UserId).Distinct().Count());
    }

    [Fact]
    public async Task ReadAsyncReflectsSupportUpdateClearAndNewViewerSessionAfterFactoryRebuild()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession viewer;
        SupportTestSession owner;
        int firstGear;
        int secondGear;
        using (var factory = scope.Factory())
        using (var client = factory.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            viewer = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
            owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
            var gears = await scope.SeedAsync(owner.Id);
            firstGear = gears[0];
            secondGear = gears[1];
            var supportStore = factory.Services.GetRequiredService<IMercenarySupportStore>();
            await SaveAsync(supportStore, owner, "initial", new MercenarySupportSelection(1, 101, [new(1, firstGear)]));
            Assert.Equal(101, Assert.Single(Assert.Single(
                (await CreateStore(scope, factory).ReadAsync(viewer.StoreSession, CancellationToken.None)).Entries).Supports).Unit.UnitId);
            await SaveAsync(supportStore, owner, "updated", new MercenarySupportSelection(1, 201, [new(1, secondGear)]));
            var updated = await CreateStore(scope, factory).ReadAsync(viewer.StoreSession, CancellationToken.None);
            Assert.Equal((201, secondGear), (Assert.Single(Assert.Single(updated.Entries).Supports).Unit.UnitId,
                Assert.Single(Assert.Single(updated.Entries).Supports).Equipments.Single().Equipment.AuthId));
            await scope.ExecuteAsync(
                "UPDATE player_equipments SET warehouse_id=1 WHERE user_id=@user_id AND auth_id=@auth_id;",
                owner.Id, secondGear);
            Assert.Empty((await CreateStore(scope, factory).ReadAsync(viewer.StoreSession, CancellationToken.None)).Entries);
            await scope.ExecuteAsync(
                "UPDATE player_equipments SET warehouse_id=NULL WHERE user_id=@user_id AND auth_id=@auth_id;",
                owner.Id, secondGear);
            await SaveAsync(supportStore, owner, "cleared");
            Assert.Empty((await CreateStore(scope, factory).ReadAsync(viewer.StoreSession, CancellationToken.None)).Entries);
            await SaveAsync(supportStore, owner, "restored", new MercenarySupportSelection(1, 101, [new(1, firstGear)]));
        }

        using var rebuiltFactory = scope.Factory();
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var renewedViewer = await MercenarySupportTestScope.LoginAsync(rebuiltProtocol, "/api", viewer.Uuid);
        var rebuiltStore = CreateStore(scope, rebuiltFactory);
        Assert.False((await rebuiltStore.ReadAsync(viewer.StoreSession, CancellationToken.None)).Authorized);
        var refreshed = await rebuiltStore.ReadAsync(renewedViewer.StoreSession, CancellationToken.None);
        Assert.True(refreshed.Authorized);
        Assert.Equal(owner.Id, Assert.Single(refreshed.Entries).Owner.UserId);
    }

    private static PostgresMercenaryDirectoryStore CreateStore(
        MercenarySupportTestScope scope,
        WebApplicationFactory<Program> factory,
        FriendSocialLimits? limits = null) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build(),
            limits ?? FriendSocialLimits.Default,
            factory.Services.GetRequiredService<AlphaPlayableUnitCatalog>());

    private static async Task<SupportTestSession> PrepareOwnerAsync(
        MercenarySupportTestScope scope,
        WebApplicationFactory<Program> factory,
        ProtocolTestClient protocol,
        string operation)
    {
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var gear = (await scope.SeedAsync(owner.Id))[0];
        await SaveAsync(factory.Services.GetRequiredService<IMercenarySupportStore>(), owner, operation,
            new MercenarySupportSelection(1, 101, [new(1, gear)]));
        return owner;
    }

    private static async Task SaveAsync(
        IMercenarySupportStore store,
        SupportTestSession session,
        string operation,
        params MercenarySupportSelection[] selections)
    {
        Assert.True(MercenarySupportPolicy.TryNormalize(selections, out var normalized));
        var result = await store.SaveAsync(new MercenarySupportCommand(
            session.StoreSession, normalized, operation, MercenarySupportPolicy.Fingerprint(normalized), DateTimeOffset.UtcNow),
            rows => MercenarySupportFlowService.BuildResponse(1, rows, saving: true).ToJsonString(), CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Completed, result.Status);
    }

    private static Task SetProfileAsync(MercenarySupportTestScope scope, long userId, int profileSettings) =>
        scope.ExecuteAsync($"INSERT INTO friend_social_settings(user_id,profile_settings,friend_request_settings) " +
            $"VALUES({userId},{profileSettings},0) ON CONFLICT(user_id) DO UPDATE " +
            "SET profile_settings=EXCLUDED.profile_settings;", userId);

    private static Task SetLastLoginAsync(MercenarySupportTestScope scope, long userId, string timestamp) =>
        scope.ExecuteAsync($"UPDATE players SET last_login_at=TIMESTAMPTZ '{timestamp}' WHERE user_id={userId};", userId);

    private static Task SetRelationshipAsync(
        MercenarySupportTestScope scope,
        long firstUserId,
        long secondUserId,
        bool isFriend = false,
        long? requesterUserId = null,
        bool lowBlocked = false,
        bool highBlocked = false)
    {
        var low = Math.Min(firstUserId, secondUserId);
        var high = Math.Max(firstUserId, secondUserId);
        return scope.ExecuteAsync(
            $"INSERT INTO friend_relationships(low_user_id,high_user_id,requester_user_id,is_friend," +
            $"low_user_blocked,high_user_blocked,revision) VALUES({low},{high}," +
            $"{(requesterUserId is null ? "NULL" : requesterUserId.Value.ToString())}," +
            $"{isFriend.ToString().ToUpperInvariant()},{lowBlocked.ToString().ToUpperInvariant()}," +
            $"{highBlocked.ToString().ToUpperInvariant()},'{FriendRelationshipPolicy.Revision}');", firstUserId);
    }
}
