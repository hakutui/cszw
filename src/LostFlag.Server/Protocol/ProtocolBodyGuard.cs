using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Protocol;

/// <summary>
/// The native 7.4.0 client appends <c>user_id</c> and <c>uuid</c> to every request
/// body inside WebApiHelper's authenticated envelope, so they never appear in the
/// generated method signatures. A server-side check that counts the body's keys —
/// or rejects unknown ones — therefore has to let both through, or every real call
/// from the device fails with an <c>invalid_*_body</c> protocol error while a
/// hand-made probe body succeeds.
///
/// Native callers may omit either identity field independently (see
/// MercenarySupportFlowService), so these helpers treat both as optional.
/// Authorization always comes from the encrypted protocol header; endpoints that
/// additionally want the body identity to agree with the session read and compare
/// the fields themselves after this guard has run.
/// </summary>
internal static class ProtocolBodyGuard
{
    /// <summary>The common identity fields WebApiHelper injects into every body.</summary>
    internal static bool IsCommonIdentityKey(string key) => key is "user_id" or "uuid";

    /// <summary>The body's key count with the injected identity fields excluded.</summary>
    internal static int DomainKeyCount(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return body.Count(property => !IsCommonIdentityKey(property.Key));
    }

    /// <summary>True when the body carries a key that is neither an identity field nor expected.</summary>
    internal static bool HasUnexpectedKey(JsonObject body, Func<string, bool> isExpected)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(isExpected);
        return body.Any(property =>
            !IsCommonIdentityKey(property.Key) && !isExpected(property.Key));
    }

    /// <summary>Accepts the native Hanafuda discriminator in numeric form or as a numeric string.</summary>
    internal static bool HasValidHanafudaType(JsonObject body)
    {
        if (!body.TryGetPropertyValue("minigame_type", out var value)) return true;
        if (value is not JsonValue jsonValue) return false;
        if (jsonValue.TryGetValue<long>(out var number)) return number == 1;
        if (jsonValue.TryGetValue<int>(out var integer)) return integer == 1;
        return jsonValue.TryGetValue<string>(out var text) &&
            long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
            parsed == 1;
    }
}
