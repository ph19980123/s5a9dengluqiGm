using System.Collections.Immutable;
using DfoServer.Game.Characters;
using DfoServer.Game.Guild;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.GameWorld.Characters;
using DfoServer.GameWorld.Items;
using static DfoServer.Testing.TestCheck;

namespace DfoServer;

// 公开资料四维补全：公会守护石+网吧特权来自本人收到的BUFF ID，快捷栏符咒来自Main 3–8首件有效实例。
internal static class PublicProfileStatBonusTests
{
    public static void RunCore()
    {
        int before = Count;
        var stats = new CharacterStats(1000, 2000, 300, 400, 500, 600, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var buffs = new VariousBuffCatalog(ImmutableDictionary<int, VariousBuffDefinition>.Empty
            .Add(1280, Buff(1280, 120))
            .Add(1249, Buff(1249, 100)), ImmutableDictionary<int, VariousBuffDefinition>.Empty);
        var effects = new Dictionary<int, ImmutableArray<CombatEffectRow>>
        {
            [9001] = [Row("physical attack", 5), Row("physical defense", 5), Row("magical attack", 5), Row("magical defense", 5)],
            [9002] = [Row("physical attack", 50), Row("physical defense", 50), Row("magical attack", 50), Row("magical defense", 50)],
            [400360005] = [Row("physical attack", 5), Row("physical defense", 5), Row("magical attack", 5), Row("magical defense", 5)]
        };
        var templates = new ItemCatalog(null!, new Dictionary<int, string>(), new Dictionary<int, string>(), 0);
        templates.PrefillTemplates(new Dictionary<int, ItemTemplate>
        {
            [9001] = Charm(9001), [9002] = Charm(9002), [400360005] = Charm(400360005)
        });
        var bonus = new PublicProfileStatBonus(buffs, id => effects.GetValueOrDefault(id));
        var charm = new InventoryItem(101, new(InventoryListType.Main, 8),
            InventoryRewardGrantService.Create(Charm(9001)));
        var declaredSix = new InventoryItem(103, new(InventoryListType.Main, 8),
            InventoryRewardGrantService.Create(Charm(400360005)));
        var second = new InventoryItem(102, new(InventoryListType.Main, 9),
            InventoryRewardGrantService.Create(Charm(9002)));
        var character = new Character(1, 0, "PublicStats", 0, new(1, 0, 1, 1), null)
        { Level = 95, Inventory = new([charm]) };

        var all = bonus.Apply(stats, character,
            [new((byte)3, 1280, 0), new((byte)5, 1249, 0)], 1249, 100, templates);
        That(all.PhysicalAttack == 300 + 2250 && all.PhysicalDefense == 400 + 2250 &&
            all.MagicalAttack == 500 + 2250 && all.MagicalDefense == 600 + 2250 &&
            all.MaxHp == 1000 && all.MaxMp == 2000 && all.MoveSpeed == 0,
            "公会守护石1280(120)+网吧1249(100)+首件快捷栏符咒(5)按同一BUFF ID和实例补四维2250定点");

        var noGuild = bonus.Apply(stats, character, [], 0, 100, templates);
        That(noGuild.PhysicalAttack == 350 && noGuild.MagicalDefense == 650,
            "无公会/网吧身份时只补快捷栏装备，四维各+50定点");

        var displayed = bonus.Apply(stats, character with { Inventory = new([declaredSix]) }, [], 0, 100, templates);
        That(displayed.PhysicalAttack == 360 && displayed.PhysicalDefense == 460 &&
            displayed.MagicalAttack == 560 && displayed.MagicalDefense == 660,
            "400360005按客户端tooltip显示值+6补四维（临时来源，待品级参与处替换）");

        var duplicate = bonus.Apply(stats, character, [new((byte)3, 1280, 0), new((byte)3, 1280, 0)], 0, 100, templates);
        That(duplicate.PhysicalAttack == 300 + 1200 + 50, "同一BUFF重复出现只计一次，不叠两份公会属性");

        var lowLevel = bonus.Apply(stats with { }, character with { Level = 4 }, [], 0, 100, templates);
        That(lowLevel == stats, "低于5级不授予快捷栏装备属性");

        var expired = bonus.Apply(stats, character with
        {
            Inventory = new([charm with { Core = charm.Core with { ExpireTime = 99 } }])
        }, [], 0, 100, templates);
        That(expired == stats, "已过期快捷栏实例不补属性");

        var otherSlot = bonus.Apply(stats, character with { Inventory = new([second]) }, [], 0, 100, templates);
        That(otherSlot == stats, "快捷栏以外的实例不参与公开属性");

        Console.WriteLine($"PublicProfileStatBonusTests: {Count - before} passed");
    }

    static VariousBuffDefinition Buff(int id, int amount) => new(id, "fixture",
        [new("physical_attack", [amount, 0], VariousBuffExecutor.NativeClient),
         new("physical_defence", [amount, 0], VariousBuffExecutor.NativeClient),
         new("magical_attack", [amount, 0], VariousBuffExecutor.NativeClient),
         new("magical_defence", [amount, 0], VariousBuffExecutor.NativeClient)],
        "expire_time", [0, 0], VariousBuffDungeonScope.All, []);

    static CombatEffectRow Row(string stat, double value) => new(stat, "+", "", value);

    static ItemTemplate Charm(int id) =>
        new(id, ItemKind.Equipment, 31, 5, 0, 1, 1, 2, 20, "[trade]", ushort.MaxValue, 0, "fixture")
        { QuickSlotEquipment = new(false) };
}
