using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresTrainingStoreTests
{
    [Theory]
    [InlineData(18002, 101800201)]
    [InlineData(8906, 100890601)]
    [InlineData(23501, 102350101)]
    public async Task AdditionalSkillFreezesTrainingRewardAndSkipReplayCreditsOnlyOnce(int unit, int skill)
    {
        await using var scope = await PostgresScope.CreateAsync();
        var user = await scope.CreatePlayerAsync("training-extra-" + unit);
        await ExecuteAsync(scope.ScopedConnectionString,
            $"INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step) VALUES({user},{unit},5,3); INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES({user},{unit},0,2,{skill},1);");
        var store = new PostgresTrainingStore(scope.Configuration, scope.Assets);
        var start = StartCommand(user,"training-session",Now,"extra-start",null) with
            { Deck = [new TrainingDeckPosition(1,unit)] };
        await store.StartAsync(start,default);
        var frozen = JsonNode.Parse(await scope.ScalarTextAsync($"SELECT reward_snapshot_json::text FROM training_tickets WHERE user_id={user};"))!;
        Assert.Single(frozen["AdditionalSkillRewards"]!.AsArray());
        await ExecuteAsync(scope.ScopedConnectionString,$"DELETE FROM player_unit_skills WHERE user_id={user};");
        var finish = FinishCommand(user,"training-session",Now.AddMinutes(1),"extra-finish","extra-finish") with
        {
            ResponseFactory = outcome => new JsonObject
            {
                ["extra"] = TrainingContentCatalog.BuildRewardLines(outcome.Stage,1,0,false).Count(r => r.RewardType==70)
            }.ToJsonString()
        };
        var first = await store.FinishAsync(finish,default);
        Assert.Equal(1,JsonNode.Parse(first.ResponseJson)!["extra"]!.GetValue<int>());
        var ledger = await scope.ScalarInt64Async($"SELECT COUNT(*) FROM training_reward_ledger WHERE user_id={user};");
        Assert.Equal(first.ResponseJson,(await new PostgresTrainingStore(scope.Configuration,scope.Assets).FinishAsync(finish,default)).ResponseJson);
        Assert.Equal(ledger,await scope.ScalarInt64Async($"SELECT COUNT(*) FROM training_reward_ledger WHERE user_id={user};"));
        await ExecuteAsync(scope.ScopedConnectionString,$"INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES({user},{unit},0,2,{skill},1);");
        var skip = SkipCommand(user,Now.AddMinutes(2),"extra-skip","extra-skip",null) with
        {
            SkipCount=2,
            ResponseFactory=outcome=>new JsonObject
            {
                ["extra"]=TrainingContentCatalog.BuildRewardLines(outcome.Stage,2,0,false).Count(r=>r.RewardType==70)
            }.ToJsonString()
        };
        var skipped=await store.SkipAsync(skip,default);
        Assert.Equal(2,JsonNode.Parse(skipped.ResponseJson)!["extra"]!.GetValue<int>());
        ledger=await scope.ScalarInt64Async($"SELECT COUNT(*) FROM training_reward_ledger WHERE user_id={user};");
        Assert.Equal(skipped.ResponseJson,(await new PostgresTrainingStore(scope.Configuration,scope.Assets).SkipAsync(skip,default)).ResponseJson);
        Assert.Equal(ledger,await scope.ScalarInt64Async($"SELECT COUNT(*) FROM training_reward_ledger WHERE user_id={user};"));
    }

    [Fact]
    public void AdditionalSkillTrainingOrdinaryPoolPreservesMissionsAndPracticeHasNoDrops()
    {
        foreach(var stage in TrainingContentCatalog.Stages)
        {
            var baseline=TrainingContentCatalog.BuildRewardLines(stage,2,7,true);
            var frozen=TrainingAdditionalRewardPolicy.Freeze(stage,true,2,_=>0);
            var lines=TrainingContentCatalog.BuildRewardLines(frozen,2,7,true);
            Assert.Equal(baseline,lines.Where(r=>r.RewardType!=70));
            Assert.Equal(stage.IsPractice?0:2,lines.Count(r=>r.RewardType==70));
            Assert.Equal(stage,TrainingAdditionalRewardPolicy.Freeze(stage,false,2));
        }
    }
}
