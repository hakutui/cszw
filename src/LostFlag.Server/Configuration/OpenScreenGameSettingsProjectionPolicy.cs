using System.Globalization;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Configuration;

/// <summary>
/// <c>game_settings</c> the client reads on screens that are already open.
/// </summary>
/// <remarks>
/// <para>
/// This is the opposite case to <see cref="FeatureStartDateGameSettingsProjectionPolicy"/>. A
/// missing <c>*_start_date</c> gate keeps a backlog feature's entry point hidden, which is the
/// intended handling. A missing key on this list hides nothing — the screen is reachable either
/// way, <c>GameSettings.Get</c> hands it 0, and the screen misbehaves with the server looking
/// healthy.
/// </para>
/// <para>
/// Only keys that satisfy both conditions belong here: the zero reading demonstrably breaks a
/// screen that is already open, and the value has first-party backing. Everything else stays
/// absent, matching the rule <see cref="ProfileOptions.MaxProfileCommentTextElements"/> states —
/// an unconfigured limit stays closed rather than being inferred from Wiki or Master data.
/// </para>
/// </remarks>
public static class OpenScreenGameSettingsProjectionPolicy
{
    /// <summary>
    /// First id of the block this fixture claims. Every projection writes into the one shared
    /// <c>game_settings</c> array and the client keys it by id, so a duplicate id silently drops a
    /// setting on the device. 9801 is the feature-gate block, so this one starts at 9901.
    /// </summary>
    public const int FirstSettingId = 9901;

    /// <summary>
    /// Denominator the client divides <c>attribute_addition_value</c> by. This is
    /// <c>Config.RATE_MAX_VALUE</c>, which the shipped <c>libil2cpp.so</c> initialises to 10000
    /// (<c>Config..cctor</c> writes the constant pair at 0x1C/0x20 from the pool at 0xD244D0:
    /// <c>DOWNLOAD_TIME_OUT=60</c>, <c>RATE_MAX_VALUE=10000</c>). The client computes
    /// <c>rate = attribute_addition_value / RATE_MAX_VALUE</c> in basis points.
    /// </summary>
    public const int AttributeAdditionRateDenominator = 10_000;

    /// <summary>
    /// Attribute-advantage multiplier applied to team power, in basis points of
    /// <see cref="AttributeAdditionRateDenominator"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>DeckData.PlayerTeamPower</c> reads the key, divides it by
    /// <see cref="AttributeAdditionRateDenominator"/> and passes the quotient to
    /// <c>DeckData.AddAttributePower</c>, which <em>multiplies</em> the character's power by it:
    /// </para>
    /// <code>
    /// 0x22CFBE8  ldr   x21,[x19]    // the character's accumulated power
    /// 0x22CFC00  fcvt  d1, s8       // d1 = attribute_addition_value / RATE_MAX_VALUE
    /// 0x22CFC08  fmul  d0, d1, d0   // power *= rate
    /// 0x22CFC24  str   x8, [x19]
    /// </code>
    /// <para>
    /// That branch runs for every character whose attribute is advantageous, so an absent key
    /// multiplies each of their power values by 0 and the deck screen shows a collapsed team
    /// power. Publishing the denominator itself is the neutral reading — a 1.00x multiplier, which
    /// leaves team power as the plain sum of the member values. The original server's number was
    /// not recovered and the server's own battle resolution applies no attribute coefficient, so a
    /// bonus above 1.00x would make the displayed power disagree with what the battle actually
    /// does.
    /// </para>
    /// </remarks>
    public const int AttributeAdditionValue = AttributeAdditionRateDenominator;

    /// <summary>
    /// Shortest accepted nickname, in text elements. Shared with the <c>user/auth</c> response so
    /// the two carriers cannot drift apart.
    /// </summary>
    public const int MinUserNameTextElements = 1;

    /// <summary>
    /// Longest accepted nickname, in text elements.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>user/auth</c> has always answered <c>max_count_user_name=12</c>, but the client does not
    /// read the nickname bounds from that response — <c>GameData.get_MaxCountUserName</c> and
    /// <c>get_MinCountUserName</c> both go through <c>GameSettings.Get</c>, which is fed by
    /// <c>preload</c>. The values were therefore correct but published on a carrier the client
    /// never consults, leaving the account-creation screen reading 0 for both bounds:
    /// </para>
    /// <code>
    /// CheckNewUser.Start           lsl w8,w0,#1; add w1,w8,#2; InputField.set_characterLimit
    ///                              // 0 caps the field at 2 characters
    /// CheckNewUser.FixedUpdate     UTSUtility.SubstringByTextElements(text, 0, max)
    ///                              // 0 truncates whatever is typed to the empty string
    /// CheckNewUser.IsValidNickname UTSUtility.StringLengthCheckInTextElements(text, min, max)
    ///                              // [0,0] accepts only the empty string
    /// </code>
    /// <para>
    /// Existing accounts never revisit that screen, which is why this stayed hidden: it only bites
    /// a newly created account, which cannot get past naming itself.
    /// </para>
    /// </remarks>
    public const int MaxUserNameTextElements = 12;

    public static IReadOnlyList<string> PublishedKeyCategories { get; } = new[]
    {
        "attribute_addition_value",
        "min_count_user_name",
        "max_count_user_name"
    };

    public static JsonArray BuildGameSettings() => new(
        // Client reader: DeckData.PlayerTeamPower / DeckBoard.CalcTeamPower; multiplies team power.
        BuildSetting(FirstSettingId, "attribute_addition_value", AttributeAdditionValue),
        // Client reader: GameData.get_MinCountUserName, via CheckNewUser.IsValidNickname.
        BuildSetting(FirstSettingId + 1, "min_count_user_name", MinUserNameTextElements),
        // Client reader: GameData.get_MaxCountUserName, via CheckNewUser.Start/FixedUpdate.
        BuildSetting(FirstSettingId + 2, "max_count_user_name", MaxUserNameTextElements));

    private static JsonObject BuildSetting(int id, string keyCategory, int value) => new()
    {
        ["id"] = id.ToString(CultureInfo.InvariantCulture),
        ["key_category"] = keyCategory,
        ["key_id"] = "0",
        ["value"] = value.ToString(CultureInfo.InvariantCulture)
    };
}
