using LostFlag.Server.Storage;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Application;

public sealed class PresentboxLossInformation(EquipmentCatalogService equipment,IHostEnvironment environment, AlphaPlayableUnitCatalog? units = null)
{
    private readonly Lazy<Dictionary<long,string>> itemNames=new(()=>
    {
        using var document=JsonDocument.Parse(File.ReadAllText(Path.Combine(environment.ContentRootPath,"Content","item-sale-prices-local-v1.json")));
        return document.RootElement.GetProperty("items").EnumerateArray().ToDictionary(x=>x.GetProperty("item_id").GetInt64(),x=>x.GetProperty("name").GetString()!);
    });
    public JsonObject Build(PresentboxLossNotice notice,bool includeBody)
    {
        var reason=notice.Reason=="capacity" ? "礼物箱已满，以下物品未能获得，已丢弃：" : "以下礼物超过领取期限，已自动删除：";
        var lines=notice.Items.OrderBy(x=>x.Key,StringComparer.Ordinal).Select(x=>
        {
            var keys=x.Key.Split(':');var type=int.Parse(keys[0],CultureInfo.InvariantCulture);var id=long.Parse(keys[1],CultureInfo.InvariantCulture);
            return $"{Name(type,id)} × {x.Value.ToString(CultureInfo.InvariantCulture)}";
        });
        return new JsonObject
        {
            ["id"]=notice.Id.ToString(CultureInfo.InvariantCulture),["information_category"]="2",
            ["headline"]=notice.Reason=="capacity" ? "【个人通知】礼物箱满额导致物品丢失" : "【个人通知】礼物到期删除",
            ["period_end_time"]=PresentboxPolicy.FormatProtocolTime(notice.ExpiresAtUtc),
            ["image_path"]="",["transition"]="0",["transition_id"]="0",
            ["message"]=includeBody ? reason+"\n"+string.Join("\n",lines)+"\n礼物箱最多保存9,999条，礼物最多保留7天；原本更早到期的仍按原期限。请及时领取和整理。\n统计更新："+PresentboxPolicy.FormatProtocolTime(notice.UpdatedAtUtc) : ""
        };
    }
    private string Name(int type,long id) => type switch
    {
        1002=>"宝珠",1101=>"铜钱",3201=>"技能点",5000=>"远征点数",6000=>"花札点数",
        2102=>units is not null && id is > 0 and <= int.MaxValue && units.TryGetUnit((int)id,out var unit) && unit is not null
            ? $"{unit.ApprovedChineseName}（角色ID:{id}）" : $"角色（ID:{id}）",
        2501=>equipment.FindName(checked((int)id)) is { } name ? $"{name}（镜子ID:{id}）" : $"镜子（ID:{id}）",
        2202=>itemNames.Value.TryGetValue(id,out var drawing) ? $"{drawing}（绘马ID:{id}）" : $"绘马（ID:{id}）",
        10201=>$"宝箱（ID:{id}）",
        _=>itemNames.Value.TryGetValue(id,out var name) ? $"{name}（ID:{id}）" : $"道具（类型:{type} ID:{id}）"
    };
}
