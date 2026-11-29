# 21 — “疑似反盗版家中凭空刷怪”根因复盘、同步加固与剩余非确定性源评估（2026-11-29）

> **对应版本基线**：`v0.2.14` 增量加固（构建 0 警告 0 错误，`GameBridge 0 missing (verified=264)`，`Classes OK=148, failed-tolerant=0`）
> **分析样本**：
> - `logs/家中凭空刷怪疑似触发反盗版.log`（客机 `Abuding` 视角，`2560×1440`，第 7 局运行 73 分钟至 Day 46.9）
> - `logs/家中凭空刷怪疑似触发反盗版2.log`（房主 `Lenovo` 视角，`1920×1080`，与客机 `xing12345` 运行 116 分钟至 Day 49.3）
> - 注：两份日志来自两场独立对局，均完整复现同一同步故障链。

---

## 1. 事故鉴定：为什么不是原版反盗版，而是模组同步 Bug

### 1.1 排除原版反盗版机制
反编译 `TheyAreBillions.exe` 确认：原版反盗版/DRM 由 `ZXSystemGameLevel.OnStartUpdate()` 调用的 Eazfuscator VM 方法 `#=zEvCDLszmdftyC_FSrA==(0, 0, null)`、`CommandCenter` 的 6 个静态 VM 方法及 `ZXSteamManager` 触发，表现为无差别随机感染基地民居（房主/单人同样中招）；`AddComponent<CInfected>` 仅有旧塔地图生成、僵尸攻击、读档/编辑器与地图脚本 4 处常规调用。

两组日志从四方面证伪反盗版：
1. 均为正版 Steam 安装路径与合法 AppID `644930` Steam Lobby 联机，`.zxcheck` 校验全过；
2. 日志 1 第 2 局（23 分钟 / Day 15）与日志 2 前 27 分钟（Tick `0 → 24720`）均零异常；
3. **最致命反证**：日志 2（房主视角）中三次基地爆发（`Aggro 17 vs 187`、`19 vs 180`、`168 vs 346`）**全部只发生在客机端，房主基地安然无恙**，且第 2、3 次精确紧跟在 `ID COUNTER DRIFT` 与 `AsyncPosAlign` 超远距离僵尸瞬移（`55 ~ 137` 格）之后数秒内引爆；
4. `EntityUpdateBehaviourRandomPatch` 补丁 `OnStartUpdate` 不触碰 `#=qDfSFIK...` 的 `StackTrace.GetFrame(3)` 检查。（次要留意：`install_mod.ps1` / `package_release.ps1` 随包写入 `steam_appid.txt` 本次未触发异常，但正版 Steam 启动实际不需要它，仅本地双开需要。）

### 1.2 模组完整故障链
在确定性沙盒下，每个实体创建消耗 2 个 `DXGuid`。一旦因局部战斗/尸巢刷怪微差产生 `ID COUNTER DRIFT`（尤其 `delta < 0`，客机 ID 领先房主），同一实体 `Id` 在双端指向不同类型实体（典型：房主基地内新建筑 ID = `H`，客机几十上百格外野外僵尸 ID = `H`），随后 `CoopSessionManager.cs` 四处缺陷叠加引爆：

1. **`AsyncPosAlign` 跨类型错配**：`hostSamples` 包含静态建筑，但 v2 线格式未传 `IsDynamic/IsStructure/IsZombie`；`hostSpawnTeamMap` 仅含动态实体，导致跨阵营冲突拦截绕过；客机循环仅查自身 `!cs.IsDynamic` 而未查房主侧是否为建筑，把房主家中建筑坐标算成了客机野外僵尸的目标位移（还顺带把建筑血量赋给僵尸）。
2. **僵尸豁免位移上限 + 绕过基地安全圈 + 强制显形**：客机采集与执行层均豁免了僵尸的 `MaxAsyncNudgeCells`（`8.0f`）上限，`emergencyPosOverride` 强行开启位置修正；`PlayerDefenseCoarseGrid` 原本只在 `dist <= 8.0f` 生效（且存在 `curPos` 在危险掩码外返回 `false` 导致放行拉入防御圈的边界漏洞）；超过 8 格还调用 `RefreshEntityFogVisibility(e)` 强行显形，导致野外僵尸直接空降进封闭基地并立刻啃咬周边民居。
3. **`AsyncStructAlign` 同帧误删客机建筑 + `AsyncSpawnAlign` 无基地安全守卫**：房主建筑 ID `H` 被客机僵尸占坑（`built=0`），客机同名建筑 ID `H + Δ` 不在 `hostIds`（`destroyed=1`），形成同帧“建筑凭空消失 + 僵尸空降到该建筑位置”（日志 1 Tick `87480` 实录 `built=0 destroyed=1` + `MaxDelta=81.34 (ZombieWorkerB)` 且 `MissingOnHost=0 MissingOnClient=0`）；同时 `AsyncSpawnAlign` 补生僵尸未做 18 格基地安全检查，也会在战斗分叉时把僵尸直接刷在基地内。
4. **多阵营经济检测盲区**：`StateHasher` 校验 `Gold..Oil` 与 `ReservationChecksum` 前切到 P1 上下文，导致仅 P2 民居被咬时 `Econ=False`，拖延自动重同步。

---

## 2. 已落地的全部修复清单

### 2.1 “家中凭空刷怪/误删建筑”同步安全修复
1. **`PosDriftSync` v3 实体类型线格式与跨类型 ID 碰撞拦截**（`Sync/CoopSessionManager.cs`）：
   - 紧凑协议升级至 v3（兼容 v2），零额外字节复用 `eFlags` bit 6..7 携带 4 类实体类型（`OtherStatic`/`Structure`/`DynamicNonZombie`/`DynamicZombie`），`DriftBaselineEntry` 同步保存 `Kind`。
   - 客机严格校验 `IsDynamic/IsStructure/IsZombie` 一致性，并对间距超过 `MaxIdCollisionDistCells`（`24.0f` 格）的同类型动态实体标记疑似 ID 偏移；命中任一条件跳过位置、血量、战斗目标对齐；主线程 `LifeFixes` 扩展为 4 类强过滤。
2. **封死基地内空降僵尸（`AsyncPosAlign` + `AsyncSpawnAlign` 双重守卫）**（`Sync/CoopSessionManager.cs`）：
   - 僵尸位置对齐增设野外硬上限 `MaxAsyncZombieSnapCells = 16.0f`；目标落点位于玩家 18 格防御圈（`PlayerDefenseCoarseGrid.MaxSafeRadiusSq`）内时严格封顶 `<= 8.0f`，并修复 `curPos` 在危险掩码外时误放行的边界漏洞（从圈外拉入圈内或拉得更近均无条件拦截并优先保留远距位置）。
   - `AsyncSpawnAlign` 同样接入 `PlayerDefenseCoarseGrid`，禁止在玩家 18 格防御圈内动态补生非玩家/僵尸实体（`TeamRaw != 0`）。
3. **`AsyncStructAlign` 防误删与全阵营主基地保护**（`Sync/CoopSessionManager.cs`、`Core/GameBridge.cs`）：
   - 主机检测到 `ID COUNTER DRIFT` 时停止下发 `StructMeta` / `SpawnMeta`。
   - 客机 `AsyncStructAlign` 增加同格中心距 `<= 0.5` 格（`0.25f` 平方，不误伤 `1.0` 格相邻木墙）空间校验，发现同格异 ID 立即熔断整批结构/刷怪/击杀补丁；`DestroySyncedExtraStructure` 增加 `TypeCommandCenter` 守卫防止多阵营客机 CC 被删。
4. **多阵营全员经济校验与 ID 碰撞快速熔断**（`Determinism/StateHasher.cs`、`Sync/FactionContextManager.cs`、`Sync/CoopSessionManager.cs`）：
   - `ComputeEconomyHash()` 补齐全阵营 `Food/Workers/Energy/Prod` 预留项并异或并入 `ReservationChecksum`，让 P2/P3 经济分叉立刻报 `Econ=True`。
   - `PosDriftStatsReport` 回传 `IdCol`；连续 2 次跨类型/大位移 ID 碰撞或连续 8 次持续 `ID COUNTER DRIFT` 触发干净 `Auto-resync`。

### 2.2 已落地的全部确定性修复（L1~L5 + H3 + M1 + M3 + M4）
| 编号 | 修复内容 | 代码位置 |
| :---: | :--- | :--- |
| **L1 (原 H1)** | `ApplyDeterministicLevelBaseline()` 读档后（`SortEntitiesById` 之前）统一执行 `NormalizeGarrisonedUnits()`：按塔 `Entity.ID` 升序遍历所有 `CUnitsHolder`，为驻防单位强制置 `PhysicsDisabled = true`、`DeleteBodySafe()`、关闭 `CSelectable`、重调 `#=z$u_Vq_TD1u1$HY7FEWzXbL0=()` 重算 1~4 人精确槽位并同步 `LastPosition`；零读档队列死锁风险，根治重同步 0-tick 狙击手 `0.3536` 槽位偏移与 `0.9346` 物理弹飞。 | `Determinism/LockstepClock.cs`、`Core/ObfuscatedSymbols.cs` |
| **L2 (原 H4)** | `UpdatePhysics_Enter` 增加 `_asyncTickInFlight && Thread == MainThreadId` 直接 `return false` 守卫，彻底消除主线程 `DXGame.SetCamera()` 抢夺 `DedicatedSimWorker` 的 `AllowPhysicsThisFrame` 竞态。 | `Determinism/LockstepClock.cs` |
| **L3 (原 H5)** | `GameBridge.SortEntitiesById()` 同步按所属 `Entity.ID` + 组件索引重建 `DXGame._ComponentsPerType`（全新 `HashSet<DXComponent>`），消除恶魔村 `CInfectionNest` 与波次刷怪器 `CUnitGenerator` 迭代顺序差异引发的 `DXGuid` 互换。 | `Core/GameBridge.cs` |
| **L4 (原 H2)** | 多阵营模式下为 `ZXLevelState.#=z1IJD3jdQHb0_U6q0SvO_li0=`（五资源爆仓掉落 `PickableItem`）与 `ZXEntity.#=zHioNf2xvLKIpURojtg==`（建筑放置路径连通校验）增加 `MultiFactionCurrentCcScopeHelper` 临时切至当前记账/操作玩家 `CommandCenter` 并在 `Finalizer` 还原。 | `Patches/FactionEconomyAndWonderPatches.cs`、`Core/ObfuscatedSymbols.cs` |
| **L5 (原 H6)** | `ScopedEntityAndComponentRngPatch` 纳入 `ZXEntity.#=z_IXLMWUM6hFWp6KjLg==`（建筑感染刷怪），`PostMethodInvokeContextPatch` 捕获调用方带序号盐值的实体 `RngScope`（`RngDomainTag.PostCallback`）并透传至异步延后队列与同步立即队列，隔离建筑感染回调与火车烟雾，不再污染共享 `_syncedSceneRandom`。 | `Determinism/LockstepClock.cs`、`Core/ObfuscatedSymbols.cs` |
| **H3** | 绕过包含 Eazfuscator 异常块的 `ZXCommand.#=zEJihvZ1Lcs9a`，直接在无异常块的下游伤害结算 `ZXCommand.#=zySWFpQVBW8aiJpKOR5RMuUQ=` 加 `ScopedCommandDamageRngPatch`（`RngDomainTag.CommandDamage`，键 `(executor.ID, target.ID)`），使 `BurnFactor` 起火随机判定完全免疫视野门控 `VisibleCells` VFX 实参抽样偏移。 | `Determinism/LockstepClock.cs`、`Core/ObfuscatedSymbols.cs` |
| **M4** | **索敌目标排序决胜键与网格同格 `ID` 排序**：① 反编译证实 `CEntityWatcher.#=zeRH0JCyR0JcPKUO3SQ==` 无异常块且仅对玩家部队/塔的 `CanAvoidOverkill`、`Strongest`、`Weakest` 分支触发 `Sort`（原版分配闭包与双层委托），新增 `CEntityWatcherDeterministicSortPatch` 将两处 `List<DXEntity>.Sort(Comparison<DXEntity>)` 替换为零分配 `[ThreadStatic]` `IComparer<DXEntity>`（内联 `DynamicMethod` 读 `Power`/`Life`，平局按 `a.ID.CompareTo(b.ID)` 决胜）；② `GameBridge.SortEntitiesById()` 补齐读档期对 `DXWorldGrid._EntitiesAtCell` 多实体格子的确定性排序。 | `Determinism/FogAndWatcherSyncPatch.cs`、`Core/GameBridge.cs` |
| **M1** | **物理位置/速度分离量化（消除 `m ≡ 6 (mod 12)` 中点共振）+ `SessionStart` 刻度同步 + 僵尸中点抵消器**：① 二进制核查 `DXPhysicsNative.dll`（VS2017 静态 UCRT + Chipmunk 7.x）确认跨 Intel/AMD 1-ULP 源头为 `__isa_available` 超越函数分派（`cpfpow`），而原默认将速度按 `1/256` 量化会在 $m \equiv 6 \pmod{12}$ 时使 $x + \frac{m}{256}\cdot\frac{1}{12}$ 步步精准命中 `0.5` 舍入中点引发雪崩；现解耦 `TABCOOP_PHYSICS_QUANT`（默认升至 `1024`，即 `1/1024` 格，截断 32 ULP 求解器尾差同时将跳变幅度缩至 1/4）与 `TABCOOP_PHYSICS_VEL_QUANT`（默认 `0` 关闭粗糙速度量化），并随 `SessionStart` 自动同步双端量化刻度；② `ZombieMidpointCanceller`（`0x37` 不可靠通道 `<= 1050B`）同步适配分离刻度、拓宽位置保护带至 `±0.04`（覆盖 416×416 全图 `±1.3..5` ULP）并修正晚到纯位置翻边包的网格对齐写回。 | `Determinism/LockstepClock.cs`、`Determinism/ZombieMidpointCanceller.cs`、`Testing/TestHarnessConfig.cs`、`Sync/CoopSessionManager.cs` |
| **M3** | **残局 `< 100` 卡死僵尸多阵营确定性自毁**：扩展 `ZombieOnUpdateFogPatch`，一方面将原版 `Zombie.OnUpdate` 第 133 行单基地 `FindPath` 替换为多阵营全存活 `CommandCenter` 可达检查，另一方面通过 `((IAIterationInt + HashCode) % 3600) == 0` 极速短路的 `Postfix` 补齐因本机相机视口 `VisibleCells` 提前 `return` 或流亡模式默认 CC 为空而漏检的 `10,000` 伤害自毁判定。 | `Determinism/FogAndWatcherSyncPatch.cs`、`Core/ObfuscatedSymbols.cs`、`Core/GameBridge.cs` |

---

## 3. 经二进制与反编译复核确认关闭的项（无需改动）

经对 `TheyAreBillions.exe`、`DXVision.dll` 与 `DXPhysicsNative.dll` 的进一步反编译与二进制校验，原先评估列表中剩余 2 项确认无需且不应修改：

### 3.1 [M2] 原生 Chipmunk2D `cpSpace->bodies` / `cpBBTree` 内部顺序（明确放弃）
- **机制核查**：`DXPhysicsNative.dll` 内置 Chipmunk 7.x，`cpSpaceStep` 宽相与 `cachedArbiters` 哈希表使用原生刚体指针虚拟地址对 `CP_HASH_PAIR((size_t)a, (size_t)b)` 计算哈希桶。受 ASLR 与两进程堆分配历史影响，跨进程/跨机原生 `cpBody*` 地址天然不同，即便冒 `AccessViolationException` 风险用裸指针重排 `cpSpace->dynamicBodies` 数组，也无法令密集挤压下的 Arbiter 迭代顺序位级一致。
- **结论**：依靠现有 `NormalizeGarrisonedUnits`、`SortEntitiesById`（含 `_EntitiesAtCell` 排序）、物理循环 1 顺序化及 `1/1024` 位置量化已实现同机回放与 `Chaos` 压测全程 `0` 漂移 `MATCH`，永久不触碰原生 `cpSpace` 内部结构。

### 3.2 [M5] `ZXMapDrawer` 画质（`GrassQuality`）相关载入期随机抽样（确认免疫）
- **机制核查**：反编译 `ZXMapDrawer.#=z0Pkwp_k=` 与 `ZXMapThemeFA.#=zWfBXJCoZNfux` 确认，`GrassQuality` 生成的草丛（裸 `DXEntity`）与森林树顶飞鸟（纯场景 `DXObject`）均不参与逻辑状态；唯一下游共用 `Random` 的 `LayerZombies` 刷怪分支受 `CurrentGeneratedLevel == null` 门控（生存模式不执行），且本模组采用“房主单端生成导出 `.zxsav` → 双端对称执行 `ApplyDeterministicLevelBaseline` 重锚种子与 `_syncedEntityIdCounter`”架构，已完全吸收高/低画质间的实体 ID 差额与载入期 RNG 抽样差异。
- **结论**：无需修改地图渲染器，保持原版画质表现。

---

## 4. 回归门禁实测结果（2026-11-29）
- **编译与启动自检**：`Release` 0 警告 0 错误；`GameBridge 0 missing (verified=264)`；Harmony `Classes OK=148, failed-tolerant=0`（`CEntityWatcher` 排序替换 `2/2`、`Zombie.OnUpdate` 替换 `fog=1, path=1`）。
- **双进程确定性回放**：`1_Backup.zxsav`（120 ticks，同格排序 `348` 格，`common=2053`）与 `6666_Backup.zxsav`（180 ticks，同格排序 `1948` 格）均 `identical`（`moved(>0.01)=0, maxDx=0, maxDy=0`）。
- **Chaos 双开压测（`physQuant=1024/0` 自动同步）**：
  - `1_Backup.zxsav` 45s（`latency=120;jitter=30;loss=0.02;disconnect=4000-5000;seed=42`）：`Tick 31904 → 32804` 全程 `StateChecksum MATCH`、0 漂移、0 重载、0 报错；
  - `6666_Backup.zxsav` 30s（`48,843` 总实体 / `11,068` 活跃体，`latency=80;jitter=20;loss=0.01;seed=7`）：`Tick 144699 → 145380` 连续 12/12 `StateChecksum MATCH`、0 漂移、0 重载、0 报错（`watch=0.23~0.30ms`）。

### 4.1 VO 900% 终极尸潮激活 TPS 压测与 A/B 对照评估
使用多阵营 900% 难度基准档触发 `force_final_swarm` 持续推进约 `200 ticks`（`workers=4`），评估本文档全套改动对极限尸潮 TPS 的影响：
- **同机双开 2P Loopback 受控 A/B 对照（`bench_900_mf2p_sep`，`360×360`，`25.8k → 28.4k` 动态刚体 / `115k` 总实体，单台机器同时跑双实例）**：
  - **旧量化基线（`physQuant=256/256`）**：Host 均值 `7.19 TPS`（`MSPT = 136.4 ms`），Client 均值 `6.64 TPS`（`MSPT = 155.9 ms`）；`t=60/120/180` 均值 `physFor2` 为 Host `15.91 ms/p`、Client `16.55 ms/p`，`watch = 0.22 ms/t`，`coopTick = 0.88~0.98 ms/t`；`Tick 1/120/180` 全 `MATCH`。
  - **新默认配置（`physQuant=1024/0` + `M4` + `M3`）**：Host 均值 **`7.31 TPS`（`+1.7%`）** / `MSPT = 126.6 ms`（**`-7.2%`**），Client 均值 **`7.37 TPS`（`+11.0%`）** / `MSPT = 130.2 ms`（**`-16.5%` / `-25.7 ms`**）；`physFor2` 降至 Host **`13.75 ms/p`（`-13.6%`）**、Client **`13.48 ms/p`（`-18.5%`）**，`watch = 0.22 ms/t`（`0.00 ms` 增量），`coopTick = 0.90~1.00 ms/t`（`< 0.05 ms` 增量）；`Tick 1/120/180` 全 `MATCH`。
  - **提速机理**：终极尸潮下 99.8% 动态刚体处于运动态，关闭粗糙速度量化（`VelQuant = 0`）省去了每物理步约 `2.8` 万次原生速度回写与 `cpBodyActivate` 唤醒遍历，并减半了 `ZombieMidpointCanceller` 的轴向检测与客机环形缓冲字典写入。
- **单实例跨机等效负载实测（`physQuant=1024/0`，代表真实跨机联机每台电脑仅运行单实例）**：
  - **2P 终极尸潮（`bench_900_mf2p_sep`，`28.4k` 动态刚体 / `116.3k` 总实体）**：预热 `49 ms`（`flowMs = 20 ms`），稳态 **`7.2 ~ 9.6 TPS`（均值 `8.30 TPS`，`MSPT = 115.8 ms`）**；`t=120` 子项 `logic = 83.8 ms, phys = 65.6 ms, physFor1 = 19.14 ms/p, physFor2 = 13.13 ms/p, watch = 0.18 ms/t, path = 0.11 ms/t`（注：较早期 `v0.2.7` 文档 20 的 `physFor1` 差值源于 `v0.2.14` 为根治并发 `cpBodyActivate` 失步而顺序化物理循环 1，并非本次文档 21 改动引入）。
  - **3P 超大图终极尸潮（`bench_900_mf3p_sep`，`416×416`，`34.6k` 动态刚体 / `155.2k` 总实体）**：预热 `92 ms`（`flowMs = 32 ms`），非刷怪脉冲期 **`6.3 ~ 7.3 TPS`（`MSPT = 126.4 ~ 158.0 ms`）**，`t=120` 子项 `logic = 102.9 ms, phys = 76.4 ms, physFor1 = 22.29 ms/p, physFor2 = 15.17 ms/p, watch = 0.18 ms/t`。

---

## 5. 已验证确定性闭合的模块（无需重复排查）
- `DXBehaviour<BData>._GlobalRandom`（`ZXBehaviourRunRngScopePatch` 按实体 ID + Tick 无状态 SplitMix64 隔离）
- `CSprite._AnimationProgress`（`CMovableSpriteProgressSyncPatch`）
- `RenderVisualInterpolationPatch` 视觉插值与 `GameTime` 隔离回滚
- `FogAndWatcherSyncPatch`（`CMapWatcher.OnSceneAdded`、`ZXBehaviour` 视野门控、`Zombie.OnUpdate` 迷雾激活）
- `ActiveUpdateEntityManager`、`Physics1uGrid`、`ZombieWatcherCoarseGrid`、`PrecomputedPerceptionManager`、`NativePhysicsDirectAccessor` 合并物理回读
- `CoopSessionManager.OnFrameTick` 与 `DedicatedSimWorker` 帧首/帧末排空顺序
