using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresHakuExperienceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FrozenHakuPartyCreditsDoubleExperienceOnceAndReplaysAfterRebuild(bool guest)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await scope.SeedAsync(session.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,8901,3);", session.Id);
        await scope.ExecuteAsync("INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES(@user_id,8901,0,2,100890101,1);", session.Id);
        var player = (await factory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(session.Id, CancellationToken.None))!;
        var deck = new List<BattleDeckPositionSnapshot> { new(1, 101), new(2, 8901) };
        if (guest)
        {
            var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api0000");
            await scope.SeedAsync(owner.Id);
            await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,8901,3);", owner.Id);
            await scope.ExecuteAsync("INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES(@user_id,8901,0,2,100890101,1);", owner.Id);
            var selections = new MercenarySupportSelection[] { new(1, 8901, []) };
            var supportStore = factory.Services.GetRequiredService<IMercenarySupportStore>();
            var support = await supportStore.SaveAsync(new(owner.StoreSession, selections,
                "haku-support", MercenarySupportPolicy.Fingerprint(selections), DateTimeOffset.UtcNow),
                _ => "{}", CancellationToken.None);
            Assert.Equal(MercenarySupportStatus.Completed, support.Status);
            var frozen = Assert.Single((await supportStore.ReadAsync(owner.StoreSession, CancellationToken.None))!);
            deck[1] = new(2, 8901)
            {
                Mercenary = new(owner.Id, frozen.MercenaryId, frozen.AuthId,
                    PostgresMercenaryBorrowSnapshotLoader.Revision)
            };
        }
        var store = factory.Services.GetRequiredService<PostgresBattleSettlementStore>();
        var now = DateTimeOffset.UtcNow;
        var start = await store.StartAsync(session.Id, session.SessionId, FirstNormalStageSettlementPolicy.StageId,
            deck, "haku-start", now, CancellationToken.None,
            growthRevision: BattleGrowthCatalog.RevisionId, playerSnapshot: player);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        Task<PersistentBattleFinishResult> Finish(PostgresBattleSettlementStore target) => target.FinishAsync(
            session.Id, session.SessionId, start.TicketId!.Value, "haku-finish", 1, now.AddSeconds(30),
            outcome => JsonSerializer.Serialize(outcome.GrowthSettlement), CancellationToken.None, player);
        var results = await Task.WhenAll(Finish(store), Finish(store));
        Assert.Single(results, result => result.Status == PersistentBattleFinishStatus.Completed);
        Assert.Single(results, result => result.Status == PersistentBattleFinishStatus.Replayed);
        Assert.Equal(1048, await scope.ScalarAsync("SELECT user_exp FROM players WHERE user_id=@user_id;", session.Id));
        Assert.Equal(47, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", session.Id));
        Assert.Equal(guest ? 0 : 47, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=8901;", session.Id));
        using var rebuilt = scope.Factory();
        var replay = await Finish(rebuilt.Services.GetRequiredService<PostgresBattleSettlementStore>());
        Assert.Equal(PersistentBattleFinishStatus.Replayed, replay.Status);
        Assert.Equal(results[0].StoredResponseJson, replay.StoredResponseJson);
        var growth = JsonSerializer.Deserialize<BattleGrowthSettlement>(replay.StoredResponseJson!)!;
        Assert.Equal(24, growth.BoostUserExperience);
        Assert.Equal(24, growth.BoostUnitExperience);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM battle_player_growth_ledger WHERE user_id=@user_id;", session.Id));
    }
}
