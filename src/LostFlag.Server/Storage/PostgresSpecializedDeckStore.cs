using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Storage;

internal sealed class PostgresSpecializedDeckStore(IConfiguration configuration, AlphaPlayableUnitCatalog catalog)
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public Task<string> SaveAsync(FriendSession session, SpecializedDeckMode mode, int groupId,
        IReadOnlyList<PlayerDeckRecord> decks, string? operationId,
        Func<IReadOnlyList<PlayerDeckRecord>, string> responseFactory, CancellationToken ct)
        => SaveCoreAsync(session, mode, [new(groupId, decks)], operationId,
            JsonSerializer.Serialize(new { groupId, decks }), groups => responseFactory(groups.Single().Decks), ct);

    public Task<string> SaveRuinsAsync(FriendSession session, RuinDeckCommand command, string? operationId,
        Func<IReadOnlyList<SpecializedDeckGroup>, string> responseFactory, CancellationToken ct)
        => SaveCoreAsync(session, SpecializedDeckMode.Ruin, command.Groups, operationId,
            JsonSerializer.Serialize(command), responseFactory, ct);

    private async Task<string> SaveCoreAsync(FriendSession session, SpecializedDeckMode mode,
        IReadOnlyList<SpecializedDeckGroup> groups, string? operationId, string requestJson,
        Func<IReadOnlyList<SpecializedDeckGroup>, string> responseFactory, CancellationToken ct)
    {
        foreach (var group in groups)
        {
            SpecializedDeckPolicy.ValidateIdentity(mode, group.GroupId);
            SpecializedDeckPolicy.ValidateRows(group.Decks, mode);
        }
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, session.UserId, ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(connection, transaction, session, ct);
        if (operationId is not null)
        {
            await using var query = new NpgsqlCommand(
                "SELECT request_json=@request::jsonb,response_json::text FROM player_specialized_deck_operations " +
                "WHERE user_id=@user_id AND mode=@mode AND operation_id=@op;", connection, transaction);
            query.Parameters.AddWithValue("user_id", session.UserId);
            query.Parameters.AddWithValue("mode", (int)mode);
            query.Parameters.AddWithValue("op", operationId);
            query.Parameters.AddWithValue("request", requestJson);
            await using var reader = await query.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                if (!reader.GetBoolean(0)) throw new ProtocolException("specialized_deck_operation_conflict",
                    "此操作已用于其他编队设置，请重新保存。");
                return reader.GetString(1);
            }
        }

        foreach (var group in groups)
            await PostgresDeckOwnershipValidator.ValidateAsync(connection, transaction, session.UserId, group.Decks, catalog, ct);
        foreach (var group in groups)
        foreach (var deck in group.Decks)
        {
            await using var update = new NpgsqlCommand(
                "INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision) " +
                "VALUES(@user_id,@mode,@group,@deck_id,@deck,@revision) " +
                "ON CONFLICT(user_id,mode,deck_group_id,deck_id) DO UPDATE " +
                "SET deck_json=EXCLUDED.deck_json,revision=EXCLUDED.revision; " +
                "DELETE FROM player_specialized_deck_equipments " +
                "WHERE user_id=@user_id AND mode=@mode AND deck_group_id=@group AND deck_id=@deck_id;",
                connection, transaction);
            BindIdentity(update, session.UserId, mode, group.GroupId);
            update.Parameters.AddWithValue("deck_id", deck.DeckId);
            update.Parameters.AddWithValue("deck", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(deck));
            update.Parameters.AddWithValue("revision", SpecializedDeckPolicy.Revision);
            await update.ExecuteNonQueryAsync(ct);
            foreach (var gear in deck.Positions.SelectMany(p => p.Equipments))
            {
                await using var reference = new NpgsqlCommand(
                    "INSERT INTO player_specialized_deck_equipments(user_id,mode,deck_group_id,deck_id,equipment_auth_id) " +
                    "VALUES(@user_id,@mode,@group,@deck_id,@auth_id);", connection, transaction);
                BindIdentity(reference, session.UserId, mode, group.GroupId);
                reference.Parameters.AddWithValue("deck_id", deck.DeckId);
                reference.Parameters.AddWithValue("auth_id", gear.AuthId);
                await reference.ExecuteNonQueryAsync(ct);
            }
        }
        var current = new List<SpecializedDeckGroup>();
        foreach (var group in groups)
            current.Add(new(group.GroupId, await ReadModeAsync(connection, transaction, session.UserId, mode, group.GroupId, ct)));
        var response = responseFactory(current);
        if (operationId is not null)
        {
            await using var operation = new NpgsqlCommand(
                "INSERT INTO player_specialized_deck_operations(user_id,mode,operation_id,request_json,response_json) " +
                "VALUES(@user_id,@mode,@op,@request::jsonb,@response::jsonb);", connection, transaction);
            operation.Parameters.AddWithValue("user_id", session.UserId);
            operation.Parameters.AddWithValue("mode", (int)mode);
            operation.Parameters.AddWithValue("op", operationId);
            operation.Parameters.AddWithValue("request", requestJson);
            operation.Parameters.AddWithValue("response", response);
            await operation.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return response;
    }

    public async Task<SpecializedDeckSnapshot> ReadAsync(long userId, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var result = await ReadInTransactionAsync(connection, transaction, userId, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    internal static async Task<SpecializedDeckSnapshot> ReadInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long userId, CancellationToken ct)
    {
        var raid = await ReadModeAsync(connection, transaction, userId, SpecializedDeckMode.Raid, 1, ct);
        var raidSecond = await ReadModeAsync(connection, transaction, userId, SpecializedDeckMode.Raid, 2, ct);
        var totalWar = await ReadModeAsync(connection, transaction, userId, SpecializedDeckMode.TotalWar, 0, ct);
        var ruins = await ReadRuinsAsync(connection, transaction, userId, ct);
        return new(raid, totalWar) { RaidGroups = [new(1, raid), new(2, raidSecond)], RuinDecks = ruins };
    }

    private static async Task<IReadOnlyList<SpecializedDeckGroup>> ReadRuinsAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long userId, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand(
            "SELECT DISTINCT deck_group_id FROM player_specialized_decks WHERE user_id=@user_id AND mode=3 ORDER BY deck_group_id;", c, t);
        query.Parameters.AddWithValue("user_id", userId);
        var ids = new List<int>();
        await using (var reader = await query.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetInt32(0));
        var groups = new List<SpecializedDeckGroup>();
        foreach (var id in ids)
            groups.Add(new(id, await ReadModeAsync(c, t, userId, SpecializedDeckMode.Ruin, id, ct)));
        return groups;
    }

    private static async Task<IReadOnlyList<PlayerDeckRecord>> ReadModeAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long userId, SpecializedDeckMode mode, int groupId, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand(
            "SELECT deck_json::text FROM player_specialized_decks WHERE user_id=@user_id " +
            "AND mode=@mode AND deck_group_id=@group ORDER BY deck_id;", c, t);
        BindIdentity(query, userId, mode, groupId);
        await using var reader = await query.ExecuteReaderAsync(ct);
        var saved = new Dictionary<int, PlayerDeckRecord>();
        while (await reader.ReadAsync(ct))
        {
            var deck = JsonSerializer.Deserialize<PlayerDeckRecord>(reader.GetString(0))
                ?? throw new InvalidOperationException("Stored specialized deck is invalid.");
            saved.Add(deck.DeckId, deck);
        }
        // Unsaved native slots are genuinely empty; reading creates no ownership/state.
        return Enumerable.Range(1, mode == SpecializedDeckMode.Ruin ? RuinDeckPolicy.MaxDecks : SpecializedDeckPolicy.MaxDecks)
            .Select(id => saved.GetValueOrDefault(id) ?? new PlayerDeckRecord(id, [])).ToArray();
    }

    private static void BindIdentity(NpgsqlCommand query, long userId, SpecializedDeckMode mode, int groupId)
    {
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("mode", (int)mode);
        query.Parameters.AddWithValue("group", groupId);
    }
}
