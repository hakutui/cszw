using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

// Read the frozen delivered text, including after gift receipt. Never regenerate
// from the current home character, mutate a delivery, or issue another reward.
internal static class HolidayLetterInformation
{
    // Reading the delivered letter has its own lifetime, independent of gift receipt or loss.
    public static DateTimeOffset ReadingExpiresAtUtc(PresentboxItem item) =>
        item.PostedAtUtc.ToUniversalTime().AddYears(30);

    public static string Id(PresentboxItem item) =>
        (900_000_000L + item.SlotId).ToString(CultureInfo.InvariantCulture);

    public static string InboxPreview(PresentboxItem item) =>
        item.SourceKind == "holiday_letter" && item.DeliveryKey.StartsWith(HolidayLetterCatalog.DeliveryPrefix,
            StringComparison.Ordinal)
            ? $"{Headline(item)}\n全文请到「公告」查看"
            : item.Message;

    public static JsonObject Build(PresentboxItem item, bool includeBody) => new()
    {
        ["id"] = Id(item),
        ["information_category"] = "2",
        ["headline"] = Headline(item),
        ["period_end_time"] = PresentboxPolicy.FormatProtocolTime(ReadingExpiresAtUtc(item)),
        ["image_path"] = string.Empty,
        ["transition"] = "0",
        ["transition_id"] = "0",
        ["message"] = includeBody ? item.Message : string.Empty
    };

    private static string Headline(PresentboxItem item)
    {
        var firstBreak = item.Message.IndexOf('\n');
        var title = firstBreak > 0 ? item.Message[..firstBreak] : "【节日来信】";
        var signature = item.Message.LastIndexOf("\n——", StringComparison.Ordinal);
        return signature >= 0 ? title + item.Message[(signature + 1)..] : title;
    }
}
