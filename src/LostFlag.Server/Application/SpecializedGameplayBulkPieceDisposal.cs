using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private const string BulkPieceSnapshotRoute = "specialized/totalwar-bulk-dispose-snapshot";
    private static readonly TimeSpan BulkPiecePreviewLifetime = TimeSpan.FromMinutes(10);

    private static string RequireBulkPieceToken(JsonObject body)
    {
        if (body["preview_token"] is not JsonValue value ||
            !value.TryGetValue<string>(out var token) || token.Length != 32 ||
            !Guid.TryParseExact(token, "N", out _))
            throw RefreshBulkPieces();
        return token;
    }

    internal static JsonObject FreezeBulkPieces(JsonArray pieces, int id, string token, DateTimeOffset now)
    {
        var frozen = new JsonArray();
        var locked = 0;
        var inUse = 0;
        long reward = 0;
        foreach (var node in pieces)
        {
            var row = node!.AsObject();
            if (Number(row, "is_locked") != 0) locked++;
            if (Number(row, "is_in_kaleidoscope") != 0) inUse++;
            if (Number(row, "is_locked") != 0 || Number(row, "is_in_kaleidoscope") != 0) continue;
            var rarity = Number(row, "rarity");
            var price = TotalWarPieceSaleValue(rarity);
            reward = checked(reward + price);
            frozen.Add(new JsonObject
            {
                ["auth_id"] = row["auth_id"]!.DeepClone(),
                ["rarity"] = PieceText(rarity), ["unit_reward"] = PieceText(price)
            });
        }
        return new JsonObject
        {
            ["preview_token"] = token, ["totalwar_id"] = PieceText(id),
            ["expires_at"] = (now + BulkPiecePreviewLifetime).ToString("O", CultureInfo.InvariantCulture),
            ["sale_count"] = PieceText(frozen.Count), ["reward"] = PieceText(reward),
            ["skipped_locked_count"] = PieceText(locked), ["skipped_in_use_count"] = PieceText(inUse),
            ["pieces"] = frozen
        };
    }

    private async Task<JsonObject> PreviewBulkPiecesAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int id, DateTimeOffset now, CancellationToken ct)
    {
        await EnsurePieceBattleIdleAsync(c, t, user, "totalwar", ct);
        await EnsureKaleidoscopeNotAssessedAsync(c, t, user, "totalwar", id, ct);
        now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var token = Guid.NewGuid().ToString("N");
        var frozen = FreezeBulkPieces(await ReadOwnedPiecesAsync(c, t, user, "totalwar", id, ct), id, token, now);
        // Existing durable operation storage also holds the private preview. No
        // new table, secret, or client-supplied inventory is needed. Both routes
        // run under the same player asset lock and database transaction.
        var fingerprint = $"totalwar-bulk-dispose-snapshot-v1:{id}";
        var claim = await PostgresPlayerOperationStore.ClaimAsync(c, t, user, BulkPieceSnapshotRoute,
            token, fingerprint, now, ct);
        if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
            throw Error("specialized_operation_conflict", "预览凭据冲突，请重试。");
        await PostgresPlayerOperationStore.CompleteAsync(c, t, user, BulkPieceSnapshotRoute, token,
            fingerprint, frozen.ToJsonString(), now, ct);
        frozen.Remove("pieces");
        // Keep the stored gross for validating the frozen selection. Requote under lock at confirm.
        var balance = await PieceSaleBalanceAsync(c, t, user, "totalwar", id, ct);
        var gross = LongNumber(frozen, "reward");
        var credit = PieceSaleCredit("totalwar", balance, gross);
        if (credit < gross)
        {
            frozen["reward"] = PieceText(credit);
            frozen["sale_discarded"] = PieceText(gross - credit);
        }
        return frozen;
    }

    private async Task<JsonObject> ConfirmBulkPiecesAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int id, string token, string operationId, DateTimeOffset now, CancellationToken ct)
    {
        var stored = await PostgresPlayerOperationStore.ReadCompletedAsync(c, t, user, BulkPieceSnapshotRoute,
            token, $"totalwar-bulk-dispose-snapshot-v1:{id}", ct);
        if (stored is null) throw RefreshBulkPieces();
        var frozen = JsonNode.Parse(stored)!.AsObject();
        now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        if (!DateTimeOffset.TryParse(frozen["expires_at"]?.GetValue<string>(),
                CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiry) || now >= expiry)
            throw RefreshBulkPieces();
        await EnsurePieceBattleIdleAsync(c, t, user, "totalwar", ct);
        await EnsureKaleidoscopeNotAssessedAsync(c, t, user, "totalwar", id, ct);
        var owned = (await ReadOwnedPiecesAsync(c, t, user, "totalwar", id, ct))
            .Select(node => node!.AsObject()).ToDictionary(row => LongNumber(row, "auth_id"));
        var pieces = frozen["pieces"]!.AsArray();
        var ids = new JsonArray();
        long reward = 0;
        foreach (var node in pieces)
        {
            var piece = node!.AsObject();
            if (!owned.TryGetValue(LongNumber(piece, "auth_id"), out var current) ||
                Number(current, "is_locked") != 0 || Number(current, "is_in_kaleidoscope") != 0 ||
                Number(current, "rarity") != Number(piece, "rarity") ||
                TotalWarPieceSaleValue(Number(current, "rarity")) != Number(piece, "unit_reward"))
                throw RefreshBulkPieces();
            reward = checked(reward + Number(piece, "unit_reward"));
            ids.Add(piece["auth_id"]!.DeepClone());
        }
        if (pieces.Count == 0) throw Error("specialized_bulk_dispose_empty", "没有可以转换的遗痕。");
        if (reward != LongNumber(frozen, "reward")) throw RefreshBulkPieces();
        // Only the server-frozen set bypasses the manual route's 1000-item cap.
        // New pieces are deliberately excluded, even if they are also eligible.
        var response = await ChangePiecesAsync(c, t, user, "totalwar", id,
            "totalwar_dispose_totalwar_pieces", new JsonObject { ["auth_ids"] = ids },
            operationId, now, ct, pieces.Count);
        response["sale_count"] = PieceText(pieces.Count);
        response["reward"] = PieceText(reward - (response["sale_discarded"] is null ? 0 : LongNumber(response, "sale_discarded")));
        response["replayed"] = false;
        return response;
    }

    private static ProtocolException RefreshBulkPieces() =>
        Error("specialized_bulk_dispose_refresh", "遗痕状态或预览已变化，请重新预览并确认。");
}
