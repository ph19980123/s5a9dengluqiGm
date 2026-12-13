// S5A9Gen 默认值（生成器根目录的 默认值.json）—— v1.22 起把「注册令牌」这种会变的接口凭据
// 放到外部文件里：运行时读、保存时写回，改令牌不用重编译 exe。
//
// 加载优先级（由 GenForm 负责落实）：preset 里的 registerToken（非空） > 默认值.json > 空。
// 写回只动 registerToken / outputDir 这两个键，其它键（note / 用户手写的）原样保留。
//
// v1.22.1：outputDir 一律写**相对路径**（相对生成器文件夹），换机器/换盘都不失效；
// 老版本写的绝对路径读到时就地迁移成相对值并写回。

using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace S5A9Gen;

internal static class GenDefaults
{
    internal const string FileName = "默认值.json";
    internal const string TokenKey = "registerToken";
    /// <summary>v1.22.1：注册限制块（键名与服务端/产物 launcher.json 的 register 块一致）。</summary>
    internal const string RegisterKey = "register";
    /// <summary>正式成品的默认落点（生成器文件夹下的子目录名）。</summary>
    internal const string OutputDirName = "输出目录";
    /// <summary>预览/临时产物的落点（生成器文件夹下的子目录名）。</summary>
    internal const string PreviewDirName = "预览目录";
    private const string OutputDirKey = "outputDir";
    private const string NoteKey = "note";
    private const string NoteText = "registerToken 为默认注册令牌，可在界面或本文件修改；outputDir 写相对路径（相对生成器文件夹）";

    /// <summary>默认值.json 的完整路径（生成器 exe 同目录）。</summary>
    internal static string FilePath => Path.Combine(AppContext.BaseDirectory, FileName);

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static JsonObject? _doc;

    private static JsonObject Doc()
    {
        if (_doc is not null) return _doc;
        try
        {
            if (File.Exists(FilePath))
            {
                if (JsonNode.Parse(File.ReadAllText(FilePath, Encoding.UTF8)) is JsonObject obj)
                {
                    _doc = obj;
                    return _doc;
                }
            }
        }
        catch
        {
            // 文件坏了 / 没权限：当成空配置继续，不让生成器起不来
        }
        _doc = new JsonObject
        {
            [TokenKey] = "",
            [RegisterKey] = DefaultRegister(),
            [OutputDirKey] = OutputDirName,
            [NoteKey] = NoteText,
        };
        return _doc;
    }

    /// <summary>注册设置的出厂默认值（与服务端 AccountPasswordPolicy 对齐：账号 1–30、口令 6–64）。</summary>
    private static JsonObject DefaultRegister() => new()
    {
        ["enabled"] = true,
        ["minAccount"] = 1,
        ["maxAccount"] = 30,
        ["minPassword"] = 6,
        ["maxPassword"] = 64,
        ["hint"] = "",
    };

    /// <summary>默认值.json 里的 register 块（没有就返回 null，界面用自己那组默认值）。</summary>
    internal static JsonObject? LoadRegister() => Doc()[RegisterKey] as JsonObject;

    /// <summary>只改 register 一个键，其它键原样保留。</summary>
    internal static (bool Ok, string? Error) SaveRegister(JsonObject block)
    {
        var doc = Doc();
        doc[RegisterKey] = block.DeepClone();
        return Flush(doc);
    }

    /// <summary>默认注册令牌（文件里没有就是空串）。</summary>
    internal static string LoadToken() => (Doc()[TokenKey]?.ToString() ?? "").Trim();

    /// <summary>默认输出目录（**绝对路径**）：文件里存相对路径，这里相对生成器文件夹解析。
    /// 老版本把绝对路径写成了「预览目录」——读到就地迁移成「输出目录」并写回。</summary>
    internal static string LoadOutputDir()
    {
        var baseDir = AppContext.BaseDirectory;
        var fallback = Path.Combine(baseDir, OutputDirName);
        var raw = (Doc()[OutputDirKey]?.ToString() ?? "").Trim();
        if (raw.Length == 0) return fallback;

        string full;
        try { full = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(baseDir, raw)); }
        catch { return fallback; }

        // 迁移 1：老的绝对路径 = <生成器>\预览目录 → 输出目录不该指到预览目录去
        var preview = Path.GetFullPath(Path.Combine(baseDir, PreviewDirName));
        if (string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), preview.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            SaveOutputDir(fallback);
            return fallback;
        }

        // 迁移 2：绝对路径落在生成器文件夹内 → 改写成相对路径存回去
        if (Path.IsPathRooted(raw) && IsUnder(full, baseDir)) SaveOutputDir(full);

        return full;
    }

    /// <summary>首次启动补一份 默认值.json（缺失时），方便用户直接改文件。返回错误信息，成功返回 null。</summary>
    internal static string? EnsureFile()
    {
        try
        {
            if (File.Exists(FilePath)) return null;
            File.WriteAllText(FilePath, Doc().ToJsonString(Pretty), new UTF8Encoding(false));
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>只改 registerToken 一个键，其它键原样保留。返回 (是否成功, 错误信息)。</summary>
    internal static (bool Ok, string? Error) SaveToken(string token)
    {
        var doc = Doc();
        doc[TokenKey] = (token ?? "").Trim();
        return Flush(doc);
    }

    /// <summary>写回默认输出目录（用户在界面上改了输出目录时用）：生成器文件夹内一律存相对路径。</summary>
    internal static (bool Ok, string? Error) SaveOutputDir(string dir)
    {
        var doc = Doc();
        var v = (dir ?? "").Trim();
        if (v.Length > 0)
        {
            try
            {
                var full = Path.GetFullPath(v);
                if (IsUnder(full, AppContext.BaseDirectory)) v = Path.GetRelativePath(AppContext.BaseDirectory, full);
            }
            catch
            {
                // 路径不合法就按原样存，下次读到再回退默认值
            }
        }
        doc[OutputDirKey] = v;
        return Flush(doc);
    }

    private static (bool Ok, string? Error) Flush(JsonObject doc)
    {
        try
        {
            if (!doc.ContainsKey(NoteKey)) doc[NoteKey] = NoteText;
            File.WriteAllText(FilePath, doc.ToJsonString(Pretty), new UTF8Encoding(false));
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static bool IsUnder(string full, string root)
    {
        try
        {
            var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
