using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class Client195PatchCompatibilityTests
{
    [Theory]
    [InlineData(218, "7.4.0+lf195p1", true, true)]
    [InlineData(218, "7.4.0", true, false)]
    [InlineData(217, "7.4.0+lf195p1", true, false)]
    [InlineData(218, "7.4.0+lf195p1", false, false)]
    [InlineData(218, "7.4.0+lf195p1-extra", true, false)]
    public void UnpatchedClientsCannotSeeOrStartTheDummy(int version, string marker, bool encrypted, bool supported)
    {
        var request = new ProtocolRequest(new() { AppVersion = marker }, new(), encrypted, "", null)
            { ClientVersion = version };
        var body = new JsonObject
        {
            ["user_trainings"] = new JsonArray(new JsonObject { ["stage_id"] = "401" },
                new JsonObject { ["stage_id"] = "404" }),
            ["released_training_ids"] = new JsonArray("401", "404"),
            ["unrelated"] = "404"
        };
        Client195PatchCompatibility.Project(request, body);
        Assert.Equal(supported, Client195PatchCompatibility.SupportsPatch(request));
        Assert.Equal(supported ? 2 : 1, body["user_trainings"]!.AsArray().Count);
        Assert.Equal(supported ? 2 : 1, body["released_training_ids"]!.AsArray().Count);
        Assert.Equal("404", body["unrelated"]!.ToString());
        if (supported) Client195PatchCompatibility.RequirePatch(request);
        else Assert.Equal("client195_patch_required",
            Assert.Throws<ProtocolException>(() => Client195PatchCompatibility.RequirePatch(request)).Code);
    }
    [Theory]
    [InlineData(219, "npcr1", true, true)]
    [InlineData(218, "npcr1", true, false)]
    [InlineData(219, "7.4.0+lf195p1", true, false)]
    [InlineData(219, "npcr1-extra", true, false)]
    [InlineData(219, "npcr1", false, false)]
    public void NpcMarkerRequiresExactInstalledModule(int version, string marker, bool encrypted, bool expected)
    {
        var request = new ProtocolRequest(new() { AppVersion = Client195PatchCompatibility.Marker, NpcRescueVersion = marker }, new(), encrypted, "", null) { ClientVersion = version };
        Assert.Equal(expected, Client195PatchCompatibility.SupportsNpc(request));
        if (expected) Assert.True(Client195PatchCompatibility.SupportsPatch(request));
    }
}
