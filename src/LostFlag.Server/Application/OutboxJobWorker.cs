using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

public sealed class OutboxJobWorker(
    OutboxJobDispatcher dispatcher,
    IOptions<OutboxJobOptions> options,
    TimeProvider timeProvider,
    ILogger<OutboxJobWorker> logger) : BackgroundService
{
    private readonly OutboxJobOptions settings = options.Value;
    private readonly string workerId =
        Guid.NewGuid().ToString("N");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Enabled)
        {
            logger.LogInformation("Transactional outbox worker is disabled");
            return;
        }

        if (!dispatcher.HasHandlers)
        {
            throw new InvalidOperationException(
                "Transactional outbox cannot be enabled without at least one registered handler.");
        }

        var pollInterval = TimeSpan.FromMilliseconds(settings.PollIntervalMilliseconds);
        var leaseDuration = TimeSpan.FromSeconds(settings.LeaseSeconds);
        logger.LogInformation(
            "Transactional outbox worker started: worker={WorkerId}, batch={BatchSize}, leaseSeconds={LeaseSeconds}",
            workerId,
            settings.BatchSize,
            settings.LeaseSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            OutboxDispatchResult? result = null;
            try
            {
                result = await dispatcher.DispatchOnceAsync(
                    workerId,
                    timeProvider.GetUtcNow(),
                    leaseDuration,
                    settings.BatchSize,
                    stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Transactional outbox polling failed");
            }

            if (result?.LeasedCount == settings.BatchSize)
            {
                continue;
            }

            try
            {
                await Task.Delay(pollInterval, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        logger.LogInformation("Transactional outbox worker stopped: worker={WorkerId}", workerId);
    }
}
