using System.Collections.Concurrent;

namespace LostFlag.Server.Storage;

public sealed record AuditEventRecord(
    long EventId,
    Guid? ActorId,
    string Action,
    string ObjectType,
    string ObjectId,
    string? RequestId,
    string? Reason,
    string? BeforeSummary,
    string? AfterSummary,
    DateTimeOffset CreatedAt);

public sealed class InMemoryAuditStore
{
    private readonly ConcurrentDictionary<long, AuditEventRecord> auditEvents = new();
    private long nextAuditId;

    public Task<AuditEventRecord> AppendAuditAsync(
        Guid? actorId,
        string action,
        string objectType,
        string objectId,
        string? requestId,
        string? reason,
        string? beforeSummary,
        string? afterSummary,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = Interlocked.Increment(ref nextAuditId);
        var record = new AuditEventRecord(
            id,
            actorId,
            action,
            objectType,
            objectId,
            requestId,
            reason,
            beforeSummary,
            afterSummary,
            DateTimeOffset.UtcNow);
        auditEvents[id] = record;
        return Task.FromResult(record);
    }
}
