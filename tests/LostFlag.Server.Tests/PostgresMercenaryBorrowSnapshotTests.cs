using System.Data;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresMercenaryBorrowSnapshotTests
{
    [Fact]
    public async Task LoadAsyncReturnsCurrentPersistedSupportWithoutBorrowerWrites()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var gear = (await scope.SeedAsync(owner.Id))[0];
        var support = await SaveAndReadAsync(factory.Services, owner, "current", new(1, 101, [new(1, gear)]));
        await scope.ExecuteAsync(
            "UPDATE player_units SET level=77,exp=456,promotion_level=3,skill_max_step=2," +
            "is_view_promotion=TRUE,synonym_max_hp=123,synonym_attack=45 WHERE user_id=@user_id AND unit_id=101;",
            owner.Id);
        await scope.ExecuteAsync(
            "UPDATE player_equipments SET status=1,level=9,exp=88,extended_count=3 " +
            "WHERE user_id=@user_id AND auth_id=@auth_id;", owner.Id, gear);
        await scope.ExecuteAsync(
            "INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) " +
            "VALUES(@user_id,101,0,1,400010101,4) ON CONFLICT(user_id,unit_id,learning_type,skill_slot) " +
            "DO UPDATE SET skill_level=EXCLUDED.skill_level;", owner.Id);
        var before = await BorrowerCountsAsync(scope, borrower.Id);

        var snapshot = Assert.IsType<MercenaryUnitSnapshot>(await LoadAsync(
            scope, factory.Services, borrower.Id, Identity(owner, support), 101, CancellationToken.None));

        var unit = snapshot.Unit;
        Assert.Equal((101, 77, 456, 3, 4, 2, true, 123, 45),
            (unit.UnitId, unit.Level, unit.Exp, unit.PromotionLevel, unit.UnitRank, unit.SkillMaxStep,
                unit.IsViewPromotion, unit.SynonymMaxHp, unit.SynonymAttack));
        Assert.Equal([(0, 1, 400010101, 4)], snapshot.Skills.Select(skill =>
            (skill.LearningType, skill.SkillSlot, skill.SkillId, skill.SkillLevel)));
        var equipment = Assert.Single(snapshot.Equipments);
        Assert.Equal((1, gear, 11001, 1, 9, 88, 3), (equipment.Slot, equipment.Equipment.AuthId,
            equipment.Equipment.EquipmentId, equipment.Equipment.Status, equipment.Equipment.Level,
            equipment.Equipment.Exp, equipment.Equipment.ExtendedCount));
        Assert.Equal(before, await BorrowerCountsAsync(scope, borrower.Id));
    }

    [Fact]
    public async Task LoadAsyncRejectsMismatchedIdentityThenTracksCurrentAuthReplacementAndClear()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var gears = await scope.SeedAsync(owner.Id);
        var original = await SaveAndReadAsync(factory.Services, owner, "original", new(1, 101, [new(1, gears[0])]));
        var identity = Identity(owner, original);

        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, identity with { OwnerUserId = borrower.Id }, 101, CancellationToken.None));
        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, identity with { MercenaryId = 2 }, 101, CancellationToken.None));
        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, identity with { RuleRevision = "old" }, 101, CancellationToken.None));
        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, identity, 201, CancellationToken.None));

        var replacement = await SaveAndReadAsync(factory.Services, owner, "replacement", new(1, 201, [new(1, gears[1])]));
        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, identity, 101, CancellationToken.None));
        Assert.Equal(201, Assert.IsType<MercenaryUnitSnapshot>(await LoadAsync(scope, factory.Services, borrower.Id, Identity(owner, replacement), 201,
            CancellationToken.None)).Unit.UnitId);

        await SaveAsync(factory.Services, owner, "clear");
        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, Identity(owner, replacement), 201, CancellationToken.None));
    }

    [Fact]
    public async Task LoadAsyncHonorsPrivateFriendsAndBothBlacklistDirections()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var gear = (await scope.SeedAsync(owner.Id))[0];
        var support = await SaveAndReadAsync(factory.Services, owner, "visible", new(1, 101, [new(1, gear)]));
        var identity = Identity(owner, support);

        await SetProfileAsync(scope, owner.Id, 1);
        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, identity, 101, CancellationToken.None));
        await SetRelationshipAsync(scope, borrower.Id, owner.Id, isFriend: true);
        Assert.NotNull(await LoadAsync(scope, factory.Services, borrower.Id, identity, 101, CancellationToken.None));
        await SetRelationshipAsync(scope, borrower.Id, owner.Id, isFriend: false, blockedUserId: borrower.Id);
        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, identity, 101, CancellationToken.None));
        await SetRelationshipAsync(scope, borrower.Id, owner.Id, isFriend: false, blockedUserId: owner.Id);
        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, identity, 101, CancellationToken.None));
    }

    [Fact]
    public async Task LoadAsyncRejectsWarehouseConsumedAndRankSlotInvalidSupport()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var gears = await scope.SeedAsync(owner.Id);
        var support = await SaveAndReadAsync(factory.Services, owner, "two-gear", new(1, 101, [new(1, gears[0]), new(2, gears[1])]));
        var identity = Identity(owner, support);

        await scope.ExecuteAsync("UPDATE player_equipments SET warehouse_id=1 WHERE user_id=@user_id AND auth_id=@auth_id;", owner.Id, gears[0]);
        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, identity, 101, CancellationToken.None));
        await scope.ExecuteAsync("UPDATE player_equipments SET warehouse_id=NULL WHERE user_id=@user_id AND auth_id=@auth_id;", owner.Id, gears[0]);
        await scope.ExecuteAsync("UPDATE player_units SET unit_rank=1 WHERE user_id=@user_id AND unit_id=101;", owner.Id);
        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, identity, 101, CancellationToken.None));
        await scope.ExecuteAsync("UPDATE player_units SET unit_rank=4 WHERE user_id=@user_id AND unit_id=101;", owner.Id);

        // Deliberately reconstruct a stale reference in this disposable fixture. Consume the material
        // through the actual enhancement transaction so its consumption pair/order FKs remain valid.
        await scope.ExecuteAsync("DELETE FROM player_mercenary_support_equipments WHERE user_id=@user_id " +
            "AND mercenary_id=1 AND slot=1;", owner.Id);
        var enhancement = await protocol.PostEncryptedAsync("/api/equipment/enhance", owner.Key,
            new JsonObject
            {
                ["user_id"] = owner.Id, ["base_auth_id"] = gears[2],
                ["material_auth_ids"] = new JsonArray(gears[0]), ["growth_equipment_info"] = new JsonArray()
            }, owner.UserId, owner.Token, owner.SessionId, operationId: "borrow-fixture-consumption");
        Assert.Equal(HttpStatusCode.OK, enhancement.StatusCode);
        await scope.ExecuteAsync("INSERT INTO player_mercenary_support_equipments" +
            "(user_id,mercenary_id,slot,equipment_auth_id) VALUES(@user_id,1,1,@auth_id);", owner.Id, gears[0]);
        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, identity, 101, CancellationToken.None));
    }

    [Fact]
    public async Task OrderedLocksAvoidOppositeDirectionDeadlockAndBlockOwnerSupportMutation()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var gears = await scope.SeedAsync(owner.Id);
        var original = await SaveAndReadAsync(factory.Services, owner, "original", new(1, 101, [new(1, gears[0])]));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await Task.WhenAll(
            AcquireAndHoldAsync(scope.ConnectionString, borrower.Id, owner.Id, timeout.Token),
            AcquireAndHoldAsync(scope.ConnectionString, owner.Id, borrower.Id, timeout.Token));

        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync(timeout.Token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, timeout.Token);
        await PostgresMercenaryBorrowSnapshotLoader.AcquirePlayerLocksAsync(
            connection, transaction, borrower.Id, owner.Id, timeout.Token);
        Assert.NotNull(await PostgresMercenaryBorrowSnapshotLoader.LoadAsync(
            connection, transaction, borrower.Id, Identity(owner, original), 101,
            factory.Services.GetRequiredService<AlphaPlayableUnitCatalog>(), timeout.Token));

        var mutation = SaveAndReadAsync(factory.Services, owner, "blocked-update", new(1, 201, [new(1, gears[1])]));
        Assert.NotSame(mutation, await Task.WhenAny(mutation, Task.Delay(TimeSpan.FromMilliseconds(150), timeout.Token)));
        await transaction.CommitAsync(timeout.Token);
        var replacement = await mutation;
        Assert.Null(await LoadAsync(scope, factory.Services, borrower.Id, Identity(owner, original), 101, timeout.Token));
        Assert.Equal(201, Assert.IsType<MercenaryUnitSnapshot>(await LoadAsync(scope, factory.Services, borrower.Id, Identity(owner, replacement), 201,
            timeout.Token)).Unit.UnitId);
    }

    private static BattleMercenaryIdentitySnapshot Identity(SupportTestSession owner, MercenarySupportRecord support) =>
        new(owner.Id, support.MercenaryId, support.AuthId, PostgresMercenaryBorrowSnapshotLoader.Revision);

    private static async Task<MercenarySupportRecord> SaveAndReadAsync(
        IServiceProvider services, SupportTestSession owner, string operation, MercenarySupportSelection selection)
    {
        await SaveAsync(services, owner, operation, selection);
        return Assert.Single((await services.GetRequiredService<IMercenarySupportStore>()
            .ReadAsync(owner.StoreSession, CancellationToken.None))!);
    }

    private static async Task SaveAsync(
        IServiceProvider services, SupportTestSession owner, string operation, params MercenarySupportSelection[] selections)
    {
        Assert.True(MercenarySupportPolicy.TryNormalize(selections, out var normalized));
        var store = services.GetRequiredService<IMercenarySupportStore>();
        var result = await store.SaveAsync(new MercenarySupportCommand(
            owner.StoreSession, normalized, operation, MercenarySupportPolicy.Fingerprint(normalized), DateTimeOffset.UtcNow),
            rows => MercenarySupportFlowService.BuildResponse(owner.Id, rows, saving: true).ToJsonString(), CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Completed, result.Status);
    }

    private static async Task<MercenaryUnitSnapshot?> LoadAsync(
        MercenarySupportTestScope scope, IServiceProvider services, long borrowerUserId,
        BattleMercenaryIdentitySnapshot identity, int expectedUnitId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (borrowerUserId != identity.OwnerUserId)
        {
            await PostgresMercenaryBorrowSnapshotLoader.AcquirePlayerLocksAsync(
                connection, transaction, borrowerUserId, identity.OwnerUserId, cancellationToken);
        }
        var result = await PostgresMercenaryBorrowSnapshotLoader.LoadAsync(
            connection, transaction, borrowerUserId, identity, expectedUnitId,
            services.GetRequiredService<AlphaPlayableUnitCatalog>(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task AcquireAndHoldAsync(
        string connectionString, long borrowerUserId, long ownerUserId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await PostgresMercenaryBorrowSnapshotLoader.AcquirePlayerLocksAsync(
            connection, transaction, borrowerUserId, ownerUserId, cancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<(long Units, long Equipment, long Ledger)> BorrowerCountsAsync(
        MercenarySupportTestScope scope, long borrowerUserId) =>
        (await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id;", borrowerUserId),
         await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id;", borrowerUserId),
         await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", borrowerUserId));

    private static Task SetProfileAsync(MercenarySupportTestScope scope, long userId, int profileSettings) =>
        scope.ExecuteAsync("INSERT INTO friend_social_settings(user_id,profile_settings,friend_request_settings) " +
            "VALUES(@user_id," + profileSettings + ",0) ON CONFLICT(user_id) DO UPDATE " +
            "SET profile_settings=EXCLUDED.profile_settings;", userId);

    private static Task SetRelationshipAsync(
        MercenarySupportTestScope scope, long borrowerUserId, long ownerUserId, bool isFriend, long? blockedUserId = null)
    {
        var low = Math.Min(borrowerUserId, ownerUserId);
        var high = Math.Max(borrowerUserId, ownerUserId);
        var lowBlocked = blockedUserId == low;
        var highBlocked = blockedUserId == high;
        return scope.ExecuteAsync(
            $"INSERT INTO friend_relationships(low_user_id,high_user_id,requester_user_id,is_friend," +
            $"low_user_blocked,high_user_blocked,revision) VALUES({low},{high},NULL," +
            $"{isFriend.ToString().ToUpperInvariant()},{lowBlocked.ToString().ToUpperInvariant()}," +
            $"{highBlocked.ToString().ToUpperInvariant()},'{FriendRelationshipPolicy.Revision}') " +
            "ON CONFLICT(low_user_id,high_user_id) DO UPDATE SET requester_user_id=EXCLUDED.requester_user_id," +
            "is_friend=EXCLUDED.is_friend,low_user_blocked=EXCLUDED.low_user_blocked," +
            "high_user_blocked=EXCLUDED.high_user_blocked,revision=EXCLUDED.revision;", borrowerUserId);
    }
}
