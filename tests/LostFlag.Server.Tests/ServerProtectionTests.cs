using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ServerProtectionTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    [Theory]
    [InlineData("/resources/Master/test.pack", true)]
    [InlineData("/client-patches/android/1.9.6/manifest.json", true)]
    [InlineData("/api0000/general/resource_packages", true)]
    [InlineData("/api/general/resource_packages", true)]
    [InlineData("/transport/v1", false)]
    [InlineData("/api0000/user/home", false)]
    [InlineData("/api0000/diagnostics/report", false)]
    public void RateLimitScopeIsOnlyHotUpdate(string path, bool expected) =>
        Assert.Equal(expected, HotUpdateRequestPolicy.IsHotUpdate(new PathString(path)));

    [Fact]
    public async Task NormalRequestsRemainUnlimitedAndPublicHealthIsMinimal()
    {
        using var factory = new ProtectionFactory(ipLimit: 10);
        using var client = factory.CreateClient();
        for (var i = 0; i < 10; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/health/live");
            request.Headers.Add("X-Forwarded-For", $"203.0.113.{i + 1}");
            request.Headers.Add("X-Forwarded-Proto", "https");
            var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.Single(body);
            Assert.Equal("ok", body["status"]!.GetValue<string>());
        }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public void TrustedProxyUsesRealIpAndConcurrencyIsBounded()
    {
        using var factory = new ProtectionFactory(ipLimit: 10, concurrency: 1);
        using var client = factory.CreateClient();
        var forwarded = factory.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>>().Value;
        Assert.Contains(IPAddress.Parse("192.0.2.80"), forwarded.KnownProxies);
        Assert.Equal(1, forwarded.ForwardLimit);
        var limiter = factory.Services.GetRequiredService<IOptions<RateLimiterOptions>>().Value.GlobalLimiter!;
        var firstContext = new DefaultHttpContext();firstContext.Request.Path = "/resources/Master/test.pack";
        var secondContext = new DefaultHttpContext();secondContext.Request.Path = "/client-patches/android/1.9.6/manifest.json";
        using var first = limiter.AttemptAcquire(firstContext);
        using var second = limiter.AttemptAcquire(secondContext);
        using var gameplay = limiter.AttemptAcquire(new DefaultHttpContext());
        Assert.True(first.IsAcquired);
        Assert.False(second.IsAcquired);
        Assert.True(gameplay.IsAcquired);
    }

    [Fact]
    public async Task TrustedProxySeparatesPlayersWhileUntrustedProxyCannotChooseIp()
    {
        using var factory = new ProtectionFactory(ipLimit: 10);
        using var client = factory.CreateClient();
        for (var i = 0; i < 80; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/resources/not-found.pack");
            request.Headers.Add("X-Test-Peer", "192.0.2.80");
            request.Headers.Add("X-Forwarded-For", i % 2 == 0 ? "203.0.113.10" : "203.0.113.11");
            request.Headers.Add("X-Forwarded-Proto", "https");
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(request)).StatusCode);
        }
        using var limited = new HttpRequestMessage(HttpMethod.Get, "/resources/not-found.pack");
        limited.Headers.Add("X-Test-Peer", "192.0.2.80");
        limited.Headers.Add("X-Forwarded-For", "203.0.113.10");
        limited.Headers.Add("X-Forwarded-Proto", "https");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(limited)).StatusCode);
    }

    private static HttpClient CurrentClient(ProtectionFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(ClientVersionFilter.HeaderName, "200");
        return client;
    }

    internal sealed class ProtectionFactory(int accountBurst = 80, int ipLimit = 600, int concurrency = 64, string? connectionString = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", "Diagnostic");
            builder.UseSetting("Storage:Provider", connectionString is null ? "InMemory" : "Postgres");
            if (connectionString is not null) builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("PublicBeta:Enabled", "false");
            builder.UseSetting("LostFlag:RequireSessionId", "true");

            builder.UseSetting("ServerProtection:Enabled", "true");
            builder.UseSetting("ServerProtection:MinimumClientVersionCode", "200");
            builder.UseSetting("ServerProtection:AccountBurst", accountBurst.ToString());
            builder.UseSetting("ServerProtection:IpRequestsPerMinute", ipLimit.ToString());
            builder.UseSetting("ServerProtection:MaxConcurrentRequests", concurrency.ToString());
            builder.UseSetting("ReverseProxy:KnownProxies:0", "192.0.2.80");
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter, TestPeerStartupFilter>());
        }
    }

    private sealed class TestPeerStartupFilter : IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
        {
            Microsoft.AspNetCore.Builder.UseExtensions.Use(app, async (context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers["X-Test-Peer"].FirstOrDefault() ?? "192.0.2.81");
                await nextMiddleware();
            });
            next(app);
        };
    }
}
