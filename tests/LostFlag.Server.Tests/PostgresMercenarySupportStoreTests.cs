using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresMercenarySupportStoreTests
{
    [Fact]
    public async Task ResponseFailureRollsBackRowsAndOperationAndReplayPreservesFirstSnapshot()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var ids = await scope.SeedAsync(session.Id);
        var store = factory.Services.GetRequiredService<IMercenarySupportStore>();
        var original = Command(session, "original", new MercenarySupportSelection(1, 101, [new(1, ids[0])]));
        var saved = await store.SaveAsync(original, Response, CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Completed, saved.Status);
        var auth = Assert.Single((await store.ReadAsync(session.StoreSession, CancellationToken.None))!).AuthId;
        var changed = Command(session, "replace", new MercenarySupportSelection(1, 201, [new(1, ids[1])]));
        foreach (var (callback, invalidJson) in new (Func<IReadOnlyList<MercenarySupportRecord>, string>, bool)[]
        {
            (_ => throw new InvalidOperationException("intentional response failure"), false),
            (_ => "", true), (_ => "[]", false)
        })
        {
            if (invalidJson)
                await Assert.ThrowsAnyAsync<JsonException>(() => store.SaveAsync(changed, callback, CancellationToken.None));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(changed, callback, CancellationToken.None));
            Assert.Equal(auth, Assert.Single((await store.ReadAsync(session.StoreSession, CancellationToken.None))!).AuthId);
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='mercenary/start'", session.Id));
        }
        var completed = await store.SaveAsync(changed, Response, CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Completed, completed.Status);
        Assert.NotEqual(auth, Assert.Single((await store.ReadAsync(session.StoreSession, CancellationToken.None))!).AuthId);
        var replay = await store.SaveAsync(original, _ => throw new InvalidOperationException("replay must not rebuild"), CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Replayed, replay.Status);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(saved.ResponseJson!), JsonNode.Parse(replay.ResponseJson!)));
        // Historical replay is response-only, not reverting current support state.
        Assert.Equal(201, Assert.Single((await store.ReadAsync(session.StoreSession, CancellationToken.None))!).UnitId);
        var conflict = await store.SaveAsync(changed with { OperationId = original.OperationId }, Response, CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Conflict, conflict.Status);
        var invalid = await store.SaveAsync(changed with { RequestFingerprint = "not-canonical" }, Response, CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.InvalidSelection, invalid.Status);
        var unauthorized = session.StoreSession with { DeviceUuid = "another-device" };
        Assert.Null(await store.ReadAsync(unauthorized, CancellationToken.None));
        Assert.Equal(MercenarySupportStatus.Unauthorized,
            (await store.SaveAsync(changed with { Session = unauthorized }, Response, CancellationToken.None)).Status);
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='mercenary/start'", session.Id));
    }

    [Fact]
    public async Task StoreSerializesSameOperationAndIndependentReplacements()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var ids = await scope.SeedAsync(session.Id);
        var store = factory.Services.GetRequiredService<IMercenarySupportStore>();
        var command = Command(session, "simultaneous", new(1, 101, [new(1, ids[0])]), new(2, 201, [new(1, ids[1])]));
        var results = await Task.WhenAll(store.SaveAsync(command, Response, CancellationToken.None),
            store.SaveAsync(command, Response, CancellationToken.None));
        Assert.Single(results, result => result.Status == MercenarySupportStatus.Completed);
        Assert.Single(results, result => result.Status == MercenarySupportStatus.Replayed);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(results[0].ResponseJson!), JsonNode.Parse(results[1].ResponseJson!)));
        var swap = Command(session, "swap", new(1, 201, [new(1, ids[1])]), new(2, 101, [new(1, ids[0])]));
        var independent = await Task.WhenAll(store.SaveAsync(command with { OperationId = "fresh" }, Response, CancellationToken.None),
            store.SaveAsync(swap, Response, CancellationToken.None));
        Assert.All(independent, result => Assert.Equal(MercenarySupportStatus.Completed, result.Status));
        var persisted = Response((await store.ReadAsync(session.StoreSession, CancellationToken.None))!);
        Assert.Contains(independent, result => JsonNode.DeepEquals(JsonNode.Parse(persisted), JsonNode.Parse(result.ResponseJson!)));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='mercenary/start' AND state='completed'", session.Id));
    }

    private static MercenarySupportCommand Command(SupportTestSession session, string operation,
        params MercenarySupportSelection[] selections)
    {
        Assert.True(MercenarySupportPolicy.TryNormalize(selections, out var normalized));
        return new MercenarySupportCommand(session.StoreSession, normalized, operation,
            MercenarySupportPolicy.Fingerprint(normalized), DateTimeOffset.UtcNow);
    }

    private static string Response(IReadOnlyList<MercenarySupportRecord> rows) =>
        MercenarySupportFlowService.BuildResponse(1, rows, saving: true).ToJsonString();
}
