using Npgsql;
namespace LostFlag.Server.Storage;

public sealed class PostgresLaunchEventLoginBonusStore(IConfiguration configuration,LaunchEventLoginBonusCatalog catalog,
    TimeProvider? timeProvider=null)
{
    private readonly string connectionString=configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("PostgreSQL connection required.");
    private readonly TimeProvider clock=timeProvider??TimeProvider.System;
    public async Task<int> DeliverAsync(long userId,EventReleaseDeployment deployment,DateTimeOffset now,DateOnly day,CancellationToken ct,
        Guid? contentReleaseRevisionId=null)
        => await DeliverCoreAsync(userId,deployment,now,day,ct,contentReleaseRevisionId,false);

    internal Task<int> DeliverRetrospectiveClosingAsync(long userId,EventReleaseDeployment deployment,DateTimeOffset now,CancellationToken ct)
        => DeliverCoreAsync(userId,deployment,now,LaunchEventMissionCatalog.BusinessDate(now),ct,null,true);

    private async Task<int> DeliverCoreAsync(long userId,EventReleaseDeployment deployment,DateTimeOffset now,DateOnly day,CancellationToken ct,
        Guid? contentReleaseRevisionId,bool closing)
    {
        await using var c=new NpgsqlConnection(connectionString);await c.OpenAsync(ct);
        await using var t=await c.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(c,t,userId,ct);
        DateTimeOffset? authorizedAt;
        if (closing)
        {
            var execution=await PostgresEventRewardExecution.AuthorizeRetrospectiveClosingAsync(c,t,deployment,
                catalog.Bonuses.Single(b=>b.Id==93003),clock,ct);
            authorizedAt=execution?.At;
            if (execution is { } actual) deployment=actual.Deployment;
        }
        else authorizedAt=await PostgresEventRewardExecution.AuthorizeAsync(c,t,deployment.DeploymentId,
                deployment.RevisionId,deployment.EventGroupId,contentReleaseRevisionId,clock,ct);
        if(authorizedAt is not { } executionNow){await t.CommitAsync(ct);return 0;}
        now=executionNow;day=LaunchEventMissionCatalog.BusinessDate(now);
        var bonuses=catalog.Bonuses.Where(b=>b.EventGroupId==LaunchEventMissionCatalog.ResolveMissionFamily(deployment.EventGroupId) &&
            b.IsAvailableAt(deployment, now) && (closing ? b.Id==93003 : b.Id!=93003)).ToArray();
        var delivered=0;
        foreach(var bonus in bonuses)
        {
            int count;DateOnly? last;
            await using(var read=new NpgsqlCommand("SELECT count(DISTINCT business_date)::integer,max(business_date) FROM launch_event_login_deliveries WHERE user_id=@user AND login_bonus_id=@bonus;",c,t))
            {
                read.Parameters.AddWithValue("user",userId);read.Parameters.AddWithValue("bonus",bonus.Id);
                await using var reader=await read.ExecuteReaderAsync(ct);await reader.ReadAsync(ct);
                count=reader.GetInt32(0);last=reader.IsDBNull(1)?null:reader.GetFieldValue<DateOnly>(1);
            }
            if(last>=day || !bonus.Loop && count>=bonus.StepCount)continue;
            var step=count%bonus.StepCount+1;
            var bundle=bonus.RewardDays[step-1];
            for (var rewardIndex=0; rewardIndex<bundle.Count; rewardIndex++)
            {
                var reward=bundle[rewardIndex];
                var inbox=await PostgresPresentboxStore.DeliverInTransactionAsync(c,t,new PresentboxDeliveryCommand(userId,
                    rewardIndex==0?$"event-login:{bonus.Id}:{day:yyyyMMdd}":$"event-login:{bonus.Id}:{day:yyyyMMdd}:{rewardIndex}","event_login_bonus",bonus.Id,reward.AnyType,reward.AnyId,reward.Amount,
                    bonus.Id==5004?"柚叶育成应援登录奖励":"活动特别登录奖励",now,null,null),ct);
                if(inbox.Status!=PresentboxDeliveryStatus.Created || inbox.Item is null)
                    throw new InvalidOperationException("Login-bonus inbox record exists without its atomic delivery record.");
                await using var insert=new NpgsqlCommand("INSERT INTO launch_event_login_deliveries(user_id,login_bonus_id,business_date,step,delivery_count,reward_index,slot_id,deployment_id,catalog_revision,delivered_at) VALUES(@user,@bonus,@day,@step,@count,@rewardIndex,@slot,@deployment,@revision,@now);",c,t);
                insert.Parameters.AddWithValue("user",userId);insert.Parameters.AddWithValue("bonus",bonus.Id);insert.Parameters.AddWithValue("day",day);
                insert.Parameters.AddWithValue("step",step);insert.Parameters.AddWithValue("count",count+1);insert.Parameters.AddWithValue("rewardIndex",rewardIndex);insert.Parameters.AddWithValue("slot",inbox.Item.SlotId);
                insert.Parameters.AddWithValue("deployment",deployment.DeploymentId);insert.Parameters.AddWithValue("revision",LaunchEventLoginBonusCatalog.Revision);insert.Parameters.AddWithValue("now",now);
                await insert.ExecuteNonQueryAsync(ct);delivered++;
            }
        }
        await t.CommitAsync(ct);return delivered;
    }
}
