using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
namespace LostFlag.Server.Application;

public sealed class HolidayLetterOptions
{
    // Candidates cannot issue gifts without an explicit production opt-in.
    public bool Enabled { get; set; }
    // The annual catalog is prepared on the server; only due letters reach players.
    public string AnnualCatalogPath { get; set; } = string.Empty;
    public string AnnualCatalogSha256 { get; set; } = string.Empty;
}
public sealed class HolidayLetterService(HolidayLetterCatalog catalog, IHolidayLetterStore store,
    IOptions<HolidayLetterOptions> options, TimeProvider clock, ILogger<HolidayLetterService> logger)
{
    public async Task DeliverDueAsync(long userId, CancellationToken ct)
    {
        if (!options.Value.Enabled) return;
        var now = clock.GetUtcNow();
        foreach (var holiday in catalog.Events.Where(h => now >= h.StartsAt && now < h.EndsAt))
        {
            var result = await store.DeliverAsync(userId, holiday, now, ct);
            if (result is { Status: PresentboxDeliveryStatus.Created, Item: { } item })
                logger.LogInformation("Holiday letter user={UserId} holiday={HolidayId} unit={UnitId} slot={SlotId}",
                    userId, holiday.Id, item.SourceId, item.SlotId);
        }
    }
}
