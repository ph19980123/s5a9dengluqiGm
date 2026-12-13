# GM 工作台会话持久化（20261211）

本文档对应「GM 网页登录频繁掉线 / 重启后要重新登录 / 账号下拉默认选到空账号」这一轮修改，交付物是 `DfoServer.dll`
（`43,243,008` 字节，sha256 `502c37126f17b4a865b72eef1bfa85d6432697c5faf922fe735baff17febe2f2`）。

## 1. 会话参数（`ServerOptions`）

| 参数 | 默认 | 范围 | 说明 |
|---|---|---|---|
| `--gm-session-idle-min` | `720` | 5–10080 | 空闲多久没请求就过期（`remember=true`） |
| `--gm-session-ttl-hours` | `168` | 1–720 | 绝对有效期；且必须 ≥ idle/60 |

- `remember=true`（登录页「记住我」，默认勾选）：空闲 12 小时 / 绝对 7 天，Cookie `Max-Age=604800`。
- `remember=false`：空闲 2 小时 / 绝对 24 小时（`GmAdminGate.ShortSessionIdleMinutes/ShortSessionTtlHours`），`Max-Age=86400`。
- 线上 unit 已显式写入这两个值与 `Environment=DFO_IMAGEPACKS2=...`（备份 `/etc/systemd/system/s5a9.service.bak-*`）。

## 2. 持久化

- 文件：`/opt/s5a9/data/gm-sessions.json`（`--data-dir` 下），`0600`、属主 `s5a9`。
- 结构：`{ "<sha256(token) 十六进制>": { "user": "admin", "issuedAt": "...", "lastSeen": "..." } }`——**只存哈希，不存明文 token**。
- 写入：先写 `.new` 再 `rename`，每 5 秒最多落盘一次；登录 / 登出 / 过期立即落盘。
- 载入：启动时读入未过期项，控制台打印 `[INFO] [gm_session_restored] n`；文件损坏只打 `[WARN] [gm_session_load_failed]`，不影响启动。
- 删除文件 = 让所有网页会话失效（等价于全员重新登录），可在紧急时使用。

## 3. 路由行为

| 路由 | 行为 |
|---|---|
| `GET /gm/login` | 无会话 → 200 登录页；**有有效会话 → 302 `Location: /gm/`**（或 `?next=` 指定的 `/gm/#...`） |
| `POST /gm/login` | 必带 `X-GM-Request: 1`；body 可带 `remember`（默认 true）；成功下发 `gm_session`（HttpOnly / SameSite=Strict / Secure） |
| `GET /api/session` | `{user, issuedAt, lastSeen, expiresAt, idleLeftSeconds, idleMinutes, ttlHours, source}`；令牌访问时 `source="token"` |
| `GET /api/heartbeat` | `{ok, user, at}`，用于前端保活与断线探测 |
| `POST /gm/logout` | 需 `X-GM-Request: 1`，撤销当前会话并清 Cookie |

## 4. 前端行为

- **401 不再弹登录页**：`run()` 捕获 401 → `handleUnauthorized()` 存 `sessionStorage['gm.returnTo']` → 跳
  `/gm/login?next=...`，登录成功后自动回到原页面（含 `#page`）。
- **心跳/保活**：每 5 分钟 `GmApi.heartbeat()`，每 1 分钟刷新会话信息；页面重新可见（`visibilitychange`/`focus`）时补刷。
- **重连黄条**：服务端重启期间按 2/5/10/30/60 秒退避重试，页面顶部显示
  「服务端正在重启/重连中，恢复后无需重新登录」，恢复后自动消失。
- **身份徽标**：右下角「当前身份：管理员 admin · 会话剩余 11 小时」（点一下可退出登录）。
- **账号下拉**：默认落在「上次选中 → 第一个有角色的账号 → 第一个」；选择写进
  `localStorage['gm100.account'] / ['gm100.character']`；0 角色账号提示「账号 X 下没有角色，请在上方切换账号（100000 有 N 个角色）」；
  列表加载失败**不会清空**已有选项。

## 5. 验收命令

```bash
# 会话/记住我/302/文件权限（本地跑，走 PBKDF2 挑战-响应）
python deploy\verify_session.py                     # 期望 PASSED=15 FAILED=0

# 同一个 Cookie 跨重启
python deploy\check_cookie_after_restart.py --expect-restored
#   期望：GET /api/status -> 200、GET /api/session -> 200、日志出现 gm_session_restored

# 服务端自检（不影响在线服务）
python deploy\run_selftest.py                       # 期望 SUITE=6 ASSERTS=743 + SELFTEST-AUTH OK

# 工作台截图（真机 Chrome + CDP）
python deploy\shot_accounts.py                      # gm-01-default-account.png / gm-02-empty-account.png
```

## 6. 诊断日志（只写日志，不回客户端）

```
[INFO] [gm_session_missing] path=/api/status hasCookie=True cookieLen=75 knownSession=False idleExpired=False ttlExpired=False
[INFO] [gm_login_ok] user=admin remember=True max_age=604800 ip=192.0.2.*
[INFO] [gm_session_restored] 2
```

- `hasCookie` 区分「浏览器没带 Cookie」（前端/域/端口问题）与「带了但服务端不认」（会话过期/文件丢了）。
- 排查顺序：`hasCookie=False` → 看浏览器 Cookie 域/`Secure`/端口；`knownSession=False` + `allExpired=False` → 会话文件被删/未落盘。

## 7. 回滚点

| 项目 | 备份 |
|---|---|
| 二进制 | `/opt/s5a9/app/DfoServer.dll.bak-20261211-134815`（本轮）、更早 `.bak-*` |
| unit | `/etc/systemd/system/s5a9.service.bak-session-*`、`.bak-execstop-20261211-135541` |
| 会话文件 | 直接 `rm /opt/s5a9/data/gm-sessions.json` 即全员重新登录 |

## 8. 已知事项

- `NRestarts` 的历史值 1 已定位并修掉根因：旧 unit 的 `ExecStop` 以 `s5a9` 身份截断 **root 拥有**的
  `/opt/s5a9/logs/stop.request` 失败（exit 2）→ systemd 判定 `Failed with result 'exit-code'` → `Restart=on-failure` 自动拉起一次。
  **已采用方案 B**：删掉 `ExecStop` 与 `ExecStartPre`（`stop.request` 机制弃用），停机统一走 `systemctl stop`
  （SIGTERM 已实测 3.3 秒优雅退出）→ `NRestarts` 预期恢复 0。备份 `s5a9.service.bak-noexecstop-20261211-135856`。
- GM 登录有失败锁定/限流，脚本化验收时不要反复登录；只读校验优先用全权令牌 `X-GM-Token`。
- `revision`：位置/状态保存 +1，改变背包的 GM 写操作 +2（`CommitInventory` + `Save` 两次保存），属正常。
