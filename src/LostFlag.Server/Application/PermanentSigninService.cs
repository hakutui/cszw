using System.Security.Cryptography;
using System.Text.Json;
using LostFlag.Server.Storage;
using Npgsql;
namespace LostFlag.Server.Application;

public sealed record SigninReward(int Type,long Id,long Amount);
public sealed record SigninDay(int Step,int[] Messages,SigninReward[] Rewards);
public sealed record SigninEvent(int Id,string Title,SigninDay[] Days);
public sealed class PermanentSigninCatalog
{
    private readonly (int EventId,SigninDay Day)[] slots;
    private PermanentSigninCatalog(SigninEvent[] events) => slots=events.SelectMany(e=>e.Days.Select(d=>(e.Id,d))).ToArray();
    public static PermanentSigninCatalog Load(string path)
    {
        var raw=File.ReadAllBytes(path);
        if(Convert.ToHexString(SHA256.HashData(raw))!="4F8D43440C5FDBB2224F84084FE3AD9084D49A1CB3941166E051FF058C8316A9") throw new InvalidDataException("Wrong permanent signin v1 schedule");
        var events=JsonSerializer.Deserialize<SigninEvent[]>(raw)!;
        if(events.Select(e=>e.Id).Distinct().Count()!=events.Length || events.Any(e=>e.Days.Where((d,i)=>d.Step!=i+1 || d.Rewards.Length==0 || d.Rewards.Any(r=>r.Amount<=0 || !PresentboxPolicy.IsSupportedReward(r.Type,r.Id) || (r.Type==2102 && r.Amount!=1))).Any())) throw new InvalidDataException("Invalid permanent signin reward/day");
        return new(events);
    }
    public (int EventId,SigninDay Day) At(long previouslyGranted) => slots[checked((int)(previouslyGranted%slots.Length))];
    public static bool IsDue(DateOnly? last,DateOnly current) => last is null || current>last.Value;
}
public sealed class PermanentSigninService(IConfiguration config,TimeProvider clock)
{
    private readonly Lazy<PermanentSigninCatalog?> schedule=new(()=>config.GetValue<bool>("PermanentSignin:Enabled") ? PermanentSigninCatalog.Load(config["PermanentSignin:CatalogPath"] ?? throw new InvalidDataException("PermanentSignin:CatalogPath required")) : null);
    // Private presentation IDs keep legacy and premium login master rows intact.
    public const int NativeIdOffset = 1000000;
    internal static System.Text.Json.Nodes.JsonObject NativeReceipt(int eventId,int step)
    {
        var steps=new System.Text.Json.Nodes.JsonArray();
        for(int n=1;n<=step;n++) steps.Add(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return new(){["login_bonus_id"]=(NativeIdOffset+eventId).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["step"]=step.ToString(System.Globalization.CultureInfo.InvariantCulture),["received_steps"]=steps,["enable_period"]="0"};
    }
    public async Task<System.Text.Json.Nodes.JsonArray> TakeHomePresentationAsync(long user,CancellationToken ct)
    {
        var result=new System.Text.Json.Nodes.JsonArray();
        if(schedule.Value is null)return result;
        await using var c=new NpgsqlConnection(config.GetConnectionString("LostFlag"));await c.OpenAsync(ct);
        await using var t=await c.BeginTransactionAsync(ct);await PostgresPlayerAssetLock.AcquireAsync(c,t,user,ct);
        var day=GameBusinessCalendar.GetBusinessDate(clock.GetUtcNow());
        await using var cmd=new NpgsqlCommand("UPDATE permanent_signin_v1 SET shown_total=total WHERE user_id=@u AND last_day=@d AND shown_total<total RETURNING event_id,step",c,t);
        cmd.Parameters.AddWithValue("u",user);cmd.Parameters.AddWithValue("d",day);
        await using(var reader=await cmd.ExecuteReaderAsync(ct))if(await reader.ReadAsync(ct))result.Add(NativeReceipt(reader.GetInt32(0),reader.GetInt32(1)));
        await t.CommitAsync(ct);return result;
    }
    public async Task DeliverAsync(long user,CancellationToken ct)
    {
        if(schedule.Value is not {} catalog)return;
        await using var c=new NpgsqlConnection(config.GetConnectionString("LostFlag"));await c.OpenAsync(ct);
        await using var t=await c.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(c,t,user,ct);
        var now=clock.GetUtcNow();var day=GameBusinessCalendar.GetBusinessDate(now);long total=0;DateOnly? last=null;
        await using(var read=new NpgsqlCommand("SELECT total,last_day FROM permanent_signin_v1 WHERE user_id=@u",c,t)){
            read.Parameters.AddWithValue("u",user);await using var rd=await read.ExecuteReaderAsync(ct);
            if(await rd.ReadAsync(ct)){total=rd.GetInt64(0);last=rd.GetFieldValue<DateOnly>(1);}
        }
        if(!PermanentSigninCatalog.IsDue(last,day)){await t.CommitAsync(ct);return;}
        var (id,d)=catalog.At(total);
        for(int i=0;i<d.Rewards.Length;i++){
            var r=d.Rewards[i];var item=await PostgresPresentboxStore.DeliverInTransactionAsync(c,t,new PresentboxDeliveryCommand(user,$"permanent-signin:v1:{day:yyyyMMdd}:{i}","permanent_signin",id,r.Type,r.Id,r.Amount,$"每日签到 · 第{d.Step}天",now,null,null),ct);
            if(item.Status!=PresentboxDeliveryStatus.Created || item.Item is null)throw new InvalidOperationException("Inconsistent permanent signin delivery");
        }
        await using var save=new NpgsqlCommand("INSERT INTO permanent_signin_v1(user_id,last_day,total,event_id,step) VALUES(@u,@d,@n,@id,@s) ON CONFLICT(user_id) DO UPDATE SET last_day=EXCLUDED.last_day,total=EXCLUDED.total,event_id=EXCLUDED.event_id,step=EXCLUDED.step",c,t);
        save.Parameters.AddWithValue("u",user);save.Parameters.AddWithValue("d",day);save.Parameters.AddWithValue("n",checked(total+1));save.Parameters.AddWithValue("id",id);save.Parameters.AddWithValue("s",d.Step);
        await save.ExecuteNonQueryAsync(ct);await t.CommitAsync(ct);
    }
}
