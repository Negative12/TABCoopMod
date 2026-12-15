# TABCoopMod — 《亿万僵尸》2~3 人 LAN/Steam 合作联机 Mod

`TABCoopMod` 是为《亿万僵尸》（They Are Billions，Steam x64 v1.0.14.29）打造的无服务器合作联机 Mod。无需专用服务器，也**不会修改游戏本体 exe/dll 文件**，支持 **2~3 名玩家**通过局域网 TCP 或 Steam P2P 共同游玩生存模式、战役与自定义地图，并提供**执政官共控**与**独立基地（多阵营）**两种合作玩法。

## 联机特性

- **局域网 UDP 自动搜房 & TCP 直连**：不依赖 Steam 大厅；房主监听端口（默认 `27099`）并自动应答多网卡广播发现，客机打开大厅或点击【刷新搜索】即可自动探测局域网房间与历史 `frp` 地址，也支持手动输入 `IP:端口` 或 `域名:端口`（如 SakuraFRP / frp）。
- **执政官模式中途加入**：房主已在关卡内时，新客机仍可连接；加入时会全员短暂暂停并重新同步快照。独立基地模式暂不支持中途加入；房间满 3 人时会提示“房间已满”。
- **多地址自动优选**：域名解析到多个 IP 时并行尝试，自动选择握手最快的地址；链路信息会显示实际连接 IP。
- **记住上次地址与历史管理**：成功加入/开房后保存上次及最多 8 条 `IP/域名:端口` 历史，下次可一键探测、点击【加入上次】或【粘贴加入】。
- **手动同步**：局内顶部提供【手动同步 (F9)】按钮；房主触发重新导出快照，客机触发请求房主同步。
- **主机卡顿提示**：主机 tick 超过 500ms 未推进时，在底部状态栏显示正在等待哪个客机（落后 tick / 无上报）。
- **菜单同步暂停**：联机中按 ESC 或点击菜单按钮会先同步暂停，再打开游戏菜单，避免客机单方面冻结。
- **性能 HUD**：局内左上角显示 MSPT / TPS / 主机延迟，并提示算力 / 网络 / 队友慢瓶颈。
- **逐客机链路**：大厅显示每位客机到房主的链路类型与推算实际延迟。
- **本地快速路径**：本地回环 / 私网 LAN 且未开启网络波动模拟时，输入延迟固定为 1 tick；公网 frp / 公网 LAN 仍按真实 RTT 自适应，并支持 Steam P2P + `DirectFastPath` + `LanTcp` 多路包序号去重（`MultipathCmdSequencer`）。
- **自定义规则地图与 50 日挑战自动兼容（`v0.3.5`）**：自动锁步同步自定义脚本事件、`ZXMessageBox` 5 类弹窗与主城第 15 槽自定义指令，支持房主自动向缺图客机同步 `Strings.csv` 与小资源；兼容 **50 日挑战（`1559552741`）** 等随机规则图开启多阵营独立基地（按独立 `PerPlayer` / 共享 `SharedVote` AST 自动分流、三玩家独立佣兵酒馆 `CoopSharedInnStore`），并提供原生编辑器零改包接入的 `TABCoop Map Author SDK v1`。
- 当前文档基线已对齐 `v0.3.10` 源码，涵盖双模式（执政官 / 独立基地）、中英双语本地化实时切换、`16200` 模组双模式定向兼容、`1/1024` 定点物理量化与确定性四倍速、Stage 4/5 与 M1~M6 极限尸潮离线隔离及 20+ TPS 优化、小地图及纹理上传 GDI+ `Bitmap.LockBits` 防泄漏并发护栏、`TABModLoader` 双运行时兼容与分级子模组审计（纯数据/原版规则覆写自动摘要对齐 + C# 脚本摘要确认放行）、原生一键上塔、战役全流程同步、自定义关卡兼容引擎与工坊等待室一键订阅预检、多阵营沦陷基地波次守恒与感染僵尸隔离、进程内完全后台静默测试模式与 `tests/TABCoopMod.Tests` 离线单测（`130/130`）。
- 使用 `pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/package_release.ps1` 构建并输出纯解压 zip 发行包。

> **注意**
>
> - LAN/frp 跨公网稳定性取决于节点与运营商路由；遇到问题请以实际游玩反馈为准。
> - 所有联机玩家必须使用同一份编译产物；使用前请备份存档。

---

## 两种合作模式

房主可在联机大厅中自由切换玩法模式：

### 1. 执政官共控模式（Archon Mode）
- **同阵营协同，操作互不干扰**：2~3 名玩家共同管理同一个人类基地、共享资源与科技，但每位玩家拥有**完全独立的镜头视角、鼠标框选、1~8 编队与建造操作**（局内断线重同步后也会自动保留各自本地编队）。
- **适合场景**：分工运营与多线操作（一人管基建扩张、一人管部队清图与守线），也完全支持游玩原版战役、自定义地图及既有存档。

### 2. 独立基地模式（Multi-Faction Mode，v0.2.0 新增）
- **各自建城，独立经济与科技**：每位玩家拥有**各自的指挥中心、独立资源账本与科技树**，单位与建筑按玩家归属隔离，并在单位脚底渲染阵营色环、在小地图上按阵营着色区分（P1 蓝 / P2 绿 / P3 橙）。
- **多人专属大图与双出生模式**：
  - 新开生存局自动扩大地图尺寸（2 人 `360×360`，3 人 `416×416`）并保证基地间连通路径；
  - 房主可在大厅切换 **分离出生（Separated）**（各自独立区域发展再会师）或 **聚集出生（Clustered）**（近距离紧邻协同开局）。
- **多基地独立动态刷怪与生态升格**（完全遵循原版动态噪声规则，对每个玩家基地独立生效）：
  - **原版同款软减噪安全圈**：每个基地仅对指挥中心周围约 `6` 格硬清空，并在各生态原版 `MinDistanceForWeakInfected` 半径内分别执行 `-0.5` 软减噪，不同难度与生态的开局压迫感与原版保持一致；
  - **多中心渐进升格与生态倾向**：以各格子到最近基地的距离套用原版 `Medium / Strong / Powerful` 阶位门槛；外圈高阶特感（胖子/毒液/鹰身女妖）按随机种子呈现 **均衡（Balanced）/ 重甲（HeavyArmor）/ 酸蚀（Caustic）/ 猎群（SwarmHunter）** 四种变异倾向之一，并在 `>= 85` 格最外围按每 `30` 名高阶特感凝聚额外**巨人**镇守（原有巨人/变异体与原版一致外推至 `>= 70` / `>= 64` 格）。
- **多路协同尸潮与后期浓缩**：Wave 1~2 从各玩家外侧方向独立刷出，Wave 3 起按 `75% 分流 / 20% 两路合流 / 5% 全合流` 进攻；后期常规波次单路超过 `850` 只、最终波次超过 `1400` 只时，溢出低阶僵尸会自动浓缩为精英特感（最终波次额外折算巨人），兼顾高强度压迫感与联机帧率。
- **奇观众筹与资源贸易（按 `F7` 打开协作面板）**：
  - **奇观众筹**：泰坦之塔等大型功能奇观支持多人两阶段众筹共建（研究 + 建造），`The Spire` 等奇观建成后可为全队提供共享能源支持；
  - **资源互助**：支持玩家间市场转账支援（默认 20% 税率，局内有概率抽到“零税率贸易”专属市长）。
- **两种战败规则（大厅可切换）**：
  - **流亡交接（AllBasesLost）**：某位玩家最后一座指挥中心沦陷后，其剩余单位与建筑将转交存活队友接管继续战斗，全队基地失守才判负；
  - **一损俱损（AnyBaseLost）**：任意一位玩家的指挥中心失守即全队战败。

---

## 联机大厅与游戏内特性

- **主菜单直接开房**：主菜单新增【多人合作模式】入口（快捷键 `K`），支持 Steam 好友邀请直接入房，也支持**局域网 TCP 房间**（支持多网卡自动搜房、`frp` 历史地址自动探测、`127.0.0.1:27099` 本地双开与手动 `IP/域名:端口` 加入）。
- **自动直连加速 + Steam 保底**：进入大厅后自动尝试局域网/虚拟组网/IPv6/UPnP/STUN UDP 直连与 `LanTcp` 辅助加速以降低操作延迟，大厅顶部实时显示逐客机链路与延迟；网络受限时自动无缝回落到 Steam P2P 通道。
- **版本校验、换位与准备门控**：联机双方 Mod 版本不一致时自动弹出告警提示；大厅支持**房间换位**（切换玩家槽位/颜色）并展示当前生效子模组同步审计状态；所有客机点击准备后房主即可使用原版【新建生存游戏 / 读取存档 / 战役 / 自定义地图】界面开局（战役支持大地图枢纽同步、虫群部署锁步及虫群/英雄关跳过），也支持全队重返大厅。
- **战局协同体验**：
  - 小地图实时显示队友的彩色视野框；
  - **`Alt + 左键`** 可在地面与小地图同步发送战术信号标记（Ping）；
  - 跟随玩家在游戏设置中自定义的**原版暂停快捷键**（`Standard` / `WASD` / `Custom`）或点击右上角按钮同步暂停（暂停期间可下达指令，恢复时显示可切换的 3 秒顶居中倒计时；支持断线提示横幅与左下角告警切换按钮）；
  - 建造时提供本地幽灵占位框与资源预扣提示，单位下令提供即时语音反馈；独立基地模式下额外提供扩展科技、原生一键上塔与 **`F7`** 奇观众筹/资源贸易面板；
  - **市长同步**：相同游戏阶段抽取同一市长池，任一玩家选定后对端自动关闭弹窗并同步发放奖励（支持赠送单位取出与奖励建筑次数核销），不会重复或漏领；
  - 支持在局内胜负结算后全队同步退出并返回大厅。
- **多人新生存局联机预设**：房主可在大厅切换【联机均衡】/【联机均衡+】/【原版】预设，针对多人扩张速度自动调整地图大小、初始兵力与工人数量，并按面积均衡野怪与波次强度；且自动兼容 `TABModLoader` 双运行时与子模组联机同步审计。

---

## 两种模式交互式全景对比展示（以 900% 剧毒/酸蚀荒原为例）

为了直观对比多人扩图与刷怪平衡效果，仓库内置了两套**交互式全景对比报告**（下载仓库或本地打开 HTML 可缩放查看全图与各项统计）：

- **执政官共控模式（Archon）全景报告**：[`reports/panorama_comparison.html`](reports/panorama_comparison.html) ｜ 指标数据：[`reports/panorama_metrics.json`](reports/panorama_metrics.json)
- **独立基地模式（Multi-Faction）全景报告**：[`reports/multifaction_m4_panorama_report.html`](reports/multifaction_m4_panorama_report.html) ｜ 指标数据：[`reports/multifaction_m4_panorama_metrics.json`](reports/multifaction_m4_panorama_metrics.json)

### 1. 执政官共控模式 — VO 900% 剧毒荒原（`Seed 202604`，原版 vs 2P / 3P）

| 档位 (`NCells` / 可玩宽) | 初始单位与额外工人 | 游荡僵尸总量 | 感染村镇建筑 | 巨人 / 变异体 |
| :--- | :---: | :---: | :---: | :---: |
| **原版 Vanilla** `256` (`148`) | `4R + 1S` (`+0W`) | `15,652` | `81` | `6 / 12` |
| **执政官 2P** `280` (`164`) | `6R + 1S` (`+2W`) | `22,295` | `95` | `6 / 15` |
| **执政官 3P** `304` (`178`) | `6R + 2S` (`+3W, +1F`) | `25,952` | `115` | `9 / 18` |

| Vanilla (`256`) | Archon 2P (`280`) | Archon 3P (`304`) |
| :---: | :---: | :---: |
| ![VO Vanilla](reports/panoramas/vo_900_vanilla.jpg) | ![VO Archon 2P](reports/panoramas/vo_900_coop2p.jpg) | ![VO Archon 3P](reports/panoramas/vo_900_coop3p.jpg) |

### 2. 独立基地模式 — VO 900% 酸蚀之地（`Seed 202661`, `Pop 1.5x / 80天`，2P / 3P × 分离 / 聚集出生）

> 地图扩至 `360`（2P）/ `416`（3P），全基地均通过连通性校验、独立应用原版动态噪声安全圈（本种子实测最近僵尸 `28` 格、最近城镇 `40.7~56.4` 格），前期波次从各玩家外侧独立刷出（`W1=E,W` / `E,W,N` / `E,S,N`）。

| 配置 (`NCells` / 可玩菱形面积) | 出生间距 / 最近城镇 | 初始兵力（全队） | 游荡僵尸总量（含 Boss） | 感染村镇建筑 | 巨人 / 变异体 |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **2P 分离出生** `360` (`62,370` 格) | `88.1` / `47.6` 格 | `8R + 2S` | `27,007` | `157` | `8 / 12` |
| **2P 聚集出生** `360` (`62,370` 格) | `20.4` / `40.7` 格 | `8R + 2S` | `27,728` | `157` | `8 / 12` |
| **3P 分离出生** `416` (`83,006` 格) | `74.1` / `56.4` 格 | `12R + 3S` | `34,621` | `237` | `13 / 15` |
| **3P 聚集出生** `416` (`83,006` 格) | `18.9` / `41.0` 格 | `12R + 3S` | `34,818` | `237` | `13 / 15` |

| Multi-Faction 2P 分离 (`360`) | Multi-Faction 2P 聚集 (`360`) | Multi-Faction 3P 分离 (`416`) | Multi-Faction 3P 聚集 (`416`) |
| :---: | :---: | :---: | :---: |
| ![VO MF 2P Sep](reports/panoramas_mf_m4/vo_mf2p_sep.jpg) | ![VO MF 2P Cls](reports/panoramas_mf_m4/vo_mf2p_cls.jpg) | ![VO MF 3P Sep](reports/panoramas_mf_m4/vo_mf3p_sep.jpg) | ![VO MF 3P Cls](reports/panoramas_mf_m4/vo_mf3p_cls.jpg) |

### 3. VO 900% 全模式僵尸总数与平均密度对比表（按真实可玩菱形面积，只 / 千格）

> 口径说明：`DXLevel.PlayableArea` 为等轴测屏幕坐标系正方形，对应世界格坐标中旋转 45° 的可玩菱形；下表列出可玩菱形内的常规僵尸分布（不含巨人/变异体 Boss，Boss 单独列于末列）。

| 模式 / 档位 | 真实可玩菱形 (格数) | **常规总数** | **总密度（/千格）** | 弱阶 Weak (密度) | 中阶 Med (密度) | 强阶 Str (密度) | 高阶特感 T3 (密度) | 巨人 / 变异体 |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| **原版 Vanilla** (`256`) | `148×148` 菱形 (`30,932`) | **`15,028`** | **`485.8`** | `6,124` (`198.0`) | `1,530` (`49.5`) | `4,268` (`138.0`) | `3,106` (`100.4`) | `6 / 12` |
| **执政官 2P** (`280`) | `164×164` 菱形 (`37,884`) | **`24,355`** | **`642.9`** | `9,380` (`247.6`) | `1,961` (`51.8`) | `7,633` (`201.5`) | `5,381` (`142.0`) | `6 / 15` |
| **执政官 3P** (`304`) | `178×178` 菱形 (`44,678`) | **`29,567`** | **`661.8`** | `11,099` (`248.4`) | `2,543` (`56.9`) | `8,681` (`194.3`) | `7,244` (`162.1`) | `9 / 18` |
| **独立基地 2P 分离** (`360`) | `210×210` 菱形 (`62,370`) | **`26,987`** | **`432.7`** | `5,695` (`91.3`) | `3,439` (`55.1`) | `4,501` (`72.2`) | `13,352` (`214.1`) | `8 / 12` |
| **独立基地 2P 聚集** (`360`) | `210×210` 菱形 (`62,370`) | **`27,708`** | **`444.3`** | `4,718` (`75.6`) | `1,988` (`31.9`) | `6,567` (`105.3`) | `14,435` (`231.4`) | `8 / 12` |
| **独立基地 3P 分离** (`416`) | `242×242` 菱形 (`83,006`) | **`34,593`** | **`416.8`** | `7,832` (`94.4`) | `4,128` (`49.7`) | `6,259` (`75.4`) | `16,374` (`197.3`) | `13 / 15` |
| **独立基地 3P 聚集** (`416`) | `242×242` 菱形 (`83,006`) | **`34,790`** | **`419.1`** | `5,846` (`70.4`) | `2,374` (`28.6`) | `7,491` (`90.2`) | `19,079` (`229.9`) | `13 / 15` |

#### VO 900% 实际外圈边界区（`d_min >= effOuterStart`）真实 T3 密度对比

| 模式 / 档位 | 全图常规总数 (总密度) | 全局 T3 总数 (密度) | 外圈边界阈值 (真实外圈格数) | **边界区真实 T3 密度（/千格）** | 巨人 / 变异体 |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **原版 Vanilla** (`256`) | `15,028` (`485.8`) | `3,106` (`100.4`) | `R>=70` (`15,571` 格) | **`199.5`** | `6 / 12` |
| **执政官 2P** (`280`) | `24,355` (`642.9`) | `5,381` (`142.0`) | `R>=70` (`22,523` 格) | **`238.9`** | `6 / 15` |
| **执政官 3P** (`304`) | `29,567` (`661.8`) | `7,244` (`162.1`) | `R>=70` (`29,317` 格) | **`247.1`** | `9 / 18` |
| **独立基地 2P 分离** (`360`) | `26,987` (`432.7`) | `13,352` (`214.1`) | `R>=60` (`41,584` 格) | **`321.1`** | `8 / 12` |
| **独立基地 2P 聚集** (`360`) | `27,708` (`444.3`) | `14,435` (`231.4`) | `R>=70` (`44,165` 格) | **`326.8`** | `8 / 12` |
| **独立基地 3P 分离** (`416`) | `34,593` (`416.8`) | `16,374` (`197.3`) | `R>=60` (`54,263` 格) | **`301.8`** | `13 / 15` |
| **独立基地 3P 聚集** (`416`) | `34,790` (`419.1`) | `19,079` (`229.9`) | `R>=70` (`63,188` 格) | **`301.9`** | `13 / 15` |

---

## 玩家安装与使用指南

### 前置要求
- Steam 正版《They Are Billions》（**64 位版本 `TheyAreBillions.exe` v1.0.14.29**）
- 一起游玩的**所有玩家必须安装完全相同的 Mod 版本**

### 安装步骤
1. 完全关闭游戏。
2. 在 Steam 中右键《They Are Billions》→ **管理** → **浏览本地文件**，打开游戏根目录。
3. **（可选）在游戏目录外备份**原有的 `TheyAreBillions.exe.config`（**注意：切勿在游戏根目录下保留 `.bak` / `.ori` 等后缀文件**，否则会触发游戏原版根目录文件名校验；旧版遗留的 `.config.bak` 也会在新版启动时自动迁移至 `TABCoopMod_Logs\ConfigBackup\`）。
4. 下载发行压缩包（如 `TABCoopMod-vX.Y.Z.zip`），将压缩包内的所有文件**直接解压到游戏根目录**，提示替换 `TheyAreBillions.exe.config` 时选择覆盖。
5. 通过 Steam 正常启动游戏，主菜单出现【多人合作模式】按钮即安装成功。

### 快速开黑流程
1. 主菜单点击【多人合作模式】（或按 `K`）。
2. **房主**：点击【创建 Steam 房间】或【创建局域网房间】，在顶部选择模式（**执政官** / **独立基地**）、出生方式（分离/聚集）与战败规则（流亡交接/一损俱损）；局域网房间需填写监听端口（默认 `27099`）。
3. **客机**：接受 Steam 邀请，或点击【加入局域网房间】输入 `IP:端口` / `域名:端口`（支持 SakuraFRP / frp）后，点击【准备就绪】。
4. 全员准备后，房主点击【选择地图 / 开始游戏】，使用原版界面新开生存局、战役或读档即可同步进入战局。
5. 若使用**独立基地模式**，局内可随时按 **`F7`** 打开奇观众筹与资源贸易面板。

### 卸载步骤
1. 关闭游戏，删除游戏根目录下的 `TABCoopMod.dll`、`TABCoopMod.pdb`、`0Harmony.dll`、`CustomLevel.TABLevel`、`steam_appid.txt`、`TABCoopMod.log`、`TABCoopMod_Logs\` 目录与 `TABCoopMod_使用说明.txt`。
2. 用游戏目录外的原版备份（或 `TABCoopMod_Logs\ConfigBackup\TheyAreBillions.exe.config.vanilla`）覆盖还原 `TheyAreBillions.exe.config`，也可直接通过 Steam “验证游戏文件的完整性”恢复原版配置。

---

## 多人自定义地图开发与编辑指引（`TABCoop Map Author SDK v1`）

`TABCoopMod` 内置**原版编辑器零改包通信协议**：地图作者无需使用修改版编辑器或编写外部 DLL，直接在《They Are Billions》**原版自带地图编辑器**（主菜单 → 更多 → 地图编辑器）中即可制作同时支持**执政官模式**、**独立基地（多阵营）模式**与**单人回退**的联机自定义地图，并可正常发布至 Steam 创意工坊。

### 完整接入文档与可编辑示例工程（GitHub 仓库路径）
> 创意工坊订阅包仅包含 Mod 运行必需文件，地图作者指南与示范工程请直接在 GitHub 仓库查看或下载：

- **作者接入指南全文**：[`examples/TABCoop_MapAuthor_SDK_v1/README_多人地图开发者接入指南.md`](examples/TABCoop_MapAuthor_SDK_v1/README_多人地图开发者接入指南.md)
- **示例 1（随机规则地图 + 联机弹窗/变量对齐 + 主城第 15 格按钮）**：
  - 编辑器工程（`.TABProject` + `Strings.csv`）：[`examples/TABCoop_MapAuthor_SDK_v1/01_RandomRules_ModeSelect_CommDemo/Projects/TABCoop_SDK_Demo1_RandomRules/`](examples/TABCoop_MapAuthor_SDK_v1/01_RandomRules_ModeSelect_CommDemo/Projects/TABCoop_SDK_Demo1_RandomRules/)
  - 可直接游玩关卡（`.TABLevel` + `Strings.csv`）：[`examples/TABCoop_MapAuthor_SDK_v1/01_RandomRules_ModeSelect_CommDemo/CustomLevels/TABCoop_SDK_Demo1_RandomRules/`](examples/TABCoop_MapAuthor_SDK_v1/01_RandomRules_ModeSelect_CommDemo/CustomLevels/TABCoop_SDK_Demo1_RandomRules/)
- **示例 2（预设多基地固定地形地图）**：
  - 编辑器工程（`.TABProject` + `Strings.csv`）：[`examples/TABCoop_MapAuthor_SDK_v1/02_PresetMultiBase_FixedMap_Demo/Projects/TABCoop_SDK_Demo2_PresetMultiBase/`](examples/TABCoop_MapAuthor_SDK_v1/02_PresetMultiBase_FixedMap_Demo/Projects/TABCoop_SDK_Demo2_PresetMultiBase/)
  - 可直接游玩关卡（`.TABLevel` + `Strings.csv`）：[`examples/TABCoop_MapAuthor_SDK_v1/02_PresetMultiBase_FixedMap_Demo/CustomLevels/TABCoop_SDK_Demo2_PresetMultiBase/`](examples/TABCoop_MapAuthor_SDK_v1/02_PresetMultiBase_FixedMap_Demo/CustomLevels/TABCoop_SDK_Demo2_PresetMultiBase/)
- **底层 L1~L3 自动兼容与协议设计文档**：[`docs/30_50_DAYS_CHALLENGE_COMPAT_AND_BALANCE_DESIGN.md`](docs/30_50_DAYS_CHALLENGE_COMPAT_AND_BALANCE_DESIGN.md)（第 6~7 章）

### 核心能力速览
1. **`TABCoopConfig` 模式与缩放声明**：在 `UserVariables` 新建 `TABCoopConfig` 并在 `Comments` 中填写 `allowMultiFaction`、`forceMultiFaction`、`forceSpawnMode`、`startGridMobility`、`waveScale2P/3P`、`goalColonistsScale` 等键值对；填入 `waveScale2P=1.0; waveScale3P=1.0; startGridMobility=0` 可关闭自动平衡缩放、严格保留作者原设计。
2. **`UserVariables` 环境探针**：声明 `TABCoopActive`、`TABCoopMultiFaction`、`TABCoopPlayerCount`、`TABCoopInvokerPid` 后，联机加载与脚本执行前由 Mod 自动注入实时状态，原版单人游玩则保持作者设定的默认值。
3. **`Log("TABCOOP:...")` 运行期指令总线**：在 `ZXAction_GenericCode` 中通过原生 `Log(...)` 语法（不触发编辑器白名单报错、单机无害）调用 `NextChoiceMode(PerPlayer|SharedVote)`、`PerPlayerVar(变量名)`、`GiveGold/Wood/Stone/Iron/Oil(TARGET, 数量)`、`GiveBonus(...)`、`GrantCoopTech(...)` 与 `Banner(...)`，配合 `CustomCommandCenterCommand` 实现玩家隔离的独立商店或自定义按钮。
4. **固定多基地占位命名（`CNameID -> NameID`）**：保留 1 座原版 `CommandCenter` 作为 P1 基地，分别用普通建筑标记 `TABCOOP_CC_P2` / `TABCOOP_CC_P3` 作为 P2 / P3 底座（单人或 2P 下未使用占位会自动清理），用 `TABCOOP_OWNER_P1..P3` 绑定初始单位/建筑归属，用 `SPAWN_P1..P3` 指定各玩家独立分流刷怪点；同目录 `Strings.csv` 与小资源会由房主自动同步给未订阅客机。

---

## 开发者构建与文档索引

<details>
<summary>展开查看：源码构建命令、目录结构与技术文档</summary>

### 环境要求与构建命令
- Windows x64 + PowerShell 7 (`pwsh`) + .NET SDK（Mod 目标框架 `net46` / `x64`，离线单测 `net472` / `x64`，MCP 服务端 `net10.0`）+ 本机 Steam 版《They Are Billions》

```powershell
# 1. 首次克隆后，从本机游戏主程序导出编译期只读引用库到 lib/（不会修改游戏文件）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/extract_sdk.ps1

# 2. 构建 Release 版本 Mod 并运行离线 L1 单元测试
dotnet build src/TABCoopMod/TABCoopMod.csproj -c Release
dotnet test tests/TABCoopMod.Tests/TABCoopMod.Tests.csproj -c Release --nologo

# 3. 打包面向玩家的纯解压发行压缩包（输出至 dist/）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/package_release.ps1

# （可选）开发机部署/卸载到本机游戏目录（部署前请确保游戏已关闭）
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/install_mod.ps1
pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File scripts/uninstall_mod.ps1
```

### 目录结构
```text
TABCoopMod/
├── README.md                           # 项目简介、玩法特性、玩家指南与地图开发指引入口
├── docs/                               # 工程规范、架构设计、协议与验收报告（00~31 + archive）
├── examples/
│   └── TABCoop_MapAuthor_SDK_v1/       # 多人自定义地图作者接入指南与 .TABProject/.TABLevel 示例包
├── scripts/                            # SDK 提取、构建部署、打包与回归/压测脚本
├── lib/                                # 本地提取的只读引用程序集（由 extract_sdk.ps1 生成，已 gitignore）
├── tests/
│   └── TABCoopMod.Tests/               # 离线 L1 单元测试 (.NET Framework 4.7.2, x64)
└── src/
    ├── TABCoopMod/                     # Mod 主工程 (.NET Framework 4.6, x64)
    └── TABCoopMod.Mcp/                 # 独立自动化控制/MCP stdio 服务端 (.NET 10)
```

### 技术文档索引
| 文档 | 内容说明 |
| :--- | :--- |
| [`docs/00_DEV_GUIDE.md`](docs/00_DEV_GUIDE.md) | 工程铁律、CLR / HarmonyX 踩坑手册与工具链规范 |
| [`docs/01_PRD_AND_GAMEPLAY.md`](docs/01_PRD_AND_GAMEPLAY.md) | 执政官 + 独立基地双模式玩法设计、状态划分与协同规则 |
| [`docs/02_ARCHITECTURE_DESIGN.md`](docs/02_ARCHITECTURE_DESIGN.md) | 注入机制、确定性沙盒、指令回放与内存快照流 |
| [`docs/03_REVERSE_ENGINEERING_MAP.md`](docs/03_REVERSE_ENGINEERING_MAP.md) | 逆向符号映射表（28 节 494 字段）与原生引擎行为说明 |
| [`docs/04_NETWORK_PROTOCOL.md`](docs/04_NETWORK_PROTOCOL.md) | 传输抽象、`DirectFastPath` / `LanTcp`、包头协议、`NetCommand` 与 `StateHasher` v3 |
| [`docs/05_DEVELOPMENT_ROADMAP.md`](docs/05_DEVELOPMENT_ROADMAP.md) | 分阶段里程碑与源码交付物清单 |
| [`docs/06_PROJECT_STATUS.md`](docs/06_PROJECT_STATUS.md) | 版本演进总览、当前门禁实测状态与下一步待办 |
| [`docs/07_TESTING_AND_MCP.md`](docs/07_TESTING_AND_MCP.md) | L1 单测、自动化回放验证、Chaos 故障注入、异构算力压测与控制通道指南 |
| [`docs/08_RTS_SYNC_COMPARISON_AND_FUTURE_OPTIMIZATIONS.md`](docs/08_RTS_SYNC_COMPARISON_AND_FUTURE_OPTIMIZATIONS.md) | 经典 RTS 同步机制对比与后续优化评估 |
| [`docs/09_MULTIPLAYER_BALANCE_DESIGN.md`](docs/09_MULTIPLAYER_BALANCE_DESIGN.md) | 多人执政官生存新局平衡性设计与数值模型 |
| [`docs/10_STEAM_P2P_TEST_ANALYSIS_AND_OPTIMIZATION_PLAN.md`](docs/10_STEAM_P2P_TEST_ANALYSIS_AND_OPTIMIZATION_PLAN.md) | Steam P2P 跨机实测分析与四阶段优化方案 |
| [`docs/11_SYNC_OWNERSHIP_AND_VISUAL_SMOOTHING.md`](docs/11_SYNC_OWNERSHIP_AND_VISUAL_SMOOTHING.md) | 控制权差分对齐与单位移动全场景视觉插值平滑方案 |
| [`docs/12_STEAM_P2P_BUGS_AND_FIXES_20261116.md`](docs/12_STEAM_P2P_BUGS_AND_FIXES_20261116.md) | Steam P2P 实测 Bug 排查与修复记录（`v0.1.2` / `v0.1.3`） |
| [`docs/13_ASYNC_ALIGNMENT_AND_RESYNC_OPTIMIZATION_PLAN.md`](docs/13_ASYNC_ALIGNMENT_AND_RESYNC_OPTIMIZATION_PLAN.md) | 对齐重载频率优化、异步增量修补设计与视觉平滑规划 |
| [`docs/14_MULTI_FACTION_MODE_DESIGN_AND_ROADMAP.md`](docs/14_MULTI_FACTION_MODE_DESIGN_AND_ROADMAP.md) | 独立基地（多阵营）合作模式策划决策、技术架构与路线图 |
| [`docs/15_STEAM_P2P_BUGS_AND_FIX_PLAN_20261120.md`](docs/15_STEAM_P2P_BUGS_AND_FIX_PLAN_20261120.md) | Steam P2P 多阵营实测 Bug 排查与修复方案（`v0.2.0`：编队/A键/DirectFastPath/Proyectile） |
| [`docs/16_ZOMBIE_PROMOTION_BTK_AND_DENSITY_OPTIMIZATION.md`](docs/16_ZOMBIE_PROMOTION_BTK_AND_DENSITY_OPTIMIZATION.md) | 独立基地模式僵尸升格 BTK 权重模型与密度优化分析（`v0.2.2+`） |
| [`docs/17_STEAM_P2P_BUGS_AND_PERF_ANALYSIS_20261121.md`](docs/17_STEAM_P2P_BUGS_AND_PERF_ANALYSIS_20261121.md) | Steam P2P 实测 Bug 排查与终极波次卡顿诊断报告（`v0.2.5`） |
| [`docs/18_MULTIFACTION_PERF_NET_AND_MULTITHREADING_DESIGN.md`](docs/18_MULTIFACTION_PERF_NET_AND_MULTITHREADING_DESIGN.md) | 多阵营模式性能瓶颈根治、网络协议压缩与确定性多线程优化技术方案 |
| [`docs/19_DETERMINISTIC_RNG_AND_FORK_JOIN_MULTICORE_PLAN.md`](docs/19_DETERMINISTIC_RNG_AND_FORK_JOIN_MULTICORE_PLAN.md) | 全局无状态确定性随机数与“副核并行+主核统一对齐”多核深化方案 |
| [`docs/20_EXTREME_SWARM_SIMPLIFICATION_AND_TASK_SPLITTING_PLAN.md`](docs/20_EXTREME_SWARM_SIMPLIFICATION_AND_TASK_SPLITTING_PLAN.md) | 极限尸潮剩余瓶颈等效简化与两阶段任务拆分技术方案（Stage 4） |
| [`docs/21_BASE_TELEPORT_FIX_AND_DETERMINISM_AUDIT_20261129.md`](docs/21_BASE_TELEPORT_FIX_AND_DETERMINISM_AUDIT_20261129.md) | 基地空降僵尸根因修复、深度确定性加固与快照双路径分流记录 |
| [`docs/22_PERF_BREAKDOWN_AND_BOTTLENECK_ANALYSIS_20261130.md`](docs/22_PERF_BREAKDOWN_AND_BOTTLENECK_ANALYSIS_20261130.md) | `v0.2.16` 性能退化复盘、全链路计算耗时拆解与当前瓶颈分析 |
| [`docs/23_ZOMBIE_DORMANCY_AND_TIERED_SIM_LOD_PLAN.md`](docs/23_ZOMBIE_DORMANCY_AND_TIERED_SIM_LOD_PLAN.md) | 远场野怪静止休眠、三段式距离降频与物理前置筛选优化方案（Stage 5） |
| [`docs/24_HETEROGENEOUS_CPU_AUDIT_AND_SWARM_BOTTLENECK_NOTES.md`](docs/24_HETEROGENEOUS_CPU_AUDIT_AND_SWARM_BOTTLENECK_NOTES.md) | 单机异构 CPU 压测、跨机高频重载根治、无损感知门控与极限尸潮瓶颈留档 |
| [`docs/25_COOP_TECH_MOBILITY_AND_AOE_BALANCE_DESIGN.md`](docs/25_COOP_TECH_MOBILITY_AND_AOE_BALANCE_DESIGN.md) | 联机扩展科技树：大图机动性与升格环境 AOE 平衡设计及技术实施方案 |
| [`docs/26_SWARM_ALGORITHMIC_OPT_AB_BENCHMARK.md`](docs/26_SWARM_ALGORITHMIC_OPT_AB_BENCHMARK.md) | 后期极限尸潮可开关算法替换模块设计与对比实测报告 |
| [`docs/27_MODLOADER_COMPAT_SUBMOD_AUDITOR_AND_NATIVE_GARRISON.md`](docs/27_MODLOADER_COMPAT_SUBMOD_AUDITOR_AND_NATIVE_GARRISON.md) | `TABModLoader` 双运行时兼容、子模组同步安全自动审计与原生一键上塔技术文档 |
| [`docs/28_FULL_NATURAL_MATCH_STRESS_AND_DRIFT_AUDIT.md`](docs/28_FULL_NATURAL_MATCH_STRESS_AND_DRIFT_AUDIT.md) | 全自然长局高密指令压测方法、工具留档与 2P 执政官漂移基线报告 |
| [`docs/29_SYNC_DETERMINISM_GAP_AUDIT_AND_ROADMAP.md`](docs/29_SYNC_DETERMINISM_GAP_AUDIT_AND_ROADMAP.md) | 帧同步确定性漏洞全量审计（85 项基线核对）与后续推进计划 |
| [`docs/30_50_DAYS_CHALLENGE_COMPAT_AND_BALANCE_DESIGN.md`](docs/30_50_DAYS_CHALLENGE_COMPAT_AND_BALANCE_DESIGN.md) | 50 日挑战（1559552741）及通用随机规则地图 L1~L3 兼容、平衡与 `Author SDK v1` 协议文档 |
| [`docs/31_VIRTUAL_DISPLAY_FOR_AUTOMATED_TESTS.md`](docs/31_VIRTUAL_DISPLAY_FOR_AUTOMATED_TESTS.md) | 自动化测试用 Parsec 虚拟显示器方案、可复用工具与避坑记录 |
| [`examples/TABCoop_MapAuthor_SDK_v1/README_多人地图开发者接入指南.md`](examples/TABCoop_MapAuthor_SDK_v1/README_多人地图开发者接入指南.md) | 原版地图编辑器零改包接入联机/多阵营的作者指南与两套完整工程示例 |
| [`docs/archive/`](docs/archive/SESSION_CHANGELOG_S1_TO_S6.md) | 早期深度根因复盘与会话 1~6 历史演进日志 |

</details>
