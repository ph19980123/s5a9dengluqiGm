using System.Collections.Frozen;
using System.Collections.Immutable;
using DfoServer.Game.Guild;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;

namespace DfoServer.Game.Characters;

// 本人面板的三类永久加成由客户端本地派生：公会/网吧是服务端只发ID的原生BUFF，快捷栏符咒是
// Main 3–8 的真实实例。查看他人时 subtype3 只带 89B 基础值和穿戴表，查看者没有这些本地来源，
// 因此公开资料必须按服务端已发给本人的同一份BUFF ID与同一件快捷栏实例，把四维补进89B。
// 这里只补四基础属性（89B offset8..15），不把装备/技能的其他派生总额重复写回。
internal sealed class PublicProfileStatBonus(VariousBuffCatalog buffs,
    Func<int, ImmutableArray<CombatEffectRow>> itemEffects)
{
    const int FixedPoint = 10;

    // 返回自然单位增量（力量/体力/智力/精神），由调用方乘10写入89B。
    internal (int Strength, int Vitality, int Intelligence, int Spirit) BuffTotals(
        ImmutableArray<GuildBenefit> guildBenefits, uint pcRoomBuffId, long now)
    {
        var totals = (Strength: 0, Vitality: 0, Intelligence: 0, Spirit: 0);
        var seen = new HashSet<uint>();
        foreach (var benefit in guildBenefits)
            if (benefit.Active(now) && seen.Add(benefit.Value))
                AddBuff(benefit.Value, ref totals);
        // 网吧特权与公会是两个独立来源；只在本人会话确实持有网吧BUFF时补。
        if (pcRoomBuffId != 0 && seen.Add(pcRoomBuffId))
            AddBuff(pcRoomBuffId, ref totals);
        return totals;
    }

    void AddBuff(uint id, ref (int Strength, int Vitality, int Intelligence, int Spirit) totals)
    {
        if (id > int.MaxValue || !buffs.Definitions.TryGetValue((int)id, out var definition)) return;
        foreach (var effect in definition.Effects)
        {
            if (StatIndex(effect.Name) is not { } index || effect.Parameters.IsDefaultOrEmpty) continue;
            int amount = effect.Parameters[0];
            if (amount <= 0) continue;
            Add(ref totals, index, amount);
        }
    }

    (int Strength, int Vitality, int Intelligence, int Spirit) QuickSlotTotals(Character character, ItemCatalog items,
        long now)
    {
        var totals = (Strength: 0, Vitality: 0, Intelligence: 0, Spirit: 0);
        if (character.Level < 5) return totals;
        // 客户端按槽序只认首件有效快捷栏装备；符咒/纹章以外的普通材料不参与。
        var slot = character.Inventory.Items
            .Where(item => QuickSlotEquipmentRules.IsQuickSlot(item.Position) && item.Core.Kind == ItemKind.Equipment)
            .OrderBy(item => item.Position.Index)
            .FirstOrDefault(item => items.TryGet(item.Core.ItemId, out var template) &&
                template.Kind == item.Core.Kind && template.IsQuickSlotEquipment &&
                QuickSlotEquipmentRules.IsActive(item, template, now));
        if (slot is null) return totals;
        // 官方语义：快捷栏装备的四维按装备脚本声明值计算（PVF 是唯一依据），
        // 不做任何硬编码覆盖（此前为对齐客户端 tooltip 的 +6 曾临时覆盖，2026-11-24 移除）。
        foreach (var row in itemEffects(slot.Core.ItemId))
        {
            if (row.Mode != "+" || StatIndex(row.Stat) is not { } index) continue;
            Add(ref totals, index, (int)Math.Round(row.Value, MidpointRounding.AwayFromZero));
        }
        return totals;
    }

    public CharacterStats Apply(CharacterStats basis, Character character, ImmutableArray<GuildBenefit> guildBenefits,
        uint pcRoomBuffId, long now, ItemCatalog? items)
    {
        var buffsTotal = BuffTotals(guildBenefits, pcRoomBuffId, now);
        (int Strength, int Vitality, int Intelligence, int Spirit) slotTotal = default;
        if (items is not null) slotTotal = QuickSlotTotals(character, items, now);
        return basis with
        {
            PhysicalAttack = checked((short)(basis.PhysicalAttack + (buffsTotal.Strength + slotTotal.Strength) * FixedPoint)),
            PhysicalDefense = checked((short)(basis.PhysicalDefense + (buffsTotal.Vitality + slotTotal.Vitality) * FixedPoint)),
            MagicalAttack = checked((short)(basis.MagicalAttack + (buffsTotal.Intelligence + slotTotal.Intelligence) * FixedPoint)),
            MagicalDefense = checked((short)(basis.MagicalDefense + (buffsTotal.Spirit + slotTotal.Spirit) * FixedPoint))
        };
    }

    static void Add(ref (int Strength, int Vitality, int Intelligence, int Spirit) totals, int index, int amount)
    {
        switch (index)
        {
            case 0: totals.Strength = checked(totals.Strength + amount); break;
            case 1: totals.Vitality = checked(totals.Vitality + amount); break;
            case 2: totals.Intelligence = checked(totals.Intelligence + amount); break;
            case 3: totals.Spirit = checked(totals.Spirit + amount); break;
        }
    }

    // BUFF效果名用下划线（physical_defence），装备脚本词条用空格与美式拼写（physical defense）。
    static int? StatIndex(string name)
    {
        string normalized = name.Replace('_', ' ').Replace("defence", "defense", StringComparison.Ordinal);
        return normalized switch
        {
            "physical attack" => 0,
            "physical defense" => 1,
            "magical attack" => 2,
            "magical defense" => 3,
            _ => null
        };
    }
}
