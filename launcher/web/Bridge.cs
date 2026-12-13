// S5A9Launcher.Web —— JS ↔ 宿主 消息桥（薄适配层）
// 前端只发 {id, cmd, args}；这里把命令翻译成 LauncherService 的调用，回 {id, ok, data|error}。
//
// 本文件只做三件事：解析消息、调 LauncherService、把结果写回 WebView2。
// 业务判断（校验 / 探测 / 登录 / 注册 / 配置）全部在 LauncherService，
// 原生降级面板（NativePanelForm）调的是同一个实例的同一套方法。

using System;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace S5A9Launcher.Web;

internal sealed class Bridge
{
    private readonly WebLauncherForm _form;
    private readonly LauncherService _svc;

    /// <summary>最近一次探测的结论（本地 web 状态页要读它）。</summary>
    public bool LastServerOk => _svc.LastServerOk;

    /// <summary>游戏进程是否在跑（本地 web 状态页要读它）。</summary>
    public bool IsGameRunning => _svc.IsGameRunning;

    public Bridge(WebLauncherForm form, LauncherService service)
    {
        _form = form;
        _svc = service;
        // 服务层的事件（probe / status / game）统一从这条桥推给前端
        _svc.Push += PostJson;
    }

    // ------------------------------------------------------------------ 入口

    public async Task HandleAsync(string json)
    {
        string? id = null;
        try
        {
            // 前端可能直接发对象（postMessage(obj)），也可能发 JSON 字符串（postMessage(JSON.stringify(obj))），两种都收
            var root = JsonNode.Parse(json);
            if (root is JsonValue strValue && strValue.TryGetValue<string>(out var inner) && inner.TrimStart().StartsWith('{'))
            {
                root = JsonNode.Parse(inner);
            }
            if (root is not JsonObject msg)
            {
                LauncherService.Log("忽略无法解析的前端消息：" + (json.Length > 200 ? json[..200] : json));
                return;
            }
            id = msg["id"]?.ToString();
            var cmd = msg["cmd"]?.ToString() ?? "";
            var args = msg["args"] as JsonObject ?? new JsonObject();
            var data = await DispatchAsync(cmd, args);
            Reply(id, true, data, null);
        }
        catch (Exception ex)
        {
            LauncherService.Log("处理前端命令异常：" + ex.GetType().Name + ": " + ex.Message);
            Reply(id, false, null, ex.Message);
        }
    }

    private async Task<JsonNode?> DispatchAsync(string cmd, JsonObject args)
    {
        switch (cmd)
        {
            case "getState": return _svc.BuildState();
            case "testConnections": return await _svc.TestConnectionsJsonAsync();
            case "probeServer":
                return await _svc.ProbeServerAsync(int.TryParse(args["timeoutMs"]?.ToString(), out var t) ? t : 0);
            case "login":
                return await _svc.LoginAsync(
                    args["account"]?.ToString() ?? "",
                    args["password"]?.ToString() ?? "",
                    IsTrue(args["rememberAccount"], _svc.State.RememberAccount),
                    IsTrue(args["rememberPassword"], _svc.State.RememberPassword));
            case "register":
                return await _svc.RegisterAsync(
                    args["account"]?.ToString() ?? "",
                    args["password"]?.ToString() ?? "",
                    args["confirm"]?.ToString() ?? "");
            case "changePassword":
                return await _svc.ChangePasswordAsync(
                    args["account"]?.ToString() ?? "",
                    args["oldPassword"]?.ToString() ?? "",
                    args["password"]?.ToString() ?? "",
                    args["confirm"]?.ToString() ?? "");
            case "checkClient": return await _svc.CheckClientJsonAsync();            case "saveConfig": return _svc.SaveConfig(args);
            case "setTheme": return _svc.SetTheme(args["theme"]?.ToString() ?? "");
            case "setWallpaper":
                return _svc.SetWallpaper(IsTrue(args["on"], true), args["name"]?.ToString());
            case "remember":
                return _svc.Remember(
                    IsTrue(args["account"], true),
                    IsTrue(args["password"], false),
                    args["accountValue"]?.ToString(),
                    args["passwordValue"]?.ToString());
            case "openGm":
                {
                    // 内嵌 WebView2 打开（带证书指纹校验），不是甩给系统浏览器
                    _form.OpenGmWindow();
                    return new JsonObject { ["url"] = _svc.GmUrl, ["embedded"] = true };
                }
            case "openClientDir":
                {
                    var (ok, detail) = _svc.OpenClientDir();
                    if (!ok) throw new InvalidOperationException(detail);
                    return new JsonObject { ["dir"] = detail };
                }
            case "openPluginsDir":
                {
                    // v2.1.0：插件目录 = 客户端根目录（插件 DLL 与 ARAD.exe 同层）
                    var (ok, detail) = _svc.OpenPluginsDir();
                    if (!ok) throw new InvalidOperationException(detail);
                    return new JsonObject { ["dir"] = detail };
                }
            case "getPlugins": return _svc.GetPlugins();
            case "openLocalWeb":
                {
                    var (ok, detail) = _svc.OpenLocalWeb();
                    if (!ok) throw new InvalidOperationException(detail);
                    return new JsonObject { ["url"] = detail };
                }
            case "pickClientDir": return PickClientDir();
            case "window": WindowAction(args); return null;
            case "log":
                LauncherService.Log("UI: " + (args["line"]?.ToString() ?? ""));
                return null;
            default:
                throw new InvalidOperationException("未知命令：" + cmd);
        }
    }

    private void Reply(string? id, bool ok, JsonNode? data, string? error)
    {
        var reply = new JsonObject();
        // 前端 call() 用自增数字做 id，这里必须原样回数字，回成字符串会让 Map 查不到对应的 promise。
        if (long.TryParse(id, out var n)) reply["id"] = n;
        else reply["id"] = id ?? "";
        reply["ok"] = ok;
        if (ok) reply["data"] = data;
        else reply["error"] = error ?? "未知错误";
        PostJson(reply);
    }

    private void PostJson(JsonObject node)
    {
        // WebView2 的 PostWebMessageAsJson 只能在 UI 线程调用；
        // 业务逻辑里有 await（探测/HTTP 请求）后可能已经跑到线程池线程上，这里统一编排回 UI 线程。
        var json = node.ToJsonString();
        try
        {
            if (_form.IsHandleCreated && _form.InvokeRequired)
            {
                _form.BeginInvoke((MethodInvoker)(() => PostJsonOnUi(json)));
                return;
            }
            PostJsonOnUi(json);
        }
        catch (Exception ex)
        {
            LauncherService.Log("回传前端异常：" + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private void PostJsonOnUi(string json)
    {
        try
        {
            _form.GetCore()?.PostWebMessageAsJson(json);
        }
        catch (Exception ex)
        {
            LauncherService.Log("回传前端(UI)异常：" + ex.GetType().Name + ": " + ex.Message);
        }
    }

    public void PushEvent(JsonObject evt) => PostJson(evt);

    private static bool IsTrue(JsonNode? node, bool fallback) =>
        node is JsonValue v && bool.TryParse(v.ToString(), out var b) ? b : fallback;

    private JsonNode PickClientDir()
    {
        var picked = "";
        _form.Invoke((MethodInvoker)(() =>
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "选择客户端目录（内含 ARAD.exe）",
                UseDescriptionForTitle = true,
                SelectedPath = System.IO.Directory.Exists(_svc.State.ClientDir) ? _svc.State.ClientDir : AppPaths.BaseDir,
                ShowNewFolderButton = false,
            };
            if (dlg.ShowDialog(_form) == DialogResult.OK) picked = dlg.SelectedPath;
        }));
        return new JsonObject { ["path"] = picked };
    }

    // ------------------------------------------------------------------ 窗口

    private void WindowAction(JsonObject args)
    {
        var action = args["action"]?.ToString() ?? "";
        switch (action)
        {
            case "minimize": _form.BeginInvoke((MethodInvoker)_form.DoMinimize); break;
            case "toggleMax": _form.BeginInvoke((MethodInvoker)_form.DoToggleMaximize); break;
            case "close": _form.BeginInvoke((MethodInvoker)_form.Close); break;
            case "drag": _form.BeginInvoke((MethodInvoker)_form.DoDrag); break;
            case "resizeStart":
                _form.BeginResize(args["edge"]?.ToString() ?? "", Int(args["x"]), Int(args["y"]));
                break;
            case "resizeMove":
                _form.MoveResize(Int(args["x"]), Int(args["y"]));
                break;
            case "resizeEnd": _form.EndResize(); break;
        }
    }

    private static int Int(JsonNode? node) =>
        int.TryParse(node?.ToString(), out var v) ? v : 0;
}
