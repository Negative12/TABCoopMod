# 31. 自动化测试用虚拟显示器（Parsec VDD）

目的：让实机回放 / 双开 / 三开 / 基准压测 / MCP 测试拉起的游戏窗口落在一块**虚拟扩展屏**上，不占用用户的物理主屏、不抢占输入焦点，也避免被前台全屏程序（如其他游戏）抢占显卡输出导致加载卡死。

> **对应 Skill**：`.agents/skills/tab-virtual-display/` 与 `.claude/skills/tab-virtual-display/`（Agent 执行实机测试前应先按需加载 `tab-virtual-display` 与 `tab-build-and-test`）。

## 1. 组成与可复用工具

| 部分 | 位置 | 说明 |
|---|---|---|
| 驱动 | 系统已装 `Parsec Virtual Display Driver` v0.45 | 设备管理器里为 `Parsec Virtual Display Adapter`（`Root\Parsec\VDA`），状态 `OK` |
| 控制器 | `D:\Tools\ParsecVDisplay\bin\ParsecDisplay.exe`（含 `-cli`） | 开源 `nomi-san/parsec-vdd` 提交 `a827c7137659b618d0a65f261ad8b2da1c74f772`（v1.0.2），本机用 `dotnet build` 编译，未签名；SHA256: `93A749E300811A9487DE4733554DC4E70D0717504D0BD4E0B07E8833F866A18B` |
| 源码与构建记录 | `D:\Tools\ParsecVDisplay\src\`、`SOURCE_COMMIT.txt` | 构建时仅添加 `src\app\Directory.Build.props` 补 `System.Resources.Extensions`，未改上游源码 |
| 便携旧版 | `D:\Tools\ParsecVDisplay\portable\` | 上游正式发布 v0.45.1 便携包（无 `-cli`），仅作备份 |
| 路径解析 helper | [`scripts/_resolve_paths.ps1`](../scripts/_resolve_paths.ps1) | `Resolve-ParsecVddDir` 按 `-ToolDir` / `$env:TAB_VDD_DIR` / `scripts\.tools` / `D:\Tools\ParsecVDisplay\bin` 自动探测控制器 |
| 虚拟屏生命周期管理 | [`scripts/virtual_display.ps1`](../scripts/virtual_display.ps1) | `Ensure` / `Daemon` / `Status` / `SetMode` / `Remove` / `Stop`（含 `-Json` 与 Per-Monitor DPI v2 物理坐标） |
| 窗口迁移与巡检 | [`scripts/move_game_window.ps1`](../scripts/move_game_window.ps1) | 单开/多开（`Overlap` / `TileHorizontal` / `TileGrid`）、按进程启动时间稳定排序、Per-Monitor DPI v2 精确定位与 `-WatchSeconds` 持续巡检 |
| 通用测试包装器 | [`scripts/run_on_virtual_display.ps1`](../scripts/run_on_virtual_display.ps1) | **零侵入包装任意现有 `.ps1` 测试脚本**，在测试全程持续把所有新起游戏窗口（含多轮重开与双/三开）迁至虚拟屏 |
| 常用脚本直连开关 | `run_game_with_control.ps1` / `run_replay_verify.ps1` / `run_chaos_two_instance.ps1` | 新增 `-VirtualDisplay` 开关（亦可设 `$env:TABCOOP_VIRTUAL_DISPLAY = "1"`） |

## 2. 关键原理（踩坑与工程修正记录）

1. **驱动 ~1 秒保活看门狗**：虚拟屏只在控制器 `ParsecDisplay.exe` 存活期间存在；控制器退出约 1 秒后驱动会自动拔掉全部已添加的虚拟屏，`-cli add` 也要求托盘进程已在运行。
2. **Agent 终端子进程回收**：部分运行时（如 Antigravity 非 `IsDaemon=true` 的普通 `run_command`）会在命令结束时回收子进程树。需要跨多次调用保持虚拟屏时，请用 `virtual_display.ps1 -Action Daemon` 运行在后台常驻进程中；若仅跑单次自动化测试，直接用 `run_on_virtual_display.ps1` 即可在其自身生命周期内保活并巡检。
3. **混合 DPI 坐标偏差修复（Per-Monitor DPI v2）**：当主屏缩放为 150%（`2560x1440`）而虚拟屏缩放为 100%（`1920x1080`）时，旧式 `SetProcessDPIAware()`（System-Aware）仍会让 `Screen.AllScreens` 对副屏坐标按 150% 放大（把 `X=2560` 错算成 `3840`），导致窗口被挪出屏幕。现 `virtual_display.ps1` 与 `move_game_window.ps1` 已统一启用 `SetProcessDpiAwarenessContext(-4)`（Per-Monitor DPI v2）并通过 Win32 `EnumDisplaySettings` 校验物理像素坐标。
4. **多开 PID 复用排序稳定化**：Windows 新建 Client 进程时可能复用比 Host 更小的 PID。`move_game_window.ps1` 改按 `(Process.StartTime, Id)` 排序，确保平铺时 Host 稳定占 0 号槽，不会在 Client 启动时来回跳槽。
5. **非主屏与零配置修改**：虚拟屏默认是非主屏的扩展屏，不改主显示器，也不修改 `Configuration.txt` 与游戏窗口尺寸（固定 `SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE`）。注意若虚拟屏被用户手动拖到主屏左侧（`X < 0`）且游戏无边框窗口大于虚拟屏，窗口右侧会溢出盖回主屏；保持虚拟屏位于主屏右侧或用 `-Action SetMode -Mode "2560x1440"` 即可避免。
6. **与引擎 `Direct3DEx` 回退的分工**：本方案通过扩展虚拟屏解决“有主屏开发机不占屏/不被前台抢占”；而在完全无显示器的远程/无头环境下，Mod 内 `Patch_DXRender_VirtualDisplayFallback`（[`TestingLifecyclePatches.cs`](../src/TABCoopMod/Testing/TestingLifecyclePatches.cs)）负责自动回退至 `Direct3DEx`。

## 3. 用法

### 3.1 通用一键跑任意现有测试脚本（推荐）

```powershell
# 跑 120t 双进程回放（自动覆盖 Pass 1 与 Pass 2 两个顺序拉起的进程）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_on_virtual_display.ps1 `
    -ScriptPath "scripts/run_replay_verify.ps1" `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -Ticks 120

# 跑双开 Chaos 验证，水平错开双窗口并在测试结束后按需清理本次新建的虚拟屏
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_on_virtual_display.ps1 `
    -ScriptPath "scripts/run_chaos_two_instance.ps1" -WindowLayout TileHorizontal -CleanupAction Auto `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -HoldSeconds 30
```

### 3.2 MCP 长驻调试与自带 `-VirtualDisplay` 开关

```powershell
# 启动游戏并把窗口迁至虚拟屏，随后 via MCP / ControlServer (27901) 操作
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_game_with_control.ps1 `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -VirtualDisplay

# 或直接在回放 / Chaos 脚本传 -VirtualDisplay
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/run_replay_verify.ps1 `
    -SavePath "$env:USERPROFILE\Documents\My Games\They Are Billions\Saves\1_Backup.zxsav" -Ticks 120 -VirtualDisplay
```

### 3.3 手动生命周期与窗口管理

```powershell
# 1) 后台常驻保活模式（适用于会话结束会回收子进程的 Agent 终端，如 Antigravity IsDaemon=true）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/virtual_display.ps1 -Action Daemon

# 2) 确保存在 1920x1080@60 虚拟屏（幂等），最后一行输出 VDD_SCREEN=<设备名>|X|Y|W|H
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/virtual_display.ps1 -Action Ensure

# 3) 查看驱动 / 真实物理屏幕拓扑 / VDD 列表（可选 -Json）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/virtual_display.ps1 -Action Status

# 4) 调整虚拟屏分辨率或刷新率
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/virtual_display.ps1 -Action SetMode -Mode "2560x1440" -RefreshHz 60

# 5) 移动单开或多开窗口（支持 -ExpectedCount 2/3、-Layout TileHorizontal、-WatchSeconds 120）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/move_game_window.ps1 -ExpectedCount 2 -Layout TileHorizontal

# 6) 清理虚拟屏 / 停止托盘保活进程
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/virtual_display.ps1 -Action Remove
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/virtual_display.ps1 -Action Stop
```

## 4. 开机自启（需用户确认后再做）

ParsecDisplay 的托盘菜单 `Options -> Run on startup` 会写入 `HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run`，也可手动把 `ParsecDisplay.exe -silent` 快捷方式放进 `shell:startup`。**当前默认未启用**，重启电脑后虚拟屏会消失，按需使用 §3 重新启动即可。

## 5. 实测记录（2026-12-12）

- 驱动与工具自检：`virtual_display.ps1 -Action Status` 返回 `Parsec Virtual Display Adapter` `Status: OK`、`Version: 0.45`，Per-Monitor DPI v2 物理拓扑 `\\.\DISPLAY1 (0,0,2560x1440)@180Hz`、`\\.\DISPLAY5 (2560,0,1920x1080)@60Hz`；`SetMode` 在 `2560x1440@60Hz` 与 `1920x1080@60Hz` 间切换正常。
- **读档 `InitLevel` 与双进程回放实测通过**：使用 `run_on_virtual_display.ps1` 包装 `run_replay_verify.ps1` 跑 `1_Backup.zxsav` (`120 ticks`)，Pass 1 (`pid=61812`) 与 Pass 2 (`pid=53912`) 窗口均自动移至 `\\.\DISPLAY5` `rect=(2560,0,4267,960)`，两轮 `InitLevel` 与回放均顺利完成（`PASS: 120 ticks identical`, `common=2053, maxDx=0, maxDy=0`）；另有 `bench_900_mf2p_sep.zxsav` 18 组 1500t 实验（`InitLevel` ~4.6s）在虚拟屏上完整跑通。
- **MCP 控制通道实测通过**：`run_game_with_control.ps1 -SavePath "...\1_Backup.zxsav" -VirtualDisplay` 自动将 `pid=19780` 迁至 `\\.\DISPLAY5` `(2560,0)`，`InitLevel` 完成后端口 `27901` `game_state` 返回 `levelLoaded=true, tick=31904, entityCount=13926` 且窗口稳定保持在 `\\.\DISPLAY5`。
- **双开联机实测通过**：`run_on_virtual_display.ps1` + `-WindowLayout TileHorizontal` 包装 `run_chaos_two_instance.ps1`（`1_Backup.zxsav`, 5s hold），Host 与 Client 均自动移至 `\\.\DISPLAY5` 并按启动先后占槽平铺，双端顺利同步进局且 `StateChecksum MATCH`、`[chaos] RESULT: both instances reached milestones`。
