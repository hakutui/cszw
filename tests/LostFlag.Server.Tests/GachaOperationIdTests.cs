using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class GachaOperationIdTests
{
    [Fact]
    public void MissingBodyRequestIdUsesHeaderOperationId()
    {
        var request = Request(new JsonObject(), "header-operation");

        Assert.Equal("header-operation", GachaFlowService.ReadNormalGachaOperationId(request));
    }

    [Fact]
    public void ValidBodyRequestIdIsAcceptedWithoutHeader()
    {
        var request = Request(new JsonObject { ["request_id"] = "body-operation" });

        Assert.Equal("body-operation", GachaFlowService.ReadNormalGachaOperationId(request));
    }

    [Fact]
    public void MatchingBodyAndHeaderRequestIdsAreAccepted()
    {
        var request = Request(
            new JsonObject { ["request_id"] = "same-operation" },
            "same-operation");

        Assert.Equal("same-operation", GachaFlowService.ReadNormalGachaOperationId(request));
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid/id")]
    public void InvalidBodyRequestIdIsRejected(string requestId)
    {
        var request = Request(new JsonObject { ["request_id"] = requestId });

        var exception = Assert.Throws<ProtocolException>(
            () => GachaFlowService.ReadNormalGachaOperationId(request));

        Assert.Equal("operation_id_invalid", exception.Code);
    }

    [Fact]
    public void NonStringBodyRequestIdIsRejected()
    {
        var request = Request(new JsonObject { ["request_id"] = 123 });

        var exception = Assert.Throws<ProtocolException>(
            () => GachaFlowService.ReadNormalGachaOperationId(request));

        Assert.Equal("operation_id_invalid", exception.Code);
    }

    [Fact]
    public void ConflictingBodyAndHeaderRequestIdsAreRejected()
    {
        var request = Request(
            new JsonObject { ["request_id"] = "body-operation" },
            "header-operation");

        var exception = Assert.Throws<ProtocolException>(
            () => GachaFlowService.ReadNormalGachaOperationId(request));

        Assert.Equal("normal_gacha_request_conflict", exception.Code);
    }

    private static ProtocolRequest Request(JsonObject body, string? headerOperationId = null) =>
        new(new ProtocolHeader(), body, true, "test-key", null)
        {
            OperationId = headerOperationId
        };
}
