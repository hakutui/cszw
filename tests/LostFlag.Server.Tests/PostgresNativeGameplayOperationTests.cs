using LostFlag.Server.Storage;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresNativeGameplayOperationTests
{
    [Fact]
    public async Task NativeRetryExpiresAndIsInvalidatedByTheNextMutationOrSession()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var session = new FriendSession(63020, "token", "session", "device");
        var now = DateTimeOffset.UtcNow;
        var first = await RunAsync(scope, session, "start", "deck1", now);
        Assert.Equal(first, await RunAsync(scope, session, "start", "deck1", now.AddMilliseconds(-20)));
        Assert.Equal(first, await RunAsync(scope, session, "start", "deck1", now.AddSeconds(15)));
        var expired = await RunAsync(scope, session, "start", "deck1", now.AddSeconds(16));
        Assert.NotEqual(first, expired);
        await RunAsync(scope, session, "finish", "result", now.AddSeconds(16));
        var nextBattle = await RunAsync(scope, session, "start", "deck1", now.AddSeconds(16));
        Assert.NotEqual(expired, nextBattle);
        var newSession = await RunAsync(scope, session with { SessionId = "relogin" },
            "start", "deck1", now.AddSeconds(16));
        Assert.NotEqual(nextBattle, newSession);
        await RunAsync(scope, session, "finish", "result", now.AddSeconds(16), "explicit-finish");
        Assert.NotEqual(nextBattle, await RunAsync(scope, session, "start", "deck1", now.AddSeconds(16)));
    }

    [Fact]
    public async Task RolledBackMutationDoesNotInvalidateTheLastSuccessfulNativeReceipt()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var session = new FriendSession(63021, "token", "session", "device");
        var now = DateTimeOffset.UtcNow;
        var first = await RunAsync(scope, session, "start", "deck1", now);
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, session.UserId, CancellationToken.None);
            await PostgresNativeGameplayOperation.ResolveAsync(connection, transaction, session,
                "test", "finish", null, "result", now, CancellationToken.None);
            await transaction.RollbackAsync();
        }
        Assert.Equal(first, await RunAsync(scope, session, "start", "deck1", now));
    }

    [Theory]
    [InlineData("totalwar_commit_score", true)]
    [InlineData("totalwar_commit_score_skip", false)]
    public async Task OnlyConfirmationKeepsReceiptAcrossLongDelays(string route, bool confirmation)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var session = new FriendSession(63022, "token", "session", "device");
        var now = DateTimeOffset.UtcNow;
        var first = await RunAsync(scope, session, route, "body", now, group: "totalwar");
        var delayed = await RunAsync(scope, session, route, "body", now.AddHours(2), group: "totalwar");
        Assert.Equal(confirmation, first == delayed);
        var changed = await RunAsync(scope, session, route, "changed", now.AddHours(2), group: "totalwar");
        Assert.NotEqual(delayed, changed);
        var relogin = await RunAsync(scope, session with { SessionId = "relogin" },
            route, "changed", now.AddHours(2), group: "totalwar");
        Assert.NotEqual(changed, relogin);
    }

    [Fact]
    public async Task RescueFinishReceiptRequiresSameSessionCommissionAttemptAndBody()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var session = new FriendSession(63023, "token", "session", "device");
        var now = DateTimeOffset.UtcNow;
        var first = await RunAsync(scope, session, "battle_finish", "body", now, group: "rescue", scopeId: "auth1:attempt1");
        Assert.Equal(first, await RunAsync(scope, session, "battle_finish", "body", now.AddHours(2), group: "rescue", scopeId: "auth1:attempt1"));
        var nextAttempt = await RunAsync(scope, session, "battle_finish", "body", now.AddHours(2), group: "rescue", scopeId: "auth1:attempt2");
        Assert.NotEqual(first, nextAttempt);
        var nextRequest = await RunAsync(scope, session, "battle_finish", "body", now.AddHours(2), group: "rescue", scopeId: "auth2:attempt2");
        Assert.NotEqual(nextAttempt, nextRequest);
        Assert.NotEqual(nextRequest, await RunAsync(scope, session with { SessionId = "relogin" }, "battle_finish", "body", now.AddHours(2), group: "rescue", scopeId: "auth2:attempt2"));
        var changed = await RunAsync(scope, session, "battle_finish", "different", now.AddHours(2), group: "rescue", scopeId: "auth2:attempt2");
        Assert.NotEqual(nextRequest, changed);
        await RunAsync(scope, session, "save_decks", "deck", now.AddHours(2), group: "rescue");
        Assert.NotEqual(changed, await RunAsync(scope, session, "battle_finish", "different", now.AddHours(2), group: "rescue", scopeId: "auth2:attempt2"));
        var ordinary = await RunAsync(scope, session, "battle_start", "start", now.AddHours(2), group: "rescue", scopeId: "auth2:attempt2");
        Assert.NotEqual(ordinary, await RunAsync(scope, session, "battle_start", "start", now.AddHours(2).AddSeconds(16), group: "rescue", scopeId: "auth2:attempt2"));
    }

    private static async Task<string> RunAsync(MercenarySupportTestScope scope, FriendSession session,
        string route, string fingerprint, DateTimeOffset now, string? suppliedId = null, string group = "test", string? scopeId = null)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, session.UserId, CancellationToken.None);
        var id = await PostgresNativeGameplayOperation.ResolveAsync(connection, transaction,
            session, group, route, suppliedId, fingerprint, now, CancellationToken.None, scopeId);
        var claim = await PostgresPlayerOperationStore.ClaimAsync(connection, transaction, session.UserId,
            route, id, fingerprint, now, CancellationToken.None);
        if (claim.Status == PostgresPlayerOperationClaimStatus.Started)
            await PostgresPlayerOperationStore.CompleteAsync(connection, transaction, session.UserId,
                route, id, fingerprint, "{}", now, CancellationToken.None);
        else
            Assert.Equal(PostgresPlayerOperationClaimStatus.Replayed, claim.Status);
        await transaction.CommitAsync();
        return id;
    }
}
