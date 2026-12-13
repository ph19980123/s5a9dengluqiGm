# 上游 42cb5517 客户端联机参考源 —— 对照分析（S5A9 私服）

| 项目 | 内容 |
|---|---|
| 分析对象 | `skyhen/95JP-Store` HEAD `42cb5517`，`ReferenceSources/DNF100/Multiplayer/`（208 文件 / 3.06MB）+ `Adventure/`（55 文件，仅扫读） |
| 上游路径前缀 | `D:\deepseek work\refs\up-42cb5517\ReferenceSources\DNF100\Multiplayer\work\`（下文 `<U>` 即指此目录） |
| 我方基线 | 源码 `D:\deepseek work\work\gm5\src\Server\DfoServer\`；线上二进制 `/opt/s5a9/app/DfoServer.dll`；启动参数见 `D:\deepseek work\deploy\server\s5a9.service:12` |
| 方法 | 纯只读：读源码 + 在全树 grep 实证"我们有没有"。**未编译、未发包、未改任何代码** |
| 上游可编译性 | 两个工程 `net10.0`，引用仓库内缺失的 `../helper-modern-gm/{DfoServer.dll,PvfLib.dll}`（`DNF100.ClientNetwork.csproj`），**不可编译**，也无需编译 |
| 写作时间 | 2026-12-13 |

> 说明：本文所有"我们有没有"的结论都来自实际 grep / 读文件，行号以当前工作区为准；凡是"待实测"的，本文明确标注，不当作结论使用。

---

## 1. 目录地图

### 1.1 `work/client-network/`（11 文件，玩家侧网络桥）

| 文件 | 大小 | 职责 | 关键实现点 |
|---|---|---|---|
| `TcpGameForwarder.cs` | 12091B | 把客户端发往各频道端口的 TCP 连接转发到真实服务端，并对 `CHANNELINFO` 与非原生帧做直通/改写；带可选 TLS 凭证 | 路由校验 `:34`（凭证必须配原生通道）；连接超时 10s `:58`；未识别 hello 降级直通 `:139` |
| `UdpLoopbackBridge.cs` | 7517B | 客户端侧 UDP 反射桥：把客户端发往 `127.0.0.2:x` 的包映射到真实远端，并识别"探测包"学习 NAT 反射端口 | 探测生命周期 120s `:33`；映射池上限 504 `:52`；探测命中窗口 5s `:90`；无 game 端点时回落到已验证探测套接字 `:109` |
| `ClientFrameRewriter.cs` | 4043B | 就地改写 `opcode 11`（组队端点表）的地址/端口，把外网端点换成 loopback | 先全量校验再改写 `:25`；改写后帧信封长度必须不变 `:30`；探测端口默认 12311/12312 `:34` |
| `ChannelUdpHello.cs` | 3493B | hello 里 UDP 端点字段的 protobuf 就地重写（保留未知字段） | 注册键字段 30120 `:12`；跳过/重写字段 12/13/14/30001/30120 `:32`；键长校验 `:37` |
| `PartyUdpRegistration.cs` | 1601B | 组队 UDP 中转的**注册控制包**格式与 HMAC 校验 | 键长 32 `:8`；前缀 `DNF-P2P1` `:9`；`IsControl` `:11`；`Matches` 用 `FixedTimeEquals` `:24-27` |
| `AuthenticatedChannel11Network.cs` | 1761B | 100 版"已认证通道 11"及各团本专用通道的端口矩阵 | TCP 27127 / 探测 12317-12318 / 中继 30600×192；团本端口映射 `:43`；附加 19 个频道 `:33` |
| `LauncherChannelTls.cs` | 2128B | 启动器通道 TLS：固定证书哈希 + ALPN 双协议 | ALPN 协商结果必须匹配 `:33-34`；只容忍链错误，其余一律拒绝 |
| `LauncherForwardingRoutes.cs` | 2493B | 客户端端口 → 转发路由表的生成（TCP 25 个端口 / UDP 段） | TCP 端口表 `:11`；legacy UDP = 30000..30499 + 12311-12314 `:20`；凭证只给 10011/团本 `:48` |
| `NativePilotNetwork.cs` | 618B | 原生试点通道端口矩阵（TCP 27122，探测 12315/12316，中继 30500×64） | 与 `AuthenticatedChannel11Network` 同构 |
| `NetworkTests.cs` | 11215B | 端到端自测（hello 解析、UDP 探测回包、端点表改写） | 自造 hello fixture：334B material + `30004=1931` / `30005=2120` `:92`；探测回包断言 `[2,…]` 7 字节 `:97-98` |
| `TcpForwarderTests.cs` | 9854B | 转发器回归：大帧不被改写、路由矩阵、legacy UDP 集合 | 300000 字节无关帧必须原样透传 `:34` |
| `Program.cs` | 4300B | 独立 CLI（起桥、打印路由） | 强制 loopback 地址 `:47-48` |

### 1.2 `work/multiplayer-runtime/`（105 个顶层 `.cs` + `Raids/` 57 + `third_party/` 6）

#### A. 网络 / 加密 / 校验 / 重传 / 超时 —— 逐个点名

| 文件 | 职责 |
|---|---|
| `NativeWire.cs` | **协议核心**：16 字节帧头编解码、`RequestChecksum`（CRC-32 poly `0x4DB89129`）、hello material 解码（`ROL2 ^ 0xB5`）、100 版契约校验、帧长边界 |
| `CipherTables.generated.cs`（66KB） | Kasumi / Khazad / Anubis / Multi2 四套查表常量 |
| `ExtraCiphers.cs` | 四套分组密码的托管移植（Kasumi `:26`、Khazad `:57`、Anubis `:73`、Multi2 `:107`；块对齐校验 `:20`） |
| `NativeChannelClock.cs` | 以服务端 hello 的 field 11（unix 秒）为唯一时间基准 + 单调增量；回拨直接抛错 `:21` |
| `NativeBackendSender.cs` | 原生载波序号管理：客户端序号必须 `+1`（`:20`）、被组队命令消耗后重映射（`:34`/`:42`）、城镇移动抑制（`:38`）、`Command` 发号（`:50-53`） |
| `ChannelUdpHello.cs` | hello 的 UDP 端点字段重写 + varint 严格解析（见 1.1 同名文件为客户端侧副本，逻辑同源） |
| `PartyUdpRegistration.cs` | 中转注册控制包 `DNF-P2P1` + HMAC（32B 键） |
| `PartyUdpProbe.cs` | 生成/解析 UDP 探测包（`[1]` 请求 / `[2,0,0,0,lo,hi]` 回包） |
| `UdpProbeObservations.cs` | 探测观测缓存：把"客户端自报端口"与"真实反射端口"对上 |
| `PartyTransport.cs` | **服务端组队 UDP 中转**：每对成员一条腿、源端口重学、令牌桶、pending 队列、端点表构建 |
| `ShadowGateway.cs` | 进程内网关：监听/后端/信誉参数、热载只允许 peer 投影标志（`:249`）、写客户端 3s 超时（`:316-319`）、读 hello 后建 `RaidChannel`/`RaidClock`（`:328-329`）、随机 32B 中转注册键（`:302`） |
| `RaidClient100Channel.cs` | 从 hello 解析团本频道身份（`:14`） |
| `RaidClient100Wire.cs` | 团本大厅 100 版线格式（文本长度/控制字符校验 `:93`/`:148`） |
| `LauncherGameAuthentication.cs` | 启动器登录：5xx/429 重试（`:48`）、登录已发标志（`:144-151`） |
| `NativeAssetHandoff.cs` | 资产交接（进出副本时背包/金币快照切换）：冻结客户端命令、场景不符断开 |
| `ChannelUdpTests.cs` / `PartyTransportTests.cs` / `PartyDisconnectTests.cs` / `ShadowGatewayTests.cs` | 上述链路的回归测试 |

#### B. 其余按功能分组（同组一行，列出全部成员）

| 组 | 成员 | 职责 |
|---|---|---|
| 组队 / 城镇镜像 | `TownMirror`, `TownParty`, `PeerSelection`, `PeerProfileWire`, `PeerEquipmentSnapshot`, `TownMirrorTests`, `TownPartyTests`, `PeerProjectionTests` | 城镇内可见队友：位置/装备/血量投影、邀请/踢人/队长转移、MTU 与 NAT 上报（`TownMirror.cs:409-412`） |
| 副本共享运行时 | `SharedDungeonSession`, `SharedDungeonWorld`, `SharedDungeonSettlement`, `SharedDungeonCatalog`, `SharedMovementRecoveryTests`, `SharedPassiveObjects`, `SharedAdmissionRecoveryTests`, `SharedSelectorRecoveryTests`, `SharedDungeonWorldTests`, `SharedDungeonSessionTests`, `SharedDungeonSettlementTests`, `SharedDungeonCatalogTests`, `SharedDungeonNavigationTests`, `SharedPassiveObjectTests`, `CertifiedDungeon3`, `NativeDungeonRoom`, `NativeRevisitProjection`, `OrdinaryChannelGroup` | 多人同副本：进场/加载围栏、actor 映射、死亡事实去重、结算冻结、重访投影 |
| 团本（晚期） | `TownLateRaidDungeon`（85KB）, `TownLateRaidBoard`, `TownLateRaidResult`, `TownRaidLobby`, `TownRaidCamp`, `TownRaidRewards`, `TownRaidRoomAdmin`, `RaidRoomAdmin`, `RaidApplication100`, `RaidClient100Definition`, `RaidClient100LobbyPackets`, `RaidClient100WireTests`, `RaidLobbyTests`, `TownSiroccoOpening`, `TownSiroccoHard`, `TownPreyFlight`, `TownOzmaReconnect`, `TownOzmaSupplies`, `AuthenticatedRaidCombatRuntime`, `NativePilotRuntime` | 奥兹玛/希洛克/普雷/魔界大战：开团、房间、开门、符号、结算、掉线重连 |
| 交易 / 拍卖 / 金币 | `NativeGoldTradeStore`, `NativeGoldSnapshot`, `NativeAuctionBuy`, `NativeAuctionEscrow`, `NativeAuctionExpiry`, `NativeAuctionListings`, `NativeAuctionWire`, `NativeTradeInventoryPlan`, `NativeTradeInventorySnapshot`, `NativeTradeItemCatalog`, `NativeTradeOfferBook`, `NativeItemTransaction`, `TownAuction`, `TownOzmaAuction`, `TownTrade`, `NativeGoldTradeStoreTests`, `NativeTradeOfferBookTests`, `NativeTradeInventoryPlanTests`, `TownTradeTests` | 背包/金币托管交易、拍卖行托管与到期、报价冻结 |
| 角色资产投影 | `NativeMainEquipment`, `NativeSpecialEquipment`, `NativeCreatureLevels`, `NativeItemTransaction` | 装备/宠物等级/物品事务的原生投影 |
| 社交 / 公会 / 聊天 | `NativeNamedChat`, `NativeRoleFriends`, `NativeAdventureFriends`, `NativeGuildApplications`, `NativeGuildDirectory`, `NativeGuildHall`, `NativeGuildHallRoute`, `NativeGuildTrainingPurchase`, `NativeTownDirectory`, `NativePassiveDeathReport`, `NativeDeathReport`, `NativeSettlementProjection`, `SceneKeySpace` | 私聊/好友/公会大厅与训练、城镇目录、死亡上报、结算投影、私有掉落 key 空间 |
| 掉落 / 地面物品 | `NativeGroundNotice`, `NativeGroundNoticeTests` | 私有掉落公告、拾取回执、已消费 key 重放拒绝 |
| 杂项 | `Program`, `ChannelUdpTests`（见 A 组标记） | 运行时入口 / 自测 |

#### C. `Raids/`（57 文件，按副本归组）

| 组 | 成员 |
|---|---|
| 奥兹玛 | `OzmaRaidDefinition`, `OzmaRaidRooms`, `OzmaBiddingRules`, `OzmaBiddingChecks`, `OzmaRewardCards100`, `OzmaThrone100`, `NativeOzmaBattleLedger`, `NativeOzmaFirstPhase`, `NativeOzmaSupplies` |
| 希洛克 | `SiroccoFinalBattle100`, `SiroccoFinalPlan100`, `SiroccoOpeningBattle100`, `SiroccoOpeningGates100`, `SiroccoSecondOpening100`, `SiroccoHardBattle100`, `SiroccoHardCombatPlan100`, `SiroccoHardRules100`, `SiroccoConsciousnessBattle100`, `SiroccoConsciousnessPlan100`, `SiroccoIntelligenceBattle100`, `SiroccoIntelligencePlan100`, `SiroccoTrialsBattle100`, `SiroccoTrialsPlan100`, `SiroccoRewards100`, `SiroccoRaidStart100`, `NativeSiroccoHardRaid100`, `NativeSiroccoSecondPhase` |
| 普雷 | `PreyRaidDefinition100`, `PreyBoardingMap100`, `PreyFlightPlan100`, `PreyFlightProjection100`, `PreyLanding100`, `PreyLandingChecks`, `PreySharedEncounters100` |
| 魔界大战 | `FiendwarBattlefield`, `FiendwarBoardProjection`, `FiendwarBossProgress`, `FiendwarBossRound`, `FiendwarClient100Commands`, `FiendwarClient100Packets`, `FiendwarDungeonTarget`, `FiendwarResourceChecks`, `FiendwarScript` |
| 通用团本设施 | `NativeRaidEntryStore`, `NativeRaidRewardSettlement`, `NativeRaidBiddingEscrow`, `NativeRaidRoomCompiler`, `NativeRaidStartHandoff`, `RaidBiddingClient100Wire`, `RaidCampRoute100`, `RaidMaterialInventory100Wire`, `RaidResourceTokens`, `RaidRewardCards100Wire`, `RaidRewardPools100`, `RaidScriptDeclarations`, `LateRaidInitialSymbols100`, `RaidBattleCamp100` |

#### D. `third_party/` 与数据夹具

- `third_party/libtomcrypt/`：`anubis.c` / `kasumi.c` / `khazad.c` / `multi2.c` + `sources.json` + LICENSE —— `ExtraCiphers.cs` 的 C 原文出处（**证明那四套密码不是臆造，是对着 LibTomCrypt 1.18.2 逐个抄的**）。
- 顶层 `*.json`：`static-passive-maps.json`（608KB）、`town-scenes.json`（73KB）、频道配置示例（Party/Ozma/Prey/Sirocco/Fiendwar）—— 都是数据夹具，不涉及协议逻辑。

### 1.3 `Adventure/`（55 文件，次要）

与联机无关：单机冒险/剧情推进的脚本与投影，只在 `NativeAdventureFriends.cs` 处与好友系统有一处交叉（`:39` `TryRead`、`:74` 文本控制字符校验）。本报告不再展开。

---

## 2. 协议面清单

### 2.1 上游给出的 100 版线格式（啃出来的部分）

```
16 字节帧头（NativeWire.cs:73 / :95-100）
[0]      kind            0=通知 1=请求/应答
[1..3]   opcode   u16 LE
[3..7]   length   i32 LE   （= 整帧长度，16..4MB，越界抛 "Invalid game frame length"，:90）
[7..11]  checksum u32 LE   （CRC-32 poly 0x4DB89129，覆盖 sequence+body，:78）
[11..13] sequence u16 LE
[13..16] 保留
[16..]   body（可选按 opcode%14 走额外分组密码，:40/:59）
```

hello 的混淆：整段 body 做 `ROL2` 再 `^0xB5`（编码反向：`^0xB5` 再 `ROR2`）。

### 2.2 对照表

| # | 方向 | route / opcode | 载荷结构 | 加密 / 校验 | 我们的对应实现 |
|---|---|---|---|---|---|
| P1 | C→S | 频道 15100 登录/选服 | 原生频道帧（我方可变） | 无（明文 + 长度校验） | 有：`Network\Protocol\ChannelProtocolHandler`（频道 15100 由 `s5a9.service:12` `--channel-port 15100` 指定） |
| P2 | S→C | `opcode 1` CHANNELINFO hello | 16B 头 + protobuf：`field 3`=334B material、`field 7/8`=服务器/频道号、`field 11`=unix 秒、`30004`=CMD 枚举数、`30005`=NOTI 枚举数 | 整段 body `ROL2 ^ 0xB5` | 有：`Network\Builders\LoginPackets.cs:11`（`ChannelInfo`）、`:21-24`（写 30004/30005）、`:29`（`^0xB5` 逆变换）。**但枚举数取值不同，见 M4** |
| P3 | C→S | 游戏 15101 任意 opcode | 16B 头同上 | CRC-32 poly `0x4DB89129`，覆盖 `frame[11..]` | 有：`Network\Core\GameFrame.cs:36`（`Build`）、`:27`（`Crc`）、`:64`（`ParseClient`）、`:74`（`ReadAsync`） |
| P4 | C→S | `CMD 11` 组队邀请/加入 | 行内 actor + 邀请方 + 30s 有效期 | CRC | 有：`Game\Party\PartyService.cs:296`（`Invite`）、`:332`（`now.AddSeconds(30)`） |
| P5 | S→C | `NOTI 11` 组队端点表 | `1 + 22×n` 字节；行 = actor LE(2) + inner(4) + outer(4) + port **BE**(2) + 路由键 LE(4) + NAT(1) + MTU(4) + percent(1)（`<U>PartyTransport.cs:224-228`） | CRC | 有：`Network\Builders\PartyPackets.cs:17-20`（`Actor/InnerAddress/OuterAddress/Port/Account/Nat/Mtu/Stamina`）。**字段顺序一致，MTU/NAT 的位宽需逐字节对表**（最容易被客户端判非法的地方） |
| P6 | 双向 | `opcode 11` 的 loopback 改写 | 只改行内地址/端口，帧长必须不变 | 上游自己再编码一次并断言长度相等（`<U>ClientFrameRewriter.cs:30`） | 我们有服务端改写：`Network\Relay\PartyRelayService.cs:166`（`Rewrite`）、`:189-192`（只换 `OuterAddress`/`Port`） |
| P7 | C→S | `opcode 13` 背包/金币行 | `NativeGoldSnapshot.Read(13, body, previous)`（`<U>NativeGoldSnapshot.cs:8`） | 上游归到 **Multi2** 分组（`opcode%14==13`，`<U>NativeWire.cs:40/:59`） | 有下行背包包，但**没有任何分组密码**（见 M5，待实测） |
| P8 | C→S | `opcode 35` 移动 | 位置增量 | CRC | 有：`GameProtocolHandler.cs:452` 统一分派（城镇移动另有服务端权威处理） |
| P9 | C→S | `opcode 39/43/46` 拾取 / 死亡上报 / 结算 | 私有 key / 死亡事实 / 统计行 | CRC + 幂等键 | 有：`Game\Session\GameSession.RaidPlayResult.cs:27`/`:49`（结算冻结回执幂等） |
| P10 | UDP | 组队中转 `15200-15263` | 客户端↔中转裸 UDP，服务端按来源 IP:port 认人，转发给其余成员 | 无加密；上游另加 `DNF-P2P1` HMAC 注册包（`<U>PartyUdpRegistration.cs:11-27`） | 有：`PartyRelayService.cs`（`:146` `Observe`、`:330-378` 收包与归属、`:517` 同 IP 校验）。**无注册包机制**（客户端不发，见 §5） |
| P11 | UDP | 探测 `12311/12312`（回包 `[2,0,0,0,lo,hi]`） | 客户端先发 `[1]` 学 NAT 反射端口，再上报真实端口 | 无 | 无：我们让客户端把包直接发到中转端口（`PartyRelayService.cs:187` 用客户端自报 `ReportedPort`） |
| P12 | TCP | 10011 已认证通道 / 27122 原生试点 / 27127 通道 11 | 独立 TLS 通道 + 命令/应答 | 固定证书哈希 + ALPN `dnf100-launcher/1|2` | 无：我们只有 15100/15101/15106 三入口（`s5a9.service:12`），**架构不同** |
| P13 | TCP | 原生 15106 帧 | **13 字节头**：kind u16@0 / length u16@2 / source u32@4 / dest u32@8 / 压缩位 u8@12（`Network\Core\NativeFrame.cs:13-22`） | zlib 可选，带 header + adler 校验 | 有（我们自有协议）。上游 `NativeWire` 是 16 字节头，**不是同一个协议** |
| P14 | C→S | 团本大厅 `656/657/658`（建/退/开） | 标题/人数/房间 | CRC + 文本校验（`<U>RaidClient100Wire.cs:93`） | 有对应业务：`Game\Raids\*`（`RaidHandler.cs`），opcode 编号以我们 `PacketTypes.cs` 为准 |

> 结论性观察：**P3 的 16 字节帧头 + CRC 多项式与上游完全一致**，说明游戏通道协议我们是对的；分歧集中在"hello 声明的枚举空间"（P2）与"opcode%14 的额外分组密码"（P7）两处，这两处恰好决定客户端能不能正确解析我们的下行包。

---

## 3. 上游修复痕迹（能看出是修 bug 的代码）

| # | 问题（代码/注释透露的旧故障） | 上游怎么修 | 我们有没有这个坑 |
|---|---|---|---|
| F1 | 90 版实现把 UDP 源端口**钉死在首个端口**；客户端从探测套接字切到可靠套接字后，回包全发到已废弃端口 | `<U>PartyTransport.cs:189-197`：每次收到包先按 TCP 归属的 IPv4 校验，源端口变化即**重学**，只对诊断做 8 次限流 | **有坑**：`PartyRelayService.cs:481-492` 只在"静默 ≥ 60s 且恰好一人静默"时重绑 → M1 |
| F2 | 中转没有速率上限，单客户端可放大灌队友 | `<U>PartyTransport.cs:175-176`：每腿令牌桶 4000 突发 / 8000 包每秒，超限 `Dropped++` | **有坑**：`PartyRelayService.cs:370-378` 无任何速率限制 → M3 |
| F3 | 未经验证的目的地址被投递（把包发给攻击者指定端点） | `<U>PartyTransport.cs:108-115`：每次发送前复验 `Registered \|\| LearnedFromTraffic \|\| observations`，否则清空 `Learned` | 部分：我们只在**学习时**校验（`PartyRelayService.cs:517`），学习后固定不变（副作用与 F1 同源） |
| F4 | 缓冲/转发导致后到的包**超过**先到的包 | `<U>PartyTransport.cs:126-134` 单方向单排空者；`:201-208` 队列满时保留最早的包 | 不适用：我们不做排队，收到即转（无超车面） |
| F5 | 端口池耗尽时行为不确定 | `<U>PartyTransport.cs:60-80`：`created` 列表逐腿创建，失败按 created 回滚后抛 `Party UDP relay port pool is exhausted` | **有坑**：我们 `PartyRelayService.cs:197`/`:223` 明确写"端口耗尽时回收最久未使用的整队"= **抢占活跃队伍** → M2 |
| F6 | 端点表行内字段越界（`Mtu` 非 512/1024/1280/1472、`percent>100`、`key==0`、`port==0`、actor 为 0/0xFFFF）导致客户端解析异常 | `<U>PartyTransport.cs:226`：以上任一不满足直接 `ArgumentException("Incomplete native party endpoint table")` | 部分：我们自己的行由服务端生成可信，但 **MTU 来自客户端上报**（`PartyRelayService.cs:187`），`Rewrite` 原样写回，没有白名单 |
| F7 | 客户端上报的 MTU 越界被当成路径 MTU | `<U>TownMirror.cs:409-412`：`mtu is 512 or 1024 or 1280 or 1472` 才采纳，并记 `party-client-path` 诊断 | **小坑**：同上，我们不校验 |
| F8 | hello 契约漂移被静默接受，后面所有帧都错位 | `<U>NativeWire.cs:119-120`：334B material / 1931 commands / 2120 notifications 任一不符就抛 `Unverified 100-version wire contract`（宁可连不上也不猜） | **有差异**：我们作为 hello 产生方，写的是 `1748/1812`（`LoginPackets.cs:21-24` 取 `CmdPacketType.END`/`NotiPacketType.END`，`PacketTypes.cs:3575`/`:1821`）→ M4 |
| F9 | 帧长无边界，畸形帧吃内存 | `<U>NativeWire.cs:86-90`：`length<16 \|\| length>4MB` 直接抛 | 无坑：`GameFrame.cs:74` / `NativeFrame.cs:19-22` 都有边界与压缩校验 |
| F10 | 转发器遇到看不懂的 hello 直接崩，连接全断 | `<U>TcpGameForwarder.cs:139`：`try{new ClientFrameRewriter(...)}catch(InvalidDataException){记 network-native-hello-unrecognised; 原样直通}` | 不适用（我们不是转发器） |
| F11 | 连接无超时，卡在 SYN 上占线程 | `<U>TcpGameForwarder.cs:58`：`dial.CancelAfter(10s)` | 部分：`ServerHost.cs` 有连接数与每 IP 上限；服务端侧无所谓 dial 超时 |
| F12 | 客户端 UDP 映射表无上限 | `<U>UdpLoopbackBridge.cs:52`：`maps.Count>=504 → IOException`；`:33` 探测结果 120s 过期；`:90`/`:109` 探测命中 5s 窗口 | 不适用（我们不下发 loopback，直接下发中转端口） |
| F13 | TLS 校验把"链错误"和"主机名/证书不匹配"混为一谈，等于关校验 | `<U>LauncherChannelTls.cs` `ValidateCertificate`：只容忍 `RemoteCertificateChainErrors`，其余位一律 false，且再用固定 SHA-256 哈希 `FixedTimeEquals` 复核；`:33-34` 还校验 ALPN 协商结果 | 不适用（我们没有上游那套启动器通道） |
| F14 | 组队命令消耗了原生命令序号，导致后续客户端请求校验和全错 | `<U>NativeBackendSender.cs:20`（必须 `+1`）、`:34`/`:42`（重映射后重算）、`:38`（城镇移动抑制直接丢弃） | 不适用：我们服务端自己发号（`GameConnectionSender.cs:393`），不存在被业务消耗的问题 |
| F15 | 交易/拍卖长事务把数据库连接池拖死 | `<U>NativeGoldTradeStore.cs:203-204`、`<U>NativeAuctionEscrow.cs:129-130`、`<U>NativeAuctionExpiry.cs:38-39`：`SET LOCAL statement_timeout='5s'; SET LOCAL lock_timeout='1s'`；只读快照走 `PGOPTIONS`（`:280`） | 不适用：内嵌 SQLite + `Persistence\SqliteBusyRetry.cs:13`（25/50/100/200ms × 5 次退避 + 抖动） |
| F16 | 同一拍卖动作**重放但换了意图**（同 key 不同 payload）被当成功 | `<U>NativeAuctionBuy.cs:15` 用 `Intent(new{...})` 生成意图哈希；`<U>NativeAuctionEscrow.cs:234` 比对失败即 `InvalidDataException("Native auction replay changes original intent")` | 等价已有：`AuctionService.cs:105` 状态条件更新 `state=0→3` + `AuctionService.cs:634` `delivery_key` 唯一键 + `GuildRequestIdentity(RequestSerial)` 身份 |
| F17 | 换场景时把旧背包/金币快照装回去（资产凭空复制/丢失） | `<U>NativeAssetHandoff.cs:246`/`:344` 场景白名单（`IsElvenguardGate` `:348`），不符**主动断连**；测试断言 `sceneMismatchDisconnects`/`reloadFramesHidden`/`mainInventoryInstalledOnce`（`NativeAssetHandoffTests.cs:12`） | 结构不同：我们在换场景时重建会话投影，未见同类冻结窗口 |
| F18 | 私有掉落收据过期后仍被用来结算 | `<U>SceneKeySpace.cs:32`：`Generation`/`Native`/`Pending` 任一不符 → `Private pickup receipt is stale`；`NativeGroundNoticeTests.cs:28` 断言已消费 key 重放被拒 | 等价已有：`AntonRaidEventLedger` + 掉落 key 断言（`SelfTests\AntonDungeonObjectTests.cs:70`/`:97`） |
| F19 | 多人副本用旧代次的成员/actor 路由继续跑 | `<U>SharedDungeonWorld.cs:40`/`:94`/`:126`/`:145-153`：`phase`、`Generation`、`map` 三层校验，不符即抛 | 等价已有：`FiendwarResidentEncounter` 代次 + `Party` 快照（`SelfTests\FiendwarResidentEncounterTests.cs:36-40`） |
| F20 | 结算冻结结果被重复回放成"新的通过" | `<U>SharedDungeonSettlementTests.cs:37`：`Changed frozen result was replayed as accepted` 直接判失败 | 等价已有：`GameSession.RaidPlayResult.cs:27`/`:49` |
| F21 | 城镇镜像的 pending 请求永久滞留 | `<U>TownMirror.cs:464`：`Stopwatch.GetElapsedTime(...)>30s` 的 pending 定期清理 | 未见等价物（我们侧是否有 pending 池需另查；影响小） |
| F22 | 热载配置漂移（改了监听/端口却没重建） | `<U>ShadowGateway.cs:249`：除 peer 投影标志外任何字段变动 → `InvalidDataException("Only peer projection flags can be reloaded")` | 我们启动即定（`ServerOptions.cs:333-354` 启动校验端口池），无热载面 |
| F23 | 公会成员 rank 越界写库 | `<U>NativeGuildDirectory.cs:102`（rank clamp 2..5）、`:125`（members clamp 0..65535）、`:127`（uint clamp） | 部分：我们有公会等级修复（`SelfTests\GuildLevelRecoveryTests.cs`），未见 rank clamp 断言 |
| F24 | 邀请重放 / 零值回复 / 换队长后旧申请仍然生效 | `<U>RaidLobbyTests.cs:89`/`:107`/`:138`（重放、零值、已拒绝均须被拒）；`PartyTransportTests.cs:88`（加一个成员不能重放既有 peer 路由） | 等价已有：`PartyService.cs:296`（幂等）+ `Tcp\PartyDungeonTcpTests.InviterScene.cs:16`（注释即"旧实现按整份 SocialActor 判定导致换区重发失败"的修复痕迹） |
| F25 | 固定随机种子重放会污染初始状态 / 过期遭遇能清别的单位 | `<U>FiendwarResourceChecks.cs:20`/`:48`/`:54`：种子重放保持初始态、过期遭遇不能清另一单位、全局超时是终态 | 等价已有：`FiendwarBattlefieldTests.cs:97`（"全团超时失败且终态幂等"） |

---

## 4. 必须跟进的点（按风险排序）

> 只列会影响**联机稳定性/正确性**的。每条给出：现象 → 上游修法 → 我们改哪里 → 改动量 → 建议。

### M1 【高】组队 UDP 源端口变更后不立即重学 → 队员最长 60 秒发不出包，两人同变则永久丢弃

**现象**
- 我们认人规则：来源 `IPEndPoint` 精确匹配已学成员才转发（`PartyRelayService.cs:446-447`）；不匹配且"无未学成员"时进入超时重绑分支（`:481-492`）。
- 重绑条件苛刻：`Elapsed(member.LastSeen, now) >= rebindTimeout`（`:482`）+ **恰好一人静默**（`:483-487` 两人以上直接 `multiple-timeout` 拒绝）。
- 线上 `rebindTimeout` = 默认 60 秒（`ServerOptions.cs:110`；`s5a9.service:12` 未覆盖）。
- 客户端 UDP 源端口变化是**常态**：NAT 重绑定、Wi-Fi/4G 切换、客户端重建 socket。变端口后旧来源不再发包 → `LastSeen` 冻结 → 队友看到该成员"原地不动"整整 60 秒；若两名成员同时变化 → `multiple-timeout` 永久丢弃（直到其中一人彻底断开重连）。

**上游修法**（`<U>PartyTransport.cs:189-197`）
```csharp
// The 90 implementation learns each live source port after checking the
// TCP-owned IPv4. NoPack can move from its probe socket to a separate reliable
// socket; permanently pinning the first port sends replies to the obsolete socket.
if (!received.RemoteEndPoint.Address.Equals(leg.Owner.Address)) { leg.Rejected++; continue; }
if (!received.RemoteEndPoint.Equals(leg.Learned)) {
    leg.Learned = received.RemoteEndPoint;  // 立即重学
    if (leg.SourcePortChanges++ < 8) log(...);
}
```
关键：**先按 TCP 归属的 IPv4 验身份，再无条件接受新端口**；限流只作用于日志，不作用于"是否接受"。

**我们改哪里**
- `Network\Relay\PartyRelayService.cs:442-513`（`ResolveSenderLocked`）：在"无未学成员"分支之后、超时分支之前，插一条"同 IP + 旧来源已静默 ≥ 一个短窗口（建议 3–5s）+ 新端口未被队友占用 → 立即重绑"，复用 `SourceCanBelongTo`（`:517`）与 `port-taken` 检查（`:499-504`）。
- 统计：`state.SourceRebinds++`（`:510`）已有，`party_relay_rebind` 的 `Reason` 增加 `"source-port-change"`。
- `SelfTests\PartyRelayTests.cs` 增加一条回归：成员学到端口后改端口，下一包必须在 1 个包内被接受且 `SourceRebinds==1`。

**改动量**：中（约 40 行 + 1 条测试）。
**建议**：**跟**。这是本次调研里最可能真实发生、且用户可见（"队友卡住/打不到"）的问题。

---

### M2 【高】中转端口池耗尽时抢占活跃队伍 → 被抢占队伍全员掉线

**现象**
- 端口池 64 个（`s5a9.service:12` `--party-relay-pool 64`，基址 15200 → 15200-15263）。第 65 支队伍构包时，`EnsurePortLocked` 走 LRU 回收**最久未使用的整队端口**（`PartyRelayService.cs:223` 注释、`:197` 注释："LRU 抢占活跃队伍不是正常缩容"）。
- 被抢走端口的队伍后续所有包落 `unassignedDrops`（`:341-345`，`port.Owner is not { } owner`），`party_relay_drop` 只在 60s 统计里才报 `Reason="unassigned-port"`（`:583`）——**表现为"整队突然互相看不见"，且服务端日志不直观**。

**上游修法**（`<U>PartyTransport.cs:60-80`）
```csharp
foreach (var row in plan) {
    try { created.Add(row with { Leg = new UdpClient(new IPEndPoint(bind, port)) }); }
    catch (SocketException) {
        foreach (var made in created) made.Leg.Dispose();   // 回滚已建腿
        throw new IOException("Party UDP relay port pool is exhausted");
    }
}
```
宁可让**新队伍**拿不到端口（可重试/提示），也不抢**已经在打**的队伍。

**我们改哪里**
- `PartyRelayService.cs:224-260`（`EnsurePortLocked`）：耗尽时不回收活跃组，直接返回 `null`；`Rewrite`（`:181`）已有 `is not { } port → return rows` 的直通路径，改为"原样返回客户端给的端点 + 记 `party_relay_exhausted`"，让该队退回直连/掉队而不是打断别的队。
- 若要保留回收能力：只允许回收 `state.Members.Count==0` 或 `LastUsed` 早于 N 分钟且 `Forwarded==0` 的组。
- 顺带：`Release`（`:210-219`）依赖业务层显式调用，进程崩溃/异常路径容易漏 → 建议加"组内成员全部 TCP 断开"的被动回收。

**改动量**：小（约 25 行）。
**建议**：**跟**。64 端口 = 64 支同时组队的队伍，早晚会撞上。

---

### M3 【中】中转无每腿令牌桶 → 单客户端可放大刷包压垮队友与主机

**现象**
- `PartyRelayService.cs:370-378`：只要归属成功，就向"其余所有已学成员"各发一份，无速率上限；一支 4 人队里一个被改包的客户端可以 `1 → 3` 放大，且服务端只计数不节流（`state.Datagrams/Forwarded`）。
- 上游明确按腿限流 4000 突发 / 8000 包每秒（`<U>PartyTransport.cs:175-176`）。

**我们改哪里**
- `PartyRelayService.cs:370-378` 后加桶（`Tokens`/`LastRefill` 放 `RelayMember`），超限 `state.Drops++` 并在 `party_relay_stats`（`:575`）里区分"超速丢弃"与"陌生来源"。
- 阈值先取观测值：建议 2000 包/秒/人（DNF 移动包约 20–30 包/秒，够用且不至于误伤）。

**改动量**：小（约 30 行）。
**建议**：**跟**（先只统计、观察一周再限流——线上没有该指标，先加计数最安全）。

---

### M4 【中】握手声明的 opcode 空间 `1748/1812` ≠ 100 版契约 `1931/2120`

**现象**
- 我们 hello：`LoginPackets.cs:21-24` 写 `30004 = CmdPacketType.END = 0x06D4 = 1748`、`30005 = NotiPacketType.END = 0x0714 = 1812`（`PacketTypes.cs:3575` / `:1821` `END = 0x0714 // 1812`）。
- 上游把这个字段当**契约指纹**，不符就拒绝一切后续改写：
```csharp
// <U>NativeWire.cs:119-120
if (material?.Length != 334 || commands != 1931 || notifications != 2120)
    throw new InvalidDataException("Unverified 100-version wire contract");
```
  其自测 fixture 也按 `1931/2120` 构造（`<U>NetworkTests.cs:92`）。
- 后果一（对我们的桥）：若用上游那套转发器，我们的 hello 会被判"未验证"→ 直通（`TcpGameForwarder.cs:139`），端点表不会被改写成 loopback。我们架构下无影响（服务端直接下发 15200-15263）。
- 后果二（对功能面）：我们的枚举比客户端少 **183 个 CMD / 308 个 NOTI** 尾部 opcode。现在能跑，说明这些 opcode 尚未被用到；一旦要接 100 版新系统（团本/拍卖/新 UI），我们连名字和解析都没有。

**要不要改这两个数字**
- **不要盲改**。这两个值是**客户端侧枚举表的长度**，我们写小一点客户端目前接受（线上正常）；改成 1931/2120 若客户端按此值做边界检查/数组分配，可能出现越界或未知 opcode 走空分支。
- **建议做法**：抓一次真实握手（把 `LoginPackets.ChannelInfo` 的产物与客户端实际期望对比），确认客户端是否读取该字段；确认不读 → 保持现状，仅在注释里标明"与 100 版契约差 183/308"，并把 `PacketTypes.cs` 的 END 与实际使用上限分开记录。

**我们改哪里（若最终决定对齐）**：`Network\Builders\LoginPackets.cs:21-24` 两个 `Write7BitEncodedInt` 的取值，改为常量 `NativeCommandCount = 1931` / `NativeNotificationCount = 2120`（新常量，不动 `PacketTypes.END`，避免影响枚举遍历）。
**改动量**：小（2 行）／**风险**：中（需实测）。
**建议**：**观察 + 先实测**，不盲改。

---

### M5 【中】四组额外分组密码（`opcode%14 ∈ {6,9,11,13}`）我们一处都没有

**现象 / 上游模型**
```csharp
// <U>NativeWire.cs:40
extra = new() {
  [6]  = new KasumiCipher(material.AsSpan(150,16)),
  [9]  = new AnubisCipher(material.AsSpan(238,16)),
  [11] = new KhazadCipher(material.AsSpan(262,16)),
  [13] = new Multi2Cipher (material.AsSpan(294,40)),
};
// <U>NativeWire.cs:59
// N13 uses Multi2; N14 uses the native 16-byte block cipher.
```
- 四套实现是对着 LibTomCrypt 1.18.2 抄的（`third_party/libtomcrypt/{kasumi,anubis,khazad,multi2}.c`），`ExtraCiphers.cs:20` 还有块对齐断言 —— **不像猜的**。
- 我们的现状：全树 grep `Client100GameCipherContext|Kasumi|Anubis|Khazad|Multi2|CipherTables` 只命中 `BuildProtected` 相关 5 处（`GameFrame.cs:50`、`GameConnectionSender.cs:393`、`SelfTests\GameSenderBudgetTests.cs:216-218`），**没有任何分组密码实现**；334B material 是固定兼容数据，我们自己的注释也写"此兼容数据不用于账号身份或传输保密"（`LoginPackets.cs:9`）。
- 风险两面：若客户端对 `opcode%14∈{6,9,11,13}` 真解密，则我们的 `NOTI 11`（组队端点表）、`opcode 13`（金币/背包行）、`27`、`39` 等下行帧都会被解成乱码；若不解密，说明该分组规则只在 100 版专用通道（10011/27122/27127）生效。

**怎么实测（不改代码、不发包也能做一半）**
1. 用上游 `NativeWire.Decode` 对我们录到的一段真实下行 `opcode 11` 帧做解密，看首字节是否正好是行数 `n`（合法端点表）。解出来是合法行 → 说明客户端也按密文；解出来是乱码 → 说明客户端不按密文（那么我们现在的明文是对的）。
2. 客户端侧观察：组队面板/战场状态是否正常（现在是正常的，这是"我们明文正确"的**弱证据**）。
3. 若确认需要：在 `GameConnectionSender.cs:393` 出口按 opcode 分组加密码，并移植 `CipherTables.generated.cs`（66KB 表）+ 四套算法。

**我们改哪里**：暂不改。若确认生效 → `Network\Core\GameConnectionSender.cs:393`（发送出口）+ 新增 `Network\Protocol\ExtraCiphers.cs`。
**改动量**：大（4 套密码 + 66KB 表 + 与 material 派生的键序对齐）。
**建议**：**观察（先做第 1 步证伪）**，不要凭上游注释就动发送路径。

---

### M6 【低】端点表行的 MTU / NAT 字段没有白名单

**现象**：`PartyRelayService.cs:187`（`EnsureMemberLocked(state, row.Actor, endpoint.Port)`）记下客户端自报端口，`Rewrite` 原样写回 `Mtu`/`Nat`；客户端可以上报任意 MTU。上游对同一字段有白名单（`<U>PartyTransport.cs:226`、`<U>TownMirror.cs:409`）。
**我们改哪里**：`PartyRelayService.cs:189-192` 行的改写处，对 `Mtu` 做 `512/1024/1280/1472` 归一（非法值取 512），`Nat` 限 0/1。
**改动量**：小（5 行）。**建议**：跟（顺手，防畸形行被队友解析成非法）。

---

## 5. 不需要跟的（附理由）

| 项 | 上游实现 | 为什么不跟 |
|---|---|---|
| `PartyUdpRegistration` 的 `DNF-P2P1` HMAC 注册包 | `<U>PartyUdpRegistration.cs:8-27` | 该控制包是**上游自己写的客户端桥**（`client-network/Program.cs`）发出来的；我们的客户端是成品 `95JP.dll`，不会发这个包。要求注册 = 直接连不上。防注入我们用另一层等价控制：只信 TCP 准入的 IP（`PartyRelayService.cs:517` `SourceCanBelongTo`） |
| loopback UDP 桥 + NAT 探测（12311/12312） | `<U>UdpLoopbackBridge.cs`、`<U>ChannelUdpHello.cs` | 上游这套是为了**绕过**原客户端把 UDP 发到 `127.0.0.x` 的行为；我们服务端直接在 `NOTI 11` 里下发真实中转端点（`PartyRelayService.cs:189-192`），架构上不需要反射桥 |
| 10011 / 27122 / 27127 已认证通道 + TLS ALPN 固定哈希 | `<U>AuthenticatedChannel11Network.cs`、`<U>NativePilotNetwork.cs`、`<U>LauncherChannelTls.cs` | 我们只用 15100/15101/15106 三入口（`s5a9.service:12`），团本走同一条游戏连接 + 自有 `NativeFrame`（13 字节头，`NativeFrame.cs:13`）。这是**两套不同的接入架构**，跟了等于重做客户端 |
| `NativeWire` 的 16 字节头 / `NativeBackendSender` 序号重映射 | `<U>NativeWire.cs:73`、`<U>NativeBackendSender.cs:20-53` | 那套是"服务端在中间转发两个官方端点、自己还要发号"的场景；我们自己就是服务端，序号由 `GameConnectionSender.cs:393` 统一发，不存在"组队命令消耗序号"的问题 |
| PostgreSQL `statement_timeout`/`lock_timeout` | `<U>NativeGoldTradeStore.cs:203-204` 等 | 我们是内嵌 SQLite，锁竞争由 `SqliteBusyRetry.cs:13`（25/50/100/200ms × 5 次 + 抖动）与 `GameProtocolHandler.cs:469-493`（忙锁丢包不关连接）兜底 |
| 拍卖"意图哈希"重放保护 | `<U>NativeAuctionBuy.cs:15`、`<U>NativeAuctionEscrow.cs:234` | 我们已有同强度但不同形式的保护：状态条件更新 `state=0→3`（`AuctionService.cs:105`）、`delivery_key` 唯一键（`AuctionService.cs:634`）、`RequestSerial` 身份（`ClientRequestSequence.cs:9-19`）。重复造一层收益低于维护成本 |
| 资产交接冻结（`NativeAssetHandoff`） | `<U>NativeAssetHandoff.cs:246-348` | 上游是在"官方服务端仍在跑、中间插一层镜像"的前提下防背包复制；我们的会话在换场景时重建（`GameProtocolHandler.cs:503-514` 拆代次），没有那个并发窗口 |
| `TownMirror` pending 30s 清理、GM 热载白名单 | `<U>TownMirror.cs:464`、`<U>ShadowGateway.cs:249` | 我们无热载（`ServerOptions` 启动即定），pending 池也不存在同构实现。若将来加，再回来看 |
| `SharedDungeon*` / `Raids/*` 的代次校验与结算幂等 | `<U>SharedDungeonWorld.cs:40-153` 等 | **机制我们已有等价物**（`FiendwarResidentEncounter` 代次、`GameSession.RaidPlayResult.cs:27/49` 冻结回执、`AntonRaidEventLedger`）。属于"同一个问题的两种写法"，不搬代码 |
| `third_party/libtomcrypt` 四套密码源码 | `<U>third_party/libtomcrypt/` | 只有在 M5 证伪失败（确认必须加密）时才需要；现在搬进来只是死代码 |
| `Adventure/`（55 文件） | — | 单机冒险/剧情，与联机无关 |
| 所有 `*.Tests.cs` / 自测开关（`--party-disconnect-self-test` 等） | — | 测试脚手架。但**测试里断言的行为**已被本文当作"上游认为正确的语义"引用（如 F16/F18/F19/F20/F24） |

---

## 6. 结论

**一句话**：作者修的这批联机 BUG 我们**大部分不缺**——协议帧格式（16 字节头 + CRC-32 `0x4DB89129`）、端点表 22 字节行、事务幂等/重放保护、代次校验、结算冻结回执，我们都有等价或更强的实现；真正缺的是**组队 UDP 中转的三处运营级细节**：源端口变更不立即重学（M1，后果是队员卡 60 秒甚至永久）、端口池耗尽抢占活跃队伍（M2，后果是整队突然互相看不见）、中转无速率上限（M3）。

**建议**：M1 / M2 / M3 / M6 立刻跟（合计约 100 行改动，不改协议、不动客户端）；M4 先抓包实测再决定要不要动那两个数字；M5 先做"用上游 `NativeWire.Decode` 解我们真实下行帧"的证伪实验，在结论出来之前**不要碰发送路径**。

其余的（HMAC 注册包、loopback 反射桥、100 版已认证通道、TLS ALPN、PG 超时、意图哈希、资产交接冻结、密码表）都属于**架构不同**或**我们已有等价实现**，不跟。
