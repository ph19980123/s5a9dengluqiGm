using System.Globalization;
using System.Text.RegularExpressions;
using DfoServer.Network.Management.ImagePack;

namespace DfoServer.Network.Management.Avatar;

internal sealed record AvatarWorn(int Slot, int ItemId, int ClearAvatarId);
internal sealed record AvatarLookInput(string Name, byte Job, byte GrowType, IReadOnlyList<AvatarWorn> Equipment, int WeaponSkin);

// 一层：来源部位与物品、PVF 层名与 z 序、解析出的 IMG 路径；Drawn=false 时 Note 写原因（资源缺失、层名无法解析等）。
// X/Y 是该层在最终 PNG 里的像素坐标（已含裁剪与 scale 放大），便于前端/排查核对图层位置。
internal sealed record AvatarLayer(int Slot, int ItemId, string Source, string Layer, int Z, string Img, int Frame, bool Drawn, string Note, int Palette = 0, int X = 0, int Y = 0);
internal sealed record AvatarPortrait(byte[]? Png, int Width, int Height, int Frame, string JobTag, IReadOnlyList<AvatarLayer> Layers, IReadOnlyList<string> Notes);

internal interface IAvatarImages
{
    bool TryReadFrame(string imgPath, int frame, int palette, out ImgFrame? result);
    // v6 调色板个数（v4 为 1，v2 为 0）；读不到 IMG 返回 -1。
    int PaletteCount(string imgPath);
}

// 纸娃娃合成（只读、不改库）。全部规则来自 PVF 与客户端 ImagePacks2：
// - 职业：character/character.lst 的职业编号 → .chr；[job] 是装扮脚本 [animation job] 的匹配值，[body image path] 给出皮肤路径与文件前缀，
//   [waiting motion] 第一项（站立动画）.ani 的第一帧 [IMAGE] 编号即合成帧。
// - 装扮：[animation job] 块内 [variation] a b，[layer variation] z `部位_后缀` → <皮肤目录的 Avatar 层>/<部位>/<前缀><部位><编号><后缀>.img。
//   编号先取 a×100+b（至少 4 位）；该文件不存在且 b>0 时取 a×100 号文件的第 b 个调色板（v6）。
//   武器层 `[职业前缀_]核心后缀` → <Weapon 层>/<核心>/[前缀]<核心><编号><后缀>.img；无职业前缀时先试不带前缀、再试皮肤前缀（鬼剑 sswd0000c、魔法师 mg_rod0000c）。
// - 默认外观：character/characteretc/<chr 名>.etc 的 defaultEquipment（两种写法）；按各物品自己的 [equipment type] 归位，空位才用默认。
// - 克隆装扮 ClearAvatarId>0 时画克隆外观；武器优先级：武器幻化 > 武器装扮(10) > 武器(12) > 默认武器。
// 已知缺口见 Docs/开发/GM.md：皮肤层 z 序未从资源证明，暂按 BodyZ；帽子遮发等隐藏规则、觉醒默认外观、v5 IMG 未处理。
// - 输出裁剪到非透明范围后按 scale（1–4，默认 2）最近邻放大：像素图放大只能取整倍，避免前端再拉糊。
internal sealed class AvatarPortraitBuilder(Func<string, string?> readText, Func<int, string?> equipmentPath, IAvatarImages images, Action<string>? log = null, int scale = 2)
{
    internal const int BodyZ = 1000;
    const int Padding = 4;
    static readonly Regex Token = new(@"`(?<s>[^`]*)`|\[(?<t>[^\]\r\n]+)\]|(?<n>-?\d+)", RegexOptions.Compiled);
    static readonly string[] SlotTags =
        ["hat avatar", "hair avatar", "face avatar", "coat avatar", "pants avatar", "shoes avatar", "breast avatar", "waist avatar", "skin avatar", "aurora avatar", "weapon avatar"];

    internal readonly record struct Tok(char Kind, string Text, int Number);
    internal sealed record JobProfile(string ChrPath, string JobTag, string BodyPath, string AvatarDir, string WeaponDir, string Prefix, int Frame, IReadOnlyList<int> Defaults);
    internal sealed record ItemLook(int Slot, string Tag, int Major, int Minor, IReadOnlyList<(int Z, string Layer)> Layers, bool HasJob)
    {
        public int Number => Major * 100 + Minor;
        // 光环兜底：图层来自该物品的第一段非本职业 [animation job] 块（PVF 里光环常常只有一段通用块）。
        public bool GenericBlock { get; init; }

        // [aurora graphic effects] 里的 (开关, .ani 路径)：光环不是 [animation job] 图层，而是一组动画文件。
        public System.Collections.Generic.IReadOnlyList<(int Flag, string Path)> Aura { get; init; } = [];
    }

    internal static List<Tok> Tokenize(string text)
    {
        var tokens = new List<Tok>();
        foreach (Match match in Token.Matches(text))
        {
            if (match.Groups["s"].Success) tokens.Add(new('s', match.Groups["s"].Value.Trim(), 0));
            else if (match.Groups["t"].Success) tokens.Add(new('t', match.Groups["t"].Value.Trim().ToLowerInvariant(), 0));
            else if (int.TryParse(match.Groups["n"].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number)) tokens.Add(new('n', match.Value, number));
        }
        return tokens;
    }

    string? Read(string path)
    {
        try { return readText(path); }
        catch (Exception ex) when (ex is FileNotFoundException or KeyNotFoundException or InvalidDataException or IOException) { return null; }
    }

    public JobProfile? Profile(byte job, List<string> notes)
    {
        string? list = Read("character/character.lst");
        if (list is null) { notes.Add("PVF 缺少 character/character.lst"); return null; }
        string? chr = null;
        var tokens = Tokenize(list);
        for (int i = 0; i + 1 < tokens.Count; i++)
            if (tokens[i].Kind == 'n' && tokens[i].Number == job && tokens[i + 1].Kind == 's') { chr = "character/" + tokens[i + 1].Text.Replace('\\', '/').ToLowerInvariant(); break; }
        if (chr is null) { notes.Add("character.lst 没有职业 " + job); return null; }
        string? text = Read(chr);
        if (text is null) { notes.Add("PVF 缺少 " + chr); return null; }
        var chrTokens = Tokenize(text);
        string? jobTag = After(chrTokens, "job"), body = After(chrTokens, "body image path"), motion = After(chrTokens, "waiting motion");
        if (jobTag is null || body is null) { notes.Add(chr + " 缺少 [job] 或 [body image path]"); return null; }
        body = body.Replace('\\', '/');
        int skin = body.IndexOf("/skin/", StringComparison.OrdinalIgnoreCase);
        string file = body[(body.LastIndexOf('/') + 1)..];
        int bodyAt = file.IndexOf("body", StringComparison.OrdinalIgnoreCase);
        if (skin < 0 || bodyAt < 0 || !body.Contains("%04d", StringComparison.Ordinal)) { notes.Add(chr + " 的皮肤路径不是 …/skin/<前缀>body%04d.img：" + body); return null; }
        string avatarDir = body[..(skin + 1)];
        int avatarAt = avatarDir.LastIndexOf("/avatar/", StringComparison.OrdinalIgnoreCase);
        string weaponDir = avatarAt >= 0 ? avatarDir[..avatarAt] + "/Weapon/" : "";
        string chrDir = chr[..(chr.LastIndexOf('/') + 1)];
        int frame = 0;
        if (motion is not null && Read(chrDir + motion.Replace('\\', '/').ToLowerInvariant()) is { } ani)
        {
            var aniTokens = Tokenize(ani);
            int image = aniTokens.FindIndex(t => t is { Kind: 't', Text: "image" });
            if (image >= 0 && image + 2 < aniTokens.Count && aniTokens[image + 2].Kind == 'n') frame = aniTokens[image + 2].Number;
            else notes.Add("站立动画没有 [IMAGE]，使用第 0 帧");
        }
        else notes.Add("找不到站立动画，使用第 0 帧");
        string chrName = Path.GetFileNameWithoutExtension(chr);
        var defaults = new List<int>();
        if (Read("character/characteretc/" + chrName + ".etc") is { } etc) defaults.AddRange(DefaultEquipment(Tokenize(etc)));
        else notes.Add("PVF 没有 character/characteretc/" + chrName + ".etc，无默认外观（空部位不画）");
        return new(chr, jobTag, body, avatarDir, weaponDir, file[..bodyAt], frame, defaults);
    }

    static string? After(List<Tok> tokens, string tag)
    {
        int at = tokens.FindIndex(t => t.Kind == 't' && t.Text == tag);
        return at >= 0 && at + 1 < tokens.Count && tokens[at + 1].Kind == 's' ? tokens[at + 1].Text : null;
    }

    // [equipment index] `defaultEquipment` v0 v1 … 按位置；[key value index] `defaultEquipment` 首值后接 (下标, 值) 对。
    // 两种写法只取正编号，具体部位由物品自己的 [equipment type] 决定，不依赖下标含义。
    internal static IEnumerable<int> DefaultEquipment(List<Tok> tokens)
    {
        for (int i = 0; i + 1 < tokens.Count; i++)
        {
            if (tokens[i].Kind != 't' || tokens[i].Text is not ("equipment index" or "key value index") ||
                tokens[i + 1] is not { Kind: 's', Text: "defaultEquipment" }) continue;
            bool pairs = tokens[i].Text == "key value index";
            var numbers = tokens.Skip(i + 2).TakeWhile(t => t.Kind == 'n').Select(t => t.Number).ToList();
            var values = pairs ? numbers.Skip(1).Where((_, k) => k % 2 == 1) : numbers;
            return values.Where(v => v > 0).ToList();
        }
        return [];
    }

    // 读装扮/武器脚本：[equipment type] 与本职业 [animation job] 块（import script 子脚本未声明时沿父脚本找）。
    internal ItemLook? Look(int itemId, string jobTag)
    {
        string? path = equipmentPath(itemId);
        for (int depth = 0; path is not null && depth < 4; depth++)
        {
            string? text = Read(path);
            if (text is null) return null;
            var tokens = Tokenize(text);
            if (!tokens.Any(t => t is { Kind: 't', Text: "animation job" }))
            {
                string? parent = After(tokens, "import script");
                path = parent is null ? null : "equipment/" + parent.Replace('\\', '/').ToLowerInvariant();
                if (path is null) return WithAuraFallback(ParseLook(tokens, jobTag), tokens, jobTag);
                continue;
            }
            return WithAuraFallback(ParseLook(tokens, jobTag), tokens, jobTag);
        }
        return null;
    }

    // 光环类装扮（aurora/aura）在 PVF 里通常只有一段与职业无关的 [animation job] 块（或职业名不是本职业），
    // 按职业名匹配会得到 0 层、试穿看起来完全没反应。这里只对光环标签做兜底：按块顺序找第一段有图层的块，
    // 打上 GenericBlock 标记供上层写说明；其它部位仍严格按职业名匹配。
    internal static bool IsAuraTag(string tag) => tag.StartsWith("aurora", StringComparison.Ordinal) || tag.StartsWith("aura ", StringComparison.Ordinal);

    static ItemLook WithAuraFallback(ItemLook look, List<Tok> tokens, string jobTag)
    {
        if (look.HasJob || look.Layers.Count > 0 || !IsAuraTag(look.Tag)) return look;
        int blocks = tokens.Count(t => t is { Kind: 't', Text: "animation job" });
        for (int block = 0; block < blocks; block++)
        {
            var alt = ParseLook(tokens, jobTag, block);
            if (alt.Layers.Count > 0) return alt with { GenericBlock = true };
        }
        return look;
    }

    internal static ItemLook ParseLook(List<Tok> tokens, string jobTag, int block = -1)
    {
        string tag = (After(tokens, "equipment type") ?? "").Trim('[', ']').ToLowerInvariant();
        int slot = tag == "weapon" ? 12 : Array.IndexOf(SlotTags, tag);
        if (tag is "aura skin avatar" or "aurora illusion avatar" or "aurora skin avatar" or "aurora change avatar" or "aurora avatar") slot = 11;
        var layers = new List<(int, string)>();
        int major = 0, minor = 0;
        bool inJob = false, hasJob = false;
        int seen = 0;
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind != 't') continue;
            if (token.Text == "animation job")
            {
                bool matches = i + 1 < tokens.Count && tokens[i + 1].Kind == 's' && string.Equals(tokens[i + 1].Text, jobTag, StringComparison.OrdinalIgnoreCase);
                // block >= 0：按块序号取（光环兜底），否则按职业名匹配。
                inJob = block >= 0 ? seen == block : matches;
                seen++;
                hasJob |= inJob;
                continue;
            }
            if (!inJob) continue;
            if (token.Text == "variation")
            {
                major = i + 1 < tokens.Count && tokens[i + 1].Kind == 'n' ? tokens[i + 1].Number : 0;
                minor = i + 2 < tokens.Count && tokens[i + 2].Kind == 'n' ? tokens[i + 2].Number : 0;
            }
            else if (token.Text == "layer variation" && i + 2 < tokens.Count && tokens[i + 1].Kind == 'n' && tokens[i + 2].Kind == 's')
                layers.Add((tokens[i + 1].Number, tokens[i + 2].Text));
        }
        // 光环：脚本里没有 [animation job]，只有 [aurora graphic effects] 的 (开关, .ani) 序列。
        // 不依赖标签文本是否被分词成整词——凡是 .ani 引用都收，前一个 token 是数字就拿它当开关（1=前景/0=背景）。
        var aura = new List<(int Flag, string Path)>();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind != 's' || !tokens[i].Text.EndsWith(".ani", StringComparison.OrdinalIgnoreCase)) continue;
            int flag = i > 0 && tokens[i - 1].Kind == 'n' ? tokens[i - 1].Number : 1;
            aura.Add((flag, tokens[i].Text.Replace('\\', '/').ToLowerInvariant()));
        }

        return new(slot, tag, major, minor, layers, hasJob) { Aura = aura };
    }

    // 层名 → 候选 IMG 路径（按顺序取第一个存在的）。装扮 `部位_后缀`；武器 `[职业前缀_]核心+单字母后缀`
    // （有职业前缀时换成皮肤文件前缀，如 at_sswda → sg_sswd0000a；没有时先不带前缀，再带皮肤前缀）。层名不合规则返回空。
    internal static IReadOnlyList<string> ImgCandidates(JobProfile profile, bool weapon, string layer, int number)
    {
        string digits = number.ToString("D4", CultureInfo.InvariantCulture);
        if (!weapon)
        {
            int cut = layer.LastIndexOf('_');
            if (cut <= 0 || cut == layer.Length - 1) return [];
            string part = layer[..cut], suffix = layer[(cut + 1)..];
            return [profile.AvatarDir + part + "/" + profile.Prefix + part + digits + suffix + ".img"];
        }
        if (profile.WeaponDir.Length == 0) return [];
        int prefixCut = layer.IndexOf('_');
        string rest = prefixCut >= 0 ? layer[(prefixCut + 1)..] : layer;
        if (rest.Length < 2 || rest.Contains('_')) return [];
        string core = rest[..^1], dir = profile.WeaponDir + core + "/", tail = core + digits + rest[^1] + ".img";
        return prefixCut >= 0 ? [dir + profile.Prefix + tail] : [dir + tail, dir + profile.Prefix + tail];
    }

    // 先找 a×100+b 号文件（调色板 0）；没有且 b>0 时找 a×100 号文件、调色板 b（须是调色板数大于 b 的 v6）。
    internal (string Img, int Palette)? Resolve(JobProfile profile, bool weapon, string layer, ItemLook look)
    {
        foreach (string img in ImgCandidates(profile, weapon, layer, look.Number))
            if (images.PaletteCount(img) >= 0) return (img, 0);
        if (look.Minor > 0)
            foreach (string img in ImgCandidates(profile, weapon, layer, look.Major * 100))
                if (images.PaletteCount(img) > look.Minor) return (img, look.Minor);
        return null;
    }

    // 光环动画：读 .ani 里第一个 [IMAGE] 条目（IMG 路径 + 帧号 + 调色板）。光环不是装扮图层，走这条渲染。
    (string Img, int Frame, int Palette)? AuraImage(string aniPath)
    {
        if (Read(aniPath) is not { } text) return null;
        var tokens = Tokenize(text);
        int at = tokens.FindIndex(t => t is { Kind: 't', Text: "image" });
        if (at < 0 || at + 2 >= tokens.Count) return null;
        if (tokens[at + 1].Kind != 's' || tokens[at + 2].Kind != 'n') return null;
        int palette = at + 3 < tokens.Count && tokens[at + 3].Kind == 'n' ? tokens[at + 3].Number : 0;
        return (tokens[at + 1].Text.Replace('\\', '/').ToLowerInvariant(), tokens[at + 2].Number, palette);
    }

    public AvatarPortrait Build(AvatarLookInput input, IReadOnlyList<int> tryOn)
    {
        var notes = new List<string>();
        var layers = new List<AvatarLayer>();
        var profile = Profile(input.Job, notes);
        if (profile is null) return new(null, 0, 0, 0, "", layers, notes);

        // 每个部位最终画哪件：实穿（克隆取外观编号）→ 试穿覆盖 → 默认补空位。
        var chosen = new Dictionary<int, (int Id, string Source)>();
        var looks = new Dictionary<int, ItemLook?>();
        ItemLook? LookOf(int id) => looks.TryGetValue(id, out var look) ? look : looks[id] = Look(id, profile.JobTag);
        // 试穿里带光环时，光环位（9/11）以试穿为准：不叠加实穿/默认的光环层（替换语义）。
        bool auraTryOn = tryOn.Any(id => LookOf(id) is { } aura && IsAuraTag(aura.Tag));
        foreach (var worn in input.Equipment)
        {
            if (worn.Slot is < 0 or > 12 || worn.ItemId <= 0) continue;
            if (auraTryOn && worn.Slot is 9 or 11) continue;
            chosen[worn.Slot] = worn.ClearAvatarId > 0 ? (worn.ClearAvatarId, "clone") : (worn.ItemId, "worn");
        }
        foreach (int id in tryOn)
        {
            var look = LookOf(id);
            if (look is null || look.Slot is < 0 or > 12) { notes.Add("试穿 " + id + " 不是可显示的装扮或武器，已忽略"); continue; }
            if (!look.HasJob && !look.GenericBlock) notes.Add("试穿 " + id + " 没有 " + profile.JobTag + " 的外观块");
            if (look.GenericBlock) notes.Add("试穿 " + id + " 没有 " + profile.JobTag + " 专属外观块，按该物品的通用块绘制");
            chosen[look.Slot] = (id, "try-on");
        }
        // 武器：幻化 > 武器装扮 > 武器 > 默认。
        (int Id, string Source)? weapon = null;
        if (tryOn.Any(id => LookOf(id)?.Slot is 10 or 12)) weapon = chosen.TryGetValue(10, out var tw) && tw.Source == "try-on" ? tw : chosen[12];
        else if (input.WeaponSkin > 0 && LookOf(input.WeaponSkin) is { Slot: 12 }) weapon = (input.WeaponSkin, "weapon-skin");
        else if (chosen.TryGetValue(10, out var avatarWeapon)) weapon = avatarWeapon;
        else if (chosen.TryGetValue(12, out var realWeapon)) weapon = realWeapon;
        chosen.Remove(10);
        chosen.Remove(12);
        foreach (int id in profile.Defaults)
        {
            var look = LookOf(id);
            if (look is null) { notes.Add("默认外观 " + id + " 在 PVF 中不存在"); continue; }
            if (look.Slot == 12 || look.Slot == 10) { weapon ??= (id, "default"); continue; }
            if (look.Slot >= 0 && !chosen.ContainsKey(look.Slot)) chosen[look.Slot] = (id, "default");
        }
        if (weapon is { } w) chosen[12] = w;

        // 皮肤：皮肤装扮的 [variation] 决定 body 编号；没有皮肤时按 0 号（资源中的默认 body0000）。
        int bodyNumber = 0;
        ItemLook? skinLook = chosen.TryGetValue(8, out var skin) ? LookOf(skin.Id) : null;
        if (skinLook is { HasJob: true }) bodyNumber = skinLook.Number;
        else { skinLook = null; notes.Add("没有可用皮肤装扮，按 body0000 绘制"); }
        var draws = new List<(int Z, int Order, ImgFrame Frame, bool Aura, int Layer)>();
        // 每层在「未裁剪画布」里的左上角；裁剪/放大后换算成最终 PNG 坐标写回 layers。
        var placed = new Dictionary<int, (int X, int Y)>();
        void Add(int slot, int id, string source, string layer, int z, IReadOnlyList<string> candidates, (string Img, int Palette)? found)
        {
            if (candidates.Count == 0)
            {
                layers.Add(new(slot, id, source, layer, z, "", profile.Frame, false, "层名无法按命名规则解析"));
                log?.Invoke($"纸娃娃：物品 {id} 层 {layer} 无法解析");
                return;
            }
            if (found is { } hit && images.TryReadFrame(hit.Img, profile.Frame, hit.Palette, out var frame) && frame is not null)
            {
                draws.Add((z, draws.Count, frame, false, layers.Count));
                placed[layers.Count] = (frame.KeyX, frame.KeyY);
                layers.Add(new(slot, id, source, layer, z, hit.Img, profile.Frame, true, hit.Palette == 0 ? "" : "按调色板 " + hit.Palette + " 取色", hit.Palette));
                return;
            }
            string img = found?.Img ?? candidates[0];
            string note = found is null ? "ImagePacks2 中没有该 IMG" : "IMG 没有第 " + profile.Frame + " 帧或无法解码";
            layers.Add(new(slot, id, source, layer, z, img, profile.Frame, false, note, found?.Palette ?? 0));
            log?.Invoke($"纸娃娃：{note}：{img}（物品 {id} 层 {layer}）");
        }
        {
            string body = profile.BodyPath.Replace("%04d", bodyNumber.ToString("D4", CultureInfo.InvariantCulture), StringComparison.Ordinal);
            (string, int)? hit = images.PaletteCount(body) >= 0 ? (body, 0) : null;
            if (hit is null && skinLook is { Minor: > 0 })
            {
                string major = profile.BodyPath.Replace("%04d", (skinLook.Major * 100).ToString("D4", CultureInfo.InvariantCulture), StringComparison.Ordinal);
                if (images.PaletteCount(major) > skinLook.Minor) hit = (major, skinLook.Minor);
            }
            Add(8, chosen.TryGetValue(8, out var s8) ? s8.Id : 0, chosen.ContainsKey(8) ? s8.Source : "body", "body", BodyZ, [body], hit);
        }
        foreach (var (slot, (id, source)) in chosen.OrderBy(pair => pair.Key))
        {
            if (slot == 8) continue;
            var look = LookOf(id);
            if (look is null) { notes.Add($"部位 {slot} 物品 {id} 在 PVF 中不存在"); continue; }
            // 光环不是图层型装扮：它在脚本里只有 [aurora graphic effects] 的 .ani 粒子，交给下面的光环段画，
            // 也就不能按「没有 [job] 图层」判为不可显示。
            if (IsAuraTag(look.Tag)) continue;
            if (!look.HasJob && !look.GenericBlock) { notes.Add($"部位 {slot} 物品 {id} 没有 {profile.JobTag} 的图层"); continue; }
            if (look.Layers.Count == 0) { notes.Add($"部位 {slot} 物品 {id} 没有可画的图层"); continue; }
            foreach (var (z, layer) in look.Layers)
            {
                // 脸部：PVF 给的 z（实测 260）低于 body 层 z=1000，会被皮肤整块盖住、试穿看起来没反应。
                // 只对 2 号槽抬到 body 之上（BodyZ+1），不动其它部位的绘制顺序，也不改 body 的 z。
                int zOrder = slot == 2 ? Math.Max(z, BodyZ + 1) : z;
                Add(slot, id, source, layer, zOrder, ImgCandidates(profile, slot == 12, layer, look.Number), Resolve(profile, slot == 12, layer, look));
            }
        }
        // 光环：PVF 里是 [aurora graphic effects] 的 .ani 粒子（IMG v5/DDS 纹理），取前/后动画首帧，
        // 前层压在 body 之上、后层垫在 body 之下。实穿与试穿都走这里：chosen 里试穿已按 try-on 覆盖同部位。
        // 只影响该次请求的绘制，不改存档。
        foreach (var (slot, (id, source)) in chosen.OrderBy(pair => pair.Key))
        {
            if (slot is not (9 or 11)) continue;
            var look = LookOf(id);
            if (look is null || !IsAuraTag(look.Tag)) continue;
            if (look.Aura.Count == 0) { notes.Add("光环 " + id + " 的脚本里没有 [aurora graphic effects] 动画"); continue; }
            bool frontDone = false, backDone = false;
            foreach (var (flag, ani) in look.Aura)
            {
                if (ani.Contains("dodge", StringComparison.OrdinalIgnoreCase)) continue;
                bool front = flag != 0;
                if (front ? frontDone : backDone) continue;
                if (AuraImage(ani) is not { } hit) { notes.Add("光环 " + id + " 的动画里没有可用图层：" + ani); continue; }
                int zOrder = front ? BodyZ + 2 : BodyZ - 1;
                if (images.TryReadFrame(hit.Img, hit.Frame, hit.Palette, out var auraFrame) && auraFrame is not null)
                {
                    // 光环是独立一张大画布（样本 800×600）的粒子图，不能按它自己的 KeyX/KeyY 落位，
                    // 否则会把角色画布撑大、火焰跑到角落。这里先占位，等角色画布算出来后按「水平居中、底边对齐」摆放。
                    draws.Add((zOrder, draws.Count, auraFrame, true, layers.Count));
                    layers.Add(new(slot, id, source, "aura:" + ani, zOrder, hit.Img, hit.Frame, true, ""));
                    if (front) frontDone = true; else backDone = true;
                }
                else layers.Add(new(slot, id, source, "aura:" + ani, zOrder, hit.Img, hit.Frame, false, "ImagePacks2 中没有该 IMG 或无法解码"));
            }
        }
        if (draws.Count == 0) return new(null, 0, 0, profile.Frame, profile.JobTag, layers, notes);

        // 角色画布只由「角色本体 + 装扮/武器」的可视像素决定；光环是叠在角色身上的特效，不能改变画布尺寸。
        // 各层帧都带大片透明留白（还有 1×1@(500,0) 这类占位帧），必须按 alpha 实际范围算，否则画布会被撑到 316×349。
        var bounds = draws.Select(d => VisibleBounds(d.Frame)).ToArray();
        var visible = Enumerable.Range(0, draws.Count).Where(index => bounds[index].Width > 0).ToList();
        var bodyIndexes = visible.Where(index => !draws[index].Aura).ToList();
        if (bodyIndexes.Count == 0) bodyIndexes = visible;
        if (bodyIndexes.Count == 0) { notes.Add("合成后没有可见像素"); return new(null, 0, 0, profile.Frame, profile.JobTag, layers, notes); }
        int left = bodyIndexes.Min(index => draws[index].Frame.KeyX + bounds[index].X);
        int top = bodyIndexes.Min(index => draws[index].Frame.KeyY + bounds[index].Y);
        int right = bodyIndexes.Max(index => draws[index].Frame.KeyX + bounds[index].X + bounds[index].Width);
        int bottom = bodyIndexes.Max(index => draws[index].Frame.KeyY + bounds[index].Y + bounds[index].Height);
        int width = right - left + Padding * 2, height = bottom - top + Padding * 2;
        if (width <= 0 || height <= 0 || width > 2048 || height > 2048) { notes.Add("合成画布尺寸异常"); return new(null, 0, 0, profile.Frame, profile.JobTag, layers, notes); }

        // 光环落位：水平居中于角色画布、底边对齐脚底（ANI 里没有逐帧偏移可用）；超出画布的部分由 Blit 裁掉。
        foreach (var draw in draws.Where(d => d.Aura))
        {
            int x = left + (right - left - draw.Frame.Width) / 2;
            int y = bottom - draw.Frame.Height;
            placed[draw.Layer] = (x, y);
        }

        var canvas = new byte[width * height * 4];
        foreach (var draw in draws.OrderBy(d => d.Z).ThenBy(d => d.Order))
        {
            var (drawX, drawY) = placed.TryGetValue(draw.Layer, out var spot) ? spot : (draw.Frame.KeyX, draw.Frame.KeyY);
            NpkImageDecoder.Blit(canvas, width, height, draw.Frame.Rgba, draw.Frame.Width, draw.Frame.Height,
                drawX - left + Padding, drawY - top + Padding);
        }

        // 光环允许溢出角色内容范围，但画布尺寸必须只由角色决定：把内容框外的 padding 环清零，
        // 这样带不带光环，后面的 alpha 裁剪结果完全一致（150×230 / 300×460）。
        for (int row = 0; row < height; row++)
        {
            bool ring = row < Padding || row >= height - Padding;
            for (int col = 0; col < width; col++)
            {
                if (!ring && col >= Padding && col < width - Padding) continue;
                canvas[((row * width) + col) * 4 + 3] = 0;
            }
        }

        // 帧矩形带大片透明留白：再按非透明像素裁一圈，预览才不会缩在角落。
        (int trimLeft, int trimTop, int trimWidth, int trimHeight) = TrimAlpha(canvas, width, height);
        if (trimWidth <= 0 || trimHeight <= 0) { notes.Add("合成后没有可见像素"); return new(null, 0, 0, profile.Frame, profile.JobTag, layers, notes); }
        var tight = new byte[trimWidth * trimHeight * 4];
        for (int row = 0; row < trimHeight; row++)
            Buffer.BlockCopy(canvas, (((trimTop + row) * width) + trimLeft) * 4, tight, row * trimWidth * 4, trimWidth * 4);

        // 像素原图裁完只剩 ~75×115，直接给网页会糊：按整倍最近邻放大（默认 2×），前端不再用 CSS 硬拉。
        int factor = Math.Clamp(scale, 1, 4);
        if (factor > 1)
        {
            long scaledBytes = (long)trimWidth * factor * trimHeight * factor * 4;
            if (scaledBytes <= 64L * 1024 * 1024)
            {
                int upscaledWidth = trimWidth * factor, upscaledHeight = trimHeight * factor;
                var upscaled = new byte[upscaledWidth * upscaledHeight * 4];
                for (int row = 0; row < upscaledHeight; row++)
                {
                    int sourceRow = (row / factor) * trimWidth * 4;
                    int targetRow = row * upscaledWidth * 4;
                    for (int col = 0; col < upscaledWidth; col++)
                        Buffer.BlockCopy(tight, sourceRow + (col / factor) * 4, upscaled, targetRow + col * 4, 4);
                }
                tight = upscaled;
                trimWidth = upscaledWidth;
                trimHeight = upscaledHeight;
            }
            else notes.Add($"放大 {factor}× 后画面过大，按 1× 返回");
        }

        return new(PngEncoder.EncodeRgba(trimWidth, trimHeight, tight), trimWidth, trimHeight, profile.Frame, profile.JobTag, Placed(layers, placed, left, top, trimLeft, trimTop, factor), notes);
    }

    // 帧内非透明像素的范围（相对帧左上角）；全透明返回空矩形。占位帧（1×1@500,0 之类）靠它被排除出画布。
    static (int X, int Y, int Width, int Height) VisibleBounds(ImgFrame frame)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (int row = 0; row < frame.Height; row++)
        {
            int rowStart = row * frame.Width * 4;
            for (int col = 0; col < frame.Width; col++)
            {
                if (frame.Rgba[rowStart + col * 4 + 3] == 0) continue;
                if (col < minX) minX = col;
                if (col > maxX) maxX = col;
                if (row < minY) minY = row;
                if (row > maxY) maxY = row;
            }
        }
        if (maxX < 0) return (0, 0, 0, 0);
        return (minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    // 把「未裁剪画布坐标」换算成最终 PNG 坐标（扣掉画布原点与 alpha 裁剪，再乘放大倍数），仅供排查看位置。
    static IReadOnlyList<AvatarLayer> Placed(IReadOnlyList<AvatarLayer> layers, Dictionary<int, (int X, int Y)> placed,
        int left, int top, int trimLeft, int trimTop, int factor)
    {
        if (placed.Count == 0) return layers;
        var result = new List<AvatarLayer>(layers.Count);
        for (int index = 0; index < layers.Count; index++)
        {
            var layer = layers[index];
            if (!layer.Drawn || !placed.TryGetValue(index, out var spot)) { result.Add(layer); continue; }
            int x = (spot.X - left + Padding - trimLeft) * factor;
            int y = (spot.Y - top + Padding - trimTop) * factor;
            result.Add(layer with { X = x, Y = y });
        }
        return result;
    }

    // 画布内非透明像素的最小包围盒（含 2px 余量）；全透明时宽高为 0。
    static (int Left, int Top, int Width, int Height) TrimAlpha(byte[] pixels, int width, int height)
    {
        const int margin = 2;
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                if (pixels[row + (x * 4) + 3] == 0) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        if (maxX < 0 || maxY < 0) return (0, 0, 0, 0);
        int left2 = Math.Max(0, minX - margin), top2 = Math.Max(0, minY - margin);
        int right2 = Math.Min(width - 1, maxX + margin), bottom2 = Math.Min(height - 1, maxY + margin);
        return (left2, top2, right2 - left2 + 1, bottom2 - top2 + 1);
    }
}
