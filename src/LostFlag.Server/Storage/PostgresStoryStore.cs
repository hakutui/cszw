using LostFlag.Server.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LostFlag.Server.Storage;

public sealed class PostgresStoryStore(
    IConfiguration configuration,
    IOptions<StoryOptions>? storyOptionsAccessor = null,
    IOptions<EventOptions>? eventOptionsAccessor = null,
    RecoveredEventStoryArchive? eventStoryArchive = null,
    IPlayerAssetTransactionStore? assetTransactionStore = null) : IStoryStore
{
    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
    private readonly StoryOptions storyOptions =
        storyOptionsAccessor?.Value ?? new StoryOptions();
    private readonly EventOptions eventOptions =
        eventOptionsAccessor?.Value ?? new EventOptions();
    private readonly IReadOnlySet<int> publishedEpisodeIds =
        StoryPublicationPolicy.GetPublishedEpisodeIds(
            storyOptionsAccessor?.Value ?? new StoryOptions(),
            eventOptionsAccessor?.Value ?? new EventOptions(),
            eventStoryArchive);
    private readonly int[] catalogEpisodeIds =
        RecoveredStoryCatalog.GetEpisodeIds(eventStoryArchive);
    private readonly SemaphoreSlim chapterCacheGate = new(1, 1);
    private IReadOnlyList<StoryChapter>? chapterCache;

    public string ProviderName => "Postgres";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var readiness = new NpgsqlCommand(
                         """
                         SELECT chapter_id, title, is_released
                         FROM story_chapters LIMIT 0;
                         SELECT episode_id, chapter_id, story_data_key, sort_order,
                                title, is_released
                         FROM story_episodes LIMIT 0;
                         SELECT user_id, episode_id, checkpoint, is_completed,
                                completed_at, updated_at
                         FROM story_progress LIMIT 0;
                         """,
                         connection,
                         transaction))
        {
            await readiness.ExecuteNonQueryAsync(cancellationToken);
        }

        await SeedCatalogAsync(connection, transaction, cancellationToken);

        const string publishSql =
            """
            UPDATE story_episodes
            SET is_released = episode_id = ANY(@published_episode_ids);
            UPDATE story_chapters c
            SET is_released = EXISTS (
                SELECT 1
                FROM story_episodes e
                WHERE e.chapter_id = c.chapter_id AND e.is_released);
            """;
        await using (var publishCommand = new NpgsqlCommand(
                         publishSql,
                         connection,
                         transaction))
        {
            publishCommand.Parameters.AddWithValue(
                "published_episode_ids",
                publishedEpisodeIds.ToArray());
            await publishCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        Volatile.Write(ref chapterCache, null);
    }

    public async Task<IReadOnlyList<StoryChapter>> ListChaptersAsync(
        CancellationToken cancellationToken)
    {
        var cached = Volatile.Read(ref chapterCache);
        if (cached is not null)
        {
            return cached;
        }

        await chapterCacheGate.WaitAsync(cancellationToken);
        try
        {
            cached = chapterCache;
            if (cached is not null)
            {
                return cached;
            }

            cached = await LoadChaptersAsync(cancellationToken);
            Volatile.Write(ref chapterCache, cached);
            return cached;
        }
        finally
        {
            chapterCacheGate.Release();
        }
    }

    private async Task<IReadOnlyList<StoryChapter>> LoadChaptersAsync(
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            SELECT c.chapter_id, c.title, c.is_released,
                   e.episode_id, e.chapter_id, e.story_data_key, e.sort_order,
                   e.title, e.is_released
            FROM story_chapters c
            LEFT JOIN story_episodes e ON e.chapter_id = c.chapter_id
            ORDER BY c.chapter_id, e.sort_order;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await ReadChaptersAsync(reader, cancellationToken);
    }

    public async Task<StoryChapter?> GetChapterAsync(
        int chapterId,
        CancellationToken cancellationToken)
    {
        if (!RecoveredStoryCatalog.ContainsChapter(chapterId, eventStoryArchive))
        {
            return null;
        }

        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            SELECT c.chapter_id, c.title, c.is_released,
                   e.episode_id, e.chapter_id, e.story_data_key, e.sort_order,
                   e.title, e.is_released
            FROM story_chapters c
            LEFT JOIN story_episodes e ON e.chapter_id = c.chapter_id
            WHERE c.chapter_id = @chapter_id
            ORDER BY e.sort_order;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("chapter_id", chapterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var chapters = await ReadChaptersAsync(reader, cancellationToken);
        return chapters.SingleOrDefault(chapter => chapter.ChapterId == chapterId);
    }

    public async Task<StoryEpisode?> GetEpisodeAsync(
        int episodeId,
        CancellationToken cancellationToken)
    {
        if (!RecoveredStoryCatalog.ContainsEpisode(episodeId, eventStoryArchive))
        {
            return null;
        }

        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            SELECT episode_id, chapter_id, story_data_key, sort_order, title, is_released
            FROM story_episodes WHERE episode_id = @episode_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("episode_id", episodeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ApplyPublicationGate(ReadEpisode(reader))
            : null;
    }

    public async Task<StoryProgress> CompleteEpisodeAsync(
        long userId,
        int episodeId,
        int checkpoint,
        PlayerAssetTransactionCommand? rewardTransaction,
        CancellationToken cancellationToken)
    {
        if (rewardTransaction is null)
        {
            return await SaveProgressAsync(
                userId,
                episodeId,
                checkpoint,
                completed: true,
                cancellationToken);
        }

        if (!RecoveredStoryCatalog.ContainsEpisode(episodeId, eventStoryArchive))
        {
            throw new ArgumentOutOfRangeException(
                nameof(episodeId),
                episodeId,
                "The episode is not part of the recovered story catalog.");
        }

        if (assetTransactionStore is not PostgresPlayerAssetStore postgresAssets ||
            rewardTransaction.UserId != userId ||
            rewardTransaction.SourceId != episodeId)
        {
            throw new InvalidOperationException(
                "The PostgreSQL story reward transaction is not available for this episode.");
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var reward = await postgresAssets.TransactInTransactionAsync(
            connection,
            transaction,
            rewardTransaction,
            cancellationToken);
        if (reward.Status is not PlayerAssetTransactionStatus.Completed and
            not PlayerAssetTransactionStatus.Replayed)
        {
            throw new InvalidOperationException(
                $"Story reward {episodeId} could not be settled: {reward.Status}.");
        }

        var progress = await SaveProgressAsync(
            connection,
            transaction,
            userId,
            episodeId,
            checkpoint,
            completed: true,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return progress;
    }

    public async Task<IReadOnlyList<StoryProgress>> ListProgressAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            SELECT user_id, episode_id, checkpoint, is_completed, completed_at, updated_at
            FROM story_progress
            WHERE user_id = @user_id
              AND episode_id = ANY(@catalog_episode_ids)
            ORDER BY episode_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue(
            "catalog_episode_ids",
            catalogEpisodeIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<StoryProgress>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadProgress(reader));
        }

        return result;
    }

    public async Task<StoryProgress?> GetProgressAsync(
        long userId,
        int episodeId,
        CancellationToken cancellationToken)
    {
        if (!RecoveredStoryCatalog.ContainsEpisode(episodeId, eventStoryArchive))
        {
            return null;
        }

        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            SELECT user_id, episode_id, checkpoint, is_completed, completed_at, updated_at
            FROM story_progress WHERE user_id = @user_id AND episode_id = @episode_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("episode_id", episodeId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadProgress(reader) : null;
    }

    public async Task<StoryProgress> SaveProgressAsync(
        long userId,
        int episodeId,
        int checkpoint,
        bool completed,
        CancellationToken cancellationToken)
    {
        if (!RecoveredStoryCatalog.ContainsEpisode(episodeId, eventStoryArchive))
        {
            throw new ArgumentOutOfRangeException(
                nameof(episodeId),
                episodeId,
                "The episode is not part of the recovered story catalog.");
        }

        await using var connection = await OpenAsync(cancellationToken);
        return await SaveProgressAsync(
            connection,
            transaction: null,
            userId,
            episodeId,
            checkpoint,
            completed,
            cancellationToken);
    }

    internal static async Task<StoryProgress> SaveProgressAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long userId,
        int episodeId,
        int checkpoint,
        bool completed,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO story_progress
                (user_id, episode_id, checkpoint, is_completed, completed_at, updated_at)
            VALUES
                (@user_id, @episode_id, @checkpoint, @completed,
                 CASE WHEN @completed THEN NOW() ELSE NULL END, NOW())
            ON CONFLICT (user_id, episode_id) DO UPDATE SET
                checkpoint = GREATEST(story_progress.checkpoint, EXCLUDED.checkpoint),
                is_completed = story_progress.is_completed OR EXCLUDED.is_completed,
                completed_at = CASE
                    WHEN story_progress.completed_at IS NOT NULL THEN story_progress.completed_at
                    WHEN EXCLUDED.is_completed THEN EXCLUDED.completed_at
                    ELSE NULL
                END,
                updated_at = NOW()
            RETURNING user_id, episode_id, checkpoint, is_completed, completed_at, updated_at;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("episode_id", episodeId);
        command.Parameters.AddWithValue("checkpoint", checkpoint);
        command.Parameters.AddWithValue("completed", completed);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Story progress could not be saved.");
        }

        return ReadProgress(reader);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private async Task SeedCatalogAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        foreach (var chapter in RecoveredStoryCatalog.Build(eventStoryArchive: eventStoryArchive))
        {
            const string chapterSql =
                """
                INSERT INTO story_chapters (chapter_id, title, is_released)
                VALUES (@chapter_id, @title, FALSE)
                ON CONFLICT (chapter_id) DO UPDATE SET
                    title = EXCLUDED.title,
                    is_released = FALSE;
                """;
            await using (var chapterCommand = new NpgsqlCommand(
                             chapterSql,
                             connection,
                             transaction))
            {
                chapterCommand.Parameters.AddWithValue("chapter_id", chapter.ChapterId);
                chapterCommand.Parameters.AddWithValue("title", chapter.Title);
                await chapterCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var episode in chapter.Episodes)
            {
                const string episodeSql =
                    """
                    INSERT INTO story_episodes
                        (episode_id, chapter_id, story_data_key, sort_order, title, is_released)
                    VALUES
                        (@episode_id, @chapter_id, @story_data_key, @sort_order, @title, FALSE)
                    ON CONFLICT (episode_id) DO UPDATE SET
                        chapter_id = EXCLUDED.chapter_id,
                        story_data_key = EXCLUDED.story_data_key,
                        sort_order = EXCLUDED.sort_order,
                        title = EXCLUDED.title,
                        is_released = FALSE;
                    """;
                await using var episodeCommand = new NpgsqlCommand(
                    episodeSql,
                    connection,
                    transaction);
                episodeCommand.Parameters.AddWithValue("episode_id", episode.EpisodeId);
                episodeCommand.Parameters.AddWithValue("chapter_id", episode.ChapterId);
                episodeCommand.Parameters.AddWithValue("story_data_key", episode.StoryDataKey);
                episodeCommand.Parameters.AddWithValue("sort_order", episode.SortOrder);
                episodeCommand.Parameters.AddWithValue("title", episode.Title);
                await episodeCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    private async Task<IReadOnlyList<StoryChapter>> ReadChaptersAsync(
        NpgsqlDataReader reader,
        CancellationToken cancellationToken)
    {
        var chapters = new Dictionary<int, (string Title, bool Released, List<StoryEpisode> Episodes)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var chapterId = reader.GetInt32(0);
            if (!chapters.TryGetValue(chapterId, out var chapter))
            {
                chapter = (reader.GetString(1), reader.GetBoolean(2), []);
            }

            if (!reader.IsDBNull(3))
            {
                chapter.Episodes.Add(ReadEpisode(reader, 3));
            }

            chapters[chapterId] = chapter;
        }

        return chapters
            .Where(pair => RecoveredStoryCatalog.ContainsChapter(pair.Key, eventStoryArchive))
            .OrderBy(pair => pair.Key)
            .Select(pair =>
            {
                var episodes = pair.Value.Episodes
                    .Where(episode => RecoveredStoryCatalog.ContainsEpisode(episode.EpisodeId, eventStoryArchive))
                    .Select(ApplyPublicationGate)
                    .ToArray();
                return new StoryChapter(
                    pair.Key,
                    pair.Value.Title,
                    episodes.Any(episode => episode.IsReleased),
                    episodes);
            })
            .ToArray();
    }

    private static StoryEpisode ReadEpisode(NpgsqlDataReader reader, int offset = 0) =>
        new(
            reader.GetInt32(offset),
            reader.GetInt32(offset + 1),
            reader.GetString(offset + 2),
            reader.GetInt32(offset + 3),
            reader.GetString(offset + 4),
            reader.GetBoolean(offset + 5));

    private StoryEpisode ApplyPublicationGate(StoryEpisode episode) =>
        episode with
        {
            IsReleased = publishedEpisodeIds.Contains(episode.EpisodeId)
        };

    private static StoryProgress ReadProgress(NpgsqlDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetBoolean(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
            reader.GetFieldValue<DateTimeOffset>(5));
}
