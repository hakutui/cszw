using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

// Site rules, not a claim to have recovered the original server's thresholds.
// The draw transaction freezes results; each player materializes their own gifts
// under their asset lock, preserving the existing lock order and claim ledger.
internal sealed class TotalWarJackpotService(
    IConfiguration configuration, RecoveredTotalWarCatalog catalog, TimeProvider clock)
{
    private const string Section = "TotalWarJackpot:";
    internal const int OwnWin = 10, FriendWin = 20, Lose = 30;
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private readonly string connectionString = configuration.GetConnectionString("LostFlag") ?? "";
    private readonly DateTimeOffset enabledAt = configuration.GetValue<DateTimeOffset?>(Section + "StartsAtUtc") ?? clock.GetUtcNow();
    internal bool Enabled => configuration.GetValue<bool>(Section + "Enabled");
    internal bool WorkerEnabled => Enabled && configuration.GetValue(Section + "WorkerEnabled", true);

    internal static DateTimeOffset NextDraw(DateTimeOffset value)
    {
        var local = value.ToOffset(Beijing);
        var next = new DateTimeOffset(local.Year, local.Month, local.Day, 14, 0, 0, Beijing);
        return (next > value ? next : next.AddDays(1)).ToUniversalTime();
    }

    private TotalWarWindow Window(int id)
    {
        var options = configuration.GetSection(GameplayPublicationOptions.SectionName).Get<GameplayPublicationOptions>() ?? new();
        if (options.EnableTotalWarMonthlyCalendar) return TotalWarCalendar.Window(options, id);
        return new(id, options.StartsAtUtc, options.EndsAtUtc, options.EndsAtUtc.AddDays(7));
    }

    internal async Task LockAsync(NpgsqlConnection c, NpgsqlTransaction t, int id, CancellationToken ct)
    {
        // Total-war requests acquire this before player locks. Result INSERTs
        // check player foreign keys, so the scheduler must share that order.
        await Exec(c, t, "SELECT pg_advisory_xact_lock(195195,@event);", ct, ("event", id));
    }

    internal async Task LockRequestAsync(NpgsqlConnection c, NpgsqlTransaction t, int id, CancellationToken ct)
    {
        // Requests can progress together. The draw's exclusive lock still waits
        // for all commits and qualifications before freezing its cutoff.
        await Exec(c, t, "SELECT pg_advisory_xact_lock_shared(195195,@event);", ct, ("event", id));
    }

    private sealed record Period(BigInteger Threshold, int Maximum, BigInteger Spent, int Step,
        DateTimeOffset Next, DateTimeOffset Final);

    private async Task<Period?> PeriodAsync(NpgsqlConnection c, NpgsqlTransaction t, int id,
        DateTimeOffset now, CancellationToken ct)
    {
        if (!Enabled || now < enabledAt) return null;
        var window = Window(id);
        if (window.BattleEnd <= enabledAt || now < window.Start) return null;
        var activation = enabledAt > window.Start ? enabledAt : window.Start;
        var threshold = BigInteger.Parse(configuration[Section + "ScorePerWinner"] ?? "1000000000000000", CultureInfo.InvariantCulture);
        var maximum = configuration.GetValue(Section + "MaxDailyWinners", 5);
        if (threshold <= 0 || threshold >= BigInteger.Pow(10, 36) || maximum is < 1 or > 100)
            throw new InvalidOperationException("Invalid total-war jackpot configuration.");
        // At midnight combat end, the last qualification interval is settled at
        // the following 14:00. No draws before this feature's activation.
        var final = NextDraw(window.BattleEnd.AddTicks(-1));
        await Exec(c, t, """
            INSERT INTO totalwar_jackpot_periods(totalwar_id,enabled_at,score_per_winner,max_daily_winners,
                next_step,next_draw_at,final_draw_at,updated_at)
            SELECT @event,@enabled,CAST(@threshold AS numeric),@maximum,
                COALESCE((SELECT MAX(step) FROM player_totalwar_jackpots WHERE totalwar_id=@event),0)+1,@next,@final,@now
            WHERE NOT EXISTS(SELECT 1 FROM totalwar_jackpot_periods WHERE totalwar_id=@event)
            ON CONFLICT(totalwar_id) DO NOTHING;
            """, ct, ("event", id), ("enabled", activation), ("threshold", threshold.ToString(CultureInfo.InvariantCulture)),
            ("maximum", maximum), ("next", NextDraw(activation)), ("final", final), ("now", now));
        await using var command = Command(c, t, """
            SELECT score_per_winner::text,max_daily_winners,spent_score::text,next_step,next_draw_at,final_draw_at
            FROM totalwar_jackpot_periods WHERE totalwar_id=@event;
            """, ("event", id));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Jackpot period was not created.");
        return new(BigInteger.Parse(reader.GetString(0), CultureInfo.InvariantCulture), reader.GetInt32(1),
            BigInteger.Parse(reader.GetString(2), CultureInfo.InvariantCulture), reader.GetInt32(3),
            reader.GetFieldValue<DateTimeOffset>(4), reader.GetFieldValue<DateTimeOffset>(5));
    }

    internal async Task QualifyAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, int id,
        DateTimeOffset now, CancellationToken ct)
    {
        if (!Enabled || !Window(id).IsCombat(now)) return;
        await LockRequestAsync(c, t, id, ct);
        if (await PeriodAsync(c, t, id, now, ct) is not { } period) return;
        var available = NextDraw(now);
        if (available > period.Final) return;
        await Exec(c, t, """
            INSERT INTO totalwar_jackpot_qualifications(totalwar_id,user_id,qualified_at,available_at)
            VALUES(@event,@user,@now,@available)
            ON CONFLICT(totalwar_id,user_id,available_at) DO NOTHING;
            """, ct, ("event", id), ("user", user), ("now", now), ("available", available));
    }

    internal async Task<JsonObject?> InfoAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, int id,
        BigInteger score, DateTimeOffset now, CancellationToken ct)
    {
        if (!Enabled) return null;
        await LockRequestAsync(c, t, id, ct);
        if (await PeriodAsync(c, t, id, now, ct) is not { } period) return null;
        var completed = period.Next > period.Final;
        var pending = BigInteger.Max(0, score - period.Spent) / period.Threshold;
        var count = completed ? 0 : (int)BigInteger.Min(period.Maximum, pending);
        await using var eligible = Command(c, t, """
            SELECT EXISTS(SELECT 1 FROM totalwar_jackpot_qualifications WHERE totalwar_id=@event AND user_id=@user);
            """, ("event", id), ("user", user));
        var applied = !completed && (bool)(await eligible.ExecuteScalarAsync(ct))!;
        var target = BigInteger.Min(BigInteger.Pow(10, 36) - 1, period.Spent + period.Threshold);
        return new JsonObject
        {
            ["alliance_score"] = SpecializedGameplayFlowService.ScoreJson(score),
            ["fixed_step"] = (period.Step - 1).ToString(CultureInfo.InvariantCulture),
            ["next_lottery_count"] = count.ToString(CultureInfo.InvariantCulture),
            ["current_condition_value"] = SpecializedGameplayFlowService.ScoreJson(target),
            ["current_progress"] = SpecializedGameplayFlowService.ScoreJson(BigInteger.Min(score, target)),
            ["is_applied_next_lottery"] = applied ? "1" : "0",
            ["is_final_lottery_completed"] = completed ? "1" : "0",
            ["lottery_time_o_clock"] = "14"
        };
    }

    // One due day per period per invocation; bounded catch-up, including after a
    // restart. The worker calls this once a minute, independent of player traffic.
    internal async Task<int> ProcessDueAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!Enabled || now < enabledAt) return 0;
        var publication = configuration.GetSection(GameplayPublicationOptions.SectionName).Get<GameplayPublicationOptions>() ?? new();
        if (!publication.EnableTotalWar || !publication.EnforceWindow) return 0;
        var settled = 0;
        foreach (var id in catalog.ChronologicalTotalWarIds)
        {
            if (!publication.EnableTotalWarMonthlyCalendar && id != publication.TotalWarId) continue;
            var window = Window(id);
            // Outstanding draws survive the event's display/exchange window.
            if (now < window.Start || window.BattleEnd <= enabledAt) continue;
            await using var c = new NpgsqlConnection(connectionString);
            await c.OpenAsync(ct);
            await using var t = await c.BeginTransactionAsync(ct);
            await LockAsync(c, t, id, ct);
            var period = await PeriodAsync(c, t, id, now, ct);
            if (period is not null && period.Next <= now && period.Next <= period.Final)
            {
                await SettleAsync(c, t, id, period, now, ct);
                settled++;
            }
            await t.CommitAsync(ct);
        }
        return settled;
    }

    private async Task SettleAsync(NpgsqlConnection c, NpgsqlTransaction t, int id, Period period,
        DateTimeOffset now, CancellationToken ct)
    {
        // All total-war commits share the event lock. Subtract later commits
        // so catch-up uses the score at this scheduled cutoff.
        await using var scoreCommand = Command(c, t, """
            SELECT GREATEST(0,alliance_score-COALESCE((SELECT SUM(single_score*commit_count)
                FROM player_totalwar_mission_commits WHERE totalwar_id=@event AND committed_at>=@due),0))::text
            FROM specialized_totalwar_global_status WHERE totalwar_id=@event;
            """, ("event", id), ("due", period.Next));
        var score = BigInteger.Parse((string?)await scoreCommand.ExecuteScalarAsync(ct) ?? "0", CultureInfo.InvariantCulture);
        var players = new List<long>();
        await using (var command = Command(c, t, """
            SELECT user_id FROM totalwar_jackpot_qualifications
            WHERE totalwar_id=@event AND available_at<=@due ORDER BY user_id FOR UPDATE;
            """, ("event", id), ("due", period.Next)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) players.Add(reader.GetInt64(0));
        players = players.Distinct().ToList();
        var pending = BigInteger.Max(0, score - period.Spent) / period.Threshold;
        var count = (int)BigInteger.Min(BigInteger.Min(period.Maximum, players.Count), pending);
        var winners = players.ToArray();
        for (var i = 0; i < count; i++)
        {
            var pick = RandomNumberGenerator.GetInt32(i, winners.Length);
            (winners[i], winners[pick]) = (winners[pick], winners[i]);
        }
        winners = winners.Take(count).ToArray();
        var names = new Dictionary<long, string>();
        if (count > 0)
        {
            await using var command = Command(c, t, "SELECT user_id,user_name FROM players WHERE user_id=ANY(@users);", ("users", winners));
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) names[reader.GetInt64(0)] = reader.GetString(1);
        }
        var friends = new Dictionary<long, long>();
        if (count > 0)
        {
            await using var command = Command(c, t, """
                SELECT low_user_id,high_user_id FROM friend_relationships
                WHERE is_friend AND NOT low_user_blocked AND NOT high_user_blocked
                  AND (low_user_id=ANY(@winners) OR high_user_id=ANY(@winners)) ORDER BY low_user_id,high_user_id;
                """, ("winners", winners));
            await using var reader = await command.ExecuteReaderAsync(ct);
            var winnerSet = winners.ToHashSet();
            while (await reader.ReadAsync(ct))
            {
                var low = reader.GetInt64(0); var high = reader.GetInt64(1);
                if (winnerSet.Contains(low)) friends.TryAdd(high, low);
                if (winnerSet.Contains(high)) friends.TryAdd(low, high);
            }
        }
        if (count > 0)
        {
            var setting = catalog.Jackpot(id);
            var winnerSet = winners.ToHashSet();
            foreach (var user in players)
            {
                var result = winnerSet.Contains(user) ? OwnWin : friends.ContainsKey(user) ? FriendWin : Lose;
                var friend = result == FriendWin ? friends[user] : (long?)null;
                var rewards = Rewards(setting, result, period.Next);
                await Exec(c, t, """
                    INSERT INTO player_totalwar_jackpots(user_id,totalwar_id,step,result_type,friend_user_id,
                        friend_user_name,achieved_at,rewards_json)
                    VALUES(@user,@event,@step,@result,@friend,@name,@due,CAST(@rewards AS jsonb));
                    """, ct, ("user", user), ("event", id), ("step", period.Step), ("result", result),
                    ("friend", friend), ("name", friend is { } f ? names[f] : null),
                    ("due", period.Next), ("rewards", rewards.ToJsonString()));
            }
            await Exec(c, t, """
                DELETE FROM totalwar_jackpot_qualifications WHERE totalwar_id=@event AND available_at<=@due;
                """, ct, ("event", id), ("due", period.Next));
        }
        if (period.Next == period.Final)
            await Exec(c, t, "DELETE FROM totalwar_jackpot_qualifications WHERE totalwar_id=@event;", ct, ("event", id));
        await Exec(c, t, """
            INSERT INTO totalwar_jackpot_draws(totalwar_id,draw_at,step,alliance_score,participant_count,winners_json,rule_revision,settled_at)
            VALUES(@event,@due,@step,CAST(@score AS numeric),@participants,CAST(@winners AS jsonb),'totalwar-jackpot-local/v1',@now);
            UPDATE totalwar_jackpot_periods SET spent_score=spent_score+CAST(@spent AS numeric),
                next_step=next_step+@advance,next_draw_at=@next,updated_at=@now WHERE totalwar_id=@event;
            """, ct, ("event", id), ("due", period.Next), ("step", count > 0 ? period.Step : (int?)null),
            ("score", score.ToString(CultureInfo.InvariantCulture)), ("participants", players.Count),
            ("winners", new JsonArray(winners.Select(u => (JsonNode?)JsonValue.Create(u.ToString(CultureInfo.InvariantCulture))).ToArray()).ToJsonString()),
            ("spent", (period.Threshold * count).ToString(CultureInfo.InvariantCulture)),
            ("advance", count > 0 ? 1 : 0), ("next", period.Next.AddDays(1)), ("now", now));
    }

    private static JsonArray Rewards(JsonObject setting, int result, DateTimeOffset due)
    {
        var prefix = result == OwnWin ? "winner" : result == FriendWin ? "friend" : "other";
        var rewards = new JsonArray();
        for (var slot = 1; slot <= (result == Lose ? 1 : 2); slot++)
        {
            var type = int.Parse(setting[$"{prefix}_reward_type_{slot}"]!.ToString(), CultureInfo.InvariantCulture);
            var amount = long.Parse(setting[$"{prefix}_reward_num_{slot}"]!.ToString(), CultureInfo.InvariantCulture);
            if (type == 0 || amount == 0) continue;
            rewards.Add(new JsonObject
            {
                ["type"] = type, ["id"] = long.Parse(setting[$"{prefix}_reward_id_{slot}"]!.ToString(), CultureInfo.InvariantCulture),
                ["amount"] = amount, ["slot"] = slot,
                ["message"] = $"封灭战·天之御利益（{due.ToOffset(Beijing):MM月dd日}）" +
                    (result == OwnWin ? "中奖奖励" : result == FriendWin ? "战友中奖奖励" : "参拜伴手礼")
            });
        }
        return rewards;
    }

    internal async Task DeliverAsync(long user, DateTimeOffset now, CancellationToken ct)
    {
        if (!Enabled) return;
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(c, t, user, ct);
        await DeliverAsync(c, t, user, now, ct);
        await t.CommitAsync(ct);
    }

    internal async Task DeliverAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        DateTimeOffset now, CancellationToken ct)
    {
        if (!Enabled) return;
        var grants = new List<(int Event, int Step, DateTimeOffset Due, JsonArray Rewards)>();
        await using (var command = Command(c, t, """
            SELECT totalwar_id,step,achieved_at,rewards_json::text FROM player_totalwar_jackpots
            WHERE user_id=@user AND rewards_delivered_at IS NULL AND rewards_json<>'[]'::jsonb
            ORDER BY totalwar_id,step LIMIT 100 FOR UPDATE;
            """, ("user", user)))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) grants.Add((reader.GetInt32(0), reader.GetInt32(1),
                reader.GetFieldValue<DateTimeOffset>(2), JsonNode.Parse(reader.GetString(3))!.AsArray()));
        foreach (var grant in grants)
        {
            foreach (var reward in grant.Rewards.OfType<JsonObject>())
            {
                var delivered = await PostgresPresentboxStore.DeliverInTransactionAsync(c, t,
                    new PresentboxDeliveryCommand(user, $"totalwar-jackpot:{grant.Event}:{grant.Step}:{reward["slot"]}",
                        "totalwar_jackpot", grant.Event, reward["type"]!.GetValue<int>(), reward["id"]!.GetValue<long>(),
                        reward["amount"]!.GetValue<long>(), reward["message"]!.GetValue<string>(), grant.Due,
                        grant.Due.AddDays(7), null), ct, now);
                if (delivered.Status == PresentboxDeliveryStatus.Conflict)
                    throw new InvalidOperationException("Frozen jackpot gift conflicts with its delivery receipt.");
            }
            await Exec(c, t, """
                UPDATE player_totalwar_jackpots SET rewards_delivered_at=@now WHERE user_id=@user AND totalwar_id=@event AND step=@step;
                """, ct, ("user", user), ("event", grant.Event), ("step", grant.Step), ("now", now));
        }
    }

    private static NpgsqlCommand Command(NpgsqlConnection c, NpgsqlTransaction t, string sql,
        params (string Key, object? Value)[] values)
    {
        var command = new NpgsqlCommand(sql, c, t) { CommandTimeout = 15 };
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }

    private static async Task Exec(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct,
        params (string Key, object? Value)[] values)
    {
        await using var command = Command(c, t, sql, values);
        await command.ExecuteNonQueryAsync(ct);
    }
}

internal sealed class TotalWarJackpotWorker(TotalWarJackpotService jackpot, TimeProvider clock,
    ILogger<TotalWarJackpotWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!jackpot.WorkerEnabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        var failures = 0;
        do
        {
            try
            {
                await jackpot.ProcessDueAsync(clock.GetUtcNow(), stoppingToken);
                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogError(error, "Total-war jackpot settlement failed ({Failures}/3)", ++failures);
                if (failures >= 3 || error is PostgresException { SqlState: "28P01" or "28000" }) return;
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
