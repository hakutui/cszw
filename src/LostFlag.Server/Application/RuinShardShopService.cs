using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed class RuinShardShopService(IConfiguration configuration, RuinShardShopCatalog catalog,
    EquipmentCatalogService equipmentCatalog, EquipmentProtocolProjection equipmentProjection, TimeProvider clock,
    PostgresPlayerAssetStore? assets = null)
{
    private const string Route = "ruin/shard_shop_buy_item";
    private readonly string connectionString = configuration.GetConnectionString("LostFlag") ?? string.Empty;

    public async Task<JsonObject> ListAsync(FriendSession session, CancellationToken ct)
    {
        if (assets is null) throw Error("ruin_shard_shop_unavailable", "镜片交换需要持久化玩家存储。");
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(c,t,session.UserId,ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(c,t,session,ct);
        var purchased = await PurchasesAsync(c,t,session.UserId,ct);
        var balances = await assets.ReadInTransactionAsync(c,t,session.UserId,false,ct);
        var response = new JsonObject
        {
            ["shop"] = Section(purchased), ["user_items"] = PlayerProtocolProjection.BuildUserItems(balances,
                catalog.Currencies.Select(currency => (long)currency.Id)),
            ["lostflag_ruin_shard_currencies"] = CurrencyCoverage()
        };
        await t.CommitAsync(ct);
        return response;
    }

    public async Task<JsonObject> BuyAsync(FriendSession session, JsonObject body, string? operationId, CancellationToken ct)
    {
        if (assets is null) throw Error("ruin_shard_shop_unavailable", "镜片交换需要持久化玩家存储。");
        var offer = catalog.Find(Number(body,"shop_item_id"))
            ?? throw Error("ruin_shard_offer_unavailable", "该镜片交换尚无完整原规则，暂不可兑换。");
        if (Number(body,"shop_category") != RuinShardShopCatalog.Category || Number(body,"purchase_num") != 1)
            throw Error("invalid_ruin_shard_shop_body", "请每次兑换一份。");
        if (operationId is not null && !PlayerOperationIdPolicy.IsValid(operationId))
            throw Error("operation_id_invalid", "交换操作标识无效。");
        if (equipmentCatalog.FindEconomyItem(offer.EquipmentId) is not { } master || master.EquipmentType != offer.EquipmentType)
            throw new InvalidOperationException("Ruin shard reward does not match equipment Master.");
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(c,t,session.UserId,ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(c,t,session,ct);
        var now = clock.GetUtcNow();
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{RuinShardShopCatalog.PurchaseFingerprintVersion}:{offer.Id}:1")));
        operationId = await PostgresNativeGameplayOperation.ResolveAsync(c,t,session,"ruin-shards","shop_buy_item",
            operationId,fingerprint,now,ct);
        var claim = await PostgresPlayerOperationStore.ClaimAsync(c,t,session.UserId,Route,operationId,fingerprint,now,ct);
        if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
        {
            var replay = JsonNode.Parse(claim.ResponseJson!)!.AsObject();
            await ShopPurchaseResponseCompatibility.RefreshStaminaAsync(replay,c,t,session.UserId,now,ct);
            await t.CommitAsync(ct);
            return replay;
        }
        if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
            throw Error("ruin_shard_operation_conflict", "交换操作冲突，请刷新商店。");
        var purchased = await PurchasesAsync(c,t,session.UserId,ct);
        if (purchased.Contains(offer.Id)) throw Error("ruin_shard_sold_out", "该档已兑换，次数不会重置。");
        var before = await assets.ReadInTransactionAsync(c,t,session.UserId,true,ct);
        if ((before.Items.SingleOrDefault(item => item.ItemId == offer.CurrencyId)?.Amount ?? 0) < offer.Price)
            throw Error("ruin_shard_insufficient", "镜片不足。");
        var mutations = new List<PlayerAssetMutation> { new(2201,offer.CurrencyId,-offer.Price) };
        var granted = new List<PlayerEquipmentRecord>();
        if (offer.EquipmentType == PlayerEquipmentSalePolicy.OrdinaryEquipmentType)
            granted.Add(await PostgresPlayerEquipmentStore.InsertAsync(c,t,session.UserId,offer.EquipmentId,now,ct));
        else mutations.Add(new(2501,offer.EquipmentId,1));
        var after = PlayerAssetPolicy.ApplyMutations(before,mutations);
        purchased.Add(offer.Id);
        var response = new JsonObject
        {
            ["shop_item"] = catalog.Item(offer,1,false), ["daily_item"] = null, ["event_item"] = null,
            ["shop_category"] = RuinShardShopCatalog.Category.ToString(CultureInfo.InvariantCulture), ["purchase_num"] = "1",
            ["user_limit_items"] = new JsonArray(catalog.Offers.Select(item =>
                (JsonNode)RuinShardShopCatalog.Limit(item,purchased.Contains(item.Id))).ToArray()),
            ["user_items"] = PlayerProtocolProjection.BuildUserItems(after, [offer.CurrencyId]),
            ["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(after),
            ["user_equipments"] = equipmentProjection.BuildDelta(granted,Array.Empty<PlayerEquipmentRecord>()),
            ["user_growth_equipments"] = PlayerGrowthEquipmentProtocolProjection.Build(after.GrowthEquipments
                .Select(item => new PlayerGrowthEquipmentRecord(checked((int)item.EquipmentId),item.Amount)).ToArray()),
            ["shop"] = Section(purchased)
        };
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c,t,session.UserId,ct);
        if (player is not null) response["user_status"] = PlayerProtocolProjection.BuildUserStatus(player,now,assets:after);
        await ShopPurchaseResponseCompatibility.RefreshStaminaAsync(response,c,t,session.UserId,now,ct);
        var settled = await assets.TransactInTransactionAsync(c,t,new PlayerAssetTransactionCommand(session.UserId,
            "ruin-shard:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operationId))),
            fingerprint,"ruin_shard_shop",offer.Id,mutations,response.ToJsonString(),now),ct);
        if (settled.Status != PlayerAssetTransactionStatus.Completed)
            throw new InvalidOperationException("Ruin shard exchange asset mutation did not settle.");
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO ruin_shard_shop_purchases(user_id,shop_item_id,currency_id,step,operation_id,catalog_revision,purchased_at)
            VALUES(@user,@offer,@currency,@step,@operation,@revision,@now);
            """,c,t))
        {
            insert.Parameters.AddWithValue("user",session.UserId); insert.Parameters.AddWithValue("offer",offer.Id);
            insert.Parameters.AddWithValue("currency",offer.CurrencyId); insert.Parameters.AddWithValue("step",offer.Step);
            insert.Parameters.AddWithValue("operation",operationId); insert.Parameters.AddWithValue("revision",RuinShardShopCatalog.Revision);
            insert.Parameters.AddWithValue("now",now);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await PostgresPlayerOperationStore.CompleteAsync(c,t,session.UserId,Route,operationId,fingerprint,response.ToJsonString(),now,ct);
        await t.CommitAsync(ct);
        return response;
    }

    private JsonObject Section(ISet<int> purchased) => new()
    {
        ["items"] = new JsonArray(catalog.Offers.Select(offer => (JsonNode)catalog.Item(offer,purchased.Contains(offer.Id)?1:0,
            RuinShardShopCatalog.Enabled(offer,purchased))).ToArray()),
        ["user_limit_items"] = new JsonArray(catalog.Offers.Select(offer =>
            (JsonNode)RuinShardShopCatalog.Limit(offer,purchased.Contains(offer.Id))).ToArray()),
        ["enable_item_ids"] = new JsonArray(catalog.Offers.Where(offer => RuinShardShopCatalog.Enabled(offer,purchased))
            .Select(offer => (JsonNode)offer.Id.ToString(CultureInfo.InvariantCulture)).ToArray())
    };
    private JsonArray CurrencyCoverage() => new(catalog.Currencies.Select(currency => (JsonNode)new JsonObject
    {
        ["item_id"] = currency.Id.ToString(CultureInfo.InvariantCulture), ["name"] = currency.Name,
        ["exchange_available"] = catalog.Offers.Any(offer => offer.CurrencyId == currency.Id),
        ["unavailable_reason"] = catalog.Offers.Any(offer => offer.CurrencyId == currency.Id) ? null :
            "original_price_quantity_limit_order_not_fully_recovered"
    }).ToArray());
    private static async Task<HashSet<int>> PurchasesAsync(NpgsqlConnection c,NpgsqlTransaction t,long user,CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("SELECT shop_item_id FROM ruin_shard_shop_purchases WHERE user_id=@user;",c,t);
        query.Parameters.AddWithValue("user",user);
        var result = new HashSet<int>();
        await using var reader = await query.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct)) result.Add(reader.GetInt32(0));
        return result;
    }
    private static int Number(JsonObject body,string key) => int.TryParse(body[key]?.ToString(),NumberStyles.None,
        CultureInfo.InvariantCulture,out var value) && value>0 ? value : throw Error("invalid_ruin_shard_shop_body","镜片交换请求无效。");
    private static ProtocolException Error(string code,string message) => new(code,message);
}
