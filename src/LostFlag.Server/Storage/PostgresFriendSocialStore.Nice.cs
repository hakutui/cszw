using System.Data;
using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresFriendSocialStore
{
    private const string NiceRoute = "friend/nice";

    public async Task<IReadOnlyList<long>?> ReadSentNiceAsync(
        FriendSession session,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var businessDate = GameBusinessCalendar.GetBusinessDate(nowUtc);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.RepeatableRead, cancellationToken);
        if (!await IsAuthenticatedAsync(connection, transaction, session, cancellationToken))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return null;
        }

        var sentUserIds = await ReadSentNiceIdsAsync(
            connection, transaction, session.UserId, businessDate, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return sentUserIds;
    }

    public async Task<FriendNiceHistorySnapshot?> ReadNiceHistoryAsync(
        FriendSession session,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.RepeatableRead, cancellationToken);
        if (!await IsAuthenticatedAsync(connection, transaction, session, cancellationToken))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return null;
        }

        var history = await ReadVisibleNiceHistoryAsync(
            connection, transaction, session.UserId, cancellationToken);
        var senderUserIds = history.Events
            .Select(entry => entry.SenderUserId)
            .Distinct()
            .ToArray();
        IReadOnlyList<FriendPublicUser> senders = [];
        if (senderUserIds.Length != 0)
        {
            senders = await ReadPublicUsersAsync(
                connection,
                transaction,
                session.UserId,
                "player.user_id = ANY (@sender_user_ids)",
                command => command.Parameters.AddWithValue("sender_user_ids", senderUserIds),
                null,
                null,
                cancellationToken);
        }

        var senderById = senders.ToDictionary(sender => sender.UserId);
        var counts = await ReadCountsAsync(
            connection, transaction, session.UserId, cancellationToken);
        var entries = history.Events
            .Where(entry => senderById.ContainsKey(entry.SenderUserId))
            .Select(entry => new FriendNiceHistoryEntry(
                senderById[entry.SenderUserId], entry.ReceivedAtUtc))
            .ToArray();
        await transaction.CommitAsync(cancellationToken);
        return new FriendNiceHistorySnapshot(
            history.VisibleCount, counts.Friends, counts.IncomingRequests, entries);
    }

    public async Task<FriendSocialResult> SendNiceAsync(
        FriendNiceCommand command,
        Func<IReadOnlyList<long>, string> responseFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(responseFactory);
        if (command.TargetUserId <= 0 || command.TargetUserId == command.Session.UserId)
        {
            return new FriendSocialResult(FriendSocialStatus.TargetNotFound);
        }

        var lowUserId = Math.Min(command.Session.UserId, command.TargetUserId);
        var highUserId = Math.Max(command.Session.UserId, command.TargetUserId);
        var businessDate = GameBusinessCalendar.GetBusinessDate(command.RequestedAtUtc);
        var operationId = NewOperationIdIfMissing(command.OperationId, command.RequestFingerprint);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await PostgresPlayerAssetLock.AcquireAsync(
                connection, transaction, lowUserId, cancellationToken);
            await PostgresPlayerAssetLock.AcquireAsync(
                connection, transaction, highUserId, cancellationToken);

            var players = await ReadLockedPlayersAsync(
                connection, transaction, lowUserId, highUserId, cancellationToken);
            if (!HasAuthenticatedActor(players, command.Session))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new FriendSocialResult(FriendSocialStatus.Unauthorized);
            }

            if (players.Count != 2 || players.Any(player => !player.IsCreated))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new FriendSocialResult(FriendSocialStatus.TargetNotFound);
            }

            var claim = await PostgresPlayerOperationStore.ClaimAsync(
                connection,
                transaction,
                command.Session.UserId,
                NiceRoute,
                operationId,
                command.RequestFingerprint,
                command.RequestedAtUtc,
                cancellationToken);
            if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
            {
                await transaction.CommitAsync(cancellationToken);
                return new FriendSocialResult(FriendSocialStatus.Replayed, claim.ResponseJson);
            }

            if (claim.Status is not PostgresPlayerOperationClaimStatus.Started)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new FriendSocialResult(FriendSocialStatus.Conflict);
            }

            var relationship = await ReadPairForUpdateAsync(
                connection, transaction, lowUserId, highUserId, cancellationToken);
            if (relationship.LowUserBlocked || relationship.HighUserBlocked)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new FriendSocialResult(FriendSocialStatus.Blocked);
            }

            var sentUserIds = await ReadSentNiceIdsAsync(
                connection, transaction, command.Session.UserId, businessDate, cancellationToken);
            if (!sentUserIds.Contains(command.TargetUserId))
            {
                if (sentUserIds.Count >= niceRules.DailyTargetLimit)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return new FriendSocialResult(FriendSocialStatus.LimitExceeded);
                }

                await InsertNiceHistoryAsync(
                    connection,
                    transaction,
                    command.Session.UserId,
                    command.TargetUserId,
                    businessDate,
                    command.RequestedAtUtc,
                    cancellationToken);
                sentUserIds = await ReadSentNiceIdsAsync(
                    connection, transaction, command.Session.UserId, businessDate, cancellationToken);
            }

            var responseJson = responseFactory(sentUserIds);
            await PostgresPlayerOperationStore.CompleteAsync(
                connection,
                transaction,
                command.Session.UserId,
                NiceRoute,
                operationId,
                command.RequestFingerprint,
                responseJson,
                command.RequestedAtUtc,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new FriendSocialResult(FriendSocialStatus.Completed, responseJson);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<IReadOnlyList<long>> ReadSentNiceIdsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long senderUserId,
        DateOnly businessDate,
        CancellationToken cancellationToken)
    {
        const string sql =
            "SELECT receiver_user_id FROM friend_nice_history " +
            "WHERE sender_user_id = @sender_user_id AND business_date = @business_date " +
            "ORDER BY receiver_user_id;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("sender_user_id", senderUserId);
        command.Parameters.AddWithValue("business_date", businessDate);
        var sentUserIds = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sentUserIds.Add(reader.GetInt64(0));
        }

        return sentUserIds;
    }

    private static async Task InsertNiceHistoryAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long senderUserId,
        long receiverUserId,
        DateOnly businessDate,
        DateTimeOffset receivedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            "INSERT INTO friend_nice_history " +
            "(sender_user_id, receiver_user_id, business_date, received_at, revision) " +
            "VALUES (@sender_user_id, @receiver_user_id, @business_date, @received_at, @revision);";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("sender_user_id", senderUserId);
        command.Parameters.AddWithValue("receiver_user_id", receiverUserId);
        command.Parameters.AddWithValue("business_date", businessDate);
        command.Parameters.AddWithValue("received_at", receivedAtUtc.ToUniversalTime());
        command.Parameters.AddWithValue("revision", FriendNiceRules.Revision);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<NiceHistoryRead> ReadVisibleNiceHistoryAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long receiverUserId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT COALESCE(SUM(history.event_count),0)::bigint
            FROM friend_nice_sender_counts AS history
            JOIN players AS sender
                ON sender.user_id = history.sender_user_id
               AND sender.is_created
            LEFT JOIN friend_relationships AS relationship
                ON relationship.low_user_id = LEAST(@receiver_user_id, history.sender_user_id)
               AND relationship.high_user_id = GREATEST(@receiver_user_id, history.sender_user_id)
            WHERE history.receiver_user_id = @receiver_user_id
              AND (relationship.low_user_id IS NULL OR
                   (NOT relationship.low_user_blocked AND NOT relationship.high_user_blocked));
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("receiver_user_id", receiverUserId);
        var events = new List<NiceHistoryEvent>();
        var visibleCount = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        // Bound each visible sender's contribution before the final page sort.
        // Hidden senders with years of history never make the page scan grow.
        const string pageSql = """
            SELECT page.sender_user_id, page.received_at
            FROM friend_nice_sender_counts AS history
            JOIN players AS sender ON sender.user_id=history.sender_user_id AND sender.is_created
            LEFT JOIN friend_relationships AS relationship
                ON relationship.low_user_id=LEAST(@receiver_user_id,history.sender_user_id)
               AND relationship.high_user_id=GREATEST(@receiver_user_id,history.sender_user_id)
            CROSS JOIN LATERAL (
                SELECT event.sender_user_id,event.received_at
                FROM friend_nice_history AS event
                WHERE event.receiver_user_id=history.receiver_user_id
                  AND event.sender_user_id=history.sender_user_id
                ORDER BY event.received_at DESC LIMIT @history_limit
            ) AS page
            WHERE history.receiver_user_id=@receiver_user_id
              AND (relationship.low_user_id IS NULL OR
                   (NOT relationship.low_user_blocked AND NOT relationship.high_user_blocked))
            ORDER BY page.received_at DESC,page.sender_user_id LIMIT @history_limit;
            """;
        await using var pageCommand = new NpgsqlCommand(pageSql, connection, transaction);
        pageCommand.Parameters.AddWithValue("receiver_user_id", receiverUserId);
        pageCommand.Parameters.AddWithValue("history_limit", niceRules.HistoryLimit);
        await using var reader = await pageCommand.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new NiceHistoryEvent(
                reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1)));
        }

        return new NiceHistoryRead(visibleCount, events);
    }

    private sealed record NiceHistoryEvent(long SenderUserId, DateTimeOffset ReceivedAtUtc);

    private sealed record NiceHistoryRead(long VisibleCount, IReadOnlyList<NiceHistoryEvent> Events);
}
