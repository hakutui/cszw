using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Storage;

internal sealed class PostgresExpeditionDeckStore(IConfiguration configuration, AlphaPlayableUnitCatalog catalog)
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public async Task<string> SaveAsync(FriendSession session, IReadOnlyList<PlayerDeckRecord> decks,
        string? operationId, Func<IReadOnlyList<PlayerDeckRecord>, string> responseFactory, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, session.UserId, ct);
        await AuthorizeAsync(connection, transaction, session, ct);
        var requestJson = JsonSerializer.Serialize(decks);
        if (operationId is not null)
        {
            await using var replay = new NpgsqlCommand(
                "SELECT request_json = @request::jsonb, response_json::text FROM player_expedition_deck_operations " +
                "WHERE user_id=@user_id AND operation_id=@op;", connection, transaction);
            replay.Parameters.AddWithValue("user_id", session.UserId);
            replay.Parameters.AddWithValue("op", operationId);
            replay.Parameters.AddWithValue("request", requestJson);
            await using var reader = await replay.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                if (!reader.GetBoolean(0)) throw Error("expedition_deck_operation_conflict", "此编队操作已用于其他设置，请重新保存。");
                return reader.GetString(1);
            }
        }
        await SaveInTransactionAsync(connection, transaction, session.UserId, decks, catalog, ct);
        var rows = await ReadAsync(connection, session.UserId, ct, transaction);
        var response = responseFactory(rows);
        // Build the response before committing, even without an operation header.
        if (operationId is not null)
        {
            await using var record = new NpgsqlCommand(
                "INSERT INTO player_expedition_deck_operations(user_id,operation_id,request_json,response_json) " +
                "VALUES(@user_id,@op,@request::jsonb,@response::jsonb);", connection, transaction);
            record.Parameters.AddWithValue("user_id", session.UserId);
            record.Parameters.AddWithValue("op", operationId);
            record.Parameters.AddWithValue("request", requestJson);
            record.Parameters.AddWithValue("response", response);
            await record.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return response;
    }

    internal static Task AuthorizeAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendSession session, CancellationToken ct) =>
        AuthorizeCoreAsync(c, t, session, ct, lockPlayer: true);

    internal static Task AuthorizeReadOnlyAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendSession session, CancellationToken ct) =>
        AuthorizeCoreAsync(c, t, session, ct, lockPlayer: false);

    private static async Task AuthorizeCoreAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendSession session,
        CancellationToken ct, bool lockPlayer)
    {
        if (string.IsNullOrWhiteSpace(session.AccessToken) || string.IsNullOrWhiteSpace(session.SessionId)) throw Unauthorized();
        await using var query = new NpgsqlCommand(
            "SELECT 1 FROM players WHERE user_id=@user_id AND access_token=@token AND session_id=@session " +
            "AND device_uuid=@uuid AND is_created" + (lockPlayer ? " FOR UPDATE;" : ";"), c, t);
        query.Parameters.AddWithValue("user_id", session.UserId);
        query.Parameters.AddWithValue("token", session.AccessToken);
        query.Parameters.AddWithValue("session", session.SessionId);
        query.Parameters.AddWithValue("uuid", session.DeviceUuid);
        if (await query.ExecuteScalarAsync(ct) is null) throw Unauthorized();
    }

    internal static async Task<IReadOnlyList<PlayerDeckRecord>> ReadAsync(NpgsqlConnection c, long userId,
        CancellationToken ct, NpgsqlTransaction? t = null)
    {
        await using var query = new NpgsqlCommand(
            "SELECT deck_json::text FROM player_expedition_decks WHERE user_id=@user_id ORDER BY deck_id;", c, t);
        query.Parameters.AddWithValue("user_id", userId);
        await using var reader = await query.ExecuteReaderAsync(ct);
        var result = new List<PlayerDeckRecord>();
        while (await reader.ReadAsync(ct))
            result.Add(JsonSerializer.Deserialize<PlayerDeckRecord>(reader.GetString(0))
                ?? throw new InvalidOperationException("Stored expedition deck is invalid."));
        // Native UserData ignores an empty update and UserDeckData's constructor
        // starts with an empty dictionary. Supply the seven actual editable slots,
        // never a copy of the ordinary party. Untouched slots own no units/assets.
        return Enumerable.Range(1, 7).Select(id => result.SingleOrDefault(d => d.DeckId == id)
            ?? new PlayerDeckRecord(id, [])).ToArray();
    }

    // Caller owns the player asset lock and transaction, shared by save and dispatch.
    internal static async Task SaveInTransactionAsync(NpgsqlConnection c, NpgsqlTransaction t, long userId,
        IReadOnlyList<PlayerDeckRecord> decks, AlphaPlayableUnitCatalog catalog, CancellationToken ct,
        IReadOnlyDictionary<int, int>? verifiedGuests = null)
    {
        foreach (var deck in decks)
        {
            await using var active = new NpgsqlCommand(
                "SELECT 1 FROM player_expeditions WHERE user_id=@user_id AND deck_id=@deck_id AND status IN (30,50) LIMIT 1;", c, t);
            active.Parameters.AddWithValue("user_id", userId);
            active.Parameters.AddWithValue("deck_id", deck.DeckId);
            if (await active.ExecuteScalarAsync(ct) is not null)
                throw Error("expedition_deck_active", "该队伍正在远征或尚未领奖，暂时不能修改。");
        }
        await PostgresDeckOwnershipValidator.ValidateAsync(c, t, userId, decks, catalog, ct, verifiedGuests);
        foreach (var deck in decks)
        {
            await using var save = new NpgsqlCommand(
                "INSERT INTO player_expedition_decks(user_id,deck_id,deck_json,revision) VALUES(@user_id,@deck_id,@deck,@revision) " +
                "ON CONFLICT(user_id,deck_id) DO UPDATE SET deck_json=EXCLUDED.deck_json,revision=EXCLUDED.revision; " +
                "DELETE FROM player_expedition_deck_equipments WHERE user_id=@user_id AND deck_id=@deck_id;", c, t);
            save.Parameters.AddWithValue("user_id", userId);
            save.Parameters.AddWithValue("deck_id", deck.DeckId);
            save.Parameters.AddWithValue("deck", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(deck));
            save.Parameters.AddWithValue("revision", ExpeditionDeckPolicy.Revision);
            await save.ExecuteNonQueryAsync(ct);
            foreach (var gear in deck.Positions.SelectMany(p => p.Equipments))
            {
                await using var insert = new NpgsqlCommand(
                    "INSERT INTO player_expedition_deck_equipments(user_id,deck_id,equipment_auth_id) VALUES(@user_id,@deck_id,@auth_id);", c, t);
                insert.Parameters.AddWithValue("user_id", userId);
                insert.Parameters.AddWithValue("deck_id", deck.DeckId);
                insert.Parameters.AddWithValue("auth_id", gear.AuthId);
                await insert.ExecuteNonQueryAsync(ct);
            }
        }
    }

    private static ProtocolException Unauthorized() => Error("unauthorized", "登录状态已失效，请重新登录。");
    private static ProtocolException Error(string code, string message) => new(code, message);
}
