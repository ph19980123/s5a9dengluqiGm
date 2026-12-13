# S5A9 登录器（带启动票据）· Ver1.15 — 使用、接口契约与原理

> 目标自建服：`<YOUR_HOST>`（channel `15100` / game `15101` / 客户端内嵌网页 `15104` / GM 工作台 `23103`）
> 版本：`Ver1.15.4`（exe **49,384,000 字节**，win-x64 单文件，自包含运行时）
> 指纹：`08DDFC952D324817801B78BDE264DA9B93CA1760544BD8D338675A8759D88BBC`（随包 `s5a9-ca.crt` 1,566 字节）
> 三处一致（另加一份自安装副本，共四份同哈希）：`publish\S5A9Launcher.exe`、`bin\Release\net10.0-windows\win-x64\S5A9Launcher.exe`、客户端目录 `S5A9Launcher.exe`、`%LOCALAPPDATA%\S5A9\S5A9Launcher.exe`
> 签名：`Get-AuthenticodeSignature` = `Valid`，发行商 `CN=S5A9 Studio`（指纹 `<SIGN_CERT_THUMBPRINT>`）

## 令牌（Ver1.7 起只有一套：注册令牌）

| 项 | 结论 |
|---|---|
| 登录器里存什么 | **只有注册令牌**（`<REGISTER_TOKEN>`，40 位）。`GM 设置` 里默认**明文可见** + `复制` 按钮，落 `s5a9-launcher-ui.json` 的 `registerToken` |
| 全权令牌 | **已移除**：界面输入框、`显示` 勾选、`验全权` 按钮、`Program.DefaultGmToken` 常量、`GmClient` 的 `registerScope=false` 分支与「打开 GM 工作台请用全权令牌」这类话术全部清掉 |
| 注册令牌能干什么 | 只有三件事：`GET /api/accounts?account=X`（单账号查询，顺带发一次性 `nonce`）、`POST /api/accounts/register`、`POST /api/accounts/password`（**必须带 `oldPassword` + 一次性 `nonce`**，否则 400）；其它任何 `/api/*`、`/gm/*` 一律 **403**（`GM 设置` 里的 `验注册` 会故意 `POST /api/kick` 反证 403） |
| GM 工作台怎么进 | `GM 网页` 打开干净地址 `https://<host>:23103/gm/`（Ver1.10 起 23103 只讲 HTTPS，明文会被服务端直接断连），用**管理员用户名 + 口令**在浏览器里登录（挑战-响应，口令不出浏览器）。口令由服务端 `--gm-admin-set-password` 设置，**不随登录器分发、不存在登录器配置里** |
| 旧配置兼容 | 读到历史 `gmToken` 键 → **忽略并删除**（不报错）；首次运行 `registerToken` 为空 → 自动填入 `DefaultRegisterToken` |

## Ver1.8 变更摘要（相对 Ver1.7）

| # | 变更 | 要点 |
|---|---|---|
| 1 | **改密必须证明知道旧口令**（堵账号劫持） | ① 客户端先向 `15101` 做一次**原生握手**验旧口令，失败即弹「旧密码不正确」，**不发任何写请求**；② 通过后重读账号拿**一次性 `nonce`**，带 `oldPassword` + `nonce` + `revision` 提交；③ 服务端再校验一次（第二道防线），缺/错 `oldPassword` → `400`。背景：Ver1.7 的改密**从不校验旧口令**，任何人用内嵌注册令牌 + 公开的 `revision` 就能改任意账号口令 |
| 2 | **本机口令 DPAPI 密文落盘** | `s5a9-launcher-ui.json` 的 `password` 不再是明文，改为 `dpapi:v1:<base64>`（`ProtectedData.Protect`，`CurrentUser` 作用域 + 固定熵）；旧明文配置**启动时自动迁移**并回写 |
| 3 | **GM 端口统一 23103** | `launcher.json` 里遗留的 `server.gmPort: 23102`（安全组已关）在加载时归一为 `23103`，保存后写回；UI 输入框 / `launcher.json` / `GM 网页` 跳转三处一致 |
| 4 | **可测性** | 所有自绘控件补 `AccessibleName`（清单见「4.3」）；自绘按钮新增 `CreateAccessibilityInstance` → 暴露 `PushButton` 角色 + 默认动作「按下」（进程内可枚举、可点） |
| 5 | **无人值守自测** | 新增 `tools\verify-v18.ps1`（幂等，可重复跑）与 exe 内置 CLI：`--version` / `--ui-selfcheck` / `--auth-check` / `--gm-contract` / `--change-pw` |
| 6 | 版本号 | `AssemblyVersion` / `FileVersion` = `1.8.0.0`，窗口标题 `Ver1.8` |

## Ver1.9 变更摘要（相对 Ver1.8）

| # | 变更 | 要点 |
|---|---|---|
| 1 | **主登录器内置「生成登录器」按钮** | 「操作」卡片第二行第 4 个按钮 `genBtn`（476,84,110,30，深色描边次级样式）。点击 → `ResolveGeneratorPath()` 按顺序找 `S5A9Gen.exe` → `Process.Start` 拉起；找不到**红字报错并回显已尝试的路径**（不静默失败）。查找顺序见「三、3.4」 |
| 2 | **生成器用 CreateProcess 直启** | 原先 `UseShellExecute=true` 在受限环境下对**确实存在**的 exe 也报 `The system cannot find the file specified`（ShellExecute 没有可用的关联上下文）；改为 `UseShellExecute=false` + `WorkingDirectory=生成器目录`，实测可稳定拉起 |
| 3 | **CLI 输出统一 UTF-8** | `--auth-check` / `--gm-contract` / `--change-pw` / `--ui-selfcheck` / `--version` 的 stdout 先设 `Console.OutputEncoding = UTF8`，PowerShell（UTF-8 解码）与 `--out=` 文件同一编码，中文不再出现 `����` 乱码 |
| 4 | **`--ui-selfcheck` 容忍只读 TEMP** | 自检原本在 `StartupHooks.PrepareTemp()` 之前跑 `EnableVisualStyles()`，在只读 TEMP 环境抛 `UnauthorizedAccessException: …\Temp\<rand>.<ext>`（文件名来自 WinForms `ThemingScope` 的 `Path.GetRandomFileName()`）。现在自检先 `PrepareTemp()` 并各自 try/catch，失败打印 `UICHECK WARN EnableVisualStyles 被忽略：…` 后继续 |
| 5 | **控件清单 13 → 14 项** | 新增 `genBtn`；`--ui-selfcheck` 输出 `required=14 found=14 missing=-` |
| 6 | 版本号 | `Version` / `FileVersion` = `1.9.0.0`，窗口标题 `Ver1.9`，页脚「v1.9 待办」 |

## Ver1.15 变更摘要（相对 Ver1.12）

玩家被服务器重启踢下线时，不再只看到裸的 `-1`：**登录器在握手阶段就拦住**，把"服务器维护/暂时离线"讲清楚。

| # | 改动 | 落点 |
|---|---|---|
| 1 | **开机门禁**：启动时与每次点「开始游戏」前，TCP 3s 探测 `host:15100`（登录）与 `host:15101`（游戏），任一不通即判定不可启动 | `NetState.cs → NetGate.EvaluateAsync()`（全项目唯一 TCP 探测实现） |
| 2 | **不可启动时**：「开始游戏」置灰不可点、文案变 `开始游戏（暂不可用）`；点了弹 `服务器维护中或暂时离线，游戏无法启动。` + 第二行给细节（`登录 15100 / 游戏 15101 全部不通`、`游戏端口 15101 不通`、`登录端口 15100 不通`）+ **重试**按钮，重试就地重跑门禁 | `LauncherForm.Play()` / `ApplyGateAsync()` |
| 3 | **服务端状态灯**：`客户端` 卡片右侧新增第三枚灯（AccessibleName `serverState`）：在线 → `服务端：在线 15100/15101`（绿）、维护 → `服务端：维护中`（黄）、不可达 → `服务端不可达`（灰） | `BuildUi()` / `ApplyGateAsync()` |
| 4 | **维护公告轮询**：15s 一次拉 `https://<host>:<gmPort>/launcher/notice.json`（**唯一允许不带令牌的接口**），失败静默重试、不刷日志 | `LauncherNotice.FetchAsync()` |
| 5 | **维护黄条**：`maintenance.enabled=true` → 顶部黄条 `维护中：<message>（预计 HH:mm 恢复，剩余 N 分）`，每秒刷新倒计时；**同时禁止启动游戏**（端口通也拦，因为可能正在准备停机） | `_maintBanner` / `_tickTimer` |
| 6 | **被踢后的提示**：ARAD 退出码 `-1 / 4294967295 / 1` → 日志与状态行 `客户端已断开（可能是服务器重启维护，请等提示消失后重试）`，**不弹红色错误框**；维护中则以维护文案优先 | `OnAradExited()` |
| 7 | **可测性**：`--sim-offline` / `--sim-online` / `--notice-file=<路径>`（只影响"能不能开游戏"与公告来源，不碰业务逻辑）；新增 CLI `--gate-check`（0=可玩 / 2=被拦）、`--notice-check` | `Program.cs` / CLI |
| 8 | 控件清单 required 16→**18**（新增 `serverState`、`maintBannerLabel`） | `--ui-selfcheck` |
| 9 | 版本号 | Version/FileVersion = **1.15.4.0**，窗口标题 `Ver1.15.4` |
| 10 | **开机口令校验（1.15.4）**：点「开始游戏」在账号存在性预检通过后、生成票据前，用 15101 原生握手在线校验口令；口令错 → 红字 + 弹窗「账号或密码不正确，请检查后重试。」并 **提前 return（不产生 ARAD 进程）**；网络类失败（超时/不可达）只黄条提醒、放行，不拦玩家 | `LauncherForm.Play()` → `Core.NativeAuth.Check(host, gamePort > 0 ? gamePort : 15101, account, password, 8000)` |
## Ver1.12 变更摘要（相对 Ver1.11）

把用户最早的原始需求补完：**在主登录器上直接点一个按钮，就能生成「上面这种界面」的登录器**（PATCH-生成按钮.md 的补丁稿**已合入**，见本节与「十五」）。

| # | 改动 | 落点 |
|---|---|---|
| 1 | **生成登录器 按钮挂到主界面**（沿用 v1.9 起就有的 genBtn，位于「操作」卡片第二排第 4 个；AccessibleName=生成登录器，UIA 可按名点） | Program.cs BuildUi() 的 Btn(_btnGen, "生成登录器", …) |
| 2 | **查找顺序新口径**：launcher.json → generator.path（兼容旧键 generatorPath / client.generatorPath）优先；否则同目录 → 逐级上溯 7 层（每层 S5A9Gen.exe / ..\S5A9Gen\publish\single\ / ..\S5A9Gen\bin\Release\net10.0-windows\win-x64\）→ %LOCALAPPDATA%\S5A9\S5A9Gen.exe | ClientConfig.GeneratorPath / GeneratorFinder.Candidates |
| 3 | **找不到不再静默**：状态行 + 日志红字 未找到 S5A9Gen.exe，请把生成器放到登录器同目录或设置 generator.path，并把**已尝试的候选路径**打一行 已尝试：…；操作卡片右侧新增 生成器：已就绪 / 未找到 提示（genHintLabel） | OpenGenerator() / RefreshGenHint() |
| 4 | **启动方式**：UseShellExecute=false + WorkingDirectory=生成器目录（一个 exe 起不来时不会被 ShellExecute 报成"文件不存在"）；**默认不传服务器参数**——S5A9Gen 的 GUI 把 argv[1] 当 preset 文件路径，传参会报「找不到参数文件」；需要时在 launcher.json 写 generator.passServerArgs: true 才传 host / 15101 / 23103 | OpenGenerator() |
| 5 | **TEMP 兜底继承**：生成器继承登录器已经处理好的 TEMP/TMP（受限机器上 %TEMP% 对随机文件名会拒绝创建，见 Ver1.9 第 4 条） | Startup.cs PrepareTemp() 写进程级环境变量 |
| 6 | **--gen-check**：命中 → GEN PATH … / GEN VERSION <ver> size=<n> / GEN OK、退出 **0**；未命中 → GEN CHECK … + tried … + GEN MISSING、退出 **3** | Program.cs CLI |
| 7 | 控件清单 required 13→14→15→**16**（新增 genBtn、genHintLabel） | --ui-selfcheck |

| 8 | 版本号 | Version/FileVersion = 1.12.0.0，窗口标题 Ver1.12 |
## Ver1.11 变更摘要（相对 Ver1.10）

口径统一：**账号口令 6–64 个字符**（服务端已强制，5 位注册/改密一律 400，revision 不递增、不写库）。

| # | 改动 | 落点 |
|---|---|---|
| 1 | **本地前置校验**：注册对话框、改密对话框（含旧密码版）在提交前校验新口令 `6 ≤ 长度 ≤ 64`，不足/超长红字 `密码需 6–64 个字符`，**不发任何 HTTP 写请求** | `AccountDialog.cs:203`（`OnOk` 里 `NewPassword.Length < 6 \|\| > 64`） |
| 2 | **旧密码框不校验长度**（老账号 6 位/历史长口令都不误伤），只校验「新密码 == 确认密码」 | `AccountDialog.cs` 改密分支 |
| 3 | **错文案修正**：服务端 400 文案已固定为 `密码须为6至64个字符`（旧代码只认 `密码应为` 前缀，永远匹配不上，用户会看到服务端原文）→ 现在 `密码须为` / `密码应为` / `invalid_password` / `6至64` 四种特征都映射成统一文案 `密码需 6–64 个字符` | `Program.cs:892-894` `TranslateError` |
| 4 | 对话框提示行同步：`账号 1–30 位字母/数字/下划线/减号；密码 6–64 个字符`；删掉旧的「旧密码 > 256 位」拦截 | `AccountDialog.cs:66` |
| 5 | 开游戏前兜底：`password.Length < 6 \|\| > 64` 直接红字拦截 | `Program.cs:2804` |
| 6 | 版本号 | `Version`/`FileVersion` = `1.11.0.0`，窗口标题 `Ver1.11` |
| 7 | 不变的 | 票据逻辑、HTTPS/CA 固定、DPAPI 口令存储全部未动（生成器入口在 Ver1.12 才正式合入，见下节） |
## Ver1.10 变更摘要（相对 Ver1.9）

| # | 变更 | 要点 |
|---|---|---|
| 1 | **GM 工作台切 HTTPS** | 服务端 23103 只讲 TLS1.2/1.3（明文 `http://` 直接断连），登录器 `BuildGmUrl` 改 `https://`，`GmClient` 全部 API 走同一个已 pin 的 `HttpClient`。历史配置里的 `http://…:23103` 在加载时**自动升级成 https**（`CleanGmUrl`），不需要手改 |
| 2 | **证书信任 = 随包 CA + 自定义链校验（不是 `=> true`）** | 随包 `s5a9-ca.crt`（1,566 B，`CN=S5A9 Dev CA`）；`X509Chain` 用 `CustomRootTrust` 只信这一张，并叠加 **SAN 主机名校验**；链不过就拒绝 |
| 3 | **叶子指纹固定（可选）** | `launcher.json → gm.certSha256`（64 hex）：配了**必须**与 TLS 层真实叶子 DER SHA-256 相等；没配只做链校验，并在日志打印实际指纹。GM 设置里显示 `https 已固定 <TLS_LEAF_SHA256>（有效期至 2029-12-09）` 或 `未固定（仅链校验）` |
| 4 | **`/api/tls` 交叉比对（防中间人喂假 JSON）** | 同一个 handler 拉 `GET /api/tls`，把 `certSha256` 与**握手时实际叶子指纹**比对，不一致立即中止（`ApiMismatch`） |
| 5 | **逃生开关只有一个，且不许静默** | 只有 `S5A9_ALLOW_INSECURE_TLS=1` 才跳过校验；界面顶部强制出现红色横幅「⚠ 已忽略证书校验（仅调试）· S5A9_ALLOW_INSECURE_TLS=1」，窗口高度 +28，标题栏按钮同步下移不压字 |
| 6 | **四类错误分别给文案** | `随包 CA 缺失` / `证书链校验失败：…` / `证书指纹不匹配：实际 … ≠ 期望 …` / 明文打到 HTTPS 口（连接重置/协议错误）；状态行红字 + 日志，**预检失败时不会打开浏览器** |
| 7 | **CLI 三个新动词** | `--tls-check`（握手 + pin + `/api/tls` 全链打印）、`--gm-url`（打印 `GMURL https://…`，非 https 退出 2）、`--gen-path`（生成器解析，UI 与脚本共用同一实现） |
| 8 | **控件清单 14 → 15 项** | 新增 `tlsStatusLabel`、`tlsBannerLabel`；`--ui-selfcheck` 输出 `required=15 found=15 missing=-` |
| 9 | **`verify-v18.ps1` 升到 1.10** | 版本断言 `1.10.*`；新增 `gmUrl 是 https`、`HTTPS 证书固定握手`（`-SkipTls` 可跳过，CI 无网用）；生成器两项改成**只问运行时 `--gen-path`**，彻底消除脚本自带上溯逻辑 |
| 10 | 版本号 | `Version` / `FileVersion` = `1.10.0.0`，窗口标题 `Ver1.10` |

---

## 一、怎么用（4 步）

1. **放对位置**：`S5A9Launcher.exe` 与 `ARAD.exe` 同级（`E:\BaiduNetdiskDownload\再战魔界-正式服客户端-20261203\`）；
   更好的做法是让它自己搬到 `%LOCALAPPDATA%\S5A9\` 并建桌面快捷方式（见「二、启动方式」）。
2. **账号**：
   - 已有账号：`100000` / `123456`、`10000` / `S5a9test#1`（开发号）
   - 新玩家必须先注册：`注册账号` → 账号 + 密码 + 确认密码。服务端已**取消「登录时自动建号」**，未注册账号点 `开始游戏` 会被拦下（不拉起 `ARAD.exe`）
   - 注册额度：「出口 IP + 设备标识」各计 24 小时窗口，同网络下不同设备各自 2 个额度
3. 点 `测试连接` 看四行自检（15100 / 15101 / 15104 / 23103）。
4. 点 `开始游戏`。忘密码点 `改密`：**必须先填旧密码**（登录器先用 15101 原生握手在本地验证，错了当场弹窗、一个写请求都不发），通过后才带一次性 `nonce` 提交；只想确认口令对不对点 `验证登录`（只向 15101 做一次原生握手，不写数据）。

拉起客户端时登录器会：
写 `client.ini`（`[server] address/port`，写前备份 `.bak` 并保留未知键）→ 写 `launcher.json`（`server` 段 + `client` 段）→
用启动票据拉起 `ARAD.exe`（工作目录 = 客户端目录），并注入环境变量：

| 环境变量 | 值 | 作用 |
|---|---|---|
| `S5A9_ALLOW_DIRECT_LAUNCH` | `1` | 允许绕过官方启动器门禁 |
| `S5A9_LAUNCHER_SESSION` | 每次新 GUID（32 hex） | 启动会话标识 |
| `S5A9_CLIENT_WEB_PORT` | `15104`（取界面「网页端口」） | 覆盖 95JP.dll 里硬编码的 23104 —— **23104 已被云安全组 DROP，必须覆盖成 15104** |

---

## 二、启动方式（Ver1.7 新增，解决「每次双击都问『你想运行此文件吗』」）

### 2.1 先看实测结论（同一份签名 exe，每组双击 3 次）

| 启动方式 | 成功启动 | 弹「打开文件 - 安全警告」 |
|---|---|---|
| `D:\deepseek work\launcher\S5A9Launcher\publish\S5A9Launcher.exe`（网盘下载目录内的路径） | 1/3 | **3/3** |
| `C:\Users\Public\S5A9Launcher_c.exe` | 3/3 | **0/3** |
| 桌面快捷方式 → `C:\Users\Administrator\AppData\Local\S5A9\S5A9Launcher.exe` | 3/3 | **0/3** |

**结论：跟签名无关**（签名 `Valid`、发行商正确显示 `S5A9 Studio`，照样弹）。弹窗宿主是 `explorer.exe`，
只跟 **exe 所在位置**有关，放在 `%LOCALAPPDATA%` 下并用桌面快捷方式启动 → 3/3 不再弹。

本机已排除的原因（别再重复查）：360 未安装；`C:\Program Files (x86)\Tencent\QQPCMgr` 只有 `QQPCRTP` 守护在跑（停它不影响）；
文件与目录都没有 `Zone.Identifier`；`HKCR\exefile\EditFlags` 已是标准 `0x00010000`（`FTA_OpenIsSafe`）。

### 2.2 程序内自安装（推荐）

登录器发现自己在 `%LOCALAPPDATA%` / 用户目录之外时，**首次启动**弹一次提示：
「测到登录器是从数据盘直接启动的 … 是否现在把登录器复制到 `%LOCALAPPDATA%\S5A9\S5A9Launcher.exe`
并在桌面创建快捷方式」。点「是」后：

- 复制到 `%LOCALAPPDATA%\S5A9\S5A9Launcher.exe`（大小 + sha256 一致就跳过，不会每次启动都复制）；
- 用 `WScript.Shell` COM 建桌面快捷方式 `再战魔界 S5A9 登录器.lnk`，**工作目录仍指向客户端目录**（配置/账号/主题一并沿用）；
- 问过一次就记 `relocateAsked=true` 到 `s5a9-launcher-ui.json`，不再骚扰。

### 2.3 给「exefile 关联真被改坏」的机器：`tools\Fix-ShellAsk.ps1`

```powershell
# 管理员 PowerShell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\Fix-ShellAsk.ps1
```

它把五个键统一成标准值并刷新外壳（幂等，打印改前/改后）：

| 键 | 目标值 |
|---|---|
| `HKCR\exefile\EditFlags` | REG_DWORD `0x00010000`（`FTA_OpenIsSafe`） |
| `HKCR\exefile\shell\open\EditFlags` | REG_DWORD `0` |
| `HKCR\cmdfile\EditFlags` / `batfile\EditFlags` / `lnkfile\EditFlags` | REG_DWORD `0x00010000` |

最终都会调 `SHChangeNotify(SHCNE_ASSOCCHANGED=0x08000000, SHCNF_IDLIST=0, IntPtr.Zero, IntPtr.Zero)` 刷新缓存。
**注意**：本机不是这个原因（本机 `exefile\EditFlags` 本来就是对的），本脚本是给被改坏的玩家机器用的。

玩家侧兜底（不跑脚本也行）：右键 exe → `属性` → 勾 `解除锁定`；或直接按 2.2 让登录器自己搬家。

### 2.4 崩溃与日志位置（Ver1.7 加固）

`ApplicationConfiguration.Initialize()` / `EnableVisualStyles()` 现在**包在 try/catch 里**，任何异常都不让程序退出；
调用前先探测 `%TEMP%` 是否可写（写临时文件再删），不可写就把 `TEMP`/`TMP` 兜底到
`%LOCALAPPDATA%\S5A9Launcher\temp`（自动创建）后重试 —— 这就是真机上
`UnauthorizedAccessException: Access to the path '…\Temp\xxxx.ivu' is denied` 导致 `EnableVisualStyles()` 崩掉的修法。

| 文件 | 位置 | 内容 |
|---|---|---|
| `crash.log` | `%LOCALAPPDATA%\S5A9Launcher\crash.log` | 时间 / 版本 / OS / 异常全文 / 内部异常；同时弹**可复制**的错误框。该目录不可写时降级到 exe 同级 `crash.log`，并在文件头写明降级原因 |
| `startup.log` | 同上（与 `crash.log` 同目录） | 每次启动的自检记录：TEMP 探测结果、是否回退、回退到哪 |

全局兜底：`Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException)` +
`Application.ThreadException` + `AppDomain.CurrentDomain.UnhandledException` 双挂。

---

## 三、功能清单（Ver1.8 / Ver1.9 / Ver1.10）

| # | 功能 | 说明 |
|---|---|---|
| 1 | **客户端目录** | 文本框 + `浏览…`，切换后立即校验 `ARAD.exe` / `95JP.dll` / `Script.pvf`，状态行显示 **客户端已就绪** / **缺少 XXX** |
| 2 | **注册账号（内置）** | `GET /api/accounts?account=X` 预检（**200 = 已存在**：状态行「已存在，请换一个或直接登录」，按钮置灰，**不提交、不重试、不占额度**；**404 = 可注册**）→ 才 `POST /api/accounts/register`。429 时把服务端 UTC `resetAt` 换成**本地时间**提示 |
| 3 | **改密（内置，Ver1.8 重做）** | 账号 + **旧密码** + 新密码 + 确认密码 → ① `15101` 原生握手**本地验旧口令**（失败即弹窗、不写任何数据）→ ② `GET /api/accounts` 重读拿**一次性 `nonce`** → ③ `POST /api/accounts/password` 带 `oldPassword` + `nonce` + `revision`；成功自动回填登录框。改密**不占注册额度** |
| 4 | **验证登录** | 只向 `15101` 做一次原生握手，**不写任何数据**；打之前先预判账号是否存在（日志 `预检账号存在性 → 404/200 / N ms`） |
| 5 | **GM 设置（只保留注册令牌）** | 单个**明文**输入框 + `复制` + `验注册`。空值保存被拦下；与默认值不同也允许保存（自建服可能换令牌）。`验注册` = 单账号查询 `200` + 故意 `POST /api/kick` 期望 `403`（证明权限边界） |
| 6 | **GM 网页** | 打开干净 URL `http://<host>:23103/gm/`，管理员口令在浏览器里输入；历史 `?k=` 脏 URL 启动时自动清理并写回 |
| 7 | **四端口自检** | `测试连接` 逐行给 channel `15100` / game `15101` / 网页 `15104` / GM `23103` 的通与耗时 |
| 8 | **忙碌指示** | 网络动作期间 Marquee 进度条 + 等待光标 + 状态行文案，UI 线程不阻塞 |
| 9 | **公告行** | `launcher.json` 的 `announcementsPath` → `公告.txt` → `announcements.json` → 「暂无公告」 |
| 10 | **客户端完整性** | 启动只比大小（一行「清单 N 项，异常 M 项」）；`检查客户端` 才做 sha256 全量（后台线程） |
| 11 | **记住密码（DPAPI）** | 勾选才写口令，且**只写密文**（`dpapi:v1:` 前缀，`CurrentUser` 作用域）；取消勾选立刻删盘上的 `password` 键；历史明文配置启动时自动迁移 |
| 12 | **皮肤（深色 / 浅色）** | 标题栏 chip `主题` 切换，选择持久化到 `theme` |
| 13 | **壁纸模式** | chip `壁纸` 开关，读客户端目录 `wallpaper\` 下的图片；**浅色主题不启用壁纸**（点击时日志说明） |
| 14 | **面板居中 / 靠左** | chip `居中` 切换，记 `alignLeft` |
| 15 | **启动前账号预判** | `开始游戏` / `验证登录` 都先用注册令牌查一次账号，404 直接拦下 |
| 16 | **设备标识（deviceId）** | 主网卡 MAC → 12 位小写 hex → `SHA256` 前 **16 hex**；注册/改密带 `X-Device-Mac`；**真实 MAC 不落盘、不进日志** |
| 17 | **自安装 / 桌面快捷方式** | 见 2.2 |
| 18 | 窗口标题 | `再战魔界 · S5A9 登录器 Ver1.9` |
| 19 | **生成登录器（Ver1.9 新增）** | 「操作」卡片第二行第 4 个按钮 `genBtn`。点击 → 按「3.4 查找顺序」定位 `S5A9Gen.exe` → 拉起到前台；找不到则状态行红字 + 日志给出**完整尝试路径清单**。见「3.4」 |

### 3.4 生成登录器（Ver1.9）

**按钮位置**：`操作` 卡片（732×172）第二行第 4 格：

| 行 | 内容 |
|---|---|
| 第 1 行（y=18） | `测试连接`(18,155) / `保存配置`(155,155) / `检查客户端`(310,185) / `开始游戏`(503,235) |
| 第 2 行（y=66，底边 96） | `注册账号`(18,112) / `改密`(148,96) / `GM 网页`(256,120) / `GM 设置`(388,120) / **`生成登录器`(476,110)** |
| 第 3 行（y=122） | `打开客户端目录`(18,150) / `验证登录`(180,120) + 右侧提示文字（296 起） |

新按钮占用 476–586（36 px 间隙，与 388–508 的 `GM 设置` 不重叠），第三行 y=122 不动；860×976 与 1024×768 及 1.0/1.25/1.5 三档缩放实测不叠压。

**查找顺序**（`GeneratorFinder.Resolve()`，命中即返回；**Ver1.12 起与 `--gen-path` / `--gen-check` / `verify-v18.ps1` 完全同一套逻辑**）：

1. 环境变量 `S5A9_GEN_PATH`（绝对路径，显式覆盖）
2. `launcher.json` 的 `generator.path`（新口径；兼容旧键 `generatorPath` 与 `client.generatorPath`；相对路径按 exe 目录解析）
3. 从登录器所在目录**向上逐级（最多 7 层）**，每层依次试：`S5A9Gen.exe`、`gen\S5A9Gen.exe`、`S5A9Gen\publish\single\S5A9Gen.exe`、`S5A9Gen\bin\Release\net10.0-windows\win-x64\S5A9Gen.exe`
4. `%LOCALAPPDATA%\S5A9\S5A9Gen.exe`

找不到时的提示（Ver1.12）：状态行红字「未找到 S5A9Gen.exe，请把生成器放到登录器同目录或设置 generator.path」+ 日志同样文案与「已尝试：<逐条路径>」+ 操作卡片右侧「生成器：未找到」。完整口径见「十五、生成登录器入口（Ver1.12）」。

**启动方式**：`Process.Start(new ProcessStartInfo(exe){ UseShellExecute=false, WorkingDirectory=<生成器目录> })`。用 CreateProcess 而不是 ShellExecute——受限环境下 ShellExecute 会对**确实存在**的 exe 报 `The system cannot find the file specified`（本机 `0:06:54` 实测）。

**交付形态（用户双击登录器就能用，实测通过）**：把生成器的**整个便携目录**放到登录器旁边的 `gen\` 里：

```
<客户端目录>\
  S5A9Launcher.exe
  launcher.json            ← generatorPath: "gen\\S5A9Gen.exe"（相对登录器目录解析，换盘符/换机器照旧）
  gen\
    S5A9Gen.exe            ← 查找顺序第 3 级的 gen\S5A9Gen.exe，命中后不再需要任何配置
    payload\               ← 必须与 S5A9Gen.exe 同级！PackageBuilder 用 AppContext.BaseDirectory 找 payload\
      S5A9Launcher.exe     ← v1.8 兜底（0AFE73A0…）
      S5A9Launcher.Web.exe ← 自包含 WebView2 壳
      ui\  app.ico
```

- `payload\` 是**相对生成器 exe 所在目录**找的（`S5A9Gen\PackageBuilder.cs:71-72`），所以「只把 S5A9Gen.exe 拷过去」不够，点生成会报「找不到 …（应放在 payload\ 下）」。
- `generator.path` 写**相对路径**（`gen\\S5A9Gen.exe`），由 `GeneratorFinder` 在 `AppContext.BaseDirectory` 下解析 → 跟着包走就能用；写绝对路径只在你这台机器上有效。
- 可整体拷走的成品工具包：`D:\deepseek work\launcher\dist\S5A9Tools\`（`S5A9Gen.exe` + `payload\` + `app.ico` + `README.txt`，199.5 MB）。发给别人就发这个目录，解压后放成 `gen\` 即可。

**白名单与版本（重要，别搞混）**：

- `S5A9Gen.exe` 的 `payload\S5A9Launcher.exe` 是**兜底登录器**，白名单只接受 **Ver1.8**（`0AFE73A0…`）。生成器**只打包它 payload 里的那一份**，不会把「正在运行的主登录器」当 payload。
- 所以主登录器升到 **Ver1.9** 之后：`publish\S5A9Launcher.exe` 是 1.9，而 `D:\deepseek work\launcher\S5A9Gen\publish\single\payload\S5A9Launcher.exe` 仍是 1.8 —— **两者共存，不冲突**。
- 本批**不改生成器白名单**（`S5A9Gen` 由另一路维护）：白名单保持 v1.8 单值，v1.9 只作为「调用方」存在。`verify-v18.ps1` 新增一项断言 payload 版本仍是 `1.8.*`，防止有人把 1.9 塞进 payload 导致生成器拒收。
- 若以后要让用户用 1.9 兜底：把 1.9 复制进 `payload\` **并**同步更新生成器白名单到 `1.9.*`，两件事必须一起做（只改一边 → 生成器报「payload 不在白名单」或打出旧版）。

## 四、皮肤体系（`Skin\`，GDI+ 全自绘，零 NuGet）

```
Skin\
  Theme\       主题令牌（颜色/字体/圆角/阴影）；dark / light 两套
  Controls\    Theme / SkinForm / SkinButton / Card / LogPane / Wallpaper / Dpi
  GmSettingsDialog.Skin.cs   GM 设置弹窗（只留注册令牌）
Program.cs     LauncherForm : SkinForm（业务逻辑不变）
```

- 主窗口固定 **860 逻辑宽**，卡片式布局（客户端 / 服务器 / 账号 / 操作 / 运行日志）；标题栏右侧三个 chip：`居中`、`壁纸`、`主题`。
- 全部自绘（含圆角、描边、渐变、悬停/按下态、滚动条），不依赖任何 NuGet 包。
- **壁纸目录**：`<客户端目录>\wallpaper\`（PNG/JPG），登录器启动时枚举；开关与选中的文件名存 `wallpaperOn` / `wallpaperName`。
  浅色主题下壁纸是关闭的（保持可读性），点 `壁纸` 会记一行日志说明。
- **主题持久化**：`theme` = `dark` / `light`；重启后沿用。切换即时生效，不需要重启。
- DPI：`Skin\Controls\Dpi.cs` 提供 `DevScale`，布局按设计坐标 × 缩放比换算；支持 `--scale=1` / `1.25` / `1.5`（见「十二」）。

### 可测性：AccessibleName 清单（Ver1.10）

全部自绘控件都设了 `AccessibleName`（与控件 `Name` 同值），自绘按钮另实现 `CreateAccessibilityInstance`，
暴露 **`PushButton` 角色 + 默认动作「按下」**（`SkinButton.cs` 的 `SkinButtonAccessibleObject`）。

| 区域 | AccessibleName |
|---|---|
| 标题栏 chip | `chipAlign`（居中）/ `chipWallpaper`（壁纸）/ `chipTheme`（主题）/ `btnMin` / `btnClose` |
| 客户端 | `clientBox`（文本框）/ `browseBtn`（浏览）/ `clientState`（就绪状态） |
| 服务器 | `hostBox` / `channelBox` / `gameBox` / `webBox` / `gmBox` / `gmUrlBox` |
| 账号 | `accBox` / `pwBox` / `rememberBtn`（记住密码）/ `statusLabel`（状态行） |
| 操作 | `testBtn`（测试连接）/ `saveBtn`（保存配置）/ `checkBtn`（检查客户端）/ `playBtn`（开始游戏）/ `regBtn`（注册账号）/ `changePwBtn`（改密）/ `gmWebBtn`（GM 网页）/ `gmCfgBtn`（GM 设置）/ `genBtn`（生成登录器，Ver1.9 新增）/ `openDirBtn`（打开客户端目录）/ `verifyBtn`（验证登录） |
| 其它 | `logBox`（运行日志）/ `checkBar`（完整性进度条）/ `announceLabel`（公告行）/ `busyBar` / `footerLabel` / **`tlsStatusLabel`（GM 设置里的 TLS 状态行，Ver1.10 新增）** / **`tlsBannerLabel`（忽略证书校验时的红条，Ver1.10 新增）** |
| 注册/改密弹窗 | `accBox` / `pwBox` / `pw2Box` / `oldPwInput`（旧密码，改密模式独有）/ `hintLabel` / `errorLabel` / `okButton` / `cancelButton` |

自检命令：`S5A9Launcher.exe --ui-selfcheck` → 逐行打印 `UICTL name=… ctl=… role=… action=…`，末行 `UICHECK required=15 found=15 missing=-`（Ver1.10 起 15 项 —— 比 Ver1.9 多的那一项是 `tlsBannerLabel`；`UICHECK PASS` 才会以退出码 0 结束）。

> 说明：`.NET 10` 的 WinForms 自绘控件在**进程内**枚举能看到 `PushButton` + 默认动作；从**外部** UIA（FlaUI / Inspect.exe）看仍是 `ControlType=Pane` + `Name=按钮文字`，所以外部自动化按 `Name` 定位、按坐标点击，进程内自动化可直接 `DoDefaultAction`。

---

## 五、GM 账号接口契约（登录器内置注册/改密的实现依据，全部实测）

| 项 | 取值 |
|---|---|
| 端口 | **只能 23103**。15104 是客户端内嵌网页/充值口，`/api/accounts` 一律 403，**没有建号路由** |
| 地址 | `http://<YOUR_HOST>:23103/api/accounts...`（URL 必须带端口，漏 `:23103` → 403） |
| 请求头 | `X-GM-Token: <注册令牌>` **且** `X-GM-Request: 1`（令牌只走请求头，不拼 URL） |
| 设备标识 | `X-Device-Mac: <16 hex>`（服务端只用它给**注册**计数；改密带上无害） |
| Origin | **不设**（设成不带端口形式会 403） |
| Content-Type | `application/json` |
| 注册 | `POST /api/accounts/register`，body `{"account","password","confirm":true}` —— 不带 revision、不带 nonce |
| 单账号查询 | `GET /api/accounts?account=X` → `200 {"ok":true,"data":{"account","revision","disabled","nonce","nonceExpiresIn":600}}`；不存在 = `404 {"ok":false,"error":"账号不存在"}`；不传 `account` → `400` |
| **改密（Ver1.8）** | `POST /api/accounts/password`，body **`{"account","password","oldPassword","nonce","revision":N,"confirm":true}`** —— `nonce` 与 `revision` 都从紧邻的一次 `GET /api/accounts?account=X` 取；**每次改密都必须重新读一次账号**（nonce 一次性） |
| `nonce` 语义 | 改密的真正凭据：32 位、**一次性**、有效期 `600 s`；缺失 / 复用 / 过期 → `400「改密凭据无效或已使用，请重新读取账号后再试」`。`revision` 只是乐观锁（不匹配 → `400「账号版本已改变或账号不存在，请重新读取」`） |
| `oldPassword` | **必填**。缺失或不正确 → `400 {"ok":false,"error":"旧密码不正确"}`，**不写库、`revision` 不变**。客户端在发这个请求之前已先用 `15101` 原生握手验过一次旧口令（本地防线），服务端这次是第二道 |
| 成功 | `200 {"ok":true,"data":{"account","revision","disabled","message"}}`；每次成功写操作 `revision + 1`。客户端拿到 200 后会**重读一次账号**（换新 nonce，不复用） |
| 失败 | `400 {"ok":false,"error":"..."}`；重复注册 = 幂等「已存在，未覆盖密码、状态或存档」 |
| 注册令牌的边界 | 只有「单账号查询 / 注册 / 带 `oldPassword` 的改密」三个动作；其它 `/api/*` 与 `/gm/*` 一律 `403`。**注册令牌不再能重置口令**；免 `oldPassword` 重置只对 `/gm/` 管理员会话（`gm_session`）开放 |
| 账号规则 | 1–30 位 `[A-Za-z0-9_-]`（服务端 trim + 转小写）；**口令 6–64 字符**（Ver1.11 起，服务端强制：<6 或 >64 → 400，不写库、`revision` 不变） |

错误分型（状态行/弹窗按类显示）：`连接被拒绝（服务端未启动或端口未开）` / `GM 令牌不正确或无权限（403）` /
`账号已存在…` / `账号版本已改变或账号不存在，请重新读取` / `账号在线或正在处理其他操作` / `账号应为 1–30 位…` / `密码须为6至64个字符` → 界面统一显示 `密码需 6–64 个字符`。

## 六、注册限额

| 项 | 规则 |
|---|---|
| 计数口径 | 按 **TCP 源 IP + 设备标识（`X-Device-Mac`）**分桶、滑动 24 小时、**只计成功新建**；改密不计数 |
| 额度 | 默认 **2 个 / 桶 / 24h**；未带头（拿不到物理网卡）时退回纯 IP 桶 |
| 429 表现 | `本机 24 小时内最多注册 2 个账号，请 <本地时间> 后再试（HTTP 429）`；body 里 `data.bucket` 只进日志 |
| 持久化 | 服务端 `/opt/s5a9/data/register-throttle.json`，重启不清零 |
| 豁免 | 服务端管理员/命令行建号不计数；运维可改 `--register-limit`（`0` = 关闭） |

## 七、配置文件

### 1) `s5a9-launcher-ui.json`（登录器状态，放 exe 同级）

| 字段 | 类型 | 含义 |
|---|---|---|
| `account` | string | 账号 |
| `password` | string | 口令，**只存密文**：`dpapi:v1:<base64>`（`ProtectedData.Protect`，`DataProtectionScope.CurrentUser` + 固定熵 `S5A9Launcher|s5a9-launcher-ui.json|password|v1`，`CryptProtectUIForbidden`）。只在勾「记住密码」时写；取消勾选删键 |
| `rememberPassword` | bool | 是否记住口令 |
| `clientDir` | string | 客户端目录 |
| `host` / `channelPort` / `gamePort` / `webPort` / `gmPort` | | 服务器地址与四个端口（老 `webPort=23104` 自动迁到 15104；**老 `gmPort=23102` 或 `gmWebPort=23102` 自动归一到 23103** 并回写） |
| `registerToken` | string | **唯一的令牌**：注册/改密/单账号查询。空则首次运行填默认值 |
| `gmToken` | — | **已废弃**：读到即忽略并删键（v1.7 起不再有全权令牌） |
| `gmUrl` | string | GM 工作台地址，默认干净 URL；历史 `?k=` 自动清理 |
| `theme` | string | `dark` / `light` |
| `wallpaperOn` / `wallpaperName` | bool / string | 壁纸开关与文件名 |
| `alignLeft` | bool | 面板靠左（false = 居中） |
| `relocateAsked` | bool | 是否已问过「搬家到 %LOCALAPPDATA%」 |

写盘用「临时文件 + `File.Replace`」原子替换。

**DPAPI 细节（Ver1.8）**

| 场景 | 行为 |
|---|---|
| 勾「记住密码」保存 | 明文口令 → `ProtectedData.Protect(..., CurrentUser)` → 落盘 `dpapi:v1:<base64>`；界面永不回显明文以外的形式 |
| 读到 `dpapi:v1:` | `ProtectedData.Unprotect` 回填登录框；解不开（换用户 / 换机器 / 熵不对）→ 当作没有口令，日志记一行，不崩 |
| 读到历史明文 | **自动迁移**：加密后立即回写同一文件，日志 `本机口令已从明文迁移为 DPAPI 密文（CurrentUser + 固定熵…）`；随后同用户重启自动回填 |
| 取消「记住密码」 | 直接删 `password` 键（`rememberPassword=false`） |
| 作用域 | `CurrentUser`：**换 Windows 用户读不出来**（同一台机器也不行）；本机无法切用户实测，按 API 语义保证 |

### 2) `client.ini`（客户端读；登录器只改 `[server]`）

```ini
[server]
address=<YOUR_HOST>
port=15100
```

写前备份 `client.ini.bak`，其它键原样保留。

### 3) `launcher.json`（官方启动器配置，同步 `server` / `client` 段）

关键字段：`server.host`、`server.channelPort`、`server.gamePort`、`server.gmPort`、`server.gmWebPort`、`server.webPort`、
`client.executablePath`、`announcementsPath`。同样 `.bak` 备份 + 保留未知键。

**GM 端口统一 23103（Ver1.8）**：历史配置里 `server.gmPort` 是 `23102`（云安全组已关闭的旧端口），
加载时按 `Program.LegacyGmPort = 23102` → `Program.GmApiPort = 23103` 归一，`gmWebPort` 同为 `23103`，
保存配置时写回 `launcher.json`，并同步重写 `gmUrl` 里的端口。三处一致：**UI 输入框 23103 / 文件 23103 / `GM 网页` 跳转 `http://<host>:23103/gm/`**。

## 八、关键原理（为什么必须带票据）

反编译官方 `DnfLauncher.Web.dll`（`DnfLauncher.Web.Services.GameLauncher`）确认：

- 启动门禁：环境变量 `S5A9_LAUNCHER_SESSION`（任意 32 位 GUID 即可，无签名校验）；
- 真正让客户端走「自建服原生登录」的是命令行启动票据：

  ```
  99?<host>?<port>?<account>?<md5(password) 小写hex>?1?0?0?0?0?0?2?0?0?0?0
  ```

不给票据时 `95JP.dll` 走零售流程发登录帧，服务端 `NativeLoginRequest.Login()` 解析越界 →
`InvalidDataException: Login field bounds`，客户端永远卡在「公告 / 正在连接服务器……」。

## 九、客户端文件约定 / 完整性清单

`client-managed.json`：`{"version":1,"note":"…","files":[{"name":"ARAD.exe","size":107016192,"sha256":"26c0e1db…af037f"},{"name":"95JP.dll",…},{"name":"Script.pvf",…}]}`

当前客户端实况（2026-12-10 核对）：

| 条目 | 清单 / 磁盘 | 校验 |
|---|---|---|
| `ARAD.exe` | 107,016,192 / `26c0e1db…af037f` | 一致 |
| `95JP.dll` | 1,845,248 / `8186fa30…9b5d90d` | 一致 |
| `Script.pvf` | 168,880,754 / `fca599d9…c036b81c` | 一致（RSFeatures 合并版；官方旧快照已备份 `Script.pvf.server.bak`） |

登录器**不会修改**清单，也不下载/修复客户端文件，只如实报异常项。

## 十、源码 / 构建 / 签名校验

```
launcher\S5A9Launcher\
  Program.cs            单文件 WinForms（net10.0-windows，WinExe，约 2,900 行），含 CLI 入口
  Startup.cs            TEMP 探测/回退、crash.log、全局异常兜底、日志落盘
  SelfInstall.cs        搬家到 %LOCALAPPDATA% + 桌面快捷方式
  Secrets.cs            DPAPI 口令保护/迁移（dpapi:v1: 前缀）
  Skin\                 GDI+ 自绘主题与控件（见「四」）
  AccountDialog.cs      注册/改密弹窗（改密模式含「旧密码」）
  Directory.Build.targets  构建/发布后自动签名 + **强制校验**
  tools\sign.ps1        签名脚本（证书库 → pfx → 自签）
  tools\Fix-ShellAsk.ps1  修复 exefile 关联（见 2.3）
  tools\verify-v18.ps1  Ver1.8/1.9 幂等自测（PASS/FAIL 清单，见下；`-RequireGenerator` 为验收模式）
  bin\gen_proof.ps1     交付形态实测：客户端目录拉起登录器 → 点「生成登录器」→ 截主界面与生成器窗口
  bin\gen_run.ps1       在生成器里填品牌/版本/输出目录 → 点「生成登录器」→ 等产物落盘 + 截图
  bin\reshot_gen.ps1    重截生成器当前状态（生成完成后带「✓ 生成成功」状态行）
  bin\reshot_main.ps1   重截主登录器当前状态（带「已打开生成器：…\gen\S5A9Gen.exe」状态行）
```

> 可整体拷走的工具包：`D:\deepseek work\launcher\dist\S5A9Tools\`（生成器 exe + `payload\` + `app.ico` + `README.txt`）。
> 收进客户端目录时放成 `<客户端目录>\gen\`（`launcher.json` 里 `generatorPath` 写 `gen\\S5A9Gen.exe`）。

### 10.1 内置 CLI（供无人值守自测，窗口程序也能跑）

| 命令 | 作用 | 退出码 |
|---|---|---|
| `S5A9Launcher.exe --version` | 打印版本与 build | 0 |
| `S5A9Launcher.exe --ui-selfcheck` | 枚举控件并校验 AccessibleName / 角色 / 默认动作 | 0 = PASS，2 = 缺项 |
| `S5A9Launcher.exe --auth-check <账号> <口令>` | **只做一次** `15101` 原生握手（不写数据、不拉起客户端） | 0 = 登录被接受，2 = 账号或密码不正确 |
| `S5A9Launcher.exe --gm-contract <账号> <口令>` | 探服务端契约：读账号拿 `revision` + `nonce`，再用**错误** `oldPassword` 打一次（期望 400） | 0 = 契约已就绪，2 = 未就绪 |
| `S5A9Launcher.exe --change-pw <账号> <旧口令> <新口令>` | 与界面同一条改密链路（本地握手 → 重读 nonce → `POST`） | 0 = 成功，2 = 失败 |
| `S5A9Launcher.exe --tls-check [--pin=<hex>]` | 用**随包 CA + 可选指纹**做一次真实握手，打印 `TLS OK https://…` / `leaf …` / `ca …` / `pin …` / `api …` | 0 = 通过，2 = 失败（CA 缺失 / 链失败 / 指纹不符 / API 指纹不一致） |
| `S5A9Launcher.exe --gm-url` | 打印 `BuildGmUrl` 结果（`GMURL https://…:23103/gm/`） | 0 = https，2 = 仍是 http |
| `S5A9Launcher.exe --gen-path` | 打印生成器解析过程：`GENPATH base=…`、`GENPATH HIT <exe>` / `GENPATH MISS`、`tried …`、`payload <ver> <path>` | 0 = 命中，2 = 未命中 |
| `S5A9Launcher.exe --gen-check` | 验收口径：命中打印 `GEN PATH …` / `GEN VERSION <ver> size=<n>` / `GEN OK`，未命中打印 `GEN CHECK …` + `tried …` + `GEN MISSING` | 0 = 命中，3 = 未命中 |
| `S5A9Launcher.exe --gate-check [--sim-offline] [--sim-online] [--notice-file=<json>]` | 在线门禁验收口径：打印 `GATE host=… chan=15100 up|down game=15101 up|down maint=on|off play=OK|BLOCKED reason=ok|offline|maintenance` + `DETAIL …` | 0 = 可启动，2 = 被拦 |
| `S5A9Launcher.exe --notice-check [--notice-file=<json>]` | 只看公告解析：`NOTICE enabled=… message="…" endAt=…` + `BANNER 维护中：…（剩余 N 分）` | 0 = 读到，2 = 读不到 |

> CLI 的 stdout 由 GUI 子系统控制台输出；**PowerShell 5.1 用管道抓不到**（`& exe --x | Out-String` 得到空串），
> 要抓就照 `tools\verify-v18.ps1` 那样用 `ProcessStartInfo{UseShellExecute=false, RedirectStandardOutput=true}`。

### 10.2 `tools\verify-v18.ps1`（幂等自测）

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-v18.ps1
powershell ... -File tools\verify-v18.ps1 -SkipWrite                 # 只读检查
powershell ... -File tools\verify-v18.ps1 -WriteAccount 100000       # 额外跑破坏性改密（自动复位）
powershell ... -File tools\verify-v18.ps1 -RequireGenerator          # 验收用：交付形态必须带生成器
```

- **默认不碰任何账号的破坏性写**：只做「错旧口令必须被拒 + 数据未变」负例和基线认证；破坏性改密要显式 `-WriteAccount`。
- 写路径安全网：进写路径前先验基线口令；改密前把临时口令落到 `tools\.verify-temp-pw.txt`，复位成功后删除。
- 只改**指定账号**：不注册新号（不占注册额度）、不动 `10000`；结尾一定把口令复位并再验一次。
- 输出 **18 项**（默认，只读；写路径那项打印 SKIP）或 **20 项**（`-WriteAccount` 时多两项写路径）`PASS/FAIL` 清单 + `RESULT PASS=n FAIL=m`；全过 `exit 0`，否则 `exit 2`。
- Ver1.9 新增三项断言：
  - `控件 genBtn 已暴露`（`UICTL name=genBtn … role=PushButton action=按下`）；
  - `生成器可被「生成登录器」按钮命中`（同目录 → `gen\` → 上溯 7 层，报出命中的是哪一级）；
  - `生成器 payload 仍是 v1.8（不把 v1.9 当 payload）`（读 `payload\S5A9Launcher.exe` 的 `VersionInfo.FileVersion` 必须 `1.8.*`）。
- Ver1.10 再加两条断言：
  - `gmUrl 是 https`（跑 `--gm-url`，必须 `GMURL https://…`，否则 FAIL）；
  - `HTTPS 证书固定握手`（跑 `--tls-check`，必须 `TLS OK` 且打印的 `leaf` 指纹与 `launcher.json → gm.certSha256` 一致）；`-SkipTls` 可整条跳过（无网 CI 用）。
- **`-RequireGenerator`（验收必带）**：上面两项在「找不到 `S5A9Gen.exe`」或「读不到 payload 版本」时**判 FAIL**。不带开关时保持宽松（开发机上可能只有 exe、没有工具包），会 PASS 但注明「-RequireGenerator 时必须存在」——**别用宽松结果当验收证据**（这就是上一版被点名的「找不到也 PASS」的洞）。

```powershell
cd 'D:\deepseek work\launcher\S5A9Launcher'
dotnet build -c Release
dotnet publish -c Release -r win-x64 -o publish `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

**签名校验（失败即构建失败）**：`Directory.Build.targets` 在 `Build` / `Publish` 之后各跑一遍
`Get-AuthenticodeSignature`，只要状态不是 `Valid` 就 `<Error>` 中止，并打印是哪个产物（这就是上次「签名哈希不匹配的中间产物」溜出去的口子）。
注意本项目 `$(TargetPath)` 指向 `.dll`（apphost 模式），所以校验一律用 `$(TargetDir)$(AssemblyName).exe`。
整体关闭签名 + 校验：`dotnet build -p:SignOutput=false`（发布同理）。

证书：`Cert:\CurrentUser\My` 中 Subject 含 `S5A9` 的代码签名证书；pfx 备份 `deploy\s5a9-codesign.pfx`（口令 `s5a9sign`）；
`tools\sign.ps1` 可在证书丢失时重建（自签 + 写入本机受信任根/发布者，仅开发期有效）。

部署：`publish\S5A9Launcher.exe` → `bin\Release\net10.0-windows\win-x64\S5A9Launcher.exe` → 客户端目录 `S5A9Launcher.exe`
→ `%LOCALAPPDATA%\S5A9\S5A9Launcher.exe`（部署前 `Get-Process S5A9Launcher | Stop-Process`）。
四份必须同哈希 + `Authenticode = Valid`，`tools\verify-v18.ps1` 会逐份比对并在不一致时 FAIL。

## 十一、实测记录

### 11.1 Ver1.10 实测（2026-12-11，最终 exe）

| 项 | 结果 |
|---|---|
| 编译 | `dotnet build -c Release` **0 警告 0 错误**；`dotnet publish …` 单文件自包含 |
| 四份同哈希 | size **49,375,176** / sha256 **`8E01E317288BA02DFA82AC5E61F2E4F503DA449397A91C53D73024A6D49A6678`** / `Authenticode = Valid` / `FileVersion = 1.10.0.0`（publish、bin\win-x64、客户端目录、`%LOCALAPPDATA%\S5A9\`） |
| `verify-v18.ps1 -RequireGenerator` | **PASS=18 FAIL=0**：`UICHECK required=15 found=15`、`genBtn role=PushButton`、`gen-path → …\gen\S5A9Gen.exe`、`payload=1.8.0.0`、`gmUrl 是 https`、`HTTPS 证书固定握手 leaf <TLS_LEAF_SHA256>`、`服务端已强制 oldPassword`、`口令 DPAPI dpapi:v1: OK`、`launcher.json gmPort=23103` |
| HTTPS 正向 | `--tls-check` → `TLS OK https://<YOUR_HOST>:23103/gm/`，`leaf … <TLS_LEAF_SHA256>`、`ca CN=S5A9 Dev CA`、`api certSha256=<TLS_LEAF_SHA256>` 三方一致 |
| HTTPS 反向 | 改名 `s5a9-ca.crt` → 点「GM 网页」→ 红字 `证书校验失败：随包 CA 缺失…`，日志 `! GM 网页未打开`，**浏览器没被拉起**（截图 `v110-02-ca-missing.png`）；`--pin=<错误指纹>` → `TLS FAIL 证书指纹不匹配` |
| 明文打 HTTPS 口 | `http://<YOUR_HOST>:23103/api/tls` → 连接被重置（服务端拒绝明文），登录器不会把这种失败误报成「服务器没开」 |
| GM 网页登录 | 浏览器 `https://<YOUR_HOST>:23103/gm/`：挑战-响应登录 → `200 {"ok":true,"user":"admin"}` + `Set-Cookie: gm_session=…; Secure; HttpOnly; SameSite=Strict` → 页面「当前身份：管理员 admin / 心跳正常 PID 143037」（截图 `v110-03-gm-web-chrome.png`） |
| 逃生开关 | `S5A9_ALLOW_INSECURE_TLS=1` 启动 → 顶部红条 `⚠ 已忽略证书校验（仅调试）· S5A9_ALLOW_INSECURE_TLS=1`，窗口 976 → 1004（+28），标题栏按钮整体下移不压字（截图 `v110-04-insecure-banner.png`） |
| 旧 http 配置 | 历史 `gmUrl: http://…:23103/gm/` 载入后被 `CleanGmUrl` 升级为 `https://`，写回配置文件；`launcher.json` 的 `server.gmPort/gmWebPort` 仍统一 23103 |
| 6–64 前置拦截（注册） | 5 位新口令 → 红字 `密码需 6–64 个字符`，**不发 POST**（`GET /api/accounts` 预检通过、日志无 register 行）；6 位 → `POST /api/accounts/register → 200 · 190 ms`，`revision=1` |
| 6–64 前置拦截（改密） | 新口令 5 位 → 红字拦截（旧口令 6 位合法，未误伤）；6 位 → `✓ 改密成功 revision 1→2` |
| 探针账号 | 建 `pw11probe1` 验证通过后，用 GM 管理员会话 `POST /api/accounts/delete` 删除（`deleted:true`，复查 404）；`100000` 全程未动（revision 38） || 截图清单 | `evidence\v110-01-gm-settings-tls.png`（GM 设置 TLS 状态）、`v110-02-ca-missing.png`（CA 缺失红字）、`v110-03-gm-web-chrome.png`（https 登录成功）、`v110-03a-launcher.png`（启动器侧状态）、`v110-04-insecure-banner.png`（红条） |

### 11.2 Ver1.9 实测（2026-12-11，保留）

| 项 | 结果 |
|---|---|
| 编译 | `dotnet build -c Release` **0 警告 0 错误** |
| 发布 | `dotnet publish …` **49,369,536 字节**；`[sign] build artifact: Valid / CN=S5A9 Studio, O=S5A9, C=CN`、`[sign] publish artifact: Valid …` |
| 四份同哈希 | sha256 **`1EA542DA104BBDB2E6DBFCBEB5E3971BF94EAEC1C22AD8732CA984ED6F94E136`**（publish / bin\win-x64 / 客户端目录 / `%LOCALAPPDATA%\S5A9\`，四份 size 均 49,369,536、`Authenticode = Valid`、`FileVersion = 1.9.0.0`） |
| 四份自检 | 四份产物分别 `--ui-selfcheck` → 全部 `UICHECK required=14 found=14 missing=-` / `UICHECK PASS`（含 `UICTL name=genBtn ctl=SkinButton role=PushButton action=按下`）；只读 TEMP 环境下经 `PrepareTemp()` 兜底后同样 PASS |
| 幂等自测 | `tools\verify-v18.ps1 -Exe publish\S5A9Launcher.exe` → **`RESULT PASS=16 FAIL=0`**（含 `版本 1.9` / `四份产物哈希一致` / `控件 genBtn 已暴露` / `生成器可被「生成登录器」按钮命中` / `生成器 payload 仍是 v1.8` / `CONTRACT READY` / `DPAPI` / `gmPort=23103`） |
| 断言非空转（负向） | 把 exe 拷到仓库外的空目录再跑：`-RequireGenerator` → **`PASS=14 FAIL=2`**（两项生成器断言全红，报「未找到 S5A9Gen.exe」）；不带开关 → `PASS=16 FAIL=0`（只记录）。证明这两项真的会红，不是永远 PASS |
| 交付形态（客户端目录） | 客户端目录 `gen\` 放好生成器 + `payload\`，`launcher.json` 配 `generatorPath: "gen\\S5A9Gen.exe"` → 双击客户端目录登录器、点 `生成登录器` → 拉起 `E:\…\gen\S5A9Gen.exe`，状态行「已打开生成器：E:\…\gen\S5A9Gen.exe」。截图 `v19-cli-01-main.png`、`v19-cli-02-generator.png` |
| 端到端生成一次包 | 生成器填「验收包-S5A9」/ 版本 `1.8.0` / 输出 `dist\build-v19` → **生成成功**，状态行「✓ 生成成功：S5A9_验收包-S5A9_v1.8.zip（自检 19 项全过）」。产物 `dist\build-v19\S5A9_验收包-S5A9_v1.8\`（14 个文件）+ 同名 zip **90,760,104 B** / sha256 **`E2F5C16D25EB51F1751637F1EA0D1EC98127BDF46A38BA1FEAEC12E74F907DD1`**；包内 `S5A9Launcher.exe` = **v1.8.0.0 / 49,368,440 B / `0AFE73A0…` / Valid**（打的是兜底，不是 1.9）；`pack.json` / `ui\brand.json` 的 `title` 均为「验收包-S5A9」、端口 `gm 23103`。截图 `v19-cli-03-generating.png`、`v19-cli-04-generated.png` |
| 按钮点击 → 拉起生成器 | 主界面点 `生成登录器` → **`S5A9Gen.exe` pid 起、窗口「S5A9 登录器生成器」在前台**，状态行「已打开生成器：D:\deepseek work\launcher\S5A9Gen\publish\single\S5A9Gen.exe」，日志追加「生成器打包的是它 payload\ 里的 v1.8 兜底登录器（白名单只认 v1.8）；本机 Ver1.9 不会把自己当 payload」。截图 `v19-01-main-dark.png`（主界面深色 + 新按钮 + 成功状态）、`v19-02-generator.png`（生成器窗口） |
| CLI 编码 | `--version` → `再战魔界 · S5A9 登录器 Ver1.9` / `build 1.9.0.0`，stdout UTF-8，PowerShell 里中文不再 `����` |
| 按钮点击 → 拉起生成器 | 主界面点 `生成登录器` → **`S5A9Gen.exe` pid 起、窗口「S5A9 登录器生成器」在前台**，状态行「已打开生成器：D:\deepseek work\launcher\S5A9Gen\publish\single\S5A9Gen.exe」，日志追加「生成器打包的是它 payload\ 里的 v1.8 兜底登录器（白名单只认 v1.8）；本机 Ver1.9 不会把自己当 payload」。截图 `v19-01-main-dark.png`（主界面深色 + 新按钮 + 成功状态）、`v19-02-generator.png`（生成器窗口） |
| 失败路径 | `UseShellExecute=true` 时日志为「生成器启动失败 — An error occurred trying to start process '…\S5A9Gen.exe' … The system cannot find the file specified」（文件确实存在）；改 CreateProcess 后消失 |
| 回归 | 改密旧口令链路（`--change-pw` 错旧口令 → `CHANGE FAIL 旧密码不正确（本地原生握手未通过，未发任何写请求）`）、DPAPI 回填、23103 三处一致、四端口测试（`登录 / 游戏 / 网页 / GM 网页 全部正常`）均照旧通过 |
| 布局 1x / 1.25x / 1.5x | `--scale=1`（860×976）、`--scale=1.25`（1075×1220）、`--scale=1.5`（1290×1460）：`GM 设置` 与 **`生成登录器`** 同排五个按钮**不叠压**，第三行 `打开客户端目录 / 验证登录` 位置未动。截图 `v19-03-scale-125.png`、`v19-04-scale-150.png` |

### 11.3 Ver1.8 实测（2026-12-10，保留）

| 项 | 结果 |
|---|---|
| 编译 | `dotnet build -c Release` **0 警告 0 错误** |
| 发布 | `dotnet publish …` **49,368,440 字节**；两个校验目标打印 `[sign] build artifact: Valid / CN=S5A9 Studio …`、`[sign] publish artifact: Valid …` |
| 四份同哈希 | sha256 **`0AFE73A0CFF864216F1E72F0191BB672ADA1295E6959AB201817F98BC323A816`**（publish / bin\win-x64 / 客户端目录 / `%LOCALAPPDATA%\S5A9\`，四份 size 均 49,368,440、`Authenticode = Valid`） |
| 签名校验负向测试 | 手动把 exe 改坏 1 字节后跑校验目标 → 构建以 `Authenticode 校验失败：… 的签名状态不是 Valid，构建中止` **退出码 1**，证明校验真的会拦 |
| 启动自检（TEMP） | 正常环境：`[启动自检] TEMP 可写：C:\Users\Administrator\AppData\Local\Temp` |
| TEMP 拒绝写入场景 | 把 `TEMP` 指到不可写目录（`C:\Windows\System32\config` / 沙箱拒绝的 `%TEMP%`）启动 → 程序**正常起来**，日志：`[启动自检] TEMP 不可用，已回退到 <exe>\temp（原 TEMP：…，原因：UnauthorizedAccessException: Access to the path '…\s5a9_probe_xxxx.tmp' is denied.）` |
| ① 测试连接 | 四口全通：`15100 登录 channel → 通（42 ms）`、`15101 游戏 game → 通（23 ms）`、`15104 内嵌网页 → 通（24 ms）`、`HTTP http://<YOUR_HOST>:23103/gm/ → 200 OK（94 ms）` |
| ② 注册「已存在」分支 | 用已存在账号 `10000`：`预检：GET /api/accounts?account=10000 → 200 / 89 ms`、`· 账号 10000 已存在（revision=2）：服务端不覆盖密码，本次不提交、不重试。`；状态行「账号 10000 已存在，请换一个或直接登录…」，`注册账号` 按钮置灰 —— **未占用注册额度** |
| ③ 改密（错误旧密码，Ver1.8 重测） | 界面 `改密` → `100000`，旧密码故意写错 → 本地 `15101` 握手就失败，弹窗「旧密码不正确 · 本次没有提交改密 / 校验结果：账号或密码不正确（服务端断开连接）/ 账号 100000 的口令没有任何变化，revision 也没被占用」，状态行红字，日志「！旧密码校验未通过…（354 ms）—— 未提交改密」；随后 `123456` 仍 `AUTH OK`（**数据未变**）。CLI 侧同样：`--change-pw 100000 WRONG… → CHANGE FAIL 旧密码不正确（本地原生握手未通过，未发任何写请求）`。截图 `v18-01-wrong-oldpw.png` |
| ④ 改密（正确旧密码 → 改回，Ver1.8 重测） | 界面 `改密`：旧 `123456` → 新 `NewPass987` → `revision 24`；再用旧 `NewPass987` → 新 `123456` → `revision 25`，两次都是 `200`（日志 `✓ 改密成功：账号 100000，revision → 24（累计 945 ms；每次改密都重读账号拿一次性 nonce）`）。`100000` 最终口令仍为 `123456`。截图 `v18-02-change-ok.png` / `v18-03-reverted.png` |
| ⑤ 验证登录 | `--auth-check 100000 123456` → `AUTH OK 登录被接受（回包 opcode=1，len=72）`（只向 15101 握手一次，不写数据） |
| ⑥ 口令 DPAPI | 勾「记住密码」+`保存配置` → `s5a9-launcher-ui.json` 出现 `"password": "dpapi:v1:AQAAANCMnd8…"`；把该键**故意改回明文** `"123456"` 重启 → 自动迁移回 `dpapi:v1:`（日志「本机口令已从明文迁移为 DPAPI 密文（CurrentUser + 固定熵…）」），同用户重启自动回填账号 `100000`。截图 `v18-04-dpapi-migrated.png` |
| ⑦ GM 端口统一 | 客户端 `launcher.json` 原 `gmPort: 23102`（`gmWebPort: 23103`）→ `保存配置` 后为 `gmPort: 23103`、`gmWebPort: 23103`；UI 输入框 23103、`gmUrl` = `http://<YOUR_HOST>:23103/gm/`，三处一致 |
| ⑧ 可测性 | `--ui-selfcheck` → `UICHECK required=14 found=14 missing=-`、`PushButton=17`（Ver1.9 增 `genBtn`；含标题栏 5 个 chip/min/close） |
| ⑨ 契约探针 | `--gm-contract 100000 123456` → `GET revision=29 disabled=False`，错误 `oldPassword` → `HTTP 400 旧密码不正确`，`CONTRACT READY` |
| ⑩ 幂等自测 | `tools\verify-v18.ps1 -WriteAccount 100000` → **`RESULT PASS=18 FAIL=0`**（含 `CHANGE OK 新 revision 30` / 复位 `revision 31` / `验收账号 100000 口令可用`；Ver1.8 当时为 17 项，Ver1.9 多一项生成器命中断言） |
| ⑪ 开始游戏 | 预检 200 → 写 `client.ini` / `launcher.json` → `ARAD.exe` 起来并到 **选择角色**（`TestHero` Lv.1 鬼剑士 + `沫沫` Lv.7）：`v17_play_log.png`（启动票据 + 两个环境变量）、`v17_game_charselect.png`（选择角色界面） |
| ⑫ 布局 1x / 1.25x / 1.5x | `--scale=1`（860×976）、`--scale=1.25`（1075×1220）、`--scale=1.5`（1290×1460）三档**无重叠、无溢出**；1.5 档曾发现页脚第三行贴底被裁，已把页脚从设计 y=932 提到 926、高度 42 修掉：`v17_scale_1.png`、`v17_scale_1_25.png`、`v17_scale_1_5.png` |
| 自安装 | 从客户端 `_selftest\` 启动 → 弹提示（`v17_selfinstall_prompt.png`）→ 点「是」→ `%LOCALAPPDATA%\S5A9\S5A9Launcher.exe`（169,520 B）+ 桌面 `再战魔界 S5A9 登录器.lnk`（target 指向 LocalAppData，workdir 指向客户端目录） |
| Fix-ShellAsk | 把 `HKCR\exefile\EditFlags` 改成 REG_BINARY `38 07 00 00` → 脚本报「类型错误」并重写为 REG_DWORD `0x00010000`、其余 4 键 `[跳过]`、`[已刷新] SHCNE_ASSOCCHANGED`、`[完成]`；复测类型/值正确 |
| GM 设置（追加项自测） | 弹窗只有**注册令牌**一个输入框、**明文可见** `<REGISTER_TOKEN>`，带 `复制` / `验注册`；`验注册` 结果「注册令牌有效：单账号查询 200；`/api/kick` 已按权限拒绝（403）✓ 只有注册/改密权限」；保存后重开窗口**仍是同一明文**（`v17_gm_settings.png`、`v17_gm_settings_reopen.png`，两图文本一致） |

证据截图（在 `D:\deepseek work\launcher\S5A9Launcher\evidence\`；Ver1.7 旧图在 `D:\deepseek work\deploy\`）：
**Ver1.9**：`v19-01-main-dark.png`（深色主界面 + `生成登录器` 按钮 + 「已打开生成器」状态）、`v19-02-generator.png`（点按钮拉起的「S5A9 登录器生成器」窗口）、`v19-03-scale-125.png` / `v19-04-scale-150.png`（1.25x / 1.5x 布局）、`v19-cli-01-main.png`（**客户端目录形态**：状态行「已打开生成器：E:\…\gen\S5A9Gen.exe」）、`v19-cli-02-generator.png`（同一实例拉起的生成器）、`v19-cli-03-generating.png` / `v19-cli-04-generated.png`（生成过程与「✓ 生成成功：S5A9_验收包-S5A9_v1.8.zip（自检 19 项全过）」）。
**Ver1.8**：`v18-01-wrong-oldpw.png`（旧密码错误 → 弹窗 + 未提交改密）、`v18-02-change-ok.png`（改密成功 revision 24）、
`v18-03-reverted.png`（改回 123456，revision 25）、`v18-04-dpapi-migrated.png`（明文→DPAPI 自动迁移）。
Ver1.7 旧图：`v17_dark.png`（深色）、`v17_light.png`（浅色，含注册「已存在」状态）、`v17_test_connect.png`（四口自检）、
`v17_changepw_log.png`、`v17_play_log.png`（启动票据与环境变量）、`v17_game_charselect.png`（选择角色）、
`v17_scale_1.png` / `v17_scale_1_25.png` / `v17_scale_1_5.png`（1x / 1.25x / 1.5x 布局）、
`v17_gm_settings.png` / `v17_gm_settings_reopen.png`（注册令牌明文 + 重开一致）、`v17_register.png`（注册弹窗）、
`v17_selfinstall_prompt.png`（搬家提示）、`v17_register_exists.png`（早期构建的「已存在」弹窗内提示）。

### 待补（需一次「单发」人工执行）

1. **注册弹窗内「已存在」提示**：`注册账号` → 填 `10000` → 光标离开账号框即预检 → 截图弹窗内状态行。
2. **深色 + 壁纸截图**：深色主题下点 `壁纸`（浅色不启用壁纸，所以先切深色）→ 截图 `wallpaper\01-abyss.png` 生效效果。

> Ver1.7 里那条「改密错误旧密码弹窗」已在 Ver1.8 复测完成，见上表 ③。

## 十二、布局与缩放

`--scale=1` / `--scale=1.25` / `--scale=1.5` 用于在 100% 显示器上验收高 DPI 布局（`Skin\Controls\Dpi.cs` 的 `DevScale`）。
正常运行时按系统 DPI 自动取缩放，不需要带参数。自测截图脚本用 `UseShellExecute=false` 启动 + `PrintWindow` 截窗口，
不要用 `Start-Process` 循环拉起（本机会卡在 Shell 对话框上）。Ver1.9 现成的脚本：`bin\gen_proof.ps1`（**交付形态实测**：客户端目录拉起 → 点 `生成登录器` → 截主界面/生成器）、`bin\gen_run.ps1`（填品牌/版本/输出目录 → 点生成 → 等产物 + 截图）、`bin\reshot_gen.ps1` / `bin\reshot_main.ps1`（对已运行实例重截当前状态）、`bin\shot_v19.ps1`（拉起 → 截主界面 → 点 `生成登录器` → 截生成器窗口）、`bin\gen_click.ps1`（按坐标点击 + 截窗）。

## 十三、已知限制

- 未实现：伤害统计、连发、战斗力显示、多开（多实例）。
- 不做客户端文件自动修复/补丁下载。
- GM 工作台的管理页（角色/物品/邮件/踢人）仍走浏览器，登录器只覆盖账号注册/改密/单账号查询。
- 登录器**不再持有任何全权令牌**：需要 GM 写操作请走 `/gm/` 管理员口令登录。
- **DPAPI 换用户读不出**：`CurrentUser` 作用域，换 Windows 用户（或换机器）后 `password` 解不开，会被当作没记住口令——这是设计目标，本机没有第二用户可实测，按 API 语义保证。
- **外部 UIA 拿不到按钮角色**：`.NET 10` 自绘 `SkinButton` 从外部 UIA 看仍是 `ControlType=Pane`（`Name` 正确、`DoDefaultAction` 不可用）。外部自动化请按 `Name` 定位 + 坐标点击；进程内（含 `--ui-selfcheck`）能看到 `PushButton` + 默认动作「按下」。
- 改密后 `100000` 的验收口令固定复位为 `123456`（`verify-v18.ps1` 默认不做破坏性写，`-WriteAccount` 才跑并自动复位）。

---

## 十四、HTTPS 与证书固定（Ver1.10）

> 背景：服务端 23103 已切 HTTPS（TLS1.2/1.3，TLS1.0/1.1 禁用，明文 `http://` **直接断连**）。登录器的注册/改密/账号查询全部走这个端口，
> 所以 Ver1.10 起登录器自己也得会校验证书——**不允许用 `ServerCertificateCustomValidationCallback => true` 糊过去**。

### 14.1 信任模型（三道闸，缺一不过）

| 闸 | 做了什么 | 失败文案 |
|---|---|---|
| ① 链校验（**只信随包 CA**） | `X509Chain` + `TrustMode = CustomRootTrust`，`CustomTrustStore` 只放 `s5a9-ca.crt`；同时校验 SAN 主机名/IP | `证书校验失败：随包 CA 缺失 — <路径> 不存在或损坏（把 s5a9-ca.crt 放到登录器同目录）` / `证书链校验失败：…` / `证书主机名不匹配：…` |
| ② 叶子指纹固定（可选） | `launcher.json → gm.certSha256`（64 hex）。配了就必须相等；没配只记日志 | `证书指纹不匹配：实际 <TLS_LEAF_SHA256> ≠ 期望 0000…（launcher.json → gm.certSha256；服务器换证后要同步改）` |
| ③ `/api/tls` 交叉比对 | 同一个已 pin 的 handler 拉 `GET /api/tls`，把 JSON 里的 `certSha256` 与**握手时真实叶子指纹**比对 | 中止并提示两边指纹（防中间人替换 JSON） |

- 当前服务器叶子：`CN=S5A9 GM Web, O=S5A9, C=CN`，DER SHA-256 = `<TLS_LEAF_SHA256>`，`notAfter = 2029-12-09T16:31:53Z`，SAN = `IP <YOUR_HOST> / IP 127.0.0.1 / DNS localhost`。
- 随包 CA：`CN=S5A9 Dev CA, O=S5A9, C=CN`，`notAfter 2036-12-08`，1,566 B，落在 exe 同级 `s5a9-ca.crt`。
- **浏览器为什么会直接信任**：安装包里把同一张 CA 装进了本机 `LocalMachine\Root`（`certutil -addstore -f Root s5a9-ca.crt`）。
  登录器**不依赖**系统根存储——它只读随包文件，所以在没装过 CA 的机器上登录器照样能验过，浏览器则不会。

### 14.2 配置怎么写

```json
{
  "server": { "host": "<YOUR_HOST>", "gmPort": 23103, "gmWebPort": 23103 },
  "gm": {
    "token": "",
    "certSha256": "<TLS_LEAF_SHA256>"
  }
}
```

- `gm.certSha256` **可省**（省了就只做①+③）。填了就是硬固定：换证书必须同步改这里，否则一律中止。
- 兼容写法：`server.gmCertSha256` / 顶层 `gmCertSha256` 也认（小写化后比较）。
- **旧 `http://` 配置会自动升级**：`launcher.json` / ui json 里历史 `gmUrl` 若是 `http://…:23103/gm/`，加载时 `CleanGmUrl` 直接改成 `https://`，不需要用户手改，也不会出现「一半 http 一半 https」的混搭。

### 14.3 逃生开关（只有调试用）

```powershell
$env:S5A9_ALLOW_INSECURE_TLS = '1'
```

- 置位后跳过①③（②也不生效），**界面顶部强制出现红色横幅**：`⚠ 已忽略证书校验（仅调试）· S5A9_ALLOW_INSECURE_TLS=1`（控件名 `tlsBannerLabel`，窗口高度 +28，标题栏按钮同步下移）。
- 不允许静默：只要开了这个开关，横幅一定在；关闭窗口重开才会消失。
- 平时**不要**设它；`verify-v18.ps1` 也不依赖它。

### 14.4 换证书流程（服务端换证后照这个顺序）

1. 服务端生成新叶子（同一张 CA 签）→ 重启 23103；
2. 取新指纹：`curl -s https://<host>:23103/api/tls`（或 `S5A9Launcher.exe --tls-check`，日志里 `leaf …` 就是新指纹）；
3. 把新指纹写进各份 `launcher.json → gm.certSha256`；
4. 若换了 CA：把新的 `s5a9-ca.crt` 覆盖到**四份产物同级**（publish / bin\win-x64 / 客户端目录 / `%LOCALAPPDATA%\S5A9\`），并重新 `certutil -addstore -f Root` 给浏览器用；
5. 复验：`S5A9Launcher.exe --tls-check` 必须 `TLS OK https://…`，且 `verify-v18.ps1` 的 `HTTPS 证书固定握手` 仍 PASS。

### 14.5 自测

```powershell
S5A9Launcher.exe --tls-check                      # 走随包 CA + launcher.json 里的 pin
S5A9Launcher.exe --tls-check --pin=<另一串 hex>   # 故意用错 pin → 必须 FAIL（证明固定真的生效）
powershell -File tools\verify-v18.ps1 -RequireGenerator        # 含 gmUrl/pin 两条断言
powershell -File tools\verify-v18.ps1 -SkipTls                 # 无网 CI：只跳过握手断言，gmUrl 仍查
```

**反向验证（截图留证）**：把 `s5a9-ca.crt` 改名 → 点「GM 网页」→ 状态行红字 `证书校验失败：随包 CA 缺失 …`，日志 `GM 网页未打开`，浏览器**不会被拉起**；改名恢复后点一次即正常打开。

---

## 十五、生成登录器入口（Ver1.12）

> 用户原始需求：「将登录器加一个生成按钮，在软件上面直接生成上面这种界面的登录器」。
> 补丁稿 PATCH-生成按钮.md（由 launcher-web2 写）已在 Ver1.12 **合入**，本节是合入后的实际口径（补丁稿里的行号已漂移，以这里的函数名/行为为准）。

### 15.1 它做什么 / 不做什么

- 主界面「操作」卡片第二排第 4 个按钮 生成登录器（AccessibleName=生成登录器）→ 找到并**拉起独立的生成器进程** S5A9Gen.exe，由生成器自己出包（登录器**不**内嵌生成逻辑，也**不**把生成器源码/预设打进包里）。
- 生成器是独立进程，**不阻塞 UI**；拉起成功写一行日志 已启动生成器：<完整路径>，状态行同步。
- 找不到生成器**不静默**：状态行红字 未找到 S5A9Gen.exe，请把生成器放到登录器同目录或设置 generator.path，日志再补一行 已尝试：<候选路径…>，操作卡片右侧提示变红 生成器：未找到。

### 15.2 生成器放哪里（查找顺序）

launcher.json 的 generator.path 优先；没配就按下面的顺序找（**第一个存在的就用**）：

| 顺序 | 位置 | 说明 |
|---|---|---|
| 1 | launcher.json → generator.path | 相对路径按**登录器 exe 所在目录**解析；兼容旧键 generatorPath、client.generatorPath |
| 2 | <登录器目录>\S5A9Gen.exe | 最省事：和登录器放一起 |
| 3 | 逐级上溯 7 层，每层看三种形态 | …\S5A9Gen.exe、…\S5A9Gen\publish\single\S5A9Gen.exe、…\S5A9Gen\bin\Release\net10.0-windows\win-x64\S5A9Gen.exe（仓库开发形态天然命中） |
| 4 | %LOCALAPPDATA%\S5A9\S5A9Gen.exe | 本机安装形态 |

launcher.json 写法（示例，二选一）：

```json
{ "generator": { "path": "gen\\S5A9Gen.exe" } }
```

```json
{ "generator": { "path": "D:\\deepseek work\\launcher\\dist\\S5A9Tools\\S5A9Gen.exe", "passServerArgs": false } }
```

**交付形态建议**：整个工具包目录（S5A9Tools\：S5A9Gen.exe + 它自己的 payload\）整体拷到客户端目录下，然后把 generator.path 写成相对路径 gen\\S5A9Gen.exe —— 这样换机器/换盘符都还能用；写绝对路径则只在这台机器有效。

> 注意：生成器自己是以 **AppContext.BaseDirectory** 找 payload\（payload\S5A9Launcher.exe、payload\S5A9Launcher.Web.exe、payload\ui\…），所以**只拷 exe 不拷 payload 是跑不通的**，点生成会报「找不到…（应放在 payload\ 下）」。

### 15.3 为什么不默认把服务器参数传给生成器

S5A9Gen.exe 的 GUI 把 **rgv[1] 当 preset 文件路径**（--preset），登录器若默认传 host/port，生成器会报「找不到参数文件」。所以默认**只启动、不传参**；确实需要预填时在 launcher.json 写：

```json
{ "generator": { "path": "gen\\S5A9Gen.exe", "passServerArgs": true } }
```

开启后按 host / 游戏端口(15101) / GM 端口(23103) 三个位置参数传入（生成器支持就用，不支持会忽略）。

### 15.4 与「payload 白名单」的关系（别搞混版本）

- 生成器**只认 v1.8 的兜底登录器**当 payload（payload\S5A9Launcher.exe 的 FileVersion 必须 1.8.*），这样生成出来的包在没网/兜底场景仍可用；
- 主登录器本体已经是 **v1.12**，**不会被当成 payload**——它只是"拉生成器"的那一端；
- 所以「主登录器版本」与「payload 版本」是两条独立的线：升级主登录器（1.9→1.10→1.11→1.12）**不需要**动 payload，也不要把新版本 exe 覆盖进 payload\；
- 自测会同时看两边：--gen-path 打印 payload <ver> <path>，`tools\verify-v18.ps1 -RequireGenerator` 里 生成器 payload 仍是 v1.8 一项会判红（不是 1.8.* 就打不了包）。

### 15.5 自测与验收

```powershell
S5A9Launcher.exe --gen-path                  # 解析过程 + payload 版本（0=命中 / 2=未命中）
S5A9Launcher.exe --gen-check                 # 验收口径（0=GEN OK / 3=GEN MISSING）
powershell -File tools\verify-v18.ps1 -RequireGenerator
```

`verify-v18.ps1` 里相关断言：控件 genBtn 已暴露、生成器可被「生成登录器」按钮命中（直接问运行时 --gen-path，脚本**不再自己写一套上溯规则**）、生成器 payload 仍是 v1.8、--gen-check 命中（GEN OK / exit 0） / --gen-check 未命中契约（GEN MISSING / exit 3）。

**反向验证（截图留证，Ver1.12 实测）**：把 S5A9Gen.exe 改名 → 点按钮 → 红字 未找到 S5A9Gen.exe… + 生成器：未找到（evidence\v112-02-gen-missing.png）；改名恢复后再点 → 生成器窗口出现且日志 已启动生成器：…（112-03-gen-launched.png / 112-03b-launcher-log.png）。

## 十六、在线状态与维护提示（Ver1.15）

### 16.1 为什么要它

服务器重启时，ARAD 要么连不上 15101、要么连上后立刻被踢，玩家看到的只是一个裸的 `-1`（或窗口一闪没了）。Ver1.15 把这件事前移到**握手阶段**：进不了门就不让启动，并且把"是登录口不通、游戏口不通、还是公告说在维护"讲清楚。

### 16.2 门禁判定（`NetState.cs`）

一次评估 = 两个 TCP 探测（`NetProbe.TcpAsync`，超时 3000ms）+ 一份公告（可空）：

| 情况 | `Reason` | 能否启动 | 服务端灯 | 提示 |
|---|---|---|---|---|
| 15100 与 15101 都通、无维护公告 | `ok` | ✅ | 绿 `服务端：在线 15100/15101` | 无 |
| 15100 与 15101 都通、`maintenance.enabled=true` | `maintenance` | ❌ | 黄 `服务端：维护中` | 顶部黄条 `维护中：<message>（剩余 N 分）` |
| 游戏口 15101 不通 | `offline` | ❌ | 灰 `服务端不可达` | `游戏端口 15101 不通` |
| 登录口 15100 不通 | `offline` | ❌ | 灰 `服务端不可达` | `登录端口 15100 不通` |
| 两个都不通 | `offline` | ❌ | 灰 `服务端不可达` | `登录 15100 / 游戏 15101 全部不通` |

- 门禁在**启动时**跑一次，之后每次点「开始游戏」再跑一次（不缓存结论，避免"刚维护完还拦着"）。
- 点被拦时弹 `MessageBoxButtons.RetryCancel`：首行 `服务器维护中或暂时离线，游戏无法启动。`（维护公告在时首行是 `服务器维护中，游戏无法启动。`），第二行是上表最后一列的细节，点「重试」就地重跑门禁。
- 不可启动期间 `开始游戏` 是**真禁用**（`Enabled=false`，灰底且点不动），不是只弹框。

### 16.3 维护公告契约

```
GET https://<host>:23103/launcher/notice.json     # 唯一允许不带 X-GM-Token 的接口
```

```json
{ "maintenance": { "enabled": true, "message": "服务器维护中，预计 12:30 恢复", "endAt": "2026-12-11T12:30:00+08:00" } }
```

- 解析口径（`LauncherNotice.Parse`）：空体 / 坏 JSON / 非对象 / 没有 `maintenance` → 一律当"没有维护"；`enabled` 支持 `true`/`"true"`/`1`；`endAt` 用 `DateTimeOffset.TryParse`（RFC3339 带时区最稳）。
- 轮询：**15s 一次**；请求失败（404/超时/TLS 失败）**静默**——保持上一次状态，不写日志、不弹框（服务端还没上这个接口时不影响任何功能）。
- 黄条文案：`维护中：<message>`；`endAt` 有效时追加括注，由 1s 定时器刷新；到点后显示"已到预计时间"而不是负数。
- **括注按 message 内容自适应（Ver1.15.1）**：message 里已经写了时间/恢复预期（含「预计」「恢复」「维护」）时只追加 **`（剩余 N 分）`**，避免出现「维护中：服务器维护中，预计 12:30 恢复（预计 12:20 恢复，剩余 12 分）」这种读起来像两个时间的写法；message 不含这些词时才用完整形式 `（预计 HH:mm 恢复，剩余 N 分）`。倒计时一律以 `endAt` 为准；message 与 `endAt` 的时间不一致时不改写 message。
- 显隐黄条时会同步调整 `ClientSize`/`MinimumSize` 高度（26px），内容整体下移，不裁切。

### 16.4 被踢下线（尽力而为）

ARAD 进程退出后读 `ExitCode`：`-1`、`4294967295`（无符号 -1）、`1` 这三种当作"可能是服务器重启"：

```
! 客户端已断开（可能是服务器重启维护，请等提示消失后重试）（ARAD 退出码 -1）
```

状态行同步写这条；**不弹红色错误框**。此时若有维护黄条，状态行以维护文案优先（`服务器维护中：…`）。其它退出码保持原样（只记退出码）。

### 16.5 实测与自测

- 证据截图（`D:\deepseek work\deploy\`）：`v15_offline.png`（`服务端不可达` + `开始游戏（暂不可用）` + 日志 `! 门禁 offline: 登录 15100 / 游戏 15101 全部不通`）、`v15_maint.png`（黄条 `维护中：服务器维护中，预计 12:30 恢复（预计 12:20 恢复，剩余 12 分）` + `服务端：维护中` + 按钮灰）、`v15_recovered.png`（`服务端：在线 15100/15101` + 金色可点 + `公告：读取成功（无维护）`）。
- 命令行验收（不依赖真实服务器状态）：

```powershell
S5A9Launcher.exe --gate-check --sim-offline                    # → play=BLOCKED reason=offline，exit 2
S5A9Launcher.exe --gate-check --notice-file=D:\tmp\notice-on.json   # → play=BLOCKED reason=maintenance，exit 2
S5A9Launcher.exe --gate-check --notice-file=D:\tmp\notice-off.json  # → play=OK reason=ok，exit 0
S5A9Launcher.exe --notice-check --notice-file=D:\tmp\notice-on.json # → NOTICE enabled=true … + BANNER 维护中：…（剩余 N 分）
```

`tools\verify-v18.ps1` 里对应四条断言：离线时「开始游戏」不可用（BLOCKED/offline，exit 2）、公告 maintenance.enabled=true 时禁止启动（BLOCKED/maintenance，exit 2）、恢复后可启动（play=OK reason=ok，exit 0）、维护黄条文案含「维护中：」与剩余分钟。**假 JSON 由脚本自己写进 `%TEMP%\s5a9-verify-v115\`，不碰真实服务器。**

### 16.6 已知限制

- 公告轮询 15s，最坏情况有 15s 的延迟窗口；门禁本身的 TCP 探测是实时的，所以"端口刚断"能立刻拦，"公告刚开关"最多晚 15s。
- 维护期间「测试连接 / 检查客户端 / 注册 / 改密」不拦（这些是排查手段，拦住反而没法确认服务器状态）。
- 只探测 `channelPort` / `gamePort`；`webPort`(15104) 与 `gmPort`(23103) 不在门禁里（它们不参与启动判定）。
- 退出码判定是"尽力而为"：游戏自己崩在别的地方也可能给 `1`，文案用「可能是服务器重启维护」，不宣称一定是维护。