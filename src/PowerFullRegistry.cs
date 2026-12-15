using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.179 Task 2.1 — the COMPLETE `PowerModel` catalog.
    ///
    /// `LearnedValueStore.BuildPowerSemanticsRegistry()` grew organically around the *odd* powers
    /// (reactive hooks, countdowns, temp stat modifiers) and never listed the fundamental ones
    /// (Strength / Vulnerable / Thorns / Poison / ...) nor the archetype engines (Corruption,
    /// DemonForm, WraithForm, ...). Reflection over the installed `sts2.dll` reports exactly
    /// **304** real, instantiable `PowerModel` subclasses once `Mock*` / `Deprecated*` are removed;
    /// before this file the registry covered 139 of them.
    ///
    /// This file adds the remaining ones so the catalog is 304/304 and a new game patch can never
    /// silently introduce an unknown power: `FindUnclassifiedRealPowerTypes()` re-runs the same
    /// reflection audit at test time and must return an empty list.
    /// </summary>
    public static class PowerFullRegistry
    {
        public static bool IsRealPowerType(Type t)
        {
            if (t == null || t.IsAbstract || t.IsGenericTypeDefinition) return false;
            if (!typeof(PowerModel).IsAssignableFrom(t)) return false;
            string n = t.Name;
            if (n.StartsWith("Mock", StringComparison.OrdinalIgnoreCase)) return false;
            if (n.StartsWith("Deprecated", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        /// <summary>Every real `PowerModel` subclass shipped in the loaded `sts2.dll`.</summary>
        public static List<Type> EnumerateRealPowerTypes()
        {
            var list = new List<Type>();
            Type[] types;
            try { types = typeof(PowerModel).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                var partial = new List<Type>();
                for (int i = 0; i < ex.Types.Length; i++) if (ex.Types[i] != null) partial.Add(ex.Types[i]);
                types = partial.ToArray();
            }
            for (int i = 0; i < types.Length; i++)
            {
                if (IsRealPowerType(types[i])) list.Add(types[i]);
            }
            return list;
        }

        /// <summary>
        /// Audit hook: real `PowerModel` types whose NAME is not a key of
        /// `LearnedValueStore.PowerSemanticsRegistry`. Must be empty (304/304).
        /// </summary>
        public static List<string> FindUnclassifiedRealPowerTypes()
        {
            var missing = new List<string>();
            var registry = LearnedValueStore.PowerSemanticsRegistry;
            List<Type> real = EnumerateRealPowerTypes();
            for (int i = 0; i < real.Count; i++)
            {
                string n = real[i].Name;
                if (!registry.ContainsKey(n) && !missing.Contains(n)) missing.Add(n);
            }
            return missing;
        }

        /// <summary>
        /// Task 2.1 payload: the powers the legacy registry never listed. Merged (never overwriting)
        /// into `PowerSemanticsRegistry` at static-init time.
        /// </summary>
        public static Dictionary<string, LearnedValueStore.PowerSemanticEntry> Build()
        {
            var d = new Dictionary<string, LearnedValueStore.PowerSemanticEntry>(StringComparer.OrdinalIgnoreCase);
            Action<string, LearnedValueStore.PowerSemanticRole, string, string> add =
                delegate(string k, LearnedValueStore.PowerSemanticRole r, string t, string s)
                {
                    d[k] = new LearnedValueStore.PowerSemanticEntry(r, t, s);
                };

            // =====================================================================================
            // Core debuffs / stat modifiers — the vocabulary every fight speaks.
            // =====================================================================================
            add("StrengthPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "力量", "每段攻击伤害+N（可为负）");
            add("DexterityPower", LearnedValueStore.PowerSemanticRole.BlockAdd, "敏捷", "每张防御牌格挡+N（可为负）");
            add("VulnerablePower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "易伤", "受到攻击伤害×1.5");
            add("WeakPower", LearnedValueStore.PowerSemanticRole.DamageMult, "虚弱", "造成攻击伤害×0.75");
            add("FrailPower", LearnedValueStore.PowerSemanticRole.BlockAdd, "脆弱", "获得格挡×0.75");
            add("PoisonPower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "中毒", "回合初失去N生命并减1");
            add("DoomPower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "厄运", "生命降至N以下即死");
            add("RegenPower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "再生", "回合末回复N生命");
            add("PlatingPower", LearnedValueStore.PowerSemanticRole.BlockAdd, "镀层", "回合末获得N格挡");
            add("ThornsPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "荆棘", "每次受击反弹N伤害");
            add("FlameBarrierPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "烈焰屏障", "每次受击反弹N伤害");
            add("ArtifactPower", LearnedValueStore.PowerSemanticRole.PositionalOrInert, "神器", "抵消接下来N次减益");
            add("IntangiblePower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "无实体", "受到伤害降为1");
            add("BufferPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "缓冲", "抵消接下来N次生命损失");
            add("VigorPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "活力", "下N张攻击伤害+N");
            add("RitualPower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "仪式", "回合末永久+N力量");
            add("RagePower", LearnedValueStore.PowerSemanticRole.BlockAdd, "暴怒", "本回合每打攻击牌获N格挡");
            add("DoubleDamagePower", LearnedValueStore.PowerSemanticRole.DamageMult, "双倍伤害", "下N次攻击伤害×2");
            add("DuplicationPower", LearnedValueStore.PowerSemanticRole.MultiPlay, "复制", "下N张牌额外生效一次");
            add("BurstPower", LearnedValueStore.PowerSemanticRole.MultiPlay, "爆发", "下N张技能牌额外生效一次");
            add("NightmarePower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "梦魇", "下回合获得N张所选牌副本");
            add("SlowPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "迟缓", "本回合每出一张牌受击伤害+10%");
            add("ConfusedPower", LearnedValueStore.PowerSemanticRole.CostMod, "混乱", "抽牌时费用随机化");
            add("NoDrawPower", LearnedValueStore.PowerSemanticRole.PlayRestrict, "无法抽牌", "本回合不能再抽牌");
            add("NoBlockPower", LearnedValueStore.PowerSemanticRole.PlayRestrict, "无法格挡", "本回合不能再获得格挡");
            add("RingingPower", LearnedValueStore.PowerSemanticRole.PlayRestrict, "耳鸣", "本回合只能打出N张牌");
            add("TangledPower", LearnedValueStore.PowerSemanticRole.PlayRestrict, "缠绕", "本回合手牌不能被弃置");
            add("HexPower", LearnedValueStore.PowerSemanticRole.CardReaction, "妖术", "打出非攻击牌时获得N虚无");
            add("MindRotPower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "心灵腐蚀", "回合初少抽N牌");
            add("WasteAwayPower", LearnedValueStore.PowerSemanticRole.PlayRestrict, "虚耗", "回合初失去N能量");
            add("SlothPower", LearnedValueStore.PowerSemanticRole.PlayRestrict, "怠惰", "每回合首个动作前受N伤害");
            add("SmoggyPower", LearnedValueStore.PowerSemanticRole.PlayRestrict, "烟雾", "本回合不能打出技能牌");
            add("ShrinkPower", LearnedValueStore.PowerSemanticRole.DamageMult, "缩小", "造成伤害×0.75");
            add("ConstrictPower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "缠绕绞杀", "回合末受N不可格挡伤害");
            add("DisintegrationPower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "崩解", "回合末受N不可格挡伤害");
            add("StranglePower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "窒息", "回合末受N伤害");
            add("ImpaledPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "穿刺", "受到攻击时额外受N伤害");
            add("HangPower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "悬吊", "下回合初受N伤害");
            add("SuckPower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "吸取", "回合初吸走玩家N能量");
            add("SurprisePower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "惊喜", "回合初施加随机减益");
            add("OblivionPower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "湮灭", "倒数N回合后即死");
            add("DebilitatePower", LearnedValueStore.PowerSemanticRole.TempStatDown, "衰弱", "目标本回合力量/敏捷-N");
            add("ForegoneConclusionPower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "既定结局", "回合末若未受击则强化");
            add("ManglePower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "撕裂", "降低目标力量并追加伤害");
            add("CrushUnderPower", LearnedValueStore.PowerSemanticRole.TempStatDown, "碾压", "全体敌人临时力量-N");
            add("DyingStarPower", LearnedValueStore.PowerSemanticRole.TempStatDown, "将逝之星", "全体敌人临时力量大减");
            add("EnfeeblingTouchPower", LearnedValueStore.PowerSemanticRole.TempStatDown, "弱化之触", "单体临时力量-N");
            add("PiercingWailPower", LearnedValueStore.PowerSemanticRole.TempStatDown, "穿心哀号", "全体敌人临时力量-N");
            add("MonarchsGazePower", LearnedValueStore.PowerSemanticRole.TempStatDown, "君王凝视", "每张攻击牌叠加临时力量-N");
            add("RavenousPower", LearnedValueStore.PowerSemanticRole.DeathHook, "贪食", "同伴阵亡时+N力量并跳过回合");
            add("ShriekPower", LearnedValueStore.PowerSemanticRole.CardReaction, "尖啸", "被攻击时眩晕自身并施加易伤");
            add("CurlUpPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "蜷缩", "首次受击获得N格挡");
            add("SkittishPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "惊跳", "受攻击后获得N格挡");
            add("SlipperyPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "滑溜", "抵消接下来N次攻击");
            add("HardToKillPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "难杀", "单次受伤上限N");
            add("HardenedShellPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "硬化甲壳", "本回合最多破N甲");
            add("PlowPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "横冲直撞", "生命降至N时眩晕");
            add("AsleepPower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "沉睡", "受击N次后醒来");
            add("IllusionPower", LearnedValueStore.PowerSemanticRole.DeathHook, "幻影", "阵亡后满血复活一次");
            add("DieForYouPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "替你而死", "代替主人承受未格挡伤害");
            add("CoveredPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "掩护", "受击伤害转移给掩护者");
            add("GuardedPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "护卫", "受到伤害×0.5");
            add("InterceptPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "拦截", "代替队友承受本回合攻击");
            add("MinionPower", LearnedValueStore.PowerSemanticRole.PositionalOrInert, "爪牙", "首领战败时一同撤退");

            // =====================================================================================
            // Player archetype engines (CardType.Power cards whose PowerModel is a real type).
            // =====================================================================================
            add("CorruptionPower", LearnedValueStore.PowerSemanticRole.CostMod, "腐化", "技能牌费用0并消耗");
            add("BarricadePower", LearnedValueStore.PowerSemanticRole.BlockAdd, "壁垒", "格挡不再在回合末消失");
            add("DemonFormPower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "恶魔形态", "回合初+N力量");
            add("WraithFormPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "幽魂形态", "每回合获得无实体并损失敏捷");
            add("VoidFormPower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "虚空形态", "每打一张牌回N能量");
            add("ReaperFormPower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "收割形态", "攻击吸血并叠加力量");
            add("SerpentFormPower", LearnedValueStore.PowerSemanticRole.CardReaction, "蛇形", "每打一张牌造成N伤害");
            add("AfterimagePower", LearnedValueStore.PowerSemanticRole.BlockAdd, "残影", "每打一张牌获N格挡");
            add("EnvenomPower", LearnedValueStore.PowerSemanticRole.CardReaction, "涂毒", "未格挡攻击附加N中毒");
            add("NoxiousFumesPower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "毒雾", "回合初全体敌人+N中毒");
            add("AccelerantPower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "催速剂", "敌人中毒额外结算N次");
            add("AccuracyPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "精准", "小刀伤害+N");
            add("InfiniteBladesPower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "无限刀刃", "回合初生成N张小刀");
            add("FanOfKnivesPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "刀扇", "小刀改为攻击全体敌人");
            add("ToolsOfTheTradePower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "得心应手", "回合初抽N弃N");
            add("WellLaidPlansPower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "精心策划", "回合末保留N张手牌");
            add("FeelNoPainPower", LearnedValueStore.PowerSemanticRole.BlockAdd, "无痛", "每消耗一张牌获N格挡");
            add("DarkEmbracePower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "黑暗拥抱", "每消耗一张牌抽N牌");
            add("JuggernautPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "势不可挡", "获得格挡时对随机敌造成N伤害");
            add("RupturePower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "破裂", "自伤时+N力量");
            add("InfernoPower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "炼狱", "自伤转化为伤害增益");
            add("ViciousPower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "凶暴", "自伤时抽N牌");
            add("AggressionPower", LearnedValueStore.PowerSemanticRole.CostMod, "侵略", "牌库顶攻击牌入手并降费");
            add("ArsenalPower", LearnedValueStore.PowerSemanticRole.BlockAdd, "兵工厂", "每生成一张牌获N格挡");
            add("BeaconOfHopePower", LearnedValueStore.PowerSemanticRole.BlockAdd, "希望灯塔", "为队友提供额外格挡");
            add("BlackHolePower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "黑洞", "充能球额外激发一次");
            add("CalcifyPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "钙化", "奥斯提攻击+N");
            add("CallOfTheVoidPower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "虚空召唤", "回合初生成N个虚空球");
            add("ChildOfTheStarsPower", LearnedValueStore.PowerSemanticRole.BlockAdd, "星之子", "消耗星辰时获N格挡");
            add("CrimsonMantlePower", LearnedValueStore.PowerSemanticRole.BlockAdd, "绯红披风", "回合初按已损失生命获N格挡");
            add("CrueltyPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "残酷", "易伤敌人受到额外N伤害");
            add("DanseMacabrePower", LearnedValueStore.PowerSemanticRole.DamageAdd, "死亡之舞", "每打N费牌造成伤害");
            add("DevourLifePower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "吞噬生命", "攻击吸血并永久提升上限");
            add("DemesnePower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "领域", "回合初+N能量与+N牌");
            add("FurnacePower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "熔炉", "每回合锻造N次");
            add("GenesisPower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "创世", "回合初+N星辰");
            add("LethalityPower", LearnedValueStore.PowerSemanticRole.DamageMult, "致命", "攻击伤害+N%");
            add("LoopPower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "循环", "回合末额外触发N次球被动");
            add("NecroMasteryPower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "死灵精通", "奥斯提获得额外力量");
            add("NeurosurgePower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "神经冲击", "抽到能力牌时获得能量");
            add("OneForAllPower", LearnedValueStore.PowerSemanticRole.MultiPlay, "人人为我", "队友下张牌额外生效");
            add("OrbitPower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "轨道", "消耗星辰换取能量");
            add("PagestormPower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "书页风暴", "回合初多抽N牌");
            add("ParryPower", LearnedValueStore.PowerSemanticRole.BlockAdd, "招架", "打出攻击牌获N格挡");
            add("PillarOfCreationPower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "创生之柱", "回合初生成N张牌");
            add("PyrePower", LearnedValueStore.PowerSemanticRole.DamageAdd, "柴堆", "每消耗N张牌造成伤害");
            add("RoyaltiesPower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "版税", "回合初+N星辰");
            add("SeekingEdgePower", LearnedValueStore.PowerSemanticRole.DamageAdd, "锋锐之求", "锻造值转化为攻击伤害");
            add("SentryModePower", LearnedValueStore.PowerSemanticRole.BlockAdd, "哨兵模式", "回合末按球种获格挡");
            add("SneakyPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "鬼祟", "奇巧牌伤害+N");
            add("SoulboundPower", LearnedValueStore.PowerSemanticRole.BlockAdd, "灵魂绑定", "与队友共享格挡");
            add("SpectrumShiftPower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "光谱转换", "元素球互相转换");
            add("SpeedsterPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "极速", "本回合每抽N牌造成伤害");
            add("SpinnerPower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "纺轮", "回合初额外旋转球槽");
            add("SpiritOfAshPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "灰烬之灵", "每消耗N张牌对全体造成伤害");
            add("SwordSagePower", LearnedValueStore.PowerSemanticRole.DamageAdd, "剑圣", "帝王剑伤害+N");
            add("TankPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "坦克", "代替队友承受N%伤害");
            add("TheSealedThronePower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "封印王座", "每打一张牌+N星辰");
            add("ThunderPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "雷电", "闪电球额外伤害+N");
            add("TrackingPower", LearnedValueStore.PowerSemanticRole.DamageMult, "追踪", "对虚弱敌人攻击伤害+50%");
            add("UnmovablePower", LearnedValueStore.PowerSemanticRole.BlockAdd, "不可动摇", "格挡保留并减伤");
            add("VeilpiercerPower", LearnedValueStore.PowerSemanticRole.DamageMult, "破纱", "无视格挡造成伤害");
            add("UnderworldPower", LearnedValueStore.PowerSemanticRole.DeathHook, "冥界", "阵亡时以N血复活");
            add("TheHuntPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "狩猎", "对标记目标伤害+N");
            add("TerritorialPower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "领地", "回合初递增力量");
            add("ThieveryPower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "窃盗", "回合末偷走N金币");
            add("EscapeArtistPower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "逃脱大师", "N回合后逃离战斗");
            add("SandpitPower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "流沙", "N回合后吞没全场");
            add("SteamEruptionPower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "蒸汽爆发", "N回合后对全体玩家造成大伤害");
            add("CrabRagePower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "蟹怒", "同伴阵亡时获得N格挡与力量");
            add("InfestedPower", LearnedValueStore.PowerSemanticRole.DeathHook, "寄生", "阵亡后孵化出子体");
            add("FlutterPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "振翅", "受击剥离层数，归零则眩晕");
            add("BurrowedPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "潜伏", "破壳后眩晕");
            add("SurroundedPower", LearnedValueStore.PowerSemanticRole.PositionalOrInert, "被围", "背刺方向切换");
            add("FlankingPower", LearnedValueStore.PowerSemanticRole.PositionalOrInert, "夹击", "背刺伤害加成");
            add("BackAttackLeftPower", LearnedValueStore.PowerSemanticRole.PositionalOrInert, "背刺(左)", "夹击位置标识");
            add("BackAttackRightPower", LearnedValueStore.PowerSemanticRole.PositionalOrInert, "背刺(右)", "夹击位置标识");
            add("TagTeamPower", LearnedValueStore.PowerSemanticRole.MultiPlay, "接力", "队友接手时额外生效");
            add("CoordinatePower", LearnedValueStore.PowerSemanticRole.DamageAdd, "协同", "全队攻击伤害+N");
            add("EnsemblePower", LearnedValueStore.PowerSemanticRole.DamageAdd, "合奏", "按队友数量提升伤害");
            add("ChoBarbsPower", LearnedValueStore.PowerSemanticRole.CardReaction, "柯之刺", "打出柯音符时反弹伤害");
            add("CacophonyPower", LearnedValueStore.PowerSemanticRole.CardReaction, "杂音", "打出不同音符时造成伤害");
            add("ConcoctPower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "调配", "回合初生成N张药剂牌");
            add("CorrosiveWavePower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "腐蚀波", "回合初全体敌人+N中毒");
            add("CoveringFirePower", LearnedValueStore.PowerSemanticRole.BlockAdd, "掩护射击", "为队友提供格挡并反击");
            add("DampenPower", LearnedValueStore.PowerSemanticRole.PlayRestrict, "抑制", "存活期间玩家全牌降级");
            add("DrawCardsNextTurnPower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "下回抽牌", "下回合初多抽N牌");
            add("StarNextTurnPower", LearnedValueStore.PowerSemanticRole.EnergyOrOrb, "下回星辰", "下回合初+N星辰");
            add("ExplosivePower", LearnedValueStore.PowerSemanticRole.DeathHook, "爆裂", "阵亡时对全场造成N伤害");
            add("FadePower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "消散", "回合末获得N无实体");
            add("FreeAttackPower", LearnedValueStore.PowerSemanticRole.CostMod, "免费攻击", "下N张攻击牌费用0");
            add("FreeSkillPower", LearnedValueStore.PowerSemanticRole.CostMod, "免费技能", "下N张技能牌费用0");
            add("FreePowerPower", LearnedValueStore.PowerSemanticRole.CostMod, "免费能力", "下N张能力牌费用0");
            add("MonologuePower", LearnedValueStore.PowerSemanticRole.TurnStartScaling, "独白", "每回合叠加伤害增益");
            add("BlurPower", LearnedValueStore.PowerSemanticRole.BlockAdd, "朦胧", "格挡保留N回合");
            add("ColossusPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "巨像", "易伤状态下受伤减半");
            add("BorrowedTimePower", LearnedValueStore.PowerSemanticRole.CostMod, "借用时间", "技能牌费用被延后支付");
            add("PainfulStabsPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "疼痛戳刺", "未格挡受伤塞N张伤口");
            add("PaperCutsPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "纸伤", "未格挡受伤永久失去N最大生命");
            add("RampartPower", LearnedValueStore.PowerSemanticRole.BlockAdd, "盾墙", "每回合初为炮手加N格挡");
            add("StockPower", LearnedValueStore.PowerSemanticRole.DeathHook, "库存", "阵亡后按层数再召唤N具机体");
            add("ReattachPower", LearnedValueStore.PowerSemanticRole.DeathHook, "断节再生", "未全灭时复活回血");
            add("BattlewornDummyTimeLimitPower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "限期傀儡", "倒数N回合后离场");
            add("HighVoltagePower", LearnedValueStore.PowerSemanticRole.TurnEndCountdown, "高压", "回合末+N力量");

            add("AimPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "瞄准", "下张攻击伤害+N");
            add("ArcheryPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "箭术", "箭矢伤害+N");
            add("ForbiddenGrimoirePower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "禁忌魔典", "回合初额外生成N张牌");
            add("FriendshipPower", LearnedValueStore.PowerSemanticRole.BlockAdd, "友情", "为队友提供格挡");
            add("HauntPower", LearnedValueStore.PowerSemanticRole.DamageTakenReact, "萦绕", "受击时施加N层减益");
            add("JugglingPower", LearnedValueStore.PowerSemanticRole.CardGenOrDraw, "杂耍", "手牌不足时补抽N牌");
            add("OneTwoPunchPower", LearnedValueStore.PowerSemanticRole.DamageAdd, "连击", "本回合第二张攻击伤害+N");
            add("StretchPower", LearnedValueStore.PowerSemanticRole.BlockAdd, "伸展", "格挡值+N");
            return d;
        }
    }
}
