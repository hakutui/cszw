using System.Threading.RateLimiting;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

public sealed class AuthenticatedAccountRateLimiter(IOptions<ServerProtectionOptions> options) : IDisposable
{
    private readonly PartitionedRateLimiter<long> limiter = PartitionedRateLimiter.Create<long, long>(
        userId => RateLimitPartition.GetTokenBucketLimiter(userId, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = options.Value.AccountBurst,
            TokensPerPeriod = options.Value.AccountTokensPerTenSeconds,
            ReplenishmentPeriod = TimeSpan.FromSeconds(10),
            AutoReplenishment = true,
            QueueLimit = 0
        }));

    public void Check(ProtocolRequest request)
    {
        if (!options.Value.Enabled || request.Player is null) return;
        // Only an authenticated database identity can allocate an account partition.
        using var lease = limiter.AttemptAcquire(request.Player.UserId);
        if (!lease.IsAcquired) throw new ProtocolException("rate_limited", "请求过于频繁，请稍后再试。");
    }

    public void Dispose() => limiter.Dispose();
}
