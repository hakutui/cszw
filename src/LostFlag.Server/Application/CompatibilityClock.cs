using LostFlag.Server.Configuration;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// The single source of "now" for every timestamp the native client counts
/// down against.
///
/// The protocol response header carries server_time resolved by
/// <see cref="EventCompatibilityTimeResolver"/>, which advances the configured
/// compatibility origin by the real time elapsed since the persisted clock
/// anchor. A projection that instead reads
/// <see cref="LostFlagOptions.CompatibilityServerTime"/> directly hands the
/// client a timestamp frozen at that origin, so the gap between the two grows
/// by one day for every day the deployment stays up. Every countdown derived
/// from such a timestamp goes negative, and the native client renders the
/// overflow as 99:59:59 — which is exactly what stamina refill and expedition
/// arrival did once the server had been running for more than four days.
/// Reading "now" from here keeps those projections on the header's clock.
/// </summary>
public sealed class CompatibilityClock(
    EventCompatibilitySnapshotAccessor snapshots,
    IOptions<LostFlagOptions> lostFlagOptions)
{
    /// <summary>
    /// The compatibility time of the protocol request currently being served.
    /// Falls back to the configured origin outside a request (background jobs,
    /// tests), which is the behaviour every caller had before this type existed.
    /// </summary>
    public DateTimeOffset Now =>
        snapshots.Current?.ServerTime ?? lostFlagOptions.Value.CompatibilityServerTime;
}
