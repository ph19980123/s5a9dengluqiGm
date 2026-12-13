// S5A9Launcher.Web —— 视图无关的业务服务层（唯一一份）
//
// Web 视图（WebView2 + Bridge）与原生降级视图（NativePanelForm）共用本类：
//   · 同一份 WebUiState（配置/记住项/主题）
//   · 同一套探测、登录、注册、客户端校验、配置保存
//   · 同一份品牌数据（brand.json）
// 视图只负责"长什么样"和"怎么把结果画出来"，不含任何业务判断。
//
// 业务判断一律调 Core（链接编译进来的 ClientConfig / ClientInspector / GmClient / GameLaunch / CoreRules），
// 本文件不保留第二套实现。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using S5A9Launcher.Core;

namespace S5A9Launcher.Web;

/// <summary>一条探测结果（四端口 / 服务端就绪共用）。</summary>
internal sealed record PortProbe(string Name, string Host, int Port, bool Ok, long Ms, string Detail);

internal sealed class LauncherService
{
    private readonly WebUiState _state;
    private readonly JsonNode? _brand;

    public LauncherService(WebUiState state, JsonNode? brand)
    {
        _state = state;
        _brand = brand;
        // GM 23103 已切 HTTPS 自签证书：期望指纹按 环境变量 > brand.json:gmCertSha256 > 内置常量 决定
        S5A9Trust.Configure(brand?["gmCertSha256"]?.ToString());
        Log("HTTPS 证书指纹白名单：" + S5A9Trust.Short(S5A9Trust.ExpectedLeafSha256)
            + "（来源：" + S5A9Trust.ExpectedSource + "；随包 CA " + (S5A9Trust.CaExists ? "就位" : "缺失") + "）");

        // v2.1.1：注册策略（launcher.json → register）。缺配置就用 CoreRules 默认值并在日志里留一条。
        var (policy, note) = RegisterPolicy.Load();
        RegPolicy = policy;
        if (note is not null) Log(note);
        Log($"注册策略：enabled={policy.Enabled} 账号 {policy.MinAccount}–{policy.MaxAccount} 口令 {policy.MinPassword}–{policy.MaxPassword} sendDeviceId={policy.SendDeviceId}（{Path.GetFileName(policy.Source)}）");
    }

    // ------------------------------------------------------------------ 状态 / 事件

    /// <summary>视图订阅它接收事件（probe / status / game / log）。Web 走 PostWebMessageAsJson，原生面板走 BeginInvoke。</summary>
    public event Action<JsonObject>? Push;

    public WebUiState State => _state;
    public JsonNode? Brand => _brand;

    /// <summary>v2.1.1：生效中的注册策略（来自 launcher.json 的 register 块；读不到就是默认值）。</summary>
    public RegisterPolicy RegPolicy { get; private set; } = RegisterPolicy.Default;

    /// <summary>v2.1.1：仅供 --ui-selfcheck 临时替换注册策略做断言，跑完还原；运行期不改。</summary>
    internal void OverrideRegisterPolicy(RegisterPolicy policy) => RegPolicy = policy;

    /// <summary>最近一次探测的服务端结论（本地 web 状态页也读它）。</summary>
    public bool LastServerOk { get; private set; }

    public bool IsGameRunning => GameLaunch.RunningClientPids().Length > 0;

    /// <summary>v2.1.0：上一次登录的结果（内存态，供「快捷工具 → 运行状态」显示当前账号与票据代际）。</summary>
    public JsonObject? LastLogin { get; private set; }

    /// <summary>WebView2 运行时版本；原生视图下为空。</summary>
    public Func<string?>? BrowserVersionProvider { get; set; }

    /// <summary>业务日志写进同一个 launcher.log（与 Web 视图的日志同一份文件）。</summary>
    public static void Log(string line) => S5A9Launcher.Web.Log.Write(line);

    private void Raise(JsonObject evt) => Push?.Invoke(evt);

    // ------------------------------------------------------------------ 品牌 / 本地 web

    private LocalWebServer? _localWeb;

    /// <summary>读 ui\brand.json（生成器打出来的包里带的那一份品牌数据）。两个视图共用。</summary>
    public static JsonNode? LoadBrand()
    {
        try
        {
            var path = Path.Combine(AppPaths.UiDir, "brand.json");
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            Log("读取 brand.json 失败：" + ex.GetType().Name + ": " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 窗口标题跟着品牌走：取 ui\brand.json 的 title（生成器打出来的包里就是品牌名），
    /// 读不到时退回内置标题 —— 产物改个名就能换皮肤，不用改代码。
    /// </summary>
    public static string BrandWindowTitle(string fallback = "S5A9 登录器")
    {
        try
        {
            var brand = LoadBrand();
            var title = brand?["title"]?.ToString();
            return string.IsNullOrWhiteSpace(title) ? fallback : title!;
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>起本地状态页（127.0.0.1:WebPort）。两个视图都要起，四端口探测的第四项才有意义。</summary>
    public void StartLocalWeb() => _localWeb ??= LocalWebServer.TryStart(_state.WebPort, BuildStatusSnapshot);

    public void StopLocalWeb()
    {
        try { _localWeb?.Dispose(); } catch { /* 停止失败不影响退出 */ }
        _localWeb = null;
    }

    // ------------------------------------------------------------------ getState

    public JsonNode BuildState()
    {
        var check = ClientInspector.Validate(_state.ClientDir);
        var pids = GameLaunch.RunningClientPids();
        var pidArr = new JsonArray();
        foreach (var pid in pids) pidArr.Add(pid);
        var webVersion = "";
        try { webVersion = BrowserVersionProvider?.Invoke() ?? ""; } catch { /* 忽略 */ }

        return new JsonObject
        {
            ["host"] = _state.Host,
            ["channelPort"] = _state.ChannelPort,
            ["gamePort"] = _state.GamePort,
            ["gmPort"] = _state.GmPort,
            ["webPort"] = _state.WebPort,
            ["clientDir"] = _state.ClientDir,
            ["clientOk"] = check.Ok,
            ["clientDetail"] = check.Text,
            ["serverOk"] = LastServerOk,
            ["gameRunning"] = pids.Length > 0,
            // v2.1.0：快捷工具「运行状态」要 pid 与上次登录结果（票据代际取 lastLogin.ticketMasked）
            ["clientPids"] = pidArr,
            ["lastLogin"] = LastLogin?.DeepClone(),
            ["account"] = _state.RememberAccount ? _state.Account : "",
            ["password"] = _state.RememberPassword ? _state.Password : "",
            ["rememberAccount"] = _state.RememberAccount,
            ["rememberPassword"] = _state.RememberPassword,
            ["theme"] = _state.Theme,
            ["footerOn"] = _state.FooterOn,
            // v1.14 壁纸：开关 / 当前文件名（纯文件名，前端拼 img/wallpaper/）/ 可循环的清单
            ["wallpaperOn"] = _state.WallpaperOn,
            ["wallpaperName"] = _state.WallpaperOn ? _state.WallpaperName : "",
            ["wallpapers"] = WallpaperStore.ToJson(WallpaperStore.Available()),
            ["registerToken"] = _state.RegisterToken,
            // v2.1.1：注册策略（enabled / 账号与口令范围 / 提示语），UI 据此置灰与给具体范围文案
            ["register"] = RegPolicy.ToJson(),
            ["appVersion"] = CoreHostInfo.AppVersion,
            ["webViewVersion"] = webVersion,
            ["brand"] = _brand?.DeepClone(),
        };
    }

    /// <summary>本地 web 状态页用的快照（与 getState 同一份数据）。</summary>
    public JsonObject BuildStatusSnapshot()
    {
        bool clientOk;
        try { clientOk = ClientInspector.Validate(_state.ClientDir).Ok; }
        catch { clientOk = false; }
        return new JsonObject
        {
            ["host"] = _state.Host,
            ["channelPort"] = _state.ChannelPort,
            ["gamePort"] = _state.GamePort,
            ["gmPort"] = _state.GmPort,
            ["webPort"] = _state.WebPort,
            ["clientDir"] = _state.ClientDir,
            ["clientOk"] = clientOk,
            ["serverOk"] = LastServerOk,
            ["gameRunning"] = IsGameRunning,
        };
    }

    // ------------------------------------------------------------------ 连接探测

    private static async Task<PortProbe> ProbeAsync(string name, string host, int port, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        using var client = new TcpClient();
        try
        {
            var connect = client.ConnectAsync(host, port);
            var finished = await Task.WhenAny(connect, Task.Delay(timeoutMs));
            sw.Stop();
            if (finished != connect) return new PortProbe(name, host, port, false, sw.ElapsedMilliseconds, "超时");
            await connect;
            return new PortProbe(name, host, port, true, sw.ElapsedMilliseconds, "已连接");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new PortProbe(name, host, port, false, sw.ElapsedMilliseconds, Short(ex.Message));
        }
    }

    private static string Short(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "不通";
        var s = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > 60 ? s[..60] : s;
    }

    /// <summary>
    /// GM 端口走 HTTPS 探测：握手 + 随包 CA 链校验 + SAN 匹配 + 叶子指纹白名单（S5A9Trust）。
    /// 与界面/WebView2 用同一份信任策略，别在这里另算一套。
    /// </summary>
    private static async Task<PortProbe> ProbeHttpsAsync(string name, string host, int port, int timeoutMs)
    {
        var (ok, ms, detail, _) = await S5A9Trust.ProbeTlsAsync(host, port, timeoutMs);
        return new PortProbe(name, host, port, ok, ms, Short(detail));
    }

    /// <summary>按端口类型选探测方式：GM 23103 是 HTTPS（自签），其余是裸 TCP。</summary>
    private static Task<PortProbe> ProbeTargetAsync(string name, string host, int port, int timeoutMs) =>
        name == "GM" ? ProbeHttpsAsync(name, host, port, timeoutMs) : ProbeAsync(name, host, port, timeoutMs);

    /// <summary>四端口探测（频道 / 游戏 / GM / 本地 Web）。原生面板与 Web 面板都走这里。</summary>
    public async Task<(List<PortProbe> Items, bool ServerOk)> TestConnectionsAsync()
    {
        var targets = new (string Name, string Host, int Port)[]
        {
            ("频道", _state.Host, _state.ChannelPort),
            ("游戏", _state.Host, _state.GamePort),
            ("GM", _state.Host, _state.GmPort),
            ("本地Web", "127.0.0.1", _state.WebPort),
        };
        var items = new List<PortProbe>();
        var anyCore = false;
        foreach (var t in targets)
        {
            var r = await ProbeTargetAsync(t.Name, t.Host, t.Port, 4000);
            items.Add(r);
            if (r.Ok && (t.Name == "频道" || t.Name == "GM")) anyCore = true;
            Log($"探测 {t.Name} {t.Host}:{t.Port} → {(r.Ok ? "通 " + r.Ms + "ms" : "不通 " + r.Detail)}"
                + (t.Name == "GM" ? "（HTTPS）" : ""));
        }
        LastServerOk = anyCore;
        return (items, anyCore);
    }

    /// <summary>Web 视图要的 JSON 形状。</summary>
    public async Task<JsonNode> TestConnectionsJsonAsync()
    {
        var (list, ok) = await TestConnectionsAsync();
        var items = new JsonArray();
        foreach (var r in list)
        {
            items.Add(new JsonObject
            {
                ["name"] = r.Name,
                ["host"] = r.Host,
                ["port"] = r.Port,
                ["ok"] = r.Ok,
                ["ms"] = r.Ms,
                ["detail"] = r.Detail,
            });
        }
        return new JsonObject { ["items"] = items, ["serverOk"] = ok };
    }

    /// <summary>等服务端就绪（频率 1.2s 一轮，边等边推 probe 事件）。</summary>
    public async Task<JsonNode> ProbeServerAsync(int timeoutMs)
    {
        var timeout = timeoutMs > 0 ? Math.Min(timeoutMs, 600000) : 240000;
        var sw = Stopwatch.StartNew();
        var attempt = 0;
        while (sw.ElapsedMilliseconds < timeout)
        {
            attempt++;
            var chan = await ProbeAsync("频道", _state.Host, _state.ChannelPort, 2000);
            var game = await ProbeAsync("游戏", _state.Host, _state.GamePort > 0 ? _state.GamePort : 15101, 2000);
            var gm = await ProbeHttpsAsync("GM", _state.Host, _state.GmPort, 3000);
            var remaining = Math.Max(0, (timeout - sw.ElapsedMilliseconds) / 1000);
            var ok = chan.Ok && gm.Ok;
            Raise(new JsonObject
            {
                ["event"] = "probe",
                ["ok"] = ok,
                ["remaining"] = remaining,
                ["attempt"] = attempt,
                ["text"] = ok
                    ? $"服务端已就绪（频道 {chan.Ms}ms / 账号 {gm.Ms}ms）"
                    : $"正在等待服务端就绪…（已剩余 {remaining}s）",
            });
            if (ok)
            {
                LastServerOk = true;
                Log($"服务端就绪：{_state.Host}:{_state.ChannelPort} {chan.Ms}ms，GM {_state.Host}:{_state.GmPort} {gm.Ms}ms（第 {attempt} 轮）");
                return new JsonObject
                {
                    ["ok"] = true,
                    ["remaining"] = remaining,
                    ["attempt"] = attempt,
                    ["chanOk"] = chan.Ok, ["chanMs"] = chan.Ok ? chan.Ms : -1,
                    ["gameOk"] = game.Ok, ["gameMs"] = game.Ok ? game.Ms : -1,
                    ["gmOk"] = gm.Ok, ["gmMs"] = gm.Ok ? gm.Ms : -1,
                };
            }
            await Task.Delay(1200);
        }
        LastServerOk = false;
        Log($"服务端探测超时（{timeout}ms，{attempt} 轮）");
        return new JsonObject
        {
            ["ok"] = false,
            ["remaining"] = 0,
            ["attempt"] = attempt,
            ["chanOk"] = false, ["chanMs"] = -1,
            ["gameOk"] = false, ["gameMs"] = -1,
            ["gmOk"] = false, ["gmMs"] = -1,
        };
    }

    // ------------------------------------------------------------------ 登录 / 注册

    private GmClient NewGmClient() =>
        new(_state.Host, _state.GmPort, _state.RegisterToken, s => Log("GM: " + s), CoreHostInfo.DeviceId);

    /// <summary>登录并拉起客户端。返回 ok/message/pid/ticketMasked/precheck。</summary>
    public async Task<JsonNode> LoginAsync(string account, string password, bool rememberAccount, bool rememberPassword)
    {
        account = (account ?? "").Trim();
        password ??= "";

        // 纯业务校验：全走 CoreRules（= 主登录器 ValidateLoginInputs 的同一份规则与文案）
        var invalid = CoreRules.ValidateLoginInputs(_state.ClientDir, account, password);
        if (invalid is not null) return Fail(invalid);

        var running = GameLaunch.RunningClientPids();
        if (running.Length > 0) return Fail("游戏已在运行（pid " + string.Join(",", running) + "），请先关闭客户端");

        // 账号存在性预检（主登录器 PreflightAccountAsync 的等价物）：网络异常不阻断，404 才阻断
        string precheck = "跳过";
        try
        {
            using var gm = NewGmClient();
            var hit = await gm.GetAccountAsync(account);
            precheck = hit.Exists ? (hit.Disabled ? "已禁用" : "存在") : "不存在";
            if (!hit.Exists)
            {
                Log("登录预检：账号 " + account + " 未注册");
                return Fail("账号 " + account + " 未注册，请先点 [注册账号]");
            }
            if (hit.Disabled) return Fail("账号 " + account + " 已被禁用");
        }
        catch (Exception ex)
        {
            precheck = "预检失败（" + ex.GetType().Name + "），继续登录";
            Log("登录预检失败，继续启动：" + ex.Message);
        }

        // v2.1.0：口令真校验。此前只做账号存在性预检、从不校验口令，导致密码输错也会拉起 ARAD。
        // 走 15101 原生握手（Core.NativeAuth，与原生登录器同一份实现）。
        //   通过      → 照常启动；
        //   口令不对  → 直接 Fail，绝不启动 ARAD；
        //   连不上/超时 → 视为「无法校验」，放过但给黄条（不能因网络抖动把正常玩家挡在外面）。
        string authCheck;
        string authWarning = "";
        var probe = await Task.Run(() => NativeAuth.Check(_state.Host, _state.GamePort, account, password, 8000));
        if (probe.Ok)
        {
            authCheck = "通过";
            Log("登录预检：口令校验通过（" + probe.Detail + "）");
        }
        else if (probe.Detail.Contains("账号或密码不正确", StringComparison.Ordinal))
        {
            Log("登录预检：口令校验失败（" + probe.Detail + "）");
            return Fail("账号或密码不正确，请检查后重试");
        }
        else
        {
            authCheck = "不可用";
            authWarning = "口令在线校验不可用（连接失败），已直接启动；若进不去请检查密码";
            Log("登录预检：口令校验不可用（" + probe.Detail + "），已直接启动");
        }

        _state.Account = account;
        _state.Password = password;
        _state.RememberAccount = rememberAccount;
        _state.RememberPassword = rememberPassword;
        _state.Save();

        // v1.17：客户端目录只读（云盘 / 杀软锁）不再判死——配置写失败只出一条黄条提示，游戏照常拉起
        var result = GameLaunch.LaunchFrom(_state.ClientDir, _state.Host, _state.ChannelPort,
            _state.GamePort, _state.WebPort, _state.GmPort, account, password, tolerateConfigWriteFailure: true);

        LastServerOk = true;
        Log("登录：账号 " + account + "，预检=" + precheck + "，口令校验=" + authCheck + "，结果=" + (result.Ok ? "成功" : "失败") + "，" + result.Message);
        if (result.TicketMasked.Length > 0) Log("票据（打码）：" + result.TicketMasked);

        // 配置写失败（result.Warning）与口令校验不可用（authWarning）合并成一条黄条，谁先有就用谁
        var warning = !string.IsNullOrEmpty(result.Warning) ? result.Warning : authWarning;

        LastLogin = new JsonObject
        {
            ["account"] = account,
            ["ok"] = result.Ok,
            ["message"] = result.Message,
            ["authCheck"] = authCheck,
            ["at"] = DateTime.Now.ToString("HH:mm:ss"),
            ["ticketMasked"] = result.TicketMasked,
        };

        return new JsonObject
        {
            ["ok"] = result.Ok,
            ["message"] = result.Message,
            ["pid"] = result.Pid,
            ["ticketMasked"] = result.TicketMasked,
            ["precheck"] = precheck,
            ["authCheck"] = authCheck,
            ["warning"] = warning,
        };
    }

    public async Task<JsonNode> RegisterAsync(string account, string password, string confirm)
    {
        account = (account ?? "").Trim();
        password ??= "";
        confirm ??= "";

        // v2.1.1：服主关掉自助注册时，这里直接挡住 —— 一个请求都不发。
        if (!RegPolicy.Enabled)
        {
            Log("注册已关闭（launcher.json register.enabled=false），未发出注册请求");
            return new JsonObject
            {
                ["ok"] = false,
                ["status"] = 0,
                ["disabled"] = true,
                ["message"] = RegPolicy.ClosedMessage,
            };
        }

        var invalid = RegPolicy.ValidateRegister(account, password, confirm);
        if (invalid is not null) return Fail(invalid);

        try
        {
            using var gm = NewGmClient();
            // v2.1.1：设备软指纹（只发哈希；取不到就不发这个字段）。登录请求不带，只有注册带。
            var deviceId = RegPolicy.SendDeviceId ? DeviceId.Current() : "";
            var requestId = Guid.NewGuid().ToString("N");
            if (RegPolicy.SendDeviceId)
            {
                if (deviceId.Length > 0) Log($"注册：deviceId={deviceId}（来源 {DeviceId.SourceSummary}，requestId={requestId}）");
                else Log("注册：设备识别失败（无可用来源），本次不带 deviceId，请求照常发出");
            }
            else Log("注册：launcher.json register.sendDeviceId=false，本次不带 deviceId");

            var revision = await gm.RegisterAsync(account, password, deviceId.Length > 0 ? deviceId : null, requestId);
            Log($"注册成功：账号 {account}，revision={revision}");

            _state.Account = account;
            _state.RememberAccount = true;
            _state.Save();

            Raise(new JsonObject { ["event"] = "status", ["text"] = "注册成功，可以登录了", ["state"] = "ok" });
            return new JsonObject
            {
                ["ok"] = true,
                ["status"] = 200,
                ["message"] = $"注册成功：{account}（revision {revision}），可以点「账号登录」进去了",
            };
        }
        catch (GmException ex)
        {
            // v2.1.1：服务端错误码统一翻译（rate_limited 的口径是服务端定的，别自己编数字）
            var msg = RegisterErrorText(ex);
            Log("注册失败：" + account + " " + ex.Status + " " + ex.Message
                + (ex.Body is { Length: > 0 } b ? " body=" + b : ""));
            return new JsonObject { ["ok"] = false, ["status"] = ex.Status, ["message"] = msg };
        }
        catch (Exception ex)
        {
            Log("注册异常：" + ex.Message);
            return new JsonObject { ["ok"] = false, ["status"] = 0, ["message"] = "注册失败：" + GmErrors.Humanize(ex.Message) };
        }
    }

    /// <summary>
    /// v2.1.1：注册失败文案。顺序是服务端错误码 → HTTP 状态 → 人话兜底。
    /// rate_limited 的句子是服务端口径（同一 IP 24h 最多 3 个账号），客户端逐字照抄、不改数字。
    /// </summary>
    private string RegisterErrorText(GmException ex)
    {
        var blob = ((ex.Message ?? "") + " " + (ex.Body ?? "")).ToLowerInvariant();
        // v2.1.1：403 的三个新码（服务端在 body 里给 error 字段）
        if (blob.Contains("device_required")) return "服务端要求先识别设备，请重启登录器后重试";
        if (blob.Contains("ip_blocked")) return "当前网络已被管理员禁止注册，请联系管理员";
        if (blob.Contains("register_disabled")) return "本服已关闭注册";
        if (ex.Status == 429 || blob.Contains("rate_limited"))
        {
            // N 与 resetAt 一律从响应 data 里读，不写死（服务端口径才是准的）
            int? limit = null;
            DateTimeOffset? reset = ex.ResetAt;
            try
            {
                var node = JsonNode.Parse(ex.Body ?? "");
                var data = node?["data"];
                if (data?["limit"] is JsonValue lv && lv.TryGetValue<int>(out var li)) limit = li;
                if (reset is null && data?["resetAt"] is JsonValue rv && rv.TryGetValue<string>(out var rs)
                    && DateTimeOffset.TryParse(rs, out var ro)) reset = ro;
            }
            catch { }
            var who = "同一 IP/设备";
            var head = limit is { } n
                ? $"注册太频繁：{who} 24 小时内最多 {n} 个账号"
                : $"注册太频繁：{who} 24 小时内注册额度已用完";
            return reset is { } r
                ? head + $"，{r.ToLocalTime():MM-dd HH:mm} 之后恢复"
                : head + "，请稍后再试";
        }
        if (blob.Contains("account_exists")) return "账号已存在，未覆盖原密码";
        if (blob.Contains("invalid_account")) return RegPolicy.AccountLengthMessage;
        if (blob.Contains("invalid_password")) return RegPolicy.PasswordLengthMessage;
        if (blob.Contains("unavailable")) return "注册服务暂时不可用，请稍后再试";
        if (ex.Status == 409) return "账号已存在，未覆盖原密码";
        var human = GmErrors.Humanize(ex.Message);
        return ex.Status > 0 ? $"注册失败（{ex.Status}）：{human}" : "注册失败：" + human;
    }

    /// <summary>v1.13：改密（旧口令 → 新口令）。nonce/revision 由 Core 每次重新读取。</summary>
    public async Task<JsonNode> ChangePasswordAsync(string account, string oldPassword, string newPassword, string confirm)
    {
        account = (account ?? "").Trim();
        oldPassword ??= ""; newPassword ??= ""; confirm ??= "";

        var invalid = CoreRules.ValidateChangePasswordInputs(oldPassword, newPassword, confirm);
        if (invalid is not null) return Fail(invalid);

        try
        {
            using var gm = NewGmClient();
            var revision = await gm.ChangePasswordFreshAsync(account, newPassword, oldPassword);
            Log($"改密成功：账号 {account}，revision={revision}");
            Raise(new JsonObject { ["event"] = "status", ["text"] = "密码已修改，可以用新密码登录", ["state"] = "ok" });
            return new JsonObject
            {
                ["ok"] = true,
                ["status"] = 200,
                ["message"] = $"改密成功：{account}（revision {revision}），下次登录请用新密码",
            };
        }
        catch (GmException ex)
        {
            var human = GmErrors.Humanize(ex.Message);
            Log("改密失败：" + account + " " + ex.Status + " " + ex.Message + (ex.Body is { Length: > 0 } b ? " body=" + b : ""));
            var msg = ex.Status > 0 ? $"改密失败（{ex.Status}）：{human}" : "改密失败：" + human;
            return new JsonObject { ["ok"] = false, ["status"] = ex.Status, ["message"] = msg };
        }
        catch (Exception ex)
        {
            Log("改密异常：" + ex.Message);
            return new JsonObject { ["ok"] = false, ["status"] = 0, ["message"] = "改密失败：" + GmErrors.Humanize(ex.Message) };
        }
    }

    // ------------------------------------------------------------------ 客户端 / 配置
    /// <summary>客户端完整性校验（后台线程跑 sha256）。</summary>
    public async Task<(bool Ok, string Message, List<string> Lines)> CheckClientAsync()
    {
        var dir = _state.ClientDir;
        var r = await Task.Run(() =>
        {
            var list = new List<string>();
            var v = ClientInspector.Validate(dir);
            if (!v.Ok) return (false, v.Text, list);

            var manifest = ClientInspector.LoadManifest(dir);
            list.Add("客户端目录：" + dir);
            list.Add("清单条目：" + manifest.Count);
            if (manifest.Count == 0)
                return (true, "客户端已就绪（目录内无 client-managed.json，跳过 sha256 校验）", list);

            var sizes = ClientInspector.CompareSizes(dir, manifest);
            list.Add("大小比对：" + sizes.Total + " 项，异常 " + sizes.Bad + " 项" + (sizes.Bad > 0 ? "，" + sizes.Detail : ""));
            var hashes = ClientInspector.VerifyHashes(dir, manifest);
            list.AddRange(hashes.Lines);
            var okAll = hashes.Bad == 0 && sizes.Bad == 0;
            var text = okAll
                ? $"客户端完整性校验通过（{manifest.Count} 项 sha256 全部一致）"
                : $"客户端校验未通过：hash 异常 {hashes.Bad} 项 / 大小异常 {sizes.Bad} 项，{hashes.Detail}";
            return (okAll, text, list);
        });
        Log("检查客户端：" + r.Item2);
        return r;
    }

    public async Task<JsonNode> CheckClientJsonAsync()
    {
        var (ok, message, lines) = await CheckClientAsync();
        return new JsonObject
        {
            ["ok"] = ok,
            ["message"] = message,
            ["lines"] = new JsonArray(lines.ConvertAll(l => (JsonNode)l).ToArray()),
        };
    }

    /// <summary>保存服务器配置：内存状态 + 客户端目录的 client.ini / launcher.json（复用 ClientConfig）。</summary>
    public JsonNode SaveConfig(JsonObject patch)
    {
        if (patch["host"]?.ToString() is { Length: > 0 } host) _state.Host = host.Trim();
        _state.ChannelPort = PortOr(patch, "channelPort", _state.ChannelPort);
        _state.GamePort = PortOr(patch, "gamePort", _state.GamePort);
        _state.GmPort = PortOr(patch, "gmPort", _state.GmPort);
        _state.WebPort = PortOr(patch, "webPort", _state.WebPort);
        if (patch["clientDir"]?.ToString() is { Length: > 0 } dir) _state.ClientDir = dir.Trim();
        if (patch["registerToken"] is not null) _state.RegisterToken = patch["registerToken"]!.ToString().Trim();
        if (patch["footerOn"] is JsonValue fv && bool.TryParse(fv.ToString(), out var f)) _state.FooterOn = f;
        _state.Save();

        string io = "未写入";
        try
        {
            if (Directory.Exists(_state.ClientDir))
            {
                var cfg = ClientConfig.Load(_state.ClientDir);
                cfg.Host = _state.Host;
                cfg.ChannelPort = _state.ChannelPort;
                cfg.GamePort = _state.GamePort;
                cfg.WebPort = _state.WebPort;
                cfg.GmPort = _state.GmPort;
                cfg.Save();
                io = "已写入 client.ini / launcher.json";
            }
        }
        catch (Exception ex)
        {
            io = "写入客户端目录失败：" + ex.Message;
            Log("保存配置写客户端目录失败：" + ex.Message);
        }
        Log($"保存配置：{_state.Host} 频道{_state.ChannelPort}/游戏{_state.GamePort}/GM{_state.GmPort}，客户端 {_state.ClientDir}，{io}");
        return BuildState();
    }

    public static int PortOr(JsonObject patch, string key, int fallback) =>
        int.TryParse(patch[key]?.ToString(), out var v) && CoreRules.ValidPort(v) ? v : fallback;

    public JsonNode SetTheme(string theme)
    {
        _state.Theme = theme == "light" ? "light" : "dark";
        _state.Save();
        return new JsonObject { ["theme"] = _state.Theme };
    }

    /// <summary>
    /// v1.14 壁纸切换：on=false 就是「壁纸关」；on=true 时名字必须命中包里真实存在的图，
    /// 否则退回清单第一张（品牌图优先）。选择写进 exe 同级的 ui.json（键与原生登录器一致）。
    /// </summary>
    public JsonNode SetWallpaper(bool on, string? name)
    {
        var items = WallpaperStore.Available();
        var want = WallpaperStore.Normalize(name);
        string target = "";
        if (on && items.Count > 0)
        {
            // 清单可能有任意多张（wallpaper.json），命中真实文件即可；ui.json 里落纯文件名
            target = WallpaperStore.Exists(want) ? WallpaperStore.BaseName(want) : items[0].Name;
        }
        _state.WallpaperOn = on && items.Count > 0;
        _state.WallpaperName = target;
        WallpaperStore.Write(_state.WallpaperOn, target);
        return new JsonObject
        {
            ["wallpaperOn"] = _state.WallpaperOn,
            ["wallpaperName"] = target,
            ["wallpapers"] = WallpaperStore.ToJson(items),
        };
    }

    public JsonNode Remember(bool account, bool password, string? accountValue, string? passwordValue)
    {
        _state.RememberAccount = account;
        _state.RememberPassword = password;
        if (!_state.RememberAccount) _state.Account = "";
        if (!_state.RememberPassword) _state.Password = "";
        if (accountValue is not null) _state.Account = accountValue;
        if (passwordValue is not null) _state.Password = passwordValue;
        _state.Save();
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>
    /// GM 工作台地址：https://host:port/gm/（服务端 23103 已切 HTTPS，明文 http 直接断连）。
    /// 拼法见 GmHttps.Build，与主登录器 Program.BuildGmUrl 保持同一形状。
    /// </summary>
    public string GmUrl => GmHttps.Build(_state.Host, _state.GmPort);

    public (bool Ok, string Detail) OpenGm()
    {
        var url = GmUrl;
        Log("打开 GM 工作台页面：" + url);
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return (true, url);
        }
        catch (Exception ex)
        {
            Log("打开 GM 工作台页面失败：" + ex.Message);
            return (false, ex.Message);
        }
    }

    public (bool Ok, string Detail) OpenClientDir()    {
        var dir = _state.ClientDir;
        if (!Directory.Exists(dir)) return (false, "客户端目录不存在：" + dir);
        Log("打开客户端目录：" + dir);
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
            return (true, dir);
        }
        catch (Exception ex)
        {
            Log("打开客户端目录失败：" + ex.Message);
            return (false, ex.Message);
        }
    }

    /// <summary>v2.1.0：快捷工具「插件目录」—— 插件 DLL 与 ARAD.exe 同层（客户端根目录），直接打开根目录，不凭空造子目录。</summary>
    public (bool Ok, string Detail) OpenPluginsDir()
    {
        var root = _state.ClientDir;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return (false, "客户端目录未设置或不存在，请先在设置里选择客户端目录");
        Log("打开插件目录（客户端根，与 ARAD.exe 同层）：" + root);
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + root + "\"") { UseShellExecute = true });
            return (true, root);
        }
        catch (Exception ex)
        {
            Log("打开插件目录失败：" + ex.Message);
            return (false, "打开插件目录失败：" + ex.Message);
        }
    }

    /// <summary>v2.1.0：识别客户端根目录下的插件 DLL（排除运行时/渲染/系统库），并读 GameNative.ini 的注入开关。</summary>
    public JsonObject GetPlugins()
    {
        var root = _state.ClientDir ?? "";
        var items = new JsonArray();
        bool? enabled = null;
        var dirOk = !string.IsNullOrWhiteSpace(root) && Directory.Exists(root);

        if (dirOk)
        {
            var files = new DirectoryInfo(root).GetFiles("*.dll", SearchOption.TopDirectoryOnly);
            Array.Sort(files, (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            foreach (var f in files)
            {
                if (IsRuntimeLib(f.Name)) continue;
                string ver = "";
                try { ver = FileVersionInfo.GetVersionInfo(f.FullName).FileVersion ?? ""; } catch { /* 无版本资源 */ }
                items.Add(new JsonObject
                {
                    ["name"] = f.Name,
                    ["size"] = f.Length,
                    ["version"] = ver,
                    ["mtime"] = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                });
            }

            var ini = Path.Combine(root, "GameNative.ini");
            if (File.Exists(ini))
            {
                try
                {
                    var section = "";
                    foreach (var line in File.ReadAllLines(ini))
                    {
                        var t = line.Trim();
                        if (t.StartsWith("[") && t.EndsWith("]")) { section = t.Substring(1, t.Length - 2).Trim(); continue; }
                        if (!section.Equals("GameNative", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!t.StartsWith("Enabled", StringComparison.OrdinalIgnoreCase)) continue;
                        var eq = t.IndexOf('=');
                        if (eq <= 0) continue;
                        var v = t.Substring(eq + 1).Trim().Trim('"');
                        enabled = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch (Exception ex) { Log("读 GameNative.ini 失败：" + ex.Message); }
            }
        }

        return new JsonObject
        {
            ["dir"] = root,
            ["dirOk"] = dirOk,
            ["iniFound"] = dirOk && File.Exists(Path.Combine(root, "GameNative.ini")),
            ["inject"] = enabled is null ? "none" : (enabled.Value ? "on" : "off"),
            ["injectText"] = enabled is null ? "未配置" : (enabled.Value ? "已启用" : "已禁用"),
            ["items"] = items,
        };
    }

    // 插件识别黑名单：运行时 / 系统 / 渲染 / 语音 / 反作弊 SDK —— 这些不是「插件」，列出来只会干扰服主
    private static readonly string[] RuntimeLibPrefixes =
    {
        "coreclr", "hostfxr", "hostpolicy", "system.", "microsoft.", "msvcp", "msvcr",
        "libegl", "libglesv2", "icudt", "d3d", "d3dx", "avcodec", "avformat", "avutil",
        "tbbmalloc", "msquic", "dbghelp", "xinput9_1_0", "glew32", "fmodex", "awesomium",
        "bdcap32", "bdvid32", "gcloudvoice", "libzmq", "clr", "mscor", "netstandard",
        "windowsbase", "webview2loader", "ijl15", "accessibility", "presentationcore",
    };

    private static bool IsRuntimeLib(string name)
    {
        var n = name.ToLowerInvariant();
        foreach (var p in RuntimeLibPrefixes)
            if (n.StartsWith(p, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>本地状态页（127.0.0.1:WebPort，LocalWebServer 起的那个）。</summary>
    public (bool Ok, string Detail) OpenLocalWeb()
    {
        var url = "http://127.0.0.1:" + _state.WebPort + "/";
        Log("打开本地状态页：" + url);
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return (true, url);
        }
        catch (Exception ex)
        {
            Log("打开本地状态页失败：" + ex.Message);
            return (false, ex.Message);
        }
    }

    private static JsonNode Fail(string message) => new JsonObject { ["ok"] = false, ["message"] = message };
    // ------------------------------------------------------------------ 游戏进程状态推送

    private bool _lastGameRunning;

    /// <summary>由视图的定时器调用：游戏进程状态变化时推 game 事件。</summary>
    public void PollGameState()
    {
        var running = IsGameRunning;
        if (running == _lastGameRunning) return;
        _lastGameRunning = running;
        Raise(new JsonObject { ["event"] = "game", ["running"] = running });
    }

    public void PushStatus(string text, string state) =>
        Raise(new JsonObject { ["event"] = "status", ["text"] = text, ["state"] = state });
}
