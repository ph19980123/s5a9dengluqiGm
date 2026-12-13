// S5A9Launcher.Core —— 注册策略（v2.1.1）
//
// 需求来源：生成器把「本服要不要开放自助注册 / 账号与口令的长度范围 / 给玩家的一句提示」
// 写进包内 launcher.json 的 register 块，登录器必须读并生效：
//
//   "register": { "enabled": true, "minAccount": 1, "maxAccount": 30,
//                 "minPassword": 6, "maxPassword": 64, "hint": "" }
//
// 口径：
//   · 缺文件 / 缺 register 块 / 键不全 / 类型不对 → 逐键回落到 CoreRules 的默认值
//     （1–30、6–64、enabled=true），并由调用方在 logs 里记一条「register 配置缺失，已用默认值」；
//   · 客户端校验只做体验，服务端仍是最终裁决（错误码照旧翻译）；
//   · 查找顺序：① 包内（exe 同目录）launcher.json ② 客户端目录 launcher.json。
//
// 这个文件不碰任何已有常量：默认值全部取自 CoreRules，避免出现第二套规则。

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace S5A9Launcher.Core;

/// <summary>注册策略：从 launcher.json 的 register 块读出来的只读配置。</summary>
public sealed class RegisterPolicy
{
    /// <summary>是否开放自助注册（false 时界面上「账号注册」置灰，点了只弹提示，不发请求）。</summary>
    public bool Enabled { get; init; } = true;

    public int MinAccount { get; init; } = 1;

    public int MaxAccount { get; init; } = CoreRules.AccountMaxLength;

    public int MinPassword { get; init; } = CoreRules.PasswordMinLength;

    public int MaxPassword { get; init; } = CoreRules.PasswordMaxLength;

    /// <summary>服主自定义提示（注册面板底部小字 + 关闭注册时的点击提示）。</summary>
    public string Hint { get; init; } = "";

    /// <summary>v2.1.1：注册请求是否上报设备软指纹（launcher.json register.sendDeviceId，默认 true）。</summary>
    public bool SendDeviceId { get; init; } = true;

    /// <summary>读到配置的文件路径；空 = 没读到任何配置文件。</summary>
    public string Source { get; init; } = "";

    /// <summary>enable=false 且 hint 为空时的兜底提示。</summary>
    public const string ClosedHint = "本服未开放自助注册，请联系管理员开通";

    /// <summary>缺配置时写进 logs 的那句话（验收要求逐字一致）。</summary>
    public const string MissingNote = "register 配置缺失，已用默认值";

    /// <summary>默认策略（等同 2.1.0 的行为）。</summary>
    public static RegisterPolicy Default { get; } = new();

    /// <summary>关闭注册时给玩家看的那一行（优先 hint）。</summary>
    public string ClosedMessage =>
        string.IsNullOrWhiteSpace(Hint) ? ClosedHint : Hint.Trim();

    public string AccountLengthMessage => $"账号需 {MinAccount}–{MaxAccount} 位字母/数字/下划线/减号";

    public string PasswordLengthMessage => $"密码需 {MinPassword}–{MaxPassword} 个字符";

    private static readonly Regex Charset = new("^[A-Za-z0-9_\\-]+$", RegexOptions.Compiled);

    /// <summary>注册账号校验：null = 通过。文案带配置里的具体范围。</summary>
    public string? AccountError(string? account)
    {
        var a = (account ?? "").Trim();
        if (a.Length == 0) return "请填写账号";
        if (a.Contains('?')) return "账号不能包含 ?（会破坏启动票据）";
        if (!Charset.IsMatch(a)) return AccountLengthMessage;
        if (a.Length < MinAccount || a.Length > MaxAccount) return AccountLengthMessage;
        return null;
    }

    /// <summary>注册口令校验：null = 通过（按码位计字符数，与 UI 同口径）。</summary>
    public string? PasswordError(string? password)
    {
        var n = (password ?? "").Length;
        if (n == 0) return "请填写密码";
        if (n < MinPassword || n > MaxPassword) return PasswordLengthMessage;
        return null;
    }

    /// <summary>注册整表单校验：null = 通过。</summary>
    public string? ValidateRegister(string? account, string? password, string? confirm)
    {
        var aerr = AccountError(account);
        if (aerr is not null) return aerr;
        var perr = PasswordError(password);
        if (perr is not null) return perr;
        if ((password ?? "") != (confirm ?? "")) return "两次输入的密码不一致";
        return null;
    }

    /// <summary>序列化成给 UI 的一份（getState → register）。</summary>
    public JsonObject ToJson() => new()
    {
        ["enabled"] = Enabled,
        ["minAccount"] = MinAccount,
        ["maxAccount"] = MaxAccount,
        ["minPassword"] = MinPassword,
        ["maxPassword"] = MaxPassword,
        ["hint"] = Hint,
        ["sendDeviceId"] = SendDeviceId,
        ["source"] = Source,
        ["closedMessage"] = ClosedMessage,
        ["accountMessage"] = AccountLengthMessage,
        ["passwordMessage"] = PasswordLengthMessage,
    };

    /// <summary>
    /// 读配置：① 包内（exe 同目录）launcher.json ② 客户端目录 launcher.json。
    /// Note 非空时调用方要往 logs 里写一条（缺配置 / 读失败都算）。
    /// </summary>
    public static (RegisterPolicy Policy, string? Note) Load()
    {
        foreach (var path in Candidates())
        {
            if (!File.Exists(path)) continue;
            try
            {
                var text = File.ReadAllText(path);
                var node = JsonNode.Parse(text) as JsonObject;
                var reg = node?["register"] as JsonObject;
                if (reg is null)
                    return (DefaultWithSource(path), MissingNote);
                return Parse(reg, path);
            }
            catch (Exception ex)
            {
                return (Default, $"{MissingNote}（{Path.GetFileName(path)} 解析失败：{ex.Message}）");
            }
        }
        return (Default, MissingNote);
    }

    private static RegisterPolicy DefaultWithSource(string path) => new()
    {
        Enabled = true,
        MinAccount = 1,
        MaxAccount = CoreRules.AccountMaxLength,
        MinPassword = CoreRules.PasswordMinLength,
        MaxPassword = CoreRules.PasswordMaxLength,
        Hint = "",
        Source = path,
    };

    private static IEnumerable<string> Candidates()
    {
        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(baseDir))
            yield return Path.Combine(baseDir, "launcher.json");
        var clientDir = CoreHostInfo.DefaultClientDir;
        if (!string.IsNullOrWhiteSpace(clientDir))
            yield return Path.Combine(clientDir, "launcher.json");
    }

    private static (RegisterPolicy, string?) Parse(JsonObject reg, string path)
    {
        var missing = false;

        var enabled = true;
        if (TryBool(reg, "enabled", out var b)) enabled = b;
        else if (reg.ContainsKey("enabled")) missing = true;
        else missing = true;

        var minAcc = ReadInt(reg, "minAccount", 1, 1, 64, ref missing);
        var maxAcc = ReadInt(reg, "maxAccount", CoreRules.AccountMaxLength, 1, 64, ref missing);
        var minPw = ReadInt(reg, "minPassword", CoreRules.PasswordMinLength, 1, 128, ref missing);
        var maxPw = ReadInt(reg, "maxPassword", CoreRules.PasswordMaxLength, 1, 128, ref missing);
        var hint = "";
        if (reg["hint"] is JsonValue hv && hv.TryGetValue<string>(out var hs)) hint = hs ?? "";
        else if (!reg.ContainsKey("hint")) missing = true;

        // sendDeviceId 是可选键：缺了按 true，不算「键不全」
        var sendDeviceId = true;
        if (reg.ContainsKey("sendDeviceId") && !TryBool(reg, "sendDeviceId", out sendDeviceId))
        {
            sendDeviceId = true;
            missing = true;
        }

        if (minAcc > maxAcc) (minAcc, maxAcc) = (maxAcc, minAcc);
        if (minPw > maxPw) (minPw, maxPw) = (maxPw, minPw);
        if (minAcc < 1) minAcc = 1;
        if (minPw < 1) minPw = 1;

        var policy = new RegisterPolicy
        {
            Enabled = enabled,
            MinAccount = minAcc,
            MaxAccount = maxAcc,
            MinPassword = minPw,
            MaxPassword = maxPw,
            Hint = (hint ?? "").Trim(),
            SendDeviceId = sendDeviceId,
            Source = path,
        };
        return (policy, missing ? MissingNote : null);
    }

    private static bool TryBool(JsonObject o, string key, out bool value)
    {
        value = true;
        if (o[key] is not JsonValue v) return false;
        if (v.TryGetValue<bool>(out var b)) { value = b; return true; }
        if (v.TryGetValue<string>(out var s) && bool.TryParse(s, out var bs)) { value = bs; return true; }
        return false;
    }

    private static int ReadInt(JsonObject o, string key, int fallback, int lo, int hi, ref bool missing)
    {
        if (o[key] is not JsonValue v) { missing = true; return fallback; }
        int n;
        if (v.TryGetValue<int>(out var i)) n = i;
        else if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var pi)) n = pi;
        else if (v.TryGetValue<double>(out var d)) n = (int)d;
        else { missing = true; return fallback; }
        if (n < lo || n > hi) { missing = true; return fallback; }
        return n;
    }
}
