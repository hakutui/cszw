using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Application;

/// <summary>Durable lifecycle for 采配代行 orders and native conquest callbacks.</summary>
internal sealed class ConquestFlowService(
    IConfiguration configuration,
    IServiceProvider services)
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag") ?? string.Empty;
    private readonly bool postgresEnabled = string.Equals(configuration["Storage:Provider"], "Postgres", StringComparison.OrdinalIgnoreCase);
    private readonly PostgresPlayerAssetStore? assetStore = services.GetService<PostgresPlayerAssetStore>();

    public async Task<JsonObject> ExecuteAsync(
        FriendSession session,
        string route,
        JsonObject body,
        string? operationId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!postgresEnabled)
            return ExecuteInMemory(route, body);
        if (route is not ("conquest_request_list" or "temporary_order_request" or
            "cancel_temporary_order_request" or "conquest_orders_received" or
            "conquest_finish" or "give_medal" or "auto_word"))
            throw Error("invalid_conquest_route", "采配代行操作暂不可用。");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, session.UserId, ct);

        var readOnly = route is "conquest_request_list" or "conquest_orders_received" or "auto_word";
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString())));
        if (!readOnly)
        {
            if (string.IsNullOrWhiteSpace(operationId))
                throw Error("missing_operation_id", "采配代行操作需要操作编号。");
            var claim = await PostgresPlayerOperationStore.ClaimAsync(
                connection, transaction, session.UserId, "conquest/" + route,
                operationId!, fingerprint, now, ct);
            if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
                return JsonNode.Parse(claim.ResponseJson!)!.AsObject();
            if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
                throw Error("conquest_operation_conflict", "此操作编号已经使用，请刷新后重试。");
        }

        var response = route switch
        {
            "conquest_request_list" => await RequestListAsync(connection, transaction, session.UserId, body, ct),
            "temporary_order_request" => await CreateOrderAsync(connection, transaction, session.UserId, body, now, ct),
            "cancel_temporary_order_request" => await CancelOrderAsync(connection, transaction, session.UserId, body, now, ct),
            "conquest_orders_received" => await ReceivedAsync(connection, transaction, session.UserId, body, ct),
            "conquest_finish" => await FinishAsync(connection, transaction, session.UserId, body, operationId!, now, ct),
            "give_medal" => await GiveMedalAsync(connection, transaction, session.UserId, body, now, ct),
            "auto_word" => AutoWord(body),
            _ => throw Error("invalid_conquest_route", "采配代行操作暂不可用.")
        };

        if (!readOnly)
            await PostgresPlayerOperationStore.CompleteAsync(
                connection, transaction, session.UserId, "conquest/" + route,
                operationId!, fingerprint, response.ToJsonString(), now, ct);
        await transaction.CommitAsync(ct);
        return response;
    }

    private static JsonObject ExecuteInMemory(string route, JsonObject body)
    {
        if (route == "conquest_request_list")
        {
            if (body.Count != 0)
                throw Error("invalid_conquest_list_body", "采配代行请求列表正文必须为空。");
            return new JsonObject
            {
                ["conquests"] = new JsonObject
                {
                    ["conquest_request_type_1"] = new JsonArray(),
                    ["conquest_request_type_2"] = new JsonArray(),
                    ["conquest_request_type_3"] = new JsonArray(),
                    ["conquest_request_type_4"] = new JsonArray()
                },
                ["delivery_info"] = new JsonArray(),
                ["friend_conquest_playable_condition_list"] = new JsonArray(),
                ["submitted_user_ids"] = new JsonArray(),
                ["attribute_addition_value"] = "0",
                ["dispatch_limit_num"] = "0"
            };
        }
        if (route == "auto_word")
            return AutoWord(body);
        if (route == "conquest_orders_received")
            return new JsonObject { ["conquest_orders"] = new JsonArray(), ["orders"] = new JsonArray() };
        throw Error("conquest_storage_unavailable", "采配代行持久化流程需要 PostgreSQL 存储。");
    }

    private static async Task<JsonObject> RequestListAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, CancellationToken ct)
    {
        if (body.Count != 0)
            throw Error("invalid_conquest_list_body", "采配代行请求列表正文必须为空。");
        var rows = await ReadOrdersAsync(c, t,
            "(requester_user_id=@user OR target_user_id=@user) AND status IN (0,1)", [("user", user)], ct);
        var groups = new JsonObject
        {
            ["conquest_request_type_1"] = new JsonArray(),
            ["conquest_request_type_2"] = new JsonArray(),
            ["conquest_request_type_3"] = new JsonArray(),
            ["conquest_request_type_4"] = new JsonArray()
        };
        foreach (var row in rows)
        {
            var type = row["order_type"]?.GetValue<int>() ?? 0;
            var key = $"conquest_request_type_{Math.Clamp(type + 1, 1, 4)}";
            groups[key]!.AsArray().Add(row);
        }
        return new JsonObject
        {
            ["conquests"] = groups,
            ["delivery_info"] = new JsonArray(),
            ["friend_conquest_playable_condition_list"] = new JsonArray(),
            ["submitted_user_ids"] = new JsonArray(),
            ["attribute_addition_value"] = "0",
            ["dispatch_limit_num"] = "5"
        };
    }

    private static async Task<JsonObject> CreateOrderAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body,
        DateTimeOffset now, CancellationToken ct)
    {
        if (LongOrDefault(body, "auth_id", 0) > 0)
        {
            var existing = await ReadOrderAsync(
                c, t, RequireOrderReference(body), true, ct)
                ?? throw Error("conquest_order_missing", "采配代行请求不存在。");
            if (existing.TargetUserId != user || existing.Status != 0)
                throw Error("conquest_order_unavailable", "该采配代行请求当前不能锁定。");
            await ExecuteAsync(c, t,
                "UPDATE player_conquest_orders SET status=1,updated_at=@now WHERE order_id=@id;",
                ct, ("id", existing.OrderId), ("now", now));
            return new JsonObject
            {
                ["order_id"] = existing.OrderId.ToString("D"),
                ["auth_id"] = existing.NativeAuthId.ToString(CultureInfo.InvariantCulture),
                ["status"] = "1",
                ["conquest"] = ToNativeConquest(existing, "1")
            };
        }
        var target = LongOrDefault(body, "target_user_id", 0);
        var stage = NumberOrDefault(body, "target_stage_id", NumberOrDefault(body, "stage_id", 0));
        var orderType = Math.Clamp(NumberOrDefault(body, "order_type", 0), 0, 3);
        if (target <= 0 || target == user || stage <= 0)
            throw Error("invalid_conquest_order_body", "采配代行目标或关卡不正确。");
        var orderId = Guid.NewGuid();
        var nativeAuthId = Convert.ToInt64(await ScalarAsync(
            c, t,
            "INSERT INTO player_conquest_orders(order_id,requester_user_id,target_user_id,target_stage_id,order_type,status,payload_json,created_at,updated_at) " +
            "VALUES(@id,@requester,@target,@stage,@type,0,@payload,@now,@now) RETURNING native_auth_id;",
            ct, ("id", orderId), ("requester", user), ("target", (long)target),
            ("stage", stage), ("type", orderType), ("payload", Jsonb(body)), ("now", now)),
            CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["order_id"] = orderId.ToString("D"),
            ["auth_id"] = nativeAuthId.ToString(CultureInfo.InvariantCulture),
            ["requester_user_id"] = user.ToString(CultureInfo.InvariantCulture),
            ["target_user_id"] = target.ToString(CultureInfo.InvariantCulture),
            ["target_stage_id"] = stage.ToString(CultureInfo.InvariantCulture),
            ["order_type"] = orderType.ToString(CultureInfo.InvariantCulture),
            ["status"] = "0"
        };
    }

    private static async Task<JsonObject> CancelOrderAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body,
        DateTimeOffset now, CancellationToken ct)
    {
        var reference = RequireOrderReference(body);
        var row = await ReadOrderAsync(c, t, reference, true, ct)
            ?? throw Error("conquest_order_missing", "采配代行请求不存在。");
        var nativeReference = reference.NativeAuthId is not null;
        var canCancel = nativeReference
            ? row.TargetUserId == user || row.RequesterUserId == user
            : row.RequesterUserId == user;
        var canCancelStatus = nativeReference ? row.Status is 0 or 1 : row.Status == 0;
        if (!canCancel || !canCancelStatus)
            throw Error("conquest_order_unavailable", "该采配代行请求当前不能取消。");
        await ExecuteAsync(c, t,
            "UPDATE player_conquest_orders SET status=3,updated_at=@now,completed_at=@now WHERE order_id=@id;",
            ct, ("id", row.OrderId), ("now", now));
        return new JsonObject
        {
            ["order_id"] = row.OrderId.ToString("D"),
            ["auth_id"] = row.NativeAuthId.ToString(CultureInfo.InvariantCulture),
            ["status"] = "3",
            ["conquest"] = ToNativeConquest(row, "3")
        };
    }

    private static async Task<JsonObject> ReceivedAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, CancellationToken ct)
    {
        var rows = await ReadOrdersAsync(c, t, "target_user_id=@user AND status IN (0,1)", [("user", user)], ct);
        if (body.Count != 0)
            throw Error("conquest_native_entry_not_recovered", "原生采配委托目录尚未恢复，不能凭空生成委托。");
        var orderArray = new JsonArray(rows.Select(row => (JsonNode?)row).ToArray());
        return new JsonObject { ["conquest_orders"] = orderArray, ["orders"] = orderArray.DeepClone() };
    }

    private async Task<JsonObject> FinishAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body,
        string operationId, DateTimeOffset now, CancellationToken ct)
    {
        var reference = RequireOrderReference(body);
        var row = await ReadOrderAsync(c, t, reference, true, ct)
            ?? throw Error("conquest_order_missing", "采配代行请求不存在。");
        if (row.TargetUserId != user && row.RequesterUserId != user)
            throw Error("conquest_order_forbidden", "无权结算该采配代行请求。");
        if (row.Status == 2)
            return NativeFinishResponse(row, resultType: 1, reward: 0);
        if (row.Status != 0 && row.Status != 1)
            throw Error("conquest_order_unavailable", "该采配代行请求当前不能结算。");
        var resultType = NumberOrDefault(body, "result_type", NumberOrDefault(body, "battle_result_type", 1));
        var succeeded = resultType == 1;
        var reward = succeeded ? 1L : 0L;
        if (reward > 0)
        {
            var rewardBody = new JsonObject
            {
                ["order_id"] = row.OrderId.ToString("D"),
                ["auth_id"] = row.NativeAuthId.ToString(CultureInfo.InvariantCulture),
                ["reward_conquest_point"] = reward.ToString(CultureInfo.InvariantCulture)
            };
            if (assetStore is null)
                throw Error("conquest_storage_unavailable", "采配代行奖励需要 PostgreSQL 存储。");
            var transactionResult = await assetStore.TransactInTransactionAsync(
                c, t,
                new PlayerAssetTransactionCommand(
                    user, "conquest-order:" + row.OrderId.ToString("N"),
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rewardBody.ToJsonString()))),
                    "conquest", row.TargetStageId,
                    [new PlayerAssetMutation(PlayerAssetPolicy.ConquestPointAssortmentType, 0, reward)],
                    rewardBody.ToJsonString(), now), ct);
            if (transactionResult.Status is PlayerAssetTransactionStatus.Conflict or PlayerAssetTransactionStatus.InsufficientBalance)
                throw Error("conquest_reward_failed", "采配代行奖励未能入账。");
        }
        var result = body.DeepClone();
        await ExecuteAsync(c, t,
            "UPDATE player_conquest_orders SET status=2,result_json=@result,updated_at=@now,completed_at=@now WHERE order_id=@id;",
            ct, ("id", row.OrderId), ("result", Jsonb(result)), ("now", now));
        return NativeFinishResponse(row, resultType, reward);
    }

    private static async Task<JsonObject> GiveMedalAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body,
        DateTimeOffset now, CancellationToken ct)
    {
        var reference = RequireOrderReference(body);
        var row = await ReadOrderAsync(c, t, reference, true, ct)
            ?? throw Error("conquest_order_missing", "采配代行请求不存在。");
        if (row.RequesterUserId != user)
            throw Error("conquest_order_forbidden", "只有请求方可以赠送勋章。");
        await ExecuteAsync(c, t,
            "UPDATE player_conquest_orders SET payload_json=payload_json || jsonb_build_object('medal', @medal),updated_at=@now WHERE order_id=@id;",
            ct, ("id", row.OrderId), ("medal", Jsonb(body["medal"]?.DeepClone() ?? body["send_user_id"]?.DeepClone() ?? new JsonObject())), ("now", now));
        return new JsonObject
        {
            ["order_id"] = row.OrderId.ToString("D"),
            ["auth_id"] = row.NativeAuthId.ToString(CultureInfo.InvariantCulture),
            ["medal_given"] = "1",
            ["conquest_send_medal"] = new JsonObject { ["send_user_id"] = body["send_user_id"]?.DeepClone() }
        };
    }

    private static JsonObject AutoWord(JsonObject body)
    {
        var messages = body["messages"]?.DeepClone() ?? body["auto_word"]?.DeepClone() ?? body["word"]?.DeepClone() ?? new JsonArray();
        return new JsonObject { ["user_words"] = messages, ["auto_word"] = messages.DeepClone() };
    }

    private sealed record OrderRow(Guid OrderId, long NativeAuthId, long RequesterUserId, long? TargetUserId, int TargetStageId, int OrderType, int Status, JsonObject Payload);
    private sealed record OrderReference(Guid? OrderId, long? NativeAuthId);

    private static async Task<List<JsonObject>> ReadOrdersAsync(
        NpgsqlConnection c, NpgsqlTransaction t, string predicate,
        (string Name, object Value)[] values, CancellationToken ct)
    {
        var rows = new List<JsonObject>();
        await using (var command = new NpgsqlCommand(
            "SELECT order_id,native_auth_id,requester_user_id,target_user_id,target_stage_id,order_type,status " +
            "FROM player_conquest_orders WHERE " + predicate + " ORDER BY created_at DESC LIMIT 100;", c, t))
        {
            foreach (var value in values) command.Parameters.AddWithValue(value.Name, value.Value);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                rows.Add(ToJson(new OrderRow(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2),
                    reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.GetInt32(4), reader.GetInt32(5),
                    reader.GetInt32(6), new JsonObject())));
        }
        return rows;
    }

    private static async Task<OrderRow?> ReadOrderAsync(
        NpgsqlConnection c, NpgsqlTransaction t, OrderReference reference, bool forUpdate, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT order_id,native_auth_id,requester_user_id,target_user_id,target_stage_id,order_type,status,payload_json " +
            "FROM player_conquest_orders WHERE " +
            (reference.OrderId is not null ? "order_id=@id" : "native_auth_id=@auth_id") +
            (forUpdate ? " FOR UPDATE" : "") + ";", c, t);
        if (reference.OrderId is not null)
            command.Parameters.AddWithValue("id", reference.OrderId.Value);
        else
            command.Parameters.AddWithValue("auth_id", reference.NativeAuthId!.Value);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new OrderRow(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), JsonNode.Parse(reader.GetString(7))?.AsObject() ?? new JsonObject())
            : null;
    }

    private static JsonObject ToJson(OrderRow row) => new()
    {
        ["order_id"] = row.OrderId.ToString("D"),
        ["auth_id"] = row.NativeAuthId.ToString(CultureInfo.InvariantCulture),
        ["requester_user_id"] = row.RequesterUserId.ToString(CultureInfo.InvariantCulture),
        ["target_user_id"] = row.TargetUserId?.ToString(CultureInfo.InvariantCulture),
        ["target_stage_id"] = row.TargetStageId.ToString(CultureInfo.InvariantCulture),
        ["order_type"] = row.OrderType.ToString(CultureInfo.InvariantCulture),
        ["status"] = row.Status.ToString(CultureInfo.InvariantCulture)
    };

    private static OrderReference RequireOrderReference(JsonObject body)
    {
        var authId = LongOrDefault(body, "auth_id", 0);
        if (authId > 0)
            return new OrderReference(null, authId);
        var value = body["order_id"]?.GetValue<string>() ?? body["conquest_order_id"]?.GetValue<string>();
        return Guid.TryParse(value, out var id)
            ? new OrderReference(id, null)
            : throw Error("invalid_conquest_order_body", "采配代行请求编号不正确。");
    }

    private static JsonObject ToNativeConquest(OrderRow row, string status) => new()
    {
        ["user_have_conquest_request_statuses_id"] = row.NativeAuthId.ToString(CultureInfo.InvariantCulture),
        ["conquest_request_id"] = row.Payload["conquest_request_id"]?.DeepClone(),
        ["owner_user_name"] = null,
        ["received_order_request_id"] = row.NativeAuthId.ToString(CultureInfo.InvariantCulture),
        ["sharing_type"] = "0",
        ["recommended_strength"] = "0",
        ["total_power"] = "0",
        ["return_time"] = "",
        ["users"] = new JsonArray(),
        ["total_add_drop_count"] = "0",
        ["status"] = status
    };

    private static JsonObject NativeFinishResponse(OrderRow row, int resultType, long reward) => new()
    {
        ["conquest_request_id"] = row.Payload["conquest_request_id"]?.DeepClone(),
        ["add_drop_count"] = "0",
        ["get_conquest_point"] = reward.ToString(CultureInfo.InvariantCulture),
        ["get_reward_ordinary_coin"] = "0",
        ["rewards"] = new JsonArray(),
        ["logs"] = new JsonArray(),
        ["users"] = new JsonArray(),
        ["before_user_unit"] = null,
        ["user_unit"] = null,
        ["updated_user_data"] = new JsonObject(),
        ["order_id"] = row.OrderId.ToString("D"),
        ["auth_id"] = row.NativeAuthId.ToString(CultureInfo.InvariantCulture),
        ["status"] = "2",
        ["result_type"] = resultType.ToString(CultureInfo.InvariantCulture),
        ["reward_conquest_point"] = reward.ToString(CultureInfo.InvariantCulture)
    };

    private static long LongOrDefault(JsonObject body, string key, long fallback)
    {
        if (body[key] is JsonValue integer && integer.TryGetValue<int>(out var intNumber)) return intNumber;
        if (body[key] is JsonValue value && value.TryGetValue<long>(out var number)) return number;
        if (body[key] is JsonValue text && text.TryGetValue<string>(out var raw) &&
            long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)) return number;
        return fallback;
    }

    private static int NumberOrDefault(JsonObject body, string key, int fallback)
    {
        var number = LongOrDefault(body, key, fallback);
        return number is >= int.MinValue and <= int.MaxValue ? (int)number : fallback;
    }

    private static JsonNode Jsonb(JsonNode node) => node.DeepClone();
    private static ProtocolException Error(string code, string message) => new(code, message);

    private static async Task<object?> ScalarAsync(
        NpgsqlConnection c, NpgsqlTransaction t, string sql,
        CancellationToken ct, params (string Name, object Value)[] values)
    {
        await using var command = new NpgsqlCommand(sql, c, t);
        Bind(command, values);
        return await command.ExecuteScalarAsync(ct);
    }

    private static async Task ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql,
        CancellationToken ct, params (string Name, object Value)[] values)
    {
        await using var command = new NpgsqlCommand(sql, c, t);
        Bind(command, values);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static void Bind(NpgsqlCommand command, params (string Name, object Value)[] values)
    {
        foreach (var (name, value) in values)
        {
            if (value is JsonNode node)
                command.Parameters.Add(name, NpgsqlDbType.Jsonb).Value = node.ToJsonString();
            else
                command.Parameters.AddWithValue(name, value);
        }
    }
}
