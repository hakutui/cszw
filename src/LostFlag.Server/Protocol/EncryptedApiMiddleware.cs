using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Endpoints;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Protocol;

public sealed class EncryptedApiMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, EncryptedApiTransport crypto,
        EncryptedApiReplayGuard replay, IOptions<ServerProtectionOptions> policy,
        IOptions<RateLimiterOptions> limits, TimeProvider time, ILogger<EncryptedApiMiddleware> logger)
    {
        if (context.Request.Path != "/transport/v1")
        {
            await InvokeCoreAsync(context, crypto, replay, policy, limits, time, logger);
            return;
        }
        var observation = new RequestObservation(context, logger);
        try
        {
            await InvokeCoreAsync(context, crypto, replay, policy, limits, time, logger);
        }
        catch (OperationCanceledException ex)
        {
            observation.Fail(context.RequestAborted.IsCancellationRequested ? "aborted" : "canceled", exception: ex);
            throw;
        }
        catch (Exception ex)
        {
            observation.Fail("transport_failed", exception: ex);
            throw;
        }
        finally
        {
            // Observability must never change a response or replace its exception.
            try { observation.Complete(); } catch (Exception) { }
            context.Items.Remove(RequestObservation.Key);
        }
    }

    private async Task InvokeCoreAsync(HttpContext context, EncryptedApiTransport crypto,
        EncryptedApiReplayGuard replay, IOptions<ServerProtectionOptions> policy,
        IOptions<RateLimiterOptions> limits, TimeProvider time, ILogger<EncryptedApiMiddleware> logger)
    {
        var observation = RequestObservation.Get(context);
        var options = policy.Value;
        if (context.Request.Path != "/transport/v1")
        {
            var path = context.Request.Path;
            // Cached native routing can still point at the public API after an APK
            // update. This fixed-key endpoint returns only public connection settings.
            var publicStartup = HttpMethods.IsPost(context.Request.Method) &&
                (path == "/api/general/startup" || path == "/api0000/general/startup");
            if (options.RequireEncryptedApiTransport && !publicStartup && (path.StartsWithSegments("/api") ||
                path.StartsWithSegments("/api0000")))
            {
                context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
                await context.Response.WriteAsJsonAsync(new { error = "client_update_required", message = options.UpdateMessage,
                    minimum_version_code = options.MinimumClientVersionCode, latest_version = options.LatestClientVersion }, context.RequestAborted);
                return;
            }
            await next(context);
            return;
        }
        if (!options.RequireEncryptedApiTransport || context.Request.Method != "POST")
        {
            context.Response.StatusCode = 404;
            return;
        }
        // The encrypted envelope can carry login or ordinary gameplay. Apply
        // the hot-update limiter only after its inner route has been decoded.
        TransportRequest request;
        observation?.Mark("read_envelope");
        try
        {
            if (context.Request.ContentLength > EncryptedApiTransport.MaxEnvelopeBytes) throw new CryptographicException();
            using var raw = new MemoryStream();
            var buffer = new byte[16384];
            int count;
            while ((count = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                if (raw.Length + count > EncryptedApiTransport.MaxEnvelopeBytes) throw new CryptographicException();
                raw.Write(buffer, 0, count);
                if (observation is not null) observation.EnvelopeBytes += count;
            }
            observation?.Mark("decrypt_envelope");
            request = crypto.Decode(JsonNode.Parse(raw.ToArray()) as JsonObject ?? throw new CryptographicException(), time.GetUtcNow());
            if (observation is not null)
            {
                observation.TransportId = request.Id;
                observation.Route = request.Path;
                observation.ClientVersion = request.Version;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException or
                                  InvalidOperationException or NullReferenceException)
        {
            observation?.Fail("invalid_transport", exception: ex);
            context.Response.StatusCode = 400;
            await context.Response.WriteAsJsonAsync(new { error = "invalid_encrypted_transport" }, context.RequestAborted);
            return;
        }
        try
        {
            observation?.Mark("replay_guard");
            bool claimed;
            try { claimed = await replay.ClaimAsync(request.Id, context.RequestAborted); }
            catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
            {
                observation?.Fail("replay_guard_failed", exception: ex);
                logger.LogError("Encrypted API replay guard unavailable ({ExceptionType}).", ex.GetType().Name);
                await Reply(503, "{\"error\":\"encrypted_transport_unavailable\"}"u8.ToArray());
                return;
            }
            if (!claimed)
            {
                observation?.Fail("replay_rejected");
                await Reply(409, "{\"error\":\"transport_replay_rejected\"}"u8.ToArray());
                return;
            }
            if (request.Version < options.MinimumClientVersionCode)
            {
                observation?.Fail("client_update_required");
                await Reply(426, JsonSerializer.SerializeToUtf8Bytes(new { error = "client_update_required",
                    message = options.UpdateMessage, minimum_version_code = options.MinimumClientVersionCode,
                    latest_version = options.LatestClientVersion }));
                return;
            }
            var originalBody = context.Response.Body;
            await using var response = new BoundedResponseStream();
            context.Items[ClientDeviceDiagnostic.ContextKey] = request.DeviceDiagnostic;
            context.Request.Method = request.Method;
            context.Request.Path = request.Path;
            context.Request.QueryString = QueryString.Empty;
            context.Request.Headers.Remove("Authorization");
            if (request.Authorization.Length > 0) context.Request.Headers.Authorization = request.Authorization;
            context.Request.Headers.Remove("X-LF-Operation-Id");
            if (request.Operation.Length > 0) context.Request.Headers["X-LF-Operation-Id"] = request.Operation;
            context.Request.Headers[ClientVersionFilter.HeaderName] = request.Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
            context.Request.Headers.Remove("Transfer-Encoding");
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = request.Body.Length;
            context.Request.Body = new MemoryStream(request.Body, writable: false);
            context.Response.Body = response;
            var status = 500;
            var contentType = "application/json";
            try
            {
                observation?.Mark("application");
                await next(context);
                status = context.Response.StatusCode;
                contentType = context.Response.ContentType ?? contentType;
            }
            catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
            {
                observation?.Fail("handler_failed", exception: ex);
                logger.LogError("Encrypted API handler failed ({ExceptionType}).", ex.GetType().Name);
                response.SetLength(0);
                await response.WriteAsync("{\"error\":\"server_error\"}"u8.ToArray(), context.RequestAborted);
                status = 500;
            }
            finally { context.Response.Body = originalBody; }
            await Reply(status, response.GetBuffer().AsMemory(0, checked((int)response.Length)), contentType);
        }
        finally
        {
            context.Items.Remove(ClientDeviceDiagnostic.ContextKey);
            CryptographicOperations.ZeroMemory(request.Key);
        }

        async Task Reply(int status, ReadOnlyMemory<byte> body, string contentType = "application/json")
        {
            context.Response.Headers.Clear();
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-LF-Trace"] = context.TraceIdentifier;
            if (observation is not null)
            {
                observation.NativeStatus = status;
                observation.NativeResponseBytes = body.Length;
            }
            await EncryptedApiTransport.WriteResponseAsync(context.Response.Body, request, status,
                contentType, body, context.RequestAborted, observation);
            if (observation is not null) observation.WriteComplete = true;
        }
    }

    internal sealed class BoundedResponseStream : MemoryStream
    {
        internal const int MaximumBytes = 32 * 1024 * 1024;

        private void CheckWrite(int count)
        {
            if (count > MaximumBytes - Position)
                throw new InvalidOperationException("Transport response exceeds limit.");
        }

        public override void Write(byte[] buffer, int offset, int count)
        { CheckWrite(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer)
        { CheckWrite(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value)
        { CheckWrite(1); base.WriteByte(value); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        { CheckWrite(count); return base.WriteAsync(buffer, offset, count, cancellationToken); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { CheckWrite(buffer.Length); return base.WriteAsync(buffer, cancellationToken); }
        public override void SetLength(long value)
        {
            if (value > MaximumBytes) throw new InvalidOperationException("Transport response exceeds limit.");
            base.SetLength(value);
        }
    }
}
