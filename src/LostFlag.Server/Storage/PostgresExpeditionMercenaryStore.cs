using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresExpeditionStore
{
    private static async Task LockExpeditionParticipantsAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long borrower, IReadOnlyList<ExpeditionMercenarySelection> guests, CancellationToken ct)
    {
        foreach (var guest in guests) ExpeditionMercenaryPolicy.Validate(guest, borrower);
        // Acquire ALL owners before any business/row lock, including multi-owner auto dispatch.
        foreach (var id in guests.Select(g => (long)g.OwnerUserId).Append(borrower).Distinct().Order())
            await PostgresPlayerAssetLock.AcquireAsync(c, t, id, ct);
    }

    private async Task<string> FreezeExpeditionMercenaryAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long borrower, ExpeditionMercenarySelection guest, DateTimeOffset now, CancellationToken ct)
    {
        await using (var q = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM mercenary_expedition_uses " +
            "WHERE borrower_user_id=@borrower AND owner_user_id=@owner AND mercenary_id=@slot " +
            "AND (settled_at IS NULL OR (@daily_limit AND started_at>@cutoff)));", c, t))
        {
            q.Parameters.AddWithValue("borrower", borrower);
            q.Parameters.AddWithValue("owner", (long)guest.OwnerUserId);
            q.Parameters.AddWithValue("slot", guest.MercenaryId);
            q.Parameters.AddWithValue("cutoff", (now - MercenaryBorrowCooldownPolicy.Duration).ToUniversalTime());
            q.Parameters.AddWithValue("daily_limit", enableDailyBorrowLimit);
            if (await q.ExecuteScalarAsync(ct) is true)
                throw new ProtocolException("expedition_mercenary_used", "此支援槽仍在8小时冷却中或远征尚未领奖，请选择其他支援。");
        }
        var snapshot = await PostgresMercenaryBorrowSnapshotLoader.LoadAsync(c, t, borrower,
            new(guest.OwnerUserId, guest.MercenaryId, guest.AuthId, PostgresMercenaryBorrowSnapshotLoader.Revision),
            guest.UnitId, expeditionUnitCatalog ?? throw new InvalidOperationException("Missing unit catalog."), ct);
        if (snapshot is null)
            throw new ProtocolException("expedition_mercenary_unavailable", "支援角色已变更或不可借用，请刷新后重新选择。");
        var info = MercenaryDirectoryStrengthProjection.BuildInfo(snapshot,
            mercenaryParameters ?? throw new InvalidOperationException("Missing mercenary parameters."),
            mercenarySkills ?? throw new InvalidOperationException("Missing mercenary skills."));
        return new JsonObject
        {
            ["user_id"] = guest.OwnerUserId.ToString(CultureInfo.InvariantCulture),
            ["mercenary_id"] = guest.MercenaryId.ToString(CultureInfo.InvariantCulture),
            ["auth_id"] = guest.AuthId.ToString(CultureInfo.InvariantCulture),
            ["pos"] = guest.Position.ToString(CultureInfo.InvariantCulture),
            ["mercenary_info"] = info, ["original_mercenary_info"] = info.DeepClone()
        }.ToJsonString();
    }

    private static async Task RecordExpeditionBorrowAsync(NpgsqlConnection c, NpgsqlTransaction t,
        ExpeditionRequestState state, ExpeditionMercenarySelection guest, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("INSERT INTO mercenary_expedition_uses " +
            "(run_id,borrower_user_id,owner_user_id,mercenary_id,auth_id,rule_revision,business_date," +
            "started_at,mercenary_json,reward_ordinary_coin) VALUES(@run,@borrower,@owner,@slot,@auth," +
            "@revision,@day,@now,@snapshot::jsonb,@coin);", c, t);
        q.Parameters.AddWithValue("run", state.RunId);
        q.Parameters.AddWithValue("borrower", state.UserId);
        q.Parameters.AddWithValue("owner", (long)guest.OwnerUserId);
        q.Parameters.AddWithValue("slot", guest.MercenaryId);
        q.Parameters.AddWithValue("auth", guest.AuthId);
        q.Parameters.AddWithValue("revision", ExpeditionMercenaryPolicy.Revision);
        q.Parameters.AddWithValue("day", GameBusinessCalendar.GetBusinessDate(state.ReceivedAtUtc));
        q.Parameters.AddWithValue("now", state.ReceivedAtUtc);
        q.Parameters.AddWithValue("snapshot", state.MercenaryJson!);
        q.Parameters.AddWithValue("coin", ExpeditionMercenaryPolicy.CompletionCoin);
        await q.ExecuteNonQueryAsync(ct);
    }

    private static async Task SettleExpeditionBorrowAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long borrower, Guid run, DateTimeOffset now, CancellationToken ct)
    {
        // No owner asset lock: only a successful expedition claim creates a pending reward.
        await using var q = new NpgsqlCommand("UPDATE mercenary_expedition_uses SET settled_at=@now " +
            "WHERE run_id=@run AND borrower_user_id=@borrower AND settled_at IS NULL;", c, t);
        q.Parameters.AddWithValue("run", run);
        q.Parameters.AddWithValue("borrower", borrower);
        q.Parameters.AddWithValue("now", now);
        await q.ExecuteNonQueryAsync(ct);
    }
}
