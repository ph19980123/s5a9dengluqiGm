using DfoServer.Infrastructure;
using DfoServer.Testing;

namespace DfoServer;

// 外观写入（含 removeAvatarIds 可逆移除）的入参语义自测：只覆盖与库存/名册无关的格式与模式规则，
// 真正写库的可逆性在验收里用管理会话打真实角色验证（见交付报告）。
internal static class AppearanceAvatarTests
{
    internal static void RunCore()
    {
        int checks = TestCheck.Count;
        GmAppearanceChange Change(string mode, int[]? avatar = null, int[]? remove = null) =>
            new("100000", "TestHero", 1, 0, mode, [], avatar ?? [], true, remove);

        TestCheck.That(GmAppearanceManagement.InvalidChange(Change("avatar", remove: [39800])) is null,
            "mode=avatar + removeAvatarIds 通过校验（先移除后添加）");
        TestCheck.That(GmAppearanceManagement.InvalidChange(Change("avatar", avatar: [40600], remove: [39800])) is null,
            "同一请求里既移除又添加也合法");
        TestCheck.That(GmAppearanceManagement.InvalidChange(Change("avatar-remove", avatar: [39800])) is null,
            "老口径 mode=avatar-remove 仍接受 AvatarIds");
        TestCheck.That(GmAppearanceManagement.InvalidChange(Change("avatar", remove: [0])) == "要移除的装扮编号无效",
            "移除编号必须为正整数");
        TestCheck.That(GmAppearanceManagement.InvalidChange(Change("avatar", remove: [39800, 39800])) == "要移除的装扮编号无效",
            "移除编号不允许重复");
        TestCheck.That(GmAppearanceManagement.InvalidChange(Change("job", remove: [39800])) == "removeAvatarIds 只能在 mode=avatar 或 avatar-remove 时使用",
            "别的模式带 removeAvatarIds 直接拒绝（不静默忽略）");
        TestCheck.That(GmAppearanceManagement.InvalidChange(Change("avatar-remove", avatar: [])) is null,
            "空移除集合是幂等的合法请求（removed=0）");
        TestCheck.That(GmAppearanceManagement.ValidMode("avatar") && !GmAppearanceManagement.ValidMode("avatar-delete"),
            "模式白名单只放行既有取值");
        TestCheck.That(GmAppearanceManagement.DropIds(Change("avatar-remove", avatar: [39800], remove: [40600])).SequenceEqual([39800, 40600]),
            "avatar-remove 同时认 AvatarIds 与 removeAvatarIds（并集，不再静默丢一半）");
        TestCheck.That(GmAppearanceManagement.DropIds(Change("avatar", avatar: [40600], remove: [39800, 42700])).SequenceEqual([39800, 42700]),
            "avatar 只移除 removeAvatarIds，AvatarIds 仍表示要添加");
        TestCheck.That(GmAppearanceManagement.DropIds(Change("job", avatar: [40600])).Length == 0,
            "非外观模式不产生移除集合");

        Console.WriteLine($"PASS {TestCheck.Count - checks} appearance avatar assertions: removeAvatarIds 语义 / 幂等 / 模式白名单");
    }
}
