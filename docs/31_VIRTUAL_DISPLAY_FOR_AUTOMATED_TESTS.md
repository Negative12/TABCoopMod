# 31. 自动化测试完全后台静默与虚拟显示器方案（Silent Background + Parsec VDD）

目的：让实机回放 / 双开 / 三开 / 基准压测 / MCP 控制测试在**完全不干扰用户物理主屏**的情况下运行——不闪黑窗、不抢输入焦点、不触发 Windows 显示拓扑重算（消除其他窗口 DPI 缩放/分辨率错乱）、不发声、不改写 `Configuration.txt`，同时保留完整的硬件 Direct3D9 渲染、`CaptureScreen()` 截图、真实 `SoundPlayer_Bass` 管线与**默认多端异构帧率/分辨率/宽高比/焦点状态**（避免多端同步测试被同构条件掩盖真实漂移）。

> **对应 Skill**：`.agents/skills/tab-virtual-display/` 与 `.claude/skills/tab-virtual-display/`（Agent 执行实机测试前应先按需加载 `tab-virtual-display` 与 `tab-build-and-test`）。

## 1. 为什么旧 Parsec VDD 方案仍会影响主屏与窗口缩放？（根因拆解）

早期仅依赖「Parsec VDD 热插拔扩展屏 + 启动后轮询挪窗」时，存在 3 个结构性干扰源：
1. **虚拟屏热插拔/改模式触发全局 `WM_DISPLAYCHANGE` 与 `WM_DPICHANGED`**：每轮测试启动 `vdd add`、切模式 `ChangeDisplaySettingsEx` 或结束后 `vdd remove`，都会迫使 Windows DWM/CCD 全局重算多屏拓扑；在主屏高分高缩放（如 `2880x1800@150%~200%` 或 `2560x1440@150%`）叠加 100% 缩放虚拟屏时，会导致主屏闪屏并引起 IDE/浏览器等其他窗口文字发虚、缩放错乱或尺寸突变。
2. **`ParsecDisplay.exe` 未带 `-silent`**：旧 `virtual_display.ps1` 直接拉起 `ParsecDisplay.exe`，会在主屏弹出 WPF 设置窗口。
3. **游戏启动首帧先画在主屏并抢焦点**：`DXPlatform_DirectX.InitWindow` 与 `DXForm.OnShown` 在 `move_game_window.ps1` 250ms 轮询抓到之前，就已经以全屏无边框（`2880x1800`）在主屏 `(0,0)` 显示并执行 `Focus()/Activate()/BringToFront()`，导致每次启停进程都在主屏闪一下并抢走键盘焦点。

## 2. 新默认方案：进程内真·完全后台静默模式（`SilentBackground`，零虚拟屏热插拔）

自 2026-12-14 起，**默认自动化后端升级为 Mod 进程内完全后台静默模式（`-Backend Silent` / `TABCOOP_SILENT_BG=1`）**，由 [`SilentBackgroundPatches.cs`](../src/TABCoopMod/Testing/SilentBackgroundPatches.cs) 与 [`TestHarnessConfig.cs`](../src/TABCoopMod/Testing/TestHarnessConfig.cs) 实现（**默认关闭，仅通过环境变量按需启用，对玩家正常游玩零影响**）：

- **彻底摆脱 Parsec VDD 热插拔**：完全不启动 `ParsecDisplay.exe`，不增删虚拟显示器，不调用 `ChangeDisplaySettingsEx` → **0 闪屏、0 `WM_DISPLAYCHANGE`、0 其他窗口 DPI/分辨率变化**。
- **窗口从未显示（`WS_VISIBLE = 0`）**：`Patch_DXPlatform_Run_SilentBackground` 在 `DXPlatform_DirectX.Run` 阶段仅创建底层隐藏 `HWND`（`ShowInTaskbar=false`、`WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`），永不调用 `Show()` / `ShowDialog()` / `Focus()` / `Activate()` / `BringToFront()` → **主屏零闪现、任务栏与 Alt-Tab 零残留、零抢焦点**。
- **默认多端异构帧率 / 分辨率 / 宽高比 / 焦点对称打破（`TABCOOP_BG_HETERO=1`）**：
  为避免“双开同 60 FPS + 同分辨率”掩盖类似 *渲染帧重建物理体按 FPS 漂移* 或 *`VisibleCells` 视口裁剪耦合* 等真实多端同步缺陷，包装器与回放/联机脚本默认按实例槽位（由 `TABCOOP_BG_SLOT` / `TABCOOP_ROLE` / `TABCOOP_REPLAY_RUN` / `TABCOOP_CONTROL_PORT` 自动推导）分配差异化配置：
  - **Slot 0（Host / P1 / Pass 1）**：`1600×900`（16:9）、`120 FPS`、`simFocused=True`（前台节奏，不触发 `extremeDriverBgCap`）
  - **Slot 1（Client / P2 / Pass 2）**：`1280×800`（16:10 异宽高比）、`30 FPS`（4:1 帧率差）、`simFocused=False`（后台失焦节奏，可触发 `BackgroundPump`）
  - **Slot 2（Client2 / P3）**：`1440×900`（16:10）、`48 FPS`、`simFocused=True`
  - 基准对比测试如需完全同构可传 `-UniformBg`（固定 `1280×720@60` 或显式 `-BgSize` / `-BgFps`）；也支持 `|` 分隔按槽位自定义（如 `-BgSize "1920x1080|1280x800"`、`-BgFps "144|25"`）。
- **真实 `SoundPlayer_Bass` 通道静音默认管线（`TABCOOP_BG_AUDIO=bass_muted`）**：
  默认保留原版真实 `SoundPlayer_Bass` + `DXSoundSystem` 全链路执行，仅在 `SetSoundVolume` / `PlaySound` / `PlayFullScreenVideo` 将通道音量钳制为 `0f`（不碰系统主音量、零 `DXRandom.Global` 消耗、零外放声音，且保持与玩家真机 100% 同构）；无声卡云环境可切 `TABCOOP_BG_AUDIO=null` 走零 RNG 的 `SilentNullSoundPlayer`，需要听声可切 `on` / `-AllowAudio`。
- **帧内虚拟光标与可选悬停扫描（`TABCOOP_BG_HOVER_SWEEP=1`）**：
  `Patch_DXPlatform_ReadInputState_SilentBackground` 彻底屏蔽真实物理键鼠读取，但在 `ReadInputState` 内部直接注入 `ControlServer.SyntheticMousePosition`（让帧内 hover 命中测试、`DXGUIObject` 悬停与 `OCellAreaCursor` 预览照常运行）；在 Chaos/联机压力测试中支持 `-HoverSweep`（默认在 `run_chaos_two_instance.ps1` 开启），在视野中央安全区缓慢游走虚拟光标以持续覆盖悬停预览路径，绝不移动用户真实鼠标。
- **`Configuration.txt` 零改动保护**：`Patch_DXGameConfiguration_UpdateScreenParameters_SilentBackground` 阻止将测试窗口参数回写进内存配置，确保用户磁盘上的 `Configuration.txt` 字节级不变。
- **完整硬件 Direct3D9 渲染与离屏截图**：隐藏 `HWND` 上照常创建硬件 D3D9 `Device`（`PresentationInterval.Immediate` 避免隐藏窗卡 VSync），`DXGame.CaptureScreen()` / `ScreenshotService` / 视频录制直接从 GPU `GetRenderTarget(0)` 读取像素，离屏截图与正常窗口像素完全一致。

### 环境变量一览（均默认关闭）

| 环境变量 | 默认值 | 说明 |
|---|---|---|
| `TABCOOP_SILENT_BG` | `0` | 设为 `1` 开启真·完全后台静默模式 |
| `TABCOOP_BG_HETERO` | 脚本默认 `1`（直启 `0`） | 设为 `1` 启用槽位异构 FPS/分辨率/宽高比/焦点配置（Slot 0/1/2） |
| `TABCOOP_BG_SLOT` | 自动推导 | 显式指定槽位 `0` / `1` / `2`（默认按 Role / ReplayRun / ControlPort 推导） |
| `TABCOOP_BG_SIZE` | `1280x720` 或异构表 | 离屏分辨率，支持单值（`1920x1080`）或按槽位 `\|` 分隔（`1920x1080\|1280x800`） |
| `TABCOOP_BG_FPS` | `60` 或异构表 | 主循环帧率上限（`0` = 不限帧），支持单值或按槽位 `\|` 分隔（`144\|25\|48`） |
| `TABCOOP_BG_FOCUS` | `auto` | 模拟 `DXGame.Focused`（`1`/`0`/`auto`，支持 `1\|0`；仅影响引擎内前台/后台泵逻辑，绝不激活 OS 窗口） |
| `TABCOOP_BG_AUDIO` | 静默下为 `bass_muted` | `bass_muted`（真实 BASS 通道静音）/ `null`（零硬件零 RNG 静音）/ `on`（正常发声） |
| `TABCOOP_BG_HOVER_SWEEP` | `0`（Chaos 默认 `1`） | 设为 `1` 在局内视野中央区缓慢游走虚拟光标，覆盖悬停/预览同步路径 |
| `TABCOOP_WINDOW_BOUNDS` | 空 | 仅可见窗口模式（如 `-Backend Vdd`）生效：`X,Y,W,H`，让游戏窗出生即落在目标显示器坐标，不先在主屏闪现 |
| `TABCOOP_NO_ACTIVATE` | 有 Bounds 时为 `1` | 抑制 `DXForm.OnShown` 中的 `Focus()/Activate()/BringToFront()` 并附加 `WS_EX_NOACTIVATE` |

## 3. 可复用工具与脚本

| 部分 | 位置 | 说明 |
|---|---|---|
| 进程内静默后台补丁 | [`src/TABCoopMod/Testing/SilentBackgroundPatches.cs`](../src/TABCoopMod/Testing/SilentBackgroundPatches.cs) | 隐藏 `HWND`、异构帧率/焦点循环、真实 BASS 通道静音、`SilentNullSoundPlayer`、悬停扫描与出生定位 |
| 通用测试包装器 | [`scripts/run_on_virtual_display.ps1`](../scripts/run_on_virtual_display.ps1) | **默认 `-Backend Silent`（启用异构配置 + `bass_muted`）**；支持 `-UniformBg`、`-HoverSweep`、`-BgAudio`；需要肉眼观看时可显式加 `-Backend Vdd` |
| 常用脚本直连开关 | `run_game_with_control.ps1` / `run_replay_verify.ps1` / `run_chaos_two_instance.ps1` | `-SilentBackground` / `-VirtualDisplay`（默认 `-DisplayBackend Silent`，可显式 `-DisplayBackend Vdd`） |
| Parsec VDD 驱动与控制器（按需可选） | `D:\Tools\ParsecVDisplay\bin\ParsecDisplay.exe`（v1.0.2，驱动 v0.45） | 仅在显式使用 `-Backend Vdd` 或 `virtual_display.ps1` 时调用；已修复启动传 `-silent` 防弹窗 |
| 虚拟屏生命周期与挪窗 | [`scripts/virtual_display.ps1`](../scripts/virtual_display.ps1)、[`scripts/move_game_window.ps1`](../scripts/move_game_window.ps1)、[`scripts/_resolve_paths.ps1`](../scripts/_resolve_paths.ps1) | 仅用于需要肉眼在扩展屏观察画面的 `-Backend Vdd` 场景（Per-Monitor DPI v2 + `TABCOOP_WINDOW_BOUNDS` 零闪现出生） |

## 4. 用法

### 4.1 推荐：一键完全后台静默跑任意现有测试脚本（默认 `-Backend Silent` + 异构同步）

```powershell
# 1) 跑 120t 双进程确定性回放（Pass 1 1600x900@120fps/Focused vs Pass 2 1280x800@30fps/Unfocused，真实静音 BASS）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_on_virtual_display.ps1 `
    -ScriptPath "scripts/run_replay_verify.ps1" `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -Ticks 120

# 2) 跑双开 Chaos 联机验证（异构 FPS/分辨率/焦点 + 虚拟悬停扫描 + 真实静音 BASS）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_on_virtual_display.ps1 `
    -HoverSweep -ScriptPath "scripts/run_chaos_two_instance.ps1" `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -HoldSeconds 30

# 3) 跑需要统一分辨率/不限帧的 A/B 性能基准（关闭异构）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_on_virtual_display.ps1 `
    -UniformBg -BgSize "1280x720" -BgFps "0" `
    -ScriptPath "scripts/run_swarm_opt_ab_bench.ps1" ...
```

### 4.2 MCP 长驻调试与直连开关

```powershell
# 后台完全静默启动游戏并开启 MCP ControlServer (27901)，照常支持 game_state / screenshot / 指令操作
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_game_with_control.ps1 `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -SilentBackground

# 或直接给回放 / Chaos 脚本传 -SilentBackground（或 -VirtualDisplay，默认走 Silent 后端）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_replay_verify.ps1 `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -Ticks 120 -SilentBackground
```

### 4.3 按需选用：可见虚拟扩展屏模式（`-Backend Vdd`）

仅当你需要用 Parsec 镜像/录屏工具**肉眼实时观察**游戏窗口，或专门测试真机键鼠前后台切换/显存渲染负载时才显式启用 `-Backend Vdd`（现已配合 `ParsecDisplay.exe -silent` + `TABCOOP_WINDOW_BOUNDS` + `TABCOOP_NO_ACTIVATE=1` 避免启动弹窗与主屏闪现）：

```powershell
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_on_virtual_display.ps1 `
    -Backend Vdd -WindowLayout TileHorizontal -CleanupAction Auto `
    -ScriptPath "scripts/run_chaos_two_instance.ps1" `
    -- -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -HoldSeconds 30
```

## 5. 与引擎 `Direct3DEx` 回退的分工

1. **进程内静默后台模式（本方案默认）**：面向有正常 GPU/物理屏的开发机，彻底免去虚拟显示器热插拔，通过隐藏 `HWND` + 异构 FPS/分辨率/焦点循环 + 真实静音 BASS + 输入隔离实现零主屏干扰、零缩放漂移、完整 GPU 截图与更强的异构同步覆盖。
2. **Parsec VDD（按需可选 `-Backend Vdd`）**：需要肉眼观察扩展屏窗口或覆盖真实前后台焦点切换时的可视化载体。
3. **`Direct3DEx` 引擎回退（无显示器主机兜底）**：在完全无显示器的远程/云主机上，若 `Direct3D.GetDeviceCaps(0, Hardware)` 抛出 `D3DERR_NOTAVAILABLE`，Mod 内 `Patch_DXRender_VirtualDisplayFallback`（[`TestingLifecyclePatches.cs`](../src/TABCoopMod/Testing/TestingLifecyclePatches.cs)）自动回退至 `Direct3DEx` 并将 `Pool.Managed` 纹理改写为 `Pool.Default | Usage.Dynamic`。

## 6. 实测验收记录（2026-12-14）

- **L1 离线单测与实机注入**：Release 编译 `0 警告 0 错误`，`dotnet test` **`117/117` 通过（2s）**（含 `SilentBackgroundTests` 槽位推导、异构分辨率/宽高比/FPS/焦点、`|` 分槽覆盖、`bass_muted`/`null`/`on` 音频模式与 `SilentNullSoundPlayer` 零 `DXRandom.Global` 消耗验证）；实机注入 **`GameBridge 0 missing (verified=552)`**、Harmony **`Classes OK=310, failed-tolerant=0`**。
- **静默态审计 + 离屏 GPU 截图**：`run_game_with_control.ps1 -SilentBackground -BgSize 1280x720` 加载 `1_Backup.zxsav`（`InitLevel` 2.26s，`entityCount=13830, tick=31904`）：
  - `maxVisibleWindows=0`、`stoleFocus=False`、`parsecCount=0`、`configUnchanged=True`；
  - 通过 TCP ControlServer 截取完整进局地图与中文 HUD PNG（`2.02 MB`, `1280x720`），地形、建筑、光照、小地图与 HUD 全部清晰完整。
- **异构 120t 双进程确定性回放**：`run_on_virtual_display.ps1`（默认 `-Backend Silent`）跑 `run_replay_verify.ps1`（`1_Backup.zxsav`, 120t），Pass 1（`1600×900 16:9 @ 120 FPS, simFocused=True, bass_muted`）对比 Pass 2（`1280×800 16:10 @ 30 FPS, simFocused=False, bass_muted`），耗时 55s，**`PASS: 120 ticks identical`, `common=2053, maxDx=0, maxDy=0`**。
- **异构双开 Chaos + 悬停扫描联机验证**：`run_on_virtual_display.ps1 -HoverSweep` 跑 `run_chaos_two_instance.ps1`（`1_Backup.zxsav`, 8s hold），耗时 39s：Host 实测 `1600×900 / frame=8.7~9.3ms (~115 FPS) / Focused=True`，Client 实测 `1280×800 / frame=33.2~33.6ms (~30 FPS) / Focused=False (触发 BackgroundPump)`，双端均走真实静音 `SoundPlayer_Bass` + 悬停扫描，顺利达成 **`StateChecksum Tick 31904 MATCH`** 与 **`[chaos] RESULT: both instances reached milestones`**，全程零主屏干扰。
