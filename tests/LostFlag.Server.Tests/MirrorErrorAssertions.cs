using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

internal static class MirrorErrorAssertions
{
    public static string Reason(ProtocolHttpResponse response) =>
        (response.Envelope["error"]!["reason"] ?? response.Envelope["error"]!["code"])!.GetValue<string>();

    public static void Rejected(ProtocolHttpResponse response)
    {
        if (response.Envelope["error"]?["reason"] is null)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            return;
        }
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("4200", response.Envelope["error"]!["code"]!.GetValue<string>());
        Assert.Equal("50", response.Envelope["error"]!["btns"]![0]!["type"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(response.Envelope["error"]!["mes"]!.GetValue<string>()));
    }
}
