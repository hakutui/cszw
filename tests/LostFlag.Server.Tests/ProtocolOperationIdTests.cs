using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ProtocolOperationIdTests
{
    [Theory]
    [MemberData(nameof(NativeMutationOperationIdTests.NativePaths), MemberType = typeof(NativeMutationOperationIdTests))]
    public async Task ExecutorPromotesNativeBodyIdAfterActualEncryptedDecode(string route)
    {
        foreach (var prefix in new[] { "/api", "/api0000" })
        {
            ProtocolRequest? captured = null;
            var response = await ExecuteAsync(null, (request, _) =>
            {
                captured = request;
                return Task.FromResult(new FlowResponse(new JsonObject()));
            }, prefix + route, new JsonObject { ["request_id"] = "native-encrypted-193", ["domain"] = 7 });
            Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
            Assert.Equal("native-encrypted-193", captured!.OperationId);
            Assert.False(captured.Body.ContainsKey("request_id"));
            Assert.Equal(7, captured.Body["domain"]!.GetValue<int>());
        }
    }

    [Fact]
    public async Task ExecutorRejectsConflictingHeaderAndBodyBeforeHandler()
    {
        var invoked = false;
        var response = await ExecuteAsync(headers => headers["X-LF-Operation-Id"] = "header-id",
            (_, _) => { invoked = true; return Task.FromResult(new FlowResponse(new JsonObject())); },
            "/api0000/item/exchange", new JsonObject { ["request_id"] = "body-id" });
        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal("operation_id_conflict", response.Envelope["error"]!["code"]!.GetValue<string>());
        Assert.False(invoked);
    }

    [Fact]
    public async Task ExecutorPassesValidOperationIdToHandler()
    {
        ProtocolRequest? captured = null;

        var response = await ExecuteAsync(
            headers => headers["X-LF-Operation-Id"] = "retry.01_part:step-2",
            (request, _) =>
            {
                captured = request;
                return Task.FromResult(new FlowResponse(new JsonObject()));
            });

        Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
        Assert.Equal("retry.01_part:step-2", captured!.OperationId);
    }

    [Fact]
    public async Task ExecutorLeavesOperationIdNullWhenHeaderIsAbsent()
    {
        ProtocolRequest? captured = null;

        var response = await ExecuteAsync(
            null,
            (request, _) =>
            {
                captured = request;
                return Task.FromResult(new FlowResponse(new JsonObject()));
            });

        Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
        Assert.Null(captured!.OperationId);
    }

    [Fact]
    public async Task ExecutorTrimsAsciiWhitespaceFromOperationId()
    {
        ProtocolRequest? captured = null;

        var response = await ExecuteAsync(
            headers => headers["X-LF-Operation-Id"] = " \toperation.id\r\n ",
            (request, _) =>
            {
                captured = request;
                return Task.FromResult(new FlowResponse(new JsonObject()));
            });

        Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
        Assert.Equal("operation.id", captured!.OperationId);
    }

    [Fact]
    public async Task ExecutorRejectsOperationIdWithInvalidCharacters()
    {
        var response = await ExecuteAsync(
            headers => headers["X-LF-Operation-Id"] = "operation/id");

        AssertOperationIdInvalid(response);
    }

    [Fact]
    public async Task ExecutorRejectsMultipleOperationIdValues()
    {
        var response = await ExecuteAsync(headers =>
        {
            headers.Append("X-LF-Operation-Id", "first");
            headers.Append("X-LF-Operation-Id", "second");
        });

        AssertOperationIdInvalid(response);
    }

    [Fact]
    public async Task ExecutorRejectsBlankOperationId()
    {
        var response = await ExecuteAsync(
            headers => headers["X-LF-Operation-Id"] = " \t\r\n ");

        AssertOperationIdInvalid(response);
    }

    [Fact]
    public async Task ExecutorRejectsOperationIdLongerThan128Characters()
    {
        var response = await ExecuteAsync(
            headers => headers["X-LF-Operation-Id"] = new string('a', 129));

        AssertOperationIdInvalid(response);
    }

    private static async Task<ProtocolExecutionResponse> ExecuteAsync(
        Action<IHeaderDictionary>? configureHeaders,
        Func<ProtocolRequest, CancellationToken, Task<FlowResponse>>? handler = null,
        string path = "/api0000/test/operation-id", JsonObject? body = null)
    {
        var options = new LostFlagOptions();
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var envelope = BuildEncryptedEnvelope(crypto, body);
        var bytes = Encoding.UTF8.GetBytes(envelope.ToJsonString());
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        context.Response.Body = new MemoryStream();
        configureHeaders?.Invoke(context.Request.Headers);

        using var services = CreateServices(options);
        context.RequestServices = services;
        var codec = new ProtocolCodec(
            crypto,
            Options.Create(options),
            NullLogger<ProtocolCodec>.Instance);
        var result = await ProtocolEndpointExecutor.ExecuteAsync(
            context,
            ProtocolKeyMode.Fixed,
            codec,
            new InMemoryPlayerStore(),
            handler ?? ((_, _) => Task.FromResult(new FlowResponse(new JsonObject()))),
            NullLoggerFactory.Instance);
        await result.ExecuteAsync(context);

        context.Response.Body.Position = 0;
        var responseJson = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return new ProtocolExecutionResponse(
            context.Response.StatusCode,
            JsonNode.Parse(responseJson)!.AsObject());
    }

    private static JsonObject BuildEncryptedEnvelope(ProtocolCrypto crypto, JsonObject? body)
    {
        var ciphertext = crypto.Encrypt(body?.ToJsonString() ?? "{}", ProtocolCrypto.FixedKey);
        return new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0",
                ["res_version"] = "operation-id-test",
                ["user_id"] = string.Empty,
                ["access_token"] = string.Empty,
                ["device_type"] = "1",
                ["session_id"] = string.Empty,
                ["crypto_key"] = ProtocolCrypto.FixedKey,
                ["hash"] = crypto.ComputeHash(ciphertext)
            },
            ["body"] = ciphertext
        };
    }

    private static ServiceProvider CreateServices(LostFlagOptions options)
    {
        var services = new ServiceCollection();
        services.AddSingleton<EventCompatibilitySnapshotAccessor>();
        services.AddSingleton<IContentReleaseStore, InMemoryContentReleaseStore>();
        services.AddSingleton<ContentReleaseRequestSnapshotResolver>();
        services.AddSingleton<ContentReleaseRequestSnapshotAccessor>();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(Options.Create(new ServerProtectionOptions()));
        services.AddSingleton<AuthenticatedAccountRateLimiter>();
        services.AddSingleton(
            new EventCompatibilityTimeResolver(
                null!,
                null!,
                Options.Create(new EventOptions()),
                Options.Create(options)));
        return services.BuildServiceProvider();
    }

    private static void AssertOperationIdInvalid(ProtocolExecutionResponse response)
    {
        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal(
            "operation_id_invalid",
            response.Envelope["error"]!["code"]!.GetValue<string>());
    }

    private sealed record ProtocolExecutionResponse(int StatusCode, JsonObject Envelope);
}
