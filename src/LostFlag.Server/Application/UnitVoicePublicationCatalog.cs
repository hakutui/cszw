using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable, evidence-bound publication list for unit voice messages.
/// A message is exposed only when its unit and voice package are resource
/// closed and the exact source metadata is approved.
/// </summary>
public sealed class UnitVoicePublicationCatalog
{
    public const string FileName = "unit-voice-publication-740.json";
    public const string SchemaVersion = "lostflag-unit-voice-publication/v2";
    public const string Revision = "unit-voice-publication-740-v2";
    public const string MasterRevision = "57201";
    public const string TranslationRevision = "lf-p9e-zh-Hans-v1";
    public const int ExpectedPublishedUnitCount = 245;
    public const int ExpectedPublishedMessageCount = 735;
    public const int ExpectedTranslatedFieldCount = 745;
    public const int ExpectedSourceSafeFieldCount = 2;

    private const string CatalogState = "immutable_evidence_bound_fail_closed";
    private const string ResourceSnapshotArchiveSha256 =
        "af1ff006a07d32acf536c8c3d6a9543bdf453aba392588a06703771ae98c6431";
    private const string UnitCatalogSchema = AlphaPlayableUnitCatalog.SchemaVersion;

    private static readonly IReadOnlySet<string> ExpectedSourceSafeFields =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "4301003|message_1",
            "20101003|message_1"
        };

    private readonly IReadOnlyDictionary<int, IReadOnlyList<int>> messageIdsByUnit;
    private static readonly Lazy<IReadOnlyDictionary<int, VoiceUnlock[]>> NativeUnlocks = new(LoadNativeUnlocks);

    public static UnitVoicePublicationCatalog Empty { get; } = new(
        new ReadOnlyCollection<UnitVoicePublication>(Array.Empty<UnitVoicePublication>()));

    private UnitVoicePublicationCatalog(IReadOnlyList<UnitVoicePublication> publications)
    {
        Publications = publications;
        messageIdsByUnit = new ReadOnlyDictionary<int, IReadOnlyList<int>>(
            publications.ToDictionary(
                publication => publication.UnitId,
                publication => (IReadOnlyList<int>)new ReadOnlyCollection<int>(
                    publication.Messages.Select(message => message.MessageId).ToArray())));
    }

    public string RevisionId => Revision;

    public IReadOnlyList<UnitVoicePublication> Publications { get; }

    public static UnitVoicePublicationCatalog LoadFromContentRoot(
        string contentRoot,
        AlphaPlayableUnitCatalog unitCatalog)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, "Content", FileName), unitCatalog);
    }

    public static UnitVoicePublicationCatalog Load(
        string path,
        AlphaPlayableUnitCatalog unitCatalog)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(unitCatalog);

        var document = ReadDocument(path);

        Validate(document, unitCatalog);
        var publications = document.PublishedUnits!
            .Select(publication => publication!)
            .Select(publication => new UnitVoicePublication(
                publication.UnitId,
                publication.RequiredVoicePackage!,
                new ReadOnlyCollection<UnitVoiceMessagePublication>(
                    publication.Messages!
                        .Select(message => message!)
                        .ToArray())))
            .ToArray();
        return new UnitVoicePublicationCatalog(new ReadOnlyCollection<UnitVoicePublication>(publications));
    }

    public static UnitVoicePublicationCatalog LoadAvailableFromContentRoot(
        string contentRoot,
        AlphaPlayableUnitCatalog unitCatalog,
        Func<string, bool>? isVoiceResourceAvailable = null,
        Action<string>? reportIssue = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        ArgumentNullException.ThrowIfNull(unitCatalog);

        try
        {
            var document = ReadDocument(Path.Combine(contentRoot, "Content", FileName));
            ValidateIdentity(document, unitCatalog);
            if (document.PublishedUnits is not { Count: > 0 } publishedUnits)
            {
                reportIssue?.Invoke("The unit voice publication catalog contains no published units.");
                return Empty;
            }

            var available = new List<UnitVoicePublication>();
            var seenUnitIds = new HashSet<int>();
            var seenMessageIds = new HashSet<int>();
            foreach (var publicationNode in publishedUnits)
            {
                if (publicationNode is null)
                {
                    reportIssue?.Invoke("A null unit voice publication was ignored.");
                    continue;
                }

                try
                {
                    var publication = BuildValidatedPublication(publicationNode, unitCatalog);
                    if (isVoiceResourceAvailable is not null &&
                        !isVoiceResourceAvailable(publication.RequiredVoicePackage))
                    {
                        reportIssue?.Invoke(
                            $"Unit {publication.UnitId} voice package is not available in the runtime resource catalog.");
                        continue;
                    }

                    var publicationMessageIds = publication.Messages
                        .Select(message => message.MessageId)
                        .ToArray();
                    if (seenUnitIds.Contains(publication.UnitId) ||
                        seenMessageIds.Overlaps(publicationMessageIds))
                    {
                        reportIssue?.Invoke(
                            $"Duplicate unit or message IDs prevented voice publication for unit {publication.UnitId}.");
                        continue;
                    }

                    seenUnitIds.Add(publication.UnitId);
                    seenMessageIds.UnionWith(publicationMessageIds);
                    available.Add(publication);
                }
                catch (InvalidOperationException exception)
                {
                    reportIssue?.Invoke(
                        $"Unit {publicationNode.UnitId} voice publication was ignored: {exception.Message}");
                }
            }

            return available.Count == 0
                ? Empty
                : new UnitVoicePublicationCatalog(
                    new ReadOnlyCollection<UnitVoicePublication>(available));
        }
        catch (Exception exception) when (IsOptionalRuntimeLoadFailure(exception))
        {
            reportIssue?.Invoke(
                $"The optional unit voice publication catalog was not loaded: {exception.Message}");
            return Empty;
        }
    }

    public bool TryGetPublishedMessageIds(
        int unitId,
        out IReadOnlyList<int> messageIds)
    {
        if (messageIdsByUnit.TryGetValue(unitId, out var published))
        {
            messageIds = published;
            return true;
        }

        messageIds = Array.Empty<int>();
        return false;
    }

    public IReadOnlyList<int> GetUnlockedMessageIds(PlayerUnitRecord unit)
    {
        // A rejected/missing base publication must not expose conditional voices.
        if (!TryGetPublishedMessageIds(unit.UnitId, out var basic)) return Array.Empty<int>();
        return basic.Concat(NativeUnlocks.Value[unit.UnitId]
            .Where(message => (message.ConditionType == 204 ? unit.PromotionLevel : unit.UnitRank) >= message.ConditionValue)
            .Select(message => message.MessageId)).Order().ToArray();
    }

    private static IReadOnlyDictionary<int, VoiceUnlock[]> LoadNativeUnlocks()
    {
        using var stream = typeof(UnitVoicePublicationCatalog).Assembly
            .GetManifestResourceStream("LostFlag.UnitVoiceUnlocks")
            ?? throw new InvalidOperationException("Missing native unit voice unlocks.");
        var document = JsonSerializer.Deserialize<VoiceUnlockDocument>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Empty native unit voice unlocks.");
        var missions = CharacterMissionCatalog.Load();
        if (document.Revision != "unit-voice-unlocks-master57201/v1" ||
            document.MissionRevision != CharacterMissionCatalog.Revision ||
            document.Messages.Length != 1225 ||
            document.Messages.Select(m => m.MessageId).Distinct().Count() != 1225 ||
            document.Messages.Any(m =>
                !missions.TryGetMission(m.MissionId, out var mission) || mission is null ||
                mission.ConditionId != m.UnitId || mission.ConditionType != m.ConditionType ||
                mission.ConditionValue != m.ConditionValue || mission.SubConditionType != 0 ||
                mission.UnlockConditionType != 0 || m.SoundPaths.Length == 0 ||
                m.SoundPaths.Any(path => !path.StartsWith($"Sound/Voice/{m.UnitId:D7}/", StringComparison.Ordinal))))
            throw new InvalidOperationException("Invalid native unit voice unlock scope.");
        var byUnit = document.Messages.GroupBy(m => m.UnitId).ToDictionary(g => g.Key, g => g.ToArray());
        if (byUnit.Count != ExpectedPublishedUnitCount || byUnit.Values.Any(messages =>
            !messages.Select(m => (m.ConditionType, m.ConditionValue))
                .ToHashSet().SetEquals(new[] { (204,1), (204,7), (203,5), (204,9), (204,10) })))
            throw new InvalidOperationException("Incomplete native unit voice unlocks.");
        return new ReadOnlyDictionary<int, VoiceUnlock[]>(byUnit);
    }

    private sealed record VoiceUnlockDocument(string Revision, string MissionRevision, VoiceUnlock[] Messages);
    private sealed record VoiceUnlock(int MessageId, int UnitId, int MissionId, int ConditionType,
        int ConditionValue, string[] SoundPaths);

    private static void Validate(
        CatalogDocument document,
        AlphaPlayableUnitCatalog unitCatalog)
    {
        ValidateIdentity(document, unitCatalog);

        var counts = document.Counts ??
            throw new InvalidOperationException(
                "The unit voice publication catalog has no counts.");
        if (counts.PublishedUnits != ExpectedPublishedUnitCount ||
            counts.PublishedMessages != ExpectedPublishedMessageCount ||
            counts.TranslatedFields != ExpectedTranslatedFieldCount ||
            counts.SourceSafeFields != ExpectedSourceSafeFieldCount)
        {
            throw new InvalidOperationException(
                "The unit voice publication catalog counts are not approved.");
        }

        if (document.PublishedUnits is not { Count: ExpectedPublishedUnitCount } publishedUnits ||
            publishedUnits.Any(publication => publication is null))
        {
            throw new InvalidOperationException(
                "The unit voice publication catalog must contain the approved unit scope.");
        }

        var expectedUnitIds = unitCatalog.Units
            .Select(unit => unit.UnitId)
            .ToHashSet();
        var publishedUnitIds = publishedUnits
            .Select(publication => publication!.UnitId)
            .ToHashSet();
        if (publishedUnitIds.Count != ExpectedPublishedUnitCount ||
            !publishedUnitIds.SetEquals(expectedUnitIds))
        {
            throw new InvalidOperationException(
                "The unit voice publication unit scope is incomplete or mismatched.");
        }

        var seenMessageIds = new HashSet<int>();
        var sourceSafeFields = new HashSet<string>(StringComparer.Ordinal);
        var translatedFieldCount = 0;
        var messageCount = 0;
        foreach (var publicationNode in publishedUnits)
        {
            var publication = BuildValidatedPublication(publicationNode!, unitCatalog);
            foreach (var message in publication.Messages)
            {
                messageCount++;
                if (!seenMessageIds.Add(message.MessageId))
                {
                    throw new InvalidOperationException(
                        $"The unit voice message metadata is not approved for {message.MessageId}.");
                }

                foreach (var field in message.SourceSafeFields!)
                {
                    if (!sourceSafeFields.Add(
                            $"{message.MessageId.ToString(CultureInfo.InvariantCulture)}|{field}"))
                    {
                        throw new InvalidOperationException(
                            $"The unit voice source-safe field is duplicated for {message.MessageId}.");
                    }
                }

                translatedFieldCount += message.TranslationTargets!.Count;
            }
        }

        if (messageCount != ExpectedPublishedMessageCount ||
            translatedFieldCount != ExpectedTranslatedFieldCount ||
            sourceSafeFields.Count != ExpectedSourceSafeFieldCount ||
            !sourceSafeFields.SetEquals(ExpectedSourceSafeFields))
        {
            throw new InvalidOperationException(
                "The unit voice publication field coverage is incomplete or mismatched.");
        }
    }

    private static CatalogDocument ReadDocument(string path)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        return JsonSerializer.Deserialize<CatalogDocument>(
            utf8.GetString(File.ReadAllBytes(path)),
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
            }) ?? throw new InvalidOperationException("The unit voice publication catalog is empty.");
    }

    private static void ValidateIdentity(
        CatalogDocument document,
        AlphaPlayableUnitCatalog unitCatalog)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal) ||
            !string.Equals(document.RevisionId, Revision, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The unit voice publication catalog has an unsupported identity or state.");
        }

        var source = document.SourceRevision ??
            throw new InvalidOperationException(
                "The unit voice publication catalog has no source revision.");
        if (!string.Equals(source.MasterRevision, MasterRevision, StringComparison.Ordinal) ||
            !string.Equals(source.UnitCatalogSchema, UnitCatalogSchema, StringComparison.Ordinal) ||
            !string.Equals(source.TranslationRevision, TranslationRevision, StringComparison.Ordinal) ||
            !string.Equals(
                source.ResourceSnapshotArchiveSha256,
                ResourceSnapshotArchiveSha256,
                StringComparison.Ordinal) ||
            !string.Equals(unitCatalog.SourceRevision.Translations, TranslationRevision, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The unit voice publication source revision is not approved.");
        }
    }

    private static UnitVoicePublication BuildValidatedPublication(
        UnitVoicePublicationDocument publication,
        AlphaPlayableUnitCatalog unitCatalog)
    {
        if (!unitCatalog.TryGetUnit(publication.UnitId, out var unit) ||
            unit is null ||
            !unit.ResourceClosure.CorePlayableResourcesPresent ||
            !unit.ResourceClosure.SoundVoicePresent ||
            !unit.ResourceClosure.AllRequiredResourcesPresent ||
            unit.ResourcePaths.SoundVoice.Count != 1 ||
            !string.Equals(
                publication.RequiredVoicePackage,
                unit.ResourcePaths.SoundVoice[0],
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The unit voice publication resource scope is incomplete or mismatched.");
        }

        if (publication.Messages is not { Count: 3 } messageNodes ||
            messageNodes.Any(message => message is null))
        {
            throw new InvalidOperationException(
                $"The unit voice publication message scope is incomplete for {publication.UnitId}.");
        }

        var messages = messageNodes.Select(message => message!).ToArray();
        var messageIds = new HashSet<int>();
        foreach (var message in messages)
        {
            if (!messageIds.Add(message.MessageId) ||
                message.UnitId != publication.UnitId ||
                message.MessageId <= 0 ||
                message.MessageType != 1 ||
                message.IsNotPlay != 0 ||
                message.UnlockConditionType != 0 ||
                message.UnlockConditionId != 0 ||
                !IsMasterDate(message.PeriodStartTime) ||
                !IsMasterDate(message.PeriodEndTime) ||
                string.CompareOrdinal(message.PeriodStartTime, message.PeriodEndTime) > 0)
            {
                throw new InvalidOperationException(
                    $"The unit voice message metadata is not approved for {message.MessageId}.");
            }

            ValidateMessageFields(message, publication.UnitId);
        }

        return new UnitVoicePublication(
            publication.UnitId,
            publication.RequiredVoicePackage!,
            new ReadOnlyCollection<UnitVoiceMessagePublication>(messages));
    }

    private static bool IsOptionalRuntimeLoadFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or JsonException or
            DecoderFallbackException or InvalidOperationException;

    private static void ValidateMessageFields(
        UnitVoiceMessagePublication message,
        int publicationUnitId)
    {
        if (message.MessageFields is not { Count: > 0 } fields ||
            fields.Distinct(StringComparer.Ordinal).Count() != fields.Count ||
            fields.Any(field => field is not ("message_1" or "message_2" or "message_3")) ||
            message.SoundPaths is not { Count: > 0 } soundPaths ||
            soundPaths.Count != fields.Count ||
            soundPaths.Any(path =>
                string.IsNullOrWhiteSpace(path) ||
                !path.StartsWith(
                    $"Sound/Voice/{publicationUnitId:D7}/",
                    StringComparison.Ordinal)) ||
            message.TranslationTargets is null ||
            message.SourceSafeFields is null ||
            message.TranslationTargets.Count + message.SourceSafeFields.Count != fields.Count ||
            message.TranslationTargets.Any(target =>
                !target.StartsWith(
                    $"Master/unit_messages#{message.MessageId.ToString(CultureInfo.InvariantCulture)}:",
                    StringComparison.Ordinal)) ||
            message.TranslationTargets
                .Select(target => target[(target.LastIndexOf(':') + 1)..])
                .Any(field => !fields.Contains(field, StringComparer.Ordinal)) ||
            message.SourceSafeFields.Any(field =>
                !fields.Contains(field, StringComparer.Ordinal)) ||
            message.TranslationTargets
                .Select(target => target[(target.LastIndexOf(':') + 1)..])
                .Concat(message.SourceSafeFields)
                .Distinct(StringComparer.Ordinal)
                .Count() != fields.Count)
        {
            throw new InvalidOperationException(
                $"The unit voice message field coverage is not approved for {message.MessageId}.");
        }
    }

    private static bool IsMasterDate(string value) =>
        DateTime.TryParseExact(
            value,
            "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out _);

    private sealed record CatalogDocument(
        string? SchemaVersion,
        string? CatalogState,
        string? RevisionId,
        SourceRevision? SourceRevision,
        CatalogCounts? Counts,
        IReadOnlyList<UnitVoicePublicationDocument?>? PublishedUnits);

    private sealed record SourceRevision(
        string? MasterRevision,
        string? UnitCatalogSchema,
        string? TranslationRevision,
        string? ResourceSnapshotArchiveSha256);

    private sealed record UnitVoicePublicationDocument(
        int UnitId,
        string? RequiredVoicePackage,
        IReadOnlyList<UnitVoiceMessagePublication?>? Messages);

    private sealed record CatalogCounts(
        int PublishedUnits,
        int PublishedMessages,
        int TranslatedFields,
        int SourceSafeFields);
}

public sealed record UnitVoicePublication(
    int UnitId,
    string RequiredVoicePackage,
    IReadOnlyList<UnitVoiceMessagePublication> Messages);

public sealed record UnitVoiceMessagePublication(
    int MessageId,
    int UnitId,
    int MessageType,
    int IsNotPlay,
    int UnlockConditionType,
    int UnlockConditionId,
    string PeriodStartTime,
    string PeriodEndTime,
    IReadOnlyList<string> SoundPaths,
    IReadOnlyList<string> TranslationTargets,
    IReadOnlyList<string>? MessageFields = null,
    IReadOnlyList<string>? SourceSafeFields = null);
