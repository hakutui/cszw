namespace LostFlag.Server.Application;

// Native 7.4.0 EquipmentUtility.GetPlusHp/GetPlusAttack (0x1f05684/0x1f05894).
// These are display/sort snapshots; the native battle still calculates its own stats.
internal static class NativeEquipmentParameterCalculator
{
    internal static (int MaxHp, int Attack) Calculate(
        EquipmentBattleMasterItem master, int rarity, int maximumLevel, int level)
    {
        float ratio = (float)(level - 1) / (maximumLevel - 1);
        float hpSpan = master.GrowthMaxHp - master.BasicMaxHp;
        float attackSpan = master.GrowthAttack - master.BasicAttack;
        // Gold mirrors use the native level-50 weighted 25,000 HP/attack budget
        // before potential release. Preserve float32 and operation order.
        if (rarity == 3 && level <= 50)
        {
            var weight = checked(master.GrowthMaxHp + 10 * master.GrowthAttack);
            float hpTarget = (float)master.GrowthMaxHp / weight;
            hpTarget *= 25000;
            float attackTarget = (float)(10 * master.GrowthAttack) / weight;
            attackTarget *= 25000;
            attackTarget /= 10;
            hpSpan = hpTarget - master.BasicMaxHp;
            attackSpan = attackTarget - master.BasicAttack;
            ratio = (float)(level - 1) / 49;
        }
        return (checked(master.BasicMaxHp + (int)MathF.Floor(hpSpan * ratio)),
            checked(master.BasicAttack + (int)MathF.Floor(attackSpan * ratio)));
    }
}
