using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed class PostgresTutorialGachaCompletionStore : ITutorialGachaCompletionStore
{
    private sealed record LockedTutorialCompletion(
        bool TutorialGachaPlayed,
        int IntroductionCheckpoint,
        bool RewardEligible,
        string? RewardRevision,
        DateTimeOffset? RewardGrantedAtUtc);

    private readonly string connectionString;
    private readonly IPlayerStore playerStore;
    private readonly PostgresPlayerAssetStore assetTransactions;
    private readonly Func<CancellationToken, Task>? afterAssetTransactionAsync;
    private readonly Func<CancellationToken, Task>? afterCommitAsync;

    public PostgresTutorialGachaCompletionStore(
        IConfiguration configuration,
        IPlayerStore playerStore,
        PostgresPlayerAssetStore assetTransactions)
        : this(configuration, playerStore, assetTransactions, null, null)
    {
    }

    internal PostgresTutorialGachaCompletionStore(
        IConfiguration configuration,
        IPlayerStore playerStore,
        PostgresPlayerAssetStore assetTransactions,
        Func<CancellationToken, Task>? afterAssetTransactionAsync,
        Func<CancellationToken, Task>? afterCommitAsync = null)
    {
        connectionString = configuration.GetConnectionString("LostFlag")
            ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
        this.playerStore = playerStore;
        this.assetTransactions = assetTransactions;
        this.afterAssetTransactionAsync = afterAssetTransactionAsync;
        this.afterCommitAsync = afterCommitAsync;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string readinessSql =
            """
            SELECT tutorial_completion_reward_eligible,
                   tutorial_completion_reward_revision,
                   tutorial_completion_reward_granted_at
            FROM players
            LIMIT 0;
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(readinessSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<TutorialGachaRewardCompletion> CompleteAsync(
        TutorialGachaCompletionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        TutorialCompletionRewardPolicy.RequireCurrentRewardRevision(request.RewardRevision);
        if (string.IsNullOrWhiteSpace(request.AccessToken) ||
            string.IsNullOrWhiteSpace(request.SessionId) ||
            string.IsNullOrWhiteSpace(request.DeviceUuid))
        {
            return TutorialGachaRewardCompletion.Unauthorized();
        }

        var authorizedPlayer = await playerStore.GetAuthorizedAsync(
            request.UserId,
            request.AccessToken,
            request.SessionId,
            requireSessionId: true,
            cancellationToken);
        if (authorizedPlayer is null ||
            !string.Equals(
                authorizedPlayer.DeviceUuid,
                request.DeviceUuid,
                StringComparison.Ordinal))
        {
            return TutorialGachaRewardCompletion.Unauthorized();
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // Login and every economy mutation take the asset lock before players.
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, request.UserId, cancellationToken);

        var locked = await ReadLockedSessionAsync(
            connection,
            transaction,
            request,
            cancellationToken);
        if (locked is null)
        {
            return TutorialGachaRewardCompletion.Unauthorized();
        }

        var firstCompletion =
            !locked.TutorialGachaPlayed &&
            locked.IntroductionCheckpoint < TutorialProgress.CompatibilityPostGachaCheckpoint;
        var shouldRecordReward = locked.RewardEligible &&
            locked.RewardRevision is null &&
            locked.RewardGrantedAtUtc is null;
        var rewardGranted = false;
        if (shouldRecordReward)
        {
            var settlement = await assetTransactions.TransactInTransactionAsync(
                connection,
                transaction,
                TutorialCompletionRewardPolicy.CreateTransaction(
                    request.UserId,
                    request.RewardRevision,
                    request.RequestedAtUtc),
                cancellationToken);
            if (settlement.Status is not PlayerAssetTransactionStatus.Completed and
                not PlayerAssetTransactionStatus.Replayed)
            {
                throw new InvalidOperationException(
                    $"Tutorial completion reward could not be settled: {settlement.Status}.");
            }
            rewardGranted = settlement.Status == PlayerAssetTransactionStatus.Completed;

            if (afterAssetTransactionAsync is not null)
            {
                await afterAssetTransactionAsync(cancellationToken);
            }
        }

        await UpdateTutorialStateAsync(
            connection,
            transaction,
            request,
            shouldRecordReward,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (afterCommitAsync is not null)
        {
            await afterCommitAsync(cancellationToken);
        }

        var refreshed = authorizedPlayer with
        {
            IntroductionCheckpoint = Math.Max(
                locked.IntroductionCheckpoint,
                TutorialProgress.CompatibilityPostGachaCheckpoint),
            TutorialGachaPlayed = true,
            TutorialCompletionRewardEligible = locked.RewardEligible,
            TutorialCompletionRewardRevision = shouldRecordReward
                ? request.RewardRevision
                : locked.RewardRevision,
            TutorialCompletionRewardGrantedAtUtc = shouldRecordReward
                ? request.RequestedAtUtc.ToUniversalTime()
                : locked.RewardGrantedAtUtc
        };
        return new TutorialGachaRewardCompletion(
            refreshed,
            firstCompletion,
            rewardGranted,
            true);
    }

    private static async Task<LockedTutorialCompletion?> ReadLockedSessionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TutorialGachaCompletionRequest request,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT tutorial_gacha_played,
                   introduction_checkpoint,
                   tutorial_completion_reward_eligible,
                   tutorial_completion_reward_revision,
                   tutorial_completion_reward_granted_at
            FROM players
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
              AND device_uuid = @device_uuid
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", request.UserId);
        command.Parameters.AddWithValue("access_token", request.AccessToken);
        command.Parameters.AddWithValue("session_id", request.SessionId);
        command.Parameters.AddWithValue("device_uuid", request.DeviceUuid);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var revisionOrdinal = reader.GetOrdinal("tutorial_completion_reward_revision");
        var grantedAtOrdinal = reader.GetOrdinal("tutorial_completion_reward_granted_at");
        return new LockedTutorialCompletion(
            reader.GetBoolean(reader.GetOrdinal("tutorial_gacha_played")),
            reader.GetInt32(reader.GetOrdinal("introduction_checkpoint")),
            reader.GetBoolean(reader.GetOrdinal("tutorial_completion_reward_eligible")),
            reader.IsDBNull(revisionOrdinal) ? null : reader.GetString(revisionOrdinal),
            reader.IsDBNull(grantedAtOrdinal)
                ? null
                : reader.GetFieldValue<DateTimeOffset>(grantedAtOrdinal));
    }

    private static async Task UpdateTutorialStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TutorialGachaCompletionRequest request,
        bool shouldRecordReward,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE players
            SET introduction_checkpoint = GREATEST(
                    introduction_checkpoint,
                    @post_gacha_checkpoint),
                tutorial_gacha_played = TRUE,
                tutorial_completion_reward_revision = CASE
                    WHEN @should_record_reward THEN @reward_revision
                    ELSE tutorial_completion_reward_revision
                END,
                tutorial_completion_reward_granted_at = CASE
                    WHEN @should_record_reward THEN @reward_granted_at
                    ELSE tutorial_completion_reward_granted_at
                END
            WHERE user_id = @user_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(
            "post_gacha_checkpoint",
            TutorialProgress.CompatibilityPostGachaCheckpoint);
        command.Parameters.AddWithValue("should_record_reward", shouldRecordReward);
        command.Parameters.AddWithValue("reward_revision", request.RewardRevision);
        command.Parameters.AddWithValue(
            "reward_granted_at",
            request.RequestedAtUtc.ToUniversalTime());
        command.Parameters.AddWithValue("user_id", request.UserId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Locked tutorial player update did not affect exactly one row.");
        }
    }
}
