using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace LostFlag.Server.Storage;

public sealed class InMemoryStoryExhibitionBattleStore : IStoryExhibitionBattleStore
{
    private readonly ConcurrentDictionary<(long UserId, int EpisodeId, int ExhibitionStageId), StoryExhibitionBattleRecord> records = new();

    public string ProviderName => "InMemory";

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<StoryExhibitionBattleRecord?> GetAsync(
        long userId,
        int episodeId,
        int exhibitionStageId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateIds(episodeId, exhibitionStageId);
        records.TryGetValue((userId, episodeId, exhibitionStageId), out var record);
        return Task.FromResult(record);
    }

    public async Task<bool> HasVictoryAsync(
        long userId,
        int episodeId,
        int exhibitionStageId,
        CancellationToken cancellationToken)
    {
        var record = await GetAsync(userId, episodeId, exhibitionStageId, cancellationToken);
        return record?.HasVictory == true;
    }

    public Task<StoryExhibitionBattleRecord?> GetCurrentAsync(
        long userId,
        string sessionId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var sessionFingerprint = ComputeSessionFingerprint(sessionId);
        var record = records.Values
            .Where(value => value.UserId == userId &&
                            value.CurrentAttempt.SessionFingerprint == sessionFingerprint &&
                            nowUtc - value.CurrentAttempt.StartedAtUtc < StoryExhibitionBattleStages.AttemptLifetime)
            .OrderByDescending(value => value.CurrentAttempt.StartedAtUtc)
            .FirstOrDefault();
        return Task.FromResult(record);
    }

    public Task<StoryExhibitionBattleStartResult> StartAsync(
        long userId,
        int episodeId,
        int exhibitionStageId,
        string sessionId,
        IReadOnlyList<StoryExhibitionDeckPosition> deck,
        string requestFingerprint,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateIds(episodeId, exhibitionStageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(deck);
        ValidateFingerprint(requestFingerprint);

        var key = (userId, episodeId, exhibitionStageId);
        var sessionFingerprint = ComputeSessionFingerprint(sessionId);
        while (true)
        {
            if (records.TryGetValue(key, out var existing))
            {
                var attempt = existing.CurrentAttempt;
                if (attempt.SessionFingerprint == sessionFingerprint &&
                    startedAtUtc - attempt.StartedAtUtc < StoryExhibitionBattleStages.AttemptLifetime &&
                    string.Equals(attempt.StartRequestFingerprint, requestFingerprint, StringComparison.Ordinal))
                {
                    return Task.FromResult(new StoryExhibitionBattleStartResult(
                        StoryExhibitionBattleStartStatus.Replayed,
                        existing));
                }

                var restarted = existing with
                {
                    CurrentAttempt = new StoryExhibitionBattleAttempt(
                        StoryExhibitionBattleState.Pending,
                        sessionFingerprint,
                        deck.ToArray(),
                        requestFingerprint,
                        null,
                        null,
                        startedAtUtc,
                        null)
                };
                if (records.TryUpdate(key, restarted, existing))
                {
                    return Task.FromResult(new StoryExhibitionBattleStartResult(
                        StoryExhibitionBattleStartStatus.Started,
                        restarted));
                }

                continue;
            }

            var created = new StoryExhibitionBattleRecord(
                userId,
                episodeId,
                exhibitionStageId,
                false,
                null,
                new StoryExhibitionBattleAttempt(
                    StoryExhibitionBattleState.Pending,
                    sessionFingerprint,
                    deck.ToArray(),
                    requestFingerprint,
                    null,
                    null,
                    startedAtUtc,
                    null));
            if (records.TryAdd(key, created))
            {
                return Task.FromResult(new StoryExhibitionBattleStartResult(
                    StoryExhibitionBattleStartStatus.Started,
                    created));
            }
        }
    }

    public Task<StoryExhibitionBattleFinishResult> FinishVictoryAsync(
        long userId,
        int episodeId,
        int exhibitionStageId,
        string sessionId,
        string requestFingerprint,
        string responseJson,
        DateTimeOffset finishedAtUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateIds(episodeId, exhibitionStageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ValidateFingerprint(requestFingerprint);
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new ArgumentException("A non-empty response JSON is required.", nameof(responseJson));
        }

        var key = (userId, episodeId, exhibitionStageId);
        var sessionFingerprint = ComputeSessionFingerprint(sessionId);
        while (true)
        {
            if (!records.TryGetValue(key, out var existing))
            {
                return Task.FromResult(new StoryExhibitionBattleFinishResult(
                    StoryExhibitionBattleFinishStatus.Missing,
                    null,
                    null));
            }

            var attempt = existing.CurrentAttempt;
            if (attempt.SessionFingerprint != sessionFingerprint)
            {
                return Task.FromResult(new StoryExhibitionBattleFinishResult(
                    StoryExhibitionBattleFinishStatus.Missing,
                    null,
                    null));
            }

            if (finishedAtUtc - attempt.StartedAtUtc >= StoryExhibitionBattleStages.AttemptLifetime)
            {
                return Task.FromResult(new StoryExhibitionBattleFinishResult(
                    StoryExhibitionBattleFinishStatus.Missing,
                    null,
                    null));
            }

            if (attempt.State == StoryExhibitionBattleState.Victory)
            {
                return Task.FromResult(new StoryExhibitionBattleFinishResult(
                    string.Equals(attempt.FinishRequestFingerprint, requestFingerprint, StringComparison.Ordinal)
                        ? StoryExhibitionBattleFinishStatus.Replayed
                        : StoryExhibitionBattleFinishStatus.AlreadyFinished,
                    existing,
                    string.Equals(attempt.FinishRequestFingerprint, requestFingerprint, StringComparison.Ordinal)
                        ? attempt.StoredResponseJson
                        : null));
            }

            var victory = existing with
            {
                HasVictory = true,
                FirstVictoryAtUtc = existing.FirstVictoryAtUtc ?? finishedAtUtc,
                CurrentAttempt = attempt with
                {
                    State = StoryExhibitionBattleState.Victory,
                    FinishRequestFingerprint = requestFingerprint,
                    StoredResponseJson = responseJson,
                    FinishedAtUtc = finishedAtUtc
                }
            };
            if (records.TryUpdate(key, victory, existing))
            {
                return Task.FromResult(new StoryExhibitionBattleFinishResult(
                    StoryExhibitionBattleFinishStatus.Victory,
                    victory,
                    responseJson));
            }
        }
    }

    private static void ValidateFingerprint(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A request fingerprint is required.", nameof(value));
        }
    }

    private static void ValidateIds(int episodeId, int exhibitionStageId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(episodeId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(exhibitionStageId);
    }

    private static string ComputeSessionFingerprint(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
