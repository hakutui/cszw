namespace LostFlag.Server.Configuration;

/// <summary>
/// Explicit gates for the evidence-bounded permanent expedition projection and
/// its separately enabled local lifecycle slice.
/// </summary>
public sealed class ExpeditionOptions
{
    public const string SectionName = "Expedition";

    /// <summary>
    /// Local request-slot capacity for the enabled expedition lifecycle. The
    /// client allocates its request UI from this value, so the original
    /// one-request prototype cannot describe permanent and dropped requests.
    /// Five matches the visible request slots. Historical seven-party trips
    /// retain their lifecycle and editable deck IDs until they are claimed.
    /// </summary>
    public const int PermanentRequestSlotCount = 5;

    /// <summary>
    /// Projects the permanent Master root as one BEFORE_EXPEDITION request for
    /// an authenticated player. Disabled by default until a real client
    /// capture can validate this parser-facing shape.
    /// </summary>
    public bool EnablePermanentBeforeExpeditionProjection { get; init; }

    /// <summary>
    /// Enables the fixed permanent expedition's accept, expiry, and finish
    /// lifecycle. This is a local PublicBeta/Diagnostic compatibility slice;
    /// it remains disabled unless deliberately configured.
    /// </summary>
    public bool EnablePermanentExpeditionLifecycle { get; init; }

    public bool IsFormalFailClosed() =>
        !EnablePermanentBeforeExpeditionProjection &&
        !EnablePermanentExpeditionLifecycle;
}
