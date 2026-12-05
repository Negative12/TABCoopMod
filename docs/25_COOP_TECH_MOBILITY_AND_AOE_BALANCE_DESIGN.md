# 25 — 联机扩展科技树：大图机动性与升格环境 AOE 平衡设计及技术方案

> **整理日期**: 2026-12-03（基于基线 `v0.2.23` 逆向、BTK 测算与实机验证）
> **状态**: **已实装并通过全链路双开实机验收**（多阵营 `Balanced` + 执政官 `BalancedPlus` + 原版档隔离 + 确定性回放 0 回退；同步修复联机主/客机暂停恢复死锁）
> **适用范围**: **仅限 Mod 新建生存地图（`IsModCreatedLevel == true`）** 下的 **多阵营 `Balanced` / `BalancedPlus`** 与 **执政官 `BalancedPlus`** 三档预设；其余预设、单人模式与一切非 Mod 建立地图（原版单人档、自定义 `.zxmap`、创意工坊图、社区挑战）**完全零改动、按钮隐藏、逻辑短路**。
> **关联文档**: [`14_MULTI_FACTION_MODE_DESIGN_AND_ROADMAP.md`](14_MULTI_FACTION_MODE_DESIGN_AND_ROADMAP.md)、[`16_ZOMBIE_PROMOTION_BTK_AND_DENSITY_OPTIMIZATION.md`](16_ZOMBIE_PROMOTION_BTK_AND_DENSITY_OPTIMIZATION.md)、[`23_ZOMBIE_DORMANCY_AND_TIERED_SIM_LOD_PLAN.md`](23_ZOMBIE_DORMANCY_AND_TIERED_SIM_LOD_PLAN.md)

---

## 第 1 章：背景痛点与设计目标

在 `v0.2.0 ~ v0.2.23` 实装多阵营大地图（`360×360` 2P / `416×416` 3P，可玩面积达原版 `1.98× ~ 2.64×`）与高阶僵尸 BTK 升格压缩机制后，中后期实战暴露出两项紧密耦合的平衡痛点：

1. **大图战略机动不足**：
   - 多阵营地图面积翻倍且分离出生基地间距达 `80 ~ 105` 格，以狙击手/路西法/死神（基础移速 `1.8`）为代表的低机动兵种在防线换防与跨基地支援队友时耗时过长。
   - 若简单将原版狙击手移速市长改为常驻狙击手专属科技，会抹平狙击手在野外的最后短板，进一步挤压 AOE 与机动兵种生存空间；而将加速限定在**己方+盟友联合电网内**，既彻底消除领地调防与跨基地救火的跑图痛苦，又天然保留野外推进时“需铺电网或靠高机动兵种探路”的策略深度。
2. **升格环境下 AOE 单位与防线相对狙击手显著弱势**：
   - 升格机制在控制同屏刚体总数的同时，将边界区 T3 特感密度推升至原版 **`1.55× ~ 1.64×`**（`VO 900%` 达 `301.8 ~ 326.8 / 千格`；`Caustic` 腐蚀毒海倾向可达 `2.5× ~ 3.0×`），后期进攻波次溢出杂兵亦按 `Chubby 8:1 / Venom 5:1 / Harpy 7:1` 与 `Mutant / Giant` 折算。
   - **三重结构性劣势**：
     1. 僵尸数量压缩、单只血甲拔高 → 震荡塔无法再靠单发清屏，高阶精英与 Boss 贴墙拆防线极快；
     2. 引擎底层 `CLife.#=zXdArBkQ=` 强制令 `ZXDamageType.ZombieVenom` **完全无视物理护甲（`useArmor = false`）**，高密度升格毒液齐射可隔墙迅速融化无天然毒抗的死神、泰坦、狙击手与震荡塔/石墙防线；
     3. 狙击手 **0 石油持续消耗**，而路西法/死神/泰坦全部受限于稀缺的**石油持续维护费（`OilGen < 0`）**，同等经济下机械 AOE 兵力规模远无法与狙击手海抗衡。

**核心设计原则**：
- **克制且贴近原版 TAB 味**：不削弱狙击手手感，不引入复杂的每帧 DOT 或多套新状态机，通过 **4 项精准事件驱动科技 + 2 项共享奇观永久自动进阶**，以最小认知与性能代价重塑机动性与 AOE 体系的不可替代性。
- **团队协作正反馈**：科技本身由**每人独自研发**；**不朽学院**与**闪电尖塔**沿用既有**全队共享众筹奇观**机制，全队任一成员建成即永久触发进阶（被毁不回退）；**阿特拉斯转化器**维持**每人自建**定位，新增抗酸研发使其在石油充足局也具备高战略建造价值。

---

## 第 2 章：生效范围门控规则

为确保原版纯净体验、自定义地图及非升格预设不受任何影响，四项科技、两项奇观进阶与对应战斗/经济钩子统一受单一权威开关 `CoopTechManager.IsFeatureEnabled` 门控：

| 游戏模式 | 地图来源 | 平衡预设 (`BalancePreset`) | 扩展科技树是否生效 |
| :--- | :---: | :---: | :---: |
| **多阵营模式 (Multi-Faction)** | Mod 新建生存 (`IsModCreatedLevel = true`) | **`Balanced`（联机均衡）** | **✅ 生效** |
| **多阵营模式 (Multi-Faction)** | Mod 新建生存 (`IsModCreatedLevel = true`) | **`BalancedPlus`（联机均衡+）** | **✅ 生效** |
| **多阵营模式 (Multi-Faction)** | Mod 新建生存 (`IsModCreatedLevel = true`) | `Vanilla`（原版纯净） | ❌ 禁用（零改动） |
| **执政官模式 (Archon)** | Mod 新建生存 (`IsModCreatedLevel = true`) | **`BalancedPlus`（联机均衡+）** | **✅ 生效** |
| **执政官模式 (Archon)** | Mod 新建生存 (`IsModCreatedLevel = true`) | `Balanced` / `Vanilla` | ❌ 禁用（零改动） |
| **任意联机或单人模式** | 非 Mod 地图（原版单人档 / 自定义 `.zxmap` / 创意工坊 / 社区挑战） | 任意 | ❌ 禁用（零改动） |

> [!IMPORTANT]
> **双模式架构要求**：由于执政官 `BalancedPlus` 同样开启本系统，且执政官模式不启用 `FactionContextManager` 多阵营账本，因此所有 4 项科技与 2 项奇观永久标志的逻辑、持久化（`ScriptVariables`）与校验和均需**同时支持多阵营（`FactionContextManager`）与执政官单阵营（原生 `ZXLevelState`）双路径**。

---

## 第 3 章：四项新增科技与两项奇观进阶完整设定

### 3.1 总览规格表

| # | 内部标识 (`CoopTechId`) | 中文名 / 英文名 | 研发建筑 (`AvailableFor`) | 解锁前置 | 建议价格 | 研发时长 | 基础效果（个人独立研发） | 共享奇观永久进阶（建成即永久保留） |
| :-: | :--- | :--- | :---: | :--- | :---: | :---: | :--- | :--- |
| **1** | `CoopTech_GridMobility` | **电网机动**<br>*Grid Mobility* | **兵营**<br>(`SoldiersCenter`) | 本阵营已建**石工坊**<br>(`StoneWorkshop`) | **800 金** | **40 秒**<br>*(1200 ticks)* | 本阵营**全部单位**（步兵 + 机械）在**己方+盟友联合电网**内移速 **+15%**（与狙击移速市长**严格加算**） | 团队任一成员曾建成**不朽学院**（`TheAcademy`）→ 自动永久升至 **+30%** |
| **2** | `CoopTech_ShockSuppression` | **电磁压制**<br>*Electromagnetic Suppression* | **铸造厂**<br>(`Foundry`) | 本阵营已研**震荡塔科技**<br>(`TechShockingTower`) | **1600 金** | **50 秒**<br>*(1500 ticks)* | 己方**震荡塔**命中目标后，目标**攻击频率降低 30%**（攻击总周期 `× 10/7`），持续 **5 秒**（`150 ticks`）；默认不对 Boss 生效 | 团队任一成员曾建成**闪电尖塔**（`TheSpire`）→ 自动永久对 **Boss（`ZombieGiant` / `ZombieMutant`）生效** |
| **3** | `CoopTech_MechOilEfficiency` | **机械节油**<br>*Oil Conservation* | **机械台（工程中心）**<br>(`AdvancedUnitCenter`) | 本阵营建成机械台即可 | **2000 金** | **55 秒**<br>*(1650 ticks)* | 本阵营**机械单位**（`Lucifer` / `Thanatos` / `Titan`）**石油持续消耗减半**（含存量/新造单位、训练门控与队列预留；暂不对建筑生效） | — |
| **4** | `CoopTech_AcidResistantCoating` | **抗酸涂层**<br>*Acid-Resistant Coating* | **阿特拉斯转化器**<br>(`TheTransmutator`) | 本阵营自建阿特拉斯转化器 | **1200 金** | **45 秒**<br>*(1350 ticks)* | 本阵营**全部单位与建筑**获得 **40% 酸液抗性**（对 `ZXDamageType.ZombieVenom` 伤害**乘算 `× 0.60`**，最低 1 点） | — |

> [!NOTE]
> **研究完成永久保留规则**：原版 `Building.OnSceneRemoved` 在工坊被拆/被毁时会通过 `OnlyOnceCommandsExecuted` 回收该建筑研发过的科技计数。针对这 4 项联机扩展科技，研发完成后**永久归属该阵营**，绝不因对应兵营/铸造厂/机械台/转化器后续被拆或被毁而丢失科技；共享奇观（`TheAcademy` / `TheSpire`）亦在**首次完工瞬间**置位永久标志，后续奇观被毁不回退 `+30%` 移速或对 Boss 减攻速权限。

---

### 3.2 细化机制论证与数值测算

#### 3.2.1 电网机动 & 原版狙击移速市长（John C. Cogsworth）叠加方式对比

经核实，原版生存模式狙击手移速市长 **John C. Cogsworth（Level II，200 人口解锁）** 提供的实际词条为：**狙击手移动速度 `+50%`**（基础移速 `1.8 → 2.7`，由 `ZXDefaultParams.#=zw2hjvSf99fNr` 原地乘改 `Params.RunSpeed`，且在野外无电网区同样全图常驻）。

对比三种叠加规则在 **联合电网内**（不朽学院建成后 `+30%` 档位）的各兵种移速阶梯：

| 单位类型 | 原版基础移速 | 电网 `+15%`（石工坊） | 电网 `+30%`（不朽学院） | 抽到 Cogsworth (`+50%`) 后野外移速 | 抽到 Cogsworth 后电网 `+30%`：<br>**方案 A：取最大值 (`max`)** | 抽到 Cogsworth 后电网 `+30%`：<br>**方案 B：严格加算 (`+80%`) 🎯推荐** | 抽到 Cogsworth 后电网 `+30%`：<br>**方案 C：乘算 (`×1.95`)** |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| **游侠 (`Ranger`)** | `4.00` | `4.60` | `5.20` | `4.00` | `5.20` | **`5.20`** | `5.20` |
| **泰坦 (`Titan`)** | `3.00` | `3.45` | `3.90` | `3.00` | `3.90` | **`3.90`** | `3.90` |
| **士兵 (`SoldierRegular`)** | `2.40` | `2.76` | `3.12` | `2.40` | `3.12` | **`3.12`** | `3.12` |
| **狙击手 (`Sniper`)** | `1.80` | `2.07` | `2.34` | `2.70` | `2.70` *(科技完全白点)* | **`3.24`** *(石工坊档 `2.97`)* | `3.51` *(过度膨胀)* |
| **死神 / 路西法** | `1.80` | `2.07` | `2.34` | `1.80` | `2.34` | **`2.34`** | `2.34` |

**决策结论 —— 采用方案 B（严格加算）**：
1. **保住抽选 T0 市长的正反馈**：若采用 `max`，一旦抽到全队共享的 John C. Cogsworth，全队 2~3 名玩家的狙击手在电网内对兵营科技与不朽学院移速升级均 **0 收益**，玩家会感觉花钱点了无效科技或怀疑遇到 Bug。
2. **避免乘算失控**：严格加算下，狙击手吃满 `+50% (市长) + 30% (不朽学院电网) = +80%` 后移速为 `3.24`，仍显著慢于电网内泰坦（`3.90`）与游侠（`5.20`），仅略高于电网内士兵（`3.12`），且**离开电网到野外清图立刻回落至 `2.70`**，绝不破坏兵种机动阶梯。
3. **通用零硬编码公式**：利用引擎自带的 `ZXEntityDefaultParams.DefaultValues`（保存未受市长修改前的原始基础速度），无需硬编码任何市长 ID：
   $$v_{\text{final}} = v_{\text{vanilla}} + v_{\text{vanilla}} \cdot \frac{v_{\text{defaultBase}}}{v_{\text{currentBase}}} \cdot b_{\text{grid}}$$
   - 其中 $v_{\text{vanilla}}$ 为 `CMovable.#=zRwhr6_cVbBr_()` 原版返回值（已含地形速度因子与市长加成），$b_{\text{grid}} \in \{0.15, 0.30\}$。
   - 无市长修饰时 $v_{\text{defaultBase}} / v_{\text{currentBase}} = 1$，退化为精确 $v_{\text{vanilla}} \times (1 + b_{\text{grid}})$；有 `+50%` 市长时该比值为 $1 / 1.5$，精确给出 $(1.5 + b_{\text{grid}}) \times v_{\text{defaultBase}} \times \text{terrainFactor}$。

---

#### 3.2.2 电磁压制（震荡塔降低攻速 30%）的等效防御收益与时长设计

- **有效防线承伤倍率**：
  将受击目标攻击频率降低 $30\%$（$f' = 0.70 f$），等价于单次攻击周期拉长至：
  $$T' = \frac{10}{7} T \approx 1.4286\,T$$
  在不改变任何城墙/防御塔血量上限的情况下，使震荡塔覆盖区内**城墙、防御塔与前排抗线部队（路西法/泰坦/士兵）的有效抗击打时间提升 `+42.86%`**！
- **持续时长锁定 `5 秒`（`150` 确定性逻辑 ticks @ 30Hz）**：
  - 原版震荡塔充能/攻击周期约 `4.0 秒`（`AttackSpeed = 0.25/s`），且 `ShockingTower.OnUpdate` 在 `Charge >= 1f && IsIAFrameModule(20)` 时触发放电（最多额外 `0.67s` 采样延迟）。
  - Debuff 持续 `5.0 秒`（`150 ticks`）可保证连续处于震荡塔射程内的胖子、女妖、变异体与巨人**全程无缝覆盖减攻速**，不会出现放电间隙瞬间恢复原攻速的抽搐现象；一旦脱离电击范围 5 秒后自然解除。
- **Boss 判定范围与原版攻击周期实测（`v1.0.14.29` 启动日志实锤）**：
  - `TheyAreBillions.exe` 中 `ZX.Entities.Zombie` 全部 14 个派生类里，Boss 级单位严格为且仅为 **`ZX.Entities.ZombieGiant`（巨人）** 与 **`ZX.Entities.ZombieMutant`（变异体）**。
  - 各僵尸攻击命令完整周期 `cycleMs = TimePreAction + TimeAction + TimePostAction + TimeLoad` 及对应 `+3/7` 延长量 `extraWaitMs = (cycleMs * 3 + 3) / 7` 实测如下：
    - `ZombieWeak*` / `ZombieMedium*` / `ZombieStrongA`：`1000ms` → `+429ms`
    - `ZombieWorker*`：`900ms` → `+386ms`；`ZombieDressedA`：`800ms` → `+343ms`
    - `ZombieHarpy`：`300ms` → `+129ms`；`ZombieVenom`：`2000ms` → `+857ms`
    - `ZombieGiant`：`1100ms` → `+471ms`；`ZombieMutant`：`500ms` → `+214ms`
  - 闪电尖塔建成前跳过上述两类 Boss；全队任一成员建成闪电尖塔后永久置位 `SpireEverCompleted = true`，此后所有已研发《电磁压制》阵营的震荡塔均可将贴墙砸线的巨人与变异体攻速压低 `30%`。

---

#### 3.2.3 抗酸涂层（阿特拉斯转化器）基于 BTK 模型的抗性比例测算

1. **引擎底层伤害公式与 `v1.0.14.29` 精确基线实锤（`CLife.#=zXdArBkQ=` + `[CoopTechBaseline]`）**：
   ```csharp
   if (damageType == ZXDamageType.ZombieVenom)
   {
       damage = (int)Math.Round(Params.VenomDamageFactor * (float)damage);
       useArmor = false; // Completely ignores Params.Armor!
   }
   ```
   - 毒液（`ZombieVenom`，`HP=120 / Arm=0.10 / VDF=0.00 / Spd=1.75 / cycle=2000ms`）单发基础酸液伤害 `30`（攻速 `0.5/s`，射程 `4.5` 格，带范围溅射），**无视全部物理护甲**，仅受目标 `VenomDamageFactor` 缩放。
   - 本机 `v1.0.14.29` 实测实体原始基线：
     - **步兵**：`Ranger(HP=60, VDF=1.00, Spd=4.00)`、`SoldierRegular(HP=120, Arm=0.40, VDF=0.50, Spd=2.40)`、`Sniper(HP=150, Arm=0.05, VDF=1.00, Spd=1.80)`；
     - **机械单位**：`Lucifer(HP=500, Arm=0.25, VDF=0.35, Oil=-1, Spd=1.80)`、`Thanatos(HP=250, Arm=0.25, VDF=1.00, Oil=-1, Spd=1.80)`、`Titan(HP=800, Arm=0.40, VDF=1.00, Oil=-2, Spd=3.00)`；
     - **防御与奇观**：`WallWood(HP=400, VDF=1.00)`、`WallStone(HP=1000, VDF=1.00)`、`Ballista(HP=1000, Def=500, VDF=1.00)`、`ShockingTower(HP=1000, Def=500, VDF=1.00)`、`Executor(HP=2000, Def=1000, VDF=1.00)`、`TheTransmutator(HP=2000, Def=500, VDF=1.00, Oil=+40)`；
     - **关键僵尸**：`ZombieStrongA(HP=500, Arm=0.15, Spd=1.75)`、`ZombieHarpy(HP=120, Arm=0.10, Spd=5.00)`、`ZombieGiant(HP=10000, Arm=0.30, Spd=4.00)`、`ZombieMutant(HP=4000, Arm=0.10, Spd=6.00)`。
   - 除士兵（`VDF=0.50`，原 50% 毒抗）与路西法（`VDF=0.35`，原 65% 毒抗）外，**游侠、狙击手、死神、泰坦与所有防御建筑均无天然毒抗（`VDF=1.00`）**，且防御塔受 `DeffensesLife` 防线耐久线制约（震荡塔/弩车 `500`，机枪塔 `1000`，掉完即感染）。
2. **升格环境下的毒液密度膨胀基线（引用 `docs/16` & `MultiWaveSwarmPatches.cs`）**：
   - **野图外圈**：VO 900% 边界区 T3 精英真实密度由原版 `199.5 / 千格` 升至独立基地 **`301.8 ~ 326.8 / 千格`**（**`1.51× ~ 1.64×`**）；
   - **种子倾向波动**：标准均衡型毒液权重 `35%`，腐蚀毒海型（`Caustic`, 20% 局概率）毒液权重高达 **`65%`**（局部毒液密度达原版 **`2.5× ~ 3.0×`**）；
   - **后期进攻波次**：溢出低阶杂兵 `75%` 预算按 **`5 : 1`** 折算为 `ZombieVenom`（高于 Chubby `8:1` 与 Harpy `7:1`），中后期同屏齐射毒液数量约为原版同波的 **`1.6× ~ 2.4×`**。
3. **乘算抗性梯度 BTK 对比表**（采用**乘算衰减** `damage_final = Max(1, (damage * (100 - r) + 50) / 100)`，避免路西法因加算变成 `100%` 绝对免疫）：

| 抗性档位 $r$ | 乘算系数 $(1-r)$ | **等效抗毒 BTK 倍率** | 狙击手 (`150 HP`, `VDF=1.00`)<br>单发伤 / 抗吐发数 | 死神 (`250 HP`, `VDF=1.00`)<br>单发伤 / 抗吐发数 | 泰坦 (`800 HP`, `VDF=1.00`)<br>单发伤 / 抗吐发数 | 士兵 (`120 HP`, `VDF=0.50`)<br>单发伤 / 抗吐发数 | 路西法 (`500 HP`, `VDF=0.35`)<br>单发伤 / 抗吐发数 | 震荡塔/弩车防线 (`Def=500`)<br>抗吐发数 | 石墙 (`1000 HP`)<br>抗吐发数 |
| :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| `0%` *(原版)* | `1.00` | `1.00×` | `30` / **5 发** | `30` / **9 发** | `30` / **27 发** | `15` / **8 发** | `11` / **46 发** | **17 发** | **34 发** |
| `30%` | `0.70` | `1.43×` | `21` / **8 发** | `21` / **12 发** | `21` / **39 发** | `11` / **11 发** | `7` / **72 发** | **24 发** | **48 发** |
| `35%` | `0.65` | `1.54×` | `20` / **8 发** | `20` / **13 发** | `20` / **40 发** | `10` / **12 发** | `7` / **72 发** | **25 发** | **50 发** |
| **`40%` 🎯实装** | **`0.60`** | **`1.67×`** | **`18` / 9 发** | **`18` / 14 发** | **`18` / 45 发** | **`9` / 14 发** | **`6` / 84 发** | **28 发** | **56 发** |
| `45%` | `0.55` | `1.82×` | `17` / **9 发** | `17` / **15 发** | `17` / **48 发** | `8` / **15 发** | `6` / **84 发** | **30 发** | **59 发** |
| `50%` | `0.50` | `2.00×` | `15` / **10 发** | `15` / **17 发** | `15` / **54 发** | `8` / **15 发** | `5` / **100 发** | **34 发** | **67 发** |

**推荐值锁定 `40%`（`damage = Max(1, (damage * 60 + 50) / 100)`，实测微调窗口 `35% ~ 45%`）**：
- **精准对冲升格倍率**：`1.67×` 抗毒生存恰好抵消常规升格带来的 `1.55× ~ 1.75×` 毒液密度上涨，把防线与部队承压拉回原版健康体感；
- **保留 `Caustic` 毒海威胁**：面对 `2.5× ~ 3.0×` 腐蚀毒海倾向时，抗酸涂层可防止防线瞬间蒸发，但仍要求玩家保持双层墙与狙击点杀协作，不至于让毒液沦为废怪；
- **路西法平滑强化而不无敌**：乘算后路西法综合毒抗从 `~65%` 升至 `~79%`（单发约 `6` 伤），配合高回血可真正胜任中后期前排抗线喷火清场，但面对极大规模集火仍有阵亡风险。

---

#### 3.2.4 机械节油（仅单位石油持续消耗减半）的纯整数精确结算规则

TAB 引擎中 `ZXEntityDefaultParams.OilGen`、`ZXLevelState.OilProduction`、`OilProductionReserved` 与库存 `Oil` **全部为 `int`**。若直接对单台 `OilGen = -1`（如路西法/死神）逐个做整数除以 2，会面临“向下取整变 `0`（白嫖免油）”或“向上取整仍为 `1`（科技无效）”的两难。

**最终采用的纯整数聚合公式（零浮点、零隐藏状态、显示与扣油 100% 严格一致）**：
- 统计某阵营所有存活**玩家机械单位**（`Unit` 且 `dp.OilGen < 0`，暂不含建筑）的原始石油持续消耗绝对值总和 $R_{\text{alive}} = \sum (-dp.\text{OilGen})$，以及当前所有正在训练/排队中的机械单位原始石油消耗总和 $R_{\text{queued}}$：
  1. **已存活单位实际每 8h 持续耗油（用于顶栏 `OilProduction` 与 8h 扣油结算）**：
     $$U_{\text{alive}} = \left\lceil \frac{R_{\text{alive}}}{2} \right\rceil = \frac{R_{\text{alive}} + 1}{2}$$
  2. **队列预留实际占油（用于 `OilProductionReserved`）**：
     $$U_{\text{queued}} = \left\lceil \frac{R_{\text{alive}} + R_{\text{queued}}}{2} \right\rceil - \left\lceil \frac{R_{\text{alive}}}{2} \right\rceil$$
  3. **准备下单训练一台新单位（原始耗油 $c = -dp.\text{OilGen}$）时的边际净油门控需求**：
     $$\Delta U_{\text{new}} = \left\lceil \frac{R_{\text{alive}} + R_{\text{queued}} + c}{2} \right\rceil - \left\lceil \frac{R_{\text{alive}} + R_{\text{queued}}}{2} \right\rceil$$
- **边界实算自洽验证**：
  - `1` 台死神（`raw=1`）→ `1` 油（杜绝 1 台免费白嫖）；
  - `2` 台死神（`raw=2`）→ `1` 油（第 2 台死神边际需油 **`0`**，两台合耗 1 油！）；
  - `1` 台泰坦（`raw=2`）→ `1` 油（净油产 `+1` 即可直接训练泰坦！）；
  - `10` 台死神 + `10` 台泰坦（`raw=30`）→ `15` 油（规模精确翻倍！）；
  - 当队列里的单位训练完工转为存活单位时，$R_{\text{alive}} + R_{\text{queued}}$ 总和守恒，总占油 $U_{\text{alive}} + U_{\text{queued}}$ **零跳变、零误差**！

---

## 第 4 章：底层技术架构与实现方案（反编译实锤）

### 4.1 整体架构流图

```mermaid
flowchart TD
    Gate["CoopTechManager.IsFeatureEnabled\n(IsModCreatedLevel && (MF Balanced/Plus || Archon Plus))"]

    subgraph Registry["1. 无损科技命令注册与生命周期"]
        ZXGameInit["ZXGame.#=zCr_j9C0uHkPXZ$SDGA==() Postfix\n实例化 4 个原生 ZX.Commands.Technology\n赋予固定唯一 ID 并注入 #=zCj$vlp8="]
        CmdGrid["CCommandable.#=zRhI5xDfzIk02() Postfix\n动态检测空闲 PanelPosition (避开 14/15)\n注入兵营/铸造厂/机械台/转化器菜单"]
        NoRevoke["Building.OnSceneRemoved & ZXCommand.#=znpSJWcQ=\n自定义科技不入 OnlyOnceCommandsExecuted\n拆毁建筑永久保留科技 + 多建筑防重复研发"]
    end

    subgraph Runtime["2. 四大事件驱动战斗与经济热路径"]
        Grid["RealEnergyGrid (ushort[,])\n仅同步 isPreview==false 真实电网\n免疫 OCellAreaCursor 悬停预览污染"]
        Move["CMovable.#=zRwhr6_cVbBr_() Postfix\nO(1) 查联合电网 + DefaultValues 严格加算\n+15% / 不朽学院永久 +30%"]
        Shock["ZXCommand.#=zySWFpQVBW8aiJpKOR5RMuUQ= Postfix\n震荡塔命中写 ExpireTick=cur+150\nZXCommand.#=zPZOGjUTtkdy$ Postfix\nWaitDuration += (cycleMs*3+3)/7"]
        Venom["CLife.#=zXdArBkQ= Prefix\nDamageType==ZombieVenom 且玩家单位/建筑\n纯整数 damage = Max(1, (d*60+50)/100)"]
        Oil["多阵营 FactionContextManager +\n执政官 ZXLevelState Recalc/8h/Train\n聚合 Ceil(raw/2) 精确半油核算"]
    end

    subgraph Sync["3. 奇观永久标志、持久化与锁步同步"]
        Wonder["WonderCrowdfundManager & Patch_Structure_WonderCompletion\nAcademyEverCompleted / SpireEverCompleted 永久置位"]
        Persist["ScriptVariables[TABCoop_CoopTechState] v1\n含奇观标志 + 阵营科技位掩码 + 活跃减攻速表\n同步纳入 StateHasher 校验和"]
    end

    Gate --> Registry
    Gate --> Runtime
    Gate --> Sync
    Grid --> Move
    Wonder --> Move
    Wonder --> Shock
```

---

### 4.2 模块一：无损注入 4 项自定义科技命令（兼容兵营/铸造厂/机械台/阿特拉斯转化器）

#### 4.2.1 规避 CLR 4.6 `internal` 跨程序集继承限制（铁律 #3）
反编译证实 `ZX.Commands.Technology` 与所有原版科技（如 `TechShockingTower`、`TechTheTransmutator`）均为 `internal`，在 Desktop CLR 4.6 下跨程序集声明子类会在运行时触发 `TypeLoadException`。

**解决方案**：
- 直接通过 `Activator.CreateInstance(GameBridge.TypeTechnology)` 创建 **4 个原生 `ZX.Commands.Technology` 实例**，各自通过公开属性 `ID` 赋予确定性唯一常量（采用 `DXHelper_HashCode.From("TABCoop_...")` 生成固定 `int`，与原版命令哈希空间零碰撞），并写入 `ZXGame.#=zCj$vlp8=`。
- **自动获得的原生能力**：
  1. `ZXControlCommand.#=zThX9FxI=()` 判定 `zXCommand is Technology` 自动挂载原版科技角标；
  2. `CCommandable` + `CBuilder` 自动提供原版研究读条、底部状态栏文本、取消退费（`NetCommandType.CancelCurrentOrder`）与联机同步（`NetCommandType.ExecuteCommand`）；
  3. `CCommandable.IDCommand` setter 通过 `ZXCommand.#=zqRskexw=(id)` 按 `ID` 恢复，**研发读条中途存档/读档/Auto-resync 100% 原生恢复进度**！
- **需要配合 Hook 的 7 个 `ZXCommand` / `Technology` 方法**（按 `CoopTechRegistry.TryGetSpec(cmd, out var spec)` 快速分支，非自定义科技 1 纳秒原样放行）：
  1. `ZXCommand.#=zS4$$Lew=()`（参数初始化/重载）：若为自定义科技，跳过读 `ZXRules` 表，直接写入预构造的 `ZXCommandDefaultParams`（`ShowAsCommand = true`、`OnlyOneExecution = true`、`GoldCost`、`BuildingTimeFactor`、`AvailableFor`、`BuildingRequisite`、`Order`、`PanelPosition`）并调用 `#=zAUa9rQAiY6ek()` 刷新内部缓存 `ZXResourcesCost`；
  2. `Technology.#=zRIE20Dk=`（标题）与 `ZXCommand.#=zN6RTGJU=`（描述）与 `ZXCommand.#=zBe_DERidxpqJ`（悬停 `ZXHelp`）：返回多语言（中/英随游戏当前语言或清晰双语）标题、详细效果说明、当前是否已享奇观进阶提示及不可研究原因；
  3. `Technology.#=z03r0ANZ63gzr`（图标）：直接复用原版高清 `DXProjectImage`（无需外部资源打包）：
     - 电网机动 → `TeslaTower` 图标
     - 电磁压制 → `ShockingTower` 图标
     - 机械节油 → `OilPlatform` 图标
     - 抗酸涂层 → `ZombieVenom`（或 `TheTransmutator`）图标
  4. `Technology.#=zXAX1VeKTLe7O`（`IsVisible`）：
     - 若 `!CoopTechManager.IsFeatureEnabled`，强制返回 `false`；
     - 若本阵营已解锁该科技（`OnlyOneExecutedCommandsFinished` 或 `UnlockedCustomTechMask`），返回 `false`（研究后按钮自动消失，与原版科技一致）；
     - 对铸造厂《电磁压制》，**严格在石工坊研发完《震荡塔》（`TechShockingTower`）后才显示**（与原版 `CommandRequisite` 习惯一致，且确保铸造厂 15 槽面板在任意阶段均零重叠）；
     - 规避原版 `EntitiesProvided.All(...)` 空集合返回 `true` 导致误隐藏的问题。
  5. `ZXCommand.#=zKc8Kpc_EaFhf`（`CanExecute`）：
     - 兵营《电网机动》：沿用 `BuildingRequisite = typeof(StoneWorkshop)`（已由 `v0.2.8` `Patch_ZXCommand_CanExecute_BuildingRequisite` 按阵营隔离）；
     - 铸造厂《电磁压制》：校验本阵营已解锁 `TechShockingTower`；
     - **多建筑并发防重（关键！）**：针对可建多座且 `CanQueueCommands == true` 的兵营（`SoldiersCenter`）和机械台（`AdvancedUnitCenter`），扫描本阵营全部存活建筑的 `CurrentCommand` 与 `OrdersQueued`：若任意建筑正在研究或排队了同一自定义科技 ID，直接返回 `false` 并置错误文案 `"Already researching"`，彻底杜绝两座兵营同时点扣双倍金币或同一建筑连点入队 4 次；
     - 若兵营/机械台当前正在训练单位（`cur is Train`），禁止同时把不可排队科技塞进训练队列（`cur != null && cur.ProgressType == Progressive` 时提示 `"Building is busy"`），状态机最干净，杜绝取消/读档/训练队列交互边界。
  6. `ZXCommand.#=znpSJWcQ=`（研究完成）：
     - 写入 `ZXLevelState.OnlyOneExecutedCommandsFinished` 与 `CoopTechManager.UnlockedCustomTechMask[owner]`；
     - **显式跳过 `building.OnlyOnceCommandsExecuted.Add(ID)`**（同时在 `Building.OnSceneRemoved` 的减计数处做双重兜底），保证拆毁/战损建筑永不丢失科技；
     - 若为《机械节油》，立即触发 `RecalculateAllFactions()`（多阵营）或 `ZXLevelState.RecalcResources()`（执政官），存量机械兵油维持即时减半；
     - 在 `Patch_SystemBuilder_NotifyResearchComplete_MultiFaction` 补发自定义科技研发完成的左下角通知条 + 顶栏提示（因 `EntitiesProvided` 为空，原版仅播完成语音不弹条目）。
  7. **`TheTransmutator`（阿特拉斯转化器）奇观命令栏验证与动态 `PanelPosition` 分配（实机确认）**：
     - 反编译与实机证实 `TheTransmutator : Wonder : Building` 原生携带 `CCommandable` 组件，执行限时研发命令时引擎会自动挂载/完成时卸载 `CBuilder`，研发读条与取消退费 100% 原生工作；
     - 实机检测 4 座目标建筑原版槽位占用（`5 列 × 3 行 = 15 格`）：
       - `SoldiersCenter`：原版占 `[1,2,3,5,10,11,14,15]` → 分配 **`PanelPosition = 6`**（第 2 行第 1 列）；
       - `AdvancedUnitCenter`：原版占 `[1,2,3,4,5,10,11,14,15]` → 分配 **`PanelPosition = 6`**（第 2 行第 1 列）；
       - `TheTransmutator`：原版占 `[5,10,14,15]` → 分配 **`PanelPosition = 1`**（第 1 行第 1 列）；
       - `Foundry`：原版 `AvailableCommands` 静态声明了全部 `1..15` 槽（`p1..p4` 经济、`p5:UndoBuilding`、`p6..p9` 防御/奇观、`p10:Repair`、`p11:TechAdvancedUnitCenter/TechMutant`、`p12:TechThanatos`、`p13:TechTitan`、`p14:TechTheTransmutator`、`p15:Destroy`，生存局同时可见不超过 13 个）→ 赋予 **`PanelPosition = 0`**（引擎 `ZXControlCommandsManager` 原生自动顺位填入首个隐藏空槽，实机渲染在第 3 行第 2 列），且在石工坊研出 `TechShockingTower` 前隐藏，**100% 永不撞槽**。

---

### 4.3 模块二：纯净联合电网镜像与移速加算热路径（零预览 Desync！）

#### 4.3.1 重大隐患排查结论：`OCellAreaCursor` 悬停预览污染原版 `energyGrid`
反编译 `ZX.GUI.OCellAreaCursor` 与 `ZXSystemMapLayers.#=zMxZdonzH58cOsMui6Q==` 发现：
- 当本地玩家手持特斯拉塔（或任意 `EnergyTransferRadius > 0` 建筑）建造光标悬停在地图上时，`OCellAreaCursor` 直接调用 `ZXSystemMapLayers.#=zuzVFgSx4Gz1THobHGA==(entity, point, radius, isPreview: true)`，**直接向原版 `uint[,] #=zVXTH1ahoIxQNg$omKQ==` 写入 `+1`**！
- 若移速计算直接读取原版 `energyGrid[x, y] > 0`，本地玩家晃动特斯拉塔预览框就会导致本机路过预览区的单位加速而对端不加速，**必然引发立即 Desync**！

#### 4.3.2 确定性解决方案：`DeterministicEnergyGrid` 镜像矩阵
- 在 `EnergyGridMultiBasePatch` 旁维护一张独立的确定性矩阵 `ushort[,] DeterministicEnergyGrid`（尺寸 `NCells × NCells`，最大 `512 × 512 × 2B = 512 KB`）：
  1. 在 `ZXSystemMapLayers.#=zK$nELVArHhqXXa$0lA==()`（多基地 `RebuildEnergyGrid` 以及执政官单基地 `RebuildEnergyGrid` 结束后）：按真实 `CEnergyTransferer` 活跃节点（或临时清理游标预览后）完整拷贝/重建 `DeterministicEnergyGrid`；
  2. Hook `ZXSystemMapLayers.#=zMxZdonzH58cOsMui6Q==(..., int delta, int radius, bool isPreview)`：仅当 **`isPreview == false`** 时同步更新 `DeterministicEnergyGrid`（注意地形裁剪与 `RebuildEnergyGrid` 保持完全一致）；
  3. 关卡卸载或读档重置时清空重扫。
- **查询性能与线程安全**：`CMovable.#=zRwhr6_cVbBr_()` 直接 O(1) 读取 `DeterministicEnergyGrid[cellX, cellY] > 0`，无锁、零 GC、100% 免疫本地游标悬停与渲染线程干扰。

#### 4.3.3 移速加算 Hook：`CMovable.#=zRwhr6_cVbBr_()` `Postfix`
- 反编译证实 `CMovable.#=z5GPRaBw=` 每逻辑帧调用一次 `#=zRwhr6_cVbBr_()` 计算当前真实移速标量 `#=zLnAE$gO8EOG2`。
- `Postfix` 执行流程（全程零反射，预编译 `DynamicMethod` 读 `CMovable.Entity`、`CMovable.MovementMode` 与 `Params.DefaultValues`）：
  1. `if (!CoopTechManager.IsActive || __result <= 0f) return;`
  2. 仅放行玩家作战/可控单位（`Entity is Human && !(Entity is Colonist)` 或 `Team == Player && Entity is Unit && !(Entity is Colonist)`）；僵尸在第一步类型检查（~1ns）即返回；
  3. `byte owner = CoopSessionManager.IsMultiFactionActive ? FactionOwnershipTracker.GetOwner(ent.ID) : (byte)1;`
  4. `if (!CoopTechManager.HasTechFast(owner, CoopTechBit.GridMobility)) return;`
  5. `if (!DeterministicEnergyGrid.IsCellPowered(ent.CellX, ent.CellY)) return;`
  6. 计算 `float bonus = CoopTechManager.AcademyEverCompleted ? 0.30f : 0.15f;`
  7. 按 `MovementMode` 读取 `curBase`（`Params.RunSpeed` / `WalkSpeed`）与 `defBase`（`Params.DefaultValues.RunSpeed` / `WalkSpeed`），应用严格加算：
     ```csharp
     float ratio = (curBase > 0.0001f && defBase > 0f) ? (defBase / curBase) : 1f;
     __result += __result * ratio * bonus;
     ```

---

### 4.4 模块三：震荡塔减攻速 30% 事件驱动管线（零每帧遍历 + 兼容 LOD / 感知门控）

#### 4.4.1 施加点：`ZXCommand.#=zySWFpQVBW8aiJpKOR5RMuUQ=` `Postfix`
反编译证实 `ShockingTower.OnUpdate()` 对范围内每个目标调用 `currentAttackCommand.#=zPZOGjUTtkdy$` → `#=zySWFpQVBW8aiJpKOR5RMuUQ=(sender, target, damage)`。
- 过滤条件：
  1. `CoopTechManager.IsActive` 且 `sender is ShockingTower` 且 `target is Zombie`；
  2. 目标仍存活（`cLife.IsAlive`）；
  3. `sender` 所属阵营（多阵营按 `GetOwner(sender.ID)`，执政官固定 `1`）已研发 `CoopTech_ShockSuppression`；
  4. 若 `target is ZombieGiant || target is ZombieMutant`，必须满足 `CoopTechManager.SpireEverCompleted == true`。
- 写入状态：
  `ShockSlowAtkExpireTicks[target.ID] = currentSimTick + 150;`（5 秒 @ 30Hz；只存在于主逻辑线程，无并发竞争）。
- 清理机制：僵尸死亡（`CLife` 死亡回调 / `Dispose` / 池回收）时 `Remove(id)`；每 300 ticks 惰性清理少量过期残留，表规模恒定在活跃受击僵尸数百以内。

#### 4.4.2 消费点：`ZXCommand.#=zPZOGjUTtkdy$` `Postfix`
反编译证实所有 14 种僵尸（包含 `BHZombie`、`BHZombieGiant` 两大行为树，涵盖近战、远程 `ZombieVenom` 吐毒及 `ZombieGiant` / `ZombieMutant` Boss 攻击）全部共用 `ZXBehaviour.#=ziIZTZxrT16VN` → `#=zV7zfvS8oEAG4`：
1. `#=zV7zfvS8oEAG4` 先将后摇时长写入 `bData.WaitDuration`；
2. 紧接着立刻调用 `bData.CurrentCmd().#=zPZOGjUTtkdy$(owner, target)`；
3. 随后进入 `DXBehaviour<BData>.Wait()` 读条消费 `bData.WaitDuration`。

因此在 **`ZXCommand.#=zPZOGjUTtkdy$` `Postfix`** 中：
1. `if (!CoopTechManager.IsActive || !(__0 is Zombie)) return;`（所有玩家单位与防御塔 1ns 跳过）；
2. `if (!CoopTechManager.IsShockSlowAtkActive(zombie.ID, curTick)) return;`（未被电击的僵尸 O(1) 跳过）；
3. 读取该攻击命令完整周期（均为整型毫秒 `ms`，来自 `ZXCommandDefaultParams` 缓存）：
   ```csharp
   int cycleMs = p.TimePreAction + p.TimeAction + p.TimePostAction + p.TimeLoad;
   int extraMs = (cycleMs * 3 + 3) / 7; // Exact integer rounding for +42.857% period => -30.0% attack frequency
   ```
4. 通过预编译 `DynamicMethod` 获取 `zombie.GetBehaviour().Behaviour.Data`，将 `bData.WaitDuration += extraMs;`。

**显著工程优势**：
- **零 Lambda 编译器名依赖**：完全避免 Patch 混淆后的匿名闭包；
- **零每帧僵尸扫描**：仅在受电击僵尸实际挥击/吐毒瞬间触发一次整数加法；
- **正向性能协同**：延长 `bData.WaitDuration` 会让僵尸在攻击冷却期间更久停留在 `DXBehaviour.Wait()` 状态，从而被 `v0.2.18` 实装的 `PrecomputedPerceptionManager.IsBehaviourWaiting` 门控免费跳过感知扫描！

---

### 4.5 模块四：抗酸涂层热路径（`CLife.#=zXdArBkQ=` `Prefix`）

- 挂接点：`ZX.Components.CLife.#=zXdArBkQ=(int damage, bool useArmor, ZXDamageType damageType)` `Prefix`（接收 `ref int __0`）。
- 执行逻辑：
  1. `if (__2 != ZXDamageType.ZombieVenom || __0 <= 0 || !CoopTechManager.IsActive) return;`（所有非毒液伤害 1ns 直接跳过）；
  2. `var ent = __instance.Entity;` 若 `ent == null || !GameBridge.IsPlayerEntity(ent)` 直接返回（对玩家所有单位与全部建筑/城墙/防御塔/奇观统一生效）；
  3. `byte owner = CoopSessionManager.IsMultiFactionActive ? FactionOwnershipTracker.GetOwner(ent.ID) : (byte)1;`
  4. `if (!CoopTechManager.HasTechFast(owner, CoopTechBit.AcidResistantCoating)) return;`
  5. 纯整数四舍五入乘算减伤（在原版 `Params.VenomDamageFactor` 缩放与建筑 `DeffensesLife` 截断之前执行，天然保留乘算性质与下限 1 伤）：
     ```csharp
     __0 = Math.Max(1, (__0 * 60 + 50) / 100);
     ```
- **零分配、无锁读、100% 确定性**。

---

### 4.6 模块五：机械单位石油维持减半（双模式完整闭环）

为保证 **顶栏净产油、8 小时实际扣油、训练门控校验、训练队列预留、悬停提示文本** 五处数值分毫不差，且同时兼容**多阵营模式**与**执政官 `BalancedPlus`**，按以下 5 处接入点闭环实施：

1. **统一聚合计算助手 `CoopTechManager.ComputeMechanicalOilStats(byte pid, ...)`**：
   - 定义判定谓词 `IsMechanicalOilUnit(DXEntity ent, int oilGen)`：`oilGen < 0 && ent is Unit`（严格仅限单位，不涵盖发电厂等建筑）；
   - 输入某阵营已存活机械单位原始总耗油 $R_{\text{alive}}$ 与当前所有正在训练/队列中的机械单位原始总耗油 $R_{\text{queued}}$，输出折半后实际耗油 $U_{\text{alive}} = (R_{\text{alive}} + 1) / 2$ 与队列实际占油 $U_{\text{queued}} = (R_{\text{alive}} + R_{\text{queued}} + 1) / 2 - U_{\text{alive}}$。
2. **经济重算（顶栏 `OilProduction` 与 `OilProductionReserved`）**：
   - **多阵营**：在 `FactionContextManager.RecalculateAllFactions()` 汇总 `allUnits` 与 `resOilProd[pid]` 后，若该阵营已研发 `CoopTech_MechOilEfficiency`，将机械单位贡献由 `-R_alive` / `R_queued` 替换为 `-U_alive` / `U_queued`；
   - **执政官 `BalancedPlus` + JIT 内联防线**：严禁直接 Patch 含 `catch when` 的 `ZXLevelState.#=zBpC6By32LAqv()`，改为在它的外层包装方法 **`ZXLevelState.#=zgW9mPqUC4s5b()` (`RecalcResources`)** 上挂载 `Prefix/Postfix`。**关键踩坑防护**：由于 `CoopTechPatches` 按字母序早于 `FactionEconomyAndWonderPatches` 加载，Harmony 包装 `#=zgW9mPqUC4s5b()` 时 CLR JIT 会将内部 1 行的 `NeedsRecalculate()` (`#=zv7139RDgRLf_PO97vA==`) 内联，绕过原有多阵营拦截；因此 `Patch_ZXLevelState_RecalcResources_ArchonHalfOil.Prefix` 直接读取静态字段 `Field_LevelState_NeedsRecalculate`（`#=zQ8Gu1cgXAhdCN50qDUS4pPs=`），在多阵营模式下直接调用 `FactionContextManager.RecalculateAllFactions()` 并返回 `false`，彻底封死任何退回全局重算的通路；在执政官模式下仅当 `__state == true` 时在 `Postfix` 执行单次半油补偿，确保严格幂等。
3. **8 小时周期扣油结算（`Execute8HourStepForPlayer` / `ZXLevelState.#=zgLWBIL0dUIT9ZcCNSQ==`）**：
   - **多阵营**：在 `FactionContextManager.Execute8HourStepForPlayer(pid)` 累加玩家 `Human` 单位 `og` 时，对机械单位改用 `-((raw + 1) / 2)`；
   - **执政官 `BalancedPlus`**：在 `Patch_ZXLevelState_Determinism_EnhancerCacheReset`（已挂接 `ZXLevelState.#=zgLWBIL0dUIT9ZcCNSQ==`）增加 `Postfix`，当执政官 `BalancedPlus` 且已研发 `CoopTech_MechOilEfficiency` 时，按原版实际扣油与折半应扣油的差值 `saved = raw - ((raw + 1) / 2)` 立即补回 `Oil`（受 `ResourceStorage` 上限钳制，或更佳：直接用 `Prefix` 接管 8h 油差补偿，防止 `Oil` 先被多扣掉底线再加回出现 1~2 油边界偏差）。
4. **训练门控与队列预留（`ZXCommand.#=z$HW1u2avGI2so0TLg6a61YZoudmtV6$W8A==` & `Train.#=zEjiaQKLJuj2V5aXjiw==` / `#=z6YYk1ExkWvhWXnV3NQ==`）**：
   - Hook `ZXCommand.#=z$HW1u2avGI2so0TLg6a61YZoudmtV6$W8A==`（训练/建造前检查 `OilProduction >= -OilGen`）：当目标为机械单位且当前阵营已研 `CoopTech_MechOilEfficiency` 时，改用边际增量 $\Delta U_{\text{new}}$ 校验 `OilProduction >= deltaNeed`；
   - 在 `Train.#=zEjiaQKLJuj2V5aXjiw==` / `#=z6YYk1ExkWvhWXnV3NQ==`（原版入队/出队修改 `OilProductionReserved`）中，改为调用 `RecalculateAllFactions()`（或重算当前精确 `U_queued`），彻底消除奇偶单位入队/取消顺序不同造成的 `OilProductionReserved` 漂移！
5. **悬停 UI 提示同步**：
   - Hook `Train.#=zBe_DERidxpqJ` `Postfix`：若当前阵营已研发 `CoopTech_MechOilEfficiency` 且目标为耗油机械单位，将 Tooltip 附加文案中的石油消耗清晰标注折半后数值（例如 `-0.5 Oil/8h (Halved)` / `-1 Oil/8h (Halved)`）。

---

### 4.7 模块六：奇观永久标志、存档持久化、Auto-Resync 与 StateHasher 闭环

#### 4.7.1 奇观永久完工触发（双模式覆盖）
- **多阵营模式**：
  - 在 `WonderCrowdfundManager.HandleConstructionCompleted(kind, entity)` 中：
    - `kind == FunctionalWonderType.Academy` → `CoopTechManager.MarkAcademyCompletedPermanently();`
    - `kind == FunctionalWonderType.Spire` → `CoopTechManager.MarkSpireCompletedPermanently();`
  - 在 `WonderCrowdfundManager.SyncExistingWondersFromScene()` 读档场景扫描发现已完工的 `TheAcademy` / `TheSpire` 时同样补置永久标志（兼容加载已有奇观的旧存档）。
- **执政官 `BalancedPlus` 模式**：
  - 在 `Patch_Structure_WonderCompletion`（监听 `Building/Structure.UpdateEnabled` 离开 `IsBeingBuilt`）与 `OnLevelLoadComplete` 场景扫描中，检测到 `TheAcademy` / `TheSpire` 完工即置位上述永久标志。
- **不回退保证**：`WonderCrowdfundManager.HandleWonderDestroyed` **绝不清零** `AcademyEverCompleted` / `SpireEverCompleted`（闪电尖塔自身的全队电力并网仍维持“存活期间生效”，与本次永久保留的 Boss 减攻速权互不冲突）。

#### 4.7.2 持久化序列化（独立 `ScriptVariables` 键）
在 `ZXLevelState.ScriptVariables` 新增独立键 **`TABCoop_CoopTechState`**（Base64 编码二进制流，版本号 `v1`），由 `FactionOwnershipTracker.SaveToLevelScriptVariables` 与 `TryLoadFromLevelScriptVariables` 统一驱动（只要 `IsModCreatedLevel == true` 即读写，**同时覆盖多阵营与执政官 `BalancedPlus`**）：

```text
[byte Version = 1]
[byte WonderPermanentFlags]          // bit0 = AcademyEverCompleted, bit1 = SpireEverCompleted
[byte UnlockedMask_P1]               // bit0..3 = 4 custom techs for P1 (also used by Archon)
[byte UnlockedMask_P2]               // bit0..3 = 4 custom techs for P2
[byte UnlockedMask_P3]               // bit0..3 = 4 custom techs for P3
[int32 ActiveShockSlowCount]         // Only entries with expireTick > currentSimTick, sorted by EntityId asc
  repeat ActiveShockSlowCount:
    [uint64 EntityId]
    [int32  ExpireSimTick]
```

- **总大小**：平时仅 **9 字节**，终极尸潮交战瞬间 `Auto-resync` 亦仅 **几百字节 ~ 2 KB**，保证中途重同步后 5 秒减攻速 Debuff、奇观永久标志与已研科技 **100% 无损一致**。
- **读档自愈**：加载完 `TABCoop_CoopTechState` 后，与 `OnlyOneExecutedCommandsFinished` 做双向 OR 同步，并自动检查场景中是否已有完工的 `TheAcademy` / `TheSpire` 以兼容旧档。

#### 4.7.3 `StateHasher` 校验融合
新增 `CoopTechManager.ComputeHash()` 纳入 `StateHasher`：
- 混合 `IsFeatureEnabled`、`WonderPermanentFlags`、`UnlockedCustomTechMask[1..3]`；
- 混合活跃 `ShockSlowAtkExpireTicks`（仅计 `expireTick > curTick`，使用与 `EntityId` 绑定且顺序无关的 `Sum + Xor` 混合摘要，零排序分配）。

---

## 第 5 章：性能开销与同步偏差（Desync）审计清单

| 审计项 | 复杂度与终极波次 CPU 估算 | 潜在 Desync 风险与工程防护措施 |
| :--- | :---: | :--- |
| **自定义科技命令可见性/点击** | 仅 UI 选中建筑或指令回放时触发，`~0 ms/tick` | 走原版 `NetCommandType.ExecuteCommand` + 固定 `ID`；多兵营/机械台并发锁步去重；拆毁不删科技。 |
| **电网机动移速加成** | 仅几十~几百个玩家单位每 tick 一次数组下标查询，`< 0.02 ms/tick` | **严禁读原版 `energyGrid`**（会被 `OCellAreaCursor` 悬停预览污染）；独立 `DeterministicEnergyGrid` 仅同步 `isPreview == false`；严格加算采用确定性 `DefaultValues` 比值。 |
| **震荡塔减攻速 30%** | 仅命中与僵尸开火瞬间触发，零每帧遍历；反而提升 `IsBehaviourWaiting` 命中率（**零至负开销**） | 严格使用确定性整数 `CurrentTick + 150` 与 `(cycleMs * 3 + 3) / 7`；仅在逻辑主线程读写；活跃表随 `TABCoop_CoopTechState` 同步防 `Auto-resync` 丢 5s 状态。 |
| **全单位与建筑酸液抗性** | 仅 `ZombieVenom` 命中瞬间执行一次整数运算，`< 0.01 ms/tick` | 纯整数 `Max(1, (d * 60 + 50) / 100)`；无锁读 `byte[]` 位掩码；乘算叠加兼容原版 `VenomDamageFactor`。 |
| **机械单位石油维持减半** | 仅经济重算/8h 结算/训练下单时执行，`< 0.01 ms/tick` | 聚合态 `(raw + 1) / 2` 纯整数公式杜绝 0.5 舍入分歧；训练入队/完工/取消实时重算 `OilProductionReserved`；执政官 `BalancedPlus` 走 `RecalcResources` 外层 Postfix 避开 `catch when` IL。 |
| **非生效预设隔离** | 单次 `static bool` 短路，`0 ms` | 非 Mod 地图、单人、多阵营 `Vanilla`、执政官 `Balanced/Vanilla` 全盘短路，确保已有全部门禁（`1_Backup`、`6666` 回放与原版档）零回退。 |

---

## 第 6 章：实装交付与全链路实机验收记录（2026-12-03）

### 6.1 核心代码交付清单

- [`src/TABCoopMod/Sync/CoopTechManager.cs`](../src/TABCoopMod/Sync/CoopTechManager.cs)：范围门控（`IsFeatureEnabled`）、4 项科技规格、纯净确定性联合电网镜像（`_realEnergyGrid`）、奇观永久里程碑、`ScriptVariables["TABCoop_CoopTechState"]` 序列化、执政官半油补偿与 `ComputeHash()`。
- [`src/TABCoopMod/Patches/CoopTechPatches.cs`](../src/TABCoopMod/Patches/CoopTechPatches.cs)：15 个容错 Harmony 补丁类（命令注册、动态防撞槽、`IsVisible`/`CanExecute` 防重、`OnComplete` 永久保留、联合电网同步、`CMovable` 严格加算移速、震荡塔减攻速施加/消费、`CLife` 40% 酸液减伤、`RecalcResources` 多阵营直通 + 执政官半油、训练边际门控与悬停提示）。
- [`src/TABCoopMod/Core/ObfuscatedSymbols.cs`](../src/TABCoopMod/Core/ObfuscatedSymbols.cs) & [`src/TABCoopMod/Core/GameBridge.cs`](../src/TABCoopMod/Core/GameBridge.cs)：第 26 节混淆符号、336/336 全绑定自检（`0 missing`）、零反射热路径委托（`_fastMovableDefaultSpeedRatio` / `_fastZombieAddWaitMs`）与静态字段 `GetLevelStateNeedsRecalculateRaw()`。
- 联动集成：`FactionContextManager.cs`、`WonderCrowdfundManager.cs`、`FactionEconomyAndWonderPatches.cs`、`FactionOwnershipPatches.cs`、`FactionOwnershipTracker.cs`、`CoopSessionManager.cs`、`LockstepClock.cs`、`StateHasher.cs`、`ControlServer.cs`（`coop_tech_diag`）。
- 专项自动化回归脚本：[`scripts/verify_coop_tech_tree.ps1`](../scripts/verify_coop_tech_tree.ps1)。

### 6.2 实机自动化验收结果汇总

| 验收项 | 测试场景与执行脚本 | 实测结论 |
| :--- | :--- | :--- |
| **启动自检与编译** | `dotnet build -c Release` + 游戏内注入 | **0 警告 0 错误**；`GameBridge` **336/336 (`0 missing`)**；Harmony **`Classes OK=195, failed-tolerant=0`**；成功注册 `4/4` 自定义科技命令。 |
| **原版隔离与确定性回放** | `run_replay_verify.ps1` (`1_Backup.zxsav`, 120 ticks) + `verify_coop_tech_tree.ps1` 非 Mod 负向门禁 | **PASS**：120 ticks `identical`（`common=2053, moved=0, maxDx=0, maxDy=0`）；非 Mod 存档 `featureEnabled=False`，所有按钮 100% 隐藏。 |
| **多阵营 `Balanced` 双开全链路 (Suite A)** | `verify_coop_tech_tree.ps1`（Host + Client 双进程 Loopback，>13,900 ticks） | **PASS 100%**：<br>• 4 座目标建筑 UI 零撞槽并经截图目视核验（兵营 `p6`、铸造厂前置隐藏/研后 `p0` 自动空槽、机械台 `p6`、阿特拉斯转化器 `p1`）；<br>• 前置门控 + 多兵营并发防重 + 阵营独立研发（P1=`4/4`, P2=`0/4`）全部通过；<br>• 电网机动：`0.5000 → 0.5750`（+15% 双端一致，P2 维持 `0.5000`）→ 不朽学院后 `0.6500`（+30%）；<br>• 抗酸涂层：P1 游侠 `50 → 30/30`、P1 石墙 `100 → 60/60`、P2 游侠 `50 → 50/50`；<br>• 机械节油：基线 `OilProd=40`，依次排队 `1/2/3/4` 台路西法对应 `39/39/38/38`（偶数台边际为 `0`），完工存活 `38/38`，8h 结算 `895 → 893/893`（精准 `-2`）；<br>• 电磁压制与永久保留：闪电尖塔前 `ZombieWorkerB=True / ZombieGiant=False`，建成不朽学院+闪电尖塔并**击毁全部 7 座研发建筑与奇观**后，4 项科技、`+30%` 移速与 `ZombieGiant` Boss 减攻速 **100% 永久保留**；<br>• 局内 `request_resync` 重同步：完整保留科技位掩码、奇观标志、纯净电网镜像与双端一致哈希（`F8B7BD32F456A539`）；<br>• 日志审计：`MATCH=9`（全段连续 `MATCH`）、`MISMATCH H=0/C=0`、`ERROR H=0/C=0`。 |
| **执政官 `BalancedPlus` 双开全链路 (Suite B)** | `verify_coop_tech_tree.ps1`（Host + Client 双进程 Loopback） | **PASS 100%**：`IsFeatureEnabled=True`；《机械节油》双端解锁后训练 2 台路西法对应 `OilProd -1`，8h 结算 `50 → 49/49`（精准 `-1`）；日志审计 `MATCH=2, MISMATCH H=0/C=0, ERROR H=0/C=0`。 |
| **附带根治：联机主/客机暂停恢复死锁** | `LockstepClock.cs` + `CoopSessionManager.cs`（已在 Suite A 实测房主+客机双方向暂停/恢复闭环） | **PASS**：修复 `pausedTick` 错位 1 帧导致的 Half A（主客机暂停刷出上限未含 `pausedTick + 1`）与 Half B（多阵营客机暂停指令滞留 `_hostSymmetricQueue[pausedTick + 2]`），主客机发起暂停与恢复均零卡死。 |
