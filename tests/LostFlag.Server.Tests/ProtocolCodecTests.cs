using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ProtocolCodecTests
{
    [Theory]
    [InlineData(206, false)]
    [InlineData(206, true)]
    [InlineData(218, false)]
    [InlineData(218, true)]
    public void OwnedEncodingUsesTheRegisteredAdapterAndDoesNotMutateReplay(int version, bool encrypted)
    {
        var body = new JsonObject
        {
            ["user_items"] = new JsonArray(new JsonObject { ["item_id"] = "17900001", ["item_num"] = "1" }),
            ["profile"] = new JsonObject { ["favorite_unit_id"] = "101", ["is_view_promotion"] = "1" },
            ["user_equipments"] = new JsonArray(Enumerable.Range(1, 3000).Select(id => (JsonNode)new JsonObject
            {
                ["auth_id"] = id.ToString(), ["equipment_id"] = "11001", ["level"] = "50",
                ["description"] = "鏡子・中文\\\"<> & 🌸\n"
            }).ToArray())
        };
        var before = body.ToJsonString();
        var expected = MusicPackProtocolProjection.Apply(body, version);
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var codec = new ProtocolCodec(crypto, Options.Create(new LostFlagOptions()), NullLogger<ProtocolCodec>.Instance);
        var request = new ProtocolRequest(new ProtocolHeader { AppVersion = "7.4.0" }, new JsonObject(), encrypted, ProtocolCrypto.FixedKey, null)
        { ClientVersion = version };
        var encoded = JsonNode.Parse(codec.Encode(request, new FlowResponse(body)))!.AsObject();
        if (encrypted)
        {
            var message = encoded["body"]!.GetValue<string>();
            Assert.Equal(expected.ToJsonString(options), crypto.Decrypt(message, ProtocolCrypto.FixedKey));
        }
        else Assert.True(JsonNode.DeepEquals(expected, encoded["body"]));
        Assert.Equal(before, body.ToJsonString());
        // A second encoding must see exactly the same durable replay body.
        var again = JsonNode.Parse(codec.Encode(request, new FlowResponse(body)))!;
        Assert.True(JsonNode.DeepEquals(encoded["body"], again["body"]));
    }

    [Fact]
    public void EncodeKeepsNativeCommonUpdatesInsideTheEncryptedResponsePlaintext()
    {
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var codec = new ProtocolCodec(crypto, Options.Create(new LostFlagOptions()),
            NullLogger<ProtocolCodec>.Instance);
        var update = new JsonObject
        {
            ["updated_user_data"] = new JsonObject
            {
                ["user_totalwar_pieces"] = new JsonArray(new JsonObject { ["auth_id"] = "1400000011", ["status"] = "0" })
            }
        };
        var request = new ProtocolRequest(new ProtocolHeader { AppVersion = "7.4.0" },
            new JsonObject(), true, ProtocolCrypto.FixedKey, null);
        var encoded = JsonNode.Parse(codec.Encode(request, new FlowResponse(update)))!.AsObject();
        var plaintext = JsonNode.Parse(crypto.Decrypt(encoded["body"]!.GetValue<string>(), ProtocolCrypto.FixedKey))!;
        Assert.Null(encoded["updated_user_data"]);
        Assert.Equal("0", plaintext["updated_user_data"]!["user_totalwar_pieces"]![0]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task DecodeAsyncRetainsTheExactDecryptedPlaintext()
    {
        const string plaintext =
            "{\n  \"battle\": { \"participants\": [{\"unit_id\": 101, \"effects\": [\"guard\", \"regen\"]}] }\n}";
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var ciphertext = crypto.Encrypt(plaintext, ProtocolCrypto.FixedKey);
        var envelope = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0",
                ["res_version"] = "7.4.0-local",
                ["crypto_key"] = ProtocolCrypto.FixedKey,
                ["hash"] = crypto.ComputeHash(ciphertext)
            },
            ["body"] = ciphertext
        };
        var bytes = Encoding.UTF8.GetBytes(envelope.ToJsonString());
        var context = new DefaultHttpContext();
        context.Request.Path = "/api0000/quest/battle_finish";
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        var codec = new ProtocolCodec(
            crypto,
            Options.Create(new LostFlagOptions()),
            NullLogger<ProtocolCodec>.Instance);

        var request = await codec.DecodeAsync(
            context.Request,
            ProtocolKeyMode.Fixed,
            new InMemoryPlayerStore(),
            CancellationToken.None);

        Assert.Equal(plaintext, request.DecryptedBody);
        Assert.Equal(
            "regen",
            request.Body["battle"]!.AsObject()["participants"]!.AsArray()[0]!["effects"]!
                .AsArray()[1]!.GetValue<string>());
    }

    [Fact]
    public void MissingMessageAdapterRejectsProtectedTraffic()
    {
        var crypto = new ProtocolCrypto(null);
        Assert.Throws<InvalidOperationException>(() => crypto.Encrypt("payload", "fixture"));
        Assert.Throws<InvalidOperationException>(() => crypto.Decrypt("payload", "fixture"));
    }
}
