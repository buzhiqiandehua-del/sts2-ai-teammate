# AiTeammate v1.0 — 《杀戮尖塔 2》本地与联机 2P/4P AI 队友系统

[English](#english) | [中文](#中文)

---

<a name="中文"></a>
## 中文简介

**AiTeammate** 是面向《杀戮尖塔 2》（Slay the Spire 2）的 **2P / 4P 多人协同 AI 队友系统**，支持本地单机双人/四人同屏以及线上多人联机辅助。

### 核心原创架构
1. **2P / 4P 同屏与联机协同框架**：基于本地回环网桥（`LocalDuoHost` / `LocalSquadManager`）与实时控制权调度，允许 1 名人类玩家携带 1–3 名全自动 AI 队友通力爬塔，也支持纯 AI 多人推演。
2. **双回合实时战斗搜索与双网络评估（`NNUE + CombatCrossAttn v4`）**：
   - `CoopPhaseScheduler` + `DualCombatEnv` 支持跨队友耦合顺序规划（易伤、虚弱、破甲、斩杀避让/保留）。
   - 结合自研 `NNUE Value`（5,249 参数）与多头交叉注意力重排器 `CombatCrossAttn v4`（~40ms 级快速决策，提供流畅/高性能两档算力切换）。
3. **2P/4P 全局路线规划器 & 协同抓牌/遗物评估**：
   - 在战斗外保留多角色联合路径投票（Global Route Planner），结合团队血线与遗物互补。

### AlphaDefect 宏观决策致谢与合规说明
- 本项目将 **AlphaDefect**（[hmty-CHEN/AlphaDefect-Public](https://github.com/hmty-CHEN/AlphaDefect-Public)，MIT License，原作者 **Qiyue Chen**）的预训练 Transformer 模型整合用于 6 大角色（`Ironclad` / `Silent` / `Defect` / `Regent` / `Necrobinder` / `Fool`）的宏观决策：**选牌、遗物抉择、商店购买与删牌、营火休息/锻造、事件选择**。
- **零游戏静态表分发**：发布包内不含任何 Mega Crit 的 `catalog.json` 或预烘焙特征表。所有实体属性矩阵均由 `AlphaDefectContentExtractor.cs` 在玩家启动游戏时从玩家本地已安装的 `sts2.dll` 实时反射提取，再输入纯 MIT 协议的神经网络权重计算。
- 若玩家暂未安装可选的 AlphaDefect ONNX 权重包，Mod 会自动无报错无缝回退至内置轻量化 `neural` 宏观引擎。

### v1.0 A10 高进阶实测基准（冻结版）
| 测试项目 | A10 实测表现 |
| --- | --- |
| **4P 有效 Act 1 通关率** | **84.6% (33 / 39)** |
| **2P 随机种子 Act 1 通关率** | **52.5% (42 / 80)** |
| **Act 2 Boss 胜率** | **22.5%** |
| **Act 3 双 Boss 通关** | **已达成 Act 3 双 Boss 终局胜利** |

### 安装指南
1. **零前置依赖（开箱即用）**：**AiTeammate v1.0 完全独立运行，零第三方 Mod 依赖**（`AiTeammate.json` 中 `"dependencies": []`，直接兼容《杀戮尖塔 2》原生 Mod 加载器，无需安装任何前置库）。
2. **安装核心包（Core Zip）**：
   - 下载 Release 中的 `AiTeammate-v1.0.0-core.zip`，解压至游戏目录 `<Slay the Spire 2>/mods/AiTeammate/`。
3. **（可选，强烈推荐）安装 AlphaDefect 权重包**：
   - 下载 `AiTeammate-v1.0.0-alphadefect-weights.zip`（约 103 MB 压缩 / 196 MB 解压，包含 6 角色干净 FP16 ONNX 权重），将 `.onnx` 文件解压至同一 `<Slay the Spire 2>/mods/AiTeammate/` 目录即可。
   - 若跳过此步，AiTeammate 仍可正常运行并自动回退至内置 `neural` 后端。

### 问题反馈 (Bug Report)
- 如遇崩溃、卡死或明显出牌异常，请在 [GitHub Issues](../../issues) 提交反馈，并附上日志文件 `%APPDATA%\SlayTheSpire2\logs\godot.log`（以及复现步骤与截图）。

### v1.1 路线图
- **人类队友先手协同等待**：在 AI 结束回合前，显式等待人类队友完成增益/减益/关键铺垫操作。
- **Act 2 Boss 课程胜利 Trace 自动落盘优化**：完善 Act 2 Boss 课程胜局日志归档与端到端训练闭环。

---

<a name="english"></a>
## English Overview

**AiTeammate** is a **2P / 4P co-op AI teammate mod for Slay the Spire 2**, supporting local single-host multi-character co-op and multiplayer assistance.

### Core Original Architecture
1. **2P / 4P Co-op Host & Turn Scheduling**: Local loopback co-op framework (`LocalDuoHost` / `LocalSquadManager`) enabling 1 human player + 1–3 autonomous AI teammates (or full-AI squads).
2. **Dual-Turn Combat Search + Dual Neural Evaluators (`NNUE + CombatCrossAttn v4`)**:
   - `CoopPhaseScheduler` and `DualCombatEnv` coordinate ally ordering around Vulnerable/Weak setup, Block thresholds, and lethal handoffs.
   - Paired with self-trained `NNUE Value` (5,249 weights) and `CombatCrossAttn v4` reranker, with HUD toggles for Review Mode, Hold-Kill (`F9`), and High-Performance vs. Smooth compute budget.
3. **2P / 4P Global Route Planner**:
   - Coordinates multi-player map pathing based on team HP and relic synergies.

### AlphaDefect Macro Credit & Zero-Asset Compliance
- Macro decisions (**Card Rewards, Relic Choices, Shop & Card Removal, Campfire Rest/Smith, and Events**) across all 6 characters (`Ironclad`, `Silent`, `Defect`, `Regent`, `Necrobinder`, `Fool`) are powered by **AlphaDefect** ([hmty-CHEN/AlphaDefect-Public](https://github.com/hmty-CHEN/AlphaDefect-Public), MIT License, Copyright (c) 2026 **Qiyue Chen**).
- **Zero Redistributed Game Data**: Neither the repository nor release packages include any Mega Crit `catalog.json` or pre-baked entity feature tables (`baked_content`). At startup, `AlphaDefectContentExtractor.cs` reflects directly over the user's locally installed `sts2.dll` to compute entity feature vectors on the fly.
- **Graceful Fallback**: If the optional AlphaDefect ONNX weights pack is omitted, AiTeammate logs a one-time notice and seamlessly falls back to the built-in lightweight `neural` macro backend with zero crashes.

### Verified v1.0 Benchmarks (Ascension 10)
| Metric | Result |
| --- | --- |
| **4P Effective Act 1 Clear** | **84.6% (33 / 39)** |
| **2P Random-Seed Act 1 Clear** | **52.5% (42 / 80)** |
| **Act 2 Boss Win Rate** | **22.5%** |
| **Act 3 Double-Boss Victory** | **Achieved** |

### Installation
1. **Zero Dependencies (Out-of-the-Box)**: **AiTeammate v1.0 is 100% standalone with ZERO third-party mod dependencies** (`"dependencies": []` in `AiTeammate.json`, works out-of-the-box with Slay the Spire 2's built-in mod loader).
2. **Core Mod**: Extract `AiTeammate-v1.0.0-core.zip` into `<Slay the Spire 2>/mods/AiTeammate/`.
3. **Optional AlphaDefect ONNX Weights (Recommended)**: Extract `AiTeammate-v1.0.0-alphadefect-weights.zip` (~103 MB compressed / ~196 MB extracted, clean FP16 ONNX weights for all 6 characters) into the same `mods/AiTeammate/` folder. If skipped, AiTeammate automatically falls back to its built-in `neural` macro backend.

### Bug Report
- If you encounter a crash, soft-lock, or unexpected AI play, please open an issue on [GitHub Issues](../../issues) and attach `%APPDATA%\SlayTheSpire2\logs\godot.log` along with your reproduction steps and screenshots.

### v1.1 Roadmap
- **Wait for human teammate buffs/debuffs before AI ends turn**.
- **Act 2 Boss curriculum victory trace recording**.

## License
- **AiTeammate**: [MIT License](LICENSE)
- **Third-Party Licenses & Notices**: [THIRD_PARTY_LICENSES.txt](THIRD_PARTY_LICENSES.txt)
