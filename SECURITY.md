# 安全策略（SECURITY）

## 报告漏洞

请**私下**报告，不要直接开公开 issue：

- 邮件：`<MAINTAINER_EMAIL>`（主题前缀 `[S5A9 SECURITY]`）
- 或通过你觉得合适的私密渠道直接联系维护者

请尽量包含：受影响版本/提交、复现步骤、影响面（是否需要登录、是否能在无凭据下触发）、
以及可选的 PoC。**不要**在报告里附带真实玩家的账号、口令、IP、存档或官方游戏资源。

我们会在确认后修复并在 [CHANGELOG.md](CHANGELOG.md) 里记录；修复前请勿公开细节。

## 哪些问题属于本项目的安全范围

- 服务端网络面：频道/游戏/原生/充值 HTTP/GM HTTPS 五个端口的认证绕过、越权、注入、反序列化、
  资源耗尽（组队 UDP 中继、频道入口段尤其欢迎）。
- GM 工作台：令牌/会话/CSRF/来源校验、越权读写账号与角色、试衣间与邮件等写接口的权限边界。
- 登录器与生成器：凭据存储（DPAPI）、更新与拉起流程、签名校验、生成器出的包是否可能被植入。
- 加密实现：口令 verifier（PBKDF2）、会话令牌、TLS 指纹 pin 逻辑。

## 明确不在范围内

- 需要**物理接触**或管理员权限才能触发的本机问题。
- 官方客户端（`ARAD.exe`、`ImagePacks2`、`Script.pvf`）自身的漏洞——那些不归本项目。
- 依赖组件的已知漏洞（请报给上游，例如 Microsoft.Data.Sqlite / WebView2）；但如果本项目的配置让它们
  变得可利用，请报给我们。
- 单纯的版本号/指纹泄露、缺少安全响应头等信息级问题（欢迎提 PR，但不作为安全报告受理）。

## 提交代码时不要带进来的东西

这些**永远不要**进仓库（`.gitignore` 已覆盖，但请自己也检查）：

| 类别 | 例子 |
|---|---|
| 密钥与口令 | GM 令牌、注册令牌、GM 管理员口令、数据库口令、任何 `S5a9-*` 形式的真实口令 |
| 证书私钥 | `*.pfx`、`*.pem`、`*.key`、`*.jks`、`*.keystore`、SSH 私钥、sshpass 凭据文件 |
| 主机与身份信息 | 真实服务器公网 IP/域名、家宽 IP、证书指纹、玩家 IP、内部主机名 |
| 游戏资源 | `ImagePacks2`、`Script.pvf`、`*.npk`、`*.pvf`、官方美术/音频/字体/壁纸 |
| 运行数据 | `Data/game.db*`、`Logs/`、抓包、玩家存档、截图证据目录 |

提交前请自查一遍（示例）：

```powershell
# 敏感串扫描：全部应 0 命中（把 <...> 换成你自己的真实值再跑，不要把它们写进仓库）
$pats = @(
  's5a9gm[A-Za-z0-9]{20}',            # GM 令牌
  's5a9reg-[A-Za-z0-9-]{20,}',        # 注册令牌
  'Adm#20', 'Aa[0-9]{9}',             # 口令样式
  'BEGIN (RSA|OPENSSH) PRIVATE KEY',  # 私钥
  '\b\d{1,3}(\.\d{1,3}){3}\b'         # IP 地址（确认是否是可公开的占位）
)
Select-String -Path (git ls-files) -Pattern $pats
# 大文件体检：不要有 > 2MB 的非图标二进制
git ls-files | ForEach-Object { [pscustomobject]@{ f = $_; mb = [math]::Round((Get-Item $_).Length/1MB,2) } } |
  Sort-Object mb -Descending | Select-Object -First 10
```

## 部署侧的最低安全要求

1. **GM 端口不要暴露公网**：`23102` 只听 `127.0.0.1`；`23103` 至少加 TLS，最好再套一层反代/白名单。
2. **必须设置 GM 管理员口令**（`--gm-admin-set-password`，≥12 字符）；默认没有口令时网页无法登录，
   不要把 `Data/gm-admin.json` 拷来拷去。
3. **注册令牌与 GM 令牌必须不同**（相同会被拒绝启动），并且用环境变量传，不要写进 unit 文件或命令行历史。
4. **文件权限**：`Data/` 与证书目录 `0600`/`0700`，服务以非 root 专用用户运行。
5. **备份**：升级前备份 `Data/`（`game.db` + `gm-admin.json` + `gm-sessions.json`），并用
   `deploy/rollback_src_sync.py` 做好回滚路径。
