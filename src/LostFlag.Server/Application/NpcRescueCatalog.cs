using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal sealed record NpcRescueActor(string Id, string Name, int AvatarUnitId, int Quality, string Message, bool Enabled = true);
internal sealed record NpcRescueUnit(int UnitId, int Level, int Rank, int Contract, int SkillLevel, int SkillMaxStep);
internal sealed record NpcRescueMirror(int EquipmentId, int Level, int ExtendedCount);

internal sealed record NpcRescuePeriod(Guid DeploymentId, Guid ActivityRevisionId, int EventGroupId,
    IReadOnlyList<PublishedLaunchGacha> Pools, int OrdinaryEventOrdinal)
{
    private const int FirstUnitLevel = 70;
    internal const int MaximumUnitLevel = 150;
    internal const int MaximumGrowthOrdinal = 51;
    private const int MaximumGrowthTier = 6;

    // Event IDs include gaps and other event types. Spread growth over the ordinary-event sequence.
    // Keep the endpoint fixed so adding future content cannot lower existing NPC progression.
    private int GrowthProgress => Math.Clamp(OrdinaryEventOrdinal, 1, MaximumGrowthOrdinal) - 1;
    public int GrowthTier => MaximumGrowthTier * GrowthProgress / (MaximumGrowthOrdinal - 1);
    public int UnitLevel => FirstUnitLevel + (MaximumUnitLevel - FirstUnitLevel) * GrowthProgress / (MaximumGrowthOrdinal - 1);

    public string BatchKey => $"{NpcRescueCatalog.Revision}/{DeploymentId:D}/{ActivityRevisionId:D}/" +
        string.Join(',', Pools.Select(pool => $"{pool.Pool.PoolId}:{pool.Pool.PoolRevision}"));
}

internal sealed class NpcRescueCatalog
{
    private const string BaseRevision = "npc-rescue-first-year-formation-v4";
    public const string Revision = "npc-rescue-activity-v3";
    internal const int TeamSize = 5;
    internal const int FrontRowLastPosition = 3;
    internal const int SupportRange = 4;
    // The original roster has only one healing unit. Add an early, one-star native support as the second fallback.
    private const int ReserveSupportUnitId = 2202;
    public IReadOnlyList<NpcRescueActor> Actors { get; }
    public IReadOnlyList<NpcRescueUnit> Units { get; }
    public IReadOnlyList<NpcRescueMirror> Mirrors { get; }
    public static NpcRescueCatalog Load()
    {
        using var stream = typeof(NpcRescueCatalog).Assembly.GetManifestResourceStream("LostFlag.NpcRescueCatalog")
            ?? throw new InvalidDataException("NPC rescue catalog is missing.");
        return new(JsonSerializer.Deserialize<Document>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("NPC rescue catalog is empty."));
    }
    private NpcRescueCatalog(Document document)
    {
        if (document.Revision != BaseRevision || document.Actors.Length == 0 || document.Units.Length < 5 || document.Mirrors.Length < 10 ||
            document.Actors.Select(x => x.Id).Distinct().Count() != document.Actors.Length ||
            document.Units.Select(x => x.UnitId).Distinct().Count() != document.Units.Length ||
            document.Mirrors.Select(x => x.EquipmentId).Distinct().Count() != document.Mirrors.Length ||
            document.Actors.Any(x => x.Quality is < 1 or > 3 || x.AvatarUnitId < 0 ||
                x.Id.Length is < 1 or > 40 || x.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') ||
                x.Name.Length is < 1 or > 20 || x.Message.Length is < 1 or > 100 ||
                (x.Name + x.Message).IndexOfAny(['|', '\n', '\r']) >= 0) ||
            Enumerable.Range(1, 3).Any(q => !document.Actors.Any(x => x.Quality == q && x.Enabled)) ||
            document.Units.Any(x => x.UnitId <= 0 || x.Level is < 1 or > NpcRescuePeriod.MaximumUnitLevel || x.Rank is < 1 or > 5 ||
                x.Contract is < 0 or > 15 || x.SkillLevel is < 1 or > 15 || x.SkillMaxStep is < 1 or > 3) ||
            document.Mirrors.Any(x => x.EquipmentId <= 0 || x.Level is < 1 or > 50 || x.ExtendedCount is < 0 or > 4))
            throw new InvalidDataException("NPC rescue catalog is invalid.");
        Actors = document.Actors; Units = document.Units; Mirrors = document.Mirrors;
    }

    internal NpcRescueRoster CreateRoster(NpcRescuePeriod period, AlphaPlayableUnitCatalog playable,
        UnitSkillLevelUpCatalog skills)
    {
        var featuredVariations = period.Pools.SelectMany(pool => pool.Pool.PickupCharacterVariationIds).ToHashSet();
        var fixedIds = Units.Select(unit => unit.UnitId).Append(ReserveSupportUnitId).ToHashSet();
        var available = playable.Units.Where(unit =>
            (featuredVariations.Contains(unit.CharacterVariationId) || fixedIds.Contains(unit.UnitId)) &&
            skills.TryGetUnit(unit.UnitId, out _)).ToArray();
        var featured = available.Where(unit => featuredVariations.Contains(unit.CharacterVariationId)).ToArray();
        return new NpcRescueRoster(available, featured);
    }

    internal JsonObject BuildSnapshot(NpcRescueActor actor, int quality, long reward, IReadOnlyList<int> unitIds,
        IReadOnlyList<int> mirrorIds, EquipmentProtocolProjection projection, UnitSkillLevelUpCatalog skills,
        NpcRescuePeriod period)
    {
        var tier = period.GrowthTier;
        var timestamp = new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var units = new JsonArray();
        foreach (var id in unitIds)
        {
            if (!skills.TryGetUnit(id, out var master) || master is null)
                throw new InvalidDataException($"NPC unit {id} has no skill Master.");
            const int rank = 5;
            var contract = Math.Min(10 + tier, master.MaximumPromotionLevel);
            var skillLevel = Math.Min(15, 10 + tier);
            var overrides = new List<PlayerUnitSkillRecord>();
            foreach (var skill in master.Skills)
                if (skills.TryGetMaximumLevel(id, skill.LearningType, skill.SkillSlot, rank, contract, out var cap))
                    overrides.Add(new(id, skill.LearningType, skill.SkillSlot, skill.SkillId, Math.Min(skillLevel, cap)));
            units.Add(PlayerProtocolProjection.BuildUserUnit(new PlayerUnitRecord(id, timestamp, period.UnitLevel, 0,
                contract, rank, 3, false, 0, 0), false, overrides));
        }
        var mirrors = mirrorIds.Select((id, i) =>
        {
            var template = Mirrors.Single(x => x.EquipmentId == id);
            return new PlayerEquipmentRecord(i + 1, id, 1, Math.Max(template.Level, Math.Min(50, 25 + 5 * tier)), 0,
                Math.Max(template.ExtendedCount, Math.Min(4, 2 + tier / 2)), timestamp);
        }).ToArray();
        var equipment = projection.Build(mirrors);
        var positions = new JsonArray(unitIds.Take(TeamSize).Select((id, i) => (JsonNode)new JsonObject
        {
            ["pos"] = (i + 1).ToString(CultureInfo.InvariantCulture), ["unit_id"] = id.ToString(CultureInfo.InvariantCulture),
            ["equipments"] = new JsonArray(new JsonObject { ["slot"] = "1", ["auth_id"] = (i + 1).ToString(CultureInfo.InvariantCulture) })
        }).ToArray());
        return new JsonObject
        {
            ["units"] = units, ["equipments"] = equipment,
            ["decks"] = new JsonArray(new JsonObject { ["deck_id"] = "1", ["positions"] = positions, ["auto_settings"] = null }),
            ["mercenaries"] = new JsonArray(), ["mercenary_snapshots"] = new JsonArray(),
            ["additional_info"] = new JsonObject { ["npc_commission"] = new JsonObject
            {
                ["version"] = 1, ["catalog_revision"] = Revision, ["npc_id"] = actor.Id, ["name"] = actor.Name,
                ["avatar_unit_id"] = actor.AvatarUnitId, ["quality"] = quality, ["reward_point"] = reward, ["message"] = actor.Message,
                ["event_group_id"] = period.EventGroupId, ["activity_revision"] = period.ActivityRevisionId.ToString("D"),
                ["pool_ids"] = new JsonArray(period.Pools.Select(pool => (JsonNode?)JsonValue.Create(pool.Pool.PoolId)).ToArray()),
                ["ordinary_event_ordinal"] = period.OrdinaryEventOrdinal, ["growth_tier"] = tier
            }}
        };
    }

    private sealed record Document(string Revision, NpcRescueActor[] Actors, NpcRescueUnit[] Units, NpcRescueMirror[] Mirrors);
}

internal sealed class NpcRescueRoster(AlphaPlayableUnit[] available, AlphaPlayableUnit[] featured)
{
    internal int[] PickUnits(int count)
    {
        var pickups = featured.ToArray();
        var fallback = available.Except(featured).ToArray();
        RandomNumberGenerator.Shuffle(pickups.AsSpan());
        RandomNumberGenerator.Shuffle(fallback.AsSpan());
        var candidates = pickups.Concat(fallback).ToArray();
        var used = new HashSet<int>();
        int Pick(Func<AlphaPlayableUnit, bool> fits)
        {
            var unit = candidates.FirstOrDefault(unit => !used.Contains(unit.UnitId) && fits(unit))
                ?? throw new InvalidDataException("The NPC roster lacks a required combat role.");
            used.Add(unit.UnitId);
            return unit.UnitId;
        }
        var frontSupport = Pick(unit => unit.AttackRange.RangeType == NpcRescueCatalog.SupportRange);
        var backSupport = Pick(unit => unit.AttackRange.RangeType == NpcRescueCatalog.SupportRange);
        var frontAttacker = Pick(unit => unit.AttackRange.RangeType == 1);
        var backAttacker = Pick(unit => unit.AttackRange.RangeType == 2);
        var flexible = Pick(unit => unit.AttackRange.RangeType != NpcRescueCatalog.SupportRange);
        return new[] { frontAttacker, frontSupport, flexible, backAttacker, backSupport }
            .Concat(candidates.Where(unit => !used.Contains(unit.UnitId)).Select(unit => unit.UnitId))
            .Take(count).ToArray();
    }
}
