using System.Globalization;
using System.Text.Json;
namespace LostFlag.Server.Storage;

public sealed class LaunchEventLoginBonusCatalog
{
    public const string Revision = "lostflag-launch-event-login-bonuses/v1";
    public IReadOnlyList<LaunchEventLoginBonus> Bonuses { get; }
    private LaunchEventLoginBonusCatalog(IReadOnlyList<LaunchEventLoginBonus> bonuses) => Bonuses=bonuses;
    public static LaunchEventLoginBonusCatalog Load()
    {
        using var stream=typeof(LaunchEventLoginBonusCatalog).Assembly.GetManifestResourceStream("LostFlag.LaunchEventMissions")
            ?? throw new InvalidOperationException("Missing original login-bonus source.");
        using var document=JsonDocument.Parse(stream);
        var bonuses=new List<LaunchEventLoginBonus>();
        foreach(var node in document.RootElement.GetProperty("loginBonusCandidates").EnumerateArray())
        {
            var id=node.GetProperty("loginBonusId").GetInt32();
            if(id is not(1001 or 2001 or 3001 or 4001 or 5001 or 5004))continue;
            var source=node.GetProperty("source").GetProperty("loginBonus");
            var loop=source.GetProperty("is_loop").GetString()=="1";
            var count=int.Parse(source.GetProperty("max_step").GetString()!);
            var rewards=node.GetProperty("rewards").EnumerateArray().OrderBy(n=>n.GetProperty("step").GetInt32())
                .Select(n=>new LaunchMissionReward(n.GetProperty("anyType").GetInt32(),n.GetProperty("anyId").GetInt64(),n.GetProperty("amount").GetInt64())).ToArray();
            if(count!=(id==5004?5:7) || loop!=(id!=5004) || rewards.Length!=count ||
                rewards.Any(a=>a.Amount<=0 || !PresentboxPolicy.IsSupportedReward(a.AnyType,a.AnyId)))
                throw new InvalidOperationException("Invalid original login-bonus rewards.");
            bonuses.Add(new(id,id/1000,loop,rewards,id==5004?TimeSpan.FromDays(20):TimeSpan.Zero));
        }
        if(bonuses.Count!=6)throw new InvalidOperationException("Missing original activity login bonuses.");
        using var followupStream = typeof(LaunchEventLoginBonusCatalog).Assembly
            .GetManifestResourceStream("LostFlag.FollowupLoginEvidence")
            ?? throw new InvalidOperationException("Missing follow-up Master login evidence.");
        using var followupDocument = JsonDocument.Parse(followupStream);
        // Wiki rows are evidence only.  They do not carry Master IDs or a
        // complete reward contract and must never become executable bonuses.
        if (followupDocument.RootElement.TryGetProperty("master_bonuses", out var masterBonuses))
        {
            foreach (var node in masterBonuses.EnumerateArray())
            {
                var rows = node.GetProperty("rewards").EnumerateArray()
                    .Select(reward => (Step: reward.GetProperty("step").GetInt32(),
                        Reward: new LaunchMissionReward(reward.GetProperty("any_type").GetInt32(),
                            reward.GetProperty("any_id").GetInt64(), reward.GetProperty("amount").GetInt64())))
                    .ToArray();
                var maxStep = node.GetProperty("max_step").GetInt32();
                var startOffset = node.GetProperty("starts_after_seconds").GetInt64();
                var endOffset = node.GetProperty("ends_after_seconds").GetInt64();
                var sourceDuration = node.GetProperty("source_duration_seconds").GetInt64();
                var days = rows.GroupBy(row => row.Step).OrderBy(day => day.Key)
                    .Select(day => (IReadOnlyList<LaunchMissionReward>)day.Select(row => row.Reward).ToArray())
                    .ToArray();
                var retrospective = node.GetProperty("login_bonus_id").GetInt32() is 93001 or 93002;
                if (maxStep < 1 || maxStep > (retrospective ? 28 : 14) || startOffset < 0 || endOffset <= startOffset ||
                    sourceDuration <= 0 || days.Length != maxStep || !rows.Select(row => row.Step).Distinct().Order()
                        .SequenceEqual(Enumerable.Range(1, maxStep)) || rows.Any(row => row.Reward.Amount <= 0 ||
                        !PresentboxPolicy.IsSupportedReward(row.Reward.AnyType, row.Reward.AnyId)))
                    throw new InvalidOperationException("Invalid exact Master login-bonus rewards.");
                bonuses.Add(new(node.GetProperty("login_bonus_id").GetInt32(),
                    node.GetProperty("event_group_id").GetInt32(), node.GetProperty("is_loop").GetBoolean(),
                    rows.Select(row => row.Reward).ToArray(),
                    TimeSpan.FromSeconds(startOffset), TimeSpan.FromSeconds(endOffset), days, maxStep, sourceDuration,
                    ParsePeriod(node.GetProperty("period_start_time").GetString()!),
                    ParsePeriod(node.GetProperty("period_end_time").GetString()!).AddSeconds(1)));
            }
        }
        else throw new InvalidOperationException("Missing exact follow-up Master login bonuses.");
        if (bonuses.Select(bonus => bonus.Id).Distinct().Count() != bonuses.Count)
            throw new InvalidOperationException("Duplicate original login bonus IDs.");
        return new(bonuses.AsReadOnly());
    }

    private static DateTimeOffset ParsePeriod(string value) => DateTimeOffset.ParseExact(value,
        "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
public sealed record LaunchEventLoginBonus(int Id,int EventGroupId,bool Loop,IReadOnlyList<LaunchMissionReward> Rewards,
    TimeSpan StartsAfter, TimeSpan EndsAfter = default,
    IReadOnlyList<IReadOnlyList<LaunchMissionReward>>? rewardDays = null, int maxStep = 0,
    long sourceDurationSeconds = 0, DateTimeOffset? SourceStartsAt = null, DateTimeOffset? SourceEndsAt = null)
{
    public IReadOnlyList<IReadOnlyList<LaunchMissionReward>> RewardDays { get; } =
        rewardDays ?? Rewards.Select(reward => (IReadOnlyList<LaunchMissionReward>)new[] { reward }).ToArray();
    public int StepCount => maxStep > 0 ? maxStep : RewardDays.Count;

    public TimeSpan StartsAfterFor(EventReleaseDeployment deployment)
    {
        if (Id == 93003) return deployment.EndsAtUtc - deployment.StartsAtUtc;
        if (SourceStartsAt is not null)
            return TryMapSourcePeriod(deployment, out var start, out _)
                ? start - deployment.StartsAtUtc : deployment.EndsAtUtc - deployment.StartsAtUtc;
        var delay = ScaleOffset(deployment, StartsAfter);
        if (!Loop && EndsAfter == TimeSpan.Zero)
        {
            var latest = deployment.EndsAtUtc - deployment.StartsAtUtc - TimeSpan.FromDays(StepCount);
            delay = delay > latest ? (latest > TimeSpan.Zero ? latest : TimeSpan.Zero) : delay;
        }
        return delay;
    }

    public bool IsAvailableAt(EventReleaseDeployment deployment, DateTimeOffset now)
    {
        if (Id == 93003)
            return deployment.EventGroupId == 93 && deployment.RetiredAtUtc is null &&
                now >= deployment.EndsAtUtc && now < deployment.EndsAtUtc.AddDays(11);
        if (SourceStartsAt is not null)
            return deployment.IsCurrentAt(now) && TryMapSourcePeriod(deployment, out var start, out var end) &&
                now >= start && now < end;
        if (now < deployment.StartsAtUtc + StartsAfterFor(deployment) || !deployment.IsCurrentAt(now)) return false;
        if (EndsAfter <= TimeSpan.Zero) return true;
        return now < deployment.StartsAtUtc + ScaleOffset(deployment, EndsAfter);
    }

    private bool TryMapSourcePeriod(EventReleaseDeployment deployment, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        if (LaunchEventMissionCatalog.ResolveMissionFamily(deployment.EventGroupId) != EventGroupId ||
            SourceStartsAt is not { } sourceStart || SourceEndsAt is not { } sourceEnd ||
            EventActivityProfileCatalog.Default.GetRequired(deployment.EventGroupId).NativeBonus is not { } native)
            return false;
        var rootStart = DateTimeOffset.ParseExact(native.SourceStartsAt, "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
        var rootEnd = DateTimeOffset.ParseExact(native.SourceEndsAt, "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).AddSeconds(1);
        var clippedStart = sourceStart > rootStart ? sourceStart : rootStart;
        var clippedEnd = sourceEnd < rootEnd ? sourceEnd : rootEnd;
        if (clippedEnd <= clippedStart) return false;
        var duration = deployment.EndsAtUtc - deployment.StartsAtUtc;
        DateTimeOffset Map(DateTimeOffset value) => deployment.StartsAtUtc + TimeSpan.FromTicks(
            (long)((value - rootStart).Ticks * (decimal)duration.Ticks / (rootEnd - rootStart).Ticks));
        start = Map(clippedStart);
        end = Map(clippedEnd);
        return true;
    }

    private TimeSpan ScaleOffset(EventReleaseDeployment deployment, TimeSpan offset)
    {
        if (sourceDurationSeconds <= 0)
            return EventActivityProfileCatalog.Default.GetRequired(EventGroupId).ScaleDelay(deployment, offset);
        var duration = deployment.EndsAtUtc - deployment.StartsAtUtc;
        if (EventGroupId <= 5 && duration.TotalSeconds >= sourceDurationSeconds) return offset;
        return TimeSpan.FromTicks((long)(offset.Ticks * (decimal)duration.Ticks /
            TimeSpan.FromSeconds(sourceDurationSeconds).Ticks));
    }
}
