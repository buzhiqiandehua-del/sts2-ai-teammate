using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    // =========================================================================================
    // Directive #5.182 Task 1 - FULL 69-potion registry + pure tactical evaluator.
    //
    // Ground truth: sts2.dll ModelDb.AllPotions / ModelDb.Contains(Type) contains exactly 69
    // PotionModel types (67 playable, plus DeprecatedPotion and MockDiscardAndAddShivsPotion).
    // Rarity / Usage / TargetType below are copied from that reflection audit; numeric effects
    // come from the existing #5.169 semantic knowledge base and localization/zhs/potions.json.
    // This file is Godot-free: no engine calls, only plain arithmetic + offline reflection.
    // =========================================================================================

    public enum PotionUsageKind { CombatOnly, AnyTime, Automatic }

    public enum PotionCategory
    {
        AutoRevive,
        OutOfCombatMeta,
        BossDefense,
        BossScaling,
        ComboRequiresHand,
        InstantDamage,
        InstantBlock,
        ResourceTempo,
        ClassMechanic,
        ShopGold,
        Debuff,
        NonPlayable
    }

    public enum PotionPhase { Combat, OutOfCombat, Shop, Discard }

    public sealed class PotionEntry
    {
        public string Id;               // exact game id, e.g. POTION.FAIRY_IN_A_BOTTLE
        public string Token;            // normalized id, e.g. FAIRY_IN_A_BOTTLE
        public string TypeName;         // exact PotionModel subclass name in sts2.dll
        public string Rarity;           // Common / Uncommon / Rare / Event / Token / None
        public string TargetType;       // Self / AnyPlayer / AnyEnemy / AllEnemies / TargetedNoCreature
        public PotionUsageKind Usage;
        public string Pool;
        public PotionCategory Category;
        public int KeepTier;            // 0-100 retention / discard / shop-buy priority
        public bool SaveForBossOrElite;
        public bool IsNonPlayable;
        public readonly Dictionary<string, double> Vars = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        public double Var(string key)
        {
            double v;
            return Vars.TryGetValue(key, out v) ? v : 0.0;
        }

        public override string ToString() { return Token + " (" + TypeName + ")"; }
    }

    public sealed class PotionAuditResult
    {
        public int LivePotionCount;         // registry entries confirmed present in ModelDb (69)
        public int RegisteredCount;
        public int PlayableCount;
        public int NonPlayableCount;
        public readonly List<string> Unclassified = new List<string>();
        public readonly List<string> Missing = new List<string>();

        public bool Pass
        {
            get
            {
                return LivePotionCount == 69 && Unclassified.Count == 0 && Missing.Count == 0;
            }
        }

        public override string ToString()
        {
            return string.Format("live={0} registered={1} playable={2} nonPlayable={3} unclassified={4} missing={5} pass={6}",
                LivePotionCount, RegisteredCount, PlayableCount, NonPlayableCount,
                Unclassified.Count, Missing.Count, Pass);
        }
    }

    public static class PotionFullRegistry
    {
        private static readonly Dictionary<string, PotionEntry> ByToken = new Dictionary<string, PotionEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, PotionEntry> ByType = new Dictionary<string, PotionEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<PotionEntry> Ordered = new List<PotionEntry>();
        private static bool _built;

        public static List<PotionEntry> All
        {
            get { Build(); return new List<PotionEntry>(Ordered); }
        }

        private static void Add(string typeName, string token, string rarity, string usage, string target,
            PotionCategory category, int keepTier, bool saveForBossOrElite, bool nonPlayable, params string[] vars)
        {
            var e = new PotionEntry();
            e.TypeName = typeName;
            e.Token = token;
            e.Id = "POTION." + token;
            e.Rarity = rarity;
            e.Pool = rarity;
            e.TargetType = target;
            e.Usage = usage == "Automatic" ? PotionUsageKind.Automatic
                    : usage == "AnyTime" ? PotionUsageKind.AnyTime : PotionUsageKind.CombatOnly;
            e.Category = category;
            e.KeepTier = Math.Max(0, Math.Min(100, keepTier));
            e.SaveForBossOrElite = saveForBossOrElite;
            e.IsNonPlayable = nonPlayable;
            if (vars != null)
            {
                for (int i = 0; i < vars.Length; i++)
                {
                    int eq = vars[i].IndexOf('=');
                    if (eq <= 0) continue;
                    double v;
                    if (double.TryParse(vars[i].Substring(eq + 1), System.Globalization.CultureInfo.InvariantCulture, out v))
                        e.Vars[vars[i].Substring(0, eq)] = v;
                }
            }
            ByToken[e.Token] = e;
            ByToken[e.Id] = e;
            ByType[e.TypeName] = e;
            Ordered.Add(e);
        }

        public static void Build()
        {
            if (_built) return;
            lock (typeof(PotionFullRegistry))
            {
                if (_built) return;

                // ---------- AutoRevive / non-playable ----------
                Add("FairyInABottle", "FAIRY_IN_A_BOTTLE", "Rare", "Automatic", "Self", PotionCategory.AutoRevive, 100, true, false, "AutoRevive=1");
                Add("GhostInAJar", "GHOST_IN_A_JAR", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.AutoRevive, 95, true, false, "Intangible=1");
                Add("DeprecatedPotion", "DEPRECATED_POTION", "None", "CombatOnly", "AnyEnemy", PotionCategory.NonPlayable, 0, false, true);
                Add("MockDiscardAndAddShivsPotion", "MOCK_DISCARD_AND_ADD_SHIVS_POTION", "None", "CombatOnly", "Self", PotionCategory.NonPlayable, 0, false, true);

                // ---------- Out-of-combat meta / shop gold ----------
                Add("FruitJuice", "FRUIT_JUICE", "Rare", "AnyTime", "AnyPlayer", PotionCategory.OutOfCombatMeta, 45, false, false, "MaxHp=5");
                Add("FoulPotion", "FOUL_POTION", "Event", "AnyTime", "TargetedNoCreature", PotionCategory.ShopGold, 85, false, false, "SelfDamage=12", "EnemyDamage=12", "ShopGold=100");
                Add("EntropicBrew", "ENTROPIC_BREW", "Rare", "AnyTime", "AnyPlayer", PotionCategory.OutOfCombatMeta, 92, true, false, "PotionSlotsFilled=3");
                Add("BloodPotion", "BLOOD_POTION", "Common", "AnyTime", "AnyPlayer", PotionCategory.OutOfCombatMeta, 40, false, false, "HealPercent=20");
                Add("Ambergris", "AMBERGRIS", "Event", "AnyTime", "AnyPlayer", PotionCategory.BossScaling, 94, true, false, "HealPercent=50", "ExtraTurn=1");

                // ---------- Boss defense ----------
                Add("BlockPotion", "BLOCK_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.InstantBlock, 32, false, false, "Block=12");
                Add("ShipInABottle", "SHIP_IN_A_BOTTLE", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.BossDefense, 72, true, false, "Block=10", "NextTurnBlock=10");
                Add("Fortifier", "FORTIFIER", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.InstantBlock, 68, true, false, "BlockMultiplier=3", "MinBlock=8");
                Add("LuckyTonic", "LUCKY_TONIC", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.BossDefense, 90, true, false, "Buffer=1");
                Add("BeetleJuice", "BEETLE_JUICE", "Rare", "CombatOnly", "AnyEnemy", PotionCategory.BossDefense, 88, true, false, "EnemyDamageDecreasePercent=30", "Duration=4");
                Add("HeartOfIron", "HEART_OF_IRON", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.BossDefense, 63, true, false, "Plating=7");
                Add("LiquidBronze", "LIQUID_BRONZE", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.BossDefense, 65, true, false, "Thorns=3");
                Add("RegenPotion", "REGEN_POTION", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.BossScaling, 70, true, false, "Regen=5");
                Add("StableSerum", "STABLE_SERUM", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 60, false, false, "RetainHand=1");

                // ---------- Instant damage / debuff ----------
                Add("FirePotion", "FIRE_POTION", "Common", "CombatOnly", "AnyEnemy", PotionCategory.InstantDamage, 30, false, false, "Damage=20");
                Add("PotionShapedRock", "POTION_SHAPED_ROCK", "Token", "CombatOnly", "AnyEnemy", PotionCategory.InstantDamage, 15, false, false, "Damage=15");
                Add("ExplosiveAmpoule", "EXPLOSIVE_AMPOULE", "Common", "CombatOnly", "AllEnemies", PotionCategory.InstantDamage, 42, false, false, "Damage=10", "DamageAllEnemies=1");
                Add("PoisonPotion", "POISON_POTION", "Common", "CombatOnly", "AnyEnemy", PotionCategory.Debuff, 40, false, false, "Poison=6");
                Add("WeakPotion", "WEAK_POTION", "Common", "CombatOnly", "AnyEnemy", PotionCategory.Debuff, 38, false, false, "Weak=3");
                Add("VulnerablePotion", "VULNERABLE_POTION", "Common", "CombatOnly", "AnyEnemy", PotionCategory.Debuff, 42, false, false, "Vulnerable=3");
                Add("PotionOfBinding", "POTION_OF_BINDING", "Uncommon", "CombatOnly", "AllEnemies", PotionCategory.Debuff, 48, false, false, "Weak=1", "Vulnerable=1");
                Add("ShacklingPotion", "SHACKLING_POTION", "Rare", "CombatOnly", "AllEnemies", PotionCategory.Debuff, 90, true, false, "EnemyStrengthLoss=7");
                Add("PotionOfDoom", "POTION_OF_DOOM", "Common", "CombatOnly", "AnyEnemy", PotionCategory.Debuff, 58, false, false, "Doom=33");
                Add("PowderedDemise", "POWDERED_DEMISE", "Uncommon", "CombatOnly", "AnyEnemy", PotionCategory.Debuff, 78, true, false, "DoomPerTurn=9");

                // ---------- Combo / hand-dependent amplifiers ----------
                Add("GigantificationPotion", "GIGANTIFICATION_POTION", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.ComboRequiresHand, 86, true, false, "AttackMultiplier=3", "MinAttackDamage=14");
                Add("Duplicator", "DUPLICATOR", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.ComboRequiresHand, 87, true, false, "DuplicateNextCard=1");
                Add("FlexPotion", "FLEX_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.ComboRequiresHand, 55, false, false, "TempStrength=5");
                Add("TouchOfInsanity", "TOUCH_OF_INSANITY", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.ComboRequiresHand, 66, false, false, "FreeCard=1", "MinCardCost=2");
                Add("BlessingOfTheForge", "BLESSING_OF_THE_FORGE", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.ComboRequiresHand, 62, false, false, "UpgradeHand=1");
                Add("PrecisionPotion", "PRECISION_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.ComboRequiresHand, 50, false, false, "Aim=21");
                Add("SoldiersStew", "SOLDIERS_STEW", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.BossScaling, 80, true, false, "ReplayStrike=1");
                Add("GlowwaterPotion", "GLOWWATER_POTION", "Event", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 44, false, false, "ExhaustHand=1", "Draw=10");
                Add("SneckoOil", "SNECKO_OIL", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 46, false, false, "Draw=7", "RandomizeCost=1");
                Add("LiquidMemories", "LIQUID_MEMORIES", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 74, true, false, "DrawFromDiscard=1");
                Add("DropletOfPrecognition", "DROPLET_OF_PRECOGNITION", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 74, true, false, "TutorFromDraw=1");

                // ---------- Resource / draw / energy tempo ----------
                Add("EnergyPotion", "ENERGY_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 52, false, false, "Energy=2");
                Add("SwiftPotion", "SWIFT_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 48, false, false, "Draw=3");
                Add("CureAll", "CURE_ALL", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 54, false, false, "Energy=1", "Draw=2");
                Add("RadiantTincture", "RADIANT_TINCTURE", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.BossScaling, 78, true, false, "Energy=1", "EnergyPerTurn=1", "Turns=3");
                Add("Clarity", "CLARITY", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.BossScaling, 75, true, false, "Draw=1");
                Add("GamblersBrew", "GAMBLERS_BREW", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 44, false, false, "Draw=1", "DiscardHand=1");
                Add("BottledPotential", "BOTTLED_POTENTIAL", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 58, false, false, "Draw=2", "RandomCards=5");
                Add("CosmicConcoction", "COSMIC_CONCOCTION", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 60, false, false, "Draw=3", "RandomCards=3");
                Add("DistilledChaos", "DISTILLED_CHAOS", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 60, false, false, "Draw=3", "RandomCards=3");
                Add("Ashwater", "ASHWATER", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 56, false, false, "Energy=1", "Draw=1");
                Add("OrobicAcid", "OROBIC_ACID", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 52, false, false, "FreeCard=1");
                Add("AttackPotion", "ATTACK_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 40, false, false, "FreeCard=1");
                Add("SkillPotion", "SKILL_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 40, false, false, "FreeCard=1");
                Add("PowerPotion", "POWER_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 42, false, false, "FreeCard=1");
                Add("ColorlessPotion", "COLORLESS_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 42, false, false, "FreeCard=1");
                Add("CunningPotion", "CUNNING_POTION", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 48, false, false, "Draw=3", "RandomCards=3");
                Add("BottledSong", "BOTTLED_SONG", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 46, false, false, "Draw=2", "RandomCards=2");
                Add("PotOfGhouls", "POT_OF_GHOULS", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 54, false, false, "Draw=2", "RandomCards=2");
                Add("CrystallineEuphoria", "CRYSTALLINE_EUPHORIA", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.ResourceTempo, 58, false, false, "Draw=3", "RandomCards=3");
                Add("StarPotion", "STAR_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.ClassMechanic, 64, false, false, "Stars=3");

                // ---------- Class mechanics / permanent scaling ----------
                Add("StrengthPotion", "STRENGTH_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.BossScaling, 70, true, false, "PermStrength=2");
                Add("DexterityPotion", "DEXTERITY_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.BossScaling, 70, true, false, "PermDex=2");
                Add("SpeedPotion", "SPEED_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.BossScaling, 58, false, false, "TempDex=5");
                Add("FyshOil", "FYSH_OIL", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.BossScaling, 75, true, false, "PermStrength=1", "PermDex=1");
                Add("MazalethsGift", "MAZALETHS_GIFT", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.BossScaling, 88, true, false, "Ritual=1");
                Add("FocusPotion", "FOCUS_POTION", "Common", "CombatOnly", "AnyPlayer", PotionCategory.ClassMechanic, 72, true, false, "Focus=2");
                Add("PotionOfCapacity", "POTION_OF_CAPACITY", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.ClassMechanic, 72, true, false, "OrbSlots=2");
                Add("EssenceOfDarkness", "ESSENCE_OF_DARKNESS", "Rare", "CombatOnly", "AnyPlayer", PotionCategory.ClassMechanic, 82, true, false, "DarkOrbs=1");
                Add("KingsCourage", "KINGS_COURAGE", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.ClassMechanic, 68, false, false, "Forge=15");
                Add("BoneBrew", "BONE_BREW", "Uncommon", "CombatOnly", "AnyPlayer", PotionCategory.ClassMechanic, 60, false, false, "Summon=15");

                _built = true;
            }
        }

        public static PotionEntry GetById(string idOrToken)
        {
            if (string.IsNullOrEmpty(idOrToken)) return null;
            Build();
            PotionEntry e;
            if (ByToken.TryGetValue(idOrToken, out e)) return e;
            string u = idOrToken.ToUpperInvariant();
            if (ByToken.TryGetValue(u, out e)) return e;
            if (ByType.TryGetValue(idOrToken, out e)) return e;
            return null;
        }

        public static PotionEntry GetByTypeName(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return null;
            Build();
            PotionEntry e;
            return ByType.TryGetValue(typeName, out e) ? e : null;
        }

        public static int KeepTier(string idOrToken)
        {
            PotionEntry e = GetById(idOrToken);
            return e == null ? 0 : e.KeepTier;
        }

        private static bool ModelDbContains(Type dbType, Type modelType)
        {
            try
            {
                MethodInfo mi = dbType.GetMethod("Contains", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (mi == null) return false;
                object v = mi.Invoke(null, new object[] { modelType });
                return v is bool && (bool)v;
            }
            catch { return false; }
        }

        private static void BootstrapModelDb(Type dbType, Assembly asm)
        {
            try
            {
                Type abstractModel = asm.GetType("MegaCrit.Sts2.Core.Models.AbstractModel");
                if (abstractModel == null) return;
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException ex)
                {
                    var partial = new List<Type>();
                    for (int i = 0; i < ex.Types.Length; i++) if (ex.Types[i] != null) partial.Add(ex.Types[i]);
                    types = partial.ToArray();
                }
                var subtypes = new List<Type>();
                for (int i = 0; i < types.Length; i++)
                    if (types[i] != null && !types[i].IsAbstract && !types[i].IsGenericTypeDefinition && abstractModel.IsAssignableFrom(types[i]))
                        subtypes.Add(types[i]);
                MethodInfo init = dbType.GetMethod("Init", BindingFlags.Public | BindingFlags.Static);
                if (init != null) init.Invoke(null, new object[] { subtypes.ToArray() });
            }
            catch { }
        }

        /// <summary>
        /// Offline audit against sts2.dll. `ModelDb.AllPotions` is a LINQ ordering iterator, so the
        /// audit reads its presence through ModelDb.Contains(Type) (the same membership the
        /// iterator yields) to avoid runtime-specific LINQ/Unsafe version skew in the probe host.
        /// </summary>
        public static PotionAuditResult Audit()
        {
            Build();
            var result = new PotionAuditResult();
            result.RegisteredCount = Ordered.Count;
            for (int i = 0; i < Ordered.Count; i++)
            {
                if (Ordered[i].IsNonPlayable) result.NonPlayableCount++;
                else result.PlayableCount++;
            }

            Type potBase = typeof(PotionModel);
            Assembly asm = potBase.Assembly;
            Type dbType = asm.GetType("MegaCrit.Sts2.Core.Models.ModelDb");
            if (dbType == null)
            {
                for (int i = 0; i < Ordered.Count; i++) result.Missing.Add(Ordered[i].TypeName);
                return result;
            }
            if (!ModelDbContains(dbType, typeof(AbstractModel))) BootstrapModelDb(dbType, asm);

            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                var partial = new List<Type>();
                for (int i = 0; i < ex.Types.Length; i++) if (ex.Types[i] != null) partial.Add(ex.Types[i]);
                types = partial.ToArray();
            }
            for (int i = 0; i < types.Length; i++)
            {
                Type t = types[i];
                if (t == null || t.IsAbstract || t.IsGenericTypeDefinition) continue;
                if (!potBase.IsAssignableFrom(t)) continue;
                if (!ModelDbContains(dbType, t)) continue;
                result.LivePotionCount++;
                if (GetByTypeName(t.Name) == null && !result.Unclassified.Contains(t.Name)) result.Unclassified.Add(t.Name);
            }
            for (int i = 0; i < Ordered.Count; i++)
            {
                Type t = asm.GetType("MegaCrit.Sts2.Core.Models.Potions." + Ordered[i].TypeName);
                if (t == null)
                {
                    // Fall back to a name scan; namespace layout differs across sts2 builds.
                    for (int j = 0; j < types.Length; j++)
                        if (types[j] != null && types[j].Name == Ordered[i].TypeName) { t = types[j]; break; }
                }
                if (t == null || !ModelDbContains(dbType, t)) result.Missing.Add(Ordered[i].TypeName);
            }
            return result;
        }
    }

    // =========================================================================================
    // Pure tactical evaluator. No Godot / engine types: every caller maps its live state into a
    // PotionContext, so the same scoring can be unit-tested offline and reused by every hook.
    // =========================================================================================

    public sealed class PotionHandCard
    {
        public bool IsAttack;
        public bool IsPower;
        public bool IsBlock;
        public bool IsPlayable = true;
        public bool MultiHit;
        public bool Finisher;
        public int Cost;
        public int Damage;
        public int Block;
        public int StarCost;
    }

    public sealed class PotionContext
    {
        public string PotionId = "";
        public PotionPhase Phase = PotionPhase.Combat;
        public int Hp = 60;
        public int MaxHp = 80;
        public int ActorBlock;
        public double Incoming;
        public int IncomingHits = 1;
        public int EnemyHp;
        public int EnemyBlock;
        public int EnemyDoom;
        public int Energy = 3;
        public int Stars;
        public int EmptyPotionSlots;
        public int DrawPileCount;
        public int DiscardPileCount;
        public bool IsBossOrElite;
        public bool IsMerchantRoom;
        public bool AllyLowHp;
        public bool EndOfTurn;
        public bool AllowFruitJuiceInCombat;
        public bool IsMpCoopActive;
        public int PartySize = 1;
        public double TeamIncoming;
        public int TeamIncomingHits;
        public bool AnyAllyLethal;
        public double TeamHpRatio = 1.0;
        public double TeamUnblocked;
        public bool TargetIsAlly;
        public bool TargetHasArtifact;
        public int TargetArtifactAmount;
        public bool IsBossRoom;
        public int Turn = 1;
        public int ProjectedHpLoss;
        public readonly List<PotionHandCard> Hand = new List<PotionHandCard>();

        public double HpRatio { get { return Hp <= 0 || MaxHp <= 0 ? 0.0 : (double)Hp / MaxHp; } }
    }

    public sealed class PotionDecision
    {
        public double Score;
        public bool Veto;
        public bool ShouldDrink;
        public string Reason = "";

        public static PotionDecision Deny(double score, string reason)
        {
            return new PotionDecision { Score = score, Veto = true, Reason = reason };
        }

        public static PotionDecision Accept(double score, string reason, bool drink = false)
        {
            return new PotionDecision { Score = score, Veto = false, Reason = reason, ShouldDrink = drink };
        }
    }

    public static class PotionTactics
    {
        public static bool IsDoomLethal(int currentDoom, int enemyHp, int enemyBlock, int addedDoom)
        {
            // #5.190: `DoomPower.IsOwnerDoomed` is `!(CurrentHp > Amount)` — BLOCK IS IGNORED.
            // The old `enemyHp + enemyBlock` bound made a Doom lethal look unreachable whenever the
            // target had any Block up, which is exactly when the stack is worth cashing.
            return DoomLethal5_190.IsLethal(enemyHp, currentDoom, addedDoom);
        }

        public static int RetentionTier(string potionId)
        {
            return PotionFullRegistry.KeepTier(potionId);
        }

        private static bool HasPlayableAttack(PotionContext c, int minDamage, out int bestDamage)
        {
            bestDamage = 0;
            bool any = false;
            for (int i = 0; i < c.Hand.Count; i++)
            {
                PotionHandCard h = c.Hand[i];
                if (h == null || !h.IsAttack || !h.IsPlayable) continue;
                if (h.Cost > c.Energy || h.StarCost > c.Stars) continue;
                any = true;
                if (h.Damage > bestDamage) bestDamage = h.Damage;
            }
            return any && bestDamage >= minDamage;
        }

        private static bool HasPlayableExpensiveOrPower(PotionContext c)
        {
            for (int i = 0; i < c.Hand.Count; i++)
            {
                PotionHandCard h = c.Hand[i];
                if (h == null || !h.IsPlayable) continue;
                if (h.Cost > c.Energy || h.StarCost > c.Stars) continue;
                if (h.IsPower || h.Cost >= 2 || h.Finisher) return true;
            }
            return false;
        }

        private static bool HasPlayableBlockCard(PotionContext c, out int playableBlockCount)
        {
            playableBlockCount = 0;
            for (int i = 0; i < c.Hand.Count; i++)
            {
                PotionHandCard h = c.Hand[i];
                if (h == null || !h.IsBlock || !h.IsPlayable) continue;
                if (h.Cost > c.Energy || h.StarCost > c.Stars) continue;
                playableBlockCount++;
            }
            return playableBlockCount > 0;
        }

        private static bool BrickedHand(PotionContext c)
        {
            int playable = 0;
            for (int i = 0; i < c.Hand.Count; i++)
            {
                PotionHandCard h = c.Hand[i];
                if (h != null && h.IsPlayable && h.Cost <= c.Energy && h.StarCost <= c.Stars) playable++;
            }
            return playable <= 1;
        }

        private static bool WinningHand(PotionContext c)
        {
            int best = 0;
            for (int i = 0; i < c.Hand.Count; i++)
            {
                PotionHandCard h = c.Hand[i];
                if (h != null && h.IsAttack && h.IsPlayable && h.Cost <= c.Energy && h.Damage > best) best = h.Damage;
            }
            return best >= 20 && c.Incoming <= c.ActorBlock;
        }

        public static PotionDecision Evaluate(PotionContext c)
        {
            if (c == null) return PotionDecision.Deny(-1000.0, "null context");
            PotionEntry e = PotionFullRegistry.GetById(c.PotionId);
            if (e == null || e.IsNonPlayable) return PotionDecision.Deny(-1000.0, "unknown or non-playable potion");
            if (c.Phase == PotionPhase.OutOfCombat) return EvaluateOutOfCombat(c, e);
            if (c.Phase == PotionPhase.Shop) return EvaluateShop(c, e);
            if (c.Phase == PotionPhase.Discard) return EvaluateDiscard(c, e);
            return EvaluateCombat(c, e);
        }

        public static PotionDecision EvaluateCombat(PotionContext c)
        {
            return EvaluateCombat(c, PotionFullRegistry.GetById(c == null ? "" : c.PotionId));
        }

        private static PotionDecision EvaluateCombat(PotionContext c, PotionEntry e)
        {
            if (c == null || e == null) return PotionDecision.Deny(-1000.0, "invalid context");
            if (e.IsNonPlayable) return PotionDecision.Deny(-1000.0, "non-playable");
            if (e.Usage == PotionUsageKind.Automatic) return PotionDecision.Deny(-1000.0, "automatic potion");
            string id = e.Token;
            double score = 40.0;
            if (e.Rarity == "Rare") score += 12.0;
            else if (e.Rarity == "Uncommon") score += 6.0;

            bool conserve = !c.IsBossOrElite && c.ProjectedHpLoss <= 5;
            bool earlyBossTurn = c.IsBossOrElite && c.Turn <= 2;
            bool coopTeamGate = c.IsMpCoopActive && c.PartySize >= 2;

            // v1.6.2 PR-A4: 4P/MP Artifact anti-wall for pure debuff potions.
            // Prevents T1 debuff potion waste into high-Artifact bosses like AEONGLASS (6 Artifact).
            if (coopTeamGate)
            {
                int artAmt = c.TargetArtifactAmount > 0 ? c.TargetArtifactAmount : (c.TargetHasArtifact ? 1 : 0);
                if (artAmt > 0)
                {
                    bool isPureDebuffPot = (id == "VULNERABLE_POTION" || id == "FEAR_POTION" || id == "WEAK_POTION"
                        || id == "POISON_POTION" || id == "BEETLE_JUICE" || id == "SHACKLING_POTION"
                        || id == "POTION_OF_BINDING");
                    if (isPureDebuffPot)
                    {
                        if (artAmt >= 2)
                        {
                            return PotionDecision.Deny(-1000.0, id + ": blocked by enemy Artifact >= 2");
                        }
                        if (id != "POTION_OF_BINDING")
                        {
                            score -= 65.0;
                        }
                    }
                }
            }

            // Never drink the revive / permanent-slot potions in ordinary combat.
            if (id == "FAIRY_IN_A_BOTTLE") return PotionDecision.Deny(-1000.0, "FAIRY: never spend");
            if (id == "FRUIT_JUICE")
            {
                if (c.AllowFruitJuiceInCombat && c.ProjectedHpLoss < c.Hp)
                    return PotionDecision.Accept(c.IsBossRoom || c.IsBossOrElite ? 120.0 : 95.0, "FRUIT_JUICE: +5 MaxHP in safe 2P+ combat");
                return PotionDecision.Deny(-1000.0, "FRUIT_JUICE: drink between rooms to free the slot");
            }
            if (id == "GHOST_IN_A_JAR" && !conserve) score += c.Incoming >= c.ActorBlock + c.Hp ? 140.0 : 60.0;
            if (id == "AMBERGRIS")
            {
                if (!c.IsBossOrElite && c.HpRatio > 0.35) return PotionDecision.Deny(-1000.0, "AMBERGRIS: save extra turn for Elite/Boss");
                score += 145.0;
            }
            if (id == "ENTROPIC_BREW")
            {
                if (c.EmptyPotionSlots <= 0) return PotionDecision.Deny(-1000.0, "ENTROPIC_BREW: belt already full");
                score += c.EmptyPotionSlots >= 2 ? 80.0 : 25.0;
            }
            if (id == "FOUL_POTION")
            {
                if (c.HpRatio <= 0.35 || c.AllyLowHp) return PotionDecision.Deny(-1000.0, "FOUL_POTION: self/ally damage would kill");
                score -= 75.0; // merchant throw is worth far more than 24 combat damage
            }

            // Strict anti-waste gates.
            if (id == "FORTIFIER")
            {
                if (c.ActorBlock < 8 || c.Incoming <= c.ActorBlock)
                    return PotionDecision.Deny(-1000.0, "FORTIFIER: no meaningful block to triple");
                score += c.ActorBlock >= 12 && c.Incoming > c.ActorBlock ? 115.0 : 45.0;
            }
            if (id == "GIGANTIFICATION_POTION")
            {
                int best = 0;
                bool hasAttack = false;
                for (int i = 0; i < c.Hand.Count; i++)
                {
                    PotionHandCard h = c.Hand[i];
                    if (h == null || !h.IsAttack || !h.IsPlayable || h.Cost > c.Energy || h.StarCost > c.Stars) continue;
                    hasAttack = true;
                    if (h.Damage > best) best = h.Damage;
                    if (h.MultiHit || h.Finisher) best = Math.Max(best, 20);
                }
                bool bossCoopRelax = c.IsBossRoom && coopTeamGate;
                if (!hasAttack || (!bossCoopRelax && best < 14))
                    return PotionDecision.Deny(-1000.0, bossCoopRelax
                        ? "GIGANTIFICATION: no playable Attack in Boss room"
                        : "GIGANTIFICATION: no playable Attack >= 14");
                score += 70.0 + best;
            }
            if (id == "DUPLICATOR")
            {
                if (c.EndOfTurn || !HasPlayableExpensiveOrPower(c))
                    return PotionDecision.Deny(-1000.0, "DUPLICATOR: no high-value card left this turn");
                score += 90.0;
            }
            if (id == "FLEX_POTION")
            {
                int best = 0;
                if (!HasPlayableAttack(c, 1, out best)) return PotionDecision.Deny(-1000.0, "FLEX: no playable Attack this turn");
                score += best >= 10 ? 75.0 : 45.0;
            }
            if (id == "PRECISION_POTION")
            {
                int best = 0;
                if (!HasPlayableAttack(c, 1, out best)) return PotionDecision.Deny(-1000.0, "PRECISION: no playable Attack this turn");
                score += best >= 10 ? 70.0 : 40.0;
            }
            if (id == "TOUCH_OF_INSANITY")
            {
                if (!HasPlayableExpensiveOrPower(c)) return PotionDecision.Deny(-1000.0, "TOUCH_OF_INSANITY: nothing worth freeing");
                score += 95.0;
            }
            if (id == "LIQUID_MEMORIES")
            {
                if (c.DiscardPileCount <= 0) return PotionDecision.Deny(-1000.0, "LIQUID_MEMORIES: empty discard");
                score += 50.0;
            }
            if (id == "DROPLET_OF_PRECOGNITION")
            {
                if (c.DrawPileCount <= 0) return PotionDecision.Deny(-1000.0, "DROPLET: empty draw pile");
                score += 55.0;
            }
            if (id == "SHACKLING_POTION")
            {
                if (!coopTeamGate)
                {
                    if (c.Incoming <= 0.0 || c.IncomingHits <= 0)
                        return PotionDecision.Deny(-1000.0, "SHACKLING: no enemy attack incoming this turn");
                    if (c.IncomingHits >= 3) score += 135.0;
                    else if (c.IncomingHits <= 1 && conserve) return PotionDecision.Deny(-1000.0, "SHACKLING: save against multi-hit Elite/Boss");
                    else score += 40.0;
                }
                else
                {
                    double effIncoming = Math.Max(c.Incoming, c.TeamIncoming);
                    int effHits = Math.Max(c.IncomingHits, c.TeamIncomingHits);
                    if (effIncoming <= 0.0 || effHits <= 0)
                        return PotionDecision.Deny(-1000.0, "SHACKLING: no enemy attack incoming on team this turn");
                    if (effHits >= 3) score += 135.0;
                    else if (effHits <= 1 && conserve && effIncoming < 20.0)
                        return PotionDecision.Deny(-1000.0, "SHACKLING: save against multi-hit Elite/Boss");
                    else score += 40.0 + Math.Min(65.0, effIncoming * 0.9);
                }
            }
            if (id == "BEETLE_JUICE" || id == "WEAK_POTION" || id == "POTION_OF_BINDING")
            {
                if (!coopTeamGate)
                {
                    if (c.Incoming <= 0.0)
                        return PotionDecision.Deny(-1000.0, id + ": enemy not attacking this turn");
                }
                else
                {
                    double effIncoming = Math.Max(c.Incoming, c.TeamIncoming);
                    if (effIncoming <= 0.0)
                        return PotionDecision.Deny(-1000.0, id + ": no enemy attacking team this turn");
                    if (c.Incoming <= 0.0 && c.TeamIncoming > 0.0)
                        score += Math.Min(60.0, c.TeamIncoming * 0.8);
                }
            }
            bool isSelfOnlyDefense = (e.TargetType == "Self");
            if (id == "GHOST_IN_A_JAR" || id == "BLOCK_POTION" || id == "SHIP_IN_A_BOTTLE")
            {
                if (!coopTeamGate || isSelfOnlyDefense)
                {
                    if (c.Incoming <= 0.0)
                        return PotionDecision.Deny(-1000.0, id + ": enemy not attacking this turn");
                }
                else
                {
                    double effIncoming = Math.Max(c.Incoming, c.TeamIncoming);
                    if (effIncoming <= 0.0)
                        return PotionDecision.Deny(-1000.0, id + ": no enemy attacking team this turn");
                    if (c.Incoming <= 0.0 && c.TeamIncoming > 0.0 && (c.AnyAllyLethal || c.AllyLowHp || c.TargetIsAlly))
                        score += Math.Min(60.0, c.TeamIncoming * 0.8);
                }
            }
            bool speedBossBoosted = false;
            if (id == "SPEED_POTION")
            {
                double effSpeedIncoming = (coopTeamGate && !isSelfOnlyDefense) ? Math.Max(c.Incoming, c.TeamIncoming) : c.Incoming;
                if (effSpeedIncoming <= 0.0)
                    return PotionDecision.Deny(-1000.0, id + ": enemy not attacking this turn");
                if (coopTeamGate && (c.IsBossRoom || c.IsBossOrElite))
                {
                    int playableBlockCount;
                    bool hasBlk = HasPlayableBlockCard(c, out playableBlockCount);
                    if (hasBlk || c.ProjectedHpLoss >= c.Hp || c.ProjectedHpLoss >= 12 || c.AnyAllyLethal)
                    {
                        score += 45.0 + Math.Min(45.0, playableBlockCount * 20.0);
                        speedBossBoosted = true;
                    }
                }
            }
            if (id == "POTION_OF_DOOM")
            {
                if (IsDoomLethal(c.EnemyDoom, c.EnemyHp, c.EnemyBlock, 33)) score += 260.0;
                else score += 20.0;
            }
            if (id == "STAR_POTION")
            {
                bool unlocks = false;
                for (int i = 0; i < c.Hand.Count; i++)
                {
                    PotionHandCard h = c.Hand[i];
                    if (h != null && h.StarCost > c.Stars && h.StarCost <= c.Stars + 3 && h.IsPlayable) unlocks = true;
                }
                score += unlocks ? 105.0 : -35.0;
            }
            if (id == "GLOWWATER_POTION" || id == "SNECKO_OIL")
            {
                if (WinningHand(c)) return PotionDecision.Deny(-1000.0, id + ": never burn a winning hand");
                score += BrickedHand(c) ? 90.0 : -25.0;
            }

            bool bossScaling = id == "BEETLE_JUICE" || id == "MAZALETHS_GIFT" || id == "POWDERED_DEMISE"
                || id == "SOLDIERS_STEW" || id == "STRENGTH_POTION" || id == "DEXTERITY_POTION"
                || id == "FYSH_OIL" || id == "FOCUS_POTION" || id == "POTION_OF_CAPACITY"
                || id == "REGEN_POTION" || id == "RADIANT_TINCTURE" || id == "CLARITY";
            if (bossScaling)
            {
                if (earlyBossTurn) score += 95.0;
                else if (c.IsBossOrElite && c.EnemyHp >= 45) score += 35.0;
                else if (conserve) score -= 65.0;
            }
            if (e.SaveForBossOrElite && conserve && score < 90.0 && !speedBossBoosted) score -= 25.0;

            // Direct damage / block still get the simple positional bonus.
            if (e.Category == PotionCategory.InstantDamage && c.EnemyHp + c.EnemyBlock <= 20) score += 30.0;
            if (e.Category == PotionCategory.InstantBlock && c.Incoming > c.ActorBlock) score += 35.0;

            return PotionDecision.Accept(score, id + " combat evaluation");
        }

        public static PotionDecision EvaluateOutOfCombat(PotionContext c)
        {
            return EvaluateOutOfCombat(c, PotionFullRegistry.GetById(c == null ? "" : c.PotionId));
        }

        private static PotionDecision EvaluateOutOfCombat(PotionContext c, PotionEntry e)
        {
            if (c == null || e == null || e.IsNonPlayable) return PotionDecision.Deny(-1000.0, "invalid potion");
            string id = e.Token;
            if (id == "FRUIT_JUICE") return PotionDecision.Accept(120.0, "FRUIT_JUICE: +5 MaxHP now, free the slot", true);
            if (id == "FOUL_POTION") return PotionDecision.Accept(70.0, "FOUL_POTION: hold for the 100G merchant throw");
            if (id == "AMBERGRIS")
                return c.HpRatio <= 0.35
                    ? PotionDecision.Accept(85.0, "AMBERGRIS: critically low, heal now", true)
                    : PotionDecision.Accept(-45.0, "AMBERGRIS: save for Boss/Elite extra turn");
            if (id == "ENTROPIC_BREW")
                return c.EmptyPotionSlots >= 2
                    ? PotionDecision.Accept(80.0, "ENTROPIC_BREW: 2+ empty slots", true)
                    : PotionDecision.Accept(-40.0, "ENTROPIC_BREW: keep until belt has room");
            if (id == "FAIRY_IN_A_BOTTLE") return PotionDecision.Accept(200.0, "FAIRY: never consume");
            return PotionDecision.Accept(0.0, "no out-of-combat urgency");
        }

        public static PotionDecision EvaluateShop(PotionContext c)
        {
            return EvaluateShop(c, PotionFullRegistry.GetById(c == null ? "" : c.PotionId));
        }

        private static PotionDecision EvaluateShop(PotionContext c, PotionEntry e)
        {
            if (c == null || e == null || e.IsNonPlayable) return PotionDecision.Deny(-1000.0, "invalid potion");
            string id = e.Token;
            if (id == "FOUL_POTION")
                return PotionDecision.Accept(150.0, "FOUL_POTION: throw at Merchant for 100 Gold", true);
            if (id == "FRUIT_JUICE") return PotionDecision.Accept(100.0, "FRUIT_JUICE: drink to free a slot", true);
            double s = e.KeepTier * 0.5;
            if (e.KeepTier <= 30) s -= 20.0;
            return PotionDecision.Accept(s, "shop retention tier=" + e.KeepTier);
        }

        public static PotionDecision EvaluateDiscard(PotionContext c)
        {
            return EvaluateDiscard(c, PotionFullRegistry.GetById(c == null ? "" : c.PotionId));
        }

        private static PotionDecision EvaluateDiscard(PotionContext c, PotionEntry e)
        {
            if (c == null || e == null) return PotionDecision.Deny(-1000.0, "invalid potion");
            if (e.IsNonPlayable || e.Token == "FAIRY_IN_A_BOTTLE") return PotionDecision.Deny(-1000.0, "never discard");
            if (e.KeepTier >= 80) return PotionDecision.Deny(-1000.0, "boss-tier potion: never drop for a common");
            return PotionDecision.Accept(100.0 - e.KeepTier, "discard priority tier=" + e.KeepTier);
        }
    }
}
