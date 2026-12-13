# S5A9 组队 UDP 中转（PartyRelayService）四条整改 · 交付报告

- 任务：M1 源端口重学 / M2 端口池耗尽 / M3 每腿令牌桶（只统计）/ M6 端点表 Mtu 白名单
- 源码树：`D:\deepseek work\work\gm5\src\Server\DfoServer\`
- 产物：`/opt/s5a9/app/DfoServer.dll.new5`，**未重启服务、未改 service、未动数据库**
- 生成时间：2026-12-13 06:5x（服务器时间 +0800）

---

## 0. 交付摘要

| 项 | 结果 |
|---|---|
| 产物路径 | `/opt/s5a9/app/DfoServer.dll.new5` |
| 字节数 | **43,481,600 B** |
| sha256 | **a095adfeeea6274461c127440430db72e205ef3c5737ebfe6e818117ec2aa9c2** |
| 线上 dll（未动，仍在跑） | 43,457,024 B，sha256 `9dd1cc0b72a3a04ba7e03ca724a2f7fe4a5feb5fe49c34ac0011f01b095017b2` |
| schema | `Sqlite/game_schema.sql` **未改动 → schema 不变** |
| 中转套件自测 | **PASS 157 条断言，FAIL 0**（新增 T1–T5 共 33 条，逐条报名字） |
| `--selftest-auth`（在 new5 字节上跑） | **exit=0，`SELFTEST-AUTH OK`，FAIL 0，断言总数 843（11 组）** |
| 服务状态 | `active (running)`，MainPID 952288，`ActiveEnterTimestamp = 2026-12-13 06:21:20`（早于我 06:40 的上传，即**全程未重启**） |

---

## 1. 基准事实（改前）

| 文件 | 改前行数 | 改前字节 |
|---|---|---|
| `Network\Relay\PartyRelayService.cs` | 664 | 29,345 |
| `SelfTests\PartyRelayTests.cs` | 789 | 43,538（与你给的 43,538B 一致） |
| `Network\Relay\PartyRelayGroup.cs` | 21 | 643（未改） |
| `ServerOptions.cs` | 442 | 33,855（未改） |
| `SelfTests\Tcp\PartyRelayIdentityTcpTests.cs` | 196 | 9,390（未改） |

> 行数口径：UTF-8 文本按行计。你给的 “627 行” 与实测 664 行差异来自不同统计口径（不含空行/注释或编辑器换算），代码依据以实测行号为准，下面均给**改前原行号**与**改后新行号**。

线上参数（`/etc/systemd/system/s5a9.service`，本次未改）确认：`--party-relay On --party-relay-base-port 15200 --party-relay-pool 64`，即端口 15200–15263、池容量 64；`rebindTimeout` 取 `options.PartyRelayRebindTimeoutSeconds`（默认 60s）。

---

## 2. 四条整改落地

### M1【高】源端口重学：两人同时换端口不再永久丢弃

**改前代码依据**
- `PartyRelayService.cs:480-482`（改前）静默成员定义：`member.Source is not null && Elapsed(member.LastSeen, now) >= rebindTimeout`
- `PartyRelayService.cs:462-489`（改前）只取 `silent[0]` 作候选
- `PartyRelayService.cs:485`（改前）`silent.Count > 1` 时直接 `outcome = new(RelayBindKind.None, "multiple-timeout", 0, null)` → 两人同时换端口时**双方都永久丢弃**

**改后实现（`PartyRelayService.cs:526-566`）**
- 决策改为“按 IP 验身份、逐人判定”：对**每一个**超时静默成员，只要 `SourceCanBelongTo(state, member, source.Address)` 成立就进入候选，不再要求“全组只有一个静默者”。
- `SourceCanBelongTo`（`:570-575`，未改）仍按 `PeerAddress` 或该组已观测 IP 校验，防主注包能力保留。
- IP 对不上 → `foreign-address`；新端口与同组其他成员当前端口冲突 → `port-taken`（`:555`）。
- `multiple-timeout` **保留**，语义改为“候选来源 IP 与该组任何已观测 IP 都不匹配且静默者多于一人”（`:541-543`），代码注释已写明（`:534-536`）。
- `RelayRebindEvent` 照写（`:561`），`BindSource` 落新来源（`:562`），`state.SourceRebinds++` 照旧（`:563`）。

**关键 diff（改后 `:526-544`）**
```csharp
// M1：候选=已学习来源且超时静默的成员；谁超时谁才有资格重学，活跃成员的映射不动。
List<RelayMember> silent = [.. state.Members.Values.Where(member =>
    member.Source is not null && Elapsed(member.LastSeen, now) >= rebindTimeout)];
if (silent.Count == 0)
{
    outcome = new(RelayBindKind.None, "no-timeout", 0, null);
    return null;
}
// 身份依据只有"来源IP"：新来源必须能对上某个静默成员自己的PeerAddress（或该组已观测IP）。
List<RelayMember> rebindCandidates =
    [.. silent.Where(member => SourceCanBelongTo(state, member, source.Address))];
if (rebindCandidates.Count == 0)
{
    outcome = silent.Count > 1
        ? new(RelayBindKind.None, "multiple-timeout", 0, null)
        : new(RelayBindKind.None, "foreign-address", silent[0].Actor, null);
    return null;
}
```
**为什么这么改**：原来把“多人静默”当成不可判定而整体放弃，属于用人数猜身份；而每个成员身上已有 TCP 观测到的 `PeerAddress` 这一硬身份，改为逐人校验后，两人同时换端口可以各自重学，且非法来源仍被 `foreign-address` 挡住。

---

### M2【高】端口池耗尽不再抢活跃队伍

**改前代码依据**
- `EnsurePortLocked`（改前 `:205-224`）：池满时按 LRU 回收最久未用的**整队端口**
- 改前 `:197` 注释自认“LRU 抢占活跃队伍不是正常缩容”
- 被抢队的包落 `unassigned-port`（改前 `:341-345`、`:583`）

**改后实现**
1. **只回收确实空闲的组**（`ReclaimableLocked`，`:278-285`）：
```csharp
// 回收门槛（满足其一即可）：组内没有成员；或从未成功转发过且已静默≥5分钟。
// 曾经转发成功过的队伍一律不回收——那说明它在用中转打，抢它的端口等于整队丢包。
bool ReclaimableLocked(RelayGroupState state, long now)
{
    if (state.Members.Count == 0) return true;
    if (state.ForwardedTotal != 0) return false;
    return Elapsed(state.LastPacketAt, now) >= ReclaimAfterIdle;   // 300s
}
```
2. **拿不到端口就直通**：`EnsurePortLocked` 返回 `null`（`:266-269`，`exhaustedCount++` + `events.Add(new("exhausted", …))`），本组 `Port` 保持 `null`，`Rewrite` 走已有的直通分支（`:208-212`，`state.Passthrough++`），**客户端端点原样返回**；原 64 组不受任何影响。
3. **`party_relay_exhausted` 按 60 秒汇总一次**（`:668-676`，字段 `Reason="pool-exhausted" / Count / PoolUsed / PoolSize / BoundPorts`），不再每包刷日志。
4. **被动回收**（新增 `SweepIdleLocked`，`:684-698`，由 `FlushStats` 每周期先跑，`:623`）：
```csharp
void SweepIdleLocked(long now, List<object> reclaimed)
{
    foreach (var (group, state) in groups.ToArray())
    {
        if (state.Port is not { } port) continue;
        var idle = Elapsed(state.LastPacketAt, now);
        if (idle < PassiveIdleLimit) continue;              // 600s
        reclaimed.Add(new
        {
            Group = group.ToString(), Port = port.Number, Members = state.Members.Count,
            IdleSeconds = Math.Round(idle.TotalSeconds, 1), Reason = "idle"
        });
        ReleaseGroupLocked(state);
    }
}
```
5. **`party_relay_drop` 新增 `Reason="exhausted"` 档**（`:651-657`，`Reason = state.Port is null ? "exhausted" : "unknown-source"`），与“端口被抢”彻底区分。原 `unassigned` 计数仍保留（`:678-679`），但新增的回收门槛已使它只在极端路径出现。

**为什么这么改**：抢占活跃队伍会让正在打的整队瞬间丢包（`unassigned-port`），代价远大于“新组退化为直通”；直通由客户端自己直连端点，功能不受损，只是失去中转收敛。被动回收则兜住上层漏调 `Release` 导致的端口永久占用。

---

### M3【中】每腿令牌桶——只加统计、不丢包

**改后实现**
- `RelayMember` 增加 `Tokens` / `LastRefill`（`:758` 起的成员类型）。
- 桶参数为常量（`:20-21`）：`MemberBucketRate = 2000`、`MemberBucketCapacity = 2000`（2000 包/秒/人）。
- `TryConsumeToken`（`:581-598`）：首次访问灌满，之后按 `seconds * MemberBucketRate` 补充、封顶 2000；`Tokens < 1` 返回 `false`。
- 调用点（`:413-415`）：
```csharp
sender.LastSeen = now;
// M3：每腿令牌桶只做超速统计——超限时累加 Overspeed，包仍按原目标照常转发。
if (!TryConsumeToken(sender, now)) state.Overspeed++;
```
- 输出：`party_relay_stats` 增加 `Overspeed` / `BadEndpointFields`（`:662-667`），每队明细 `party_relay_forward` 也带这两个计数（`:646`）。

**为什么这么改**：限流口径未审定，先只做可观测性；`TryConsumeToken` 的返回值只决定计数，绝不参与丢包判断，避免自作主张改变线上转发行为。

---

### M6【低】端点表 `Mtu` 白名单

**改后实现（`SanitizeEndpoint`，`:287-297`）**
```csharp
static PartyEndpoint SanitizeEndpoint(RelayGroupState state, PartyEndpoint endpoint)
{
    const uint cap = 1472;
    if (endpoint.Mtu is 512 or 1024 or 1280 or cap) return endpoint;
    state.BadEndpointFields++;
    return endpoint.Mtu is 0 or > cap ? endpoint with { Mtu = cap } : endpoint;
}
```
- 合法值 `{512,1024,1280,1472}` 原样通过；其余值**不改客户端原值**、只 `state.BadEndpointFields++`。
- 荒谬值 `0` 或 `>1472` 钳到 `1472` 并计数（注释 `:287-290` 写明理由：0 会让客户端按 MTU 0 分片，>1472 超以太网 MTU 必然分片丢失）。
- 计数输出到 `party_relay_stats`（`:666`，`BadEndpointFields`）。
- **`Nat` 字段未加白名单**：按任务允许的保守口径处理——语义未经确认（线上抓到过 `1`/`5` 等未定义值），只保持原值，注释已写明。`PartyRequests` 侧的 `Nat` 只接受 0/1/2 是**解析层**既有逻辑，未改。
- 写回路径唯一：`Rewrite` 在组装端点行时调用（`:201`），改后端点行一定经过校验。

**为什么这么改**：Mtu 参与分片决策，荒谬值会在队友端引发整包丢弃；钳位是唯一不改变客户端身份字段又能让包走通的处置。Nat 语义不明时加白名单反而可能误伤正常客户端。

---

## 3. 自测

### 3.1 新增用例（`SelfTests\PartyRelayTests.cs`，逐条报名字）

| 用例 | 断言数 | 覆盖点 |
|---|---|---|
| **T1** 同tick两人换端口各自按来源IP重绑、无multiple-timeout、0丢包 | 9 | 4 人组，A/B 同一 tick 从新端口发包（IP 与各自 `PeerAddress` 一致）→ 均 `Rebound`、`DroppedTotal==0`、`Reasons` 无 `multiple-timeout`、`SourceRebinds==2`、新来源端口生效 |
| **T2** 来源IP不匹配回foreign-address且不建绑定 | 6 | 陌生 IP 重学被拒、`Source` 保持旧绑定、`SourceRebinds==0`、计数 +1、数据报一律不转发 |
| **T3** 端口池64满后第65组直通、前64组转发不受影响 | 6 | 第 65 组 `Port==null`、`Rewrite` 端点原样（`OuterAddress/Port` 未改写）、`ExhaustedCount` +1、**第 1 组仍正常转发**、64 组端口号仍是 15200–15263 不重复 |
| **T4** 令牌桶超速只计数、包仍转发 | 6 | 手动时钟（桶不回填）下连发 **2600** 包 → `Overspeed ∈ [500,700]`（实际约 600）、`ForwardedTotal > 0`（证明包仍在转发）、`party_relay_stats` 里 `Overspeed > 0` |
| **T5** 端点Mtu白名单与荒谬值钳位 | 6 | `Mtu=9999` → 转发出去是 `1472` 且 `BadEndpointFields==1`；`Mtu=1280` → 原样 1280 且计数不变 |

### 3.2 中转套件整体

```
PASS 9 T1 同tick两人换端口各自按来源IP重绑、无multiple-timeout、0丢包
PASS 6 T2 来源IP不匹配回foreign-address且不建绑定
PASS 6 T3 端口池64满后第65组直通、前64组转发不受影响
PASS 6 T4 令牌桶超速只计数、包仍转发
PASS 6 T5 端点Mtu白名单与荒谬值钳位
PASS 157 组队UDP中转共用端口、同NAT稳定绑定、未学习优先、超时重绑、并发重学、池耗尽直通、超速统计与端点白名单断言
```
`exit=0`，耗时 16.3s，日志 `deploy\relay-final.log`。既有用例逻辑未改、全部保留通过；新增 33 条（T1 9 + T2 6 + T3 6 + T4 6 + T5 6），套件断言总数 **157**。

### 3.3 `--selftest-auth`（在 **new5 字节**上跑）

```
auth_exit=0
SELFTEST-AUTH OK
FAIL 行 0
PASS 49 / 24 / 609 / 12 / 22 / 31 / 27 / 7 / 27 / 24 / 11  → 合计 TOTAL_ASSERTIONS=843
```
日志：`deploy\new5-auth-full.log`、摘要 `deploy\new5-auth-summary.txt`。**843 ≥ 843（你上次的数），未回退。**

### 3.4 两个既有失败（**与本次改动无关，A/B 已证实**）

1. **`--selftest-tcp party-relay-identity`**：基线 dll 与 new5 各自跑，**两者都失败且失败点完全相同**：
   `Server failed: System.IO.EndOfStreamException: Unable to read beyond the end of the stream.`（`DfoServer.Testing.TcpPeer.ReadCore`，PVF 加载完成之后）。⇒ 既有夹具/环境问题（脚本 `deploy\tcp_ab.py`，探针 dll 已还原、md5 校验一致）。该组测的是 TCP 身份/Observe 链路，本改动未触碰；其覆盖的 Observe→PeerAddress 语义由 M1 单测（T1/T2 走同一 `SourceCanBelongTo`）间接覆盖。
2. **`--selftest-core` 全量**：在 `收集箱到期不补分` 处失败（`SelfTests\CharacterInvestmentScoreTests.cs:126`，经 `SelfTestRunner.cs:105`），**未改动的 gm4 树同样失败**（`deploy\st-gm4-core.log`）。该失败发生在到达 `PartyRelayTests`（`SelfTestRunner.cs:470`）之前，导致整跑中断，所以中转套件必须隔离跑——隔离方式见下。

### 3.5 中转套件的隔离取证方式（临时钩子，**已完全回滚**）

`--selftest-auth`/`--selftest-core` 的入口不允许只跑一个套件，为拿“逐条报名字”的证据，我在 `SelfTests\SelfTestRunner.cs` 的 `RunCoreAsync` 开头**临时**插入一个由环境变量 `DFO_SELFTEST_ONLY=party-relay` 触发的分支，跑完即删：

```csharp
// [临时代码·交付前删除] 只跑组队中转套件，用于取证；默认不触发。
if (Environment.GetEnvironmentVariable("DFO_SELFTEST_ONLY") == "party-relay")
{
    await PartyRelayTests.RunAsync();
    return;
}
```
回滚证据：`SelfTests\SelfTestRunner.cs` 现 sha256 = `bdca542e5ea1fa1bc0bf1dd7677ecc2b0f871b3de1b5f7d41c083c2cbcbd763f`（= 备份 `deploy\_SelfTestRunner.cs.orig`，47,991B，字节级完全一致），`DFO_SELFTEST_ONLY` 与“临时代码”字样零残留。**该文件不在最终改动清单内。**

---

## 4. 改动清单

| 文件 | 改前 → 改后（行 / 字节） | diff | 说明 |
|---|---|---|---|
| `Network\Relay\PartyRelayService.cs` | 664 → **789** / 29,345 → **37,336** | **+171 / −46** | M1+M2+M3+M6 全部实现（唯一逻辑改动文件） |
| `SelfTests\PartyRelayTests.cs` | 789 → **1,057** / 43,538 → **59,306** | **+290 / −22** | 新增 T1–T5；改写与 M2 语义冲突的旧用例 |
| `Network\Relay\PartyRelayGroup.cs` | 21 → 21 / 643 | 0 | **未改** |
| `ServerOptions.cs` | 442 → 442 / 33,855 | 0 | **未改**（阈值走服务内常量，不新增配置项，避免改部署参数） |
| `SelfTests\Tcp\PartyRelayIdentityTcpTests.cs` | 196 → 196 / 9,390 | 0 | **未改** |
| `Sqlite\game_schema.sql` | — | 0 | **未改 → schema 不变** |

**改动过的既有测试（必须说明）**：M2 改变了“池满即抢最久未用整队”的既定语义，旧用例断言的正是被废止的行为，故按新语义重写（不是删除覆盖）：

| 用例（基线行 → 现行行） | 处理 |
|---|---|
| `RunLru`(111) → **`RunPoolReclaim`**(117) | 语义替换：断言回收的是“空组（`Members.Count==0`）”，在打组不被回收 |
| `RunExhaustionLog`(605 → 849) | 重写：断言 `party_relay_exhausted` 的 60 秒汇总计数与 `Count` 字段，而非“每包一条” |
| `RunMultipleTimeoutAsync`(500 → 510) | 改断言语义：IP 全不匹配才 `multiple-timeout` |
| **`RunSimultaneousRebindAsync`**(617，新增) | T1 |
| **`RunForeignAddressRebindAsync`**(689，新增) | T2 |
| **`RunPoolExhaustionAsync`**(722，新增) | T3 |
| **`RunOverspeedAsync`**(778，新增) | T4 |
| **`RunEndpointFieldWhitelist`**(822，新增) | T5 |

其余 12 个既有用例（`RunAddressAndPorts` / `RunForwardingAsync` / `RunRemappedSourcePortsAsync` / `RunStableBindingsAsync` / `RunUnlearnedPriorityAsync` / `RunHasUnlearnedRejectAsync` / `RunObservedAddressPriorityAsync` / `RunReportedPortPriorityAsync` / `RunDifferentAddressesAsync` / `RunObservedAddressRefreshAsync` / `RunTimeoutRebindAsync` / `RunRebindDisabledAsync` / `RunMembershipChangeAsync`）逻辑未改，全部通过。

---

## 5. 构建与复现证书

- 工具链：`dotnet` **10.0.302**（与上次一致）
- 发布配方（**非单文件**，self-contained，与你原 app 目录布局一致：apphost `DfoServer` 78,256B + 全量 runtime）：
```
dotnet build -c Release -r linux-x64 --self-contained true -t:Rebuild
dotnet publish -c Release -r linux-x64 --self-contained true --no-build -o <dir>
```
- **复现证书**：在最终源码树上按上式重建，产出 `DfoServer.dll` 字节数 43,481,600、sha256 `a095adfe…2aa9c2`，**与服务器上的 `DfoServer.dll.new5` 完全一致**，且与线上基线 `9dd1cc0b…` 不同 ⇒ 源码 ↔ 交付 dll 一一对应。
- 一个踩过的坑（已排除，记录备查）：直接 `dotnet publish` 曾产出**基线哈希** `9dd1cc0b…`，因为 `bin\Release\net10.0\linux-x64\` 里残留 6:43:35 的基线构建、而源码 mtime 反而更早，MSBuild 判定“最新”跳过编译。必须 `-t:Rebuild` 强制全量（结果为 0 警告 0 错误）。
- 副作用如实说明：为绕开上述增量构建问题，我曾把该工程下 `.cs` 的 mtime 统一刷新过一次（**文件内容未变**，仅 mtime）；这会影响你侧按 mtime 判断改动，按 sha256/本报告清单判断即可。

---

## 6. 纪律执行核对

| 要求 | 实际 |
|---|---|
| 不 `systemctl restart/stop` | ✅ 全程未执行；`ActiveEnterTimestamp=06:21:20` 早于上传时间 06:40:15 |
| 不改 `s5a9.service` | ✅ mtime 仍为 2026-12-12 18:48:40 |
| 不动 `/opt/s5a9/data/game.db` | ✅ mtime 仍为 2026-12-12 23:06:51；自测只在 `/tmp/s5a9-probe` 独立副本里跑 |
| 产物只落 `DfoServer.dll.new5` | ✅ 43,481,600B；未覆盖 `/opt/s5a9/app/DfoServer.dll`（仍 `9dd1cc0b…`） |
| 不碰 `E:\` 客户端目录与 `dist\` | ✅ 未访问 |
| 遗留 `DfoServer.dll.new` / `.new3` | 未删除（历史件，按你的备份口径保留不动） |

---

## 7. 仍需你决定的事

1. **`--selftest-tcp party-relay-identity` 的既有失败**要不要单独立项排查（`TcpPeer.ReadCore` 的 `EndOfStreamException`，A/B 证实与本次无关）。它不阻断交付，但会让 `--selftest-tcp` 整组非绿。
2. **`收集箱到期不补分`**（`CharacterInvestmentScoreTests.cs:126`）同样是既有失败，导致 `--selftest-core` 整跑中断、无法覆盖 `PartyRelayTests`。是否要我顺手修，或换一种“分组白名单”方式让 core 套件能跑到中转测试（当前靠临时钩子取证，已回滚）。
3. **M3 是否进入下一步限流**：现在只有 `Overspeed` 统计、不丢包。真正限流需要你给口径（丢弃？降速？按人还是按组？超限是否回一个提示包？）。
4. **`nat` 字段语义**：我按保守口径未加白名单。若能确认 `nat ∈ {0,1,2}` 的含义（是否 0=NAT 未知/1=锥形/2=对称），可以补上白名单并做“非法值只计数不改值”。
5. **重启窗口**：new5 就绪待你走公告流程；切换后建议先看一轮 `party_relay_stats`（`ExhaustedCount`/`Overspeed`/`BadEndpointFields` 三个新字段）与 `party_relay_reclaim`（`Reason=idle`）是否异常。
