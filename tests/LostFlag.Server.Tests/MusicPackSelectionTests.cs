using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class MusicPackSelectionTests
{
    [Theory]
    [InlineData(207, "/api0000/user/preload", true)]
    [InlineData(207, "/api/user/home", true)]
    [InlineData(206, "/api0000/user/preload", false)]
    [InlineData(207, "/api0000/quest/battle_finish", false)]
    public void CatalogIsVersionedAndReadableBeforeNativeBodyDecryption(int version, string path, bool present)
    {
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var codec = new ProtocolCodec(crypto, Options.Create(new LostFlagOptions()), NullLogger<ProtocolCodec>.Instance);
        var request = new ProtocolRequest(new ProtocolHeader { AppVersion = "7.4.0" }, new JsonObject(), true, ProtocolCrypto.FixedKey, null)
        { ClientVersion = version, RequestPath = path };
        var response = JsonNode.Parse(codec.Encode(request, new FlowResponse(Body())))!.AsObject();
        Assert.Equal(present, response.ContainsKey("lostflag_music_catalog"));
        if (present)
        {
            Assert.Equal("lostflag-music-catalog/v1", response["lostflag_music_catalog"]!["schema_version"]!.ToString());
            Assert.Equal(MusicPackCatalog.ItemIds.Length, response["lostflag_music_catalog"]!["tracks"]!.AsArray().Count);
        }
        var native = JsonNode.Parse(crypto.Decrypt(response["body"]!.GetValue<string>(), ProtocolCrypto.FixedKey))!;
        Assert.Equal("17900001", native["profile"]!["bgm_id"]!.ToString());
    }

    [Fact]
    public async Task PublishedSelectionSurvivesReloginWithoutLocalInstallationState()
    {
        var store = new InMemoryPlayerStore();
        var player = await store.GetOrCreatePendingAsync($"music-{Guid.NewGuid():N}", CancellationToken.None);
        player = await store.LoginAsync(player.UserId, CancellationToken.None);
        var id = MusicPackCatalog.ItemIds[0];
        var saved = await store.SetHomeBgmAsync(player.UserId, player.AccessToken, player.SessionId, id, CancellationToken.None);
        Assert.NotNull(saved);
        Assert.Equal(id, saved.HomeBgmId);
        Assert.DoesNotContain(id, saved.HomeBgmEntitlementItemIds);
        var relogin = await store.LoginAsync(player.UserId, CancellationToken.None);
        Assert.Equal(id, relogin.HomeBgmId);
        Assert.Equal(id.ToString(), PlayerProtocolProjection.BuildUserHomeSetting(relogin)["bgm_id"]!.ToString());
        Assert.Null(await store.SetHomeBgmAsync(relogin.UserId,relogin.AccessToken,relogin.SessionId,17909999,CancellationToken.None));
        Assert.Null(await store.SetHomeBgmAsync(relogin.UserId,relogin.AccessToken,"forged",id,CancellationToken.None));
    }

    [Fact]
    public async Task ProfileMusicPersistsAndOlderDeviceCannotOverwriteItsFallback()
    {
        var store = new InMemoryPlayerStore();
        var pending = await store.GetOrCreatePendingAsync($"music-profile-{Guid.NewGuid():N}", CancellationToken.None);
        var session = await store.LoginAsync(pending.UserId, CancellationToken.None);
        var profile = ProfileTenLayerTests.CreateProfile() with
        {
            BgmId = MusicPackCatalog.ItemIds[0],
            Characters = ProfileTenLayerTests.CreateProfile().Characters.Take(1).ToArray()
        };
        Assert.Null(await Save(profile, 206));
        Assert.NotNull(await Save(profile, 207));
        Assert.Null(await Save(profile with { BgmId = 17000003 }, 206));
        var reloaded = await store.LoginAsync(session.UserId, CancellationToken.None);
        Assert.Equal(profile.BgmId, reloaded.ProfileSetting!.BgmId);

        Task<PlayerRecord?> Save(PlayerProfileSettingRecord value, int version) =>
            store.SetProfileSettingAsync(session.UserId, session.AccessToken, session.SessionId, value, CancellationToken.None, version);
    }

    [Fact]
    public void Version190ReceivesPublishedCatalogAndKeepsSavedProfileAndHomeMusic()
    {
        var body = Body();
        var projected = MusicPackProtocolProjection.Apply(body,207);
        Assert.Equal("17900001",projected["user_home_setting"]!["bgm_id"]!.ToString());
        Assert.Equal("17900001",projected["profile"]!["bgm_id"]!.ToString());
        var bgms=projected["user_item_list"]!["bgm"]!.AsArray().Select(x=>x!.ToString()).ToArray();
        Assert.All(MusicPackCatalog.ItemIds,id=>Assert.Contains(id.ToString(),bgms));
        Assert.Equal(bgms.Length,bgms.Distinct().Count());
        Assert.Equal(2,body["user_item_list"]!["bgm"]!.AsArray().Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(206)]
    public void OlderResponsesKeepRealDlcIdentityWithoutSelectableMusic(int version)
    {
        var body=Body();var projected=MusicPackProtocolProjection.Apply(body,version);
        Assert.Equal("17900001",projected["profile"]!["bgm_id"]!.ToString());
        Assert.Equal("17900001",projected["user_home_setting"]!["bgm_id"]!.ToString());
        Assert.Single(projected["user_item_list"]!["bgm"]!.AsArray());
        Assert.Single(projected["user_items"]!.AsArray());
        Assert.Equal("17900001",body["profile"]!["bgm_id"]!.ToString());
        Assert.Equal("17900001",body["user_home_setting"]!["bgm_id"]!.ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(206)]
    [InlineData(207)]
    public void ProjectionPreservesOtherPlayersDlcIdentityAndSourceBody(int version)
    {
        var body = Body();
        body["other_profiles"] = new JsonArray(
            new JsonObject { ["bgm_id"] = "17900004" },
            new JsonObject { ["bgm_id"] = 17900004 });
        var original = body.DeepClone();

        var projected = MusicPackProtocolProjection.Apply(body, version);

        Assert.True(JsonNode.DeepEquals(original, body));
        Assert.NotSame(body, projected);
        Assert.True(JsonNode.DeepEquals(body["other_profiles"], projected["other_profiles"]));
        Assert.Equal("17900004", projected["other_profiles"]![0]!["bgm_id"]!.GetValue<string>());
        Assert.Equal(17900004, projected["other_profiles"]![1]!["bgm_id"]!.GetValue<int>());
    }

    [Fact]
    public void OnlyPublishedMusicBypassesNativeEntitlementAndBackgroundRulesRemain()
    {
        Assert.True(HomeCustomizationOptions.HasEntitledMediaSelections(16000001,17900001,[16000001],[]));
        Assert.False(HomeCustomizationOptions.HasEntitledMediaSelections(16000001,17909999,[16000001],[]));
        Assert.False(HomeCustomizationOptions.HasEntitledMediaSelections(16000001,17900001,[],[]));
        Assert.False(HomeCustomizationOptions.HasBgmSelection(17000120,[]));
        Assert.Equal(17900001,HomeCustomizationOptions.ResolveClientBgmSelectionItemId(17900001,[]));
    }

    private static JsonObject Body()=>new()
    {
        ["user_home_setting"]=new JsonObject{["bgm_id"]="17900001"},
        ["profile"]=new JsonObject{["bgm_id"]="17900001"},
        ["user_item_list"]=new JsonObject{["bgm"]=new JsonArray("17000003","17900001")},
        ["user_items"]=new JsonArray(new JsonObject{["item_id"]="17000003",["item_num"]="1"},
            new JsonObject{["item_id"]="17900001",["item_num"]="1"})
    };
}
