using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Enchantments;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game;
using MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

public static class Test5161Unit
{
    static int Passed = 0;
    static int Failed = 0;

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs a)
        {
            string shortName = new AssemblyName(a.Name).Name + ".dll";
            string[] dirs = new string[]
            {
                @"F:\dev\AiTeammate\mod",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
            };
            foreach (string d in dirs)
            {
                string candidate = Path.Combine(d, shortName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            return null;
        };
        return RunTests();
    }

    static void Assert(bool cond, string name)
    {
        if (cond) { Passed++; Console.WriteLine("[PASS] " + name); }
        else { Failed++; Console.WriteLine("[FAIL] " + name); }
    }

    static void SetFieldOrProp(object obj, string name, object val)
    {
        if (obj == null) return;
        Type t = obj.GetType();
        while (t != null)
        {
            var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(obj, val); return; }
            var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (p != null && p.CanWrite) { p.SetValue(obj, val, null); return; }
            t = t.BaseType;
        }
    }

    static void SetCreatureHp(Creature c, int hp, int maxHp)
    {
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
    }

    static void SetCombatStateEnemies(CombatState cs, List<Creature> enemies)
    {
        SetFieldOrProp(cs, "_enemies", enemies);
    }

    static void SetCombatStatePlayers(CombatState cs, List<Player> players)
    {
        var rs = (RunState)FormatterServices.GetUninitializedObject(typeof(RunState));
        SetFieldOrProp(rs, "_players", players);
        SetFieldOrProp(cs, "<RunState>k__BackingField", rs);
        var allies = new List<Creature>();
        if (players != null)
        {
            foreach (var p in players)
            {
                if (p != null && p.Creature != null)
                {
                    SetFieldOrProp(p.Creature, "<Player>k__BackingField", p);
                    allies.Add(p.Creature);
                }
            }
        }
        SetFieldOrProp(cs, "_allies", allies);
    }

    static void SetModelId(object model, string entry)
    {
        Type t = model.GetType();
        while (t != null)
        {
            var f = t.GetField("<Id>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (f != null) { f.SetValue(model, new ModelId("sts2", entry)); return; }
            t = t.BaseType;
        }
    }

    static void SetCardType(CardModel card, CardType type)
    {
        var f = typeof(CardModel).GetField("<Type>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null) f.SetValue(card, type);
    }

    static void SetPlayerCreature(Player player, Creature creature)
    {
        var f = typeof(Player).GetField("<Creature>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (f != null) f.SetValue(player, creature);
        SetFieldOrProp(creature, "<Player>k__BackingField", player);
    }

    static void SetCardEnergyCost(CardModel card, int cost)
    {
        var cf = typeof(CardModel).GetField("<CanonicalEnergyCost>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (cf != null) cf.SetValue(card, cost);
        try
        {
            var prop = typeof(CardModel).GetProperty("EnergyCost");
            if (prop != null)
            {
                var ecObj = FormatterServices.GetUninitializedObject(prop.PropertyType);
                var fCanon = prop.PropertyType.GetField("<Canonical>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fCanon != null) fCanon.SetValue(ecObj, cost);
                prop.SetValue(card, ecObj, null);
            }
        }
        catch { }
    }

    public static int RunTests()
    {
        Console.WriteLine("==================================================");
        Console.WriteLine("=== DIRECTIVE #5.161 ACCEPTANCE UNIT SUITE ===");
        Console.WriteLine("==================================================");

        Test_01_ActChangeTransition();
        Test_02_EnchantedCardRemovalProtection();
        Test_03_PowerLocalizationAndFormatting();
        Test_04_UniversalDotLethalTargeting();
        Test_05_BloodlettingAndWastedEnergy();
        Test_06_HudStateAndPhasePersistence();

        Console.WriteLine("==================================================");
        Console.WriteLine("Directive #5.161 Test Summary: Passed=" + Passed + ", Failed=" + Failed);
        Console.WriteLine("==================================================");
        return Failed == 0 ? 0 : 1;
    }

    static void Test_01_ActChangeTransition()
    {
        Console.WriteLine("\n--- Test 01: Act Change Transition & NetVote Synchronization ---");
        Type voteType = typeof(NetVoteToMoveToNextActAction);
        Assert(voteType != null, "NetVoteToMoveToNextActAction type exists in sts2");

        var voteAction = new NetVoteToMoveToNextActAction { currentActIndex = 1 };
        Assert(voteAction.currentActIndex == 1, "NetVoteToMoveToNextActAction initialized with currentActIndex=1");

        MethodInfo mVote = typeof(LocalLoopbackTestNetHost).GetMethod("TryVoteActChange", BindingFlags.Public | BindingFlags.Instance);
        Assert(mVote != null, "LocalLoopbackTestNetHost.TryVoteActChange method exists");

        MethodInfo mEnsure = typeof(LocalDuoHost).GetMethod("TryEnsureActTransitionVotedByP2", BindingFlags.Public | BindingFlags.Static);
        Assert(mEnsure != null, "LocalDuoHost.TryEnsureActTransitionVotedByP2 method exists");

        bool result = false;
        try
        {
            result = LocalDuoHost.TryEnsureActTransitionVotedByP2();
        }
        catch (Exception ex)
        {
            Console.WriteLine("Exception in TryEnsureActTransitionVotedByP2: " + ex);
        }
        Assert(!result, "TryEnsureActTransitionVotedByP2 returns false safely when no RunManager active");
    }

    static void Test_02_EnchantedCardRemovalProtection()
    {
        Console.WriteLine("\n--- Test 02: Enchanted Card Removal Protection & Tie-Breaker ---");
        var plainStrike = (CardModel)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad));
        SetModelId(plainStrike, "STRIKE_IRONCLAD");
        SetCardType(plainStrike, CardType.Attack);
        SetCardEnergyCost(plainStrike, 1);

        var upgradedStrike = (CardModel)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad));
        SetModelId(upgradedStrike, "STRIKE_IRONCLAD");
        SetCardType(upgradedStrike, CardType.Attack);
        SetCardEnergyCost(upgradedStrike, 1);
        SetFieldOrProp(upgradedStrike, "_currentUpgradeLevel", 1);

        var enchantedStrike = (CardModel)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad));
        SetModelId(enchantedStrike, "STRIKE_IRONCLAD");
        SetCardType(enchantedStrike, CardType.Attack);
        SetCardEnergyCost(enchantedStrike, 1);
        var sharpEnch = (EnchantmentModel)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Enchantments.Sharp));
        SetFieldOrProp(sharpEnch, "<Amount>k__BackingField", 3);
        SetFieldOrProp(sharpEnch, "<Status>k__BackingField", EnchantmentStatus.Normal);
        SetFieldOrProp(enchantedStrike, "<Enchantment>k__BackingField", sharpEnch);

        double enchVal = DeckSynergyEvaluator.ScoreEnchantmentValue(enchantedStrike);
        Assert(enchVal >= 45.0, "ScoreEnchantmentValue for Sharp(+3) is >= 45.0 (got " + enchVal + ")");

        double plainEnchVal = DeckSynergyEvaluator.ScoreEnchantmentValue(plainStrike);
        Assert(plainEnchVal == 0.0, "ScoreEnchantmentValue for Plain Strike is 0.0");

        double draftPlain = DeckSynergyEvaluator.ScoreCardDraft(plainStrike, null, null);
        double draftEnchanted = DeckSynergyEvaluator.ScoreCardDraft(enchantedStrike, null, null);
        Assert(draftEnchanted > draftPlain, "Draft score for Enchanted Strike (" + draftEnchanted + ") > Plain Strike (" + draftPlain + ")");

        var pool = new List<CardModel> { plainStrike, upgradedStrike, enchantedStrike };
        double remScorePlain = DeckSynergyEvaluator.ScoreCardForRemoval(plainStrike, null, null, pool);
        double remScoreUpgraded = DeckSynergyEvaluator.ScoreCardForRemoval(upgradedStrike, null, null, pool);
        double remScoreEnchanted = DeckSynergyEvaluator.ScoreCardForRemoval(enchantedStrike, null, null, pool);

        Console.WriteLine(string.Format("Removal scores: Plain={0:F1}, Upgraded={1:F1}, Enchanted={2:F1}", remScorePlain, remScoreUpgraded, remScoreEnchanted));
        Assert(remScorePlain < remScoreEnchanted, "Plain Strike removal score (" + remScorePlain + ") < Enchanted Strike (" + remScoreEnchanted + ")");
        Assert(remScorePlain < remScoreUpgraded, "Plain unupgraded Strike removal score (" + remScorePlain + ") < Upgraded Strike (" + remScoreUpgraded + ")");
        Assert(remScoreEnchanted - remScorePlain >= 40.0, "Enchanted Strike keep margin is >= 40.0 points over plain Strike");
    }

    static void Test_03_PowerLocalizationAndFormatting()
    {
        Console.WriteLine("\n--- Test 03: Power Localization & HoverTip Formatting Without Exceptions ---");
        var strengthPw = (PowerModel)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Powers.StrengthPower));
        SetModelId(strengthPw, "STRENGTH_POWER");
        SetFieldOrProp(strengthPw, "<Amount>k__BackingField", 3);

        string summary = "";
        bool noException = true;
        try
        {
            summary = LearnedValueStore.GetLocalizedPowerSummary(strengthPw);
        }
        catch (Exception ex)
        {
            noException = false;
            Console.WriteLine("Exception during GetLocalizedPowerSummary: " + ex);
        }
        Assert(noException, "GetLocalizedPowerSummary executed without SmartFormat exception");
        Assert(!string.IsNullOrEmpty(summary), "GetLocalizedPowerSummary returned non-empty summary: " + summary);

        string nullSummary = LearnedValueStore.GetLocalizedPowerSummary(null);
        Assert(nullSummary == "", "GetLocalizedPowerSummary handles null power safely");
    }

    static void Test_04_UniversalDotLethalTargeting()
    {
        Console.WriteLine("\n--- Test 04: Universal Poison & Doom Lethal Targeting ---");
        var enemy = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetCreatureHp(enemy, 15, 50);
        var fIsAlive = typeof(Creature).GetField("<IsAlive>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fIsAlive != null) fIsAlive.SetValue(enemy, true);

        var sim = new LearnedValueStore.SimCombatOverlay();
        bool isLethal1 = LearnedValueStore.IsEnemyLethalByDotNextTurn(enemy, sim);
        Assert(!isLethal1, "Enemy with 15 HP and 0 poison is not lethal by DoT");

        sim.SimPoisonAdded[enemy] = 18;
        int estPoison = LearnedValueStore.EstimatePoisonDamageNextTurn(enemy, sim);
        Assert(estPoison >= 15, "EstimatePoisonDamageNextTurn estimate is >= 15 (got " + estPoison + ")");
        bool isLethal2 = LearnedValueStore.IsEnemyLethalByDotNextTurn(enemy, sim);
        Assert(isLethal2, "Enemy with 18 Poison is correctly flagged as IsEnemyLethalByDotNextTurn");

        var attackCard = (CardModel)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad));
        SetModelId(attackCard, "STRIKE_IRONCLAD");
        SetCardType(attackCard, CardType.Attack);
        SetCardEnergyCost(attackCard, 1);

        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var playerCreature = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetCreatureHp(playerCreature, 50, 80);
        if (fIsAlive != null) fIsAlive.SetValue(playerCreature, true);
        SetPlayerCreature(player, playerCreature);

        var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        SetCombatStateEnemies(cs, new List<Creature> { enemy });
        SetCombatStatePlayers(cs, new List<Player> { player });

        double scoreAttackOnDoomed = LearnedValueStore.ScoreCombatCardPlay(cs, player, attackCard, enemy, sim);
        var simClean = new LearnedValueStore.SimCombatOverlay();
        double scoreAttackOnNormal = LearnedValueStore.ScoreCombatCardPlay(cs, player, attackCard, enemy, simClean);

        Console.WriteLine(string.Format("Attack scores: NormalEnemy={0:F1}, DoomedEnemy={1:F1}", scoreAttackOnNormal, scoreAttackOnDoomed));
        Assert(scoreAttackOnDoomed < scoreAttackOnNormal - 60.0, "Attacking DoT-lethal enemy has >= 60 penalty (do not overkill)");
    }

    static void Test_05_BloodlettingAndWastedEnergy()
    {
        Console.WriteLine("\n--- Test 05: Bloodletting & Wasted Energy Protection ---");
        var bloodletting = (CardModel)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.Bloodletting));
        SetModelId(bloodletting, "BLOODLETTING");
        SetCardType(bloodletting, CardType.Skill);
        SetCardEnergyCost(bloodletting, 0);

        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var playerCreature = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetCreatureHp(playerCreature, 40, 80);
        var fIsAlive = typeof(Creature).GetField("<IsAlive>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fIsAlive != null) fIsAlive.SetValue(playerCreature, true);
        SetPlayerCreature(player, playerCreature);

        var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        SetCombatStateEnemies(cs, new List<Creature>());
        SetCombatStatePlayers(cs, new List<Player> { player });

        // 1. AdvanceSimState records 3 self-HP loss and SimEnergyGainOnlyPlays
        var curSim = new LearnedValueStore.SimCombatOverlay();
        var planAct = new NativePlannedAction { CardModel = bloodletting };
        var nextSim = NativeTacticalRlEngine.AdvanceSimState(cs, player, planAct, curSim);

        Assert(nextSim.SimSelfHpLossFromCards == 3, "AdvanceSimState charged 3 self-HP loss for Bloodletting");
        Assert(nextSim.SimEnergyGainOnlyPlays == 1, "AdvanceSimState tracked SimEnergyGainOnlyPlays = 1 for Bloodletting");

        // 2. ScoreCombatCardPlay penalizes Bloodletting when hand has no energy demand
        double scoreNoNeed = LearnedValueStore.ScoreCombatCardPlay(cs, player, bloodletting, null, curSim);
        Console.WriteLine(string.Format("Bloodletting score without energy need: {0:F1}", scoreNoNeed));
        Assert(scoreNoNeed <= -40.0, "Naked Bloodletting without energy follow-up receives heavy penalty (score <= -40.0)");

        // 3. EvaluateTerminalBeamScore: 0-step node does NOT return -1000.0
        var emptyNode = new NativeTacticalRlEngine.BeamNode
        {
            Steps = new List<NativePlannedAction>(),
            Energy = 3,
            TotalScore = 0.0,
            Sim = new LearnedValueStore.SimCombatOverlay()
        };
        double emptyScore = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, player, 3, emptyNode);
        Console.WriteLine(string.Format("Empty turn (0 steps) score: {0:F1}", emptyScore));
        Assert(emptyScore > -200.0, "Empty turn node evaluates with clean baseline without -1000.0 cliff (got " + emptyScore + ")");

        // 4. Node that played Bloodletting and ended with unspent energy gets penalized
        var wastedBloodlettingNode = new NativeTacticalRlEngine.BeamNode
        {
            Steps = new List<NativePlannedAction> { planAct },
            Energy = 2,
            TotalScore = scoreNoNeed,
            Sim = nextSim
        };
        double wastedScore = NativeTacticalRlEngine.EvaluateTerminalBeamScore(cs, player, 3, wastedBloodlettingNode);
        Console.WriteLine(string.Format("Wasted Bloodletting node terminal score: {0:F1}", wastedScore));
        Assert(wastedScore < emptyScore, "Terminal beam prefers empty turn over wasted suicidal Bloodletting (wasted=" + wastedScore + " < empty=" + emptyScore + ")");
    }

    static void Test_06_HudStateAndPhasePersistence()
    {
        Console.WriteLine("\n--- Test 06: HUD State & Search-Tree Phase Persistence ---");
        var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        var enemy = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetCreatureHp(enemy, 20, 50);
        var fIsAlive = typeof(Creature).GetField("<IsAlive>k__BackingField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (fIsAlive != null) fIsAlive.SetValue(enemy, true);
        SetCombatStateEnemies(cs, new List<Creature> { enemy });

        var player = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        var playerCreature = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetCreatureHp(playerCreature, 60, 75);
        if (fIsAlive != null) fIsAlive.SetValue(playerCreature, true);
        SetPlayerCreature(player, playerCreature);
        SetFieldOrProp(player, "<NetId>k__BackingField", 1UL);

        var pcs = (PlayerCombatState)FormatterServices.GetUninitializedObject(typeof(PlayerCombatState));
        SetFieldOrProp(pcs, "<Energy>k__BackingField", 3);

        var strike = (CardModel)FormatterServices.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad));
        SetModelId(strike, "STRIKE_IRONCLAD");
        SetCardType(strike, CardType.Attack);
        SetCardEnergyCost(strike, 1);

        var hand = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(hand, "_cards", new List<CardModel> { strike });
        SetFieldOrProp(pcs, "<Hand>k__BackingField", hand);
        SetFieldOrProp(player, "<PlayerCombatState>k__BackingField", pcs);

        SetCombatStatePlayers(cs, new List<Player> { player });

        // Simulate PlayPhase tree computation
        AiTeammateUiToggleOverlay.TryComputeLiveTreeSnapshotsForState(cs, true);
        SearchTreeDebugSnapshot snap1;
        bool hasSnap1 = NativeTacticalRlEngine.LatestSnapshotByPlayer.TryGetValue("P1", out snap1);
        Assert(hasSnap1 && snap1 != null, "Search tree snapshot captured for P1 during PlayPhase");

        // Simulate Enemy/Resolution Phase (isPlayPhase=false) -> snapshot MUST NOT be cleared
        AiTeammateUiToggleOverlay.TryComputeLiveTreeSnapshotsForState(cs, false);
        SearchTreeDebugSnapshot snap2;
        bool hasSnap2 = NativeTacticalRlEngine.LatestSnapshotByPlayer.TryGetValue("P1", out snap2);
        Assert(hasSnap2 && snap2 != null, "Search tree snapshot persisted during non-PlayPhase");
        Assert(snap2 != null && snap2.PhaseStatus == "结算/敌人回合", "PhaseStatus updated to 结算/敌人回合 (got " + (snap2 != null ? snap2.PhaseStatus : "null") + ")");

        // Simulate Combat Won (!anyAliveEnemy) -> snapshot MUST NOT be cleared, PhaseStatus = 战斗已结束
        if (fIsAlive != null) fIsAlive.SetValue(enemy, false);
        SetCreatureHp(enemy, 0, 50);
        AiTeammateUiToggleOverlay.TryComputeLiveTreeSnapshotsForState(cs, false);
        SearchTreeDebugSnapshot snap3;
        bool hasSnap3 = NativeTacticalRlEngine.LatestSnapshotByPlayer.TryGetValue("P1", out snap3);
        Assert(hasSnap3 && snap3 != null, "Search tree snapshot preserved when battle won");
        Assert(snap3 != null && snap3.PhaseStatus == "战斗已结束", "PhaseStatus updated to 战斗已结束 (got " + (snap3 != null ? snap3.PhaseStatus : "null") + ")");
    }
}
