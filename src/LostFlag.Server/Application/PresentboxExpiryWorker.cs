using LostFlag.Server.Storage;
namespace LostFlag.Server.Application;

public sealed class PresentboxExpiryWorker(IPresentboxStore store, TimeProvider clock,
    ILogger<PresentboxExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(1),clock);
        while(!stoppingToken.IsCancellationRequested)
        {
            try { await store.ExpireAsync(clock.GetUtcNow(),stoppingToken); }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { return; }
            catch(Exception error) { logger.LogError(error,"Present-box expiry batch failed; next scheduled batch in one minute"); }
            if(!await timer.WaitForNextTickAsync(stoppingToken)) return;
        }
    }
}
