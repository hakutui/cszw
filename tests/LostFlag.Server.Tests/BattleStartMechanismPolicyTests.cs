using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class BattleStartMechanismPolicyTests
{
    internal static BattleDeckPositionSnapshot Unit(int id, int skill, int level) => new(1, id)
    {
        UnitState = new(id, 1, 0, 0, 5, 3)
        { SkillOverrides = [new(0, 2, skill, level)] }
    };
}
