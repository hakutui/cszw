using System.Text.Json;
using System.Security.Cryptography;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

public sealed record HolidayLetterEntry(int UnitId, string CharacterName, string Signature,
    string Body, string VoiceNote, IReadOnlyList<int> SourceMessageIds);
public sealed record HolidayLetterEvent(string Id, string Name, DateTimeOffset StartsAt,
    DateTimeOffset EndsAt, long Amount, int LifetimeDays, IReadOnlyList<HolidayLetterEntry> Letters);

public sealed class HolidayLetterCatalog
{
    public const string ResourceName = "LostFlag.HolidayLetters";
    public const string DeliveryPrefix = "holiday-letter:";
    public IReadOnlyList<HolidayLetterEvent> Events { get; }
    public string Revision { get; }
    public bool AnnualCatalogLoaded { get; }
    public HolidayLetterCatalog(AlphaPlayableUnitCatalog units,
        IOptions<HolidayLetterOptions>? options = null, IHostEnvironment? environment = null)
    {
        using var stream = typeof(HolidayLetterCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("Holiday letters are missing.");
        var document = JsonSerializer.Deserialize<Document>(stream, new JsonSerializerOptions
        { PropertyNameCaseInsensitive = true }) ?? throw new InvalidOperationException("Empty holiday letters.");
        if (document.SchemaVersion != "lostflag-holiday-letters/v1" ||
            string.IsNullOrWhiteSpace(document.Revision) || document.Events is not { Count: > 0 })
            throw new InvalidOperationException("Invalid holiday catalog.");
        var all = document.Events.ToList();
        var annual = options?.Value;
        if (annual is not null &&
            (annual.AnnualCatalogPath.Length > 0 || annual.AnnualCatalogSha256.Length > 0))
        {
            if (string.IsNullOrWhiteSpace(annual.AnnualCatalogPath) || annual.AnnualCatalogSha256.Length != 64)
                throw new InvalidOperationException("Annual holiday catalog path and SHA-256 must be configured together.");
            var path = Path.GetFullPath(annual.AnnualCatalogPath, environment?.ContentRootPath ?? AppContext.BaseDirectory);
            var raw = File.ReadAllBytes(path);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(raw)),
                    annual.AnnualCatalogSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Annual holiday catalog digest mismatch.");
            var scheduled = JsonSerializer.Deserialize<AnnualDocument>(raw, new JsonSerializerOptions
                { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidOperationException("Empty annual holiday catalog.");
            if (scheduled.SchemaVersion != "lostflag-annual-holiday-letters/v1" ||
                string.IsNullOrWhiteSpace(scheduled.Revision) || scheduled.Timezone != "Asia/Shanghai" ||
                scheduled.Holidays is not { Count: 13 } || scheduled.Occurrences is not { Count: 156 })
                throw new InvalidOperationException("Invalid annual holiday catalog.");
            var templates = new Dictionary<string, HolidayTemplate>(StringComparer.Ordinal);
            foreach (var template in scheduled.Holidays)
                if (string.IsNullOrWhiteSpace(template.Id) || !templates.TryAdd(template.Id, template))
                    throw new InvalidOperationException("Duplicate or empty annual holiday kind.");
            if (!RequiredHolidayIds.SetEquals(templates.Keys))
                throw new InvalidOperationException("Annual holiday kinds do not match the approved scope.");
            var annualIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var occurrence in scheduled.Occurrences)
            {
                if (!templates.TryGetValue(occurrence.TemplateId, out var template) ||
                    !DateOnly.TryParseExact(occurrence.Date, "yyyy-MM-dd",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var date) ||
                    occurrence.Id != $"{template.Id}-{date.Year}" || !annualIds.Add(occurrence.Id))
                    throw new InvalidOperationException("Invalid annual holiday occurrence.");
                var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8));
                var published = all.SingleOrDefault(h => h.Id == occurrence.Id);
                var holiday = new HolidayLetterEvent(occurrence.Id, template.Name, start, start.AddDays(1),
                    published?.Amount ?? 20_000, 30, template.Letters);
                if (published is not null)
                {
                    // Already delivered gifts retain their original immutable message and event key.
                    if (JsonSerializer.Serialize(published) != JsonSerializer.Serialize(holiday))
                        throw new InvalidOperationException("Annual catalog changes an already published holiday.");
                }
                else all.Add(holiday);
            }
            if (!scheduled.Occurrences.Select(o => int.Parse(o.Date[..4],
                    System.Globalization.CultureInfo.InvariantCulture)).ToHashSet()
                    .SetEquals(Enumerable.Range(2026, 12)))
                throw new InvalidOperationException("Annual holiday years must cover 2026 through 2037.");
            foreach (var year in Enumerable.Range(2026, 12))
                if (!RequiredHolidayIds.SetEquals(scheduled.Occurrences
                        .Where(o => o.Date.StartsWith(year.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            StringComparison.Ordinal)).Select(o => o.TemplateId)))
                    throw new InvalidOperationException("Every scheduled year must include all approved holidays.");
            Revision = document.Revision + "+" + scheduled.Revision;
            AnnualCatalogLoaded = true;
        }
        var expected = units.Units.Select(u => u.UnitId).ToHashSet();
        var events = new HashSet<string>(StringComparer.Ordinal);
        foreach (var holiday in all)
        {
            if (string.IsNullOrWhiteSpace(holiday.Id) || holiday.Id.Length > 80 || !events.Add(holiday.Id) ||
                string.IsNullOrWhiteSpace(holiday.Name) || holiday.EndsAt <= holiday.StartsAt ||
                holiday.Amount <= 0 || holiday.LifetimeDays is < 1 or > 366 || holiday.Letters is null ||
                holiday.Letters.Count != expected.Count || !expected.SetEquals(holiday.Letters.Select(l => l.UnitId)))
                throw new InvalidOperationException("Holiday letters must cover all selectable home units exactly once.");
            if (holiday.Letters.Select(l => l.Body).Distinct(StringComparer.Ordinal).Count() != expected.Count)
                throw new InvalidOperationException("Each selectable card needs its own authored holiday body.");
            foreach (var letter in holiday.Letters)
                if (!units.TryGetUnit(letter.UnitId, out var unit) ||
                    letter.CharacterName != unit!.ApprovedChineseName.Trim() ||
                    string.IsNullOrWhiteSpace(letter.Signature) || string.IsNullOrWhiteSpace(letter.Body) ||
                    string.IsNullOrWhiteSpace(letter.VoiceNote) || letter.SourceMessageIds is not { Count: > 0 } ||
                    letter.SourceMessageIds.Any(id => !units.TryGetUnit(id / 1000, out var source) || source!.CharacterPersonId != unit.CharacterPersonId) ||
                    BuildMessage(holiday, letter).Length > 500 || !letter.Body.Contains(holiday.Name, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Invalid holiday letter for unit {letter.UnitId}.");
        }
        Events = all.AsReadOnly();
        Revision ??= document.Revision;
    }
    public static string Key(HolidayLetterEvent holiday) => DeliveryPrefix + holiday.Id;
    public static string BuildMessage(HolidayLetterEvent holiday, HolidayLetterEntry letter) =>
        $"【{holiday.Name}来信】\n{letter.Body}\n随信礼物：宝珠 × {holiday.Amount.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)}（无偿）\n——{letter.Signature}";
    public PresentboxDeliveryCommand BuildDelivery(HolidayLetterEvent holiday, int unitId,
        long userId, DateTimeOffset now)
    {
        if (now < holiday.StartsAt || now >= holiday.EndsAt) throw new ArgumentOutOfRangeException(nameof(now));
        var letter = holiday.Letters.Single(l => l.UnitId == unitId);
        return new PresentboxDeliveryCommand(userId, Key(holiday), "holiday_letter", unitId, 1002, 0,
            holiday.Amount, BuildMessage(holiday, letter), now, now.AddDays(holiday.LifetimeDays), null,
            "holiday_letter.deliver", null, $"{holiday.Id};unit={unitId};revision={Revision}");
    }
    private sealed record Document(string SchemaVersion, string Revision, IReadOnlyList<HolidayLetterEvent> Events);
    private static readonly HashSet<string> RequiredHolidayIds = new(StringComparer.Ordinal)
    { "chuxi", "spring-festival", "lantern", "qingming", "dragon-boat", "qixi",
      "mid-autumn", "chongyang", "new-year", "national-day", "valentine", "halloween", "christmas" };
    private sealed record AnnualDocument(string SchemaVersion, string Revision, string Timezone,
        IReadOnlyList<HolidayTemplate> Holidays, IReadOnlyList<HolidayOccurrence> Occurrences);
    private sealed record HolidayTemplate(string Id, string Name, IReadOnlyList<HolidayLetterEntry> Letters);
    private sealed record HolidayOccurrence(string Id, string TemplateId, string Date);
}
