using System.Text.Json;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class ExpeditionItemUseStoreTests
{
    [Fact]
    public async Task InMemoryMixedItemsDebitEachKindAndReplayTheWholeBatch()
    {
        var (scope, states, now) = await MixedInMemoryAsync();
        var command = MixedCommand(states[0].UserId, now);
        var first = await scope.Store.UseItemsAsync(command, CancellationToken.None);
        var replay = await scope.Store.UseItemsAsync(command with
        {
            UsedAtUtc = now.AddDays(1),
            ResponseFactory = _ => throw new InvalidOperationException("Replay rebuilt the response.")
        }, CancellationToken.None);

        Assert.False(first.Replayed);
        Assert.True(replay.Replayed);
        Assert.Equal(first.ResponseJson, replay.ResponseJson);
        AssertMixedStates(states, await scope.Store.ListAsync(states[0].UserId, now, CancellationToken.None), now);
        AssertMixedBalances(await scope.Assets.GetAssetsAsync(states[0].UserId, CancellationToken.None));
    }

    [Theory]
    [InlineData("duplicate", "expedition_item_use_duplicate_target")]
    [InlineData("unsupported", "expedition_item_use_unsupported_item")]
    [InlineData("missing", "expedition_item_use_request_not_found")]
    [InlineData("foreign", "expedition_item_use_request_not_found")]
    [InlineData("completion_quantity", "expedition_item_use_excess_quantity")]
    [InlineData("insufficient_accelerators", "expedition_item_use_insufficient_item")]
    [InlineData("insufficient_completion", "expedition_item_use_insufficient_item")]
    public async Task InMemoryInvalidMixedBatchLeavesAllTargetsAndAssetsUnchanged(string scenario, string code)
    {
        var (scope, states, now) = await MixedInMemoryAsync();
        var user = states[0].UserId;
        var command = MixedCommand(user, now);
        var selections = command.Items.ToArray();
        if (scenario == "duplicate") selections[1] = selections[1] with { AuthId = user };
        if (scenario == "unsupported") selections[1] = selections[1] with { ItemId = 999 };
        if (scenario == "missing") selections[1] = selections[1] with { AuthId = user + 99 };
        if (scenario == "foreign")
        {
            await scope.Store.AcceptAsync(AcceptCommand(user + 99, now), CancellationToken.None);
            selections[1] = selections[1] with { AuthId = user + 99 };
        }
        if (scenario == "completion_quantity") selections[0] = selections[0] with { Amount = 2 };
        if (scenario.StartsWith("insufficient_", StringComparison.Ordinal))
        {
            var itemId = scenario == "insufficient_completion"
                ? ExpeditionItemUsePolicy.CompletionItemId : ExpeditionItemUsePolicy.AcceleratorItemId;
            var balance = await scope.Assets.GetAssetsAsync(user, CancellationToken.None);
            await scope.Assets.TransactAsync(new(user, "consume-test-stock", "stock", "test", itemId,
                [new(2201, itemId, -balance.Items.Single(item => item.ItemId == itemId).Amount)], "{}", now),
                CancellationToken.None);
        }
        var beforeAssets = await scope.Assets.GetAssetsAsync(user, CancellationToken.None);
        var error = await Assert.ThrowsAsync<ExpeditionStateException>(() => scope.Store.UseItemsAsync(
            command with { Items = selections }, CancellationToken.None));
        Assert.Equal(code, error.Code);
        Assert.Equal(states, (await scope.Store.ListAsync(user, now, CancellationToken.None)).ToArray());
        Assert.Equal(JsonSerializer.Serialize(beforeAssets),
            JsonSerializer.Serialize(await scope.Assets.GetAssetsAsync(user, CancellationToken.None)));
    }

    private static ExpeditionUseItemsCommand MixedCommand(long user, DateTimeOffset now) =>
        UseCommand(user, 1, "mixed-batch", now, "mixed-items") with
        {
            Items = [new(user, ExpeditionItemUsePolicy.CompletionItemId, 1),
                new(user + 1, ExpeditionItemUsePolicy.AcceleratorItemId, 1),
                new(user + 2, ExpeditionItemUsePolicy.AcceleratorItemId, 2)]
        };

    private static async Task<(InMemoryScope Scope, ExpeditionRequestState[] States, DateTimeOffset Now)> MixedInMemoryAsync()
    {
        const long user = 61_050;
        var assets = new InMemoryBattleSettlementStore(initialAssetsFactory: _ => new(0, 0, 0,
            [new(ExpeditionItemUsePolicy.CompletionItemId, 2), new(ExpeditionItemUsePolicy.AcceleratorItemId, 5)]));
        var scope = new InMemoryScope(new InMemoryExpeditionStore(assets), assets);
        var now = new DateTimeOffset(2031, 2, 4, 0, 0, 0, TimeSpan.Zero);
        var accepted = await scope.Store.AcceptAsync(AcceptCommand(user, now), CancellationToken.None);
        // Seed two other persisted running trips; the compatibility AcceptAsync only creates the permanent offer.
        var field = typeof(InMemoryBattleSettlementStore).GetField("expeditionRequests",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var requests = Assert.IsType<Dictionary<(long UserId, long AuthId), ExpeditionRequestState>>(field.GetValue(assets));
        for (var i = 1; i <= 2; i++)
            requests[(user, user + i)] = accepted.State with
            { AuthId = user + i, RunId = Guid.NewGuid(), Position = i + 1, DeckId = i + 1 };
        return (scope, (await scope.Store.ListAsync(user, now, CancellationToken.None)).ToArray(), now);
    }

    private static void AssertMixedStates(IReadOnlyList<ExpeditionRequestState> before,
        IReadOnlyList<ExpeditionRequestState> after, DateTimeOffset now)
    {
        Assert.Equal(3, after.Count);
        var completed = after.Single(state => state.AuthId == before[0].UserId);
        Assert.Equal(ExpeditionLifecycleStatus.Claimable, completed.Status);
        Assert.Equal(now, completed.EndAtUtc);
        for (var i = 1; i <= 2; i++)
        {
            var state = after.Single(state => state.AuthId == before[0].UserId + i);
            Assert.Equal(ExpeditionLifecycleStatus.Running, state.Status);
            Assert.Equal(before.Single(row => row.AuthId == state.AuthId).EndAtUtc.AddHours(-i), state.EndAtUtc);
        }
    }

    private static void AssertMixedBalances(PlayerAssetBalances assets)
    {
        Assert.Equal(2, ItemCount(assets));
        Assert.Equal(1, assets.Items.Single(item => item.ItemId == ExpeditionItemUsePolicy.CompletionItemId).Amount);
    }
}
