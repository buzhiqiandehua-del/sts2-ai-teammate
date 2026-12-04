using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using AiTeammate;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Afflictions;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

public static class Test5157Unit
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
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64",
                @"F:\SteamLibrary\steamapps\common\Slay the Spire 2\mods\AiTeammate"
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

    static Creature MakeCreature(int hp, int maxHp, int block, CombatSide side, string monsterEntry)
    {
        var c = (Creature)FormatterServices.GetUninitializedObject(typeof(Creature));
        SetFieldOrProp(c, "_currentHp", hp);
        SetFieldOrProp(c, "_maxHp", maxHp);
        SetFieldOrProp(c, "_block", block);
        SetFieldOrProp(c, "_powers", new List<PowerModel>());
        SetFieldOrProp(c, "<Side>k__BackingField", side);
        SetFieldOrProp(c, "_side", side);
        if (!string.IsNullOrEmpty(monsterEntry))
        {
            Type mType = null;
            foreach (var t in typeof(MonsterModel).Assembly.GetTypes())
            {
                if (t.IsClass && !t.IsAbstract && typeof(MonsterModel).IsAssignableFrom(t)) { mType = t; break; }
            }
            var monster = (MonsterModel)FormatterServices.GetUninitializedObject(mType);
            SetFieldOrProp(monster, "<Id>k__BackingField", new ModelId("MONSTER", monsterEntry));
            SetFieldOrProp(c, "<Monster>k__BackingField", monster);
        }
        return c;
    }

    static void SetAttackIntent(Creature enemy, int singleDmg)
    {
        var monster = enemy.Monster;
        if (monster == null)
        {
            Type mType = null;
            foreach (var t in typeof(MonsterModel).Assembly.GetTypes())
            {
                if (t.IsClass && !t.IsAbstract && typeof(MonsterModel).IsAssignableFrom(t)) { mType = t; break; }
            }
            monster = (MonsterModel)FormatterServices.GetUninitializedObject(mType);
            SetFieldOrProp(enemy, "<Monster>k__BackingField", monster);
        }
        var intent = (AbstractIntent)new SingleAttackIntent(singleDmg);
        var intents = new List<AbstractIntent> { intent };
        var moveState = (MoveState)FormatterServices.GetUninitializedObject(typeof(MoveState));
        SetFieldOrProp(moveState, "<Intents>k__BackingField", intents);
        SetFieldOrProp(monster, "<NextMove>k__BackingField", moveState);
    }

    static T MakePower<T>(int amount, Creature applier) where T : PowerModel
    {
        var pw = (T)FormatterServices.GetUninitializedObject(typeof(T));
        SetFieldOrProp(pw, "<Id>k__BackingField", new ModelId("POWER", typeof(T).Name.ToUpperInvariant()));
        SetFieldOrProp(pw, "_amount", amount);
        SetFieldOrProp(pw, "<Amount>k__BackingField", amount);
        if (applier != null) SetFieldOrProp(pw, "<Applier>k__BackingField", applier);
        return pw;
    }

    static void AddPower(Creature c, PowerModel pw)
    {
        var list = c.Powers as IList<PowerModel>;
        if (list == null)
        {
            list = new List<PowerModel>();
            SetFieldOrProp(c, "_powers", list);
        }
        list.Add(pw);
    }

    static CardModel MakeCard(Type cardType, string entry, CardType ct, TargetType tt, int cost, CardTag[] tags, Creature owner)
    {
        var card = (CardModel)FormatterServices.GetUninitializedObject(cardType);
        SetFieldOrProp(card, "<Id>k__BackingField", new ModelId("CARD", entry));
        SetFieldOrProp(card, "<Type>k__BackingField", ct);
        SetFieldOrProp(card, "_type", ct);
        SetFieldOrProp(card, "<TargetType>k__BackingField", tt);
        SetFieldOrProp(card, "_targetType", tt);
        SetFieldOrProp(card, "<Owner>k__BackingField", owner != null ? owner.Player : null);
        var dyn = new DynamicVarSet(new DynamicVar[] { new DamageVar(6m, MegaCrit.Sts2.Core.ValueProps.ValueProp.Move), new BlockVar(5m, MegaCrit.Sts2.Core.ValueProps.ValueProp.Move) });
        SetFieldOrProp(card, "_dynamicVars", dyn);
        SetFieldOrProp(card, "<DynamicVars>k__BackingField", dyn);
        var energyCost = (CardEnergyCost)FormatterServices.GetUninitializedObject(typeof(CardEnergyCost));
        SetFieldOrProp(energyCost, "_base", cost);
        SetFieldOrProp(card, "_energyCost", energyCost);
        if (tags != null && tags.Length > 0)
        {
            var hs = new HashSet<CardTag>();
            for (int i = 0; i < tags.Length; i++) hs.Add(tags[i]);
            SetFieldOrProp(card, "<Tags>k__BackingField", hs);
            SetFieldOrProp(card, "_tags", hs);
        }
        return card;
    }

    static Player MakePlayer(ulong netId, int energy, List<CardModel> handCards)
    {
        var c = MakeCreature(50, 70, 0, CombatSide.Player, null);
        var p = (Player)FormatterServices.GetUninitializedObject(typeof(Player));
        SetFieldOrProp(p, "<NetId>k__BackingField", netId);
        SetFieldOrProp(p, "<Creature>k__BackingField", c);
        SetFieldOrProp(c, "<Player>k__BackingField", p);
        var pcs = (PlayerCombatState)FormatterServices.GetUninitializedObject(typeof(PlayerCombatState));
        SetFieldOrProp(pcs, "_energy", energy);
        SetFieldOrProp(pcs, "<Energy>k__BackingField", energy);
        var hand = (CardPile)FormatterServices.GetUninitializedObject(typeof(CardPile));
        SetFieldOrProp(hand, "_cards", handCards ?? new List<CardModel>());
        SetFieldOrProp(hand, "<Cards>k__BackingField", handCards ?? new List<CardModel>());
        SetFieldOrProp(pcs, "<Hand>k__BackingField", hand);
        SetFieldOrProp(pcs, "_hand", hand);
        SetFieldOrProp(p, "<PlayerCombatState>k__BackingField", pcs);
        return p;
    }

    static CombatState MakeCombatState(List<Player> players, List<Creature> enemies, int roundNumber)
    {
        var cs = (CombatState)FormatterServices.GetUninitializedObject(typeof(CombatState));
        SetFieldOrProp(cs, "_players", players);
        SetFieldOrProp(cs, "<Players>k__BackingField", players);
        var allies = new List<Creature>();
        for (int i = 0; i < players.Count; i++) if (players[i] != null && players[i].Creature != null) allies.Add(players[i].Creature);
        SetFieldOrProp(cs, "_allies", allies);
        SetFieldOrProp(cs, "<Allies>k__BackingField", allies);
        SetFieldOrProp(cs, "_enemies", enemies);
        SetFieldOrProp(cs, "<Enemies>k__BackingField", enemies);
        SetFieldOrProp(cs, "<RoundNumber>k__BackingField", roundNumber);
        SetFieldOrProp(cs, "_roundNumber", roundNumber);
        return cs;
    }

    static int RunTests()
    {
        // Default pause mode constraint
        Assert(!FlowCoordinator.CombatReviewPauseEnabled, "Default CombatReviewPauseEnabled is false");

        NativeTacticalRlEngine.TestPlayableOverride = delegate(CardModel c) { return true; };

        // ------------------------------------------------------------------
        // Task 1.1: BuildCombatReviewKey stability when enemy dies/spawns
        // ------------------------------------------------------------------
        var e1 = MakeCreature(30, 30, 0, CombatSide.Enemy, "NIBBIT");
        var e2 = MakeCreature(40, 40, 0, CombatSide.Enemy, "FUZZY_WURM_CRAWLER");
        SetAttackIntent(e1, 8);
        SetAttackIntent(e2, 6);
        var p1 = MakePlayer(1UL, 3, new List<CardModel>());
        var p2 = MakePlayer(2UL, 3, new List<CardModel>());
        var strike1 = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, 1, new CardTag[] { CardTag.Strike }, p1.Creature);
        var defend1 = MakeCard(typeof(DefendIronclad), "DEFEND_IRONCLAD", CardType.Skill, TargetType.Self, 1, new CardTag[] { CardTag.Defend }, p1.Creature);
        var strike2 = MakeCard(typeof(StrikeSilent), "STRIKE_SILENT", CardType.Attack, TargetType.AnyEnemy, 1, new CardTag[] { CardTag.Strike }, p2.Creature);
        ((IList<CardModel>)p1.PlayerCombatState.Hand.Cards).Add(strike1);
        ((IList<CardModel>)p1.PlayerCombatState.Hand.Cards).Add(defend1);
        ((IList<CardModel>)p2.PlayerCombatState.Hand.Cards).Add(strike2);

        var cs = MakeCombatState(new List<Player> { p1, p2 }, new List<Creature> { e1, e2 }, 1);
        string keyBefore = FlowCoordinator.BuildCombatReviewKey(cs);
        ((IList<Creature>)cs.Enemies).RemoveAt(1);
        string keyAfterKill = FlowCoordinator.BuildCombatReviewKey(cs);
        ((IList<Creature>)cs.Enemies).Add(e2);
        Assert(!string.IsNullOrEmpty(keyBefore) && keyBefore == keyAfterKill, "BuildCombatReviewKey remains stable after enemy dies/spawns");

        FlowCoordinator.ResetCombatReviewState();
        FlowCoordinator.CurrentReviewMode = FlowCoordinator.CombatReviewMode.EveryRound;
        FlowCoordinator.ApproveEntireCombatReview(cs, "unit-test");
        ((IList<Creature>)cs.Enemies).RemoveAt(0);
        bool stillPausedAfterKill = FlowCoordinator.CheckCombatReviewPause(cs);
        ((IList<Creature>)cs.Enemies).Insert(0, e1);
        Assert(!stillPausedAfterKill, "ApproveEntireCombatReview stays approved even after killing an enemy");
        FlowCoordinator.CurrentReviewMode = FlowCoordinator.CombatReviewMode.Off;
        FlowCoordinator.ResetCombatReviewState();

        // ------------------------------------------------------------------
        // Task 1.2: Non-PlayPhase live auto-refresh & SnapshotVersion diff
        // ------------------------------------------------------------------
        NativeTacticalRlEngine.ResetForNewBattle();
        AiTeammateUiToggleOverlay.TryComputeLiveTreeSnapshotsForState(cs, true);
        var snapPlay = AiTeammateUiToggleOverlay.GetIsolatedActorSnapshot("P2");
        long vPlay = NativeTacticalRlEngine.SnapshotVersion;
        Assert(snapPlay != null && snapPlay.PhaseStatus == "出牌中", "PlayPhase captures P2 snapshot with PhaseStatus=出牌中");

        // Repeating SyncSnapshotLiveMetrics with unchanged board does NOT inflate SnapshotVersion
        NativeTacticalRlEngine.SyncSnapshotLiveMetrics(snapPlay, cs, p2, "出牌中");
        long vUnchanged = NativeTacticalRlEngine.SnapshotVersion;
        Assert(vUnchanged == vPlay, "SyncSnapshotLiveMetrics does not bump SnapshotVersion when unchanged");

        // Changing enemy HP during non-PlayPhase updates metrics & increments SnapshotVersion
        SetFieldOrProp(e1, "_currentHp", 12);
        AiTeammateUiToggleOverlay.TryComputeLiveTreeSnapshotsForState(cs, false);
        long vAnim = NativeTacticalRlEngine.SnapshotVersion;
        var snapAnim = AiTeammateUiToggleOverlay.GetIsolatedActorSnapshot("P2");
        Assert(vAnim > vUnchanged && snapAnim != null && snapAnim.PhaseStatus == "结算/敌人回合" && snapAnim.EnemySummaryText.Contains("12/30"),
            "Non-PlayPhase keeps updating live HP and PhaseStatus");

        // ------------------------------------------------------------------
        // Task 1.3: Cross-round advance clears stale steps & hides stale R1 routes
        // ------------------------------------------------------------------
        NativeTacticalRlEngine.MarkStepExecuted("P2");
        SetFieldOrProp(cs, "<RoundNumber>k__BackingField", 2);
        SetFieldOrProp(cs, "_roundNumber", 2);
        ((IList<CardModel>)p2.PlayerCombatState.Hand.Cards).Clear();
        AiTeammateUiToggleOverlay.TryComputeLiveTreeSnapshotsForState(cs, true);
        int execAfterRound = NativeTacticalRlEngine.ExecutedStepsThisTurnByPlayer.ContainsKey("P2")
            ? NativeTacticalRlEngine.ExecutedStepsThisTurnByPlayer["P2"] : 0;
        var snapR2Wait = AiTeammateUiToggleOverlay.GetIsolatedActorSnapshot("P2");
        Assert(execAfterRound == 0, "EnsureRoundTracked resets ExecutedStepsThisTurnByPlayer on RoundNumber advance");
        Assert(snapR2Wait != null && snapR2Wait.RoundNumber == 2 && snapR2Wait.TopLines.Count == 0 && snapR2Wait.PhaseStatus.Contains("抽牌准备中"),
            "GetIsolatedActorSnapshot does not show stale R1 routes during R2 pre-draw");

        // Restore R2 hand card so AUTO actor & battle-end cleanup can be tested
        ((IList<CardModel>)p2.PlayerCombatState.Hand.Cards).Add(strike2);
        AiTeammateUiToggleOverlay.TryComputeLiveTreeSnapshotsForState(cs, true);
        var miAuto = typeof(AiTeammateUiToggleOverlay).GetMethod("ResolveAutoActorTag", BindingFlags.Static | BindingFlags.NonPublic);
        string auto1 = miAuto != null ? (string)miAuto.Invoke(null, null) : "";
        SetFieldOrProp(p1.Creature, "_currentHp", 0);
        string auto2 = miAuto != null ? (string)miAuto.Invoke(null, null) : "";
        Assert(auto1 == "P1" && auto2 == "P2", "AUTO actor mode follows alive/active P1 -> P2 dynamically");

        SetFieldOrProp(e1, "_currentHp", 0);
        SetFieldOrProp(e2, "_currentHp", 0);
        AiTeammateUiToggleOverlay.TryComputeLiveTreeSnapshotsForState(cs, false);
        Assert(NativeTacticalRlEngine.LatestSnapshotByPlayer.Count > 0,
            "Combat end preserves search tree snapshots when no alive enemies remain (#5.161)");

        // ------------------------------------------------------------------
        // Task 2.1: ALL 114 previously unreferenced PowerModels covered!
        // ------------------------------------------------------------------
        string[] all114 = new string[]
        {
            "AdaptablePower", "AnticipatePower", "AutomationPower", "BackAttackLeftPower", "BackAttackRightPower",
            "BattlewornDummyTimeLimitPower", "BiasedCognitionPower", "BlockNextTurnPower", "CalamityPower", "ChainsOfBindingPower",
            "ChaosPower", "ConquerorPower", "ConsumedPower", "CoolantPower", "CountdownPower",
            "CreativeAiPower", "CuriousPower", "DemisePower", "DemisePlayerPower", "DislikeYouPower",
            "DoorRevivalPower", "DrumOfBattlePower", "EchoFormPower", "EncorePower", "EnergyNextTurnPower",
            "EnragePower", "EnthralledPower", "EntropyPower", "FastenPower", "FeedingFrenzyPower",
            "FeralPower", "FocusPower", "ForgottenRitualPower", "FreeCardPower", "GalvanicPower",
            "GeodePower", "GigantificationPower", "GravityPower", "HailstormPower", "HammerTimePower",
            "HandyHammersPower", "HelloWorldPower", "HellraiserPower", "HeistPower", "HoningPower",
            "HotfixPower", "ImbalancedPower", "ImitationLearningPower", "ImprovementPower", "InterceptPower",
            "JuggernautPower", "KiVersePower", "KnockdownPower", "LeadershipPower", "MachineLearningPower",
            "MakeItSoPower", "MasterPlannerPower", "MayhemPower", "MinionPower", "MonarchPower",
            "NostalgiaPower", "NoEnergyGainPower", "OrbEvokePower", "PaleBlueDotPower", "PanachePower",
            "PersonalHivePower", "PhantomBladesPower", "PossessSpeedPower", "PossessStrengthPower", "PrivateInvestigatorPower",
            "QuietusPower", "RadiancePower", "RampagePower", "ReattachPower", "ReboundPower",
            "ReflectPower", "RetainCardsPower", "RewindPower", "RingOfTheDrakePower", "RollingBoulderPower",
            "SelfFormingClayPower", "SerratedArrowsPower", "ShadowmeldPower", "ShadowStepPower", "ShroudPower",
            "SicEmPower", "SignalBoostPower", "SleightOfFleshPower", "SlumberPower", "SmokestackPower",
            "SoarPower", "SpeedPower", "SporeyPower", "StampedePower", "StockPower",
            "StormPower", "StuckPower", "SubroutinePower", "SummonNextTurnPower", "SwipePower",
            "TaintedPower", "TemporaryDexterityPower", "TemporaryFocusPower", "TemporaryStrengthPower", "TenderPower",
            "TheBombPower", "TheGambitPower", "ToricToughnessPower", "TrashToTreasurePower", "TyrannyPower",
            "VitalSparkPower", "WeakNextTurnPower", "WitheringPresencePower", "ConductorsBatonPower"
        };
        int missing = 0;
        var missingNames = new List<string>();
        foreach (string pn in all114)
        {
            LearnedValueStore.PowerSemanticEntry entry;
            if (!LearnedValueStore.PowerSemanticsRegistry.TryGetValue(pn, out entry))
            {
                missing++;
                missingNames.Add(pn);
            }
        }
        if (missing > 0) Console.WriteLine("Missing powers: " + string.Join(", ", missingNames.ToArray()));
        Assert(missing == 0, "All 114 PowerModel classes are registered in PowerSemanticsRegistry");

        // Also check against sts2.dll PowerModel subclasses dynamically
        int totalSts2Powers = 0;
        foreach (var t in typeof(PowerModel).Assembly.GetTypes())
        {
            if (t.IsClass && !t.IsAbstract && typeof(PowerModel).IsAssignableFrom(t)) totalSts2Powers++;
        }
        Assert(totalSts2Powers >= 200, "Enumerated all concrete PowerModel subclasses in sts2.dll (count=" + totalSts2Powers + ")");

        // ------------------------------------------------------------------
        // Task 2.2: Behavioral math checks on key PowerModels
        // ------------------------------------------------------------------
        var actor = MakeCreature(50, 70, 0, CombatSide.Player, null);
        var tgt = MakeCreature(60, 60, 0, CombatSide.Enemy, "TEST_MONSTER");
        var sim = new LearnedValueStore.SimCombatOverlay { SimEnergy = 3 };

        // 1. NoEnergyGainPower
        AddPower(actor, MakePower<NoEnergyGainPower>(1, null));
        Assert(LearnedValueStore.HasNoEnergyGainRestriction(actor), "NoEnergyGainPower detected on creature");

        // 2. ChainsOfBindingPower + Bound affliction
        AddPower(actor, MakePower<ChainsOfBindingPower>(1, null));
        var boundCard = MakeCard(typeof(StrikeIronclad), "STRIKE_IRONCLAD", CardType.Attack, TargetType.AnyEnemy, 1, null, actor);
        var boundAff = (AfflictionModel)FormatterServices.GetUninitializedObject(typeof(Bound));
        SetFieldOrProp(boundAff, "<Id>k__BackingField", new ModelId("AFFLICTION", "BOUND"));
        SetFieldOrProp(boundCard, "<Affliction>k__BackingField", boundAff);
        SetFieldOrProp(boundCard, "_affliction", boundAff);
        bool canFirst = LearnedValueStore.CanPlayCardUnderPowers(actor, boundCard, sim);
        sim.SimBoundCardPlayed = true;
        bool canSecond = LearnedValueStore.CanPlayCardUnderPowers(actor, boundCard, sim);
        Assert(canFirst && !canSecond, "ChainsOfBindingPower allows first Bound card and blocks second in sim");

        // 3. FastenPower (+Block on Defend tag)
        AddPower(actor, MakePower<FastenPower>(5, null));
        double fastenAdd = LearnedValueStore.EvaluatePowerBlockAdditive(actor, defend1);
        Assert(Math.Abs(fastenAdd - 5.0) < 0.01, "FastenPower adds +Amount Block to CardTag.Defend cards");

        // 4. CuriousPower (-Power cost) & FreeCardPower (0 cost)
        AddPower(actor, MakePower<CuriousPower>(1, null));
        var pwrCard = MakeCard(typeof(Inflame), "INFLAME", CardType.Power, TargetType.Self, 2, null, actor);
        int curiousCost = LearnedValueStore.EvaluatePowerCostAdjustment(actor, pwrCard, 2, sim);
        sim.SimFreeCardStacks = 1;
        int freeCost = LearnedValueStore.EvaluatePowerCostAdjustment(actor, boundCard, 2, sim);
        Assert(curiousCost == 1 && freeCost == 0, "CuriousPower reduces Power cost and FreeCardPower zeroes cost");

        // 5. GigantificationPower (*3) & SoarPower (*0.5) & KnockdownPower (*Amount)
        AddPower(actor, MakePower<GigantificationPower>(1, null));
        AddPower(tgt, MakePower<SoarPower>(1, null));
        double dmgMult = LearnedValueStore.EvaluatePowerDamageMultiplier(actor, tgt, boundCard, new LearnedValueStore.SimCombatOverlay());
        Assert(Math.Abs(dmgMult - 1.5) < 0.05, "GigantificationPower (*3) x SoarPower (*0.5) = 1.5x");

        // 6. TheGambitPower suicidal turn-end check
        var gambitPlayer = MakePlayer(3UL, 0, new List<CardModel>());
        SetFieldOrProp(actor, "<Player>k__BackingField", gambitPlayer);
        SetFieldOrProp(gambitPlayer, "<Creature>k__BackingField", actor);
        AddPower(actor, MakePower<TheGambitPower>(1, null));
        bool suicidal = false;
        double termAdj = LearnedValueStore.EvaluatePowerTurnEndAdjustment(cs, gambitPlayer, 12.0, 4, sim, out suicidal);
        Assert(suicidal && termAdj < -400.0, "TheGambitPower heavily penalizes unblocked incoming attack");

        // 7. ReattachPower death check (blocks kill while another Reattach segment survives)
        var seg1 = MakeCreature(10, 40, 0, CombatSide.Enemy, "DECIMILLIPEDE_SEGMENT");
        var seg2 = MakeCreature(30, 40, 0, CombatSide.Enemy, "DECIMILLIPEDE_SEGMENT");
        AddPower(seg1, MakePower<ReattachPower>(1, null));
        AddPower(seg2, MakePower<ReattachPower>(1, null));
        var csSeg = MakeCombatState(new List<Player> { p1 }, new List<Creature> { seg1, seg2 }, 1);
        bool bdk1, seb1; double eds1;
        LearnedValueStore.EvaluatePowerDeathImpact(csSeg, seg1, new LearnedValueStore.SimCombatOverlay(), out bdk1, out seb1, out eds1);
        var simBothDead = new LearnedValueStore.SimCombatOverlay();
        simBothDead.SimExtraDamage[seg2] = 35;
        bool bdk2, seb2; double eds2;
        LearnedValueStore.EvaluatePowerDeathImpact(csSeg, seg1, simBothDead, out bdk2, out seb2, out eds2);
        Assert(bdk1 && !bdk2, "ReattachPower blocks single-segment death credit but allows full-kill credit");

        // 8. StripBbCode + localized HUD helper safety
        string clean = LearnedValueStore.StripBbCode("[gold]力量[/gold]：伤害+[blue]3[/blue]");
        Assert(clean == "力量：伤害+3", "StripBbCode strips BBCode markup cleanly");

        NativeTacticalRlEngine.TestPlayableOverride = null;
        Console.WriteLine(string.Format("Summary: {0} passed, {1} failed", Passed, Failed));
        return Failed > 0 ? 1 : 0;
    }
}
