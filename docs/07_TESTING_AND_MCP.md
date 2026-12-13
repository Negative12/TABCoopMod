# 07 — 自动化测试台、回放验证与 MCP 操作指南 (Testing & MCP Guide)

> **核心组件**:
> - L1 免开游戏离线单元测试套件：[`tests/TABCoopMod.Tests/`](../tests/TABCoopMod.Tests/)（`net472 / x64`，17 项契约/重置/协议/确定性内核测试，`~2s` 快速门禁）
> - 游戏内控制与截图服务：[`ControlServer.cs`](../src/TABCoopMod/Testing/ControlServer.cs)、[`ScreenshotService.cs`](../src/TABCoopMod/Testing/ScreenshotService.cs)、[`CameraProbe.cs`](../src/TABCoopMod/Testing/CameraProbe.cs)
> - 确定性回放、脚本驱动与配置：[`DeterministicReplayVerifier.cs`](../src/TABCoopMod/Testing/DeterministicReplayVerifier.cs)、[`ScriptedCommandDriver.cs`](../src/TABCoopMod/Testing/ScriptedCommandDriver.cs)、[`TestingLifecyclePatches.cs`](../src/TABCoopMod/Testing/TestingLifecyclePatches.cs)、[`TestHarnessConfig.cs`](../src/TABCoopMod/Testing/TestHarnessConfig.cs)
> - 独立 MCP 服务端：[`src/TABCoopMod.Mcp/`](../src/TABCoopMod.Mcp/)（`net10.0` stdio JSON-RPC，无第三方依赖）

---

## 0. L1 离线单元测试快速门禁（免启动游戏，~2s）

`tests/TABCoopMod.Tests/` 可在任意改动后 2 秒内完成无游戏进程的高信噪比静态与契约校验：

```powershell
dotnet test tests/TABCoopMod.Tests/TABCoopMod.Tests.csproj -c Release --nologo
```

涵盖 4 个测试模块（共 17 项测试）：
1. **`ReflectionAndHarmonyContractTests`**：校验 `ObfuscatedSymbols` 双运行时字段规模（`>= 350`）与映射切换（`>= 200`）、全量 Harmony 补丁类归属声明与反射绑定契约。
2. **`SessionStateResetAuditTests`**：审计 `CoopSessionManager.StopSession()` 与跨局切换重置状态洁净度，防止旧局状态污染新局。
3. **`ProtocolAndSequencerTests`**：覆盖 `NetCommand` 紧凑流/传统流往返序列化、`MultipathCmdSequencer` 多径去重重排序与 `ModLoaderSubModAuditor` 子模组字节码风险识别。
4. **`DeterminismAndSpatialKernelTests`**：覆盖因果 GUID 段分配、无状态 SplitMix64 RNG、32 位定点数与 `DeterministicAStarSolver` 确定性核。

---

## 1. MCP 控制通道架构与配置

```text
┌────────────────────┐   MCP (stdio, JSON-RPC)   ┌──────────────────────────┐
│ Antigravity /       │ ────────────────────────> │ TABCoopMod.Mcp (net10)   │
│ Claude Code         │ <──────────────────────── │  独立进程，stdio 服务端    │
└────────────────────┘                           └───────────┬──────────────┘
                                                              │ TCP 127.0.0.1:27901
                                                              │ 换行分隔 JSON
                                                              v
                                                 ┌──────────────────────────┐
                                                 │ TheyAreBillions.exe      │
                                                 │  ├ ControlServer (TCP)   │
                                                 │  ├ 主线程 StartFrame 队列 │
                                                 │  ├ CommandExecutor/NetCommand │
                                                 │  └ ScreenshotService(DXGame.CaptureScreen) │
                                                 └──────────────────────────┘
```

- **线程安全**：socket 线程仅负责收发，所有操作排队至渲染主线程 `DXGame.StartFrame` 执行，并通过 `CommandExecutor`/`NetCommand` 走与联机完全一致的无状态回放路径。
- **构建与部署**（一律显式使用 `pwsh -NoProfile -NonInteractive`）：
  ```powershell
  # 1) 构建并部署 Mod
  pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/install_mod.ps1

  # 2) 构建独立 MCP 服务端（注意：若 IDE 正占用 TABCoopMod.Mcp.dll，需先断开对应 MCP 进程再编译）
  pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/build_mcp_server.ps1
  ```
- **客户端配置位置**：
  - **Antigravity**：`.agents/plugins/tabcoop-mod/mcp_config.json`、`.agents/mcp_config.json` 及 `~/.gemini/config/mcp_config.json`
  - **Claude Code**：仓库根 [`.mcp.json`](../.mcp.json)

### 1.1 启动带控制通道的游戏

```powershell
# 自动读档进入关卡（推荐；运行生存档前先做好 Saves 目录外原名备份）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_game_with_control.ps1 `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\bench_900_archon2p.zxsav"

# 手动进游戏后再开控制通道
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_game_with_control.ps1 -NoAutoLoad

# 冒烟自检（不经过 MCP 层）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/control_smoke.ps1 -Port 27901
```

> 控制通道通过 `TABCOOP_CONTROL_PORT=27901` 开启，默认不触发回放验证器；关闭自动截图可传 `-AutoShotOff`（`TABCOOP_AUTO_SHOT=0`）。若不希望测试窗口占用物理主屏，加 `-VirtualDisplay` 即可自动迁移至 Parsec 虚拟扩展屏（详见 [`docs/31_VIRTUAL_DISPLAY_FOR_AUTOMATED_TESTS.md`](31_VIRTUAL_DISPLAY_FOR_AUTOMATED_TESTS.md) 与通用包装器 `scripts/run_on_virtual_display.ps1`）。

---

## 2. 17 个 MCP 工具清单

| **工具** | **说明** | **主要参数** |
| :--- | :--- | :--- |
| `game_state` | 当前 tick、暂停、资源、实体数、游戏模式/难度与对局日历（含只读 `colonyDay` / `colonyHour` / `survivalDaysToWin`） | — |
| `list_entities` | 列出实体（id/类型/坐标/HP/阵营/可移动） | `typeContains`, `onlyPlayer`, `movable`, `includeProjectiles`, `limit` |
| `move_units` | 群体移动 | `ids[]`, `x`, `y`, `shift?` |
| `place_building` | 放置建筑（走正常 `Build` 命令扣资源） | `buildingType`, `x`, `y`, `sizeW?`, `sizeH?`, `builderId?`, `isBonus?`, `instant?` |
| `train_unit` | 兵营/生产建筑训练单位 | `barracksId`, `unitType` |
| `cancel_current_order` | 取消当前命令/建造 | `ids[]` |
| `cancel_queued_order` | 取消生产队列槽位 | `ids[]`, `slot` |
| `set_paused` | 暂停/恢复 | `paused` |
| `set_game_speed` | 设置模拟倍速（0=暂停，1=正常，最高 20） | `speed` |
| `request_pause` | 同步暂停/恢复；恢复走 3 秒顶居中倒计时 | `paused` |
| `list_mayors` | 列出市长注册表（id/name/level） | `level?` |
| `mayor_select` | 按 `MayorId` 确定性应用市长 | `mayorId` |
| `issue_command` | 原始 `NetCommand` 逃生口 | `type`, `commandId`, `ids[]`, `targetEntityId`, `x`, `y`… |
| `screenshot` | 立即截图并返回 PNG 路径 | `tag?` |
| `get_camera` | 当前相机世界矩形与屏幕尺寸 | — |
| `set_camera` | 按世界坐标/实体移动并缩放相机（`ScenePointFromWorldPoint` + `SetCameraCenter`） | `x`, `y`, `w`, `h`, `zoom`, `entityId` |
| `reveal_map` | 开全图去黑雾并立即显形所有僵尸（仅影响渲染，不改模拟） | `enabled?` |

- **64 位实体 ID**：工具统一以字符串返回（避免 JS 精度丢失），传参字符串/数字均可。
- **截图目录**：默认写入工作区 `tabcoop_shots/`（由 `TABCOOP_SHOT_DIR` 指定，已 `.gitignore`），改动类工具会在延迟约 2 帧等待截图落盘后返回路径。

---

## 3. 自动化确定性回放与双端联机脚本

> [!CAUTION]
> **测试前强制备份生存存档（禁止裸跑原档）**：
> - 《They Are Billions》生存模式在战败或触发清理时（`ZXGame.#=zvpunKuk5xh_4xlTRbw==`）会调用 `File.Delete` **绕过回收站**连带删除 `<name>.zxsav`、`<name>_Backup.zxsav`、`<name>_Crash.zxsav` 及对应 `.zxcheck`，Steam Cloud 会随即执行 `Forget OK` 抹除云端副本（在开启 TRIM 的 SSD 上也极难恢复）。
> - 且 `.zxcheck` 校验与 `.zxsav` **原文件名绑定**，直接改名复制到 `Saves\` 内（如重命名为 `cooptest_*.zxsav`）会导致 `ReadSaveFile` 抛出 `NullReferenceException` 加载失败。
> - **规范做法**：在执行 `run_chaos_two_instance.ps1`、`run_game_with_control.ps1` 或任何可能推进局内时间/触发战败的测试前，**必须先将目标存档组（主档 + `_Backup` + `_Crash` + `.zxcheck`）以原文件名备份到 `Saves\` 目录外**（如 `D:\TAB_Saves_Backup\`），测试结束后或发现缺失时立即原名写回。

### 3.1 双进程确定性回放验证（Gate A）
```powershell
# 战役档 120 tick 验证
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_replay_verify.ps1 `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -Ticks 120

# 生存大档 180 tick 验证（可选 -ShotCam "cx,cy,w,h" 与 -RevealMap 采集可视化截图）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_replay_verify.ps1 `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\bench_900_archon2p.zxsav" -Ticks 180
```
- 辅助对比脚本：
  - [`scripts/compare_hashes.ps1`](../scripts/compare_hashes.ps1)：逐 tick 比对 `coop_replay_run1/2.timeline` 的 `hash/entities/pos/life/proj/prod/resv`。
  - [`scripts/compare_pos.ps1`](../scripts/compare_pos.ps1)：逐实体对比 `coop_pos_run1/2.txt`（支持排查首个坐标分叉）。
  - [`scripts/build_divergence_report.py`](../scripts/build_divergence_report.py)：若出现分叉，可结合 `tabcoop_shots/latest_replay_shots.json` 生成自包含 HTML 分叉可视化报告。

### 3.2 双实例 Loopback、Chaos、异构算力与专项自动化回归脚本
```powershell
# 洁净回环 65s 同步验证
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_chaos_two_instance.ps1 `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\bench_900_archon2p.zxsav" `
    -Chaos "" -TimeoutSeconds 90 -HoldSeconds 65

# 带延迟 / 抖动 / 丢包 / 断连的故障注入压测
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_chaos_two_instance.ps1 `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" `
    -Chaos "latency=120;jitter=30;loss=0.02;disconnect=4000-5000;seed=42" -TimeoutSeconds 90 -HoldSeconds 60

# 异构算力（H1~H4 + Chaos）与 900% 终极尸潮 A/B 性能对比压测
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_hetero_replay_audit.ps1
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_hetero_soak.ps1
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_swarm_opt_ab_bench.ps1
```

### 3.3 全自然长局高密指令压测与时序取证（Preset + Backup Economy + Natural Match）
> 完整方法论、2P 执政官实测时序数据与待修基线见 [`docs/28_FULL_NATURAL_MATCH_STRESS_AND_DRIFT_AUDIT.md`](28_FULL_NATURAL_MATCH_STRESS_AND_DRIFT_AUDIT.md)。

```powershell
# 运行 2P 执政官全自然对局压测（不主动催波，16x 持续并发注入建拆/训练/科技/修理/上塔等指令）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_sniper_full_match.ps1 `
    -Mode archon2p -SimSpeed 16 -MaxMinutes 55

# 预设狙击手场景基础联调与预检验
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/verify_sniper_archon2p_scenario.ps1
```
- **设计要点**：使用目录外备份的预设开局存档（如 `D:\TAB_Saves_Backup\coop_sniper_archon2p.*`），开局配置狙击手部队与仅作操作余量的非均衡备用经济池，全程严禁 `trigger_final_swarm`，待自然结算（`levelEnded=true`）后自动输出逐日/逐拍 `Reload & Resync Events`、`Drift Events`（含 `NonCancelQ` 与 `CancelQueuedOrder` 错误分列）及里程碑全景图至 `reports/full_match_<mode>_<timestamp>.md`；[`ControlServer.cs`](../src/TABCoopMod/Testing/ControlServer.cs) 的 `game_state` 已同步暴露 `colonyDay`、`colonyHour`、`survivalDaysToWin` 只读字段。

- 其他专项自动化回归脚本（`scripts/`）：
  - [`verify_lobby_flow.ps1`](../scripts/verify_lobby_flow.ps1)、[`verify_three_instance_coop.ps1`](../scripts/verify_three_instance_coop.ps1)、[`verify_new_survival_balance.ps1`](../scripts/verify_new_survival_balance.ps1)、[`verify_pause_place_building.ps1`](../scripts/verify_pause_place_building.ps1)、[`verify_pause_resume.ps1`](../scripts/verify_pause_resume.ps1)
  - [`verify_multifaction_m1.ps1`](../scripts/verify_multifaction_m1.ps1)、[`verify_multifaction_m2_m3.ps1`](../scripts/verify_multifaction_m2_m3.ps1)、[`verify_multifaction_m4.ps1`](../scripts/verify_multifaction_m4.ps1)、[`verify_multifaction_survival.ps1`](../scripts/verify_multifaction_survival.ps1)、[`verify_coop_tech_tree.ps1`](../scripts/verify_coop_tech_tree.ps1)、[`verify_tower_garrison.ps1`](../scripts/verify_tower_garrison.ps1)、[`verify_ally_alert_isolation.ps1`](../scripts/verify_ally_alert_isolation.ps1)
  - [`run_hetero_concurrent_ops.ps1`](../scripts/run_hetero_concurrent_ops.ps1)、[`generate_modloader_symbol_map.ps1`](../scripts/generate_modloader_symbol_map.ps1)
- 日志自动分离为 `<游戏目录>\TABCoopMod.host.log` 与 `TABCoopMod.client.log`（日常非 `TABCOOP_LOG_NAME` 启动会自动归档至 `TABCoopMod_Logs/`）。
- **核心环境开关（[`TestHarnessConfig.cs`](../src/TABCoopMod/Testing/TestHarnessConfig.cs)）**：
  - **确定性与步长**：`TABCOOP_PHYSICS_QUANT`（物理步末位置量化倒数步长，**默认 `1024`** 即 `1/1024` 格，`0` 关闭）、`TABCOOP_PHYSICS_VEL_QUANT`（速度量化，**默认 `0`** 关闭）、`TABCOOP_DISABLE_ASYNC_TICK=1`（强制纯同步单线程步进）、`TABCOOP_PARALLEL_WORKERS`（确定性多线程工人数量 `1..8`）、`TABCOOP_DET_SOLO=1`（单人模式开启完整确定性沙盒）。
  - **性能阶段与算法优化（Stage 4/5 & `M1~M6`）**：`TABCOOP_PERF_DIAG=1`（强制每 60 拍持续打印 `[Perf]`）、`TABCOOP_CC_INVULN=1`（主堡无敌供终波压测）、`TABCOOP_DISABLE_PERCEPTION=1`、`TABCOOP_DISABLE_ZOMBIE_DORMANCY=1`、`TABCOOP_DISABLE_BEHAVIOUR_LOD=1`、`TABCOOP_DISABLE_PHYS1_BYPASS=1`、`TABCOOP_ADAPTIVE_PHYS_ITER=0`、`TABCOOP_OPT_PRESET`（`default` / `all` / `metering` / `kinematic` / `off`）及各单项 `TABCOOP_OPT_PHYS1U_REJECT`、`TABCOOP_OPT_PHYS_BRIDGE_PAR`、`TABCOOP_OPT_FLAT_MARCH`、`TABCOOP_OPT_HUMAN_WATCH_PAR`、`TABCOOP_OPT_HUMAN_WATCH_PRECOMP`、`TABCOOP_OPT_WAVE_METERING`、`TABCOOP_OPT_ROAMER_STAGGER`、`TABCOOP_OPT_FAR_KINEMATIC`、`TABCOOP_WAVE_ACTIVE_CAP`、`TABCOOP_FAR_KIN_MIN_BODIES`。
  - **异构 CPU 与慢网故障仿真（`H1~H4`）**：`TABCOOP_HETERO_PHYS_ULP=1..16`、`TABCOOP_HETERO_MXCSR=ftz`、`TABCOOP_SIM_MIN_FRAME_MS`、`TABCOOP_SIM_EXTRA_TICK_MS`、`TABCOOP_SIM_JANK_SPIKE="150:3000"`、`TABCOOP_TIMEOUT_SCALE`、`TABCOOP_GRASS_QUALITY`。

---

## 4. 本机测试存档目录事实与常见用途

> 说明：以下列出当前本机 `Saves\` 目录核验存在的代表性测试存档（完整保存 16 组 `.zxsav` 文件）。**运行任何推进时间、战斗或联机脚本前，必须先将目标存档与同名 `.zxcheck` 备份到 `Saves\` 目录外！**

| 存档文件名 | 模式 / 定位 | 适用测试场景 |
| :--- | :--- | :--- |
| `1_Backup.zxsav` | **Campaign** | 快速确定性回放回归（`run_replay_verify` 120 tick）、暂停/建造/单位移动控制 |
| `1_Crash.zxsav` | **Survival** | 生存中前期战斗、独立相机与单位指令联调 |
| `6666_Backup.zxsav` | **Survival** | Bases 成形中后期大存档（~4.8w 实体）双进程 180 tick 与 Chaos 长稳回归 |
| `bench_900_archon2p.zxsav` | **Survival (900% Archon 2P)** | 2 人执政官 900% 预设多指标基准与全景生成 |
| `bench_900_mf2p_cls.zxsav` / `bench_900_mf2p_sep.zxsav` | **Survival (900% MF 2P)** | 2 人独立基地（近距/分居）及 900% 终极波压力基准 |
| `bench_900_mf3p_sep.zxsav` | **Survival (900% MF 3P)** | 3 人独立基地 900%（`416×416`，3w+ 动态刚体）极限尸潮压测 |
| `servivalm2.zxsav` | **Survival (512×512 高压大图)** | 多阵营高密野怪 Stage 5 休眠与 LOD 实测对比 |
| `coop_sniper_archon2p.zxsav` | **Survival (2P Archon 预设狙击手压测档)** | [`run_sniper_full_match.ps1`](../scripts/run_sniper_full_match.ps1) / [`verify_sniper_archon2p_scenario.ps1`](../scripts/verify_sniper_archon2p_scenario.ps1) 全自然长局高密指令压测与漂移取证（目录外原名备份于 `D:\TAB_Saves_Backup\`） |
| `Survival.zxsav` / `test.zxsav` | **Survival** | 早期探索及通用功能烟雾测试（极易受战败清档机制影响，测试前必备份） |

---

## 5. 常见排障与扩展动作说明

| 现象 / 需求 | 处理方式 |
| :--- | :--- |
| MCP 报 `control server unavailable` | 确认游戏已通过 `run_game_with_control.ps1` 启动且 `TABCOOP_CONTROL_PORT=27901` 未被占用。 |
| `levelLoaded=false` | 仍在主菜单或加载中；使用 `-SavePath` 自动读档并等待加载完成。 |
| 操作后画面无变化 | 存档处于暂停态（先 `set_paused{paused:false}`），或建造坐标/资源不合法被游戏拒绝。 |
| 协议细节（ControlServer） | 仅监听 `127.0.0.1` 换行 JSON，单请求 10s 超时（示例：`{"id":1,"tool":"game_state","args":{}}`）。 |
| 等候大厅端到端测试（[`verify_lobby_flow.ps1`](../scripts/verify_lobby_flow.ps1)） | 双开无 `TABCOOP_TEST`（控制端口 `27901`/`27902`），验证 `open_lobby`、`lobby_state`、`lobby_action`（`probe`/`host_loopback`/`join_loopback`/`toggle_ready`/`set_chaos`/`open_new_survival`/`close_top_modal`/`load_save`/`return_to_menu`）、动态随机种子滚动、读档同步与退回大厅全流程并保存截图。 |
| `ControlServer` 扩展内部动作（供 `.ps1` Regression Scripts 直接调用） | 除 MCP 对外暴露的 17 个标准工具外，[`ControlServer.cs`](../src/TABCoopMod/Testing/ControlServer.cs) 还内置 30+ 内部测试动作：包含 `open_lobby` / `lobby_action`（含 `test_select`）、`ui_select_entities`（按实体 ID 多选或清空选择）、`ui_hover` / `ui_right_click_entity`（基于 `DXGame.ProcessInputEvents` 虚设引擎鼠标悬停 `MouseEntity` 并通过真实 `DXGame.ProcessMouseDown` → `_OWorld` 管线触发 `OnSceneRightClick`，支持自动居中与跳过 `OEntityMeter` 悬浮血条重试，不抢占物理键鼠）、`faction_state` / `wonder_status` / `transfer_resource` / `wonder_contribute` / `wonder_withdraw` / `toggle_mf_panel`、`coop_tech_diag`、`swarm_opt_config`、`tower_garrison` / `tower_ungarrison` / `get_tower_slots`、`test_swarm_audit`、`test_grant_resources` / `test_spawn_units`、`disconnect_pause` / `disconnect_save_exit` / `disconnect_dismiss`、`set_resume_countdown` / `set_ally_alerts_muted`、`trigger_game_end` / `trigger_mayor_popup` / `bonus_slots` / `invoke_bonus_slot` / `start_survival_gen` / `capture_panorama` / `map_metrics` 等。 |
| 生存新局平衡与全景图测试 | [`verify_new_survival_balance.ps1`](../scripts/verify_new_survival_balance.ps1) 验证预设切换同步；[`generate_panorama_comparisons.ps1`](../scripts/generate_panorama_comparisons.ps1) 与 `generate_multifaction_panoramas.ps1` / `generate_m4_showcase_panoramas.ps1` 生成多模式全景指标报告至 `reports/`。 |
