using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

// Local expedition rating rule.
internal sealed record ExpeditionStrengthSnapshot(string Revision, long Strength, int SuccessType,
    int RequestId, int Recommended, long GreatThreshold, IReadOnlyList<ExpeditionMemberStrength> Members)
{
    internal const string Field = "_server_expedition_outcome_v1";
    internal const string RuleRevision = "expedition-local-strength-tiers/20261105-v1";

    internal static int Rate(long strength, int recommended, long greatThreshold)
    {
        if (strength < 0 || recommended <= 0 || greatThreshold < recommended)
            throw new InvalidDataException("Invalid expedition strength thresholds.");
        return strength < recommended ? 1 : strength < greatThreshold ? 2 :
            strength < checked(greatThreshold * 2) ? 3 : 4;
    }

    internal static ExpeditionStrengthSnapshot Build(int requestId, IReadOnlyList<ExpeditionMemberStrength> members)
    {
        var terms = PermanentExpeditionDrops.StrengthTerms(requestId);
        if (members.Count is < 1 or > 6 || members.Any(m => m.Strength <= 0) ||
            members.Select(m => m.Position).Distinct().Count() != members.Count)
            throw new InvalidDataException("Invalid expedition strength party.");
        var strength = checked(members.Sum(m => m.Strength));
        return new(RuleRevision, strength, Rate(strength, terms.Recommended, terms.GreatThreshold),
            requestId, terms.Recommended, terms.GreatThreshold, members);
    }

    internal static ExpeditionStrengthSnapshot? Read(ExpeditionRequestState state)
    {
        var nodes = JsonNode.Parse(state.DeckJson)!.AsArray().OfType<JsonObject>()
            .Where(d => d.ContainsKey(Field)).Select(d => d[Field]).ToArray();
        // Pre-update runs do not have dispatch-time state. Do not use their placeholder strength or today's roster.
        if (nodes.Length == 0) return null;
        if (nodes.Length != 1) throw new InvalidDataException("Duplicate expedition strength snapshot.");
        var snapshot = nodes[0]!.Deserialize<ExpeditionStrengthSnapshot>()
            ?? throw new InvalidDataException("Missing expedition strength snapshot.");
        var terms = PermanentExpeditionDrops.StrengthTerms(state.RequestId);
        if (snapshot.Revision != RuleRevision || snapshot.RequestId != state.RequestId ||
            snapshot.Recommended != terms.Recommended || snapshot.GreatThreshold != terms.GreatThreshold ||
            snapshot.Members is null || snapshot.Members.Count is < 1 or > 6 ||
            snapshot.Members.Any(m => m.Strength <= 0 || m.BaseStrength <= 0 || m.AttributeBonus < 0 ||
                m.Strength != checked(m.BaseStrength + m.AttributeBonus)) ||
            snapshot.Members.Select(m => m.Position).Distinct().Count() != snapshot.Members.Count ||
            snapshot.Members.Sum(m => m.Strength) != snapshot.Strength ||
            snapshot.Strength != state.Strength || snapshot.SuccessType != Rate(snapshot.Strength,
                snapshot.Recommended, snapshot.GreatThreshold))
            throw new InvalidDataException("Invalid frozen expedition rating.");
        return snapshot;
    }

    internal static async Task<ExpeditionStrengthSnapshot> FreezeAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int requestId, JsonObject deck, JsonObject? guest,
        NativeUnitParameterCalculator parameters, UnitSkillLevelUpCatalog skills,
        EquipmentProtocolProjection equipment, RecoveredSynonymCatalog synonyms,
        EquipmentProgressionCatalog progression, CancellationToken ct)
    {
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct);
        var learned = await PostgresBattleSettlementStore.ReadUnitSkillsAsync(c, t, user, false, ct);
        var gear = await PostgresPlayerEquipmentStore.ReadEquipmentsAsync(c, t, user, ct);
        var members = new List<ExpeditionMemberStrength>();
        var attribute = PermanentExpeditionDrops.StrengthTerms(requestId).Attribute;
        var participantIds = deck["positions"]!.AsArray().OfType<JsonObject>()
            .Select(p => Number(p, "unit_id")).Where(id => id > 0).ToList();
        var highestLevel = player.Units.Where(u => participantIds.Contains(u.UnitId)).Select(u => u.Level)
            .Append(guest is null ? 0 : Number(guest["mercenary_info"]!.AsObject(), "level")).Max();
        if (guest is not null) participantIds.Add(Number(guest["mercenary_info"]!.AsObject(), "unit_id"));
        foreach (var position in deck["positions"]!.AsArray().OfType<JsonObject>())
        {
            var id = Number(position, "unit_id");
            if (id <= 0) continue;
            var unit = player.Units.Single(u => u.UnitId == id);
            var equipped = position["equipments"]!.AsArray().OfType<JsonObject>()
                .Where(g => Number(g, "auth_id") > 0)
                .Select(g => gear.Single(e => e.AuthId == Number(g, "auth_id"))).ToArray();
            members.Add(Calculate(Number(position, "pos"), unit,
                learned.Where(s => s.UnitId == id).ToArray(), equipped, attribute, parameters, skills, equipment,
                BattleStartMechanismPolicy.ReceivesPotential(id, participantIds, parameters.UnitCatalog),
                Math.Min(highestLevel, player.UserRank), synonyms, progression));
        }
        if (guest is not null)
        {
            var info = guest["mercenary_info"]!.AsObject();
            var id = Number(info, "unit_id");
            var unit = new PlayerUnitRecord(id, DateTimeOffset.UnixEpoch, Number(info, "level"), 0,
                Number(info, "promotion_level"), Number(info, "unit_rank"), Number(info, "skill_max_step"),
                false, Number(info, "synonym_max_hp"), Number(info, "synonym_attack"));
            var learnedGuest = info["skills"]!.AsArray().OfType<JsonObject>().Select(s =>
                new PlayerUnitSkillRecord(id, 0, Number(s, "slot"), Number(s, "skill_id"), Number(s, "skill_level"))).ToArray();
            var equipped = info["equipments"]!.AsArray().OfType<JsonObject>().Where(g => Number(g,"equipment_id") > 0)
                .Select(g => new PlayerEquipmentRecord(Number(g,"slot"), Number(g,"equipment_id"), 0,
                    Number(g,"level"), 0, Number(g,"extended_count"), DateTimeOffset.UnixEpoch)).ToArray();
            members.Add(Calculate(Number(guest,"pos"), unit, learnedGuest, equipped, attribute, parameters, skills, equipment,
                BattleStartMechanismPolicy.ReceivesPotential(id, participantIds, parameters.UnitCatalog),
                highestLevel, synonyms, progression));
        }
        var result = Build(requestId, members);
        deck[Field] = JsonSerializer.SerializeToNode(result);
        return result;
    }

    internal static ExpeditionMemberStrength Calculate(int position, PlayerUnitRecord unit,
        IReadOnlyList<PlayerUnitSkillRecord> learned, IReadOnlyList<PlayerEquipmentRecord> gear, int attribute,
        NativeUnitParameterCalculator parameters, UnitSkillLevelUpCatalog skills, EquipmentProtocolProjection equipment,
        bool releasePotential = false, int potentialLevel = 0, RecoveredSynonymCatalog? synonyms = null,
        EquipmentProgressionCatalog? progression = null)
    {
        if (releasePotential)
        {
            if (synonyms is null || progression is null || !skills.TryGetUnit(unit.UnitId, out var caps) || caps is null)
                throw new InvalidDataException("Missing potential-release expedition catalogs.");
            // Native PotentialUpdate(false) changes only this temporary view: maximum rank/contract,
            // party-level floor, all default synonym slots at maximum, and mirrors at their existing extend cap.
            var strength = synonyms.SlotLevel(synonyms.MaxSlotLevel).Strength;
            var hp = 0; var attack = 0;
            for (var slot = 1; slot <= synonyms.SlotCount; slot++)
            {
                var term = synonyms.Slot(slot);
                hp = checked(hp + (int)MathF.Floor((float)strength * term.DefaultParamRateMaxHp / 10000 * 10));
                attack = checked(attack + (int)MathF.Floor((float)strength * term.DefaultParamRateAttack / 10000));
            }
            unit = unit with { Level = Math.Max(unit.Level, potentialLevel), UnitRank = 5,
                PromotionLevel = caps.MaximumPromotionLevel, SynonymMaxHp = hp, SynonymAttack = attack };
            gear = gear.Select(item => item with { Level = progression.FindExtendStep(item.EquipmentId, item.ExtendedCount)?.LevelLimit
                ?? throw new InvalidDataException("Missing potential mirror cap.") }).ToArray();
        }
        if (!parameters.TryCalculate(unit, out var stats) || stats is null ||
            !parameters.UnitCatalog.TryGetUnit(unit.UnitId, out var master) || master is null)
            throw new InvalidDataException("Cannot freeze expedition unit parameters.");
        long skillLevels = 0;
        foreach (var skill in learned)
        {
            if (skill.UnitId != unit.UnitId || skill.SkillLevel < 0 ||
                !skills.TryGetSkill(unit.UnitId, skill.LearningType, skill.SkillSlot, out var definition) ||
                definition is null || definition.SkillId != skill.SkillId)
                throw new InvalidDataException("Cannot freeze expedition learned skills.");
            skillLevels = checked(skillLevels + skill.SkillLevel);
        }
        if (releasePotential)
        {
            skillLevels = 0;
            for (var slot = 1; slot <= 3; slot++)
            {
                if (!skills.TryGetMaximumLevel(unit.UnitId, 0, slot, unit.UnitRank, unit.PromotionLevel, out var maximum))
                    throw new InvalidDataException("Missing potential skill cap.");
                skillLevels = checked(skillLevels + maximum);
            }
        }
        long mirrorStrength = 0;
        foreach (var item in gear)
        {
            var row = equipment.Build(item);
            var values = row["additional_parameters"]!.AsObject();
            // Native GetStrengthValue rounds each mirror's HP contribution separately in float32.
            mirrorStrength = checked(mirrorStrength + (long)MathF.Floor(Number(values,"max_hp") * 0.1f)
                + Number(values,"attack"));
            skillLevels = checked(skillLevels + row["skills"]!.AsArray().OfType<JsonObject>().Sum(s => Number(s,"skill_level")));
        }
        var basis = checked(stats.NetMaxHp / 10 + stats.NetAttack + mirrorStrength + 10 * skillLevels);
        // UnitDataHelper.getConquestUnitStrengthValue adds base*published rate/10000 for an effective attribute.
        // Reuse the live preload setting (currently 10000), rather than invent an original-server 20% rate.
        var bonus = attribute > 0 && master.UnitAttributes.Contains(attribute)
            ? checked(basis * OpenScreenGameSettingsProjectionPolicy.AttributeAdditionValue) /
                OpenScreenGameSettingsProjectionPolicy.AttributeAdditionRateDenominator : 0;
        return new(position, unit.UnitId, basis, bonus, checked(basis + bonus));
    }

    private static int Number(JsonObject obj, string key) => int.Parse(obj[key]!.ToString(), CultureInfo.InvariantCulture);
}

internal sealed record ExpeditionMemberStrength(int Position, int UnitId, long BaseStrength, long AttributeBonus, long Strength);
