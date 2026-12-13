# S5A9

**DNF（地下城与勇士）95 级自建服务端 · 客户端登录器 · GM 网页工作台 · 品牌包生成器**

S5A9 是一套完整的私服技术栈：用 C# / .NET 10 重新实现的服务端（登录、频道、城镇、副本、组队、商城、
邮件、公会、拍卖……），配套 Windows 客户端入口（WebView2 界面壳 + 品牌包生成器；原生 WinForms 登录器已退役，源码仅作为共享核心的编译来源保留，不再分发），
以及一个只跑在服务端本机/内网的 HTTPS GM 工作台。

> **用途声明**：本项目仅用于**技术研究与私服自建**。仓库内**不包含任何官方客户端资源**——没有
> `ImagePacks2`、没有 `Script.pvf`、没有官方美术/音频/字体。运行服务端需要你**自备**合法的客户端与
> PVF 数据文件（见 [客户端接入](#7-客户端接入)）。项目与 Neople / 腾讯 / NEXON 无任何关联，
> 《地下城与勇士》及相关素材的商标与著作权归其各自权利人所有。

派生自上游 **[95JP-Store](https://github.com/)**，遵循 **GNU GPL v3**（见 [LICENSE](LICENSE) 与
[NOTICE.md](NOTICE.md)）。

---

## 1. 是什么

| 组件 | 说明 | 技术栈 |
|---|---|---|
| **服务端** `src/Server/DfoServer` | 频道服 / 游戏服 / 原生端口 / 充值 HTTP / GM HTTPS 全部在一个进程内多路复用；数据落 SQLite；PVF 由 `PvfLib` 解析 | .NET 10，ASP.NET Core（仅用 Kestrel），Microsoft.Data.Sqlite |
| **PvfLib** `src/Tools/PvfLib` | `.pvf` 归档与脚本 token 解析库（装备、技能、副本、任务、光环、随机属性……） | .NET 10 |
| **ArchitectureCheck** `src/Tools/ArchitectureCheck` | Roslyn 分析器：编译期强制分层依赖（`Game` 不许反向依赖 `Network` 等） | Roslyn（随 SDK 提供） |
| **登录器（原生，已退役）** `launcher/native` | 早期 WinForms 登录器。**不再分发、不再维护**；源码仍被 `launcher/core` 以 `<Compile Include="..\S5A9Launcher\*.cs" />` 链接编译（`ClientInspector` / `GameLaunch` 等共享实现），**不要删除该目录** | .NET 10 WinForms |
| **登录器（Web 壳）** `launcher/web` | WebView2 承载的同一套功能，界面是 HTML/CSS/JS | .NET 10 WinForms + WebView2 |
| **共享核心** `launcher/core` | 两台登录器共用的登录协议、设备指纹、凭据加密、客户端拉起、规则校验 | .NET 10 |
| **生成器** `launcher/generator` | 品牌包生成器：把服务器地址/端口/注册令牌编译期烘焙进登录器、替换图标与版本号、重新签名出包 | .NET 10 WinForms + WebView2 |
| **GM 工作台** `src/Server/DfoServer/GmWeb` | 网页后台：账号/角色/邮件/商城/活动/统计/试衣间，HTTPS + 会话 | HTML/CSS/JS（无框架）+ 服务端内嵌资源 |

服务端自测入口内置在同一个二进制里（`--selftest-*`），不需要额外的测试工程。

## 2. 与上游 95JP-Store 的关系

本仓库是 **95JP-Store（GPL-3.0）的衍生作品**，保留上游全部版权声明，并以同一许可证发布。相对上游，
S5A9 的主要改动（按模块）：

1. **认证与改密策略**：注册/改密统一口令强度校验（≥6 字符）、旧口令校验失败的原因分类、
   登录器侧凭据用 DPAPI 加密落盘（不再明文）。
2. **GM 网页**：管理端口改走 **HTTPS**（自带 CA + 叶子证书指纹校验），登录态改为**服务端会话**
   （`gm-sessions.json` 持久化，空闲超时 + 绝对过期），令牌只认 `X-GM-Token` 请求头，
   页面只认会话 Cookie；新增 CSRF 校验与来源校验。
3. **试衣间（衣柜/预览）**：GM 端可选角色、时装、光环、武器外观并生成预览图，支持"仅预览"与"实际应用"两条路径。
4. **端口分工**：充值页从游戏端口拆出，独立 `15104` HTTP 服务；频道入口、组队中继各自独立端口段。
5. **注册限制与设备维度**：按 `ip|device` 与 `ip` 双维度限流（10 分钟 5 次失败 → 锁 15 分钟），
   配合注册令牌与设备指纹，抑制批量注册。
6. **组队 UDP 中继修复**（`Network/Relay/PartyRelayService.cs`，四条整改，详见
   [docs/relay-fix-report.md](docs/relay-fix-report.md)）：
   - **M1 源端口重学**：两人同时换端口不再被永久丢弃（超时静默者才有资格重学，活跃映射不动）；
   - **M2 端口池耗尽**：不再抢占活跃队伍，改为拒绝新队伍并给出可观测状态；
   - **M3 每腿令牌桶**：只做超速统计（`Overspeed`），超限不丢包；
   - **M6 端点表 `Mtu` 白名单**：过滤异常 MTU 值，避免大包被中继放大。
7. **账号统计 / 活跃度**：在线时长、登录次数、活跃度分档接入 GM 工作台，新增统计接口与看板。
8. **一键部署脚本**：服务端部署包（`S5A9-Server-Deploy`）内含 `deploy.sh`，把建用户、建目录、
   systemd、证书、首启口令、注册令牌一次做完；本仓库只保留可复用的运维脚本（见 [deploy/](deploy/)）。

上游与本仓库的差异**不保证**与上游未来版本自动合并。

## 3. 架构与端口

单进程多监听：`DfoServer` 同时开频道/游戏/原生/充值 HTTP/GM HTTPS 五个面，内部按端口分流协议。

| 端口 | 协议 | 用途 | 备注 |
|---|---|---|---|
| `15100` | TCP | 频道服（选服、频道列表、进入频道） | 客户端"频道"连接 |
| `15101` | TCP | 游戏服（城镇/副本/背包/技能/社交全部主链路） | 客户端"游戏"连接 |
| `15104` | HTTP | 充值页 / 注册页（对外） | 与 GM 端口完全隔离 |
| `15106` | TCP | 原生协议端口（原生登录器直连） | 兼容旧客户端登录器 |
| `15300`–`15343` | TCP | 频道入口段（每个频道一个监听） | `--channel-entry-port-base` 起算 |
| `15200`–`15263` | UDP | 组队中继（PartyRelay） | 每个队伍一腿，端口池 |
| `23103` | HTTPS | GM 工作台（`/gm`、`/api`） | 需 TLS 证书 + 会话 |
| `23102` | HTTP | 本机 GM 数据接口 | 只监听 `127.0.0.1` |

> **注意**：`ServerOptions` 里代码默认值是 `--channel-port 23100` / `--game-port 23101` /
> `--recharge-web-port 23104` / `--party-relay-base-port 23200`（便于本机开发与多实例并存）。
> 上表是**部署口径**，由启动参数显式指定，`start-server.sh`（无参数时）也会带
> `--gm-port 23102 --gm-web-port 23103`。

## 4. 目录结构

```
.
├─ src/
│  ├─ Server/DfoServer/         服务端主体
│  │  ├─ Application/           启动、命令行、自测入口
│  │  ├─ Network/               频道/游戏/原生/管理面（Management = GM HTTPS）
│  │  │  └─ Relay/              组队 UDP 中继
│  │  ├─ Game/                  城镇、副本、战斗、技能、商店、邮件、公会、拍卖…
│  │  ├─ GameWorld/             世界状态、角色、实体
│  │  ├─ Persistence/           SQLite 仓储
│  │  ├─ Sqlite/game_schema.sql 建表脚本（内嵌资源）
│  │  ├─ Resources/             channel.txt、属性对/商城活动配置表（内嵌资源）
│  │  ├─ GmWeb/                 GM 工作台前端（内嵌资源：gm/、client/、recharge.html）
│  │  └─ SelfTests/             内置自测（TCP 协议回归 + 单元）
│  ├─ Tools/PvfLib/             PVF 解析库
│  ├─ Tools/ArchitectureCheck/  分层依赖分析器
│  ├─ ServerS5A9.slnx           服务端解决方案
│  ├─ global.json               SDK 版本约束（10.0.100，rollForward latestFeature）
│  └─ start-server.sh / .bat    启动脚本
├─ launcher/
│  ├─ native/                   原生 WinForms 登录器（已退役；源码被 core 链接编译，勿删）
│  ├─ web/                      WebView2 壳（ui/ 为前端资源）
│  ├─ core/                     共享核心（登录协议/设备指纹/DPAPI/拉起客户端）
│  ├─ generator/                品牌包生成器
│  └─ S5A9Launcher.slnx         Windows 端解决方案
├─ deploy/                      脱敏后的运维脚本（从环境变量读主机与口令）
├─ docs/                        手册与专项报告
├─ tools/                       辅助脚本（自绘素材、签名、公共裁剪、编译期烘焙）
├─ NOTICE.md CHANGELOG.md SECURITY.md
└─ LICENSE                      GNU GPL v3
```

## 5. 构建

前置：**.NET SDK 10.0.100+**（`src/global.json` 已锁大版本）、Windows 端另需 Windows 10/11 + WebView2 运行时。

```bash
# 服务端（Linux/macOS/Windows 皆可）
cd src
dotnet build ServerS5A9.slnx -c Release

# Windows 端（登录器 / Web 壳 / 核心 / 生成器）
cd launcher
dotnet build S5A9Launcher.slnx -c Release
```

**Linux x64 自包含发布**（服务器上不需要装 .NET）：

```bash
dotnet publish src/Server/DfoServer/DfoServer.csproj \
  -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=false -p:PublishTrimmed=false \
  -o dist/linux-x64
```

发布目录需要与 `Resources/`（内嵌为主，`channel.txt`/配置表已嵌入）、`Sqlite/game_schema.sql`（已嵌入）
以及运行时生成的 `Data/`（数据库、PVF、证书）保持相对位置；`start-server.sh` 会按
`./DfoServer` → `./dist/<os>-<arch>/DfoServer` → `dotnet DfoServer.dll` 的顺序找可执行文件。

**Windows 登录器与生成器的签名**：

- 本仓库**默认不签名**（`launcher/native/Directory.Build.targets` 里 `SignOutput` 默认 `false`），
  开箱即可构建。
- 需要签名时：`dotnet build launcher/S5A9Launcher.slnx -c Release -p:SignOutput=true`，
  构建后会校验 Authenticode 状态，**签名不 Valid 直接让构建失败**（避免未签名产物被打包）。
- 证书来源两选一：
  1. 用 `tools/sign.ps1` 生成一套自签代码签名证书并导入 `CurrentUser\My`（Subject 需含 `S5A9`）；
  2. 用你自己的 pfx：`$env:S5A9_SIGN_PFX`（路径）+ `$env:S5A9_SIGN_PWD`（口令），由发布脚本导入。
- **证书与私钥不入仓**（`.gitignore` 已挡 `.pfx`/`.pem`/`.key`/`*.jks`）。

## 6. 服务端部署

### 6.1 一键包（推荐）

**成品下载页：<https://github.com/wudi-akk/s5a9/releases/tag/v2.1.1>**（每个包都附同名 `.sha256`）

| 资产 | 体积 | 用途 |
|---|---|---|
| `S5A9-Server-Deploy-v2.1.1-linux-x64.zip` | 64.0 MB | 服务端一键部署（Linux x64，含 `app/` 自包含运行时） |
| `S5A9-Launcher-Release-v2.1.1-win-x64.zip` | 7.3 MB | 登录器（框架依赖，需 .NET 10 桌面运行时） |
| `S5A9-Launcher-Release-v2.1.1-selfcontained-win-x64.zip` | 94.2 MB | 登录器（自包含，解压即用） |
| `S5A9-Generator-v1.22.2-win-x64.zip` | 94.7 MB | 品牌包生成器（独立文件夹，整体拷走可用） |
| `S5A9-GM-Android-v1.0.0.apk` | 57 KB | GM 工作台安卓客户端（内置 CA + 叶子指纹 pin） |

一键包内的 `deploy.sh` 覆盖：预检发行版/依赖、建系统用户与目录、铺 `app/`、**现场签发 CA（10 年）与叶子（3 年，SAN 含实际 IP/域名）**、
`openssl rand` 生成 GM 令牌与注册令牌、随机 20 位 GM 口令写入 `data/gm-admin.json`（PBKDF2-SHA256 / 210000）、
渲染并安装 systemd unit、启动并等 `server_ready`、把全部凭据汇总到 `<prefix>/DEPLOY-CREDENTIALS.txt`（0600）。
**包里不含任何预置证书/私钥/令牌/口令**，`deploy.sh` 开头会自检并拒绝带痕迹的包；部署后跑 `./verify.sh` 自检。

```bash
unzip S5A9-Server-Deploy-v2.1.1-linux-x64.zip && cd S5A9-Server-Deploy-v2.1.1-linux-x64
./deploy.sh --dry-run --prefix /opt/s5a9 --host <公网IP或域名> --pvf /path/to/Script.pvf   # 先看计划
sudo ./deploy.sh      --prefix /opt/s5a9 --host <公网IP或域名> --pvf /path/to/Script.pvf   # 真铺
sudo ./verify.sh      --prefix /opt/s5a9
```

> 一键包**不入仓库**（体积与镜像原因），仓库里只保留可复用的运维脚本
> （`deploy/deploy_restart.py`、`online_guard.py`、`rollback_src_sync.py`、`fork_guard.py`、`art_fetch.py`、`npk_extract.py`、`srv.py`），
> 它们一律**从环境变量读主机与口令，默认值为空**。


### 6.2 手工步骤

```bash
# 1) 用户与目录
useradd -r -m -d /opt/s5a9 s5a9
install -d -o s5a9 -g s5a9 /opt/s5a9/{bin,Data,Logs,certs}

# 2) 放二进制（自包含发布产物）与前端资源
cp -r dist/linux-x64/* /opt/s5a9/bin/
chown -R s5a9:s5a9 /opt/s5a9

# 3) PVF（自备）：把 Script.pvf 放到 Data/Pvf/ 下
install -o s5a9 -g s5a9 -m 600 /path/to/Script.pvf /opt/s5a9/Data/Pvf/Script.pvf

# 4) TLS 证书（GM 工作台 HTTPS；可用自签 CA，客户端侧 pin 叶子证书指纹）
openssl req -x509 -newkey rsa:2048 -nodes -days 825 \
  -keyout /opt/s5a9/certs/gm.key -out /opt/s5a9/certs/gm.crt \
  -subj "/CN=s5a9-gm" -addext "subjectAltName=IP:127.0.0.1"

# 5) 首次设置 GM 管理员口令（≥12 字符，只落 PBKDF2 verifier 到 Data/gm-admin.json，权限 0600）
sudo -u s5a9 /opt/s5a9/bin/DfoServer --data-dir /opt/s5a9/Data --gm-admin-set-password '<GM_ADMIN_PASSWORD>'

# 6) systemd
cat >/etc/systemd/system/s5a9.service <<'EOF'
[Unit]
Description=S5A9 DFO Server
After=network-online.target

[Service]
Type=simple
User=s5a9
Group=s5a9
WorkingDirectory=/opt/s5a9/bin
Environment=S5A9_GM_TOKEN=<GM_TOKEN>
Environment=S5A9_GM_REGISTER_TOKEN=<REGISTER_TOKEN>
ExecStart=/opt/s5a9/bin/DfoServer \
  --listen-ip 0.0.0.0 --server-ip <YOUR_HOST> \
  --channel-port 15100 --game-port 15101 --native-port 15106 \
  --recharge-web-port 15104 --channel-entry-port-base 15300 \
  --party-relay-base-port 15200 --party-relay-pool 64 \
  --gm-port 23102 --gm-web-port 23103 \
  --gm-tls-cert /opt/s5a9/certs/gm.crt --gm-tls-key /opt/s5a9/certs/gm.key \
  --data-dir /opt/s5a9/Data --log-dir /opt/s5a9/Logs --file-logs On
Restart=always
RestartSec=3
LimitNOFILE=65535

[Install]
WantedBy=multi-user.target
EOF
systemctl daemon-reload && systemctl enable --now s5a9
```

- **注册令牌**：`--gm-register-token $(REGISTER_TOKEN)` 或环境变量 `S5A9_GM_REGISTER_TOKEN`；
  与 `--gm-token` 相同会被拒绝启动。
- **GM 管理员口令**：首次用 `--gm-admin-set-password`，之后改密同样用它（或直接改 `Data/gm-admin.json`）；
  环境变量 `S5A9_GM_ADMIN_PASSWORD` 等价。
  > 版本提醒：已发布的 **2.1.1** 二进制里，命令行白名单还没包含 `--gm-admin-set-password`，直接传会报「未知命令」；
  > 那个版本请用环境变量 `S5A9_GM_ADMIN_PASSWORD` 首次创建，或按 `docs/开服商与运维手册.md` 第三节重写 `gm-admin.json`。本仓库 master 已修，重新编译即可用。
- 端口若走 NAT/云安全组，记得放通 `15100/15101/15104/15106/15300-15343 TCP` 与 `15200-15263 UDP`。

### 6.3 常用启动参数

`DfoServer --help` 会打印完整清单，部署最常改的几项：

| 参数 | 默认 | 说明 |
|---|---|---|
| `--server-ip <IPv4\|auto\|connection>` | `127.0.0.1` | 回给客户端的服务端地址（`connection` = 按连接选址） |
| `--listen-ip <IPv4>` | 非回环时 `0.0.0.0` | 监听地址 |
| `--channel-port` / `--game-port` | `23100` / `23101` | 频道 / 游戏端口 |
| `--native-port` | `0`（自动） | 原生协议端口 |
| `--channel-entry-port-base` | `0`（自动） | 频道入口段起点 |
| `--recharge-web-port` | `23104` | 充值/客户端网页端口；绑定失败不阻止游戏启动 |
| `--gm-port` / `--gm-web-port` | `0`（关闭） | 本机 GM / GM 网页端口 |
| `--gm-token` | 空 | GM 令牌门（`X-GM-Token`），等价 `S5A9_GM_TOKEN` |
| `--gm-register-token` | 空 | 注册令牌，只放行账号列表/注册/改密三接口；等价 `S5A9_GM_REGISTER_TOKEN` |
| `--gm-admin-set-password <口令>` | — | 设置/重置 GM 管理员口令（≥12 字符，只存 PBKDF2 verifier） |
| `--gm-tls-cert` / `--gm-tls-key` | 空 | 都给时 GM 网页端口走 HTTPS |
| `--party-relay` / `--party-relay-base-port` / `--party-relay-pool` | `On` / `23200` / `64` | 组队 UDP 中继开关、端口池起点与大小 |
| `--data-dir` / `--log-dir` / `--pvf-path` | `Data` / `Logs` / `Data/Pvf/Script.pvf` | 存档、日志、PVF |
| `--file-logs <Off\|On>` | `Off` | 服务与 GM 文件日志 |
| `--session-ttl` | `300` | 认证元数据有效期（秒） |
| `--gm-session-idle-min` / `--gm-session-ttl-hours` | `720` / `168` | GM 会话空闲 / 绝对有效期 |


## 7. 客户端接入

服务端不提供客户端。你需要自备**同版本**客户端目录，并至少具备：

```
<客户端目录>/
├─ ARAD.exe              客户端主程序（登录器负责拉起它）
├─ ImagePacks2/          官方美术资源（自备，本仓库不含）
└─ ...                   其余官方文件
```

服务端侧还需要：`Data/Pvf/Script.pvf`（PVF 数据，自备）。

**登录器的服务器配置文件**（放在客户端目录或登录器同目录，字段示意）：

```json
{
  "host": "<YOUR_HOST>",
  "channelPort": 15100,
  "gamePort": 15101,
  "webPort": 15104,
  "gmPort": 23103,
  "registerToken": "<REGISTER_TOKEN>",
  "tlsLeafSha256": "<TLS_LEAF_SHA256>"
}
```

要点：

- `tlsLeafSha256` 是 **GM 工作台叶子证书的 SHA-256 指纹**，必须**大写十六进制**、
  不带冒号/空格；登录器 pin 的是**叶子证书**（不是 CA、不是中间证书）。
- **仓库不提供随包 CA**：登录器/生成器运行时要与 `*.exe` **同级**放一张 `s5a9-ca.crt`（GM 网页自签根证书），
  用它做 `CustomRootTrust` 链校验。缺失时会明确报 `证书校验失败：随包 CA 缺失`，不会静默放行。
  自己生成一套即可：`tools/sign.ps1`（开发 CA）或自己签发，并把叶子证书的 SHA-256 填进 `gmCertSha256`。
- 生成器打的对外包里这些值会**编译期烘焙**（`-p:PublicBuild=true` + `-p:ServerHost=...`），
  产物里不留完整令牌字面量，因此对外包不需要再放配置文件。
- 原生登录器与 Web 壳走同一套登录协议，行为一致；Web 壳在 WebView2 不可用时会回退原生界面。

**生成器用法**：`S5A9Gen.exe <preset.json>`（GUI 宿主，进程不会自行退出；`argv[1]` 是预设路径，
含空格务必加引号）。预设里配服务器地址/端口/令牌/图标/版本号，生成器负责改资源、重签、出包；
**签名失败就不出包**，不会悄悄产出"改过资源但没签名"的包。

## 8. 许可与合规

- 本项目以 **GNU General Public License v3.0** 发布，全文见 [LICENSE](LICENSE)。
- 本仓库是 **95JP-Store** 的衍生作品：上游版权归其作者，S5A9 的改动同样以 GPL-3.0 授权，
  来源与改动清单见 [NOTICE.md](NOTICE.md)。
- **不得随本项目分发官方资源**：官方客户端的 `ImagePacks2`、`Script.pvf`、`.npk`、美术、音频、
  字体、UI 截图等**均不在本仓库内**，也不得由使用者以本项目名义分发。仓库里唯一的图片是
  自绘的界面小图（背景/装饰/logo），由 `tools/make_assets.py` 生成。
- **商标**：《地下城与勇士》/《Dungeon & Fighter》及相关名称、标识归 Nexon / Neople / 腾讯所有；
  本项目与其无关联，不使用其商标作为项目标识。
- 第三方组件：Microsoft.Data.Sqlite 10.0.9、SQLitePCLRaw.bundle_e_sqlite3 3.0.3（Apache-2.0 / SQLite 公有领域）、
  Microsoft.Web.WebView2 1.0.4370.26（Microsoft 可再分发条款）、.NET 10 运行时（MIT）、
  Microsoft.CodeAnalysis（MIT，直接用 SDK 自带的 Roslyn）。明细见 NOTICE.md。

## 9. 已知限制

1. **人物 cut-in 图上限 1068×600**：超出该尺寸的 cut-in 资源不会被完整渲染。
2. **`--selftest-tcp party-relay-identity` 存在既有失败**：`EndOfStreamException`（`DfoServer.Testing.TcpPeer.ReadCore`，
   在 PVF 加载完成之后抛出），A/B 对比确认与组队中继四条整改无关，是测试夹具/环境问题；
   其余 TCP 回归套件正常。
3. **光环渲染有覆盖缺口**：全量 734 条光环里约 621 条（85%）能画出像素，其余是客户端 NPK 命名/路径
   对不上（文件在、名字不匹配）或 slot 11 无像素层；`113590008` 这类用 `sm_body%04d.img`
   皮肤占位的条目需要按皮肤编号替换。
4. **装备 11 号位（光环等）暂不支持写入**：为避免破坏存档结构，试衣间/外观改动不落 11 号位。
5. **生成器是 GUI 宿主**：`--generate` 不会自行退出，自动化需用 `tools/` 下的包装脚本
   （引号 + stdio 重定向 + 轮询日志 + 收尾杀进程）。
6. **注册限流状态只在内存**：重启后锁定清零；跨实例不共享。
7. **上游客户端插件需要补丁才能在本类环境工作**：`插件/RSFeatures` 的图标点不动 / 面板不弹 / 统计状态卡住，
   三处修法与补丁见 §10。
8. **原生 WinForms 登录器已退役**：不再产出、不再随发布包分发；对外分发统一为「生成器 → 品牌包 → 包内 WebView2 登录器」。源码目录保留（`launcher/core` 链接编译其中共享实现），改动请只改 Web 壳与 Core。

## 10. 客户端插件（RSFeatures）修复记录

上游 `插件/RSFeatures` 只走「`SetWindowsHookEx` + `PostMessage`」一条路线。在**消息循环不经过常规钩子链**的
客户端环境里（Win10 19045 实测：心跳 `get=0 call=0 getAll=0 callAll=0`，控制器线程已投递上万条消息却无人消费），
会连锁出现三个症状：右侧图标点了没反应 → 订阅通了面板仍不弹 → 统计面板永久停在「正在安排统计查询请稍候……」。
三处增量改动（直连订阅 / 内联点击 + 线程消息回投 / 查询心跳）与完整判定日志见
[plugins/RSFeatures-fix](plugins/RSFeatures-fix/README.md)，补丁为
[features.cpp.v4v5v6.patch](plugins/RSFeatures-fix/patches/features.cpp.v4v5v6.patch)（相对上游 20 个 hunk）。
上游当前 HEAD 没有对应修复；本补丁在钩子正常工作的机器上不参与任何逻辑。

## 11. 快速开始

```bash
# 1) 构建服务端并发布
dotnet publish src/Server/DfoServer/DfoServer.csproj -c Release -r linux-x64 --self-contained true -o dist/linux-x64
# 2) 准备数据目录，放自备的 Script.pvf 到 Data/Pvf/
mkdir -p Data/Pvf && cp /path/to/Script.pvf Data/Pvf/
# 3) 设置 GM 管理员口令（≥12 字符），然后启动
./dist/linux-x64/DfoServer --gm-admin-set-password '<GM_ADMIN_PASSWORD>'
./dist/linux-x64/DfoServer --channel-port 15100 --game-port 15101 --gm-web-port 23103
# 4) 打开 GM 工作台：https://127.0.0.1:23103/gm/  （首次需信任自签 CA 或直接 pin 叶子指纹）
# 5) 登录器：把 host/端口/令牌写进配置或用生成器烘焙，双击登录
```

---

遇到问题先看 [docs/](docs/)：运维手册、登录器说明、组队中继整改报告、上游多人行为分析都在里面。
安全问题请按 [SECURITY.md](SECURITY.md) 的方式反馈，**不要**在 issue 里贴密钥或游戏资源。
