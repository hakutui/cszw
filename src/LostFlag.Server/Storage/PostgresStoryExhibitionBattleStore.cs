using Npgsql;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LostFlag.Server.Storage;

public sealed class PostgresStoryExhibitionBattleStore(IConfiguration configuration) : IStoryExhibitionBattleStore
{
    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public string ProviderName => "Postgres";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string readinessSql =
            """
            SELECT user_id, episode_id, exhibition_stage_id, state,
                   session_fingerprint, deck_json, start_request_fingerprint,
                   finish_request_fingerprint, stored_response_json, started_at,
                   finished_at, has_victory, first_victory_at
            FROM story_exhibition_battles LIMIT 0;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(readinessSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<StoryExhibitionBattleRecord?> GetAsync(
        long userId,
        int episodeId,
        int exhibitionStageId,
        CancellationToken cancellationToken)
    {
        ValidateIds(episodeId, exhibitionStageId);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            SELECT user_id, episode_id, exhibition_stage_id, has_victory, first_victory_at,
                   state, session_fingerprint, deck_json::text, start_request_fingerprint,
                   finish_request_fingerprint, stored_response_json, started_at, finished_at
            FROM story_exhibition_battles
            WHERE user_id = @user_id
              AND episode_id = @episode_id
              AND exhibition_stage_id = @exhibition_stage_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        AddKey(command, userId, episodeId, exhibitionStageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<bool> HasVictoryAsync(
        long userId,
        int episodeId,
        int exhibitionStageId,
        CancellationToken cancellationToken)
    {
        ValidateIds(episodeId, exhibitionStageId);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            "SELECT has_victory FROM story_exhibition_battles WHERE user_id = @user_id AND episode_id = @episode_id AND exhibition_stage_id = @exhibition_stage_id;";
        await using var command = new NpgsqlCommand(sql, connection);
        AddKey(command, userId, episodeId, exhibitionStageId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is bool result && result;
    }

    public async Task<StoryExhibitionBattleRecord?> GetCurrentAsync(
        long userId,
        string sessionId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            SELECT user_id, episode_id, exhibition_stage_id, has_victory, first_victory_at,
                   state, session_fingerprint, deck_json::text, start_request_fingerprint,
                   finish_request_fingerprint, stored_response_json, started_at, finished_at
            FROM story_exhibition_battles
            WHERE user_id = @user_id
              AND session_fingerprint = @session_fingerprint
              AND started_at > @expires_after
            ORDER BY started_at DESC
            LIMIT 1;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("session_fingerprint", ComputeSessionFingerprint(sessionId));
        command.Parameters.AddWithValue(
            "expires_after",
            nowUtc - StoryExhibitionBattleStages.AttemptLifetime);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<StoryExhibitionBattleStartResult> StartAsync(
        long userId,
        int episodeId,
        int exhibitionStageId,
        string sessionId,
        IReadOnlyList<StoryExhibitionDeckPosition> deck,
        string requestFingerprint,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken)
    {
        ValidateIds(episodeId, exhibitionStageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(deck);
        ValidateFingerprint(requestFingerprint);

        var sessionFingerprint = ComputeSessionFingerprint(sessionId);
        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            INSERT INTO story_exhibition_battles
                (user_id, episode_id, exhibition_stage_id, state, session_fingerprint,
                 deck_json, start_request_fingerprint, started_at)
            VALUES
                (@user_id, @episode_id, @exhibition_stage_id, 'pending', @session_fingerprint,
                 @deck_json::jsonb, @fingerprint, @started_at)
            ON CONFLICT (user_id, episode_id, exhibition_stage_id) DO UPDATE
            SET state = 'pending',
                session_fingerprint = EXCLUDED.session_fingerprint,
                deck_json = EXCLUDED.deck_json,
                start_request_fingerprint = EXCLUDED.start_request_fingerprint,
                finish_request_fingerprint = NULL,
                stored_response_json = NULL,
                started_at = EXCLUDED.started_at,
                finished_at = NULL
            WHERE story_exhibition_battles.session_fingerprint <> EXCLUDED.session_fingerprint
               OR story_exhibition_battles.start_request_fingerprint <> EXCLUDED.start_request_fingerprint
               OR story_exhibition_battles.started_at <= @expires_after
            RETURNING user_id, episode_id, exhibition_stage_id, has_victory, first_victory_at,
                      state, session_fingerprint, deck_json::text, start_request_fingerprint,
                      finish_request_fingerprint, stored_response_json, started_at, finished_at;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        AddKey(command, userId, episodeId, exhibitionStageId);
        command.Parameters.AddWithValue("session_fingerprint", sessionFingerprint);
        command.Parameters.AddWithValue("deck_json", JsonSerializer.Serialize(deck));
        command.Parameters.AddWithValue("fingerprint", requestFingerprint);
        command.Parameters.AddWithValue("started_at", startedAtUtc);
        command.Parameters.AddWithValue(
            "expires_after",
            startedAtUtc - StoryExhibitionBattleStages.AttemptLifetime);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            var replayed = await GetAsync(userId, episodeId, exhibitionStageId, cancellationToken)
                ?? throw new InvalidOperationException("Story exhibition battle start could not be persisted.");
            return new StoryExhibitionBattleStartResult(StoryExhibitionBattleStartStatus.Replayed, replayed);
        }

        return new StoryExhibitionBattleStartResult(StoryExhibitionBattleStartStatus.Started, Read(reader));
    }

    public async Task<StoryExhibitionBattleFinishResult> FinishVictoryAsync(
        long userId,
        int episodeId,
        int exhibitionStageId,
        string sessionId,
        string requestFingerprint,
        string responseJson,
        DateTimeOffset finishedAtUtc,
        CancellationToken cancellationToken)
    {
        ValidateIds(episodeId, exhibitionStageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ValidateFingerprint(requestFingerprint);
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new ArgumentException("A non-empty response JSON is required.", nameof(responseJson));
        }

        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            UPDATE story_exhibition_battles
            SET state = 'victory',
                has_victory = TRUE,
                first_victory_at = COALESCE(first_victory_at, @finished_at),
                finish_request_fingerprint = @fingerprint,
                stored_response_json = @response,
                finished_at = @finished_at
            WHERE user_id = @user_id
              AND episode_id = @episode_id
              AND exhibition_stage_id = @exhibition_stage_id
              AND state = 'pending'
              AND session_fingerprint = @session_fingerprint
              AND started_at > @expires_after
            RETURNING user_id, episode_id, exhibition_stage_id, has_victory, first_victory_at,
                      state, session_fingerprint, deck_json::text, start_request_fingerprint,
                      finish_request_fingerprint, stored_response_json, started_at, finished_at;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        AddKey(command, userId, episodeId, exhibitionStageId);
        command.Parameters.AddWithValue("session_fingerprint", ComputeSessionFingerprint(sessionId));
        command.Parameters.AddWithValue(
            "expires_after",
            finishedAtUtc - StoryExhibitionBattleStages.AttemptLifetime);
        command.Parameters.AddWithValue("fingerprint", requestFingerprint);
        command.Parameters.AddWithValue("response", responseJson);
        command.Parameters.AddWithValue("finished_at", finishedAtUtc);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                var victory = Read(reader);
                return new StoryExhibitionBattleFinishResult(
                    StoryExhibitionBattleFinishStatus.Victory,
                    victory,
                    victory.CurrentAttempt.StoredResponseJson);
            }
        }

        var current = await GetAsync(userId, episodeId, exhibitionStageId, cancellationToken);
        if (current is null ||
            current.CurrentAttempt.SessionFingerprint != ComputeSessionFingerprint(sessionId) ||
            finishedAtUtc - current.CurrentAttempt.StartedAtUtc >= StoryExhibitionBattleStages.AttemptLifetime)
        {
            return new StoryExhibitionBattleFinishResult(StoryExhibitionBattleFinishStatus.Missing, null, null);
        }

        var attempt = current.CurrentAttempt;
        var replayed = attempt.State == StoryExhibitionBattleState.Victory &&
                       string.Equals(attempt.FinishRequestFingerprint, requestFingerprint, StringComparison.Ordinal);
        return new StoryExhibitionBattleFinishResult(
            replayed ? StoryExhibitionBattleFinishStatus.Replayed : StoryExhibitionBattleFinishStatus.AlreadyFinished,
            current,
            replayed ? attempt.StoredResponseJson : null);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static void AddKey(NpgsqlCommand command, long userId, int episodeId, int exhibitionStageId)
    {
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("episode_id", episodeId);
        command.Parameters.AddWithValue("exhibition_stage_id", exhibitionStageId);
    }

    private static void ValidateIds(int episodeId, int exhibitionStageId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(episodeId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(exhibitionStageId);
    }

    private static StoryExhibitionBattleRecord Read(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetInt32(1),
        reader.GetInt32(2),
        reader.GetBoolean(3),
        reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
        new StoryExhibitionBattleAttempt(
            reader.GetString(5) == "victory" ? StoryExhibitionBattleState.Victory : StoryExhibitionBattleState.Pending,
            reader.GetString(6),
            JsonSerializer.Deserialize<StoryExhibitionDeckPosition[]>(reader.GetString(7)) ?? [],
            reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.GetFieldValue<DateTimeOffset>(11),
            reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12)));

    private static void ValidateFingerprint(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A request fingerprint is required.", nameof(value));
        }
    }

    private static string ComputeSessionFingerprint(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
