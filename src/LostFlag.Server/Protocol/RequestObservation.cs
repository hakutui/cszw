using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Protocol;

// Metadata only. Never retain request/response bodies, headers or exception messages.
internal sealed class RequestObservation
{
    internal static readonly object Key = new();
    private static readonly ObservationBudget Budget = new();
    private readonly long started = Stopwatch.GetTimestamp();
    private long stageStarted = Stopwatch.GetTimestamp();
    private readonly Dictionary<string, double> timings = new(StringComparer.Ordinal);
    private readonly HttpContext context;
    private readonly ILogger logger;
    internal string Stage { get; private set; } = "rate_limit";
    internal string Route { get; set; } = "/transport/v1";
    internal string? TransportId { get; set; }
    internal long? UserId { get; set; }
    internal int? ClientVersion { get; set; }
    internal long EnvelopeBytes { get; set; }
    internal long NativeResponseBytes { get; set; }
    internal long PlannedWireBytes { get; set; }
    internal long WrittenWireBytes { get; set; }
    internal int? NativeStatus { get; set; }
    internal string Outcome { get; private set; } = "ok";
    internal string? ErrorCode { get; private set; }
    internal string? ExceptionType { get; private set; }
    internal string? FailureStage { get; private set; }
    internal bool WriteComplete { get; set; }
    internal long? PurchaseItemId { get; private set; }
    internal long? PurchaseQuantity { get; private set; }
    internal long? ShopCategory { get; private set; }

    internal RequestObservation(HttpContext context, ILogger logger)
    {
        this.context = context;
        this.logger = logger;
        context.Items[Key] = this;
    }

    internal static RequestObservation? Get(HttpContext context) =>
        context.Items.TryGetValue(Key, out var value) ? value as RequestObservation : null;

    // Only these numeric fields on explicit mutation routes may enter diagnostics.
    // Capture before validation so a rejected request can still be identified.
    internal void CapturePurchase(ProtocolRequest request)
    {
        var path = request.RequestPath;
        var route = path.StartsWith("/api0000/", StringComparison.Ordinal) ? path[9..]
            : path.StartsWith("/api/", StringComparison.Ordinal) ? path[5..] : string.Empty;
        var keys = route switch
        {
            "shop/buy_item" => ("shop_item_id", "purchase_num"),
            "raid/shop_buy_item" => ("raid_shop_item_id", "purchase_num"),
            "totalwar/shop_buy_item" => ("totalwar_shop_item_id", "purchase_num"),
            "minigame/shop_buy_item" => ("minigame_shop_item_id", "purchase_num"),
            "item/exchange" => ("item_id", "num"),
            _ => (null, null)
        };
        if (keys.Item1 is null) return;
        PurchaseItemId = Number(request.Body[keys.Item1]);
        PurchaseQuantity = Number(request.Body[keys.Item2!]);
        if (route == "shop/buy_item") ShopCategory = Number(request.Body["shop_category"]);
    }

    private static long? Number(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var integer)) return integer;
        if (value.TryGetValue<long>(out var number)) return number;
        return value.TryGetValue<string>(out var text) && text.Length <= 20 &&
            long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number)
            ? number : null;
    }

    internal void Mark(string stage)
    {
        var now = Stopwatch.GetTimestamp();
        timings[Stage] = timings.GetValueOrDefault(Stage) + Stopwatch.GetElapsedTime(stageStarted, now).TotalMilliseconds;
        stageStarted = now;
        Stage = stage;
    }

    internal void Fail(string outcome, string? code = null, Exception? exception = null)
    {
        FailureStage ??= Stage;
        Outcome = outcome;
        ErrorCode = code is { Length: <= 80 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? code : null;
        ExceptionType = exception?.GetType().Name;
    }

    internal void Complete()
    {
        var finalStage = Stage;
        Mark(Stage);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var aborted = context.RequestAborted.IsCancellationRequested;
        if (aborted && Outcome == "ok") Outcome = "aborted";
        var error = Outcome != "ok" || NativeStatus >= 400 || context.Response.StatusCode >= 400;
        var slowOrLarge = elapsed >= 1000 || PlannedWireBytes >= 1024 * 1024 || PurchaseQuantity >= 9999;
        var level = error || slowOrLarge ? LogLevel.Warning : LogLevel.Information;
        if (!logger.IsEnabled(level) || !Budget.Allow(error, slowOrLarge, out var suppressed)) return;
        var phases = JsonSerializer.Serialize(timings.ToDictionary(x => x.Key, x => Math.Round(x.Value, 2)));
        logger.Log(level,
            "LFRequest trace={TraceId} transport={TransportId} user={UserId} app={ClientVersion} route={Route} " +
            "outcome={Outcome} error={ErrorCode} exception={ExceptionType} stage={Stage} failure_stage={FailureStage} elapsed_ms={ElapsedMs} " +
            "native_status={NativeStatus} http_status={HttpStatus} envelope_bytes={EnvelopeBytes} " +
            "native_response_bytes={NativeResponseBytes} planned_wire_bytes={PlannedWireBytes} " +
            "written_wire_bytes={WrittenWireBytes} write_complete={WriteComplete} aborted={Aborted} " +
            "purchase_item={PurchaseItemId} purchase_quantity={PurchaseQuantity} shop_category={ShopCategory} " +
            "phases_ms={PhasesMs} suppressed={Suppressed}",
            context.TraceIdentifier, TransportId, UserId, ClientVersion, Route, Outcome, ErrorCode, ExceptionType,
            finalStage, FailureStage, Math.Round(elapsed, 2), NativeStatus, context.Response.StatusCode, EnvelopeBytes,
            NativeResponseBytes, PlannedWireBytes, WrittenWireBytes, WriteComplete, aborted,
            PurchaseItemId, PurchaseQuantity, ShopCategory, phases, suppressed);
    }
}

// Separate error capacity prevents normal/large responses from hiding failures.
// At most 192 records/minute/process: 60 errors, 120 slow/large, 12 fast samples.
internal sealed class ObservationBudget
{
    private readonly object gate = new();
    private long window = Stopwatch.GetTimestamp();
    private int errors, slow, fast, samples, suppressed;

    internal bool Allow(bool error, bool slowOrLarge, out int dropped)
    {
        lock (gate)
        {
            dropped = 0;
            if (Stopwatch.GetElapsedTime(window).TotalSeconds >= 60)
            {
                window = Stopwatch.GetTimestamp();
                errors = slow = fast = samples = 0;
            }
            if (!error && !slowOrLarge && ++samples % 100 != 1) return false;
            var allowed = error ? errors++ < 60 : slowOrLarge ? slow++ < 120 : fast++ < 12;
            if (!allowed) { suppressed++; return false; }
            dropped = suppressed;
            suppressed = 0;
            return true;
        }
    }
}
