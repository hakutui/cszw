using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class MercenarySupportFlowTests
{
    [Fact]
    public void NativeNumericStringsClearedSlotsAndZeroGearNormalizeToSameSelection()
    {
        var native = MercenarySupportFlowService.ParseSelections(JsonNode.Parse("""
            [{"mercenary_id":"3","unit_id":"","equipments":[]},
             {"mercenary_id":"2","unit_id":"201","equipments":[]},
             {"mercenary_id":"1","unit_id":"101","equipments":[
              {"slot":"4","auth_id":"0"},{"slot":"2","auth_id":"22"},
              {"slot":"3","auth_id":"0"},{"slot":"1","auth_id":"11"}]}]
            """));
        var compact = MercenarySupportFlowService.ParseSelections(JsonNode.Parse("""
            [{"mercenary_id":1,"unit_id":101,"equipments":[{"slot":1,"auth_id":11},{"slot":2,"auth_id":22}]},
             {"mercenary_id":2,"unit_id":201,"equipments":[]}]
            """));
        Assert.Equal([1, 2], native.Select(row => row.MercenaryId));
        Assert.Equal([1, 2], native[0].Equipments.Select(row => row.Slot));
        Assert.Equal(MercenarySupportPolicy.Fingerprint(compact), MercenarySupportPolicy.Fingerprint(native));
        Assert.Empty(MercenarySupportFlowService.ParseSelections(new JsonArray()));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("[{\"mercenary_id\":0,\"unit_id\":101,\"equipments\":[]}]")]
    [InlineData("[{\"mercenary_id\":1,\"unit_id\":101.5,\"equipments\":[]}]")]
    [InlineData("[{\"mercenary_id\":1,\"unit_id\":\"2147483648\",\"equipments\":[]}]")]
    [InlineData("[{\"mercenary_id\":1,\"unit_id\":101,\"equipments\":[],\"auth_id\":1}]")]
    [InlineData("[{\"mercenary_id\":1,\"unit_id\":101}]")]
    [InlineData("[{\"mercenary_id\":1,\"unit_id\":101,\"equipments\":[]},{\"mercenary_id\":1,\"unit_id\":201,\"equipments\":[]}]")]
    [InlineData("[{\"mercenary_id\":1,\"unit_id\":101,\"equipments\":[]},{\"mercenary_id\":2,\"unit_id\":101,\"equipments\":[]}]")]
    [InlineData("[{\"mercenary_id\":1,\"unit_id\":0,\"equipments\":[{\"slot\":1,\"auth_id\":5}]}]")]
    [InlineData("[{\"mercenary_id\":1,\"unit_id\":101,\"equipments\":[{\"slot\":1,\"auth_id\":5},{\"slot\":2,\"auth_id\":5}]}]")]
    [InlineData("[{\"mercenary_id\":1,\"unit_id\":101,\"equipments\":[{\"slot\":1,\"auth_id\":0},{\"slot\":1,\"auth_id\":5}]}]")]
    [InlineData("[{\"mercenary_id\":1,\"unit_id\":101,\"equipments\":[{\"slot\":5,\"auth_id\":0}]}]")]
    [InlineData("[{\"mercenary_id\":1,\"unit_id\":101,\"equipments\":[{\"slot\":1,\"auth_id\":true}]}]")]
    public void RejectsMalformedAndDuplicateNativeRows(string json)
    {
        var error = Assert.Throws<ProtocolException>(() => MercenarySupportFlowService.ParseSelections(JsonNode.Parse(json)));
        Assert.Equal("invalid_mercenary_body", error.Code);
    }

    [Fact]
    public async Task IndependentIdentityFieldsDoNotChangeFingerprintAndHeaderlessSavesRemainNewOperations()
    {
        var (players, player) = await PlayerAsync();
        var store = new CaptureStore();
        var flow = new MercenarySupportFlowService(players, store, TimeProvider.System);
        foreach (var identity in new[] { "none", "user_id", "uuid" })
        {
            var body = Body();
            if (identity == "user_id") body[identity] = player.UserId.ToString();
            if (identity == "uuid") body[identity] = player.DeviceUuid;
            var response = await flow.SaveAsync(Request(player, body), CancellationToken.None);
            Assert.Equal(2, response.Body.Count);
            Assert.Empty(response.Body["mercenary_rewards"]!.AsArray());
            var row = Assert.Single(response.Body["user_mercenaries"]!.AsArray())!.AsObject();
            Assert.Equal(8, row.Count);
            Assert.All(row, property => Assert.IsType<string>(property.Value!.GetValue<string>()));
            Assert.Equal("0", row["equipment_auth_id_4"]!.GetValue<string>());
        }
        Assert.Equal(3, store.Commands.Select(command => command.OperationId).Distinct().Count());
        Assert.Single(store.Commands.Select(command => command.RequestFingerprint).Distinct());
        await flow.SaveAsync(Request(player, Body()) with { OperationId = "explicit-save" }, CancellationToken.None);
        Assert.Equal("explicit-save", store.Commands[^1].OperationId);
        var list = await flow.ListAsync(Request(player, new JsonObject()), CancellationToken.None);
        Assert.Single(list.Body);
        Assert.Single(list.Body["user_mercenaries"]!.AsArray());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NativeTransactionBodyPassesRequestIdToStore(bool saving, bool matchingHeader)
    {
        var (players, player) = await PlayerAsync();
        var store = new CaptureStore();
        var flow = new MercenarySupportFlowService(players, store, TimeProvider.System, store);
        var body = saving ? Body() : new JsonObject();
        body["user_id"] = player.UserId;
        body["uuid"] = player.DeviceUuid;
        body["request_id"] = "native.193_request:receive-1";
        var request = Request(player, body) with
        {
            OperationId = matchingHeader ? "native.193_request:receive-1" : null
        };

        if (saving)
        {
            await flow.SaveAsync(request, CancellationToken.None);
            Assert.Equal("native.193_request:receive-1", Assert.Single(store.Commands).OperationId);
        }
        else
        {
            var response = await flow.ReceiveAsync(request, CancellationToken.None);
            Assert.Empty(response.Body["mercenary_rewards"]!.AsArray());
            Assert.Equal("native.193_request:receive-1", Assert.Single(store.ReceiveOperationIds));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DifferentHeaderAndBodyOperationIdsRejectBeforeStore(bool saving)
    {
        var (players, player) = await PlayerAsync();
        var store = new CaptureStore();
        var flow = new MercenarySupportFlowService(players, store, TimeProvider.System, store);
        var body = saving ? Body() : new JsonObject();
        body["request_id"] = "body-operation";
        var request = Request(player, body) with { OperationId = "header-operation" };

        var error = await Assert.ThrowsAsync<ProtocolException>(() => saving
            ? flow.SaveAsync(request, CancellationToken.None)
            : flow.ReceiveAsync(request, CancellationToken.None));

        Assert.Equal("mercenary_operation_conflict", error.Code);
        Assert.Empty(store.Commands);
        Assert.Empty(store.ReceiveOperationIds);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"\"")]
    [InlineData("\" bad \"")]
    [InlineData("\"bad/id\"")]
    [InlineData("\"中文\"")]
    public async Task InvalidBodyOperationIdsRejectBeforeStore(string json)
    {
        var (players, player) = await PlayerAsync();
        var store = new CaptureStore();
        var flow = new MercenarySupportFlowService(players, store, TimeProvider.System, store);
        foreach (var saving in new[] { false, true })
        {
            var body = saving ? Body() : new JsonObject();
            body["request_id"] = JsonNode.Parse(json);
            var request = Request(player, body) with { OperationId = "valid-header" };
            var error = await Assert.ThrowsAsync<ProtocolException>(() => saving
                ? flow.SaveAsync(request, CancellationToken.None)
                : flow.ReceiveAsync(request, CancellationToken.None));
            Assert.Equal("operation_id_invalid", error.Code);
        }
        Assert.Empty(store.Commands);
        Assert.Empty(store.ReceiveOperationIds);
    }

    [Theory]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public async Task BodyOperationIdUsesTheSharedLengthLimit(int length, bool valid)
    {
        var (players, player) = await PlayerAsync();
        var store = new CaptureStore();
        var flow = new MercenarySupportFlowService(players, store, TimeProvider.System, store);
        var id = new string('a', length);
        foreach (var saving in new[] { false, true })
        {
            var body = saving ? Body() : new JsonObject();
            body["request_id"] = id;
            var request = Request(player, body);
            if (valid)
            {
                if (saving) await flow.SaveAsync(request, CancellationToken.None);
                else await flow.ReceiveAsync(request, CancellationToken.None);
            }
            else
            {
                var error = await Assert.ThrowsAsync<ProtocolException>(() => saving
                    ? flow.SaveAsync(request, CancellationToken.None)
                    : flow.ReceiveAsync(request, CancellationToken.None));
                Assert.Equal("operation_id_invalid", error.Code);
            }
        }
        Assert.Equal(valid ? 1 : 0, store.Commands.Count);
        Assert.Equal(valid ? 1 : 0, store.ReceiveOperationIds.Count);
        if (valid)
        {
            Assert.Equal(id, store.Commands[0].OperationId);
            Assert.Equal(id, store.ReceiveOperationIds[0]);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("header-only-receive")]
    public async Task ReceiveWithoutBodyOperationIdPreservesLegacyAndHeaderBehavior(string? headerId)
    {
        var (players, player) = await PlayerAsync();
        var store = new CaptureStore();
        var flow = new MercenarySupportFlowService(players, store, TimeProvider.System, store);
        var body = new JsonObject { ["user_id"] = player.UserId, ["uuid"] = player.DeviceUuid };
        await flow.ReceiveAsync(Request(player, body) with { OperationId = headerId }, CancellationToken.None);
        Assert.Equal(headerId, Assert.Single(store.ReceiveOperationIds));
    }

    [Theory]
    [InlineData("request_id")]
    [InlineData("user_mercenaries")]
    [InlineData("unexpected")]
    public async Task ListRejectsTransactionAndUnknownFieldsBeforeStore(string field)
    {
        var (players, player) = await PlayerAsync();
        var store = new CaptureStore();
        var flow = new MercenarySupportFlowService(players, store, TimeProvider.System, store);
        var body = new JsonObject { [field] = "transaction" };
        var error = await Assert.ThrowsAsync<ProtocolException>(() =>
            flow.ListAsync(Request(player, body), CancellationToken.None));
        Assert.Equal("invalid_mercenary_body", error.Code);
        Assert.Equal(0, store.ReadCount);
    }

    [Theory]
    [InlineData("unexpected")]
    [InlineData("foreign-id")]
    [InlineData("foreign-uuid")]
    public async Task BodyOperationIdDoesNotBypassTransactionFieldOrIdentityValidation(string kind)
    {
        var (players, player) = await PlayerAsync();
        var store = new CaptureStore();
        var flow = new MercenarySupportFlowService(players, store, TimeProvider.System, store);
        foreach (var saving in new[] { false, true })
        {
            var body = saving ? Body() : new JsonObject();
            body["request_id"] = "valid-body";
            if (kind == "unexpected") body["unexpected"] = 1;
            if (kind == "foreign-id") body["user_id"] = player.UserId + 1;
            if (kind == "foreign-uuid") body["uuid"] = "another-player";
            var request = Request(player, body);
            var error = await Assert.ThrowsAsync<ProtocolException>(() => saving
                ? flow.SaveAsync(request, CancellationToken.None)
                : flow.ReceiveAsync(request, CancellationToken.None));
            Assert.Equal("invalid_mercenary_body", error.Code);
        }
        Assert.Empty(store.Commands);
        Assert.Empty(store.ReceiveOperationIds);
    }

    [Theory]
    [InlineData("missing-wrapper")]
    [InlineData("extra")]
    [InlineData("foreign-id")]
    [InlineData("foreign-uuid")]
    [InlineData("plaintext")]
    [InlineData("forged-session")]
    [InlineData("stale-session")]
    public async Task InvalidRequestsNeverReachStore(string kind)
    {
        var (players, player) = await PlayerAsync();
        var store = new CaptureStore();
        var flow = new MercenarySupportFlowService(players, store, TimeProvider.System);
        var body = Body();
        if (kind == "missing-wrapper") body.Clear();
        if (kind == "extra") body["unexpected"] = 1;
        if (kind == "foreign-id") body["user_id"] = player.UserId + 1;
        if (kind == "foreign-uuid") body["uuid"] = "another-player";
        var request = Request(player, body);
        if (kind == "plaintext") request = request with { IsEncrypted = false };
        if (kind == "forged-session") request = request with { Header = new ProtocolHeader
            { AccessToken = player.AccessToken, SessionId = "forged" } };
        if (kind == "stale-session") await players.LoginAsync(player.UserId, CancellationToken.None);
        var error = await Assert.ThrowsAsync<ProtocolException>(() => flow.SaveAsync(request, CancellationToken.None));
        Assert.Equal(kind switch
        {
            "plaintext" => "mercenary_requires_encryption",
            "forged-session" or "stale-session" => "unauthorized",
            _ => "invalid_mercenary_body"
        }, error.Code);
        Assert.Empty(store.Commands);
    }

    [Theory]
    [InlineData((int)MercenarySupportStatus.Unauthorized, "unauthorized")]
    [InlineData((int)MercenarySupportStatus.Conflict, "mercenary_operation_conflict")]
    [InlineData((int)MercenarySupportStatus.UnitNotOwned, "mercenary_unit_not_owned")]
    [InlineData((int)MercenarySupportStatus.EquipmentNotOwned, "mercenary_equipment_not_owned")]
    [InlineData((int)MercenarySupportStatus.EquipmentInWarehouse, "mercenary_equipment_in_warehouse")]
    [InlineData((int)MercenarySupportStatus.EquipmentSlotLocked, "mercenary_equipment_slot_locked")]
    [InlineData((int)MercenarySupportStatus.InvalidSelection, "invalid_mercenary_body")]
    public async Task PersistenceFailuresBecomeChineseBusinessErrors(int status, string code)
    {
        var (players, player) = await PlayerAsync();
        var flow = new MercenarySupportFlowService(players,
            new CaptureStore { Status = (MercenarySupportStatus)status }, TimeProvider.System);
        var error = await Assert.ThrowsAsync<ProtocolException>(() => flow.SaveAsync(Request(player, Body()), CancellationToken.None));
        Assert.Equal(code, error.Code);
        Assert.Matches("[\u4e00-\u9fff]", error.Message);
    }

    private static JsonObject Body() => JsonNode.Parse("""
        {"user_mercenaries":[{"mercenary_id":1,"unit_id":101,"equipments":[]}]}
        """)!.AsObject();

    private static ProtocolRequest Request(PlayerRecord player, JsonObject body) => new(
        new ProtocolHeader { UserId = player.UserId.ToString(), AccessToken = player.AccessToken, SessionId = player.SessionId },
        body, true, player.CryptoKey, player);

    private static async Task<(InMemoryPlayerStore, PlayerRecord)> PlayerAsync()
    {
        var players = new InMemoryPlayerStore();
        var pending = await players.GetOrCreatePendingAsync($"support-flow-{Guid.NewGuid():N}", CancellationToken.None);
        return (players, await players.LoginAsync(pending.UserId, CancellationToken.None));
    }

    private sealed class CaptureStore : IMercenarySupportStore, IMercenaryRewardStore
    {
        public List<MercenarySupportCommand> Commands { get; } = [];
        public List<string?> ReceiveOperationIds { get; } = [];
        public int ReadCount { get; private set; }
        public MercenarySupportStatus Status { get; init; } = MercenarySupportStatus.Completed;
        private readonly IReadOnlyList<MercenarySupportRecord> rows = [new(1, 9, 101, [])];
        public Task<IReadOnlyList<MercenarySupportRecord>?> ReadAsync(FriendSession session, CancellationToken cancellationToken)
        {
            ReadCount++;
            return Task.FromResult<IReadOnlyList<MercenarySupportRecord>?>(rows);
        }
        public Task<MercenarySupportResult> ReceiveAsync(FriendSession session, string? operationId, CancellationToken cancellationToken)
        {
            ReceiveOperationIds.Add(operationId);
            return Task.FromResult(new MercenarySupportResult(Status, "{\"mercenary_rewards\":[]}"));
        }
        public Task<MercenarySupportResult> SaveAsync(MercenarySupportCommand command,
            Func<IReadOnlyList<MercenarySupportRecord>, string> responseFactory, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            return Task.FromResult(new MercenarySupportResult(Status,
                Status == MercenarySupportStatus.Completed ? responseFactory(rows) : null));
        }
    }
}
