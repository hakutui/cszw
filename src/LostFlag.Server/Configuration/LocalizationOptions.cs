namespace LostFlag.Server.Configuration;

public sealed class LocalizationOptions
{
    public const string SectionName = "Localization";

    public bool Enabled { get; init; }

    public string Locale { get; init; } = "zh-Hans";

    public string Revision { get; init; } = string.Empty;

    public string ContentRoot { get; init; } = "Content/translations";

    public bool IsConfigured() =>
        IsSafePathSegment(Locale) &&
        IsSafePathSegment(Revision) &&
        !string.IsNullOrWhiteSpace(ContentRoot);

    private static bool IsSafePathSegment(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value is not "." and not ".." &&
        value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
}
