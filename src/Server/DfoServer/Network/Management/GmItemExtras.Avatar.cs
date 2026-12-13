using System.Text.RegularExpressions;
using DfoServer.Network.Management.Avatar;
using DfoServer.Network.Management.ImagePack;
using PvfLib;

namespace DfoServer.Network.Management;

// 纸娃娃：用同一份已加载 PVF 与客户端 ImagePacks2 合成站立帧 PNG。只读，试穿只替换内存中的部位。
internal sealed partial class GmItemExtras
{
    // 资源缺失、层名无法解析时的日志出口（服务进程内接 server.jsonl），也会随诊断 JSON 返回。
    public Action<string>? AvatarLog { get; init; }

    sealed class LibraryImages(ImagePackLibrary library) : IAvatarImages
    {
        public bool TryReadFrame(string imgPath, int frame, int palette, out ImgFrame? result)
        {
            bool ok = library.TryReadFrame(imgPath, frame, palette, out var read);
            result = read;
            return ok;
        }

        public int PaletteCount(string imgPath) => library.PaletteCount(imgPath);
    }

    string? ReadPvf(string path)
    {
        try { return pvf.ReadText(path); }
        catch (Exception ex) when (ex is FileNotFoundException or KeyNotFoundException or InvalidDataException) { return null; }
    }

    string? EquipmentScriptPath(int id) => paths.Value.TryGetValue(id, out var entry) && entry.Equipment ? "equipment/" + entry.Path : null;

    // ImagePacks2 不可用时返回 null；scale 为像素放大倍数（1–4，默认 2）。
    public AvatarPortrait? Portrait(AvatarLookInput input, IReadOnlyList<int> tryOn, int scale = 2)
    {
        if (images.Value is not { } library) return null;
        return new AvatarPortraitBuilder(ReadPvf, EquipmentScriptPath, new LibraryImages(library), AvatarLog, scale).Build(input, tryOn);
    }

    // 职业名 → character/character.lst 里的编号（只认 0–15）；名字大小写不敏感，`.chr` 后缀、方括号都可省。
    // 先按 lst 里的文件名比，再回落到各职业 .chr 的 [job] 字段（客户端引用职业常用 [job] 值，如 mage）。
    public int? JobByName(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        if (ReadPvf("character/character.lst") is not { } list) return null;
        string wanted = Normalize(token);
        var tokens = AvatarPortraitBuilder.Tokenize(list);
        var candidates = new List<(int Job, string File)>();
        for (int i = 0; i + 1 < tokens.Count; i++)
            if (tokens[i].Kind == 'n' && tokens[i].Number is >= 0 and <= 15 && tokens[i + 1].Kind == 's')
                candidates.Add((tokens[i].Number, tokens[i + 1].Text.Replace('\\', '/').ToLowerInvariant()));
        foreach (var (job, file) in candidates)
            if (Normalize(file) == wanted) return job;
        foreach (var (job, file) in candidates)
        {
            if (ReadPvf("character/" + file) is not { } chr) continue;
            var chrTokens = AvatarPortraitBuilder.Tokenize(chr);
            for (int i = 0; i + 1 < chrTokens.Count; i++)
                if (chrTokens[i] is { Kind: 't', Text: "job" } && chrTokens[i + 1].Kind == 's' &&
                    Normalize(chrTokens[i + 1].Text) == wanted)
                    return job;
        }
        return null;
    }

    static string Normalize(string text)
    {
        string value = text.Trim().Trim('[', ']', '"').Replace('\\', '/').ToLowerInvariant();
        return value.EndsWith(".chr", StringComparison.Ordinal) ? value[..^4] : value;
    }

    // 已拥有时装清单：给 GM 试衣间「已拥有时装」区块用（服务端解析真名 / 部位 / 稀有度）。
    // 名字取 PVF 的 [name]；部分光环条目在 PVF 里只写了 `name_42700` 这类占位符（客户端另有字符串表），
    // 这里回落成空串，界面显示「物品 #编号」，不把占位符直接甩给用户。
    static readonly Regex PlaceholderName = new(@"^name_[0-9]+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public IReadOnlyList<GmAvatarItem> AvatarItems(IReadOnlyList<int> ids)
    {
        var rows = new List<GmAvatarItem>(ids.Count);
        var seen = new HashSet<int>();
        foreach (int id in ids)
        {
            if (id <= 0 || !seen.Add(id)) continue;
            string tag = EquipmentTag(id);
            rows.Add(new GmAvatarItem(id, AvatarName(id), tag, AvatarSlot(tag), AvatarRarity(id)));
        }
        return rows;
    }

    // 部位槽位与前端 wardrobeSlotDefs 同口径：0 帽子 … 8 皮肤、9 光环（含 aura* 变体）、10 武器装扮、12 武器本体、-1 未识别。
    static int AvatarSlot(string tag) => tag switch
    {
        "hat avatar" => 0,
        "hair avatar" => 1,
        "face avatar" => 2,
        "coat avatar" => 3,
        "pants avatar" => 4,
        "shoes avatar" => 5,
        "breast avatar" => 6,
        "waist avatar" => 7,
        "skin avatar" => 8,
        "weapon avatar" => 10,
        "weapon" => 12,
        _ when AvatarPortraitBuilder.IsAuraTag(tag) => 9,
        _ => -1
    };

    string AvatarName(int id)
    {
        if (SafeScript(id) is not { } document) return "";
        string name = document.Section("name").Trim('`', ' ', '\r', '\n');
        return PlaceholderName.IsMatch(name) ? "" : name;
    }

    int AvatarRarity(int id) => SafeScript(id) is { } document && document.TryGetInt32("rarity", out int rarity) ? rarity : 0;

    PvfDocument? SafeScript(int id)
    {
        try { return Script(id); }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or KeyNotFoundException or FormatException) { return null; }
    }
}
