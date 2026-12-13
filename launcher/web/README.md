# S5A9Launcher.Web —— WebView2 富界面登录器

同一份业务逻辑（`LauncherService` + `S5A9Launcher.Core`）配两套视图：
WebView2 页面（`ui/`）与 WinForms 原生面板（`NativePanelForm`）。
**WebView2 运行时缺失或初始化失败时自动降级**到原生面板，不白屏、不崩。

## 一、目录

| 文件 | 作用 |
| --- | --- |
| `Program.cs` | 入口：`--web`（默认）/ `--native` / 启动参数、单实例、异常兜底 |
| `LauncherService.cs` | 视图无关业务层：登录、注册、改密、四端口探测、GM、启动游戏 |
| `Bridge.cs` | WebView2 ↔ 页面 的 `window.chrome.webview.postMessage` 桥（`{cmd,id,args}` → `{id,ok,data}`） |
| `State.cs` | 界面状态（服务器/端口/主题/公告…），落盘走 Core 的 `ClientConfig` |
| `LocalWebServer.cs` | 内置 `app.local` 静态服务器（15104），无 CDN，全部资源随包 |
| `WebLauncherForm.cs` | WebView2 宿主窗口（含证书指纹放行、降级判定） |
| `NativePanelForm.cs` | 降级用原生面板（同一份 `LauncherService`） |
| `GmWebForm.cs` | GM 工作台子窗口（WebView2，HTTPS + 指纹放行） |
| `S5A9Trust.cs` | 证书信任：指纹白名单、随包 CA、SslStream 探测 |
| `ui/` | 前端（`index.html` / `app.css` / `app.js` / `img/`），深色 + 浅色主题 |

## 二、构建 / 发布

```powershell
cd D:\deepseek work\launcher\S5A9Launcher.Web
dotnet build -c Release                       # 0 警告 0 错误
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish\single
pwsh -File ..\tools\sign_web.ps1 -Path publish\single\S5A9Launcher.Web.exe
```

发布目录里必须有 `s5a9-ca.crt`（随包 CA，见下）与 `ui/`。单文件产物解包目录默认在
`%LOCALAPPDATA%\Temp\.net\...`；若客户机 TEMP 不可写，`启动登录器.cmd` 会把
`DOTNET_BUNDLE_EXTRACT_BASE_DIR` 指到包旁 `.extract`，两条路都已实测。

## 三、HTTPS / 自签 CA 与指纹放行（23103 只收 TLS）

**现状**：GM 网页端口 `23103` 已切成 HTTPS + TLS 1.3，明文 `http://` 直接被服务端断连；
`gm_session` 带 `Secure`，并有 HSTS。服务端用的是自签证书。

- 签发者 `S5A9 Dev CA`，SAN = `IP <YOUR_HOST> / IP 127.0.0.1 / DNS localhost`，
  `notAfter = 2029-12-09T16:31:53Z`
- **叶子证书 DER 的 SHA-256**：`<TLS_LEAF_SHA256>`
- 这个指纹就是 `S5A9Trust.DefaultLeafSha256`（`S5A9Trust.cs:33`）。它是**证书内容**的摘要，
  不是公钥指纹，也不是序列号：

  ```powershell
  # 取指纹（服务端或任何能连到 23103 的机器）
  $c = (New-Object Net.Sockets.TcpClient '<YOUR_HOST>', 23103)
  $s = New-Object Net.Security.SslStream($c.GetStream(), $false, {$true})
  $s.AuthenticateAsClient('<YOUR_HOST>')
  $der = $s.RemoteCertificate.GetRawCertData()
  [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($der)).Replace('-','').ToLower()
  # 或 openssl：
  # openssl s_client -connect <YOUR_HOST>:23103 -servername <YOUR_HOST> </dev/null \
  #   | openssl x509 -outform der | openssl dgst -sha256
  ```

**放行规则（不是"一律放行"）**

1. WebView2 路径：`WebLauncherForm` 里挂 `CoreWebView2.ServerCertificateErrorDetected`，
   把服务器证书 DER 求 SHA-256 与期望指纹比对 —— 相同才 `AlwaysAllow`，并在页面顶部插一条黄色提示条
   「已按证书指纹放行自签 CA（S5A9 Dev CA）：<TLS_LEAF_SHA256>」；不同则 `Cancel`。
   **另外**：因为本机证书库里已装了 `S5A9 Dev CA`（`CurrentUser\Root` / `LocalMachine\Root`），
   WebView2 多数情况下**根本不会触发**这个事件，所以 `GmWebForm.OnLoad` 还会先做一次
   `S5A9Trust.ProbeTlsAsync()` 预检（SslStream + 随包 CA + SAN），预检不过就直接渲染「已阻止连接」页，
   连导航都不发起。
2. 降级面板路径：`NativePanelForm` 用自己的 HTTP 客户端，走 `S5A9Trust` 的
   「只信任随包 `s5a9-ca.crt` + 主机名/SAN 匹配」链校验（绝不用 `=> true` 回调）。
   CA 文件缺失时给红字「缺少 s5a9-ca.crt」，不静默失败。
3. 启动探测（服务端已就绪 / 游戏未运行 / 客户端已就绪）与四端口探测里 GM 一列，全部走 `https://`
   复用同一套 handler，日志与状态行都标注 `GM 23103(https)`。

**换证书要改哪里**

| 场景 | 改这里 |
| --- | --- |
| 只换叶子证书（CA 不变） | `S5A9Trust.DefaultLeafSha256`（`S5A9Trust.cs:33`）重新发布；或在 `brand.json` 里加 `"gmCertSha256": "<新指纹>"`；临时调试可用环境变量 `S5A9_GM_CERT_SHA256` |
| 换 CA | 把新的 `s5a9-ca.crt` 覆盖到 exe 同目录（生成器 `payload\` 里也有一份，见 `S5A9Gen\README.md`） |
| 换主机/端口 | `brand.json` 的 `host` / `gmPort`，生成器界面里也能改 |

期望指纹的优先级：**环境变量 `S5A9_GM_CERT_SHA256` > `brand.json:gmCertSha256` > 内置常量**。
证书对不上时界面会同时显示"期望指纹 / 实际指纹 / 期望来源"，方便判断是换了证书还是中间人。

## 四、验收脚本

| 作用 | 命令 |
| --- | --- |
| 五张界面截图（含窄窗口） | `python ..\tools\vweb_ui.py shots_vweb2.json` |
| GM 页面（HTTPS 放行） | `python ..\tools\vweb_ui.py steps_gm_https.json` |
| 指纹不匹配被阻止 | `python ..\tools\vweb_ui.py steps_gm_blocked.json` |
| 降级面板 + 四端口 | `python ..\tools\native_shot.py` |
| 登录 E2E 到选择角色 | `python ..\tools\vweb_ui.py e2e_https.json` |

> 注意：E2E 请把产物**拷到 `C:\ProgramData\...` 之类的普通目录再跑**，不要直接跑
> `bin\Release\...` 里的 exe —— 实测在部分机器上，从工作区路径启动的进程对
> `E:\BaiduNetdiskDownload\...` 的写入会被安全软件拦掉（目录类 ACL 正常，换路径即正常）。

## 五、签名：标准模式与 `--no-patch`（换机器出包必读）

本仓库的 Web 壳单文件由 `tools\sign_web.ps1` 用本机 `CN=S5A9 Studio` 证书签名，交付形态是
「自包含单文件 + `ui\` + `s5a9-ca.crt`」。生成器（`S5A9Gen`）把这份单文件当 payload 再打进品牌包，
两条路径的签名语义完全不同：

| 模式 | 做什么 | 需要证书 | 包内 exe vs payload |
| --- | --- | --- | --- |
| 标准（默认） | 打品牌图标 + 改版本信息 → 重新签名 | 要（`S5A9_SIGN_PFX` + `S5A9_SIGN_PWD`，或本机装证书） | 哈希**必然不同** |
| `--no-patch` / 界面勾选「保留原签名」 | 原样拷贝，不动资源 | 不要 | **逐字节相同**（且仍 `Valid`） |

- **不要试图给自包含单文件改资源**：`UpdateResource/EndUpdateResource` 会把 PE 镜像之后的 bundle
  整段截断（实测 49 MB → 9.9 MB），签名必然失效。品牌视觉一律走 `ui\brand.json`；
  任务栏图标由 `BrandIcon.cs` 在运行期读包里的 `app.ico`。
- 换机器出包：先设 `S5A9_SIGN_PFX` + `S5A9_SIGN_PWD`；拿不到证书就用 `--no-patch`，
  否则生成器直接报错中止（不产出 zip），避免发出「改过又签不上」的坏包。
- 自检断言：两个 exe 的 `Authenticode = Valid`；标准模式「签名证书 Subject 含 S5A9」；
  no-patch 模式「与 payload 逐字节一致」。`pack.json` 里记了 `noPatch` / `signature` 两个字段。
- 自己核一遍：

```powershell
Get-AuthenticodeSignature .\S5A9Launcher.Web.exe |
    Select-Object Status, @{n='Subject';e={$_.SignerCertificate.Subject}}
```

## 七、v1.13：GM 通道全程 HTTPS + 改密入口 + 错误文案中文化

- **GM API 基址**：GmClient（Core，链接自 S5A9Launcher\Program.cs）自 Ver1.10 起固定 https://host:port，TLS 信任走 GmTls（随包 s5a9-ca.crt 自定义链 + SAN + 叶子指纹），**没有** ServerCertificateCustomValidationCallback => true。
- **v1.13 新增**：Web 壳「修改密码」入口（登录卡右侧链接 → 弹窗 → changePassword → LauncherService.ChangePasswordAsync → GmClient.ChangePasswordFreshAsync，旧口令校验 + 每次重读 nonce/revision）。
- **错误文案三分**：S5A9Launcher.Core\GmErrors.cs 把底层英文翻成人话——
  - 连接被服务端中断 → 提示「23103 只接受 https，明文 http 会被直接断开」；
  - TLS/证书类 → 「证书校验失败 —— 随包 CA 不匹配或叶子指纹变了」；
  - 4xx/429 → 服务端 error 原文透传（如「该账号已存在…」）。
  原先会直接漏出 An error occurred while sending the request.。
- 版本：Web 壳 1.13.0.0（S5A9Launcher.Web.csproj 三处同步）；原生端保持 1.12（本轮未动）。

## v1.17 · 壁纸（清单驱动）+ 流式布局 + 只读客户端目录

### 壁纸清单
- 清单文件：`ui\img\wallpaper\wallpaper.json`，字段 `items[{file,thumb,title,tag,mode,safe,focus}]`。
  `file` 相对 `ui\img\`（形如 `wallpaper/01-guild-camp.jpg`），`thumb` 为缩略图（160×90）；
  `mode` 只认 `cover`/`contain`；`safe` 表示**登录卡该贴哪边**（`left`/`right`/`none`），
  主体在另一侧时不会被登录卡压住；`focus:true` 表示这张是「场景+人物」焦点图。
- 8 张全部来自客户端导出的真美术（`dist-assets\dnf-art\candidates`），1920×1080 JPEG q88：
  01-guild-camp 187,981 B / 02-night-goddess 229,879 / 03-guild-hall 227,841 / 04-fortress-gate 561,952 /
  05-guild-bazaar 379,610 / 06-culvert-night 360,252 / 07-mercenary-front 461,057 / 08-pvp-arena 468,457
  （合计 2,877,029 B ≈ 2.74 MB ≤ 5 MB，单张 ≤ 700 KB）；缩略图 8 张合计 32,971 B。
- 清单缺省/损坏：`loadWallpaperManifest()` 失败时 `wallList=[]`，壁纸层不启用，回退 `img/bg-dark.png`
  双主题大图，**不白屏**（`v16-strip-nofallback.png` 实测）。
- 偏好持久化：`%LOCALAPPDATA%\S5A9\ui.json` 的 `wallpaperOn`/`wallpaperName`（纯文件名）；
  首次启动会从 exe 同级的旧 `ui.json` 迁移一次。

### 底部壁纸条
- 标题栏「壁纸」按钮（`#btn-wall`）只做**打开/收起**（`toggleStrip`），不再是循环切换；
  条带 8 张缩略图，选中金描边 + 标题，滚轮横向滚，超过可视宽度才显示左右箭头。
- `#app.safe-left` 由壁纸的 `safe` 字段驱动：登录卡与品牌/信息卡整列对调。

### 流式布局与窗口尺寸
- `#app` 三行 grid（标题栏 / 主舞台 / 壁纸条），主舞台两列 `minmax(0,1fr) minmax(340px,452px)`；
  断点 `≤900 / 901–1200 / 1201–1600 / ≥1601` 与 `max-height:660`，卡片全部相对定位，无绝对定位叠加。
- 默认窗口 1440×900 居中，最小 960×680；`--ui-selfcheck` 会遍历
  800×600 / 1000×800 / 1280×800 / 1600×1000 / 1920×1080 / 2560×1440 六档，
  两两相交检测 + 横向溢出 + 出界检查，输出 `SELFCHECK PASS sizes=6 overlaps=0`，
  截图落 `shots\size-{w}x{h}.png`、几何落 `shots\geom-{w}x{h}.json`。

### 配置目录与只读客户端目录
- 配置/缓存统一在 `%LOCALAPPDATA%\S5A9\`（`s5a9-launcher-web.json`、`ui.json`、`WebView2`），
  exe 同级的旧文件首次启动自动迁移；可用 `S5A9_DATA_DIR` 覆盖。
- 客户端目录只读时不阻断登录：`GameLaunch` 的配置写失败降级为警告
  → 面板黄条「配置未保存（客户端目录不可写），本次启动不受影响：…」，ARAD 照常拉起
  （实测：`E:\BaiduNetdiskDownload\…\client.ini` 被拒 → 仍启动 ARAD pid 11744，日志同一行有记录）。

### 对比度实测（浅色 + 壁纸，`deploy\contrast_wall.py`）
| 位置 | 前景 | 背景实测 | 对比度 |
| --- | --- | --- | --- |
| 登录卡正文（账号行） | `--ink` #23190f | rgb(253,252,249) | **16.81 : 1** |
| 次要文字（服务器行 `--muted .78`） | rgb(81,73,63) | rgb(246,241,235) | **7.87 : 1** |
| 信息卡正文 | #23190f | rgb(246,243,236) | **15.57 : 1** |
| 信息卡日期（`--muted-2 .70`） | rgb(98,90,80) | rgb(244,240,232) | **5.96 : 1** |
| 登录按钮文字 | #120c06 | rgb(222,184,116) | **10.37 : 1** |
| 品牌金色大标题（44px，大字号口径） | `--gold` #6d4409 | rgb(184,176,160) | **3.93 : 1**（≥3:1 通过） |

浅色 + 壁纸时白蒙版用 `rgba(255,255,255,.72)`、面板 `--glass: rgba(255,252,246,.88)`；
深色 + 壁纸 `--glass: rgba(12,10,9,.78)`。开壁纸时金色标题压深到 `#6d4409`。

### 合成路径上的「点阵噪点」（v1.18 已修，根因不是抓屏）

现象：真实窗口里能看到白色/灰色点阵噪点（登录卡右侧竖带、左下角、状态栏上方），窗口移动时
噪点跟着走、相对位置不变 —— 说明页面真的这么渲染，不是抓屏残留。而 CDP Page.captureScreenshot
与 CapturePreviewAsync 都是干净的，因为那两条走软光栅，只有 GPU 合成路径才会把半透明渐变抖动出来。

根因（逐层二分确认）：
1. .bg-scan 的 repeating-linear-gradient（1px 条纹）与 .bg-grain 的 0.5px 点阵，非整数采样下被抖动成块状噪点；
2. 卡片玻璃 --glass 半透明（深色 .56 / 开壁纸 .78、浅色 .72），叠在壁纸上时合成器对渐变做 dithering，暗部显点阵；
3. .titlebar 横贯整条标题栏的 linear-gradient 同理；
4. .bg-glow 多层 radial-gradient 与 .bg-vignette 的 inset box-shadow(220px blur) 属同一类。

修法：
- .bg-scan / .bg-grain 停用；
- --glass 提到接近不透明（深色 .93、浅色 .95，含开壁纸的覆盖）；
- .titlebar 改纯色 rgba(0,0,0,.62)；
- 暖光 + 暗角预烘焙成 img/bg-deco-dark.png（281,817 B）/ img/bg-deco-light.png（221,930 B），运行时不算渐变。

验收纪律：UI 截图必须两种都出 —— deploy\gdi_test.ps1（CopyFromScreen 抓真实窗口，能看见合成问题）
配 CDP Page.captureScreenshot（页面像素）。只给 CDP 等于没验。ui\img\** 已确认全部不带 ICC，
libpng iCCP 警告与本次噪点无关。

