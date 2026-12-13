# 来源与改动声明（NOTICE）

本文件说明 S5A9 的来源、本仓库相对上游的改动范围，以及随源码一起分发的第三方组件许可。
**本文件不改变 LICENSE 的授权条款**：项目整体以 GNU GPL v3.0 发布，全文见 [LICENSE](LICENSE)。

## 1. 上游来源

| 关系 | 项目 | 许可证 |
|---|---|---|
| 直接上游（服务端底板 + 自测 + PvfLib + 架构检查） | **95JP-Store** — <https://github.com/skyhen/95JP-Store> | GNU GPL v3.0 |
| 更早底板 | 95JP 全体开发组的开源版本（原仓库 <https://gitgud.io/licocon/servers5a9>） | 随上游 |
| 本仓库 | S5A9（服务端 + 三端登录器 + GM 工作台 + 生成器），95JP-Store 的衍生作品 | GNU GPL v3.0 |

上游 README 的鸣谢与使用范围原文保留在此，供对照：

> 服务端底板来自 **95JP 全体开发组** 的开源版本；本仓库为个人维护的联机修复分支，不代表开发组官方。
> PVF 修改参考：**王富贵**。

本仓库在上游基础上做了大量功能开发与修复（下节），**不代表**上游立场，也不保证与上游后续版本可自动合并。

## 2. 本仓库相对上游的主要改动

| 模块 | 改动 |
|---|---|
| 认证 / 改密 | 口令强度统一校验（≥6 字符）、失败原因分类、登录器侧凭据 DPAPI 加密存储 |
| GM 网页（`Network/Management`、`GmWeb/`） | 管理端口改走 HTTPS（TLS 证书 + 叶子指纹 pin）、服务端会话持久化（`gm-sessions.json`，空闲/绝对双过期）、令牌只认 `X-GM-Token` 请求头、页面只认会话 Cookie、CSRF 与来源校验 |
| 试衣间 / 衣柜 | 角色外观、时装、光环、武器预览与"仅预览/实际应用"双路径；`ImagePack/*` NPK 读取与解码接入 |
| 端口分工 | 充值页拆出独立 HTTP 端口（部署口径 `15104`）；频道入口段、组队中继端口池独立 |
| 注册限制 | `--register-limit` / `--register-window-hours` 与 `ip\|device` 双维度限流（10 分钟 5 次失败 → 锁 15 分钟） |
| 组队 UDP 中继 | `Network/Relay/PartyRelayService.cs` 四条整改 M1 源端口重学 / M2 端口池耗尽不抢活跃队伍 / M3 每腿令牌桶（仅统计）/ M6 `Mtu` 白名单；详见 [docs/relay-fix-report.md](docs/relay-fix-report.md) |
| 统计 / 活跃度 | 在线时长、登录次数、活跃度分档接入 GM 工作台与统计接口 |
| 客户端 | 新增 WebView2 登录器（`S5A9Launcher.Web`）、共享核心（`S5A9Launcher.Core`）、品牌包生成器（`S5A9Gen`）；原生登录器重构皮肤层 |
| 运维 | 一键部署脚本（发布侧 `S5A9-Server-Deploy`，内含 `deploy.sh`）；本仓库 `deploy/` 保留脱敏后的可复用脚本 |

## 3. 第三方组件与许可

| 组件 | 版本 | 许可 | 用途 |
|---|---|---|---|
| Microsoft.Data.Sqlite | 10.0.9 | MIT | SQLite 数据访问 |
| SQLitePCLRaw.bundle_e_sqlite3 | 3.0.3 | Apache-2.0 / SQLite 公有领域 | SQLite 原生绑定 |
| Microsoft.AspNetCore.App（框架引用） | .NET 10 | MIT | Kestrel / 极简 HTTP 管线 |
| Microsoft.Web.WebView2 | 1.0.4370.26 | Microsoft 可再分发组件条款 | Web 登录器与生成器宿主 |
| Microsoft.CodeAnalysis / .CSharp | 随 .NET SDK 自带 Roslyn | MIT | `ArchitectureCheck` 编译期分析器 |

### 3.1 源码级第三方代码

以下代码**内嵌在源码里**，各自的许可证文本在其文件头保留，分发时必须一并保留：

1. **S5A9GmTool**（作者 **rewio**，MIT License，Copyright (c) 2026 rewio）
   - GM 网页的功能范围与接口设计迁移自该项目，页面与接口在服务端适配；
   - `Server/DfoServer/Network/Management/ImagePack/*`（NPK 读取、名称解密、图像解码、PNG 编码）
     与 `GmItemStatSpecs.cs`（物品属性映射表）移植自同一项目，仅改命名空间与可见性，文件头保留来源说明。
2. **Boost.Random**（Boost Software License 1.0，Copyright Steven Watanabe 2010）
   - `Server/DfoServer/Game/Inventory/Services/BoosterBatchRandom.cs` 中的 BTRD 拒绝采样改写自
     `boost/random/binomial_distribution.hpp`：<https://github.com/boostorg/random/blob/develop/include/boost/random/binomial_distribution.hpp>

## 4. 不随本仓库分发的内容

- **官方客户端资源**：`ImagePacks2`、`Script.pvf`、`*.npk`、`.pvf`，以及任何官方美术、音频、字体、UI 素材；
- **玩家数据**：`Data/`（`game.db`、账号与角色存档）、`Logs/`；
- **证书与密钥**：代码签名 pfx、TLS 私钥、SSH 私钥、keystore、口令文件；
- **发布产物**：编译好的 `*.exe` / `*.dll` / 打包 zip、素材包 `资源文件/`、`payload/`。

仓库内唯一的图片资源是**自绘界面小图**（背景、装饰、logo），由 `tools/make_assets.py` 生成，随 GPL-3.0 一并发授。

## 5. 商标

《地下城与勇士》/《Dungeon & Fighter》及相关名称、标识、角色形象归 **Nexon / Neople / 腾讯** 等各自权利人所有。
本项目与其无任何关联、未获其授权，也不以其商标作为项目标识或对外背书。

## 6. 使用范围提示

上游 README 曾声明"仅供小范围研究与修复 95 联机，请勿对外宣传、引流、公开开服或用于售卖"。
该声明与 GPL-3.0 授予的再分发权利并存：**许可证允许你再分发与修改，但不代表上游认可你的用途**。
作为使用者，你需要自行判断所在法域下的合规性（尤其是架设对外服务器、分发客户端资源这两件事）。
