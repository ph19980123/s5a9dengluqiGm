# S5A9 登录器生成器（S5A9Gen）

给下游开服的人用的品牌化打包工具：填品牌名 → 生成一套「双击即用」的登录器 + 说明。

## 一、怎么用

```powershell
# 界面
S5A9Gen.exe

# 预置参数直接出包（无人值守 / 批量）
S5A9Gen.exe --preset 预设.json --generate
```

预设文件格式见 `tools\gen_preset_s5a9.json`（品牌名、公告、服务器四端口、客户端目录都在里面）。
产物落在 **`out\<品牌>_v1\`**，同时打一个同名 zip。

### 品牌实时预览（界面右半边）

改左边任意字段（标题 / 胶囊 / Logo 字号与副标题 / 背景图 / 信息卡三行 / 公告列表 / 服务器地址与四端口 /
主题 / 底部文案 / 版本号），右边预览 **150ms 防抖后立刻跟着变**，不用先出一次包再看效果。

- **渲染的就是产物本身**：`payload\ui\` 那一套 `index.html / app.js / app.css` 用 WebView2 跑在
  `https://app.local/`（`SetVirtualHostNameToFolderMapping`），每次改动写一份临时 `brand.json` 再让前端重绘；
  不连 CDN、`AreDevToolsEnabled=false`、不另做一套 WinForms 假预览。
- 顶部可切 **登录页 / 注册页**（对应产物里的两个面板状态）与 **深色 / 浅色**（同一套 `body.light` 主题），
  「刷新预览」= 强制重载。
- 预览不联网、不落品牌包：临时 `brand.json` 写在 `%LOCALAPPDATA%\S5A9Gen\preview\`（不可写时退 `%TEMP%`，
  再退 exe 目录的 `preview-cache\`），退出时清理。
- **没装 WebView2 运行时**：预览区显示「未安装 WebView2 运行时，预览不可用；生成功能不受影响」，
  `--generate` 与界面上的「生成登录器」完全照常工作（预览是可选件，不参与出包链路）。

## 二、发布 / 维护注意（踩过的坑，务必看）

### 出包检查清单（每次往 `dist\` 交付前逐条走）

1. **删 `*.log`**：`debug.log`（搜狗等输入法的 Chromium 日志会往程序目录写）、`startup.log`、`crash.log`。
2. **删 `preview-cache\`**：品牌实时预览的 WebView2 缓存。v1.21 起预览缓存已改到 `%LOCALAPPDATA%\S5A9\gen\preview-cache\<pid>`，**程序目录下不该再出现**（旧版跑过会留一份）。
3. **删 `data\`**：WebView2 用户数据 + `launcher.json` + `launcher.log`，界面跑过一次就会生成。
4. **`payload\` 必须与当次对外发行版 A 包逐字节一致**：`payload\S5A9Launcher.Web.exe` 的版本/哈希对得上 A 包主 exe，且 `ui\app.js`、`ui\app.css`、`ui\index.html`、`ui\brand.json` 四个文件哈希与 A 包全等（用 `Get-FileHash` 逐个比）。
5. **交付目录只应剩四项**：`S5A9Gen.exe`、`payload\`、`README.md`、`启动生成器.cmd`。

1. **payload 就是「素材」，不是编译产物**
   v2.1 起 `payload\` 放的是**整个自包含包**（目录式，257 个文件 / 117.94 MB）：`S5A9Launcher.Web.exe` + `S5A9Launcher.Web.dll` + `S5A9Launcher.Core.dll` + `s5a9-ca.crt` + `ui\` + 随包 .NET 运行时（`coreclr.dll` 等，约 111 MB）。
   做法：把 `dist\S5A9-Launcher-Release-v2.1.0-selfcontained-win-x64` 整个复制过来，**删掉** `S5A9Launcher.exe`（原生兜底）、`启动登录器.cmd`、`文件清单-FILES.md`。
   不要再塞框架依赖版（根部运行时只有 2 MB、没有 `coreclr.dll`）：玩家机器没装 .NET 10 桌面运行时双击起不来，生成器会直接拒绝。

2. **刷新 payload 的顺序很关键**
   主登录器或 Web 壳重新发布之后，必须按这个顺序刷：
   ```
   robocopy ..\..\dist\S5A9-Launcher-Release-v2.1.0-selfcontained-win-x64 payload /MIR /XF S5A9Launcher.exe 启动登录器.cmd 文件清单-FILES.md
   ```
   **而且如果生成器自己是从别的目录（比如 `C:\ProgramData\s5a9-v18`）跑的，那份拷贝自己的 `payload\` 也要一起刷** ——
   否则生成器用的是它脚边那份旧 payload，你会得到「昨天版本的登录器」却以为已经更新了。这是本项目真实踩过的坑（v1.7 混进包里）。

3. **版本硬门槛（不许绕过）**
   生成前会检查 payload：

   | 检查项 | 要求 | 不满足时 |
   |---|---|---|
   | `payload\S5A9Launcher.Web.exe` 的 `FileVersion` | `>= 2.1.0.0` | 拒绝生成，红字列出实际版本 |
   | 同一个 exe 的 `sha256` | 在 `CoreExeWhitelist` 白名单内（首位 `8934803B…928B`） | 拒绝生成，红字列出实际哈希 |
   | payload 根部运行时 | `>= 50 MB` **且**带 `coreclr.dll`（目录式自包含） | 拒绝生成（框架依赖版只有 ~220 KB） |

   三项是 **AND** 关系，缺一不可。
   白名单里仍保留历代哈希（1.8 的 `0AFE73A0…`、2.0 的 `A5C1…`），**只用于代际识别**（一眼看出某个老包是哪一代打的），
   版本门槛照样会拦老版本。

   为什么要卡：**v1.7 的「改密」没有旧口令校验**，等于把账号劫持面发给下游；1.8 又缺 HTTPS GM 链接
   （Ver1.10）与口令 6–64 前置校验（Ver1.11）。白名单在主登录器改版后要同步更新
   （`PackageBuilder.cs` 的 `CoreExeWhitelist` 与 `CoreExeMinVersion`）。

4. **单文件 exe 不要再改资源**
   `UpdateResource/EndUpdateResource` 会把 PE 镜像之后的 bundle 整段截断（实测 49 MB → 9.9 MB，签名也随之失效）。
   所以生成器对自包含单文件**跳过**改图标/改版本，品牌信息全部走 `ui\brand.json`；
   任务栏图标由 `S5A9Launcher.Web\BrandIcon.cs` 在运行期从包根的 `app.ico` / `ui\img\logo-mark.png` 读取。
   想看品牌图标，就保证产物包里带着 `app.ico`。

5. **签名：两种模式，选错了会出坏包**
   生成器**会**对产物里那两个 exe 做处理，两条路径的签名语义完全不同：

   | 模式 | 做什么 | 签名 | 包内 exe 与 payload 的关系 | 需要证书吗 |
   |---|---|---|---|---|
   | 标准（默认） | 打品牌图标 + 改版本信息，然后**重新签名** | `Valid` | 哈希**必然不同**（资源被改过） | **需要** |
   | `--no-patch` / 界面勾选「保留原签名」 | 不碰资源，原样拷贝 | 沿用 payload 原签，自检要求仍 `Valid` | **逐字节相同** | 不需要 |

   - **换一台机器出包，必须带上 pfx 与口令**：`S5A9_SIGN_PFX`（pfx 路径）+ `S5A9_SIGN_PWD`（口令），
     或者在那台机器上装 `CN=S5A9 Studio` 代码签名证书（`Cert:\CurrentUser\My`，可用 `S5A9_SIGN_STORE` 指到别的存储）。
   - **没有证书就别硬上标准模式**：`UpdateResource` 改完资源会把原签名打坏，再签又签不上——Windows 会报「签名不可用」，
     比不签名更容易被 SmartScreen 拦。现在遇到这种情况生成器**直接报错中止、不产出 zip**，提示文案会告诉你缺什么。
   - `pack.json` 记录 `noPatch` 与 `signature`（`resources-patched-resigned` / `payload-untouched`）+ 每个文件的 sha256，
     自检会断言：两个 exe `Valid`；标准模式「签名证书 Subject 含 S5A9」；no-patch 模式「与 payload 逐字节一致」。
   - 想自己核：`Get-AuthenticodeSignature .\S5A9Launcher.Web.exe | Select Status, @{n='Subject';e={$_.SignerCertificate.Subject}}`。

6. **单文件自解压依赖 `%TEMP%` 可写（真实崩溃点）**
   `PublishSingleFile` 的 exe 启动时先把自己解压到 `%TEMP%\.net\<名字>\` 再跑。360/腾讯管家这类
   AV 会锁 `%TEMP%`，此时 `Application.EnableVisualStyles()` 一路抛到
   `SafeFileHandle.CreateFile → ThemingScope.CreateActivationContext`，进程直接 `0xE0434352` 退出，
   用户看到的就是「双击没反应 / 一闪而过」。

   处理办法（已经落进代码，新机器别再踩）：
   - 两个工程（`S5A9Gen`、`S5A9Launcher.Web`）的 `EnableVisualStyles` / `SetCompatibleTextRenderingDefault`
     / `SetHighDpiMode` 全部包了 try/catch：失败只少主题，不再崩；
   - 产物包里自动带 **`启动登录器.cmd`**，内容是
     `set DOTNET_BUNDLE_EXTRACT_BASE_DIR=%~dp0.extract` 再 `start` 主 exe —— 解压落到包自己的 `.extract\`，
     绕开 `%TEMP%`；`README.txt` 里也写了「双击没反应就改用这个 cmd」。
   - 复现/自测方法：把 `TEMP`/`TMP` 指到一个只读目录（或 `icacls` 去掉写权限），再双击 exe；
     修复后应当能正常出界面（只是控件没主题）。


## 三、自检都查什么

- 文件齐全（exe / launcher.json / README.txt / pack.json / ui 五件套）
- `brand.json` 可解析且与界面填的 title/host/announcements 一致
- 两个 exe 的 Authenticode = `Valid`
- Web 壳是自包含单文件（≥ 50 MB），运行时齐全（payload 总量 > 50 MB）
- 兜底登录器版本/哈希门槛（见上）
- 随包 CA `s5a9-ca.crt` 存在（缺了直接报错，不生成半个包）
- `ui\app.js` 的 `gmUrlFrom` 只拼 `https://`（防止品牌包又把 GM 地址拼成 http）
- 生成 zip 并打印大小

日志同时写在生成器右侧面板；无人值守跑 `--preset … --generate` 时日志打到 stdout（自己重定向成文件即可，例如 `> gen.log 2>&1`）。


## 四、HTTPS / 自签 CA 与指纹放行（23103 已切 TLS）

GM 网页端口 `23103` 现在是 **HTTPS + TLS 1.3**，明文 `http://` 会被服务端直接断连；
`gm_session` 带 `Secure`，另有 HSTS。生成出来的品牌包必须能连上这套自签证书，所以：

**1. 随包 CA**

- `payload\s5a9-ca.crt`（1,566 B）会随 Web 壳一起拷进产物包，和 `S5A9Launcher.Web.exe` 同目录。
- 生成器打包时会依次在「Web 发布目录 → 生成器自己的目录 → `payload\`」找这个文件；
  **找不到就报错中止**（`找不到随包 CA …`），不会生成一个连不上 GM 的包。
- 客户端侧只信任这一个 CA + 主机名/SAN 匹配（`S5A9Trust`，不是 `=> true` 全放行）。

**2. 指纹放行**

- 服务端叶子证书 DER 的 SHA-256：
  `<TLS_LEAF_SHA256>`
  （`S5A9Trust.DefaultLeafSha256`，`S5A9Trust.cs:33`）
- 这个值是**证书内容**的摘要，从服务端现取：

  ```powershell
  $c = (New-Object Net.Sockets.TcpClient 'HOST', 23103)
  $s = New-Object Net.Security.SslStream($c.GetStream(), $false, {$true})
  $s.AuthenticateAsClient('HOST')
  [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($s.RemoteCertificate.GetRawCertData())).Replace('-','').ToLower()
  ```

- WebView2 只有在 `ServerCertificateErrorDetected` 里比对指纹一致才 `AlwaysAllow`，并显示黄条
  「已按证书指纹放行自签 CA（S5A9 Dev CA）」；不一致 `Cancel` 并显示「证书指纹不匹配」+ 期望/实际指纹。
  另外因为本机证书库通常已装 `S5A9 Dev CA`，事件可能不触发，所以 GM 窗口加载前还有一次
  `S5A9Trust.ProbeTlsAsync()` 预检，预检不过直接出「已阻止连接」页。

**3. 换证书要改哪里**

| 场景 | 改这里 |
| --- | --- |
| 只换叶子证书 | `S5A9Trust.DefaultLeafSha256` 重新发布 Web 壳；或品牌包 `brand.json` 加 `"gmCertSha256": "<新指纹>"`；临时调试用环境变量 `S5A9_GM_CERT_SHA256` |
| 换 CA | 覆盖 `payload\s5a9-ca.crt`（和 Web 壳的 `s5a9-ca.crt` 保持同一份） |
| 换主机/端口 | 生成器界面的 `服务器地址` / `GM 网页端口`，会写进 `brand.json` 与 `pack.json` |

期望指纹优先级：**`S5A9_GM_CERT_SHA256` 环境变量 > `brand.json:gmCertSha256` > 内置常量**。
自检里还会校验包内 `ui\app.js` 的 `gmUrlFrom` 只拼 `https://`，避免品牌包残留 http 地址。

## v1.17 · 清单驱动的壁纸与品牌背景图

- 「背景大图」仍落到 `ui\img\wallpaper\brand.png`，并写进 `ui\img\wallpaper\wallpaper.json`
  的 `items[0]`（`title:"自定义背景"`、`tag:<版本号>`、`mode:"cover"`、`safe:"right"`），
  同时 `brand.json.wallpaper = "brand.png"`、`pack.json.wallpaper = "img/wallpaper/brand.png"`。
- 自检项从「必须有三张内置 png」改为「清单或品牌壁纸至少一个存在」：
  `✔ 壁纸资源：wallpaper.json（清单驱动） / 有品牌壁纸`。
- 预览（GenForm 右侧 WebView2）与产物同一套 `ui`：清单读 `wallpaper.json`，`brand.png` 排第一。
- 生成器版本随主版本走：`S5A9Gen 1.17.0`（`pack.json.generator` 取自身 AssemblyVersion）。
- 门槛不变：Web 壳 ≥ 1.13.0.0 且 50 MB 以上自包含单文件；原生兜底 ≥ 1.12.0.0 且在哈希白名单内。

## 为什么主推「目录版」（TEMP 被拦时单文件解包会挂）

v1.18 起 `dist\S5A9-Launcher-v1.18-win-x64\` 是**目录版**：`S5A9Launcher.Web.exe` 只有 231 KB，
旁边是 `coreclr.dll` 等 255 个自包含运行时文件，**双击直接跑，全程不碰 `%TEMP%`**。

单文件版（`S5A9-Launcher-v1.18-single-win-x64.zip`，可选形态）是另一种打包方式：exe 里塞着 109 MB
运行时，启动前必须先把它们解压到磁盘，.NET 默认解压到 `%TEMP%\.net\<程序名>\`。实测在装了安全软件
/ 管家 / 受控策略的机器上会直接失败：

```
Failure processing application bundle.
Failed to create directory C:\Users\<用户>\AppData\Local\Temp\.net\S5A9Launcher.Web\<hash>
for extracting bundled files. Error code: 5
```

表现就是「双击没反应」或「窗口一闪就没了」。注意 **ACL 是正常的**（Users 有 Modify、管理员 FullControl，
PowerShell 自己往 TEMP 写文件也成功），是安全软件对这个目录/进程的拦截，改权限没用。

因此：

1. **主交付用目录版**，`启动登录器.cmd`、`安装.cmd`、`README.txt` 都以目录版为准；
2. 需要单文件版时，**必须用包内自带的 `启动登录器.cmd` 启动**——它会把解压目录钉在包内 `.extract\`
   （写探测失败才退 `%LOCALAPPDATA%\S5A9\bundle`），绕开 `%TEMP%\.net`；
3. 直接双击单文件 exe 仍可能踩到 TEMP 拦截，这是 .NET 单文件在启动早期就要解包的固有行为，
   本程序在 `Main` 之前的兜底无法介入。

## 关于画面里的「点阵噪点」（v1.18 已修）

真实窗口里曾经能看到的白色点阵噪点（登录卡右侧、左下角、状态栏上方），根因不在抓屏，而在页面：
.bg-scan 的 1px 条纹、.bg-grain 的 0.5px 点阵、半透明卡片玻璃 --glass、标题栏渐变与
adial-gradient 暖光/暗角，在 WebView2 的 GPU 合成路径上会被 Skia 抖动成块状噪点。
修法是：停用前后两层、把玻璃提到接近不透明（深 .93 / 浅 .95）、标题栏改纯色、
暖光与暗角预烘焙成 ui\img\bg-deco-dark.png / g-deco-light.png。

注意：CDP Page.captureScreenshot 与 CapturePreviewAsync 走软光栅，看不出这个问题；
UI 验收必须同时出 CopyFromScreen 的真实窗口截图（脚本 deploy\gdi_test.ps1）。
