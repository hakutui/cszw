using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

// Native split requests (Total War/skip/ruin) and nested battle positions select
// the same owner-owned support. Uploaded stats never become authoritative.
internal static class GameplayMercenarySelection
{
    internal static MercenaryBattleSelection? Split(JsonObject body, long borrower)
    {
        if (body["mercenary_use_info"] is null && body["mercenary_info"] is null &&
            body["original_mercenary_info"] is null) return null;
        if (body["mercenary_use_info"] is not JsonObject use || use.Count != 4 ||
            body["mercenary_info"] is not JsonObject info) throw Invalid("guest_split_shape");
        var guest = new JsonObject
        {
            ["user_id"] = use["user_id"]?.DeepClone(),
            ["mercenary_id"] = use["mercenary_id"]?.DeepClone(),
            ["auth_id"] = use["auth_id"]?.DeepClone(),
            ["mercenary_info"] = info.DeepClone()
        };
        if (body["original_mercenary_info"] is { } original)
            guest["original_mercenary_info"] = original.DeepClone();
        return MercenaryBattleSelectionParser.Parse(new JsonObject
        {
            ["pos"] = use["pos"]?.DeepClone(), ["unit_id"] = 0,
            ["equipments"] = new JsonArray(), ["mercenary"] = guest
        }, borrower);
    }

    internal static IReadOnlyList<MercenaryBattleSelection> Nested(JsonArray positions, long borrower) =>
        positions.OfType<JsonObject>().Where(p => p["mercenary"] is not null)
            .Select(p => MercenaryBattleSelectionParser.Parse(p, borrower)).ToArray();

    internal static MercenaryBattleSelection? Reconcile(JsonObject body, JsonArray positions, long borrower)
    {
        var nested = Nested(positions, borrower);
        if (nested.Count > 1) throw Invalid("guest_nested_count");
        var split = Split(body, borrower);
        if (split is not null && nested.SingleOrDefault() is { } existing && split != existing) throw Invalid("guest_split_identity");
        return split ?? nested.SingleOrDefault();
    }

    internal static void Attach(JsonArray positions, JsonObject body, long borrower)
    {
        if (Reconcile(body, positions, borrower) is not { } selection) return;
        var matches = positions.OfType<JsonObject>().Where(p => p["pos"]?.ToString() == selection.Position.ToString()).ToArray();
        if (matches.Length > 1) throw Invalid("guest_position_duplicate");
        var position = matches.SingleOrDefault();
        if (position?["mercenary"] is not null) return;
        if (position is null)
        {
            position = new JsonObject { ["pos"] = selection.Position };
            positions.Add(position);
        }
        else if (position["unit_id"]?.ToString() is { } unit && unit != "0" && unit != selection.UnitId.ToString())
            throw Invalid("guest_owned_unit");
        position["unit_id"] = 0;
        position["equipments"] = new JsonArray();
        position["mercenary"] = new JsonObject
        {
            ["user_id"] = selection.OwnerUserId, ["mercenary_id"] = selection.MercenaryId,
            ["auth_id"] = selection.AuthId, ["mercenary_info"] = body["mercenary_info"]!.DeepClone()
        };
        if (body["original_mercenary_info"] is { } original)
            position["mercenary"]!["original_mercenary_info"] = original.DeepClone();
    }

    internal static async Task LockAsync(NpgsqlConnection c, NpgsqlTransaction t, long borrower,
        IEnumerable<MercenaryBattleSelection> selections, CancellationToken ct)
    {
        // Acquire the entire set before authentication, operation receipts or row locks.
        foreach (var user in selections.Select(s => (long)s.OwnerUserId).Append(borrower).Distinct().Order())
            await PostgresPlayerAssetLock.AcquireAsync(c, t, user, ct);
    }

    internal static async Task<JsonObject> FreezeAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long borrower, MercenaryBattleSelection selection, AlphaPlayableUnitCatalog units,
        NativeUnitParameterCalculator parameters, UnitSkillLevelUpCatalog skills, CancellationToken ct)
    {
        var support = await PostgresMercenaryBorrowSnapshotLoader.LoadAsync(c, t, borrower,
            new(selection.OwnerUserId, selection.MercenaryId, selection.AuthId,
                PostgresMercenaryBorrowSnapshotLoader.Revision), selection.UnitId, units, ct)
            ?? throw Invalid("guest_snapshot_missing");
        var info = MercenaryDirectoryStrengthProjection.BuildInfo(support, parameters, skills);
        return new JsonObject
        {
            ["user_id"] = selection.OwnerUserId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["mercenary_id"] = selection.MercenaryId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["auth_id"] = selection.AuthId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["pos"] = selection.Position.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["mercenary_info"] = info, ["original_mercenary_info"] = info.DeepClone(), ["end_time"] = ""
        };
    }

    internal static ProtocolException Invalid() => Invalid("guest_selection");

    internal static ProtocolException Invalid(string rule) =>
        new("invalid_battle_start_mercenary", "支援角色选择已失效，请重新选择支援。") { DiagnosticRule = rule };
}
