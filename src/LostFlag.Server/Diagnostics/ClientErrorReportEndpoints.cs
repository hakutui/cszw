using System.Buffers;
using Microsoft.AspNetCore.Http.Features;

namespace LostFlag.Server.Diagnostics;

public static class ClientErrorReportEndpoints
{
    public static IServiceCollection AddClientErrorReports(this IServiceCollection services, IConfiguration configuration)
    {
        var options = new ClientErrorReportOptions();
        try { configuration.GetSection(ClientErrorReportOptions.SectionName).Bind(options); }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException or ArgumentException)
        {
            options.ConfigurationBindingFailed = true;
        }
        services.AddSingleton(options);
        services.AddSingleton(provider => new ClientErrorReportStore(options,
            provider.GetRequiredService<IWebHostEnvironment>().WebRootPath ??
            Path.Combine(provider.GetRequiredService<IWebHostEnvironment>().ContentRootPath, "wwwroot")));
        services.AddSingleton<ClientErrorReportReceiver>();
        services.AddSingleton<AuthenticatedClientDiagnosticFlow>();
        services.AddHostedService<ClientErrorReportCleanup>();
        return services;
    }

    public static IEndpointConventionBuilder MapClientErrorReports(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/diagnostics/v1/client-errors",
            (HttpContext context, ClientErrorReportReceiver receiver) => receiver.HandleAsync(context))
            .AllowAnonymous();
}

public sealed class ClientErrorReportReceiver
{
    private readonly ClientErrorReportOptions _options;
    private readonly ClientErrorReportStore _store;
    private readonly ClientErrorReportRateLimiter? _rateLimiter;
    private readonly SemaphoreSlim _inFlight;
    private readonly TimeProvider _clock;

    public ClientErrorReportReceiver(ClientErrorReportOptions options, ClientErrorReportStore store, TimeProvider? clock = null)
    {
        _options = options;
        _store = store;
        _clock = clock ?? TimeProvider.System;
        if (options.IsValid())
            _rateLimiter = new ClientErrorReportRateLimiter(options, _clock);
        _inFlight = new SemaphoreSlim(options.IsValid() ? options.MaximumInFlight : 1);
    }

    public async Task HandleAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!_options.Enabled)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!_store.IsEnabled || _rateLimiter is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        // Diagnostic uploads have no frequency quota; retain bounded storage concurrency.
        if (!_inFlight.Wait(0))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        byte[]? buffer = null;
        try
        {
            var request = context.Request;
            // Compression is deliberately unsupported; never decompress an anonymous body.
            if (request.Headers.ContainsKey("Content-Encoding"))
            {
                context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                return;
            }
            var contentType = request.ContentType;
            if (contentType is null || !string.Equals(contentType.Split(';', 2)[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                return;
            }
            if (request.ContentLength > ClientErrorReport.MaximumBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false })
                sizeFeature.MaxRequestBodySize = ClientErrorReport.MaximumBodyBytes;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(_options.RequestTimeoutSeconds));
            buffer = ArrayPool<byte>.Shared.Rent(ClientErrorReport.MaximumBodyBytes + 1);
            var count = 0;
            while (count <= ClientErrorReport.MaximumBodyBytes)
            {
                var read = await request.Body.ReadAsync(buffer.AsMemory(count, ClientErrorReport.MaximumBodyBytes + 1 - count), timeout.Token);
                if (read == 0)
                    break;
                count += read;
            }
            if (count > ClientErrorReport.MaximumBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            if (!ClientErrorReport.TryParse(buffer.AsMemory(0, count), _clock.GetUtcNow(), out var report))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            context.Response.StatusCode = _store.TryWrite(report!) switch
            {
                ClientErrorReportWriteResult.Stored or ClientErrorReportWriteResult.Duplicate => StatusCodes.Status204NoContent,
                ClientErrorReportWriteResult.Invalid => StatusCodes.Status400BadRequest,
                _ => StatusCodes.Status503ServiceUnavailable
            };
        }
        catch (OperationCanceledException)
        {
            if (!context.RequestAborted.IsCancellationRequested)
                context.Response.StatusCode = StatusCodes.Status408RequestTimeout;
        }
        catch (BadHttpRequestException exception)
        {
            context.Response.StatusCode = exception.StatusCode == StatusCodes.Status413PayloadTooLarge
                ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status400BadRequest;
        }
        catch (IOException)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
        finally
        {
            if (buffer is not null)
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            _inFlight.Release();
        }
    }

    public bool AuthenticatedEnabled => _options.Enabled;
    public bool AuthenticatedAvailable => _store.IsEnabled && _rateLimiter is not null;
    public bool TryAcquireAuthenticated(HttpContext context) =>
        _rateLimiter is not null && _rateLimiter.TryAcquire(context.Connection.RemoteIpAddress);
    public bool TryAcquireInFlight() => _inFlight.Wait(0);
    public void ReleaseInFlight() => _inFlight.Release();
}

public sealed class ClientErrorReportCleanup(ClientErrorReportOptions options, ClientErrorReportStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!store.IsEnabled)
            return;
        store.Cleanup(); // Startup cleanup completes before this service first yields.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.CleanupIntervalSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                store.Cleanup();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
