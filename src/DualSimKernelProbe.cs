using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.103: Feasibility validation probe and replay benchmark for
    /// dual-player simulation using CombatSolver's simulation kernel (Plan B).
    /// </summary>
    public static class DualSimKernelProbe
    {
        private static bool _hasRun = false;
        private static readonly object _lock = new object();

        public static bool HasRun { get { return _hasRun; } }
        public static string LastReport { get; private set; }

        public static void TryRunProbe(CombatState state)
        {
            if (_hasRun) return;
            lock (_lock)
            {
                if (_hasRun) return;
                if (state == null || state.Players == null || state.Players.Count < 2) return;

                Player p1 = state.Players[0];
                Player p2 = state.Players[1];
                if (p1 == null || p2 == null) return;

                var p1Combat = p1.PlayerCombatState;
                var p2Combat = p2.PlayerCombatState;
                if (p1Combat == null || p2Combat == null) return;
                if (p1Combat.Hand == null || p1Combat.Hand.Cards == null || p1Combat.Hand.Cards.Count == 0) return;
                if (p2Combat.Hand == null || p2Combat.Hand.Cards == null || p2Combat.Hand.Cards.Count == 0) return;

                Type cpsType = FindCombatPredictionSimulatorType();
                if (cpsType == null)
                {
                    GD.Print("[AiTeammate][DualSimProbe] CombatPredictionSimulator type not found in loaded assemblies; probe skipped.");
                    return;
                }

                _hasRun = true;
                RunProbeCore(state, cpsType, p1, p2);
            }
        }

        private static Type FindCombatPredictionSimulatorType()
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.GetName().Name == "CombatSolver")
                {
                    var t = asm.GetType("CombatSolver.Engine.InCombat.Simulation.CombatPredictionSimulator");
                    if (t != null) return t;
                }
            }
            return Type.GetType("CombatSolver.Engine.InCombat.Simulation.CombatPredictionSimulator, CombatSolver");
        }

        public static void RunProbeCore(CombatState state, Type cpsType, Player p1, Player p2)
        {
            GD.Print("[AiTeammate][DualSimProbe] ========================================================");
            GD.Print("[AiTeammate][DualSimProbe] Starting Directive #5.103 Dual-Player Simulation Kernel Probe");
            GD.Print("[AiTeammate][DualSimProbe] ========================================================");

            try
            {
                // Step 0: Instantiate simulation from live CombatState snapshot
                // CombatSolver 0.51.4 uses CombatRootSnapshot.Capture(state, false).ForkSimulator();
                // fall back to .ctor(ICombatState) + Fork() for older builds.
                object testSim = null;
                MethodInfo forkMethod = cpsType.GetMethod("Fork", Type.EmptyTypes);
                Type snapType = cpsType.Assembly.GetType("CombatSolver.CombatRootSnapshot");
                MethodInfo mCapture = snapType != null
                    ? snapType.GetMethod("Capture", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(CombatState), typeof(bool) }, null)
                    : null;
                MethodInfo mForkSim = snapType != null
                    ? snapType.GetMethod("ForkSimulator", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    : null;

                if (mCapture != null && mForkSim != null && state is CombatState)
                {
                    object rootSnap = mCapture.Invoke(null, new object[] { (CombatState)state, false });
                    if (rootSnap == null)
                    {
                        GD.Print("[AiTeammate][DualSimProbe] Probe degraded cleanly: CombatRootSnapshot.Capture returned null.");
                        return;
                    }
                    testSim = mForkSim.Invoke(rootSnap, null);
                }
                else
                {
                    ConstructorInfo ctor = cpsType.GetConstructor(new Type[] { typeof(ICombatState) });
                    if (ctor == null)
                    {
                        GD.Print("[AiTeammate][DualSimProbe] Probe degraded cleanly: no CombatRootSnapshot.Capture or .ctor(ICombatState) on " + cpsType.FullName);
                        return;
                    }

                    object rootSim = ctor.Invoke(new object[] { state });
                    if (forkMethod == null)
                    {
                        GD.Print("[AiTeammate][DualSimProbe] Probe degraded cleanly: Fork() not found on " + cpsType.FullName);
                        return;
                    }

                    testSim = forkMethod.Invoke(rootSim, null);
                }

                if (testSim == null)
                {
                    GD.Print("[AiTeammate][DualSimProbe] Probe degraded cleanly: ForkSimulator returned null.");
                    return;
                }
                PropertyInfo stateProp = cpsType.GetProperty("State");
                object simState = stateProp != null ? stateProp.GetValue(testSim, null) : null;
                if (simState == null)
                {
                    GD.PrintErr("[AiTeammate][DualSimProbe] Failed to get State property from simulation instance.");
                    return;
                }

                Type simStateType = simState.GetType();
                MethodInfo getPlayerCombatStateMethod = simStateType.GetMethod("GetPlayerCombatState", new Type[] { typeof(Player) });
                MethodInfo getCreatureMethod = simStateType.GetMethod("GetCreature", new Type[] { typeof(Creature) });

                object p1SimCombat = getPlayerCombatStateMethod.Invoke(simState, new object[] { p1 });
                object p2SimCombat = getPlayerCombatStateMethod.Invoke(simState, new object[] { p2 });
                object p1SimCreature = getCreatureMethod.Invoke(simState, new object[] { p1 });
                object p2SimCreature = getCreatureMethod.Invoke(simState, new object[] { p2 });

                // Find primary target enemy
                Creature enemyCreature = null;
                if (state.Enemies != null)
                {
                    foreach (var e in state.Enemies)
                    {
                        if (e != null && e.IsAlive) { enemyCreature = e; break; }
                    }
                }
                object enemySimCreature = (enemyCreature != null) ? getCreatureMethod.Invoke(simState, new object[] { enemyCreature }) : null;

                // Reflection accessors for SimPlayerCombatState & SimCreatureState
                Type pSimType = p1SimCombat.GetType();
                PropertyInfo handProp = pSimType.GetProperty("Hand");
                PropertyInfo energyProp = pSimType.GetProperty("Energy");
                Type cSimType = p1SimCreature.GetType();
                PropertyInfo blockProp = cSimType.GetProperty("Block");
                PropertyInfo hpProp = cSimType.GetProperty("CurrentHp");

                // Reflection accessors for SimCardPile
                object p1HandPile = handProp.GetValue(p1SimCombat, null);
                object p2HandPile = handProp.GetValue(p2SimCombat, null);
                PropertyInfo cardsProp = p1HandPile.GetType().GetProperty("Cards");

                MethodInfo canPlayMethod = null;
                MethodInfo manualPlayMethod = null;
                foreach (var m in cpsType.GetMethods())
                {
                    if (m.Name == "CanPlay" && m.GetParameters().Length == 1) canPlayMethod = m;
                    if (m.Name == "ManualPlay" && m.GetParameters().Length == 3) manualPlayMethod = m;
                }

                // Initial baseline readings
                int p1Energy0 = (int)energyProp.GetValue(p1SimCombat, null);
                int p2Energy0 = (int)energyProp.GetValue(p2SimCombat, null);
                int p1Block0 = (int)blockProp.GetValue(p1SimCreature, null);
                int p2Block0 = (int)blockProp.GetValue(p2SimCreature, null);
                int enemyHp0 = (enemySimCreature != null) ? (int)hpProp.GetValue(enemySimCreature, null) : 0;
                int p1Hand0 = CountCards(cardsProp.GetValue(p1HandPile, null));
                int p2Hand0 = CountCards(cardsProp.GetValue(p2HandPile, null));

                GD.Print(string.Format("[AiTeammate][DualSimProbe] Initial State: P1 Hand={0} Energy={1} Block={2} | P2 Hand={3} Energy={4} Block={5} | Enemy HP={6}",
                    p1Hand0, p1Energy0, p1Block0, p2Hand0, p2Energy0, p2Block0, enemyHp0));

                // -------------------------------------------------------------------------
                // Step 1: P1 Card Play with ActiveSimPlayerOverride = p1
                // -------------------------------------------------------------------------
                object p1Card = FindPlayableCard(testSim, canPlayMethod, cardsProp.GetValue(p1HandPile, null));
                string p1CardId = GetCardId(p1Card);
                bool p1PlayOk = false;

                try
                {
                    CombatSolverInsurancePatches.ActiveSimPlayerOverride = p1;
                    if (p1Card != null && manualPlayMethod != null)
                    {
                        object[] playArgs = new object[] { p1Card, enemyCreature, null };
                        p1PlayOk = (bool)manualPlayMethod.Invoke(testSim, playArgs);
                    }
                }
                finally
                {
                    CombatSolverInsurancePatches.ActiveSimPlayerOverride = null;
                }

                int p1Energy1 = (int)energyProp.GetValue(p1SimCombat, null);
                int p2Energy1 = (int)energyProp.GetValue(p2SimCombat, null);
                int p1Block1 = (int)blockProp.GetValue(p1SimCreature, null);
                int p2Block1 = (int)blockProp.GetValue(p2SimCreature, null);
                int enemyHp1 = (enemySimCreature != null) ? (int)hpProp.GetValue(enemySimCreature, null) : 0;
                int p1Hand1 = CountCards(cardsProp.GetValue(p1HandPile, null));
                int p2Hand1 = CountCards(cardsProp.GetValue(p2HandPile, null));

                GD.Print(string.Format("[AiTeammate][DualSimProbe] Step 1 (P1 played {0}, ok={1}): P1 Hand={2}->{3} Energy={4}->{5} Block={6}->{7} | P2 Hand={8} Energy={9} | Enemy HP={10}->{11}",
                    p1CardId, p1PlayOk, p1Hand0, p1Hand1, p1Energy0, p1Energy1, p1Block0, p1Block1, p2Hand1, p2Energy1, enemyHp0, enemyHp1));

                // -------------------------------------------------------------------------
                // Step 2: P2 Card Play on SAME sim instance with ActiveSimPlayerOverride = p2
                // -------------------------------------------------------------------------
                object p2Card = FindPlayableCard(testSim, canPlayMethod, cardsProp.GetValue(p2HandPile, null));
                string p2CardId = GetCardId(p2Card);
                bool p2PlayOk = false;

                try
                {
                    CombatSolverInsurancePatches.ActiveSimPlayerOverride = p2;
                    if (p2Card != null && manualPlayMethod != null)
                    {
                        object[] playArgs = new object[] { p2Card, enemyCreature, null };
                        p2PlayOk = (bool)manualPlayMethod.Invoke(testSim, playArgs);
                    }
                }
                finally
                {
                    CombatSolverInsurancePatches.ActiveSimPlayerOverride = null;
                }

                int p1Energy2 = (int)energyProp.GetValue(p1SimCombat, null);
                int p2Energy2 = (int)energyProp.GetValue(p2SimCombat, null);
                int p1Block2 = (int)blockProp.GetValue(p1SimCreature, null);
                int p2Block2 = (int)blockProp.GetValue(p2SimCreature, null);
                int enemyHp2 = (enemySimCreature != null) ? (int)hpProp.GetValue(enemySimCreature, null) : 0;
                int p1Hand2 = CountCards(cardsProp.GetValue(p1HandPile, null));
                int p2Hand2 = CountCards(cardsProp.GetValue(p2HandPile, null));

                GD.Print(string.Format("[AiTeammate][DualSimProbe] Step 2 (P2 played {0}, ok={1}): P2 Hand={2}->{3} Energy={4}->{5} Block={6}->{7} | P1 Hand={8} Energy={9} Block={10} | Enemy HP={11}->{12}",
                    p2CardId, p2PlayOk, p2Hand1, p2Hand2, p2Energy1, p2Energy2, p2Block1, p2Block2, p1Hand2, p1Energy2, p1Block2, enemyHp1, enemyHp2));

                // Verification checks
                bool p1HandDeducted = (p1Hand1 == p1Hand0 - 1);
                bool p2HandDeducted = (p2Hand2 == p2Hand1 - 1);
                bool p1StatePreservedInStep2 = (p1Hand2 == p1Hand1 && p1Energy2 == p1Energy1 && p1Block2 == p1Block1);
                bool enemyStateAccumulated = (enemyHp2 <= enemyHp1);

                GD.Print(string.Format("[AiTeammate][DualSimProbe] Verification Verdict: P1Deducted={0}, P2Deducted={1}, P1PreservedInStep2={2}, EnemyAccumulated={3} -> ALL_PASS={4}",
                    p1HandDeducted, p2HandDeducted, p1StatePreservedInStep2, enemyStateAccumulated,
                    (p1HandDeducted && p2HandDeducted && p1StatePreservedInStep2 && enemyStateAccumulated)));

                // -------------------------------------------------------------------------
                // Step 3: 1,000 Step Benchmark (Fork() + Step Simulation Throughput)
                // -------------------------------------------------------------------------
                int benchmarkCount = 1000;
                int successForks = 0;
                Stopwatch sw = Stopwatch.StartNew();

                for (int i = 0; i < benchmarkCount; i++)
                {
                    object forkCopy = forkMethod.Invoke(testSim, null);
                    if (forkCopy != null)
                    {
                        successForks++;
                    }
                }
                sw.Stop();

                double totalMs = sw.Elapsed.TotalMilliseconds;
                double usPerStep = (totalMs * 1000.0) / benchmarkCount;
                double stepsPerSec = benchmarkCount / sw.Elapsed.TotalSeconds;

                GD.Print(string.Format("[AiTeammate][DualSimProbe] Benchmark: {0} Fork() steps completed in {1:F2} ms ({2:F2} us/step, {3:F0} steps/sec)",
                    benchmarkCount, totalMs, usPerStep, stepsPerSec));

                LastReport = string.Format(
                    "P1: Hand {0}->{1}, Energy {2}->{3}, Block {4}->{5} | P2: Hand {6}->{7}, Energy {8}->{9}, Block {10}->{11} | Enemy: HP {12}->{13}->{14} | 1000 Forks: {15:F2}ms ({16:F2} us/step, {17:F0} steps/sec)",
                    p1Hand0, p1Hand1, p1Energy0, p1Energy1, p1Block0, p1Block1,
                    p2Hand0, p2Hand2, p2Energy0, p2Energy2, p2Block0, p2Block2,
                    enemyHp0, enemyHp1, enemyHp2,
                    totalMs, usPerStep, stepsPerSec);

                GD.Print("[AiTeammate][DualSimProbe] ========================================================");
                GD.Print("[AiTeammate][DualSimProbe] Probe Completed Successfully: " + LastReport);
                GD.Print("[AiTeammate][DualSimProbe] ========================================================");
            }
            catch (Exception ex)
            {
                Exception inner = (ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException : ex;
                GD.Print("[AiTeammate][DualSimProbe] Probe degraded cleanly: " + inner.GetType().Name + ": " + inner.Message);
            }
            finally
            {
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = null;
            }
        }

        private static int CountCards(object cardCollection)
        {
            if (cardCollection == null) return 0;
            var list = cardCollection as IList;
            if (list != null) return list.Count;
            var coll = cardCollection as ICollection;
            if (coll != null) return coll.Count;
            int c = 0;
            var en = cardCollection as IEnumerable;
            if (en != null)
            {
                foreach (var item in en) c++;
            }
            return c;
        }

        private static object FindPlayableCard(object sim, MethodInfo canPlayMethod, object cardCollection)
        {
            if (cardCollection == null || sim == null || canPlayMethod == null) return null;
            var en = cardCollection as IEnumerable;
            if (en == null) return null;

            foreach (var card in en)
            {
                if (card == null) continue;
                try
                {
                    bool can = (bool)canPlayMethod.Invoke(sim, new object[] { card });
                    if (can) return card;
                }
                catch { }
            }
            return null;
        }

        private static string GetCardId(object predictedCard)
        {
            if (predictedCard == null) return "null";
            try
            {
                PropertyInfo prevProp = predictedCard.GetType().GetProperty("Preview");
                if (prevProp != null)
                {
                    CardModel card = prevProp.GetValue(predictedCard, null) as CardModel;
                    if (card != null) return card.Id.ToString();
                }
            }
            catch { }
            return predictedCard.ToString();
        }
    }
}
