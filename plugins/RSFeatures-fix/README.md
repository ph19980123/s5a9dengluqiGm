# RSFeatures 客户端插件的死消息队列修复（直连订阅 / 内联点击 / 查询心跳）

本目录记录我们这边对上游 `插件/RSFeatures`（`src/features.cpp`，上游 `716B5148…4454F8`，112,440 B）做的
三处增量改动。**上游代码没有对应修复**：`skyhen/95JP-Store` HEAD `42cb5517` 该文件与 2026-12-06 的运行包
逐字节相同，仍只有「`SetWindowsHookEx` + `PostMessage`」一条路线。

- 补丁：[`patches/features.cpp.v4v5v6.patch`](patches/features.cpp.v4v5v6.patch)
  （相对上游 `a/src/features.cpp` 的 unified diff，20 个 hunk，22,331 B / `D77FBE0C8D4DA603…`）
- 适用：`插件/RSFeatures` 独立构建（`src/RS.vcxproj`，Win32 / Release，MSVC v143）
- **补丁已实测可套**：在干净的上游副本上 `git apply --check` / `git apply` 均返回 0，套完归一化换行后
  sha256 = `BD7969B49647C3D96B4B23C14BB0C5050B68BC5E2E0A4AEB3F998FBB15EB5BC6`，与出厂 `RS.dll` 对应源码逐字节一致
  （`git apply` 会按本机 `core.autocrlf` 把 LF 写成 CRLF，属正常差异）
- **不随包分发**官方资源（`RSFeatures\*.xui` 由 PVF 提供、`ImagePacks2\*.NPK` 由客户端提供），本目录只有源码补丁

## 1. 现场症状（三阶段，逐版收口）

| 阶段 | 现象 | 关键日志 |
| --- | --- | --- |
| 原版 | 右侧三个图标点了完全没反应，面板不弹 | `native tick … get=0 call=0 getAll=0 callAll=0 posted=28128`；无 `HUD click subscribed` |
| v5 后 | 面板能开、统计接口也取到数据 | `HUD click control=65001 … inline=1`、`open id=1021`、`stats result ok=1 len=286` |
| v6 后 | 底部不再永久停在「正在安排统计查询，请稍候……」 | `controller pump …`、`stats query period=0 scope=0` → `stats query done ok=1` |

故障机身份（用于复现）：Win10 19045；`ARAD.exe` 107,016,192 B / `26C0E1DB…037F`；
`95JP.dll` 1,845,248 B / `8186FA30…590D`；`Script.pvf` 168,880,754 B（已打客户端 PVF 补丁）；
`GameNative.ini` 中 `[GameNative] Enabled=1`。

## 2. 根因（三条，都在插件侧）

1. **消息钩子从不触发**：该进程里没有任何线程调用 `GetMessage/PeekMessage`（心跳 `get=0 call=0 getAll=0 callAll=0`，
   而控制器线程已 `posted` 上万条），所以 `SetWindowsHookEx(WH_GETMESSAGE / WH_CALLWNDPROC)` 的回调永远不进，
   原生逻辑 `SyncHudEntries()` 一次都没跑 → 三个 HUD 图标从未被订阅（`subscribed=0`）。
   对象图本身是好的：只读探针 `manager=064568F0 hud=19161800 vtableOk=1`。
2. **点击动作投进死队列**：即便订阅成功（靠 v4 直连），回调里仍是 `PostMessageW(g_gameWindow, …)`，
   消息没人取 → 面板不弹（`posted=1`，无 `toggle id=`）。
3. **排队查询没人推进**：`QueryStats()` 只把状态置成「正在安排统计查询，请稍候……」，真正发送在
   `ProcessPendingResults() → PumpStatsQuery()`，而它原本只挂在钩子回调里；再叠加 `kStatsQueryCooldownMs = 1100`
   的冷却，第二次打开会被判"冷却中"直接返回 → 状态永久停在「正在安排」。

## 3. 改动（三处，互相独立，可单独摘用）

1. **直连订阅**（`DirectSyncOnce()` + 控制器线程门控）
   控制器线程在 `g_hookGetAll == 0 && g_hookCallAll == 0 && g_hudSubscribed < 3 && g_dispatchPosted > 20`
   时，每 5 秒在**自己线程**上直接调用 `SyncHudEntries(Manager())`，最多做到订阅满 3 个为止。
   钩子正常触发的机器完全不走这条路径，行为不变。新增计数 `g_directSyncTries` / `g_hudSubscribed`。
2. **内联点击 + 线程消息回投**（`HudEntryEvent` / `PostDispatchToUi` / `ChannelAlive`）
   命中 `kButtonClickEvent` 时先在回调里 `TogglePanel()`（回调本来就在游戏 UI 线程上），异常才回退投递；
   `ChannelAlive()`（`g_hookGetAll > 0 || g_hookCallAll > 0`）为假时，投递改用
   `PostThreadMessageW(g_controllerThreadId, …)`，由控制器线程的 `HandleControllerDispatch` 处理。
3. **查询心跳**（`ControllerThread` 每 200 ms 调 `ProcessPendingResults()`）
   冷却一过自动补发排队查询、结果回来自动刷面板，不再依赖游戏线程。`ApplyStatsResult` 里有
   `InterlockedExchange(&g_statsResultReady, 0)`，多线程消费只会生效一次。

## 4. 判定日志

| 日志 | 含义 |
| --- | --- |
| `direct sync tid=9756 owner=6808 same=0 subscribed=3` | 直连订阅成功（`same=0` 说明与 UI 线程不同，属预期） |
| `HUD click control=65001 … inline=1 posted=0 current=6808 owner=6808` | 点击已内联执行开面板 |
| `open id=1021 result=… registered=1` | 面板窗口创建成功 |
| `controller pump … pending=1 inFlight=0 scheduled=1` | 查询心跳已接管排队请求 |
| `stats query period=0 scope=0` → `stats query done ok=1` → `stats result ok=1 len=286` | 查询发出并收到 |
| `hooks never fired: window=… class=… thread=… hooked=13 posted=…` | 该机器消息通道已死（正是本补丁要绕开的情况） |

## 5. 构建与回归

```bat
call "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars32.bat"
msbuild src\RS.vcxproj /t:Rebuild /p:Configuration=Release /p:Platform=Win32 ^
        /p:OutDir=<SHORT_PATH>\build\bin\ /p:IntDir=<SHORT_PATH>\build\obj\
tests\verify.cmd
```

- MSBuild 参数里带空格的路径会被拆成多个参数（`MSB1008`），**路径必须用 8.3 短名**。
- `tests/verify_hud_binding.py` 会从生产源码里抠出 `SyncHudEntries` 生成 harness，若新增文件级状态变量，
  harness 的 prefix 需同步补上（本补丁对应 `static volatile LONG g_hudSubscribed;`）。
- 三套回归必须全 PASS：`source wiring`、`stats`（合并/串行/冷却/陈旧结果/失败态/队列失败/缺端点/计时器回绕）、
  `resize`、`HUD`（三绑定/重复同步幂等/控件重建/缺 dispatcher/外来 owner/共享引用释放）。当前产物
  201,216 B / `6390E777C46F074734DA9CE43BE952A900C8BC5863D64099D70397A33DD31F8B`。

## 6. 边界

- 本补丁只解决"宿主不取消息"这一种形态；若某机器钩子正常（`getAll>0`），三处新逻辑都不参与。
- 不修改 `95JP.dll` / `ARAD.exe` / PVF / NPK；不做 AI 超分或资源替换。
- 分发时只分发**源码补丁与自建 `RS.dll`**，`RSFeatures\*.xui`、`ImagePacks2\*.NPK`、`Script.pvf` 属官方资源，
  不进仓库、不随包。
