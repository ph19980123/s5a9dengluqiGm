using DfoServer.GameWorld.Dungeons;
using PvfLib;
using static DfoServer.Testing.TestCheck;

namespace DfoServer.Testing;

// 遗忘之地实验室密码门(37066)与Boss密室门(37250)的ACT形状/边界回归；
// 不依赖PVF，只验证服务端冻结来源链所要求的固定token合同。
internal static class LostLandLabGateTests
{
    internal static void RunCore()
    {
        int before = Count;
        var strings = new List<string>();
        PvfToken Tag(string value) { strings.Add("[" + value + "]"); return new(3, strings.Count - 1); }
        PvfToken Text(string value) { strings.Add(value); return new(6, strings.Count - 1); }
        string Resolve(int id) => strings[id];

        PvfToken[] labDoor = [Tag("MOTION"),Tag("BASE ANI"),Text("../animation/GateAll_02.ani"),Tag("/MOTION"),
            Tag("TRIGGER"),Tag("WHICH"),Tag("PLAYER"),Tag("CHECKUP"),Tag("IS IN AREA"),Tag("POS"),new(0,0),new(0,0),new(0,0),
            Tag("RANGE"),new(0,40),new(0,40),new(0,0),Tag("COORDINATE"),Text("RELATIVE"),Tag("/IS IN AREA"),Tag("/CHECKUP"),
            Tag("DO BEHAVIOR"),Tag("ME"),new(0,0),Tag("/TRIGGER"),
            Tag("BEHAVIOR"),Tag("MOVE MAP"),new(0,1),new(0,2),new(0,1276),new(0,243),new(0,0),Tag("/MOVE MAP"),Tag("/BEHAVIOR"),
            Tag("TRIGGER"),Tag("CHECK TIME"),new(0,500),Tag("DUNGEON SYMBOL COMPARE"),Text("lab_door_close"),Tag("="),new(0,0),
            Tag("DO BEHAVIOR"),Tag("ME"),new(0,1),Tag("/TRIGGER"),
            Tag("BEHAVIOR"),Tag("TRIGGER"),new(0,0),Tag("ON"),Tag("/BEHAVIOR"),
            Tag("TRIGGER"),Tag("CHECK TIME"),new(0,500),Tag("DUNGEON SYMBOL COMPARE"),Text("lab_door_close"),Tag("="),new(0,1),
            Tag("DO BEHAVIOR"),Tag("ME"),new(0,2),Tag("/TRIGGER"),
            Tag("BEHAVIOR"),Tag("TRIGGER"),new(0,0),Tag("OFF"),Tag("/BEHAVIOR")];
        That(DungeonLostLandLabGate.LabDoorMove(labDoor, Resolve) == (new DungeonPoint(1, 2), 1276, 243) &&
            DungeonLostLandWarpRules.UnconditionalMove(labDoor, Resolve) is null,
            "消失的村庄密码门(66 token)保留lab_door_close开关，不能冒充34 token无条件传送");
        foreach (int at in new[] { 6,14,18,23,27,28,29,30,31,36,38,39,40,43,47,48,52,54,55,56,59,63,64 })
        {
            var invalid = labDoor.ToArray();
            invalid[at] = at switch
            {
                6 => Tag("MONSTER"), 18 => Text("ABSOLUTE"), 38 or 54 => Text("other_door"),
                39 or 55 => Tag("!="), 48 => Tag("OFF"), 64 => Tag("ON"),
                27 or 29 => new(0, -1), 28 => new(0, 256), 30 => new(0, 65536),
                _ => new(0, labDoor[at].Value + 1)
            };
            That(DungeonLostLandLabGate.LabDoorMove(invalid, Resolve) is null, "密码门ACT任意关键token或目标边界变化均拒绝");
        }
        foreach (var invalid in new[] { labDoor[..^1], labDoor.Concat(labDoor).ToArray(), labDoor.Append(new PvfToken(0, 1)).ToArray() })
            That(DungeonLostLandLabGate.LabDoorMove(invalid, Resolve) is null, "密码门ACT截断、重复或附加未知token仍拒绝");

        PvfToken[] labSecret = [Tag("MOTION"),Tag("BASE ANI"),Text("../animation/GateAll_02.ani"),
            Tag("SUB ANI"),Text("../Animation/arrow.ani"),new(0,0),new(0,1),Tag("/SUB ANI"),Tag("/MOTION"),
            Tag("TRIGGER"),Tag("WHICH"),Tag("PLAYER"),Tag("CHECKUP"),Tag("IS IN AREA"),Tag("POS"),new(0,0),new(0,0),new(0,0),
            Tag("RANGE"),new(0,40),new(0,40),new(0,0),Tag("COORDINATE"),Text("RELATIVE"),Tag("/IS IN AREA"),Tag("/CHECKUP"),
            Tag("DO BEHAVIOR"),Tag("ME"),new(0,0),Tag("/TRIGGER"),
            Tag("BEHAVIOR"),Tag("MOVE MAP"),new(0,0),new(0,2),new(0,416),new(0,276),new(0,0),Tag("/MOVE MAP"),Tag("/BEHAVIOR"),
            Tag("TRIGGER"),Tag("CHECK TIME"),new(0,100),Tag("WHICH"),Tag("MONSTER"),Tag("CHECKUP"),Tag("IS INDEX"),new(0,69660),Tag("/IS INDEX"),
            Tag("CHECKED NO"),Tag(">"),new(0,0),Tag("/CHECKUP"),Tag("DO BEHAVIOR"),Tag("ME"),new(0,1),Tag("/TRIGGER"),
            Tag("BEHAVIOR"),Tag("SET VISIBLITY"),new(0,0),Tag("TRIGGER"),new(0,0),Tag("OFF"),Tag("/BEHAVIOR"),
            Tag("TRIGGER"),Tag("CHECK TIME"),new(0,100),Tag("WHICH"),Tag("MONSTER"),Tag("CHECKUP"),Tag("IS INDEX"),new(0,69660),Tag("/IS INDEX"),
            Tag("CHECKED NO"),Tag("="),new(0,0),Tag("/CHECKUP"),Tag("DO BEHAVIOR"),Tag("ME"),new(0,2),Tag("/TRIGGER"),
            Tag("BEHAVIOR"),Tag("SET VISIBLITY"),new(0,1),Tag("TRIGGER"),new(0,0),Tag("ON"),Tag("/BEHAVIOR")];
        That(DungeonLostLandLabGate.LabSecretMove(labSecret, Resolve) == (new DungeonPoint(0, 2), 416, 276, 69660) &&
            DungeonLostLandWarpRules.UnconditionalMove(labSecret, Resolve) is null,
            "Boss密室门(87 token)保留[set visiblity]与69660死亡条件，不能当作无条件传送");
        foreach (int at in new[] { 5,6,19,32,33,34,35,36,43,46,49,57,58,60,61,70,73,81,82,84,85 })
        {
            var invalid = labSecret.ToArray();
            invalid[at] = at switch
            {
                43 => Tag("PLAYER"), 49 => Tag("="), 73 => Tag(">"),
                57 or 81 => Tag("SET VISIBILITY"), 61 => Tag("ON"), 85 => Tag("OFF"),
                32 or 34 => new(0, -1), 33 => new(0, 256), 35 => new(0, 65536),
                _ => new(0, labSecret[at].Value + 1)
            };
            That(DungeonLostLandLabGate.LabSecretMove(invalid, Resolve) is null, "Boss密室门ACT任一关键token、第二怪物ID或目标边界变化均拒绝");
        }
        foreach (var invalid in new[] { labSecret[..^1], labSecret.Concat(labSecret).ToArray(), labSecret.Append(new PvfToken(0, 1)).ToArray() })
            That(DungeonLostLandLabGate.LabSecretMove(invalid, Resolve) is null, "Boss密室门ACT截断、重复或附加未知token仍拒绝");
        Console.WriteLine($"LostLandLabGateTests: {Count - before} passed");
    }
}
