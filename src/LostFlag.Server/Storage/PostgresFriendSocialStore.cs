using System.Data;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresFriendSocialStore : IFriendSocialStore, IFriendNiceStore
{
    private const string ConfigureRoute = "friend/friend_config";

    private readonly string connectionString;
    private readonly FriendSocialLimits limits;
    private readonly FriendNiceRules niceRules;

    public PostgresFriendSocialStore(
        IConfiguration configuration, FriendSocialLimits limits, FriendNiceRules? niceRules = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.MaxFriends <= 0 ||
            limits.MaxOutgoingRequests <= 0 ||
            limits.MaxIncomingRequests <= 0 ||
            limits.MaxBlacklisted <= 0 ||
            limits.RecommendationLimit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limits));
        }

        this.niceRules = niceRules ?? FriendNiceRules.Default;
        if (this.niceRules.DailyTargetLimit <= 0 || this.niceRules.HistoryLimit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(niceRules));
        }

        connectionString = configuration.GetConnectionString("LostFlag")
            ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
        this.limits = limits;
    }

    public async Task<FriendPublicUser?> ReadSelfAsync(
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

        var user = await ReadPublicUsersAsync(
            connection,
            transaction,
            session.UserId,
            "player.user_id = @selected_user_id",
            command => command.Parameters.AddWithValue("selected_user_id", session.UserId),
            null,
            null,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return user.SingleOrDefault();
    }

    public async Task<FriendListSnapshot?> ReadListAsync(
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

        const string where =
            "relationship.is_friend OR relationship.requester_user_id = @actor_user_id " +
            "OR (relationship.low_user_id = @actor_user_id AND relationship.low_user_blocked) " +
            "OR (relationship.high_user_id = @actor_user_id AND relationship.high_user_blocked) " +
            "OR (relationship.requester_user_id = player.user_id)";
        var users = await ReadPublicUsersAsync(
            connection,
            transaction,
            session.UserId,
            where,
            configure: null,
            orderBy: "player.user_id",
            limitClause: null,
            cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return BuildListSnapshot(users);
    }

    public async Task<FriendDirectoryResult> FindAsync(
        FriendSession session,
        string? friendCode,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.RepeatableRead, cancellationToken);
        if (!await IsAuthenticatedAsync(connection, transaction, session, cancellationToken))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return new FriendDirectoryResult(false, []);
        }

        IReadOnlyList<FriendPublicUser> users;
        if (friendCode is null)
        {
            const string recommendations =
                "player.user_id <> @actor_user_id " +
                "AND (relationship.low_user_id IS NULL OR " +
                "     (NOT relationship.low_user_blocked AND NOT relationship.high_user_blocked " +
                "      AND NOT relationship.is_friend AND relationship.requester_user_id IS NULL)) " +
                "AND COALESCE(settings.friend_request_settings, 0) IN (0, 1)";
            users = await ReadPublicUsersAsync(
                connection,
                transaction,
                session.UserId,
                recommendations,
                command => command.Parameters.AddWithValue("directory_limit", limits.RecommendationLimit),
                "player.last_login_at DESC NULLS LAST, player.user_id",
                "LIMIT @directory_limit",
                cancellationToken);
        }
        else
        {
            const string exactFriendCode =
                "(player.alias_id = @friend_code OR player.alias_id = @legacy_alias) " +
                "AND player.user_id <> @actor_user_id " +
                "AND (relationship.low_user_id IS NULL OR " +
                "     (NOT relationship.low_user_blocked AND NOT relationship.high_user_blocked))";
            users = await ReadPublicUsersAsync(
                connection,
                transaction,
                session.UserId,
                exactFriendCode,
                command =>
                {
                    command.Parameters.AddWithValue("friend_code", friendCode);
                    command.Parameters.AddWithValue("legacy_alias", FriendCodeProjection.ToLegacyAlias(friendCode));
                },
                // Keep exact aliases authoritative if a non-generated alias exists.
                "(player.alias_id = @friend_code) DESC, player.user_id",
                "LIMIT 1",
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new FriendDirectoryResult(true, users);
    }

    public async Task<FriendSocialResult> MutateAsync(
        FriendMutationCommand command,
        Func<FriendListSnapshot, string> responseFactory,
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
        var route = NormalizeRoute(command.Route);
        var operationId = NewOperationIdIfMissing(
                command.OperationId,
                command.RequestFingerprint);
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
                route,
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

            var before = await ReadPairForUpdateAsync(
                connection, transaction, lowUserId, highUserId, cancellationToken);
            var transition = FriendRelationshipPolicy.Apply(
                before, command.Session.UserId, command.Operation);
            var rejection = await ValidateTransitionAsync(
                connection,
                transaction,
                command,
                before,
                transition,
                cancellationToken);
            if (rejection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return rejection;
            }

            if (transition.Changed)
            {
                await PersistPairAsync(
                    connection,
                    transaction,
                    transition.Snapshot,
                    command.RequestedAtUtc,
                    cancellationToken);
            }

            var snapshot = await ReadListSnapshotAsync(
                connection, transaction, command.Session.UserId, cancellationToken);
            var responseJson = responseFactory(snapshot);
            await PostgresPlayerOperationStore.CompleteAsync(
                connection,
                transaction,
                command.Session.UserId,
                route,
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

    public async Task<FriendSocialResult> ConfigureAsync(
        FriendSettingsCommand command,
        Func<FriendPublicUser, string> responseFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(responseFactory);
        if (command.ProfileSettings is not 0 and not 1 ||
            command.FriendRequestSettings is < 0 or > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(command));
        }

        var operationId = NewOperationIdIfMissing(
                command.OperationId,
                command.RequestFingerprint);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await PostgresPlayerAssetLock.AcquireAsync(
                connection, transaction, command.Session.UserId, cancellationToken);
            var player = await ReadLockedActorAsync(
                connection, transaction, command.Session, cancellationToken);
            if (player is null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return new FriendSocialResult(FriendSocialStatus.Unauthorized);
            }

            var claim = await PostgresPlayerOperationStore.ClaimAsync(
                connection,
                transaction,
                command.Session.UserId,
                ConfigureRoute,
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

            await UpsertSettingsAsync(
                connection,
                transaction,
                command.Session.UserId,
                command.ProfileSettings,
                command.FriendRequestSettings,
                command.RequestedAtUtc,
                cancellationToken);
            var publicUser = (await ReadPublicUsersAsync(
                connection,
                transaction,
                command.Session.UserId,
                "player.user_id = @selected_user_id",
                sql => sql.Parameters.AddWithValue("selected_user_id", command.Session.UserId),
                null,
                null,
                cancellationToken)).Single();
            var responseJson = responseFactory(publicUser);
            await PostgresPlayerOperationStore.CompleteAsync(
                connection,
                transaction,
                command.Session.UserId,
                ConfigureRoute,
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

    public async Task<bool> CanReadProfileAsync(
        FriendSession session,
        long targetUserId,
        CancellationToken cancellationToken)
    {
        if (targetUserId <= 0)
        {
            return false;
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.RepeatableRead, cancellationToken);
        if (!await IsAuthenticatedAsync(connection, transaction, session, cancellationToken))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return false;
        }

        const string sql =
            """
            SELECT player.user_id,
                   COALESCE(settings.profile_settings, 0),
                   relationship.is_friend,
                   relationship.low_user_blocked,
                   relationship.high_user_blocked
            FROM players AS player
            LEFT JOIN friend_social_settings AS settings
                ON settings.user_id = player.user_id
            LEFT JOIN friend_relationships AS relationship
                ON relationship.low_user_id = LEAST(@actor_user_id, player.user_id)
               AND relationship.high_user_id = GREATEST(@actor_user_id, player.user_id)
            WHERE player.user_id = @target_user_id
              AND player.is_created;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("actor_user_id", session.UserId);
        command.Parameters.AddWithValue("target_user_id", targetUserId);
        var canRead = false;
        var targetExists = false;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                targetExists = true;
                var isSelf = reader.GetInt64(0) == session.UserId;
                var profileSettings = reader.GetInt32(1);
                var isFriend = !reader.IsDBNull(2) && reader.GetBoolean(2);
                var isBlocked = (!reader.IsDBNull(3) && reader.GetBoolean(3)) ||
                                (!reader.IsDBNull(4) && reader.GetBoolean(4));
                canRead = isSelf || (!isBlocked && (profileSettings == 0 || isFriend));
            }
        }

        if (!targetExists)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return false;
        }

        await transaction.CommitAsync(cancellationToken);
        return canRead;
    }

    private async Task<FriendSocialResult?> ValidateTransitionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        FriendMutationCommand command,
        FriendRelationshipSnapshot before,
        FriendRelationshipTransitionResult transition,
        CancellationToken cancellationToken)
    {
        var status = transition.Status switch
        {
            FriendRelationshipTransitionStatus.Blocked => FriendSocialStatus.Blocked,
            FriendRelationshipTransitionStatus.IncomingRequestPending => FriendSocialStatus.IncomingRequestPending,
            FriendRelationshipTransitionStatus.NoIncomingRequest => FriendSocialStatus.NoIncomingRequest,
            _ => (FriendSocialStatus?)null
        };
        if (status is not null)
        {
            return new FriendSocialResult(status.Value);
        }

        if (!transition.Changed)
        {
            return null;
        }

        var actorCounts = await ReadCountsAsync(
            connection, transaction, command.Session.UserId, cancellationToken);
        var targetCounts = await ReadCountsAsync(
            connection, transaction, command.TargetUserId, cancellationToken);
        var createsRequest = command.Operation == FriendRelationshipOperation.Apply &&
                             before.RequesterUserId is null &&
                             !before.IsFriend &&
                             !before.LowUserBlocked &&
                             !before.HighUserBlocked;
        if (createsRequest)
        {
            var targetSettings = await ReadSettingsAsync(
                connection, transaction, command.TargetUserId, cancellationToken);
            if (!AllowsRequest(targetSettings.FriendRequestSettings, command.RequestType))
            {
                return new FriendSocialResult(FriendSocialStatus.RequestDisabled);
            }

            if (actorCounts.OutgoingRequests >= limits.MaxOutgoingRequests ||
                targetCounts.IncomingRequests >= limits.MaxIncomingRequests ||
                actorCounts.Friends >= limits.MaxFriends ||
                targetCounts.Friends >= limits.MaxFriends)
            {
                return new FriendSocialResult(FriendSocialStatus.LimitExceeded);
            }
        }

        if (command.Operation == FriendRelationshipOperation.Approve &&
            !before.IsFriend && transition.Snapshot.IsFriend &&
            (actorCounts.Friends >= limits.MaxFriends || targetCounts.Friends >= limits.MaxFriends))
        {
            return new FriendSocialResult(FriendSocialStatus.LimitExceeded);
        }

        var actorWasBlocked = command.Session.UserId == before.LowUserId
            ? before.LowUserBlocked
            : before.HighUserBlocked;
        if (command.Operation == FriendRelationshipOperation.ToggleOwnBlock &&
            !actorWasBlocked && actorCounts.OwnBlocks >= limits.MaxBlacklisted)
        {
            return new FriendSocialResult(FriendSocialStatus.LimitExceeded);
        }

        return null;
    }

    private static bool AllowsRequest(int setting, int requestType) => setting switch
    {
        0 => true,
        1 => requestType is 2 or 3 or 4,
        2 => requestType == 4,
        _ => false
    };

    private static FriendListSnapshot BuildListSnapshot(IReadOnlyList<FriendPublicUser> users) =>
        new(
            users.Where(user => user.FriendStatus == 5).ToArray(),
            users.Where(user => user.FriendStatus == 1).ToArray(),
            users.Where(user => user.FriendStatus == 2).ToArray(),
            users.Where(user => user.FriendStatus == 3).ToArray());

    private async Task<FriendListSnapshot> ReadListSnapshotAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long actorUserId,
        CancellationToken cancellationToken)
    {
        const string where =
            "relationship.is_friend OR relationship.requester_user_id = @actor_user_id " +
            "OR (relationship.low_user_id = @actor_user_id AND relationship.low_user_blocked) " +
            "OR (relationship.high_user_id = @actor_user_id AND relationship.high_user_blocked) " +
            "OR (relationship.requester_user_id = player.user_id)";
        var users = await ReadPublicUsersAsync(
            connection, transaction, actorUserId, where, null, "player.user_id", null, cancellationToken);
        return BuildListSnapshot(users);
    }

    internal static async Task<bool> IsAuthenticatedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        FriendSession session,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT 1
            FROM players
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
              AND device_uuid = @device_uuid
              AND is_created;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        AddSessionParameters(command, session);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<List<LockedPlayer>> ReadLockedPlayersAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long lowUserId,
        long highUserId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT user_id, is_created, access_token, session_id, device_uuid
            FROM players
            WHERE user_id IN (@low_user_id, @high_user_id)
            ORDER BY user_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("low_user_id", lowUserId);
        command.Parameters.AddWithValue("high_user_id", highUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var players = new List<LockedPlayer>(2);
        while (await reader.ReadAsync(cancellationToken))
        {
            players.Add(new LockedPlayer(
                reader.GetInt64(0),
                reader.GetBoolean(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4)));
        }

        return players;
    }

    private static async Task<LockedPlayer?> ReadLockedActorAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        FriendSession session,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT user_id, is_created, access_token, session_id, device_uuid
            FROM players
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
              AND device_uuid = @device_uuid
              AND is_created
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        AddSessionParameters(command, session);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new LockedPlayer(
                reader.GetInt64(0),
                reader.GetBoolean(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4))
            : null;
    }

    private static bool HasAuthenticatedActor(
        IReadOnlyList<LockedPlayer> players,
        FriendSession session) =>
        players.Any(player =>
            player.UserId == session.UserId &&
            player.IsCreated &&
            string.Equals(player.AccessToken, session.AccessToken, StringComparison.Ordinal) &&
            string.Equals(player.SessionId, session.SessionId, StringComparison.Ordinal) &&
            string.Equals(player.DeviceUuid, session.DeviceUuid, StringComparison.Ordinal));

    private static async Task<FriendRelationshipSnapshot> ReadPairForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long lowUserId,
        long highUserId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT requester_user_id, is_friend, low_user_blocked, high_user_blocked
            FROM friend_relationships
            WHERE low_user_id = @low_user_id
              AND high_user_id = @high_user_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("low_user_id", lowUserId);
        command.Parameters.AddWithValue("high_user_id", highUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new FriendRelationshipSnapshot(lowUserId, highUserId, null, false, false, false);
        }

        return new FriendRelationshipSnapshot(
            lowUserId,
            highUserId,
            reader.IsDBNull(0) ? null : reader.GetInt64(0),
            reader.GetBoolean(1),
            reader.GetBoolean(2),
            reader.GetBoolean(3));
    }

    private static async Task PersistPairAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        FriendRelationshipSnapshot snapshot,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        if (snapshot.RequesterUserId is null &&
            !snapshot.IsFriend &&
            !snapshot.LowUserBlocked &&
            !snapshot.HighUserBlocked)
        {
            const string deleteSql =
                "DELETE FROM friend_relationships WHERE low_user_id = @low_user_id AND high_user_id = @high_user_id;";
            await using var delete = new NpgsqlCommand(deleteSql, connection, transaction);
            delete.Parameters.AddWithValue("low_user_id", snapshot.LowUserId);
            delete.Parameters.AddWithValue("high_user_id", snapshot.HighUserId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        const string sql =
            """
            INSERT INTO friend_relationships (
                low_user_id, high_user_id, requester_user_id, is_friend,
                low_user_blocked, high_user_blocked, revision, updated_at)
            VALUES (
                @low_user_id, @high_user_id, @requester_user_id, @is_friend,
                @low_user_blocked, @high_user_blocked, @revision, @updated_at)
            ON CONFLICT (low_user_id, high_user_id) DO UPDATE
            SET requester_user_id = EXCLUDED.requester_user_id,
                is_friend = EXCLUDED.is_friend,
                low_user_blocked = EXCLUDED.low_user_blocked,
                high_user_blocked = EXCLUDED.high_user_blocked,
                revision = EXCLUDED.revision,
                updated_at = EXCLUDED.updated_at;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("low_user_id", snapshot.LowUserId);
        command.Parameters.AddWithValue("high_user_id", snapshot.HighUserId);
        command.Parameters.AddWithValue("requester_user_id", (object?)snapshot.RequesterUserId ?? DBNull.Value);
        command.Parameters.AddWithValue("is_friend", snapshot.IsFriend);
        command.Parameters.AddWithValue("low_user_blocked", snapshot.LowUserBlocked);
        command.Parameters.AddWithValue("high_user_blocked", snapshot.HighUserBlocked);
        command.Parameters.AddWithValue("revision", FriendRelationshipPolicy.Revision);
        command.Parameters.AddWithValue("updated_at", updatedAtUtc.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertSettingsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int profileSettings,
        int friendRequestSettings,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO friend_social_settings (
                user_id, profile_settings, friend_request_settings, updated_at)
            VALUES (@user_id, @profile_settings, @friend_request_settings, @updated_at)
            ON CONFLICT (user_id) DO UPDATE
            SET profile_settings = EXCLUDED.profile_settings,
                friend_request_settings = EXCLUDED.friend_request_settings,
                updated_at = EXCLUDED.updated_at;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("profile_settings", profileSettings);
        command.Parameters.AddWithValue("friend_request_settings", friendRequestSettings);
        command.Parameters.AddWithValue("updated_at", updatedAtUtc.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<FriendCounts> ReadCountsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT
                COUNT(*) FILTER (WHERE is_friend),
                COUNT(*) FILTER (WHERE requester_user_id = @user_id),
                COUNT(*) FILTER (WHERE requester_user_id IS NOT NULL AND requester_user_id <> @user_id),
                COUNT(*) FILTER (
                    WHERE (low_user_id = @user_id AND low_user_blocked)
                       OR (high_user_id = @user_id AND high_user_blocked))
            FROM friend_relationships
            WHERE low_user_id = @user_id OR high_user_id = @user_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new FriendCounts(
            Convert.ToInt32(reader.GetInt64(0)),
            Convert.ToInt32(reader.GetInt64(1)),
            Convert.ToInt32(reader.GetInt64(2)),
            Convert.ToInt32(reader.GetInt64(3)));
    }

    private static async Task<(int ProfileSettings, int FriendRequestSettings)> ReadSettingsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT profile_settings, friend_request_settings
            FROM friend_social_settings
            WHERE user_id = @user_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.GetInt32(0), reader.GetInt32(1))
            : (0, 0);
    }

    internal static async Task<IReadOnlyList<FriendPublicUser>> ReadPublicUsersAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long actorUserId,
        string whereClause,
        Action<NpgsqlCommand>? configure,
        string? orderBy,
        string? limitClause,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT
                player.user_id,
                player.user_name,
                player.alias_id,
                player.user_rank,
                player.favorite_unit_id,
                COALESCE(favorite.is_view_promotion, FALSE),
                player.last_login_at,
                (SELECT COUNT(*) FROM friend_relationships AS friend_count
                 WHERE friend_count.is_friend
                   AND (friend_count.low_user_id = player.user_id
                        OR friend_count.high_user_id = player.user_id)),
                (SELECT COUNT(*) FROM friend_relationships AS incoming_count
                 WHERE incoming_count.requester_user_id IS NOT NULL
                   AND incoming_count.requester_user_id <> player.user_id
                   AND (incoming_count.low_user_id = player.user_id
                        OR incoming_count.high_user_id = player.user_id)),
                COALESCE(settings.profile_settings, 0),
                COALESCE(settings.friend_request_settings, 0),
                CASE
                    WHEN player.user_id = @actor_user_id THEN 0
                    WHEN relationship.is_friend THEN 5
                    WHEN relationship.requester_user_id = @actor_user_id THEN 1
                    WHEN relationship.requester_user_id = player.user_id THEN 2
                    WHEN relationship.low_user_id = @actor_user_id
                         AND relationship.low_user_blocked THEN 3
                    WHEN relationship.high_user_id = @actor_user_id
                         AND relationship.high_user_blocked THEN 3
                    ELSE 0
                END
            FROM players AS player
            LEFT JOIN player_units AS favorite
                ON favorite.user_id = player.user_id
               AND favorite.unit_id = player.favorite_unit_id
            LEFT JOIN friend_social_settings AS settings
                ON settings.user_id = player.user_id
            LEFT JOIN friend_relationships AS relationship
                ON relationship.low_user_id = LEAST(@actor_user_id, player.user_id)
               AND relationship.high_user_id = GREATEST(@actor_user_id, player.user_id)
            WHERE player.is_created
              AND ({whereClause})
            {(orderBy is null ? string.Empty : $"ORDER BY {orderBy}")}
            {limitClause ?? string.Empty};
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("actor_user_id", actorUserId);
        configure?.Invoke(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var users = new List<FriendPublicUser>();
        while (await reader.ReadAsync(cancellationToken))
        {
            users.Add(new FriendPublicUser(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetBoolean(5),
                reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                Convert.ToInt32(reader.GetInt64(7)),
                Convert.ToInt32(reader.GetInt64(8)),
                reader.GetInt32(9),
                reader.GetInt32(10),
                reader.GetInt32(11)));
        }

        return users;
    }

    private static void AddSessionParameters(NpgsqlCommand command, FriendSession session)
    {
        command.Parameters.AddWithValue("user_id", session.UserId);
        command.Parameters.AddWithValue("access_token", session.AccessToken);
        command.Parameters.AddWithValue("session_id", session.SessionId);
        command.Parameters.AddWithValue("device_uuid", session.DeviceUuid);
    }

    private static string NormalizeRoute(string route)
    {
        var normalized = route?.Trim().TrimStart('/') ?? string.Empty;
        if (normalized.StartsWith("api0000/", StringComparison.Ordinal))
        {
            normalized = normalized[8..];
        }
        else if (normalized.StartsWith("api/", StringComparison.Ordinal))
        {
            normalized = normalized[4..];
        }

        if (!normalized.StartsWith("friend/", StringComparison.Ordinal) || normalized.Length > 160)
        {
            throw new ArgumentException("The friend operation route is invalid.", nameof(route));
        }

        return normalized;
    }

    /// <summary>
    /// Resolves an idempotency key for a friend mutation.
    ///
    /// A random GUID made every network retry a *new* operation, so a dropped
    /// response could apply the same mutation twice. Deriving the key from the
    /// operation's content keeps retries replay-safe, matching the present-box
    /// and character-mission stores.
    /// </summary>
    private static string NewOperationIdIfMissing(string operationId, string contentKey) =>
        string.IsNullOrWhiteSpace(operationId)
            ? "legacy-friend:" + Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(contentKey)))[..32].ToLowerInvariant()
            : operationId;

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private sealed record LockedPlayer(
        long UserId, bool IsCreated, string AccessToken, string SessionId, string DeviceUuid);

    private sealed record FriendCounts(
        int Friends, int OutgoingRequests, int IncomingRequests, int OwnBlocks);
}
