using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class EncryptedApiTransportTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(100000)]
    [InlineData(1100000)]
    public async Task ObservedResponsePreservesPayloadAndCountsExactWireBytes(int bytes)
    {
        using var rsa = RSA.Create(3072);
        var packet = Seal(rsa, "POST", "/api0000/raid/event/top", [], "private-authorization", 215);
        var context = TransportContext(packet);
        var logger = new ObservationLogger();
        var payload = Encoding.UTF8.GetBytes(new string('x', bytes));
        RequestObservation? observation = null;
        var middleware = new EncryptedApiMiddleware(async c =>
        {
            observation = RequestObservation.Get(c);
            observation!.UserId = 1208;
            observation.Mark("handler");
            await c.Response.Body.WriteAsync(payload);
        });
        await InvokeObserved(middleware, context, rsa, logger);
        var wire = ((MemoryStream)context.Response.Body).ToArray();
        var decoded = Open(packet, Encoding.UTF8.GetString(wire));
        Assert.Equal(payload, Convert.FromBase64String(decoded["body"]!.GetValue<string>()));
        Assert.Equal(200, decoded["status"]!.GetValue<int>());
        Assert.Equal(wire.Length, observation!.PlannedWireBytes);
        Assert.Equal(wire.Length, observation.WrittenWireBytes);
        Assert.Equal(bytes, observation.NativeResponseBytes);
        Assert.True(observation.WriteComplete);
        Assert.Equal(context.TraceIdentifier, context.Response.Headers["X-LF-Trace"].ToString());
        Assert.Null(RequestObservation.Get(context));
        Assert.DoesNotContain("private-authorization", string.Join("\n", logger.Messages));
    }

    [Fact]
    public async Task HandlerFailureKeepsEncrypted500AndLogsOnlyExceptionType()
    {
        using var rsa = RSA.Create(3072);
        var packet = Seal(rsa, "POST", "/api/raid/event/top", [], "secret-token", 215);
        var context = TransportContext(packet);
        var logger = new ObservationLogger();
        var middleware = new EncryptedApiMiddleware(_ => throw new InvalidOperationException("PRIVATE_PLAYER_BODY"));
        await InvokeObserved(middleware, context, rsa, logger);
        var decoded = Open(packet, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
        Assert.Equal(500, decoded["status"]!.GetValue<int>());
        var record = Assert.Single(logger.Messages.Where(x => x.StartsWith("LFRequest ")));
        Assert.Contains("outcome=handler_failed", record);
        Assert.Contains("exception=InvalidOperationException", record);
        Assert.DoesNotContain("PRIVATE_PLAYER_BODY", record);
        Assert.DoesNotContain("secret-token", record);
    }

    [Fact]
    public async Task WriteFailureReportsPartialProgressAndPreservesOriginalException()
    {
        using var rsa = RSA.Create(3072);
        var packet = Seal(rsa, "POST", "/api0000/raid/event/top", [], "", 215);
        var context = TransportContext(packet);
        context.Response.Body = new FailAfterFirstWrite();
        var logger = new ObservationLogger();
        RequestObservation? observation = null;
        var middleware = new EncryptedApiMiddleware(async c =>
        {
            observation = RequestObservation.Get(c);
            await c.Response.WriteAsync("ok");
        });
        await Assert.ThrowsAsync<IOException>(() => InvokeObserved(middleware, context, rsa, logger));
        Assert.False(observation!.WriteComplete);
        Assert.True(observation.WrittenWireBytes > 0);
        Assert.True(observation.WrittenWireBytes < observation.PlannedWireBytes);
        Assert.Equal("write_response", observation.FailureStage);
        Assert.Contains(logger.Messages, x => x.StartsWith("LFRequest ") && x.Contains("outcome=transport_failed"));
    }

    [Fact]
    public async Task CancellationIsObservedWithoutConvertingItToAnEncrypted500()
    {
        using var rsa = RSA.Create(3072);
        var packet = Seal(rsa, "POST", "/api/raid/event/top", [], "", 215);
        var context = TransportContext(packet);
        using var canceled = new CancellationTokenSource();
        context.RequestAborted = canceled.Token;
        var logger = new ObservationLogger();
        var middleware = new EncryptedApiMiddleware(c =>
        {
            RequestObservation.Get(c)!.Mark("handler");
            canceled.Cancel();
            return Task.FromCanceled(c.RequestAborted);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeObserved(middleware, context, rsa, logger));
        Assert.Equal(0, context.Response.Body.Length);
        Assert.Contains(logger.Messages, x => x.Contains("outcome=aborted") && x.Contains("failure_stage=handler"));
    }

    [Fact]
    public async Task InvalidEnvelopeIsObservedWithoutLoggingItsBody()
    {
        using var rsa = RSA.Create(3072);
        var packet = Seal(rsa, "POST", "/api/user/home", [], "", 215);
        var context = TransportContext(packet);
        context.Request.Body = new MemoryStream("PRIVATE_INVALID_BODY"u8.ToArray());
        var logger = new ObservationLogger();
        await InvokeObserved(new EncryptedApiMiddleware(_ => throw new Exception("must not call")), context, rsa, logger);
        Assert.Equal(400, context.Response.StatusCode);
        var record = Assert.Single(logger.Messages.Where(x => x.StartsWith("LFRequest ")));
        Assert.Contains("outcome=invalid_transport", record);
        Assert.DoesNotContain("PRIVATE_INVALID_BODY", record);
    }

    [Fact]
    public void ObservationBudgetBoundsVolumeAndReservesErrorCapacity()
    {
        var budget = new ObservationBudget();
        Assert.Equal(120, Enumerable.Range(0, 1000).Count(_ => budget.Allow(false, true, out _)));
        Assert.Equal(60, Enumerable.Range(0, 1000).Count(_ => budget.Allow(true, false, out _)));
        Assert.Equal(12, Enumerable.Range(0, 10000).Count(_ => budget.Allow(false, false, out _)));
    }

    [Theory]
    [InlineData("/api/shop/buy_item", "shop_item_id", "purchase_num", false)]
    [InlineData("/api0000/shop/buy_item", "shop_item_id", "purchase_num", true)]
    [InlineData("/api/raid/shop_buy_item", "raid_shop_item_id", "purchase_num", false)]
    [InlineData("/api0000/totalwar/shop_buy_item", "totalwar_shop_item_id", "purchase_num", true)]
    [InlineData("/api/minigame/shop_buy_item", "minigame_shop_item_id", "purchase_num", false)]
    [InlineData("/api0000/item/exchange", "item_id", "num", true)]
    public void PurchaseObservationKeepsOnlyAllowlistedNumericFields(string path, string itemKey, string quantityKey, bool strings)
    {
        var logger = new ObservationLogger();
        var observation = new RequestObservation(new DefaultHttpContext(), logger);
        var body = new JsonObject
        {
            [itemKey] = strings ? JsonValue.Create("810028") : JsonValue.Create(810028),
            [quantityKey] = strings ? JsonValue.Create("10000") : JsonValue.Create(10000),
            ["shop_category"] = 1, ["request_id"] = "PRIVATE_OPERATION", ["uuid"] = "PRIVATE_UUID"
        };
        observation.CapturePurchase(new(new ProtocolHeader(), body, true, "PRIVATE_KEY", null) { RequestPath = path });
        Assert.Equal(810028L, observation.PurchaseItemId);
        Assert.Equal(10000L, observation.PurchaseQuantity);
        Assert.Equal(path.EndsWith("/shop/buy_item", StringComparison.Ordinal) ? 1L : (long?)null, observation.ShopCategory);
        observation.Complete();
        var record = Assert.Single(logger.Messages);
        Assert.Contains("purchase_item=810028 purchase_quantity=10000", record);
        Assert.DoesNotContain("PRIVATE_", record);
    }

    [Theory]
    [InlineData("/api/user/home")]
    [InlineData("/api/shop/list")]
    [InlineData("/other/shop/buy_item")]
    public void PurchaseObservationIgnoresNonMutationRoutes(string path)
    {
        var observation = new RequestObservation(new DefaultHttpContext(), new ObservationLogger());
        observation.CapturePurchase(new(new ProtocolHeader(), new JsonObject
        { ["shop_item_id"] = 810028, ["purchase_num"] = 10000, ["shop_category"] = 1 }, true, "", null)
        { RequestPath = path });
        Assert.Null(observation.PurchaseItemId);
        Assert.Null(observation.PurchaseQuantity);
        Assert.Null(observation.ShopCategory);
    }

    [Fact]
    public void PurchaseObservationDoesNotLogArbitraryValuesOrThrowOnInvalidShapes()
    {
        var observation = new RequestObservation(new DefaultHttpContext(), new ObservationLogger());
        observation.CapturePurchase(new(new ProtocolHeader(), new JsonObject
        { ["shop_item_id"] = "PRIVATE_ITEM", ["purchase_num"] = new JsonArray(10000), ["shop_category"] = new JsonObject() }, true, "", null)
        { RequestPath = "/api/shop/buy_item" });
        Assert.Null(observation.PurchaseItemId);
        Assert.Null(observation.PurchaseQuantity);
        Assert.Null(observation.ShopCategory);
    }

    private static Task InvokeObserved(EncryptedApiMiddleware middleware, HttpContext context, RSA rsa, ObservationLogger logger)
    {
        var policy = Options.Create(new ServerProtectionOptions { RequireEncryptedApiTransport = true,
            MinimumClientVersionCode = 200, TransportPrivateKeyPkcs8Base64 = Convert.ToBase64String(rsa.ExportPkcs8PrivateKey()) });
        var limits = Options.Create(new RateLimiterOptions { GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(
            _ => RateLimitPartition.GetNoLimiter("test")) });
        return middleware.InvokeAsync(context, new EncryptedApiTransport(policy),
            new EncryptedApiReplayGuard(new ConfigurationBuilder().Build(), TimeProvider.System),
            policy, limits, TimeProvider.System, logger);
    }

    private sealed class ObservationLogger : ILogger<EncryptedApiMiddleware>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, ex));
    }

    private sealed class FailAfterFirstWrite : MemoryStream
    {
        private int writes;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++writes > 1) throw new IOException("PRIVATE_WRITE_FAILURE");
            return base.WriteAsync(buffer, cancellationToken);
        }
    }
}
