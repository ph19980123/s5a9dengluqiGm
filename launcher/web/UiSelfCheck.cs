// S5A9Launcher.Web —— 窗口尺寸自检（--ui-selfcheck）
// 在 6 档窗口尺寸下检查所有可见卡片 / 壁纸条是否相交、是否横向溢出，并把每档截图落到 shots\size-{w}x{h}.png。
// 另外做两组状态断言：
//   click-login-state           点「登录游戏」+ 长警告之后，关键块逐像素不动
//   wallpaper-switch-stability  10 张壁纸逐张切换，登录卡 / 信息卡 / 壁纸条逐像素不动（布局不镜像）
// 输出（同时也写进 shots\selfcheck.txt）：
//   SELFCHECK PASS sizes=6 overlaps=0
//   PASS wallpaper-switch-stability rects_equal=10/10
// 失败时打印每一对相交元素、溢出量与位移明细，退出码 1。

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using S5A9Launcher.Core;

namespace S5A9Launcher.Web;

internal static class UiSelfCheck
{
    private static readonly (int W, int H)[] Sizes =
    {
        (800, 600), (1000, 800), (1280, 800), (1600, 1000), (1920, 1080), (2560, 1440),
    };

    /// <summary>两两相交 + 横向溢出检测（只看可见的卡片 / 壁纸条 / 标题栏里拖拽区以外的块）。</summary>
    private const string ProbeJs = @"(() => {
  const pick = ['#login-card', '.brand', '#info-card', '#strip'];
  const out = [];
  const de = document.documentElement;
  for (const sel of pick) {
    document.querySelectorAll(sel).forEach((el) => {
      const cs = getComputedStyle(el);
      if (cs.display === 'none' || cs.visibility === 'hidden' || cs.opacity === '0') return;
      const r = el.getBoundingClientRect();
      if (r.width < 2 || r.height < 2) return;
      out.push({ k: (el.id ? '#' + el.id : '.' + el.className.split(' ')[0]), r: [r.left, r.top, r.right, r.bottom] });
    });
  }
  const pairs = [];
  for (let i = 0; i < out.length; i++) {
    for (let j = i + 1; j < out.length; j++) {
      const a = out[i].r, b = out[j].r;
      const ix = Math.min(a[2], b[2]) - Math.max(a[0], b[0]);
      const iy = Math.min(a[3], b[3]) - Math.max(a[1], b[1]);
      if (ix > 1 && iy > 1) pairs.push(out[i].k + ' × ' + out[j].k + ' (' + Math.round(ix) + '×' + Math.round(iy) + 'px)');
    }
  }
  const oob = out.filter((e) => e.r[2] > de.clientWidth + 1 || e.r[3] > de.clientHeight + 1).map((e) => e.k);
  const probeSel = ['#app', '#titlebar', '#stage', '.side', '.brand', '#login-card', '.lc-tabs', '.lc-body', '.pane', '.lamps', '#status-line', '#btn-main', '.lc-foot', '#strip', '#info-card'];
  const boxes = {};
  for (const sel of probeSel) {
    const el = document.querySelector(sel);
    if (!el) { boxes[sel] = null; continue; }
    const b = el.getBoundingClientRect();
    boxes[sel] = [Math.round(b.top), Math.round(b.height), Math.round(b.bottom)];
  }
  return JSON.stringify({
    vw: innerWidth, vh: innerHeight,
    scrollW: de.scrollWidth, clientW: de.clientWidth,
    overflowX: Math.max(0, de.scrollWidth - de.clientWidth),
    pairs, oob, boxes
  });
})()";

    /// <summary>
    /// 模拟「点击登录后服务端回了一条很长的警告」这一状态。
    /// 这条文案以前写在卡片内部，会把卡片列撑宽、把按钮顶出卡片（v1.18 已改成浮层）。
    /// 这里不改真实业务，只往状态浮标里塞同长度文案 + 给按钮加 loading 文案。
    /// </summary>
    private const string ClickLoginStateJs = @"(() => {
  const msg = ""配置未保存（客户端目录不可写），本次启动不受影响：Access to the path 'E:\\BaiduNetdiskDownload\\再战魔界-正式服客户端-20261203\\client.ini' is denied."";
  const el = document.querySelector('#status-line');
  if (el) { el.textContent = msg; el.className = 'status warn'; }
  const b = document.querySelector('#btn-main');
  if (b) { b.classList.add('is-busy'); const t = document.querySelector('#btn-main-text'); if (t) t.textContent = '正在拉起客户端…'; }
  return 'ok';
})()";

    /// <summary>
    /// v1.20 壁纸切换稳定性探针：读登录卡 / 信息卡 / 壁纸条的 getBoundingClientRect()。
    /// 切换壁纸只允许换背景图 —— 这三块的位置与尺寸必须逐像素不动（0px 误差）。
    /// </summary>
    private const string WallRectsJs = @"(() => {
  const pick = ['#login-card', '#info-card', '#strip'];
  const rects = {};
  for (const sel of pick) {
    const el = document.querySelector(sel);
    if (!el) { rects[sel] = null; continue; }
    const r = el.getBoundingClientRect();
    rects[sel] = [Math.round(r.left * 100) / 100, Math.round(r.top * 100) / 100,
                  Math.round(r.width * 100) / 100, Math.round(r.height * 100) / 100];
  }
  return JSON.stringify({ thumbs: document.querySelectorAll('#strip-track .thumb').length, rects: rects });
})()";

    /// <summary>点第 i 张壁纸缩略图 —— 等价于用户点击，走的就是 UI 自己的切换逻辑。</summary>
    private static string ClickWallpaperJs(int i) =>
        $"(() => {{ const t = document.querySelectorAll('#strip-track .thumb'); if (!t[{i}]) return 'none'; t[{i}].click(); return 'ok'; }})()";

    public static async Task<int> RunAsync(WebLauncherForm form)
    {
        var shots = Path.Combine(AppPaths.BaseDir, "shots");
        Directory.CreateDirectory(shots);
        var lines = new List<string>();
        var failures = new List<string>();
        var details = new List<string>();
        var overlapTotal = 0;
        var core = form.Core;
        if (core is null)
        {
            lines.Add("SELFCHECK FAIL 原因=WebView2 未就绪");
            Write(shots, lines);
            return 1;
        }

        form.BeginInvoke(new Action(() =>
        {
            form.MinimumSize = Size.Empty;      // 自检要压到 800×600，临时放开最小尺寸
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-4000, -4000);
        }));

        foreach (var (w, h) in Sizes)
        {
            form.BeginInvoke(new Action(() => form.Size = new Size(w, h)));
            await Task.Delay(520);
            await Task.Delay(120);
            try
            {
                var raw = await core.ExecuteScriptAsync(ProbeJs);
                var json = JsonSerializer.Deserialize<string>(raw) ?? "{}";
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                int vw = root.GetProperty("vw").GetInt32();
                int vh = root.GetProperty("vh").GetInt32();
                int overflow = root.GetProperty("overflowX").GetInt32();
                var pairs = new List<string>();
                foreach (var p in root.GetProperty("pairs").EnumerateArray()) pairs.Add(p.GetString() ?? "");
                var oob = new List<string>();
                foreach (var p in root.GetProperty("oob").EnumerateArray()) oob.Add(p.GetString() ?? "");

                var png = Path.Combine(shots, $"size-{w}x{h}.png");
                await using (var fs = File.Create(png))
                {
                    await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                }

                try { File.WriteAllText(Path.Combine(shots, String.Format("geom-{0}x{1}.json", w, h)), json, new UTF8Encoding(false)); } catch { }
                var ok = pairs.Count == 0 && overflow == 0 && oob.Count == 0;
                // —— click-login-state：点「登录游戏」+ 长警告 之后，布局必须逐像素不动 ——
                try
                {
                    await core.ExecuteScriptAsync(ClickLoginStateJs);
                    await Task.Delay(140);
                    var raw2 = await core.ExecuteScriptAsync(ProbeJs);
                    var json2 = JsonSerializer.Deserialize<string>(raw2) ?? "{}";
                    using var doc2 = JsonDocument.Parse(json2);
                    var root2 = doc2.RootElement;
                    int overflow2 = root2.GetProperty("overflowX").GetInt32();
                    var pairs2 = new List<string>();
                    foreach (var p in root2.GetProperty("pairs").EnumerateArray()) pairs2.Add(p.GetString() ?? "");
                    var oob2 = new List<string>();
                    foreach (var p in root2.GetProperty("oob").EnumerateArray()) oob2.Add(p.GetString() ?? "");

                    // 关键块位移检测：与 idle 相比，卡片/按钮/壁纸条/信息卡 必须一模一样
                    var b0 = root.GetProperty("boxes");
                    var b1 = root2.GetProperty("boxes");
                    var moved = new List<string>();
                    foreach (var key in new[] { "#login-card", "#btn-main", "#strip", "#info-card", "#titlebar" })
                    {
                        var a0 = b0.TryGetProperty(key, out var v0) ? v0.GetRawText() : "null";
                        var a1 = b1.TryGetProperty(key, out var v1) ? v1.GetRawText() : "null";
                        if (a0 != a1) moved.Add(key + " " + a0 + " -> " + a1);
                    }

                    var png2 = Path.Combine(shots, $"size-{w}x{h}-click-login-state.png");
                    await using (var fs2 = File.Create(png2))
                    {
                        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs2);
                    }

                    var ok2 = pairs2.Count == 0 && overflow2 == 0 && oob2.Count == 0 && moved.Count == 0;
                    overlapTotal += pairs2.Count;
                    var sline2 = $"  click-login-state {w}x{h} -> 相交 {pairs2.Count} 溢出 {overflow2}px 出界 {oob2.Count} 位移 {moved.Count} {(ok2 ? "OK" : "FAIL")} 图 shots/size-{w}x{h}-click-login-state.png";
                    lines.Add(sline2);
                    details.Add(sline2);
                    if (!ok2)
                    {
                        foreach (var p in pairs2) failures.Add($"click-login-state {w}x{h} 相交：{p}");
                        if (overflow2 > 0) failures.Add($"click-login-state {w}x{h} 横向溢出 {overflow2}px");
                        if (oob2.Count > 0) failures.Add($"click-login-state {w}x{h} 超出视口：{string.Join(",", oob2)}");
                        foreach (var m in moved) failures.Add($"click-login-state {w}x{h} 关键块位移：{m}");
                    }

                    // 还原状态，避免影响下一次循环
                    await core.ExecuteScriptAsync("(() => { const el = document.querySelector('#status-line'); if (el) { el.textContent = '服务端已就绪，可以登录'; el.className = 'status ok'; } const b = document.querySelector('#btn-main'); if (b) b.classList.remove('is-busy'); const t = document.querySelector('#btn-main-text'); if (t) t.textContent = '登录游戏'; return 'reset'; })()");
                    await Task.Delay(80);
                }
                catch (Exception ex2)
                {
                    failures.Add($"click-login-state {w}x{h} 断言异常：{ex2.Message}");
                }
                overlapTotal += pairs.Count;
                var sline = $"  {w}x{h} -> 视口 {vw}x{vh} 相交 {pairs.Count} 溢出 {overflow}px 出界 {oob.Count} {(ok ? "OK" : "FAIL")} 图 shots/size-{w}x{h}.png";
                lines.Add(sline);
                details.Add(sline);
                if (!ok)
                {
                    foreach (var p in pairs) { failures.Add($"{w}x{h} 相交：{p}"); details.Add($"  {w}x{h} 相交：{p}"); }
                    if (overflow > 0) failures.Add($"{w}x{h} 横向溢出 {overflow}px");
                    if (oob.Count > 0) failures.Add($"{w}x{h} 超出视口：{string.Join(",", oob)}");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{w}x{h} 自检异常：{ex.Message}");
                var eline = $"  {w}x{h} -> 异常 {ex.Message}";
                lines.Add(eline);
                details.Add(eline);
            }
        }

        // —— wallpaper-switch-stability：10 张壁纸逐张切换，三块布局必须与第 1 张完全一致（误差 0px） ——
        // 投诉复现：「选择壁纸有些在左边有些在右边」——老实现按清单 safe 把整个布局左右镜像，这里把
        // 每一张都点一遍，读 #login-card / #info-card / #strip 的 getBoundingClientRect()，一张都不许动。
        try
        {
            form.BeginInvoke(new Action(() => form.Size = new Size(1600, 1000)));
            await Task.Delay(560);
            var probe0 = await core.ExecuteScriptAsync(WallRectsJs);
            using var docW = JsonDocument.Parse(JsonSerializer.Deserialize<string>(probe0) ?? "{}");
            int thumbs = docW.RootElement.TryGetProperty("thumbs", out var tv) ? tv.GetInt32() : 0;
            if (thumbs < 2)
            {
                failures.Add($"wallpaper-switch-stability 缩略图数量异常 thumbs={thumbs}（壁纸清单没加载？）");
                var wl0 = $"  wallpaper-switch-stability -> FAIL thumbs={thumbs}";
                lines.Add(wl0);
                details.Add(wl0);
            }
            else
            {
                var baseRects = ReadRects(docW.RootElement);
                var keys = new[] { "#login-card", "#info-card", "#strip" };
                var axes = new[] { "left", "top", "width", "height" };
                int equal = 0;
                for (int i = 0; i < thumbs; i++)
                {
                    await core.ExecuteScriptAsync(ClickWallpaperJs(i));
                    await Task.Delay(260);   // 只等背景图解码；布局与图片无关
                    var rawW = await core.ExecuteScriptAsync(WallRectsJs);
                    var curRects = new Dictionary<string, double[]?>();
                    using (var docI = JsonDocument.Parse(JsonSerializer.Deserialize<string>(rawW) ?? "{}"))
                    {
                        curRects = ReadRects(docI.RootElement);
                    }
                    var moved = new List<string>();
                    foreach (var sel in keys)
                    {
                        baseRects.TryGetValue(sel, out var a);
                        curRects.TryGetValue(sel, out var b);
                        if (a is null || b is null) { moved.Add($"{sel} rect 读不到"); continue; }
                        for (int k = 0; k < 4; k++)
                        {
                            double d = Math.Round(b[k] - a[k], 2);
                            if (Math.Abs(d) > 0.001)
                                moved.Add($"{sel} {axes[k]} {a[k]} -> {b[k]}（位移 {d:+0.00;-0.00;0.00}px）");
                        }
                    }
                    if (moved.Count == 0)
                    {
                        equal++;
                    }
                    else
                    {
                        var mline = $"  第 {i + 1} 张壁纸 -> 位移 {moved.Count} 项：{string.Join("；", moved)}";
                        lines.Add(mline);
                        details.Add(Ascii(mline));
                        failures.Add($"wallpaper-switch-stability 第 {i + 1} 张壁纸位移：{string.Join("；", moved)}");
                    }
                }
                bool wpOk = equal == thumbs && thumbs >= 10;
                var wline = (wpOk ? "PASS" : "FAIL") + $" wallpaper-switch-stability rects_equal={equal}/{thumbs}";
                lines.Add(wline);
                details.Add(wline);
                if (!wpOk && equal == thumbs)
                    failures.Add($"wallpaper-switch-stability 壁纸张数不足：{thumbs} 张（要求 10 张）");
                // 还原到第 1 张，别把自检的状态留给用户
                await core.ExecuteScriptAsync(ClickWallpaperJs(0));
                await Task.Delay(160);
            }
        }
        catch (Exception exw)
        {
            failures.Add($"wallpaper-switch-stability 断言异常：{exw.Message}");
            var wline2 = $"FAIL wallpaper-switch-stability 原因={exw.Message}";
            lines.Add(wline2);
            details.Add(Ascii(wline2));
        }

        // v2.0.1：改密错误文案分型断言 —— 「账号在线」与「版本已改变」两条必须分得开，
        // 且"在线"那条不能再出现 revision 字样（用户报的正是这个错）。
        try
        {
            const string rawOnline = "账号在线或正在处理其他操作，请退出账号后重新读取";
            const string rawVersion = "账号版本已改变（revision 不一致），请重新读取账号列表后重试";
            var tOnline = S5A9Launcher.Core.GmErrors.Humanize(rawOnline);
            var tVersion = S5A9Launcher.Core.GmErrors.Humanize(rawVersion);
            bool distinct = !string.Equals(tOnline, tVersion, StringComparison.Ordinal);
            bool onlineOk = tOnline.Contains("正在游戏中", StringComparison.Ordinal) && !tOnline.Contains("revision", StringComparison.Ordinal);
            bool versionOk = tVersion.Contains("版本已改变", StringComparison.Ordinal) && !tVersion.Contains("正在游戏中", StringComparison.Ordinal);
            bool gok = distinct && onlineOk && versionOk;
            lines.Add((gok ? "PASS" : "FAIL") + $" gm-error-classify online=\"{tOnline}\" version=\"{tVersion}\"");
            details.Add((gok ? "PASS" : "FAIL") + $" gm-error-classify distinct={distinct} online_has_in_game={onlineOk} version_has_revision={versionOk}");
            if (!gok) failures.Add($"gm-error-classify 文案分型失败：online={tOnline} / version={tVersion}");
        }
        catch (Exception exg)
        {
            failures.Add($"gm-error-classify 断言异常：{exg.Message}");
        }

        // v2.1.0：设置精简 + 已删两行的 DOM 断言 —— 设置里不许再有 host/port/footer 控件，
        // 主界面不许再出现「服务器 …·频道 …/游戏 …」与「本地服务端·自动起服/关服」两行。
        try
        {
            const string settingsJs = @"(() => {
  if (typeof openSettings === 'function') openSettings();
  const vis = (e) => e && e.offsetParent !== null;
  const box = [...document.querySelectorAll('.modal')].filter(vis)[0] || null;
  const ids = box ? [...box.querySelectorAll('input,select,textarea')].filter(vis).map((e) => e.id || e.name || e.type) : [];
  const rows = box ? [...box.querySelectorAll('.set-k,.fl,.lbl,.lab,label')].filter(vis).map((e) => (e.textContent || '').trim()).filter(Boolean) : [];
  return JSON.stringify({ modal: !!box, ids: ids, rows: rows });
})()";
            var rawS = await core.ExecuteScriptAsync(settingsJs);
            using (var docS = JsonDocument.Parse(JsonSerializer.Deserialize<string>(rawS) ?? "{}"))
            {
                var root = docS.RootElement;
                bool hasModal = root.TryGetProperty("modal", out var mv) && mv.GetBoolean();
                var ids = new List<string>();
                if (root.TryGetProperty("ids", out var ia))
                    foreach (var e in ia.EnumerateArray()) ids.Add(e.GetString() ?? "");
                var rows = new List<string>();
                if (root.TryGetProperty("rows", out var ra))
                    foreach (var e in ra.EnumerateArray()) rows.Add(e.GetString() ?? "");
                int badIds = 0;
                foreach (var x in ids) if (!string.Equals(x, "set-dir", StringComparison.Ordinal)) badIds++;
                int badRows = 0;
                foreach (var x in rows)
                    if (x.Contains("服务器地址", StringComparison.Ordinal) || x.Contains("端口", StringComparison.Ordinal) || x.Contains("底部说明", StringComparison.Ordinal)) badRows++;
                bool slimOk = hasModal && ids.Count == 1 && ids[0] == "set-dir" && badRows == 0;
                var sline = (slimOk ? "PASS" : "FAIL") + $" settings-slim ids=[{string.Join(",", ids.ToArray())}] rows=[{string.Join(",", rows.ToArray())}]";
                var cline = (slimOk ? "PASS" : "FAIL") + $" settings-slim extra_ids={badIds} bad_rows={badRows}";
                lines.Add(sline);
                details.Add(cline);
                if (!slimOk) failures.Add($"settings-slim 设置弹窗仍有 host/port/footer 控件：ids=[{string.Join(",", ids.ToArray())}] rows=[{string.Join(",", rows.ToArray())}]");
            }
            await core.ExecuteScriptAsync("(() => { const c = document.getElementById('btn-settings-cancel'); if (c) c.click(); return 1; })()");
            await Task.Delay(150);

            const string bodyJs = @"(() => {
  const body = document.body.innerText || '';
  return JSON.stringify({
    srv: !!document.querySelector('#srv-line'),
    foot: !!document.querySelector('#lc-foot'),
    host: body.includes('<YOUR_HOST>'),
    autostart: body.includes('打开登录器自动起服')
  });
})()";
            var rawB = await core.ExecuteScriptAsync(bodyJs);
            using (var docB = JsonDocument.Parse(JsonSerializer.Deserialize<string>(rawB) ?? "{}"))
            {
                var root = docB.RootElement;
                bool srv = root.TryGetProperty("srv", out var s1) && s1.GetBoolean();
                bool foot = root.TryGetProperty("foot", out var s2) && s2.GetBoolean();
                bool hostTxt = root.TryGetProperty("host", out var s3) && s3.GetBoolean();
                bool autoTxt = root.TryGetProperty("autostart", out var s4) && s4.GetBoolean();
                bool noLine = !srv && !foot && !hostTxt && !autoTxt;
                var nline = (noLine ? "PASS" : "FAIL") + $" no-addr-lines srv_line={srv} lc_foot={foot} host_text={hostTxt} autostart_text={autoTxt}";
                lines.Add(nline);
                details.Add(nline);
                if (!noLine) failures.Add($"no-addr-lines 主界面仍有服务器/端口行：srv_line={srv} lc_foot={foot} host_text={hostTxt} autostart_text={autoTxt}");
            }
        }
        catch (Exception exs)
        {
            failures.Add($"settings-slim/no-addr-lines 断言异常：{exs.Message}");
        }

        // v2.1.1：register-disabled-state —— launcher.json 里 register.enabled=false 时，
        // 注册段必须置灰不可点、点了只弹一行提示、且一个注册请求都不许发出去。
        try
        {
            var svc = form.Svc;
            var saved = svc.RegPolicy;
            svc.OverrideRegisterPolicy(new RegisterPolicy
            {
                Enabled = false,
                MinAccount = saved.MinAccount,
                MaxAccount = saved.MaxAccount,
                MinPassword = saved.MinPassword,
                MaxPassword = saved.MaxPassword,
                Hint = "",
                Source = saved.Source,
            });

            // 注意：CoreWebView2.ExecuteScriptAsync 不会 await Promise（返回 Promise 会序列化成 {}），
            // 所以这里拆成「同步启动 + 同步轮询」两段，绝不能写成 (async () => {...})() 直接取返回值。
            const string regStartJs = @"(() => {
  if (!window.__regPatched) {
    const orig = window.call;
    window.call = function (c, a, t) { if (c === 'register') window.__regCalls = (window.__regCalls || 0) + 1; return orig(c, a, t); };
    window.__regPatched = true;
  }
  window.__regCalls = 0;
  window.__regDone = false;
  window.__regResult = null;
  call('getState').then((s) => {
    applyState(s);
    const seg = document.getElementById('seg-reg');
    const hint = document.getElementById('err-register-hint');
    const before = mode;
    if (seg) seg.click();
    setTimeout(() => {
      const toasts = [...document.querySelectorAll('#toasts .toast')].map((e) => (e.textContent || '').trim());
      window.__regResult = JSON.stringify({
        enabled: !!(state && state.register && state.register.enabled),
        off: seg ? seg.classList.contains('off') : false,
        aria: seg ? seg.getAttribute('aria-disabled') : '',
        modeBefore: before,
        mode: mode,
        hint: (hint ? hint.textContent : '').trim(),
        hintShown: hint ? hint.classList.contains('on') : false,
        calls: window.__regCalls || 0,
        toasts: toasts
      });
      window.__regDone = true;
    }, 320);
  }).catch((e) => { window.__regResult = JSON.stringify({ error: String(e) }); window.__regDone = true; });
  return 'started';
})()";

            await core.ExecuteScriptAsync(regStartJs);
            string? rawR = null;
            for (var i = 0; i < 30 && rawR is null; i++)
            {
                await Task.Delay(150);
                var poll = await core.ExecuteScriptAsync("(window.__regDone && window.__regResult) ? window.__regResult : null");
                if (string.IsNullOrEmpty(poll) || poll == "null") continue;
                rawR = JsonSerializer.Deserialize<string>(poll);
            }
            rawR ??= "{}";
            // 证据图：注册段置灰 + 点击后的提示条（与日志一起作为验收材料）
            try
            {
                var pngReg = Path.Combine(shots, "register-disabled.png");
                await using (var fsReg = File.Create(pngReg))
                    await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fsReg);
            }
            catch { }
            using (var docR = JsonDocument.Parse(rawR))
            {
                var r = docR.RootElement;
                bool regEnabled = r.TryGetProperty("enabled", out var e1) && e1.GetBoolean();
                bool regOff = r.TryGetProperty("off", out var e2) && e2.GetBoolean();
                string aria = r.TryGetProperty("aria", out var e3) ? (e3.GetString() ?? "") : "";
                string modeNow = r.TryGetProperty("mode", out var e4) ? (e4.GetString() ?? "") : "";
                bool hintShown = r.TryGetProperty("hintShown", out var e5) && e5.GetBoolean();
                int calls = r.TryGetProperty("calls", out var e6) ? e6.GetInt32() : -1;
                string hintTxt = r.TryGetProperty("hint", out var e7) ? (e7.GetString() ?? "") : "";
                var toasts = new List<string>();
                if (r.TryGetProperty("toasts", out var ta))
                    foreach (var t in ta.EnumerateArray()) toasts.Add(t.GetString() ?? "");
                bool toastOk = toasts.Exists((x) => x == RegisterPolicy.ClosedHint);

                bool regOk = !regEnabled && regOff && aria == "true" && modeNow == "login"
                             && calls == 0 && hintShown && hintTxt == RegisterPolicy.ClosedHint && toastOk;
                lines.Add((regOk ? "PASS" : "FAIL")
                          + $" register-disabled-state off={regOff} aria={aria} mode={modeNow} calls={calls} hint_shown={hintShown}");
                details.Add((regOk ? "PASS" : "FAIL")
                            + $" register-disabled-state hint=\"{hintTxt}\" toasts=[{string.Join("|", toasts.ToArray())}]");
                if (!regOk)
                    failures.Add($"register-disabled-state 关闭注册后仍可点/仍有请求：enabled={regEnabled} off={regOff} aria={aria} mode={modeNow} 注册请求={calls} hint=\"{hintTxt}\" toast={toastOk}");
            }

            // 还原策略并刷新界面，别影响后面的截图与其它断言
            svc.OverrideRegisterPolicy(saved);
            await core.ExecuteScriptAsync("(() => { call('getState').then((s) => applyState(s)); return 1; })()");
            await Task.Delay(200);
        }
        catch (Exception exr)
        {
            failures.Add($"register-disabled-state 断言异常：{exr.Message}");
        }

        if (failures.Count == 0)
        {
            lines.Add($"SELFCHECK PASS sizes={Sizes.Length} states=2 overlaps=0 (含 click-login-state)");
        }
        else
        {
            lines.Add($"SELFCHECK FAIL sizes={Sizes.Length} issues={failures.Count}");
            foreach (var f in failures) lines.Add("  - " + f);
        }

        Write(shots, lines);
        // 控制台只打 ASCII：重定向到文件时不受代码页影响（中文细节在 shots\selfcheck.txt 里）
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        var ascii = new List<string>
        {
            (failures.Count == 0 ? "SELFCHECK PASS" : "SELFCHECK FAIL")
                + $" sizes={Sizes.Length} states=2 overlaps={overlapTotal}",
        };
        foreach (var l in details) ascii.Add(Ascii(l));
        foreach (var a in ascii) Console.WriteLine(a);
        Log.Write("UI 自检：" + string.Join(" | ", lines));
        return failures.Count == 0 ? 0 : 1;
    }

    /// <summary>把中文提示转成 ASCII 只能表达的同一句话（控制台/管道友好）。</summary>
    /// <summary>把 WallRectsJs 返回的 rects 读成 sel -> [left, top, width, height]（读不到存 null）。</summary>
    private static Dictionary<string, double[]?> ReadRects(JsonElement root)
    {
        var res = new Dictionary<string, double[]?>(StringComparer.Ordinal);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("rects", out var rects)
            || rects.ValueKind != JsonValueKind.Object)
            return res;
        foreach (var p in rects.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.Array)
            {
                res[p.Name] = null;
                continue;
            }
            var arr = new double[4];
            int n = 0;
            foreach (var v in p.Value.EnumerateArray())
            {
                if (n >= 4) break;
                arr[n++] = v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
            }
            res[p.Name] = n == 4 ? arr : null;
        }
        return res;
    }

    private static string Ascii(string s)
    {
        return s
            .Replace("相交", "overlap").Replace("溢出", "overflow").Replace("出界", "out-of-view")
            .Replace("异常", "error").Replace("超出视口：", "out-of-view: ").Replace("视口", "viewport")
            .Replace("→", "->").Replace("图 ", "shot=").Replace("横向", "horizontal")
            .Replace("原因=", "reason=").Replace("；", "; ");
    }

    private static void Write(string dir, List<string> lines)
    {
        try { File.WriteAllText(Path.Combine(dir, "selfcheck.txt"), string.Join(Environment.NewLine, lines) + Environment.NewLine, new UTF8Encoding(false)); }
        catch (Exception ex) { Log.Error("写 selfcheck.txt 失败", ex); }
    }
}
