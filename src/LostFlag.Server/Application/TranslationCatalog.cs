using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LostFlag.Server.Configuration;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

public sealed record TranslationOverlayCoverage(
    [property: JsonPropertyName("total_entries")] int TotalEntries,
    [property: JsonPropertyName("by_source_type")] Dictionary<string, int>? BySourceType,
    [property: JsonPropertyName("client_applied_entries")] int ClientAppliedEntries);

public sealed record TranslationOverlayWarnings(
    [property: JsonPropertyName("known_token_asymmetries")] JsonElement KnownTokenAsymmetries,
    [property: JsonPropertyName("encoded_control_marker_entries")] int EncodedControlMarkerEntries);

public sealed record TranslationOverlayManifest(
    [property: JsonPropertyName("schema_version")] string? SchemaVersion,
    [property: JsonPropertyName("revision_id")] string? RevisionId,
    [property: JsonPropertyName("locale")] string? Locale,
    [property: JsonPropertyName("coverage")] TranslationOverlayCoverage? Coverage,
    [property: JsonPropertyName("application_state")] string? ApplicationState,
    [property: JsonPropertyName("target_expansion_state")] string? TargetExpansionState,
    [property: JsonPropertyName("entries_file")] string? EntriesFile,
    [property: JsonPropertyName("warnings")] TranslationOverlayWarnings? Warnings);

public sealed record TranslationEntry(
    [property: JsonPropertyName("stable_key")] string? StableKey,
    [property: JsonPropertyName("source_type")] string? SourceType,
    [property: JsonPropertyName("source_file")] string? SourceFile,
    [property: JsonPropertyName("field")] string? Field,
    [property: JsonPropertyName("record_id_display")] string? RecordIdDisplay,
    [property: JsonPropertyName("source_text")] string? SourceText,
    [property: JsonPropertyName("translation")] string? Translation,
    [property: JsonPropertyName("occurrence_count")] int OccurrenceCount);

public sealed partial class TranslationCatalog
{
    public const string SupportedSchemaVersion = "lostflag-translation-overlay/v1";
    private static readonly HashSet<string> SupportedSourceTypes =
        ["Master", "StoryData", "客户端字面量"];

    private IReadOnlyDictionary<string, TranslationEntry> entries =
        new ReadOnlyDictionary<string, TranslationEntry>(
            new Dictionary<string, TranslationEntry>(StringComparer.Ordinal));

    public TranslationCatalog(
        IHostEnvironment environment,
        IOptions<LocalizationOptions> localizationOptions,
        ReleaseManifestService releaseManifest)
    {
        var options = localizationOptions.Value;
        Enabled = options.Enabled;
        Locale = options.Locale;
        Revision = options.Revision;
        if (!Enabled)
        {
            Loaded = true;
            ApplicationState = "disabled";
            TargetExpansionState = "disabled";
            return;
        }

        if (!options.IsConfigured())
        {
            LoadError = "Localization configuration is incomplete.";
            return;
        }

        if (releaseManifest.Current is not { } release)
        {
            LoadError = "Localization requires a loaded release manifest.";
            return;
        }

        if (!string.Equals(
                release.EffectiveTranslationRevision,
                options.Revision,
                StringComparison.Ordinal))
        {
            LoadError =
                $"Release translation revision '{release.EffectiveTranslationRevision}' does not match configured revision '{options.Revision}'.";
            return;
        }

        var root = Path.IsPathRooted(options.ContentRoot)
            ? options.ContentRoot
            : Path.Combine(environment.ContentRootPath, options.ContentRoot);
        var revisionRoot = Path.Combine(root, options.Locale, options.Revision);
        var manifestPath = Path.Combine(revisionRoot, "manifest.json");
        try
        {
            if (!File.Exists(manifestPath))
            {
                LoadError = $"Translation manifest was not found for revision '{options.Revision}'.";
                return;
            }

            var manifest = JsonSerializer.Deserialize<TranslationOverlayManifest>(
                File.ReadAllText(manifestPath),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (manifest is null)
            {
                LoadError = "Translation manifest is empty.";
                return;
            }

            var (coverage, warnings, entriesFile) = ValidateManifest(manifest, options);
            var entriesPath = Path.Combine(revisionRoot, entriesFile);
            var loadedEntries = LoadEntries(entriesPath, coverage);

            entries = new ReadOnlyDictionary<string, TranslationEntry>(loadedEntries);
            StoredEntryCount = loadedEntries.Count;
            ClientAppliedEntryCount = coverage.ClientAppliedEntries;
            SourceTypeCounts = new ReadOnlyDictionary<string, int>(
                new Dictionary<string, int>(coverage.BySourceType!, StringComparer.Ordinal));
            ApplicationState = manifest.ApplicationState!;
            TargetExpansionState = manifest.TargetExpansionState!;
            KnownTokenWarningCount = warnings.KnownTokenAsymmetries.ValueKind == JsonValueKind.Array
                ? warnings.KnownTokenAsymmetries.GetArrayLength()
                : 0;
            EncodedControlMarkerEntries = warnings.EncodedControlMarkerEntries;
            Loaded = true;
        }
        catch (Exception exception) when (
            exception is IOException or JsonException or InvalidDataException or ArgumentException)
        {
            LoadError = exception.Message;
        }
    }

    public bool Enabled { get; }

    public bool Loaded { get; }

    public bool IsReady =>
        !Enabled ||
        (Loaded &&
         StoredEntryCount > 0 &&
         ClientAppliedEntryCount == StoredEntryCount &&
         string.Equals(ApplicationState, "client_applied", StringComparison.Ordinal));

    public string Locale { get; }

    public string Revision { get; }

    public string? LoadError { get; }

    public int StoredEntryCount { get; }

    public int ClientAppliedEntryCount { get; }

    public IReadOnlyDictionary<string, int> SourceTypeCounts { get; } =
        new ReadOnlyDictionary<string, int>(new Dictionary<string, int>());

    public string ApplicationState { get; } = "not_loaded";

    public string TargetExpansionState { get; } = "not_loaded";

    public int KnownTokenWarningCount { get; }

    public int EncodedControlMarkerEntries { get; }

    public bool TryResolve(
        string stableKey,
        string expectedSourceText,
        out string? translation)
    {
        translation = null;
        if (!Loaded ||
            !entries.TryGetValue(stableKey, out var entry) ||
            !string.Equals(entry.SourceText, expectedSourceText, StringComparison.Ordinal))
        {
            return false;
        }

        translation = entry.Translation;
        return true;
    }

    private static (TranslationOverlayCoverage Coverage, TranslationOverlayWarnings Warnings, string EntriesFile)
        ValidateManifest(
        TranslationOverlayManifest manifest,
        LocalizationOptions options)
    {
        if (!string.Equals(manifest.SchemaVersion, SupportedSchemaVersion, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Unsupported translation schema '{manifest.SchemaVersion}'.");
        }

        if (!string.Equals(manifest.RevisionId, options.Revision, StringComparison.Ordinal) ||
            !string.Equals(manifest.Locale, options.Locale, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Translation manifest revision or locale does not match configuration.");
        }

        var coverage = manifest.Coverage
            ?? throw new InvalidDataException("Translation manifest coverage is missing.");
        var warnings = manifest.Warnings
            ?? throw new InvalidDataException("Translation manifest warnings are missing.");
        if (coverage.BySourceType is null ||
            coverage.TotalEntries <= 0 ||
            coverage.ClientAppliedEntries < 0 ||
            coverage.ClientAppliedEntries > coverage.TotalEntries ||
            string.IsNullOrWhiteSpace(manifest.ApplicationState) ||
            string.IsNullOrWhiteSpace(manifest.TargetExpansionState) ||
            string.IsNullOrWhiteSpace(manifest.EntriesFile) ||
            Path.GetFileName(manifest.EntriesFile) != manifest.EntriesFile)
        {
            throw new InvalidDataException("Translation manifest coverage or entries file is invalid.");
        }

        return (coverage, warnings, manifest.EntriesFile);
    }

    private static Dictionary<string, TranslationEntry> LoadEntries(
        string entriesPath,
        TranslationOverlayCoverage coverage)
    {
        if (!File.Exists(entriesPath))
        {
            throw new InvalidDataException("Translation entries file is missing.");
        }

        var loaded = new Dictionary<string, TranslationEntry>(StringComparer.Ordinal);
        var sourceTypeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var lineNumber = 0;
        foreach (var line in File.ReadLines(entriesPath))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var entry = JsonSerializer.Deserialize<TranslationEntry>(
                line,
                new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new InvalidDataException($"Translation entry line {lineNumber} is empty.");
            if (string.IsNullOrEmpty(entry.StableKey) ||
                string.IsNullOrEmpty(entry.SourceType) ||
                !StableKeyRegex().IsMatch(entry.StableKey) ||
                !SupportedSourceTypes.Contains(entry.SourceType) ||
                string.IsNullOrEmpty(entry.SourceFile) ||
                string.IsNullOrEmpty(entry.Field) ||
                string.IsNullOrEmpty(entry.RecordIdDisplay) ||
                string.IsNullOrEmpty(entry.SourceText) ||
                string.IsNullOrEmpty(entry.Translation) ||
                entry.OccurrenceCount <= 0)
            {
                throw new InvalidDataException($"Translation entry line {lineNumber} is invalid.");
            }

            if (!loaded.TryAdd(entry.StableKey, entry))
            {
                throw new InvalidDataException($"Translation stable key '{entry.StableKey}' is duplicated.");
            }

            sourceTypeCounts[entry.SourceType] = sourceTypeCounts.GetValueOrDefault(entry.SourceType) + 1;
        }

        var expectedSourceTypes = coverage.BySourceType!;
        if (loaded.Count != coverage.TotalEntries ||
            expectedSourceTypes.Count != sourceTypeCounts.Count ||
            expectedSourceTypes.Keys.Any(key => !SupportedSourceTypes.Contains(key)) ||
            !expectedSourceTypes.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(sourceTypeCounts.Keys) ||
            expectedSourceTypes.Any(pair => sourceTypeCounts[pair.Key] != pair.Value))
        {
            throw new InvalidDataException("Translation entry coverage does not match its manifest.");
        }

        return loaded;
    }

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex StableKeyRegex();
}
