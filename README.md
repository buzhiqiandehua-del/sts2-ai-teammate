# AiTeammate v2.0.0 — 《杀戮尖塔 2》本地与联机 2P/4P AI 队友系统

[English](#english) | [中文](#中文)

---

<a name="中文"></a>
## 中文简介

**AiTeammate** 是面向《杀戮尖塔 2》（Slay the Spire 2）的 **2P / 4P 多人协同 AI 队友系统**，支持本地单机双人/四人同屏以及线上多人联机辅助。

## v2.0.0 更新说明（SpireNet 18.7M 纯 C# .NET 9 大脑核心换装 + 4P A10 实测 86.7% 胜率）

1. **核心大脑换装（SpireNet 18.7M 纯 C# `.NET 9 SIMD` 推理引擎）**
   - 引入基于 MIT 协议开源项目 [`zhangandy43/spire-coach`](https://github.com/zhangandy43/spire-coach)（及上游 `YuuLuo/spirenet`、`YuuLuo/spire-advisor`）的 **18.7M 参数纯 C# 神经网络大脑**，全面覆盖战斗出牌/药水、选牌奖励、商店买卖、火堆休息/锻造、路线规划、事件/遗物与手牌/卡组选择；
   - 完整保留 **仅房主安装 Mod（2–3 真人 + AI 混排客机零安装）** 特性，所有 SIMD 推理在房主本地完成并通过原版同步协议广播。

2. **4P 进阶 10（A10）全自动盲测成绩（Clean60，60 局同种子 4P 实测，对比旧版 `v1.7.0-alpha5a.1`）**

| 指标 | 旧版 `v1.7.0-alpha5a.1` | `v2.0.0` (SpireNet) | 变化 |
|---|---:|---:|---:|
| 总胜率（60 局 4P A10） | `0.0% (0/60)` | **`86.7% (52/60)`** | **`+86.7 pp`** |
| 非愚者（Ex-FOOL）阵容 | `0.0% (0/20)` | **`100.0% (20/20)`** | **`+100.0 pp`** |
| 含愚者（FOOL）阵容 | `0.0% (0/40)` | **`80.0% (32/40)`** | **`+80.0 pp`** |
| 卡死次数（Stalls） | `0` | **`0`** | 稳定 0 卡死 |
| 平均抵达楼层 | `31.15` | **`45.55`** | **`+14.40`** |
| 平均战损 | `62.43 HP` | **`35.8 HP`** | **`-26.6 HP`** |

   - 修复 4P 跨座位选牌清理串扰、商店空手离开回退及 12 张手牌布局异常，SpireNet 有效命中率 **`100%`**。

3. **真人联机体验与协同升级**
   - 实机支持真人与 AI 并行出牌，多 AI 间按置信度跨座联合协同决策；新增 **5 秒真人易伤让先机制**（等待真人先上易伤期间 AI 先出非攻击/启动牌，暂缓纯攻击牌直至易伤落地、真人结束回合或超时）；
   - 修复局内点击「放弃（Abandon）」后返回主菜单仍残留「继续游戏」的问题（保留正常「保存并退出」读档能力）；
   - 修复全局安全审计中的 12 项 P0 问题（含卡组转换/删牌/附魔/升级提示位对齐、3P/4P 托管 Bot 覆盖、重开/读档状态清理及 PC 端默认关闭高频 Trace 写盘减负）。

4. **第三方 Mod 自适应热降级与引擎切换**
   - 检测到第三方 Mod 卡牌/遗物/事件、5P+ 人数或缺失 SpireNet 权重时，自动无感热降级至 `legacy` 启发式 + `ModAdaptiveLedger` 自适应引擎；
   - 支持通过 `aiteammate_settings.json` 的 `"brain": "spirenet" | "legacy"` 或环境变量 `AITEAMMATE_BRAIN` 手动切换。

> ⚠️ **安装与致谢说明**：
> - 本版本统一提供完整包 **`AiTeammate-v2.0.0.zip`**（内置 `spirenet/` 权重、旧版兜底权重与运行库、以及 `THIRD_PARTY_NOTICES.md`），**PC 与安卓/移动端均请直接完整安装/覆盖，切勿只替换单个 DLL**。
> - 诚挚致谢并遵循 MIT 开源协议归属：[`zhangandy43/spire-coach`](https://github.com/zhangandy43/spire-coach)、`YuuLuo/spirenet`、`YuuLuo/spire-advisor`（详见压缩包与仓库内的 `THIRD_PARTY_NOTICES.md`）。

## v1.6.2 更新说明（4P 战术修复 + 附魔/火堆/海克斯联机屏障 + postsim_v2 底层设施）

本次更新为**稳定性与 4 人联机战术修复版本**（适配游戏版本 `0.113.0` 及以上）；全部 5 份 `mod/*.json` 冻结权重与 `v1.6.1` **100% 比特一致**。

1. **4P 联机战术优化（PR-A4 / PR-A4.1）**
   - 优化激怒（Enrage）场景下危机防御技能与填充技能的惩罚判定；
   - 强化人工制品（Artifact）对减益药水的拦截校验，改进十万足虫（Decimillipede）集火评分；
   - 回调过激药水解禁策略，避免 Act 2 Boss 前药水过度消耗。

2. **附魔 / 火堆 / 海克斯联机屏障修复（PR-A5）**
   - 为 `NDeckEnchantSelectScreen` 增加严格 Fail-Closed 校验与第三方附魔诊断日志；
   - 修复联机火堆锻造与选牌队列按来源族（`expectedSourceFamily`）匹配，防止过期非战斗条目抢占升级请求；
   - 完善海克斯联机屏障与无头爬塔 Runner 退出/重启判定。

3. **底层评估管线升级（B1）**
   - 新增 `postsim_v2` 47 维候选特征、过量格挡保护及约束式成对重排训练管线（纯离线训练/评估基础设施，不影响当前冻结的线上权重）。

> ⚠️ **手机端 / 安卓安装醒目提醒**：安卓启动器导入 Mod 为**整目录替换**，**安卓 / 移动端更新必须安装 `AiTeammate-v1.6.2-Full.zip`，切勿使用 `CoreOnly.zip` 覆盖**（否则会丢失 6 职业 ONNX 权重与 ORT 运行库）。

## v1.6.1 更新说明（热修复：SyncPlayerData 双发回滚修复 + AI 队友自定义改名）

本次小版本更新修复了混合联机/本地多人的**火堆回血进 Boss 异常回滚 Bug**，并新增**AI 队友自定义改名**功能；5 份 `mod/*.json` 冻结权重与 `v1.6.0` **100% 比特一致**。

1. **修复 `SyncPlayerDataMessage` 双发错位导致火堆满血进 Boss 异常回滚为 1 血的 Bug**
   - 保证混合联机与本地多人下 `SyncPlayerDataMessage` 严格 exactly-once 回包，根治火堆休息回血后进入 Boss 战血量异常回滚至 1 血的状态错位问题。

2. **新增 AI 队友自定义改名**
   - 支持在**选人大厅**与**局内悬浮窗**实时修改 AI 队友名称，自动持久化至 `aiteammate_settings.json`；
   - 对免装 Mod 的联机客机保持**零协议侵入**。

> ⚠️ **手机端 / 安卓安装醒目提醒**：安卓启动器导入 Mod 为**整目录替换**，**安卓 / 移动端更新必须安装 `AiTeammate-v1.6.1-Full.zip`，切勿使用 `CoreOnly.zip` 覆盖**（否则会丢失 6 职业 ONNX 权重与 ORT 运行库）。

## v1.6.0 更新说明（宝箱让选 + 悬浮窗瘦身 + 4P 战斗 AI 与宏观构筑强化）

本次更新新增社区呼声极高的**宝箱让选开关**并精简悬浮窗布局，全面强化 **4P 多人战斗 AI 与宏观构筑**（**1P 单人模式零侵入**），5 份 `mod/*.json` 冻结权重与 `v1.5.1` / `v1.5.2` **100% 比特一致**。

1. **社区新功能：悬浮窗新增 `宝箱让选: 开 / 关` 开关 & 界面瘦身**
   - 默认开启：宝箱房等待真人玩家先选完遗物后，AI 再从剩余遗物中挑选，支持局内热切换；
   - 混合联机房默认保护所有真人玩家，无头自动模式自动跳过；
   - **精简悬浮窗布局**（8 项 → 7 项）：`宝箱让选: 开 / 关` 紧接 `顺序出牌` 之下，移除原 `Mod事件兜底` 按钮（底层默认常开并保留 `unknownModEventSafeFallback` JSON 配置文件开关）。

2. **4P 战斗 AI 全面强化**
   - 修复 `GHOST_IN_A_JAR` 双向死锁与防御药目标误拒 Bug，放开 4P 精英/濒死队友互救药水决策；
   - 修复 `DECIMILLIPEDE_ELITE` 与 `KAISER_CRAB_BOSS` 4P 血量硬编码，对齐 `CrabRagePower`（+6 Str / +99 Block）并补齐双臂跨回合预判；
   - 修复 `KNOWLEDGE_DEMON_BOSS` AI 队友误选 `DISINTEGRATION` Bug 与 `THE_INSATIABLE_BOSS` 逃离牌双重叠算；
   - 补齐 `ReattachPower` / `IllusionPower` / `AdaptablePower` 复活保护识别。

3. **4P 宏观构筑升级（1P 零侵入）**
   - 为多人模式挂载选牌反膨胀动态 Skip、长局成长乘区加权、`FOOL` 构筑防污染保护；
   - 升级商店主动删废牌与 Act 2/3 补 Boss 药水，强化火堆低血保底回血与 Smith 减费升级。

4. **实测成绩（`Lockbox60`：60 局同种子 4P 对比 `v1.5.0` & 全新 `Clean60` 复验）**
   - 过 Act 1：`85.0%` → **`88.3%`**；
   - 进 Act 3：`23.3%` → **`30.0%`（`+6.7 pp`）**；
   - 抵达 Act 3 Boss：`18.3%` → **`23.3%`（`+5.0 pp`）**；
   - `KNOWLEDGE_DEMON` 致死数腰斩：**`12` → `6`**；
   - Stalls 减半：**`2` → `1`**；
   - 全新 **`Clean60`** 60 局同步复验：过 Act 1 **`88.3%`**，抵达 Act 3 Boss **`23.3%`**。

> ⚠️ **手机端 / 安卓安装醒目提醒**：安卓启动器导入 Mod 为**整目录替换**，**安卓 / 移动端更新必须安装 `AiTeammate-v1.6.0-Full.zip`，切勿使用 `CoreOnly.zip` 覆盖**（否则会丢失 6 职业 ONNX 权重与 ORT 运行库）。

## v1.5.2 更新说明（热修复 + 2.8x 零漂移搜索提速）

本次热修复**根治混合联机与本地多 AI 结束回合卡死（GitHub Issue #6 & B 站反馈）**，同步带来 **2.8x 零漂移束搜索提速**与**启动红字修复**；5 份 `mod/*.json` 冻结权重与 `v1.5.1` **100% 比特一致**，原版 1P 单人模式零侵入。

1. **根治混合联机与本地多 AI 结束回合卡死（GitHub Issue #6 & B 站反馈）**
   - 彻底隔离 `HybridMultiplayerHostBridge` 与 `LocalLoopbackTestNetHost` 的广播共享缓冲区（独立 `PacketWriter` + 入口 `Buffer.BlockCopy` 快照），消除 2+ AI 同局或后进房真人玩家收到被覆写数据包导致卡死在 `EndTurnPhaseOneFlush` 的传输层 Bug。
   - 扩展 `CheckEndTurnPhaseOneWatchdog` 覆盖 `EndTurnPhaseOneFlush(5)` 与 `PlayersReadyToBeginEnemyTurn` 栅栏兜底（≥3.5s 节流定向补票）。
   - 全面修复多 AI 逻辑层串扰：非 Headless 下 `ResolveBotActorTag` 按 `netId` 隔离防止流畅档时间片互踩、修复 `OnEndedTurnLocally:P{id}End` 误清全队账本、补齐看门狗/手动撤回投药后的账本回滚与重试、遍历全体存活 AI 防提前重置、5s 退避跳过与每 Bot 独立冷却。

2. **2.8x 零漂移束搜索提速（缓解 PC / 高配显卡多人联机卡顿）**
   - 引入 `BeamNode` 终态分零漂移缓存、`BeamRootEncounterCache` 根级缓存提升与零堆分配毒循环快照，极端长局每战耗时降低 **61%~65%**（实测提速 **2.6x~2.8x**），决策结果 100% 零漂移。

3. **启动红字修复**
   - 全量替换 `AiTeammateUiOverlays.cs` 中 9 处 `GetViewportRect()` 为安全树内守卫 `SafeGetViewportSize`，消除启动时 `Condition "!is_inside_tree()" is true` 报错。

4. **零回归与权重冻结**
   - 6 套核心离线回归测试全绿（含新增 `test_v152_multi_ai_hotfix.py` 真实共享缓冲区零覆写验证）；5 份 `mod/*.json` 冻结权重与 `v1.5.1` 100% 比特一致，1P 单人模式零侵入。

> ⚠️ **手机端 / 安卓安装醒目提醒**：安卓启动器导入 Mod 为**整目录替换**，**安卓 / 移动端更新必须安装 `AiTeammate-v1.5.2-Full.zip`，切勿使用 `CoreOnly.zip` 覆盖**（否则会丢失 6 职业 ONNX 权重与 ORT 运行库）。

## v1.5.1 更新说明

本次更新专注**移动端流畅档深度顺滑化（Phase 2 & Phase 3）**，彻底消除切房/选牌/商店瞬间与复杂战局中的主线程尖峰卡顿；**PC 高性能档与 Headless 保持 100% 零行为漂移**，全部 5 份 `mod/*.json` 冻结权重零改动。

1. **移动端流畅档 Phase 2：ONNX `Task.Run` 异步卸载 + `SessionLease` 引用计数防 UAF**
   - 在 `AlphaDefectSessionManager` 引入 `SessionLease` 引用计数与无锁延迟释放（含 LRU 淘汰/清缓存/上限熔断保护），配合 `AlphaDefectMacroEngine` 纯数值 `Task.Run` 异步卸载与 `RunGen/RoomGen` 世代校验。
   - 商店、选牌奖励与选遗物（Path A / Path B）接入异步推理与并发防重入/遗物冲突重选，消除切换瞬间的 `50~300ms` 同步卡顿毛刺。

2. **移动端流畅档 Phase 3：`6–8ms` 跨帧 Beam Search 时间片状态机**
   - 将 `DecideLiveDetailedCore` 零漂移拆分为状态初始化、单节点展开与终局收尾三段可复用助手，并在流畅档上线 `StepDecideLiveTimeSlice` 跨帧状态机。
   - 单帧搜索预算收敛至 `6~8ms`（默认 `7.0ms`，总计算上限 `48ms` / `12` 帧），每帧原子推进并严格恢复 `BeamRootCache` 与 `LocalContext.NetId`；盘面变动/清场/切回合/切战即刻失效清零，仅在完成后写入 `0.25s` 冷却。

3. **零回归验证与兼容性**
   - 新增离线并发与时间片单测覆盖（`P2-01~P2-10`、`P3-01~P3-10` 共 `20/20 PASS`），PC 高性能档、Headless、混合联机房及 1P 原版单人模式保持 **100% 零行为漂移**。
   - 5 份 `mod/*.json` 冻结权重保持与 `v1.0.0`~`v1.5.0` **100% 比特一致**。

> ⚠️ **手机端 / 安卓安装醒目提醒**：安卓启动器导入 Mod 为**整目录替换**，**移动端更新必须直接安装 `AiTeammate-v1.5.1-Full.zip`，切勿使用 `CoreOnly.zip` 覆盖**（否则会丢失 6 职业 ONNX 权重与 ORT 运行库）。

## v1.5.0 更新说明

本次更新带来**跨回合 Boss 预测与分层安全红线**、**多人队内意图黑板**、**悬浮窗手动指挥 AI 扔药水（支持自动撤销结束回合后扔药再重结束）**以及**移动端 Phase 1 零行为漂移减负**，并已完成 **Lockbox60 三版同种子配对实测验证**。全部 5 份 `mod/*.json` 冻结权重保持与 `v1.0.0`~`v1.4.1` **100% 比特一致**，1P 单人模式保持零侵入。

1. **跨回合 Boss 预测与分层红线（`CrossTurnBossPredictor5_325`）**
   - 新增跨回合 Boss 行动预测器与分层 TTK 安全红线，配合 `rootSim` 回合历史回填与真实遗物计数器，降低 Boss / 精英战因短视贪攻引发的次回合猝死。
   - 强化 `Enrage` / `AeonGlass` 战术处理与 `DynamicVars` / Ancient 事件评估精度，并修复遗物日志记录异常。

2. **多人意图黑板与条件协同估值（`CoopIntentBlackboard5_320`）**
   - 新增队内共享意图黑板（按版本号精确失效缓存），配合确定性无头协同调度器与 4P 团队协同聚合。
   - 补齐条件型多人遗物 EV 评估（如 `Brimstone` / `PhilosopherStone`），修复易伤 / 多队友协同计分与 4P 药水使用资格 / 增益逻辑。

3. **全新三级悬浮面板：手动指挥 AI 队友投掷药水（`ManualBotPotionCommand5_330`）**
   - 局内悬浮 UI 新增 3 级轻量菜单：**选 AI 队友 → 选药水 → 选目标（友方 / 敌方 / 无目标直投）**。
   - 支持已结束回合的 AI 队友自动执行 **撤销结束回合 → 扔药水 → 重新结束回合**，内置 `350ms` 防抖、上下文令牌校验与执行后 `InvalidateBotCombatPlans("manual-bot-potion")` 自动重规划。

4. **移动端 Phase 1 零行为漂移瘦身 & 跨房稳定性加固**
   - 缓存 `ObserverMode` 与环境反射查询，队伍查询改为零每帧堆分配复用缓冲，空闲期 UI 自动瘦身。
   - 防护 `CardPileCmd.CreateCardNodeAndUpdateVisuals` 视觉空引用（NRE），拦截跨房残留的僵尸 `CombatManager.IsInProgress`，加固混合房 `NetId` 与渲染安全守卫。
   - 延续 `v1.4.1` 对 `CoopVision 2.0.0` 与 `STS2-RitsuLib v0.6.24+` 的兼容修复。

5. **实测战绩（A10 4P 全程配对验证）**
   - **Act 2 `n=40` 实测**：胜局均损 **`29.610` → `25.486 HP`（`-13.9%`）**。
   - **Lockbox60 三版同种子配对（60/60 完赛，阵容 0 不一致，日志 60/60 可读）**：
     - 过 Act 1 Boss（进 Act 2）：Baseline `45/60 (75.0%)` / v1.4.0 `43/60 (71.7%)` / **v1.5.0 `51/60 (85.0%)`（`+13.3 pp` vs v1.4.0）**
     - Act 2 Boss 抵达率：Baseline `25/60 (41.7%)` / v1.4.0 `30/60 (50.0%)` / **v1.5.0 `39/60 (65.0%)`（`+15.0 pp` vs v1.4.0）**
     - 进 Act 3 到达率：Baseline `10/60 (16.7%)` / v1.4.0 `12/60 (20.0%)` / **v1.5.0 `14/60 (23.3%)`（`+3.3 pp` vs v1.4.0）**
     - Act 3 Boss 抵达率：Baseline `4/60 (6.7%)` / v1.4.0 `9/60 (15.0%)` / **v1.5.0 `11/60 (18.3%)`（`+3.3 pp` vs v1.4.0）**
     - 平均止步 Floor：`26.55` / `26.87` / **`30.27`（`+3.40` vs v1.4.0）**；平均战斗数：`11.08` / `11.35` / **`12.93`（`+1.58`）**
     - `DECIMILLIPEDE` 致死：`13 (21.7%)` / `8 (13.3%)` / **`5 (8.3%)`（`-5.0 pp` vs v1.4.0）**
     - 终态分布：胜 `0` / 负 `57` / `timeout` `2` / `crash` `1`（**0 stall**；2 局 `run_timeout_6000s` 均为 Act 3 高层，1 局 Act 3 F38 `process_exit_3221225477` crash）。

> ⚠️ **手机端 / 安卓安装醒目提醒**：安卓启动器导入 Mod 为**整目录替换**，**移动端更新必须直接安装 `AiTeammate-v1.5.0-Full.zip`，切勿使用 `CoreOnly.zip` 覆盖**（否则会丢失 6 职业 ONNX 权重与 ORT 运行库）。

## v1.4.1 更新说明（热修复）

本次热修复精准解决社区反馈的两个第三方 Mod 联机/共存问题，并加固移动端原生触控拖动与初始化容错；战斗逻辑、宏观策略与冻结权重保持 100% 不变：

1. **CoopVision 2.0.0 本地多人共存闪退修复（Issue #4）**
   - 在 `LocalLoopbackTestNetHost.HandleHostBytesToBot` 入口新增 `IsKnownVanillaPacketHeader` 校验（`length >= 9` 且首字节必须在 `MessageTypes` 已注册范围内），拦截 `CoopVision 2.0.0` 向虚拟 AI peer 广播的首字节 `254` 等非原版自定义协议包，不再送入 `NetMessageBus.TryDeserializeMessage` 刷屏报错。
   - 增加按首字节去重节流日志与 `SafePrintErr` 异常隔离。

2. **STS2-RitsuLib v0.6.24+ 添加 AI 连接超时修复（Issue #5）**
   - 新增零硬依赖反射兼容层 `RitsuLibNetChecksumCompat`，在本地多人与联机混排的 3 处 `HandshakeSucceeded` 准入点之前主动通知 RitsuLib 为虚拟 AI peer 分配 `NetChecksums` 连接代际令牌，彻底消除 `message generation 0, active 0` 导致的 `LobbyJoinTimeout`（「unknown 无法加入，连接超时」）。
   - `HybridVirtualPeerPump.EnqueueBotMessageToHost` 优先经由 `NetMessageBus.SerializeMessage<T>` 序列化，保证 RitsuLib 等 Mod 的消息尾扩展 Postfix 对虚拟 AI 同样生效；未装 RitsuLib 时自动安全跳过。

3. **移动端原生触控拖动与初始化防连坐加固**
   - 修复 `AiTeammateUiToggleOverlay.OnPanelGuiInput` 中 `InputEventScreenTouch` / `InputEventScreenDrag` 混用局部与全局坐标的 Bug，改为基于局部锚点的相对增量位移并加入 `6px` 防误触拖动阈值（轻点展开不再误锁自动归位）。
   - 将 `LocalDuoHost.Init()` 内全部 Harmony 补丁拆分为独立 `TryInstallPatch` 异常隔离，并保护 `ModEntry.Init()` 顶层 `new Harmony(...)`，确保安卓兼容层下单条补丁失败绝不连坐阻断悬浮球挂载与 `HybridMultiplayerHostBridge`。

> ⚠️ **手机端安装醒目提醒**：安卓启动器导入 Mod 为**整目录替换**，**手机端更新必须直接安装 `AiTeammate-v1.4.1-Full.zip`，切勿使用 `CoreOnly.zip` 覆盖**（否则会丢失 ONNX 权重与 ORT 运行库）。

## v1.4.0 更新说明

本次更新已完成 **`Lockbox60` 盲测过线验证**，重点带来 4P 宏观互补与续航大修、Act 2 多人机制与稳定性修复、联机建房按钮加固，三份线上冻结权重保持 100% 比特一致（1P 单人模式 100% 零侵入）：

1. **4P 宏观互补与续航大修**
   - 放宽多人火堆过激回血拦截，提升全队高强度推进下的续航稳定性。
   - 引入全队构筑画像（`TeamMacroProfile`）：按全队 AoE / 易伤 / 虚弱 / 群盾覆写边际互补估值，并在火堆打铁时优先升级关键协同牌。
   - 按职业 Logit 量级自适应标准化补正 4P 核心盲区牌；高金币商店新增防无脑空手离开兜底，仅对多人 AI 生效，**1P 单人模式 100% 零侵入**。

2. **Act 2 多人机制与稳定性修复**
   - 根治 `THE_INSATIABLE` 流沙模拟漏传、`DECIMILLIPEDE` 孤立单杀触发复活死循环、`CRUSHER+ROCKET` 误判暴怒与 `KNOWLEDGE_DEMON` 诅咒误选。
   - 修复 P1 选牌跳过双计及奖励/变形界面死锁，并补齐看门狗心跳保护。

3. **联机建房按钮加固**
   - 解除 `LocalMultiControl` 对真实联机大厅「+ 添加 AI 队友」面板的误杀，补齐诊断日志、高 `ZIndex` 防遮挡与安全区适配。

> ⚠️ **手机端安装醒目提醒**：安卓启动器导入 Mod 为**整目录替换**，**手机端更新必须直接安装 `AiTeammate-v1.4.0-Full.zip`，切勿使用 `CoreOnly.zip` 覆盖**（否则会丢失 ONNX 权重与 ORT 运行库）。

## v1.3.0 更新说明

本次更新在 **4P n=40 基准验证（40/40 全胜、0 卡死、0 污染）** 全绿通过的基础上，重点补齐 Act 2/3 Boss 与精英机制建模、愚者（Fool）与多人护盾协同估值、第三方 Mod 避雷体验及热路径性能优化，三份线上冻结权重保持基线不变：

1. **第三方 Mod 避雷与未知事件兜底**
   - **惩罚关键词轻量避雷**：针对未注册的第三方 Mod 卡牌、遗物与事件选项文本，新增中英文负分避雷启发式（诅咒、最大生命减少、每回合扣血/流失、不可移除负面状态等），严格不改变原版事件与原版战斗决策。
   - **未知 Mod 普通事件通用兜底开关**：新增 `UnknownModEventSafeFallback`（默认开启，支持游戏内悬浮面板一键切换 `Mod事件兜底: 开/关` 与旧配置平滑迁移），遇到未知第三方 Mod 普通事件时优先选择安全离开/拒绝/无代价选项，防止同步栅栏死锁。

2. **Act 2/3 Boss、精英与机制语义建模（路线 2）**
   - 补齐 Act 2/3 关键怪物与词条物理建模：`AdaptablePower` 多阶段复活与溢伤/清 Debuff 封顶、`Queen` 与 `TorchHeadAmalgam` 亡语联动、`VitalSpark` 污染与 `Enrage` 区分、`Artifact` 逐层消耗、`WitheringPresence` 第 6 牌枯萎计数、`KaiserCrab` 背面攻击/转向与 `Plating` 自然衰减校正。
   - 补全 Fool（愚者）音符/射箭/乘区机制（`WAH_CHO_KI`、`Tracking`、`Quietus`、`DislikeYou`、`Impaled` 3 击掉箭、`KiVerse`、`Motif`/`LostLute`、`Encore` 等）及 4P 单体/全队加盾协同估值（区分 `SimTeamBlockGained` 与 `SimAllyAddedBlock`，修正 `FAN_OF_KNIVES` 非 Shiv AoE 误判与终局无溢出防伪斩杀）。

3. **Beam Search 热路径零漂移性能优化**
   - 将 `SimCombatOverlay` 内 44 个模拟集合改为惰性按需分配，消除空字典/空集合在 `Clone()` 时的无意义堆分配；在 Beam Search 根节点预计算遭遇战怪物开关与恒定 `preSnap`，大幅降低多队友复杂战局的单步搜索延迟。

## v1.2.7 更新说明

本次更新重点解决联机切房黑屏、手机端卡顿与悬浮窗不可见问题，适配 **《杀戮尖塔 2》v0.115.0**，三份战斗模型权重保持稳定基线不变：

1. **根治商店 & 火堆黑屏死锁（修复 Issue #3 及社区火堆反馈）**
   - 新增按次唯一房间访问标识（`f{TotalFloor}:r{CurrentRoomCount}:id{RoomId}:h{Hash}`），修复同一幕内第 2 次进商店或火堆时因原版房间 ID 归零/重复导致的进出状态键碰撞（此前会跳过离店同步引发主机+客机双黑屏）。
   - 新增混合联机切房离店自愈兜底（`EnsureHybridRoomExitSyncedOnMove`）：切房前若检测到托管 Bot 尚未完成商店/火堆离店同步，自动补发同步信号，彻底防卡死。

2. **移动端终极防卡顿：新增「顺序出牌模式」**
   - 玩家操作回合内 AI 队友完全静默（零搜索、零并发动画、不打断拖牌），玩家点击「结束回合」后 AI 立刻顺序打完手牌并自动结束回合（基于 `CombatManager.AllPlayersReadyToEndTurn` 原版判定，天然防死锁）。
   - 手机端自动默认开启（含旧配置自动迁移 `mobileSequentialTurnMigrated`）；PC 端默认维持并行出牌，可在悬浮窗面板随时一键切换（无头测试模式强制关闭，确保 4P 基准零漂移）。

3. **修复手机端局内看不到 `AI [-]` 悬浮窗**
   - 修复安卓移植版 Mod 加载时机过早导致悬浮窗未挂载的问题，新增自动重挂自愈机制（`EnsureInitialized`）。
   - 适配手机宽屏安全区与触控尺寸（`Layer=128`，支持手指点击与拖拽），点开即可一键切换「顺序出牌」与「流畅/高性能档」。

### v1.2.6 更新说明

### 移动端专项修复（重点解决触屏拖牌掉帧与旧配置未降档问题）
- **加固移动端平台识别**：优先通过 `OperatingSystem.IsAndroid()/IsIOS()` 与 Godot `mobile/android/ios` 特性识别原生移动端启动器，并修复引擎初始化早期调用导致永久误判为桌面端的缓存缺陷。
- **旧配置自动迁移至流畅档**：从 v1.2.4 / v1.2.5 覆盖升级的移动端玩家，首次启动时会自动将旧配置迁移为“流畅档”并关闭本地 `SimWorkerServer`（新增 `mobilePerfMigrated` 一次性迁移标记；迁移后仍可在设置中手动调整）。
- **彻底解决后台刷手牌打断触屏拖牌**：取消战斗中每 450ms 无条件全量刷新手牌 UI（避免周期性触发文本重排与预览重置），改为按需脏位刷新，并在玩家拖拽、出牌或选牌期间严格拦截手牌重绘。
- **消除空等期反复空转重搜**：修复 Bot 计划仅剩“结束回合”或等待玩家先手（`p1-opener-first`）期间每 0.25s 反复重跑完整 Beam Search 的问题；精确命中缓存（`hitExact`）时不再无故丢弃重算。
- **削减主线程峰值阻塞与每帧 GC**：
  - 未开启搜索树透视 UI 时跳过 `CaptureSearchTreeSnapshot` 排序与构串；
  - 移动端流畅档下对首层（`depth == 0`）搜索同样施加 `12.0ms` 时间预算上限，并跳过 NNUE 残差热路径；
  - 缓存 NNUE 房间/幕数与动作队列的反射查询，消除常驻每帧 `WeakReference` 与 `List` 堆分配，关闭 Trace 时在入口直接跳过出牌录制补丁。

### 兼容性与影响范围
- 适配游戏版本：**Slay the Spire 2 v0.115.0**。
- PC 端默认高性能档、原版单人 / 纯真人联机 / 非房主客机路径 **100% 零侵入**；战斗 AI 神经网络权重维持 v1.2.x 稳定版本不变。

### 移动端玩家复测说明
覆盖更新进游戏后，可在 `godot.log` 中确认出现 `[AiTeammate][Mobile] migrated legacy settings -> ...`（表示旧配置已成功降档）。如果在 3P/4P 局中“AI 出牌瞬间同时拖牌”仍有偶发顿挫，欢迎带日志反馈，后续可补充移动端专属「等玩家点完结束回合后 AI 再出牌」模式。

### v1.2.5 正式版更新（移动端流畅与触屏拖牌保护 + 残杀千足虫修血 + 复制防诅咒 + 抽牌堆选牌修复）
1. **移动端（Android/iOS）流畅度与触屏拖牌专项优化**：
   - 自动识别移动平台，默认开启轻量流畅档（单次搜索 12ms 软预算 + 0.25s 冷却）、默认关闭本地 `SimWorker` 端口监听与战内轨迹同步写盘；消除多处每帧未缓存反射与同帧重复轮询；新增 P1 拖牌保护与重绑防打断，解决战内掉帧与“手牌拖一半打不出去”问题（PC 端默认高性能体验零降级）。
2. **修复在线混合房战内三选一/抽牌堆选牌卡死**：
   - 修复如「探寻打击」等触发异步 `CardSelectCmd.FromCombatPile` 状态机选牌时跳过预计算结果导致的卡死与准星残留，并补齐 3P/4P 托管 Bot 覆盖。
3. **优化 Act 2 残杀千足虫（三虫）均衡修血策略**：
   - 接入 `ReattachPower` 终局模拟态评估，取消多虫存活时的最低血集火与假斩杀加分，引导优先压低最高血并同回合全清。
4. **修复手牌/卡组复制类选牌误选「进阶之灾」/诅咒牌**：
   - 修正未知手牌弹窗意图误回退为弃牌逻辑及兜底盲选第 0 张手牌的问题，正面选牌与兜底均自动避开诅咒与状态牌。

### v1.2.4 正式版更新（在线混合房 AI 职业同步 + 本地多 AI 选人与读档缓存修复）
1. **修复在线混合房“调了 AI 职业进局仍全变铁甲战士”**：
   - 修复混合联机大厅下添加 AI 队友与切换职业的异步队列延迟、UI 读取缓存假更新及开局瞬间竞态；在 `StartRunLobby.BeginRunForAllPlayers` 增加开局前同步屏障，并消除观察者早退分支只冲刷入槽包却跳过改职包的撕裂问题。
2. **修复本地多 AI 房选人按钮偶发漏显与读档缓存同步**：
   - 消除本地房进入选人界面时的 16ms 观察者缓存窗口隐患；补齐读档恢复时 P3/P4 职业静态缓存同步。

### v1.2.3 正式版更新（第三幕 CLAWS 转化闪退热修 + 4P 转化护栏加固 + v1.3 协同前置）
1. **P0 闪退热修（第三幕 TANX / CLAWS 0xC0000005）**：
   - 修复 `CardSelectCmd.FromDeckForTransformation` 补丁委托参数签名错配（`Func<CardModel, CardTransformation>` 值类型 ABI 破坏）导致的第三幕古神事件选 `CLAWS` 卡牌转化必现原生闪退；并完成全仓 Harmony 委托参数元数据排雷。
2. **卡牌转化与 4P 护栏加固**：
   - 对齐原版转化过滤条件（排除任务牌 `Quest` 与不可转化牌），收紧多卡转化数量上限与去重；将卡牌转化护栏与选牌探针完整泛化至 P3/P4 队友及混合联机虚拟队友。
3. **v1.3 战内多人 AI 底层前置（线上行为零变动）**：
   - 合入 NNUE / CrossAttn 多人协同特征零初始化兼容框架与战局协同轨迹录制，现有冻结权重实测 0 漂移。

### v1.2.2 正式版更新（并发选牌 / 亡灵契师药水 / F9 热键与 4P 回合控制修复）
1. **修复并发选牌死锁与 3P/4P 战内选牌盲区**：
   - 修复人类对 AI 队友使用「技能药水」叠加「清淤」等战内选牌时的同帧并发选牌死锁（`CombatCard` 与 `Index` 严格按类型 FIFO 匹配，零跨类型错配）。
   - 修复 P1 执行 `UsePotionAction` 跨玩家给 Bot 触发选牌时的归属隔离与 `SignalPlayerChoiceEnded` 恢复协议，并泛化 3P/4P `OverlayStackPushPrefix` 与战内手牌选牌接管。
2. **修复亡灵契师 AI 药水策略与多 Bot 喝药续接**：
   - 补齐亡灵契师 4 瓶专属药水（`BONE_BREW`、`POTION_OF_DOOM`、`POWDERED_DEMISE`、`POT_OF_GHOULS`）的战术评估与 Elite/Boss 场景使用策略，并修复 3P/4P 多 Bot 喝药续接。
3. **解除 F9 热键冲突与修复 4P/混合房回合控制泄漏**：
   - 解除 `F9` 热键双绑冲突（移除 `NCombatUi` 与悬浮结束回合的 `F9` 误绑，仅保留给「禁杀模式 [F9]」，不再误结束玩家回合）。
   - 修复 `ActionQueueOwnerPatch` 切走 `LocalContext.NetId` 缺 `try-finally` 导致的身份泄漏、修复 `ExitActionExecutionScope` 对 P3/P4 及混合房漏解锁 P1 出牌的问题，并将 `ReleaseHold` 限制为仅作用于受管 AI Bot（不再越权影响末位真人玩家）。
   - 补齐观察者模式下 `PotionRebuild` 输入锁计数对称性，并泛化 `ReplayMapVoteAfterRewardGate` 至全员受管 Bot（P2/P3/P4）。

### v1.2.1 热修更新（商店残余黑屏清零 + 4P 离店跟票 + 多人界面适配）
1. **彻底根治商店切房黑屏残余路径与 4P 离店跟票**：
   - 封堵 AlphaDefect 商店购买绕过危险遗物黑名单的问题，并补齐 3 个交互型商店遗物（`LOST_COFFER`、`SMALL_CAPSULE`、`TOY_BOX`，共 34 项）。
   - 修复商店兜底购药走单边接口导致的协议不同步、商店残余奖励组兜底释放，以及混合联机离店栅栏与海克斯选牌的同帧时序抢跑。
   - 修复 4P 商店逛完后队友不跟票与门禁残留（#5.302），并修复 `v0.115.0` 下 `HybridActionResumeAfterChoicePatch` 参数名失效。
2. **修复 3~4 人房战斗卡死与混合房上下文隔离**：
   - 消除战斗动作结束跨线程竞态与悬空分支，泛化 4P 多 Bot 动作在途检测，封堵混合房误切 `LocalContext.NetId`。
3. **修复火堆第三方 Mod 选项黑屏**：
   - 双层拦截禁止 AI 误选未适配的第三方火堆选项（保留「敲牌 → 睡觉 → 跳过」保底）。
4. **修复多人页面「本地联机人数」按钮不显示与排版溢出**：
   - 补齐按钮状态刷新，适配 16:10 / 4:3 分辨率下 5 按钮动态宽度收敛，并补充未知 Mod 弹窗与第三方多控冲突的诊断日志。

### v1.2.0 重大更新（在线混合联机 + v0.115.0 适配 + 全房型黑屏清零）
1. **全新：在线混合多人联机（单端装 Mod 即可带未装 Mod 的好友）**
   - 房主单端安装 AiTeammate，在 Steam / ENet 多人大厅中点击添加 1~2 名虚拟 AI 队友，即可与**完全未安装 Mod** 的远程好友组成 2~4 人队伍共同推图、打 Boss、联机读档续玩。
   - 完整接管全游戏 14 处原版选牌 / 选遗物 / 篝火互疗广播链，并补齐战内与 Hook 选牌后的恢复协议；新增混合联机黑屏诊断看门狗与全房型同步栅栏覆盖。
2. **全面适配《杀戮尖塔 2》v0.115.0 与第三方 Mod 角色**
   - 完成 v0.115.0 全量元数据与状态机校验，修复 v0.115.0 新增的商店离店同步栅栏。
   - 强化多职业与第三方 Mod 角色支持（含第三方 Mod 篝火选项兼容与防卡死保底）。
3. **全房型切房黑屏彻底清零（本地 2~4 人回环 + 在线混合联机双端）**
   - **商店**：补齐离店同步栅栏（解决纯净环境进出商店必黑屏）；修复删牌超时弃单残留与购买锁死；禁止 AI 删牌子选择交回无人可点的手动界面；补全 31 个交互型商店遗物后台安全名单；补齐 4 人局 P3/P4 覆盖与串行购物门禁。
   - **篝火**：统一 AI 决策与校验层的篝火选项语义键（解决选中第三方 Mod 篝火选项触发永久熔断黑屏）；新增「敲牌 → 睡觉 → 紧急跳过」三级防死局保底；修复异常早退导致全员等待永久挂起的致命 Bug。
   - **事件与切幕**：本地回环事件房离房新增超时保险丝；3~4 人局幕切换投票覆盖全员。
4. **联机不同步（StateDivergence）与社区高频 Bug 清零**
   - 修复混合房单边吞掉地图投票导致的主客机双视角撕裂；修复房间 ID 不匹配导致战后 AI 不抓牌 / 不领奖励。
   - 封堵混合房单边动作与并发期本地身份污染；修复 AI 撤销结束回合导致好友视角错乱。
   - 修复「希望灯塔」及能力 / 遗物被动格挡被错误抢回 P1；修复 AI 先结束回合导致 P1「结束回合」按钮翻成「取消」并抽搐。
   - 修复被「沙虫」吞死 P1 后回合切换卡死与读档禁杀锁死；修复 AI 喝药异步计数泄漏死锁。
5. **性能优化（消除联机卡顿与帧尖峰）**
   - 热路径反射缓存与 GC 压降；修复每场战斗开场重复读盘解析权重 JSON 的 I/O 问题；混合联机房收敛主线程搜索软预算并补齐内层循环高频超时早退。

### v1.1.6 精调更新（海玻璃接入 AlphaDefect + 战内增量格挡修复 & 清场免剩费罚）
1. **「海玻璃（Sea Glass）」等可选加牌网格接入 AlphaDefect 宏观选牌（#5.278）**：
   - `CardSelectFromSimpleGridForRewardsPatch` 在安装 AlphaDefect 权重时，优先将海玻璃 15 张跨职业候选牌 + `Skip` 一并送入 `AlphaDefectMacroEngine.EvaluateCardRewardOptions` 推理，按 `logit(card) > logit(Skip) + margin` 精挑核心跨职业牌（上限 3 张，无超越 `Skip` 的牌直接跳过拿 0 张），未装权重时自动回退至动态高分阈值策略。
2. **修复已有格挡时重复计分与清场斩杀多拍多余牌（#5.279）**：
   - 修复 `P2DecisionEngine.cs` 中 `blockedDamage` 未先扣除角色身上已有 `baseBlk` 的漏洞（改为 `ComputeIncrementalBlockedDamage` 按 `remainingIncoming - baseBlk` 封顶），彻底消除身上已有甲时高估大甲牌/溢出多防的倾向。
   - 修复已确认斩杀清场（`boardCleared == true`）时仍扣 `-6.0` 剩余能量惩罚的问题，避免 AI 为消罚分在斩杀后多拍无意义手牌（保留元成长斩杀牌激励）。

### v1.1.5 重要更新（篝火/救驾药水优化 + 多选遗物全量修复 + 多人精准格挡 + NNUE 满血激活）
1. **多人协同篝火校准 & 绝境扔药保 P1（#5.274）**：
   - 新增篝火防溢出白睡硬规则与分幕回血阈值校准（Act 1 普通/Boss 前、Act 2/3 Boss 前），队友健康时优先敲牌滚雪球，告别高血量白睡一觉。
   - 新增 `P1EmergencyPotionRescue`：仅在 P1 已结束回合或无可用能量/保命牌且仍面临致死威胁时，AI 精准给 P1 扔友方防御/回血/无形药，或对威胁怪砸虚弱/斩杀药救驾，绝不在回合初抢扔浪费。
2. **全量修复多卡选择遗物/事件少选与截断（#5.275）**：
   - 修复「美味饼干（Yummy Cookie，升 4）」、「腌制活雾（Preserved Fog，删 3）」、「大~抱抱（Biiig Hug，删 4）」、「空鸟笼（Empty Cage，删 2）」等固定必选多卡场景硬编码截断为 1 张、唯一标签保护未回填及非事件房误放行的问题；对「海玻璃（Sea Glass，`MinSelect=0, MaxSelect=15`）」等可选加牌网格按高分阈值精挑（最多 3 张，无强牌直接跳过 0 张），绝不乱拿 15 张污染牌库。
3. **消除多人 P1 易伤污染 + 精准抑制纯溢出格挡 + 虚弱先手（#5.276）**：
   - 隔离 `AttackIntent.GetSingleDamage` 内部的 `LocalContext.GetMe()`，彻底消除 P1 挂易伤时污染 P2/P3/P4 来袭伤害快照导致的多防问题。
   - 对无 `Barricade / Blur / Calipers / Body Slam / Juggernaut` 留甲或转伤收益的纯溢出格挡施加克制折减与 Reranker 支配保护；在 `TeamSetup` 内优先让持有「虚弱/降攻」牌的 AI（如猎人中和）先出手，且禁止在队友挂虚弱前插队拍白板防御。
4. **修复 NNUE 带版本号/创意工坊目录静默失效 + 轻量决策 X 光开关（#5.277）**：
   - 修复 `CombatNnueEvaluator5_193` 与 `LoadCardScores` 漏查 DLL 同级目录（`dllDir`）导致在 `AiTeammate-v1.1.x-core` 或 Steam 创意工坊目录下 NNUE 静默失效（`missing-weights`）的问题，实现全目录 100% 满血激活。
   - 新增默认关闭（零开销）的战内决策 X 光诊断开关（`aiteammate_settings.json` 中 `"decisionXrayLog": true` 或环境变量 `AITEAMMATE_DECISION_XRAY=1`），支持输出 Top-5 候选线拆解、Reranker 残差与 `[SimMismatch]` 模拟精度对账。

### v1.1.4 紧急热修（根治海克斯商店锻造遗物主线程死锁 / 读档进商店黑屏）
1. **彻底消灭商店购买在主线程上的同步死锁**：
   - 修复玩家在商店（或读档回到商店）刷出海克斯 `RELIC.RANDOM_FORGE_SHOP_RELIC` 等异步选择遗物时，`InvokePurchase` 在 Godot 主线程调用 `GetAwaiter().GetResult()` 与 `SendBotPlayerChoiceFromBridge` 的 `CallDeferred()` 互等导致画面永久黑屏冻死的问题。
   - 商店购买全链路升级为真正异步 `InvokePurchaseAsync`（带 `5000ms` 超时保护与切房 `RunGen/RoomGen` 校验），`FlowAndRoomPatches.cs` 与 `LocalDuoHost.cs` 全面清零 `.GetAwaiter().GetResult()` 与 `.Wait(`。
2. **海克斯桥接商店期立即派发**：
   - `SendBotPlayerChoiceFromBridge` 在 AI 自动逛商店期间支持同步入队 + `DrainBotOutbound()`，直接由海克斯缓冲队列消费，不再强依赖主线程下一帧 `CallDeferred()`。

### v1.1.3 热修更新（海克斯读档黑屏 & 进商店黑屏根治）
1. **根治《海克斯大乱斗》重启读档后黑屏卡死**：
   - 在 Mod 启动期即挂载 `AppDomain.AssemblyLoad` 自动监听，确保即使海克斯薄壳加载器在读档瞬间动态载入版本 DLL，桥接补丁也能抢在 `LoadRunPatch` 之前挂上（原版单人与远程真人联机依然严格零介入）。
   - 将延迟回包的过期校验从 `RoomGen` 调整为 `RunGen`，彻底消除 `LoadRun -> EnterRoom` 边界切房把合法 Bot 回包误判过期丢弃的问题，同时跨 SL/重开依然 100% 拦脏包。
2. **根治进入商店房间黑屏卡死与 3P/4P 商店删牌错位**：
   - 为 `RoomEnterLifecyclePatches` 全部 4 个切场补丁补齐最外层 `try-catch`，杜绝任何异常打断 Godot 黑幕淡入协程。
   - `ExecuteAllBotsShopVisitAsync` 补齐外层异常保护并延迟 `150ms` 脱离同步切场栈，等商店场景淡入完成后再执行多 Bot 购物/推理/删牌。
   - 新增 `CurrentAutoRemovalPlayer`，修复 3P/4P 模式下 P3/P4 逛商店删牌误绑定到 P2 的问题。
3. **新增一键本地导出排障包（`打包排障日志 [F11]`）**：
   - 在任何界面（含全黑屏状态）按 **`F11`** 或点击右上角 `AI` 面板底部 **`打包排障日志 [F11]`**，自动在桌面生成 `AiTeammate_BugReport_时间戳.zip` 并弹出选中，内含只读快照 `godot_snapshot.log`、`runtime_snapshot.txt`（Mod 清单/权重状态/当前房间与投票状态/设置）与 `mod_learned_profile.json`，100% 纯本地零联网。

### v1.1.2 热修更新（宝箱房选遗物卡死根治 + 急救脱困按钮）
1. **根治联机宝箱房选遗物卡死与误投 P1 缺陷**：
   - 修复重试升级时误调 `PickRelicLocally`（原版绑定 `_localPlayerId = P1`）导致覆盖玩家投票且 AI 投票失效的问题，改为直接走 `sts2.dll` 权威入口 `TreasureRoomRelicSynchronizer.OnPicked(bot, chosenIdx, currentRound)`。
   - 修复与人类 P1 选同一件遗物触发**平票猜拳（Round 1+）**时未按 `(floor, _currentRound)` 复位重试冷却及 `AutopilotFuse` 跨轮误熔断的问题。
   - 解除宝箱轮询对 `_activeHost` 的单一门禁依赖（严格保留原版单人与远程真人联机静默保护），移除轮询静默空 `catch`。
2. **新增 HUD 动态急救按钮「强制AI选遗物」与 `[TreasureDiag]` 3 秒强诊断日志**：
   - 平时完全隐藏；仅在本地 AI 联机局的宝箱房内出现 AI 超过 3 秒未完成选遗物时自动弹出（折叠态同样可见），点击即可一键强制所有未投票 AI 选定遗物并推进，并在 `godot.log` 输出精确状态诊断行。

### v1.1.1 重点更新（《海克斯大乱斗》兼容 + 第三方 Mod 自适应学习）
1. **《海克斯大乱斗（HextechRunes）》AI 队友联机全流程兼容**：
   - 新增零编译依赖、按需延迟挂钩的软反射桥接模块（`HextechCompatBridge.cs`），未装海克斯时零开销零侵入。
   - 完整打通海克斯全部 4 类多人阻塞同步点（**全员选符文 / 落盘确认 / 锻造炉与遗物多选 / 随机发放符文**），彻底消除「等待其他玩家选择海克斯符文...」卡死与黑屏，并完美兼容多次内置 SL 重开不双发包。
2. **纯 C# 第三方 Mod 自适应学习三合一（`src/ModAdaptive/`）**：
   - **冷启动中英双语文本解析（`ModTextSemanticScorer`）**：第 0 局即可读懂未知 Mod 卡牌、遗物与海克斯符文的中文/英文词条价值（能量/抽牌/力量/AOE/格挡/减益/负收益惩罚），告别盲选第 0 项。
   - **战内黑盒实测探针（`CombatModCardProbe`）**：自动观测人类 P1 与 AI 打出未知 Mod 卡牌前后的敌方掉血、AOE、格挡、抽牌、回费与 Power 变化，以 EMA（`alpha=0.35`）+ 离群钳位学习真实脚本效果，SL 重开自动丢弃未闭合探针。
   - **偷师人类偏好 + 贝叶斯平滑账本（`ModAdaptiveLedger`）**：自动学习房主在选海克斯符文、Mod 遗物与未知选牌中的成对偏好与战果归因，离战/切房时节流原子落盘至 `%APPDATA%\SlayTheSpire2\logs\AiTeammate\mod_learned_profile.json`（人类可读，可在 `aiteammate_settings.json` 通过 `"enableModAdaptiveLearning"` 开关）。
   - **严格作用域隔离**：仅作用于第三方 Mod 实体，**原版 6 职业决策与权重 0 干涉、0 污染**；无头压测模式禁止写盘。

### v1.1.0 重点更新
1. **等我先手协同开关（`F10` / `F7`）**：
   - 右上角 `AI` 悬浮窗新增 **`协同: 同步配合 / 等我先手 [F10]`** 切换按钮（自动持久化记住选择）。
   - 开启 **「等我先手」** 后，每回合开始 AI 队友会暂停出牌，等你先上易伤/虚弱/扔药水/群体 Buff；按 **`F7`**（或点 `让 AI 行动 [F7]`）或直接点击原版**结束回合**，所有 AI 队友立刻一口气打完本回合。
   - 默认「同步配合」模式下，若 AI 已提前结束回合而你后手挂上易伤且 AI 手牌仍有可打攻击牌，AI 会自动撤回结束回合补刀。
2. **内置本地「重开本房 (SL)」**：
   - 仅在本地带 AI 联机局内，于右上角 `AI` 悬浮窗显示 **`重开本房 (SL)`**（2.5 秒二次点击防误触 + 加载期防连点锁，原版单人与真人远程联机彻底隐藏静默）。
   - 直接重载本房间入口存档并自动重连全部本地 AI 队友，**秒重开、零投票、无需走第三方 QuickLink 重建大厅**。
3. **首房黑屏、工坊配置与单人模式根治修复（P0）**：
   - 修复低配/慢加载机器进第 0/1 房偶发黑屏（同步包丢失延迟重试 + 首房事件异步加载不阻塞主线程）。
   - 修复 Steam 创意工坊安装路径下未读取 `aiteammate_settings.json` 导致默认回退旧引擎的问题，默认启用原生高速战斗引擎。
   - **原版单人模式彻底静默**：安装本 Mod 后玩原版单人游戏零干涉、零副作用。
   - 修复缺少 VC++ 运行库或 ONNX 加载失败时的假阳性报错，平滑降级至内置 `neural` 后端；修复热路径帧率掉帧问题。
4. **篝火决策修复（瓦皮 `REST:RESTORE` OOD 与高血量禁睡）**：
   - 修复故障机器人/储君/静默猎手携带随从「瓦皮」掉血后因词表外 OOD 导致每次进篝火都只给瓦皮回血不敲牌的问题；按瓦皮实际损血比例动态决策。
   - 补齐 ONNX 宏观路径的高血量禁睡门禁（自身 `>= 75%` 血量或联机非 Boss 前 `>= 62%` 血量且有可升级牌时优先锻造敲牌）。
5. **第三方 Mod 通用防崩溃与兼容边界说明**：
   - 新增单卡失败指纹黑名单与 8 秒回合卡死看门狗、宏观特征 NaN/Inf 清洗与未知自定义模态弹窗 HUD 提示。
   - **第三方快速 SL（如 QuickLink）**：本地带 AI 局请直接使用本 Mod 右上角内置的 **「重开本房 (SL)」**，无需走 QuickLink 联机投票；原版单人与真人联机不受影响。
   - **已于 `v1.1.1` 上线**：《海克斯大乱斗（HextechRunes）》AI 队友联机选符文与锻造全流程兼容。

### 核心原创架构
1. **2P / 4P 同屏与联机协同框架**：基于本地回环网桥（`LocalDuoHost` / `LocalSquadManager`）与实时控制权调度，允许 1 名人类玩家携带 1–3 名全自动 AI 队友通力爬塔，也支持纯 AI 多人推演。
2. **双回合实时战斗搜索与双网络评估（`NNUE + CombatCrossAttn v4`）**：
   - `CoopPhaseScheduler` + `DualCombatEnv` 支持跨队友耦合顺序规划（易伤、虚弱、破甲、斩杀避让/保留）。
   - 结合自研 `NNUE Value`（5,249 参数）与多头交叉注意力重排器 `CombatCrossAttn v4`（提供流畅/高性能两档算力切换）。
3. **2P/4P 全局路线规划器 & 协同抓牌/遗物评估**：
   - 在战斗外保留多角色联合路径投票（Global Route Planner），结合团队血线与遗物互补。

### AlphaDefect 宏观决策致谢与合规说明
- 本项目将 **AlphaDefect**（[hmty-CHEN/AlphaDefect-Public](https://github.com/hmty-CHEN/AlphaDefect-Public)，MIT License，原作者 **Qiyue Chen**）的预训练 Transformer 模型整合用于 6 大角色（`Ironclad` / `Silent` / `Defect` / `Regent` / `Necrobinder` / `Fool`）的宏观决策：**选牌、遗物抉择、商店购买与删牌、营火休息/锻造、事件选择**。
- **零游戏静态表分发**：发布包内不含任何 Mega Crit 的 `catalog.json` 或预烘焙特征表。所有实体属性矩阵均由 `AlphaDefectContentExtractor.cs` 在玩家启动游戏时从玩家本地已安装的 `sts2.dll` 实时反射提取，再输入纯 MIT 协议的神经网络权重计算。
- 若玩家暂未安装可选的 AlphaDefect ONNX 权重包，Mod 会自动无报错无缝回退至内置轻量化 `neural` 宏观引擎。

### A10 高进阶实测基准（冻结版）
| 测试项目 | A10 实测表现 |
| --- | --- |
| **4P 有效 Act 1 通关率** | **84.6% (33 / 39)** |
| **2P 随机种子 Act 1 通关率** | **52.5% (42 / 80)** |
| **Act 2 Boss 胜率** | **22.5%** |
| **Act 3 双 Boss 通关** | **已达成 Act 3 双 Boss 终局胜利** |

### 安装指南
1. **零前置依赖（开箱即用）**：**AiTeammate 完全独立运行，零第三方 Mod 依赖**（`AiTeammate.json` 中 `"dependencies": []`，直接兼容《杀戮尖塔 2》原生 Mod 加载器与 Steam 创意工坊，无需安装任何前置库）。
2. **首次安装 / 手机端更新（推荐 Full 完整包）**：
   - 下载 Release 中的 `AiTeammate-v1.6.2-Full.zip`，解压至游戏目录 `<Slay the Spire 2>/mods/AiTeammate/`（已内含默认配置 `aiteammate_settings.json` 与 6 角色 AlphaDefect FP16 ONNX 权重及 ORT 运行库，开箱即用）。
   - **安卓/手机端玩家注意**：安卓启动器导入 Mod 为整目录替换，**更新时请务必直接安装 `AiTeammate-v1.6.2-Full.zip`，切勿使用 `CoreOnly.zip` 覆盖**。
3. **PC 老用户覆盖升级（CoreOnly 轻量包）**：
   - PC 端已安装过 `v1.1.x` / `v1.2.x` / `v1.3.x` / `v1.4.x` / `v1.5.x` / `v1.6.0` / `v1.6.1` 完整版与权重的用户，只需下载 `AiTeammate-v1.6.2-CoreOnly.zip` 解压覆盖同一目录（该包剔除了 `aiteammate_settings.json`，不会覆盖你的个人设置；未装权重时亦会自动平滑回退至内置 `neural` 后端）。

### 问题反馈 (Bug Report)
- 如遇崩溃、卡死或明显出牌异常，请在 [GitHub Issues](../../issues) 提交反馈，并附上日志文件 `%APPDATA%\SlayTheSpire2\logs\godot.log`（以及复现步骤与截图）。

---

<a name="english"></a>
## English Overview

**AiTeammate** is a **2P / 4P co-op AI teammate mod for Slay the Spire 2**, supporting local single-host multi-character co-op and multiplayer assistance.

### What's New in v2.0.0 (SpireNet 18.7M Pure-C# .NET 9 Brain + 86.7% 4P A10 Clean60 Win Rate)
1. **Core Brain Upgrade (SpireNet 18.7M Pure-C# `.NET 9 SIMD` Inference Engine)**:
   - Integrated the 18.7M-parameter pure-C# neural brain based on the MIT-licensed open-source project [`zhangandy43/spire-coach`](https://github.com/zhangandy43/spire-coach) (and upstream `YuuLuo/spirenet`, `YuuLuo/spire-advisor`), covering combat card/potion play, card rewards, shop purchases, campfire rest/smithing, map routing, events/relics, and hand/deck card selection.
   - Fully preserves **host-only Mod installation** (zero client mod required for 2–3 human + AI co-op); all SIMD inference runs locally on the host and broadcasts through vanilla sync protocols.
2. **4P Ascension 10 (A10) Autonomous Benchmark (Clean60, 60 paired 4P seeds vs. legacy `v1.7.0-alpha5a.1`)**:

| Metric | Legacy `v1.7.0-alpha5a.1` | `v2.0.0` (SpireNet) | Delta |
|---|---:|---:|---:|
| Overall Win Rate (60 4P A10 runs) | `0.0% (0/60)` | **`86.7% (52/60)`** | **`+86.7 pp`** |
| Ex-FOOL Lineups | `0.0% (0/20)` | **`100.0% (20/20)`** | **`+100.0 pp`** |
| FOOL Lineups | `0.0% (0/40)` | **`80.0% (32/40)`** | **`+80.0 pp`** |
| Stalls | `0` | **`0`** | Zero stalls |
| Avg Floor Reached | `31.15` | **`45.55`** | **`+14.40`** |
| Avg HP Loss / Battle | `62.43 HP` | **`35.8 HP`** | **`-26.6 HP`** |

   - Fixed 4P cross-seat reward-cache clearing, shop empty-leave fallback spending, and 12-card hand layout OOR exceptions; achieved **`100%`** SpireNet effective hit rate.
3. **Live Co-op Experience & Coordination Upgrades**:
   - Real-time human + AI parallel play with multi-AI confidence-arbitrated cross-seat coordination; added a **5-second human Vulnerable yield gate** (AI plays non-attack/setup cards first and holds pure attacks until Vulnerable lands, human ends turn, or timeout).
   - Fixed stale "Continue" button on main menu after clicking **Abandon** in local co-op (while preserving normal Save & Quit).
   - Resolved 12 audit P0 issues (deck transform/remove/enchant/upgrade prompt alignment, 3P/4P managed bot coverage, cross-run/reload state cleanup, and disabling high-frequency Trace disk writes by default on PC live play).
4. **Third-Party Mod Hot-Fallback & Brain Switching**:
   - Automatically falls back to the `legacy` heuristic + `ModAdaptiveLedger` adaptive engine when third-party Mod cards/relics/events, 5P+ lobbies, or missing SpireNet weights are detected.
   - Configurable via `"brain": "spirenet" | "legacy"` in `aiteammate_settings.json` or the `AITEAMMATE_BRAIN` environment variable.
- **Install & Attribution**:
  - This release ships as a single unified full package **`AiTeammate-v2.0.0.zip`** (including `spirenet/` weights, legacy fallback weights/runtime, and `THIRD_PARTY_NOTICES.md`). **Both PC and Android/Mobile users must perform a full install/overwrite — do NOT replace only the DLL.**
  - Acknowledgments & MIT attribution: [`zhangandy43/spire-coach`](https://github.com/zhangandy43/spire-coach), `YuuLuo/spirenet`, and `YuuLuo/spire-advisor` (see `THIRD_PARTY_NOTICES.md`).

### What's New in v1.6.2 (4P Tactical Fixes + Enchantment/Rest-Site/Hextech Barriers + postsim_v2 Infrastructure)
Stability and 4-player co-op tactical update (game version `0.113.0+`); all 5 frozen `mod/*.json` weight/score files remain **100% bit-identical** to `v1.6.1`.
1. **4P Tactical Fixes (PR-A4 / PR-A4.1)**:
   - Refined Enrage penalties for crisis defensive vs. filler skills, enforced Artifact debuff-potion veto checks, improved Decimillipede focus-fire scoring, and reverted the over-aggressive potion unlock to prevent Act 2 Boss potion drain.
2. **Enchantment, Rest-Site & Hextech Co-op Fixes (PR-A5)**:
   - Added strict fail-closed validation and third-party diagnostics for `NDeckEnchantSelectScreen`, scoped co-op deck-selection queue matching by `expectedSourceFamily` to prevent stale non-combat entries from stealing rest-site smithing upgrades, improved Hextech multiplayer barriers, and fixed headless runner worker restart detection.
3. **Reranker Infrastructure (B1)**:
   - Added `postsim_v2` 47-dim candidate features, overblock guard, and constrained pairwise reranker training pipeline (offline infrastructure only; deployed weights untouched).
- **Android / Mobile Install Reminder**: Android mod launchers perform **full directory replacement** on import. **Mobile users MUST install `AiTeammate-v1.6.2-Full.zip` directly and must NOT overwrite with `CoreOnly.zip`.**

### What's New in v1.6.1 (Hotfix: SyncPlayerData Exactly-Once + AI Custom Names)
All 5 frozen `mod/*.json` weight/score files remain **100% bit-identical** to `v1.6.0`.
1. **Fixed `SyncPlayerDataMessage` Double-Reply Rollback Bug**:
   - Enforced strictly exactly-once `SyncPlayerDataMessage` replies in hybrid multiplayer and local co-op, resolving the issue where resting at a campfire to full HP rolled back to 1 HP upon entering the Boss fight.
2. **AI Teammate Custom Names**:
   - Added real-time AI teammate renaming in both the character-select lobby and the in-run overlay, persisted to `aiteammate_settings.json`, with **zero protocol intrusion** for unmodded clients.
- **Android / Mobile Install Reminder**: Android mod launchers perform **full directory replacement** on import. **Mobile users MUST install `AiTeammate-v1.6.1-Full.zip` directly and must NOT overwrite with `CoreOnly.zip`.**

### What's New in v1.6.0 (Treasure Defer Toggle + Slimmer Overlay + 4P Combat AI & Macro Upgrades)
All 5 frozen `mod/*.json` weight/score files remain **100% bit-identical** to `v1.5.1` / `v1.5.2`, with zero intrusion on vanilla 1P solo mode.
1. **Community Feature — `宝箱让选: 开 / 关` (Treasure Relic Defer Toggle) & Slimmer Overlay**:
   - Enabled by default: AI teammates wait for human players to pick their treasure chest relic first before choosing from the remaining relics, with live in-run hot toggling; protects all humans in hybrid lobbies and auto-skips in headless mode.
   - Streamlined overlay layout (8 → 7 items): placed `宝箱让选` directly below `顺序出牌` and removed the `Mod事件兜底` button (underlying `unknownModEventSafeFallback` remains default-on in JSON config).
2. **4P Combat AI Enhancements**:
   - Fixed `GHOST_IN_A_JAR` bidirectional deadlock and defensive-potion target false rejection; enabled 4P elite/low-HP ally rescue potion decisions.
   - Fixed hardcoded 4P HP scaling for `DECIMILLIPEDE_ELITE` and `KAISER_CRAB_BOSS`, aligned `CrabRagePower` (+6 Str / +99 Block), and added dual-arm cross-turn prediction.
   - Fixed AI teammates mis-picking `DISINTEGRATION` on `KNOWLEDGE_DEMON_BOSS` and double-counting escape cards on `THE_INSATIABLE_BOSS`.
   - Added revival-protection recognition for `ReattachPower`, `IllusionPower`, and `AdaptablePower`.
3. **4P Macro Deckbuilding Upgrades (Zero 1P Intrusion)**:
   - Enabled anti-bloat dynamic card Skip, long-run scaling-multiplier weighting, and `FOOL` deck pollution guard in multiplayer.
   - Added proactive shop junk removal, Act 2/3 Boss potion buying, low-HP campfire Rest floor, and Smith cost-reduction upgrade prioritization.
4. **Benchmark Results (`Lockbox60`, 60 paired 4P runs vs `v1.5.0` & fresh `Clean60`)**:
   - `Lockbox60`: Act 1 clear `85.0%` → **`88.3%`** | Act 3 entry `23.3%` → **`30.0%` (`+6.7 pp`)** | Act 3 Boss reached `18.3%` → **`23.3%` (`+5.0 pp`)** | `KNOWLEDGE_DEMON` deaths **`12` → `6`** | Stalls **`2` → `1`**.
   - Fresh `Clean60` (60 runs): Act 1 clear **`88.3%`** | Act 3 Boss reached **`23.3%`**.
- **Android / Mobile Install Reminder**: Android mod launchers perform **full directory replacement** on import. **Mobile users MUST install `AiTeammate-v1.6.0-Full.zip` directly and must NOT overwrite with `CoreOnly.zip`.**

### What's New in v1.5.2 (Hotfix: Multi-AI/Hybrid End-Turn Freeze Closure + 2.8x Zero-Drift Beam Speedup + Startup Red Error Fix)
All 5 frozen `mod/*.json` weight/score files remain **100% bit-identical** to `v1.5.1`, with zero intrusion on vanilla 1P solo mode.
1. **Fixed Multi-AI & Hybrid Multiplayer End-Turn Freeze (GitHub Issue #6 & Community Feedback)**:
   - Fully isolated broadcast shared buffers in `HybridMultiplayerHostBridge` and `LocalLoopbackTestNetHost` (dedicated `PacketWriter` + defensive `Buffer.BlockCopy` snapshot at entry), eliminating transport-layer overwrites that caused 2+ AI bots or late-joining human clients to drop corrupted packets and stall in `EndTurnPhaseOneFlush`.
   - Extended `CheckEndTurnPhaseOneWatchdog` to cover `EndTurnPhaseOneFlush(5)` and the `PlayersReadyToBeginEnemyTurn` barrier (≥3.5s throttled per-bot rescue resend).
   - Fixed multi-AI logic-layer cross-talk: isolated `ResolveBotActorTag` by `netId` in non-headless mode to stop smooth-preset time-slice collisions, prevented `OnEndedTurnLocally:P{id}End` from clearing all bots' ledgers, added ledger rollback/retry on watchdogs and manual potion undo-throw, checked all living managed AI bots before turn reset, and made 5s backoff and per-bot cooldowns independent.
2. **2.8x Zero-Drift Beam Search Speedup**:
   - Added `BeamNode` terminal-score zero-drift caching, `BeamRootEncounterCache` root hoisting, and zero-alloc poison-loop snapshotting, cutting extreme long-combat duration by **61%–65%** (**2.6x–2.8x** faster) with 100% identical decisions.
3. **Startup Red-Error Fix**:
   - Replaced all 9 bare `GetViewportRect()` calls in `AiTeammateUiOverlays.cs` with the tree-safe `SafeGetViewportSize` guard, eliminating `Condition "!is_inside_tree()" is true` startup errors.
4. **Verification & Frozen Weights**:
   - All 6 core offline regression suites pass (including the new `test_v152_multi_ai_hotfix.py` verifying zero overwrite on a real `NetMessageBus._writer.Buffer`). All 5 `mod/*.json` frozen weights remain **100% bit-identical** to `v1.5.1`.
- **Android / Mobile Install Reminder**: Android mod launchers perform **full directory replacement** on import. **Mobile users MUST install `AiTeammate-v1.5.2-Full.zip` directly and must NOT overwrite with `CoreOnly.zip`.**

### What's New in v1.5.1 (Mobile Smoothness Phase 2 & 3: Async ONNX Offload + 6–8ms Cross-Frame Beam Search Time-Slicing)
**100% zero behavior drift** on PC high-performance mode and Headless benchmarks; all 5 frozen `mod/*.json` weight/score files remain untouched.
1. **Mobile Smooth Mode Phase 2 — `Task.Run` Async ONNX Offload & `SessionLease` Ref-Counting**:
   - Added `SessionLease` ref-counting with lock-free deferred disposal in `AlphaDefectSessionManager` (eliminating LRU eviction UAF races) and pure-numeric `Task.Run` evaluation in `AlphaDefectMacroEngine` with `RunGen/RoomGen` freshness checks.
   - Wired async inference into shop visits, card rewards (with in-flight deduplication), and relic selection (Path A & Path B with live taken-index conflict re-pick), eliminating `50~300ms` synchronous stalls on mobile.
2. **Mobile Smooth Mode Phase 3 — `6–8ms` Cross-Frame Beam Search Time-Slicing**:
   - Split `DecideLiveDetailedCore` into zero-drift init/expand/finalize helpers and introduced `StepDecideLiveTimeSlice` for mobile smooth mode.
   - Converges per-frame search budget to `6~8ms` (default `7.0ms`, capped at `48ms` / `12` frames), atomically restores `BeamRootCache` and `LocalContext.NetId` every frame, clears immediately on board/round/combat invalidation, and records the `0.25s` cooldown only after completion.
3. **Verification & Compatibility**:
   - Offline suites cover `P2-01..P2-10` and `P3-01..P3-10` (`20/20 PASS`). All 5 `mod/*.json` frozen weight files remain **100% bit-identical** to `v1.0.0`–`v1.5.0`.
- **Android / Mobile Install Reminder**: Android mod launchers perform **full directory replacement** on import. **Mobile users MUST install `AiTeammate-v1.5.1-Full.zip` directly and must NOT overwrite with `CoreOnly.zip`.**

### What's New in v1.5.0 (Cross-Turn Boss Predictor, Co-op Intent Blackboard, Manual AI Potion UI & Mobile Phase 1 Slimming)
All 5 frozen `mod/*.json` weight/score files remain **100% bit-identical** to `v1.0.0`–`v1.4.1`, with zero intrusion on vanilla 1P solo mode.
1. **Cross-Turn Boss Predictor & Tiered Redline (`CrossTurnBossPredictor5_325`)**:
   - Added cross-turn boss action prediction and tiered TTK safety redlines with `rootSim` turn-history backfill and real relic counters, plus `Enrage` / `AeonGlass` tactic fixes and `DynamicVars` / Ancient event evaluation improvements.
2. **Co-op Intent Blackboard & Conditional Synergy EV (`CoopIntentBlackboard5_320`)**:
   - Added a versioned shared teammate intent blackboard, deterministic headless co-op scheduler, 4P team synergy aggregation, conditional multi-player relic EV (`Brimstone` / `PhilosopherStone`), and 4P potion eligibility/boost fixes.
3. **Manual AI Potion Command Floating UI (`ManualBotPotionCommand5_330`)**:
   - Added a 3-level floating menu (**Bot → Potion → Target**) supporting auto undo-end-turn → throw potion → re-end-turn for already-ended AI bots, with `350ms` debounce, context token guards, and post-command `InvalidateBotCombatPlans("manual-bot-potion")` replanning.
4. **Mobile Perf Phase 1 & Cross-Room Stability Hardening**:
   - Cached `ObserverMode` and environment reflection queries, switched squad queries to zero-alloc reusable buffers, added idle UI slimming, guarded `CardPileCmd.CreateCardNodeAndUpdateVisuals` NREs and zombie `CombatManager.IsInProgress` across rooms, and hardened hybrid `NetId`/render guards.
5. **A10 4P Benchmark Results**:
   - **Act 2 `n=40`**: average winning HP loss improved from **`29.610` → `25.486 HP` (`-13.9%`)**.
   - **Lockbox60 (60/60 paired seeds, 0 lineup mismatch, 60/60 logs readable)**: Act 1 clear **`51/60 (85.0%)`** (`+13.3 pp` vs v1.4.0 `43/60`), Act 2 Boss reach **`39/60 (65.0%)`** (`+15.0 pp` vs `30/60`), Act 3 reach **`14/60 (23.3%)`** (`+3.3 pp` vs `12/60`), Act 3 Boss reach **`11/60 (18.3%)`** (`+3.3 pp` vs `9/60`), mean floor **`30.27`** (`+3.40` vs `26.87`), mean combats **`12.93`** (`+1.58`), `DECIMILLIPEDE` deaths **`5/60 (8.3%)`** (`-5.0 pp` vs `8/60`). Outcomes: `0 win / 57 lose / 2 timeout (Act 3 run_timeout_6000s) / 1 crash (Act 3 F38)` with **0 stalls**.
- **Android / Mobile Install Reminder**: Android mod launchers perform **full directory replacement** on import. **Mobile users MUST install `AiTeammate-v1.5.0-Full.zip` directly and must NOT overwrite with `CoreOnly.zip`.**

### What's New in v1.4.1 (Hotfix: CoopVision 2.0.0 Byte-254, RitsuLib v0.6.24+ NetChecksums, Mobile Touch & Init Hardening)
1. **CoopVision 2.0.0 Local Co-op Coexistence Fix (Issue #4)**:
   - Added `IsKnownVanillaPacketHeader` validation (`length >= 9` and registered `MessageTypes` ID) in `LocalLoopbackTestNetHost.HandleHostBytesToBot` to drop non-vanilla/third-party packets (such as CoopVision's byte `254` recommend packets) before `NetMessageBus.TryDeserializeMessage`.
   - Added per-byte deduplicated diagnostic logging and `SafePrintErr` exception isolation.
2. **STS2-RitsuLib v0.6.24+ `LobbyJoinTimeout` Fix (Issue #5)**:
   - Added zero-dependency soft-reflection bridge `RitsuLibNetChecksumCompat` called before all 3 `HandshakeSucceeded` virtual-bot admission sites so RitsuLib allocates a valid `NetChecksums` connection generation token (preventing `message generation 0, active 0` drops).
   - Routed `HybridVirtualPeerPump.EnqueueBotMessageToHost` through `NetMessageBus.SerializeMessage<T>` when available so tail-extension postfixes run on virtual bot join packets; safely no-ops when RitsuLib is absent.
3. **Mobile Native Touch Drag & Init Hardening**:
   - Fixed `InputEventScreenTouch` / `InputEventScreenDrag` local-vs-parent coordinate mixing in `AiTeammateUiToggleOverlay.OnPanelGuiInput` with relative delta tracking and a `6px` drag threshold so taps no longer lock auto-anchoring.
   - Split all Harmony patches in `LocalDuoHost.Init()` into isolated `TryInstallPatch` blocks and guarded `new Harmony(...)` in `ModEntry.Init()` so a single patch failure never blocks overlay mounting or `HybridMultiplayerHostBridge`.
- **Android / Mobile Install Reminder**: Android mod launchers perform **full directory replacement** on import. **Mobile users MUST install `AiTeammate-v1.4.1-Full.zip` directly and must NOT overwrite with `CoreOnly.zip`.**

### What's New in v1.4.0 (4P Macro Coop & Sustain Overhaul, Act 2 Tactics & Deadlock Fixes, Multiplayer Host Button Hardening)
Verified with the **`Lockbox60` blind benchmark** and 100% bit-identical frozen weights (zero impact on vanilla 1P solo mode):
1. **4P Macro Cooperation & Sustain Overhaul**:
   - Relaxed overly aggressive campfire anti-heal guards in 4P runs to preserve team sustain.
   - Added `TeamMacroProfile` tracking team-wide AoE, Vulnerable, Weak, and team-block coverage for marginal complementary drafting and upgrade-priority smithing.
   - Added per-character logit-scale normalized bias for 4P blind-spot cards and high-gold merchant anti-empty-leave protection (**100% zero intrusion in 1P solo**).
2. **Act 2 Multiplayer Mechanics & Stability Fixes**:
   - Fixed missing sandpit simulation state for `THE_INSATIABLE`, isolated lethal/revive loops on `DECIMILLIPEDE`, `CRUSHER+ROCKET` Enrage misdetection, and `KNOWLEDGE_DEMON` curse mis-selection.
   - Fixed P1 card-select skip double-counting, reward/transform UI deadlocks, and added watchdog heartbeats.
3. **Multiplayer Lobby Host Button Hardening**:
   - Stopped `LocalMultiControl` from suppressing the real multiplayer "+ Add AI Teammate" panel, adding diagnostic logs, high `ZIndex` layering, and safe-area positioning.
- **Android / Mobile Install Reminder**: Android mod launchers perform **full directory replacement** on import. **Mobile users MUST install `AiTeammate-v1.4.0-Full.zip` directly and must NOT overwrite with `CoreOnly.zip`.**

### What's New in v1.3.0 (Route 2 Boss/Elite/Fool Semantics, Mod Event Safe Fallback & Penalty Scorer, SimOverlay Perf)
1. **Third-Party Mod Penalty Avoidance & Unknown Event Safe Fallback**:
   - **Bilingual Penalty Keyword & Debuff Avoidance**: Added lightweight CN/EN negative scoring heuristics for unregistered third-party mod cards, relics, and event options (curses, Max HP reduction, per-turn HP drain, unremovable debuffs) without altering any vanilla event or combat decision.
   - **Unknown Mod Normal-Event Safe Fallback Toggle**: Added `UnknownModEventSafeFallback` (default `true`, migrated automatically from legacy configs, toggleable in the in-game overlay as `Mod事件兜底: 开/关`), preferring safe leave/decline/no-cost options on unknown third-party mod normal events.
2. **Route 2 Boss, Elite, Fool & Co-op Block Semantics**:
   - Modeled `AdaptablePower` multi-phase revives, `Queen` + `TorchHeadAmalgam` death triggers, `VitalSpark` vs `Enrage`, per-layer `Artifact` consumption, `WitheringPresence`, `KaiserCrab` facing/flipping, and `Plating` turn decay.
   - Completed Fool note/archery/multiplier semantics (`WAH_CHO_KI`, `Tracking`, `Quietus`, `DislikeYou`, `Impaled` 3-hit dislodge, `KiVerse`, `Motif`/`LostLute`, `Encore`) and 4P single/team block differentiation (`SimAllyAddedBlock` vs `SimTeamBlockGained`), fixing `FAN_OF_KNIVES` non-Shiv AoE misattribution and terminal floor rounding.
3. **Zero-Behavior-Change Beam Search Hot-Path Optimization**:
   - Lazy-allocated all 44 `SimCombatOverlay` collections on demand, hoisted constant `preSnap` and root encounter flags/caches to `PlanNativeCombatSequence`, eliminating redundant per-node heap allocations and reflection scans.

### What's New in v1.2.7 (Shop/Rest Re-entry Black-Screen Fix, Mobile Sequential Turn & Floating Overlay Fix)
1. **Shop & Rest-Site Same-Act Re-entry Black-Screen Closure (Fixes Issue #3)**:
   - Added per-visit unique room visit identifiers (`f{TotalFloor}:r{CurrentRoomCount}:id{RoomId}:h{Hash}`) across shop and rest-site entry/exit dedupe keys, eliminating key collisions when entering a second shop or rest site in the same act.
   - Added `EnsureHybridRoomExitSyncedOnMove` self-healing before map movement in hybrid multiplayer rooms so any bot with an incomplete merchant or rest-site exit barrier is synced before room transition.
2. **Mobile Anti-Stutter: Sequential Bot Turn Mode**:
   - While human players are acting, managed AI bots stay completely silent (zero Beam Search, zero concurrent card-play animations, zero drag interruption); once all living humans end their turn, bots immediately play sequentially and end turn.
   - Automatically enabled by default on mobile platforms (including automatic migration of legacy configs via `mobileSequentialTurnMigrated`); defaults to parallel turns on PC (toggleable in the overlay) and is forced off in headless mode for zero-drift benchmarks.
3. **Mobile In-Game `AI [-]` Floating Overlay Visibility & Touch Fix**:
   - Added `EnsureInitialized()` self-healing in `TickLiveUiSync()` to recover when Android mod initialization runs before `SceneTree.Root` is ready.
   - Added safe-area-aware top-right anchoring (`Layer=128`), larger touch-friendly buttons, and touch drag support (`InputEventScreenTouch` / `InputEventScreenDrag`) with direct toggles for Sequential Turn and Smooth/High-Perf presets.

### What's New in v1.2.6 (Mobile Hotfix: Touch Drag-Play & Legacy Settings Migration)
1. **Hardened Mobile Platform Detection**:
   - Prioritizes `OperatingSystem.IsAndroid()/IsIOS()` and Godot `mobile/android/ios` features for native mobile launchers, and fixes the early-init cache bug that permanently misclassified mobile devices as desktop.
2. **Automatic Legacy Settings Migration to Smooth Preset**:
   - Mobile players upgrading over v1.2.4 / v1.2.5 are automatically migrated to the smooth preset with local `SimWorkerServer` disabled on first launch (via a one-time `mobilePerfMigrated` flag; still manually adjustable afterward).
3. **Eliminated Background Hand Refreshes Interrupting Touch Drag-Play**:
   - Replaced unconditional 450ms in-combat hand UI refreshes with on-demand dirty-flag updates and strict guards while the player is dragging, playing, or selecting cards.
4. **Stopped Idle Re-Search Churn & Reduced Main-Thread Spikes / Per-Frame GC**:
   - Fixed repeated 0.25s full Beam Search reruns when only End Turn remains or during `p1-opener-first` wait, preserved `hitExact` cache hits, skipped `CaptureSearchTreeSnapshot` when Search Tree UI is off, enforced the `12.0ms` budget cap on `depth == 0` in mobile smooth mode, cached NNUE/action-queue reflection lookups, and eliminated per-frame `WeakReference` / `List` allocations and trace-patch overhead when tracing is off.

### What's New in v1.2.5
1. **Mobile (Android/iOS) Performance & Touch Drag-Play Guard**:
   - Auto-detects mobile platforms to enable the smooth preset (12ms search soft budget + 0.25s cooldown) and disable local `SimWorker` port binding and synchronous battle-trace writes by default; removes per-frame uncached reflection and redundant polling; adds P1 card-drag protection and rebind guard (zero degradation on PC).
2. **Hybrid Room Combat-Pile Card Select Fix**:
   - Fixed softlocks and lingering reticles when cards such as *Search* / *Seek* trigger async `CardSelectCmd.FromCombatPile` selection, and extended coverage to 3P/4P managed bots.
3. **Act 2 Decimillipede (`ReattachPower`) Balanced Damage Strategy**:
   - Wired `ReattachPower` end-state simulation evaluation to suppress lowest-HP focus fire and false lethal bonuses while multiple segments survive, guiding the AI to burn down the highest-HP segment for a same-turn full clear.
4. **Hand/Deck Copy Card-Select Curse Avoidance**:
   - Fixed unknown-intent hand-select dialogs falling back to discard scoring or blindly picking index 0, ensuring positive selection and fallbacks avoid curses (*Ascender's Bane*) and status cards.

### What's New in v1.2.4
1. **Hybrid Lobby AI Character Selection Sync Fix**:
   - Fixed the issue where virtual AI teammates in hybrid online lobbies reverted to Ironclad on run start by resolving async lobby profile queue lag, stale UI character caches, and start-run races; added a pre-embark flush barrier on `StartRunLobby.BeginRunForAllPlayers` and fixed the observer early-return split between slot-join and character-change packets.
2. **Local Multi-AI Character Select & Load-Run Cache Fixes**:
   - Eliminated the 16ms observer cache window when entering local multiplayer character selection, and synced P3/P4 static character caches on loaded runs.

### What's New in v1.2.3
1. **P0 Native Crash Fix (Act 3 TANX / CLAWS `0xC0000005`)**:
   - Fixed a Harmony delegate signature mismatch on `CardSelectCmd.FromDeckForTransformation` (`Func<CardModel, CardTransformation>` value-type ABI corruption) that caused deterministic crashes when transforming cards in the Act 3 Ancient *CLAWS* event, and audited all Harmony delegate parameter signatures across the codebase.
2. **Card Transformation Filters & 4P / Hybrid Guards**:
   - Aligned transformation filtering with vanilla rules (excluding `Quest` and non-transformable cards), enforced multi-card selection bounds/deduplication, and generalized transformation guards and probes to P3/P4 and hybrid multiplayer virtual bots.
3. **v1.3 Co-op AI Foundation (Zero Live Behavior Change)**:
   - Added zero-initialized multiplayer co-op feature extension hooks for NNUE / CrossAttn and co-op trace recording, verified with 0.00 drift on existing frozen weights.

### What's New in v1.2.2
1. **Concurrent Card-Choice Deadlock & 3P/4P In-Combat Selection Fixes**:
   - Fixed same-frame concurrent card-choice deadlocks (e.g. human throwing a Skill Potion onto an AI Necrobinder alongside *Dredge*) via strict FIFO `CombatCard` vs `Index` type matching with zero cross-type fallback.
   - Isolated cross-player P1-to-Bot potion choices, patched `SignalPlayerChoiceEnded`, and generalized `OverlayStackPushPrefix` and in-combat hand selection across 3P/4P bots.
2. **Necrobinder AI Potion Support & Multi-Bot Continuation**:
   - Added scoring and simulation support for all 4 Necrobinder potions (`BONE_BREW`, `POTION_OF_DOOM`, `POWDERED_DEMISE`, `POT_OF_GHOULS`) and generalized post-potion action continuation across P2/P3/P4.
3. **F9 Hotkey Collision, Context Leak & ReleaseHold Fixes**:
   - Removed the duplicate `F9` end-turn binding so `F9` exclusively toggles Hold-Kill (`禁杀模式 [F9]`) without ending P1's turn.
   - Added `try-finally` around `LocalContext.NetId` swaps in `ActionQueueOwnerPatch`, fixed `ExitActionExecutionScope` unlocking P1 actions for P3/P4 and hybrid bots, scoped `ReleaseHold` strictly to managed AI bots, fixed observer-mode `P1InputLockDepth` symmetry, and generalized `ReplayMapVoteAfterRewardGate` to all managed bots.

### What's New in v1.2.1
1. **Shop Transition Black-Screen Closure & 4P Shop Vote Replay**:
   - Enforced the unsafe background shop relic blacklist inside the AlphaDefect ONNX shop path and added 3 `v0.115.0` `RewardsCmd.OfferCustom` relics (`LOST_COFFER`, `SMALL_CAPSULE`, `TOY_BOX`, 34 entries total).
   - Fixed fallback shop potion purchases bypassing `MerchantEntryPurchasedMessage`, added residual shop reward-set release on exit, and eliminated same-frame ordering races between Hextech choices and `ExitingMerchantRoomMessage`.
   - Fixed 4P post-shop map-vote replay/backfill and pending choice counter decrements (#5.302), plus positional `[HarmonyArgument(0)]` binding for `v0.115.0` `ActionQueueSynchronizer.ResumeActionAfterPlayerChoice`.
2. **3P/4P Combat Softlock & Hybrid Context Isolation**:
   - Removed cross-thread `TaskScheduler.Default` continuation races on action completion, generalized `IsPlayer2ActionInFlight` across all managed 4P/hybrid bots, and blocked `LocalContext.NetId` switching in hybrid rooms.
3. **Third-Party Campfire Mod Option Guard**:
   - Dual-layer filtering prevents AI bots from picking unadapted third-party `RestSiteOption` entries while preserving the Smith → Rest → Skip fallback chain.
4. **Multiplayer Submenu Squad-Size Button & Layout Fix**:
   - Restored `LocalSquadSizeButton` refresh in `UpdateButtons`, added responsive button-width scaling for 5-button layouts on 16:10 and 4:3 viewports, and added diagnostics for unknown Mod modals and third-party multi-control conflicts.

### What's New in v1.2.0 (Hybrid Online Multiplayer + STS2 v0.115.0 + All-Room Black-Screen Closure)
1. **Hybrid Online Multiplayer (Host-Only Mod Install)**:
   - Host installs AiTeammate and adds 1–2 virtual AI teammates directly in Steam / ENet lobbies, allowing remote friends **with no Mod installed** to play 2–4P co-op runs, boss fights, and loaded saves together.
   - Bridged all 14 vanilla card/relic/campfire choice broadcast paths, added post-choice action-resume protocol support, and introduced `[HybridBlackScreenDiag]` stall diagnostics.
2. **Full Slay the Spire 2 `v0.115.0` & Third-Party Mod Adaptation**:
   - Verified metadata and state-machine compatibility on `v0.115.0` (including the new merchant exit barrier) and hardened third-party Mod character support.
3. **All-Room Transition Black-Screen Fixes (Local 2–4P & Hybrid)**:
   - **Merchant / Rest Site / Event / Act Change**: Completed bot exit barriers across `MerchantSynchronizer`, `RestSiteSynchronizer`, `EventSynchronizer` (8s exit fuse), and `ActChangeSynchronizer`, with serial 4P shop batch gating.
4. **Desync (`StateDivergence`) & Community Bug Fixes**:
   - Fixed hybrid map-vote swallowing, post-combat reward room-ID mismatches, unilateral hybrid mutations, `LocalContext` concurrency leaks, AI undo-end-turn desync, `Beacon of Hope` / passive block attribution, P1 end-turn button flicker, `Sandworm` devour softlocks, and potion async counter leaks.
5. **Performance Optimization**:
   - Added hot-path reflection caching, eliminated repeated per-combat JSON weight reloads, and bounded main-thread beam search budgets in hybrid rooms.

### What's New in v1.1.1
1. **HextechRunes (`ARAM: Mayhem`) Co-op AI Compatibility**:
   - Added standalone zero-dependency soft-reflection bridge (`HextechCompatBridge.cs`, zero overhead when HextechRunes is absent).
   - Supports all 4 multiplayer sync points (rune selection, act-selection-applied confirmation, forge/relic option selection, and random rune grants) with `HextechWeightedRuneOptions` preservation and SL-safe idempotent hooking.
2. **Pure C# 3-in-1 Third-Party Mod Adaptive Learning (`src/ModAdaptive/`)**:
   - **Bilingual Cold-Start Text Scorer (`ModTextSemanticScorer`)**: Parses CN/EN titles & descriptions of unknown Mod cards/relics/Hextech runes on Run 0 with process-level caching.
   - **In-Combat Black-Box Card Probe (`CombatModCardProbe`)**: Measures actual before/after combat deltas (damage, AOE, block, draw, energy, powers) for third-party Mod cards played by either human P1 or AI, updated via outlier-clamped EMA (`alpha=0.35`) and discarded cleanly on SL.
   - **Human Preference Imitation & Bayesian Ledger (`ModAdaptiveLedger`)**: Learns pairwise human P1 picks for Hextech runes and third-party Mod cards/relics, persisted atomically out-of-combat to `%APPDATA%\SlayTheSpire2\logs\AiTeammate\mod_learned_profile.json` (`"enableModAdaptiveLearning": true`). Strictly isolated from vanilla 6-character entities and read-only in headless mode.

### What's New in v1.1.0
1. **Wait-for-Human First Mode (`F10` / `F7`)**:
   - New HUD toggle (`协同: 同步配合 / 等我先手 [F10]`, persisted across sessions). When enabled, AI teammates wait at turn start for you to apply Vulnerable/Weak/potions/team buffs, then execute immediately when you press `F7` or click End Turn.
2. **Built-in Local Room Restart (SL)**:
   - Added a two-click `重开本房 (SL)` button inside the top-right `AI` HUD (strictly visible only in local AI co-op; completely hidden and silent in vanilla singleplayer and real remote multiplayer). Reloads the room-entry `current_run_mp.save` and reconnects all local AI bots without third-party vote handshakes.
3. **Floor-0 Black Screen, Steam Workshop Config & Singleplayer Silence Fixes (P0)**:
   - Added retry queue for early combat sync packets and deferred Floor-0 event resolution to eliminate black screens on slower machines.
   - Fixed Steam Workshop settings loading (`Assembly.Location` priority) and defaulted `useNativeCombatEngine` to `true`.
   - Guaranteed complete silence in vanilla singleplayer and graceful fallback when ONNX/VC++ runtime is unavailable.
4. **Campfire Decision Fixes (Wuppy `REST:RESTORE` OOD & High-HP Anti-Heal Guard)**:
   - Fixed `REST:RESTORE` OOD bias on Defect/Regent/Silent when carrying Wuppy, plus HP-ratio gating and high-HP anti-heal guard (`>= 75%` overall, `>= 62%` co-op mid-act) on the ONNX macro path.
5. **Compatibility Notes & v1.1.1 Preview**:
   - For local AI co-op restarts, use the built-in `重开本房 (SL)` button instead of third-party multiplayer SL mods (e.g. QuickLink).
   - Dedicated **HextechRunes (ARAM: Mayhem)** AI co-op bridge is now live in **`v1.1.1`**.

### AlphaDefect Macro Credit & Zero-Asset Compliance
- Macro decisions (**Card Rewards, Relic Choices, Shop & Card Removal, Campfire Rest/Smith, and Events**) across all 6 characters (`Ironclad`, `Silent`, `Defect`, `Regent`, `Necrobinder`, `Fool`) are powered by **AlphaDefect** ([hmty-CHEN/AlphaDefect-Public](https://github.com/hmty-CHEN/AlphaDefect-Public), MIT License, Copyright (c) 2026 **Qiyue Chen**).
- **Zero Redistributed Game Data**: Neither the repository nor release packages include any Mega Crit `catalog.json` or pre-baked entity feature tables. At startup, `AlphaDefectContentExtractor.cs` reflects directly over the user's locally installed `sts2.dll`.
- **Graceful Fallback**: If the optional AlphaDefect ONNX weights pack is omitted, AiTeammate seamlessly falls back to the built-in lightweight `neural` macro backend.

### Installation
1. **Zero Dependencies**: Works out-of-the-box with Slay the Spire 2's built-in mod loader and Steam Workshop (`"dependencies": []`).
2. **Fresh Install / Mobile Update (Full Pack)**: Extract `AiTeammate-v1.6.2-Full.zip` into `<Slay the Spire 2>/mods/AiTeammate/` (includes default `aiteammate_settings.json`, all 6 AlphaDefect FP16 ONNX models, and ONNX Runtime libraries). **Android/Mobile users MUST install `Full.zip` directly — do NOT use `CoreOnly.zip`, because Android launchers replace the entire mod directory.**
3. **PC In-Place Upgrade (CoreOnly Pack)**: Existing PC users can extract `AiTeammate-v1.6.2-CoreOnly.zip` over the same folder without overwriting `aiteammate_settings.json` (automatically falls back to the built-in `neural` backend if ONNX weights are not present).

## License
- **AiTeammate**: [MIT License](LICENSE)
- **Third-Party Licenses & Notices**: [THIRD_PARTY_LICENSES.txt](THIRD_PARTY_LICENSES.txt)
