using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresExpeditionStore
{
    // The caller owns the player asset and expedition locks and commits this
    // with the ledger, growth and immutable response. Failed claims roll back.
    internal static async Task<IReadOnlyList<RedWhiteExpeditionRewards.Reward>>
        GrantPermanentExpeditionDrawingsAsync(NpgsqlConnection c, NpgsqlTransaction t,
            ExpeditionRequestState state, Guid runId,
            IReadOnlyList<RedWhiteExpeditionRewards.Reward> rewards,
            DateTimeOffset now, CancellationToken ct)
    {
        var projected = rewards.Where(reward =>
            !ExpeditionDrawingSelectionPolicy.IsDisabled(reward.AnyType, reward.AnyId)).ToArray();
        for (var i = 0; i < projected.Length; i++)
        {
            var reward = projected[i];
            if (reward.AnyType != 2202) continue;
            if (reward.Amount != 1)
                throw new InvalidOperationException("An expedition drawing drop must have amount one.");
            var auth = await GrantSpecializedDrawingAsync(c, t, state.UserId, reward.AnyId,
                $"expedition:{runId:D}", i + 1, now, ct);
            projected[i] = reward with { GrantedAuthId = auth };
        }
        return projected;
    }
}
