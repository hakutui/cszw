namespace LostFlag.Server.Protocol;

/// <summary>
/// The single source of truth for the timestamps that cross the native client
/// boundary.
///
/// The protocol carries dates as <c>yyyy-MM-dd HH:mm:ss</c> in the JST business
/// offset, i.e. whole seconds only. Every value that leaves a response, and every
/// value a response is compared against, must go through this type: a timestamp
/// that keeps sub-second precision cannot round-trip through the client, and a
/// timestamp rendered in UTC lands nine hours off the client's expectation.
/// </summary>
public static class ProtocolTime
{
    /// <summary>
    /// The business offset used by every Master table and by the client's own
    /// date rendering. The server stores UTC; this converts at the boundary.
    /// </summary>
    public static readonly TimeSpan JapanOffset = TimeSpan.FromHours(9);

    /// <summary>
    /// Drops sub-second precision. The client can only echo whole seconds, so a
    /// comparison against a client-supplied watermark must use this first.
    /// </summary>
    public static DateTimeOffset TruncateToSecond(DateTimeOffset value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Offset);

    /// <summary>
    /// Renders a timestamp the way the client parses it, or an empty string for
    /// no value.
    /// </summary>
    public static string Format(DateTimeOffset? value) =>
        value is null
            ? string.Empty
            : value.Value.ToOffset(JapanOffset).ToString(
                ProtocolCodec.ServerTimeFormat,
                System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Renders a timestamp the client parses, falling back to the literal "0"
    /// that the client treats as "never".
    /// </summary>
    public static string FormatOrZero(DateTimeOffset? value) =>
        value is null ? "0" : Format(value);

    /// <summary>
    /// Parses a client-supplied protocol timestamp as JST whole seconds.
    /// </summary>
    public static bool TryParse(string? value, out DateTimeOffset utc)
    {
        utc = default;
        if (!DateTime.TryParseExact(
                value,
                ProtocolCodec.ServerTimeFormat,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None,
                out var parsed))
        {
            return false;
        }

        utc = new DateTimeOffset(
                DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified),
                JapanOffset)
            .ToUniversalTime();
        return true;
    }
}
