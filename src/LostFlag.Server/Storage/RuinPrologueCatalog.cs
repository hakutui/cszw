using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal sealed class RuinPrologueCatalog
{
    private readonly Dictionary<int, int[]> groups;
    private readonly AlphaPlayableUnitCatalog units;
    public RuinPrologueCatalog(IWebHostEnvironment env, AlphaPlayableUnitCatalog units)
    {
        this.units = units;
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(env.ContentRootPath, "Content", "recovered-ruin-prologues-740.json")))!;
        groups = root["performances"]!.AsArray().Select(n => n!.AsObject())
            .GroupBy(n => Number(n["prologue_performance_group_id"]))
            .ToDictionary(g => g.Key, g => g.Select(n => Number(n["id"])).Order().ToArray());
    }

    public JsonObject Build(PlayerDeckRecord deck, int allyId, RuinExplorationDefinition definition)
    {
        if (!units.TryGetUnit(allyId, out var unit) || unit is null) throw Missing();
        var ally = Opening(deck.Positions.Single(p => p.UnitId == allyId).Pos, allyId, unit.ProloguePerformanceGroupId, playableAlly: true);
        JsonObject? enemy = null;
        var enemyGroup = Number(definition.EnemyDeck["prologue_performance_group_id"]);
        var position = Number(definition.EnemyDeck["prologue_performance_pos"]);
        if (enemyGroup > 0)
        {
            var enemyId = Number(definition.EnemyDeck[$"enemy_id_{position}"]);
            var row = definition.Enemies.Single(n => Number(n!["id"]) == enemyId)!;
            enemy = Opening(position, Number(row["enemy_unit_id"]), enemyGroup);
        }
        return new JsonObject { ["prologues"] = new JsonObject { ["ally"] = ally, ["enemy"] = enemy } };
    }

    private JsonObject Opening(int position, int unit, int group, bool playableAlly = false)
    {
        if (!groups.TryGetValue(group, out var candidates) || candidates.Length == 0)
        {
            // Released custom allies use the same explicit Master performance as
            // ordinary battles. Enemy and recovered group selection stay frozen.
            if (!playableAlly || !units.TryGetBattleOpeningPerformanceId(unit, out var performanceId))
                throw Missing();
            candidates = [performanceId];
        }
        // Deterministic first native opening, an explicit local choice. Never invent an ID or require audio.
        return new JsonObject { ["pos"] = Text(position), ["unit_id"] = Text(unit), ["prologue_performance_id"] = Text(candidates[0]) };
    }
    private static ProtocolException Missing() => new("ruin_opening_missing", "遗迹开场数据暂不可用，请选择其他角色或关卡。");
    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
    private static int Number(JsonNode? node) => int.Parse(node!.GetValue<string>(), CultureInfo.InvariantCulture);
}
