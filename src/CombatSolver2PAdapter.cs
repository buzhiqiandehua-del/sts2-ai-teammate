using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.108: Clean-Room runtime helpers for CombatSolver 0.51.4 2P adaptation.
    /// Redirects single-player Count == 1 checks, Single() calls, Players[0], and LocalContext.GetMe
    /// inside CombatSolver to P2 (or ActiveSimPlayerOverride during dual-sim evaluation).
    /// </summary>
    public static class CombatSolver2PHelper
    {
        public static readonly AsyncLocal<bool> InSolverDeployAsync = new AsyncLocal<bool>();

        public static int GetEffectivePlayerCount(IEnumerable<Player> players)
        {
            if (players == null) return 0;
            IReadOnlyCollection<Player> rc = players as IReadOnlyCollection<Player>;
            if (rc != null) return rc.Count >= 1 ? 1 : 0;
            ICollection<Player> c = players as ICollection<Player>;
            if (c != null) return c.Count >= 1 ? 1 : 0;
            using (IEnumerator<Player> e = players.GetEnumerator())
            {
                return e.MoveNext() ? 1 : 0;
            }
        }

        public static Player GetTargetPlayer(IEnumerable<Player> players)
        {
            Player ov = CombatSolverInsurancePatches.ActiveSimPlayerOverride as Player;
            if (ov != null) return ov;
            if (players == null) return null;
            IReadOnlyList<Player> rl = players as IReadOnlyList<Player>;
            if (rl != null) return rl.Count > 0 ? rl[rl.Count - 1] : null;
            Player last = null;
            foreach (Player p in players)
            {
                if (p != null) last = p;
            }
            return last;
        }

        public static Player GetMeForSolver(ICombatState state)
        {
            Player ov = CombatSolverInsurancePatches.ActiveSimPlayerOverride as Player;
            if (ov != null) return ov;
            if (state != null && state.Players != null && state.Players.Count > 0)
            {
                return state.Players[state.Players.Count - 1];
            }
            return LocalContext.GetMe(state);
        }

        public static Player GetMeForSolverCollection(IPlayerCollection col)
        {
            Player ov = CombatSolverInsurancePatches.ActiveSimPlayerOverride as Player;
            if (ov != null) return ov;
            if (col != null && col.Players != null && col.Players.Count > 0)
            {
                return col.Players[col.Players.Count - 1];
            }
            return LocalContext.GetMe(col);
        }

        public static Player GetMeForSolverEnumerable(IEnumerable<Player> players)
        {
            return GetTargetPlayer(players);
        }

        public static Creature GetMeCreatureForSolver(IEnumerable<Creature> creatures)
        {
            Player ov = CombatSolverInsurancePatches.ActiveSimPlayerOverride as Player;
            if (ov != null && ov.Creature != null) return ov.Creature;
            if (creatures != null)
            {
                Creature lastPlayerCreature = null;
                foreach (Creature c in creatures)
                {
                    if (c != null && c.Player != null) lastPlayerCreature = c;
                }
                if (lastPlayerCreature != null) return lastPlayerCreature;
            }
            return LocalContext.GetMe(creatures);
        }

        public static SerializablePlayer GetMeSerializableForSolver(SerializableRun run)
        {
            if (run != null && run.Players != null && run.Players.Count > 0)
            {
                Player ov = CombatSolverInsurancePatches.ActiveSimPlayerOverride as Player;
                if (ov != null)
                {
                    foreach (SerializablePlayer sp in run.Players)
                    {
                        if (sp != null && sp.NetId == ov.NetId) return sp;
                    }
                }
                return run.Players[run.Players.Count - 1];
            }
            return LocalContext.GetMe(run);
        }

        public static int ClampPlayerCountToOne(int rawCount)
        {
            return rawCount > 0 ? 1 : 0;
        }
    }

    public static class CombatSolverHarmony2PAdapter
    {
        private static bool _applied = false;
        private static Assembly _csAsm = null;
        private static readonly object _lock = new object();

        private static readonly MethodInfo MGetEffectivePlayerCount =
            typeof(CombatSolver2PHelper).GetMethod("GetEffectivePlayerCount", BindingFlags.Public | BindingFlags.Static);
        private static readonly MethodInfo MClampPlayerCountToOne =
            typeof(CombatSolver2PHelper).GetMethod("ClampPlayerCountToOne", BindingFlags.Public | BindingFlags.Static);
        private static readonly MethodInfo MGetTargetPlayer =
            typeof(CombatSolver2PHelper).GetMethod("GetTargetPlayer", BindingFlags.Public | BindingFlags.Static);
        private static readonly MethodInfo MGetMeCombatState =
            typeof(CombatSolver2PHelper).GetMethod("GetMeForSolver", BindingFlags.Public | BindingFlags.Static);
        private static readonly MethodInfo MGetMeCollection =
            typeof(CombatSolver2PHelper).GetMethod("GetMeForSolverCollection", BindingFlags.Public | BindingFlags.Static);
        private static readonly MethodInfo MGetMeEnumerable =
            typeof(CombatSolver2PHelper).GetMethod("GetMeForSolverEnumerable", BindingFlags.Public | BindingFlags.Static);
        private static readonly MethodInfo MGetMeCreature =
            typeof(CombatSolver2PHelper).GetMethod("GetMeCreatureForSolver", BindingFlags.Public | BindingFlags.Static);
        private static readonly MethodInfo MGetMeSerializable =
            typeof(CombatSolver2PHelper).GetMethod("GetMeSerializableForSolver", BindingFlags.Public | BindingFlags.Static);

        public static void Apply(Harmony harmony, Assembly csAsm)
        {
            if (harmony == null || csAsm == null) return;
            lock (_lock)
            {
                if (_applied) return;
                _applied = true;
                _csAsm = csAsm;
            }

            try
            {
                // 0. MultiplayerSessionState.get_IsMultiplayerSession (if present in 0.51.4)
                Type mssType = csAsm.GetType("CombatSolver.MultiplayerSessionState");
                if (mssType != null)
                {
                    MethodInfo mIsMp = AccessTools.PropertyGetter(mssType, "IsMultiplayerSession") ?? AccessTools.Method(mssType, "get_IsMultiplayerSession");
                    if (mIsMp != null)
                    {
                        harmony.Patch(mIsMp, new HarmonyMethod(typeof(CombatSolverInsurancePatches), "IsMultiplayerSessionPrefix"), null, null, null);
                        BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] Patched MultiplayerSessionState.get_IsMultiplayerSession");
                    }
                }

                // 1. Transpiler 1: Lift Players.Count == 1, Single<Player>(), and Players[0] across key CombatSolver methods
                HarmonyMethod tCountAndSingle = new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "AdaptPlayerCountAndSingleTranspiler");
                int patchedTargets = 0;

                patchedTargets += PatchNamedMethods(harmony, csAsm, "CombatSolver.SolverController",
                    new string[] { "BeginCombat", "ActivateTurnSetupResult", "MonitorCombatPresence", "CanSolve" }, tCountAndSingle);
                patchedTargets += PatchNamedMethods(harmony, csAsm, "CombatSolver.SolverOverlay",
                    new string[] { "ToggleVisibilityFromShortcut" }, tCountAndSingle);
                patchedTargets += PatchConstructors(harmony, csAsm, "CombatSolver.CombatReplayOutcome", tCountAndSingle);
                patchedTargets += PatchNamedMethods(harmony, csAsm, "CombatSolver.CombatShowcaseCollector",
                    new string[] { "IsEligibleOpening" }, tCountAndSingle);
                patchedTargets += PatchNamedMethods(harmony, csAsm, "CombatSolver.CombatReplayRecording",
                    new string[] { "Start" }, tCountAndSingle);
                patchedTargets += PatchConstructors(harmony, csAsm, "CombatSolver.Engine.InCombat.Simulation.CombatPredictionSimulator", tCountAndSingle);
                patchedTargets += PatchConstructors(harmony, csAsm, "CombatSolver.SimulatedCombatState", tCountAndSingle);
                patchedTargets += PatchNamedMethods(harmony, csAsm, "CombatSolver.SimulatedCombatState",
                    new string[] { "CreatePredictedMonster", "AppendPotionFingerprint", "EvaluateRelicCounters", "RelicsParticipatingInSideTurn" }, tCountAndSingle);
                patchedTargets += PatchNamedMethods(harmony, csAsm, "CombatSolver.Api.PreCombatLiveStateSnapshot",
                    new string[] { "Capture" }, tCountAndSingle);
                patchedTargets += PatchNamedMethods(harmony, csAsm, "CombatSolver.StrategicHpRecoveryBound",
                    new string[] { "ComponentHealingRejection", "CanCertifyDefectPrismHealingEnvironment", "IsNativeIronDecimillipedeEnvironment", "IsNativeRegentDecimillipedeEnvironment" }, tCountAndSingle);
                patchedTargets += PatchNamedMethods(harmony, csAsm, "CombatSolver.CombatBeamSolver",
                    new string[] { "SolveCore" }, tCountAndSingle);
                patchedTargets += PatchNamedMethods(harmony, csAsm, "CombatSolver.Engine.InCombat.Mirrors.Hooks.Block.ModifyBlockMultiplicativeMirrors",
                    new string[] { "HandleMultiplayerScaling" }, tCountAndSingle);
                patchedTargets += PatchNamedMethods(harmony, csAsm, "CombatSolver.MadScienceGrowth",
                    new string[] { "CaptureRemainingCapacity" }, tCountAndSingle);

                // BugReportExporter / ReplayOutcome safety guards so auxiliary telemetry never aborts BeginCombat
                Type bugExpType = csAsm.GetType("CombatSolver.CombatBugReportExporter");
                if (bugExpType != null)
                {
                    HarmonyMethod fin = new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "SuppressAuxiliary2PExceptionFinalizer");
                    foreach (string mn in new string[] { "BeginCombat", "RecordCheckpointCore" })
                    {
                        MethodInfo bm = AccessTools.Method(bugExpType, mn);
                        if (bm != null)
                        {
                            try { harmony.Patch(bm, null, null, null, fin); } catch { }
                        }
                    }
                }

                // Ensure FullAutoEnabled stays enabled after SolverController.BeginCombat in 2P co-op
                Type scType = csAsm.GetType("CombatSolver.SolverController");
                if (scType != null)
                {
                    MethodInfo mBegin = AccessTools.Method(scType, "BeginCombat", new Type[] { typeof(ICombatState) }) ?? AccessTools.Method(scType, "BeginCombat");
                    if (mBegin != null)
                    {
                        try
                        {
                            harmony.Patch(mBegin, null, new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "SolverControllerBeginCombatPostfix"), null, null);
                        }
                        catch { }
                    }
                    MethodInfo mCanSolve = AccessTools.Method(scType, "CanSolve");
                    if (mCanSolve != null)
                    {
                        try
                        {
                            harmony.Patch(mCanSolve, null, new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "CanSolveDiagnosticPostfix"), null, null);
                        }
                        catch { }
                    }
                    MethodInfo mReqSearch = AccessTools.Method(scType, "RequestSearch");
                    if (mReqSearch != null)
                    {
                        try
                        {
                            harmony.Patch(mReqSearch,
                                new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "RequestSearchDiagnosticPrefix"),
                                new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "RequestSearchDiagnosticPostfix"),
                                null,
                                new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "RequestSearchDiagnosticFinalizer"));
                        }
                        catch { }
                    }
                    MethodInfo mComplete = AccessTools.Method(scType, "CompleteSearchCore");
                    if (mComplete != null)
                    {
                        try
                        {
                            harmony.Patch(mComplete,
                                new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "CompleteSearchCoreDiagnosticPrefix"),
                                null, null, null);
                        }
                        catch { }
                    }
                    MethodInfo mCancel = AccessTools.Method(scType, "CancelSearch");
                    if (mCancel != null)
                    {
                        try
                        {
                            harmony.Patch(mCancel,
                                new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "CancelSearchDiagnosticPrefix"),
                                null, null, null);
                        }
                        catch { }
                    }
                    MethodInfo mStale = AccessTools.Method(scType, "RecordSearchResultStale");
                    if (mStale != null)
                    {
                        try
                        {
                            harmony.Patch(mStale,
                                new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "RecordSearchResultStaleDiagnosticPrefix"),
                                null, null, null);
                        }
                        catch { }
                    }
                    MethodInfo mDeploy = AccessTools.Method(scType, "DeployCurrentTurn");
                    if (mDeploy != null)
                    {
                        try
                        {
                            harmony.Patch(mDeploy,
                                new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "DeployCurrentTurnDiagnosticPrefix"),
                                new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "DeployCurrentTurnDiagnosticPostfix"),
                                null,
                                new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "DeployCurrentTurnDiagnosticFinalizer"));
                        }
                        catch { }
                    }
                }

                // 1b. Patch LocalContext.GetMe overloads so async DeployCurrentTurn (whose MoveNext cannot be transpiled) resolves P2
                PatchLocalContextGetMeDuringDeploy(harmony);

                // 2. Transpiler 2: Redirect all LocalContext.GetMe calls inside CombatSolver assembly to P2
                int getMePatched = PatchAllLocalContextGetMeInAssembly(harmony, csAsm);

                BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][2PAdapter] CombatSolver Harmony 2P adaptation complete: version={0} countSingleTargets={1} getMeRedirectedMethods={2}",
                    csAsm.GetName().Version, patchedTargets, getMePatched));
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][2PAdapter] Failed to apply CombatSolver Harmony 2P adapter: " + ex);
            }
        }

        private static int PatchNamedMethods(Harmony harmony, Assembly csAsm, string typeName, string[] methodNames, HarmonyMethod transpiler)
        {
            Type t = csAsm.GetType(typeName);
            if (t == null) return 0;
            int count = 0;
            HashSet<string> wanted = new HashSet<string>(methodNames);
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (!wanted.Contains(m.Name) || m.IsAbstract || m.IsGenericMethodDefinition) continue;
                try
                {
                    harmony.Patch(m, null, null, transpiler, null);
                    count++;
                }
                catch (Exception ex)
                {
                    BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] Skip transpiler on " + typeName + "." + m.Name + ": " + ex.Message);
                }
            }
            return count;
        }

        private static int PatchConstructors(Harmony harmony, Assembly csAsm, string typeName, HarmonyMethod transpiler)
        {
            Type t = csAsm.GetType(typeName);
            if (t == null) return 0;
            int count = 0;
            foreach (ConstructorInfo c in t.GetConstructors(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (c.IsAbstract || c.GetMethodBody() == null) continue;
                try
                {
                    harmony.Patch(c, null, null, transpiler, null);
                    count++;
                }
                catch (Exception ex)
                {
                    BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] Skip ctor transpiler on " + typeName + ": " + ex.Message);
                }
            }
            return count;
        }

        public static Exception SuppressAuxiliary2PExceptionFinalizer(Exception __exception)
        {
            if (__exception != null)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] auxiliary-2p-exception-suppressed: " + __exception.GetType().Name + ": " + __exception.Message);
            }
            return null;
        }

        public static void SolverControllerBeginCombatPostfix()
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                TurnCoordinator.EnsureFullAutoEnabled();
                Assembly csAsm = typeof(CombatSolverHarmony2PAdapter).Assembly;
                // Ensure AutomaticCalculationEnabled is true on CombatSolver.SolverController / SolverSettingsData if available
                try
                {
                    Type sc = _csAsm != null ? _csAsm.GetType("CombatSolver.SolverController") : AccessTools.TypeByName("CombatSolver.SolverController");
                    if (sc != null)
                    {
                        PropertyInfo pAutoCalc = sc.GetProperty("AutomaticCalculationEnabled", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        if (pAutoCalc != null && pAutoCalc.CanWrite) pAutoCalc.SetValue(null, true, null);
                        PropertyInfo pFullAuto = sc.GetProperty("FullAutoEnabled", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        if (pFullAuto != null && pFullAuto.CanWrite) pFullAuto.SetValue(null, true, null);
                        PropertyInfo pShould = sc.GetProperty("ShouldAutomaticallySearchNextTurn", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        object shouldVal = pShould != null ? pShould.GetValue(null, null) : "missing";
                        BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] BeginCombat complete: fullAuto=" + TurnCoordinator.IsFullAutoEnabled() + " shouldAutoSearch=" + shouldVal);
                        return;
                    }
                }
                catch { }
                BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] SolverController.BeginCombat completed; fullAuto=" + TurnCoordinator.IsFullAutoEnabled());
            }
            catch { }
        }

        private static string _lastCanSolveFalseReason = null;
        public static void CanSolveDiagnosticPostfix(bool __result, string __1)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            if (!__result && __1 != _lastCanSolveFalseReason)
            {
                _lastCanSolveFalseReason = __1;
                BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] SolverController.CanSolve=false reason=" + (__1 ?? "null"));
            }
        }

        public static void RequestSearchDiagnosticPrefix(object __0, object __1, object __2)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] SolverController.RequestSearch entered reason=" + (__2 != null ? __2.ToString() : "null"));
        }

        public static void RequestSearchDiagnosticPostfix()
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                Type sc = _csAsm != null ? _csAsm.GetType("CombatSolver.SolverController") : null;
                PropertyInfo pIsSearching = sc != null ? sc.GetProperty("IsSearching", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) : null;
                object isSearching = pIsSearching != null ? pIsSearching.GetValue(null, null) : "missing";
                PropertyInfo pHasSession = sc != null ? sc.GetProperty("HasActiveSearchSessionForTesting", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) : null;
                object hasSession = pHasSession != null ? pHasSession.GetValue(null, null) : "missing";
                PropertyInfo pLastFail = sc != null ? sc.GetProperty("LastSearchFailureForTesting", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) : null;
                object lastFail = pLastFail != null ? pLastFail.GetValue(null, null) : null;
                BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][2PAdapter] RequestSearch exit: isSearching={0} hasSession={1} lastFail={2}",
                    isSearching, hasSession, lastFail != null ? lastFail.ToString() : "none"));
            }
            catch { }
        }

        public static Exception RequestSearchDiagnosticFinalizer(Exception __exception)
        {            if (ObserverMode.IsObserverOnlyActive()) return null;  // #5.184 P0 zero-intrusion

            if (__exception != null)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][2PAdapter] SolverController.RequestSearch threw: " + __exception.GetType().Name + ": " + __exception.Message);
            }
            return null;
        }

        public static void CompleteSearchCoreDiagnosticPrefix(object __0, object __1, object __2)
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            try
            {
                var task = __2 as System.Threading.Tasks.Task;
                string status = task != null ? task.Status.ToString() : "null";
                string err = "none";
                if (task != null && task.IsFaulted && task.Exception != null)
                {
                    Exception inner = task.Exception.InnerException ?? task.Exception;
                    err = inner.GetType().Name + ": " + inner.Message + " | " + inner.StackTrace;
                }
                string resInfo = "none";
                if (task != null && task.IsCompletedSuccessfully)
                {
                    PropertyInfo pRes = task.GetType().GetProperty("Result");
                    object res = pRes != null ? pRes.GetValue(task, null) : null;
                    if (res != null)
                    {
                        PropertyInfo pPlan = res.GetType().GetProperty("Plan");
                        var plan = pPlan != null ? pPlan.GetValue(res, null) as System.Collections.ICollection : null;
                        PropertyInfo pNodes = res.GetType().GetProperty("NodesExplored");
                        object nodes = pNodes != null ? pNodes.GetValue(res, null) : null;
                        PropertyInfo pTerm = res.GetType().GetProperty("SearchStatus");
                        object term = pTerm != null ? pTerm.GetValue(res, null) : null;
                        resInfo = string.Format("plan={0} nodes={1} status={2}", plan != null ? plan.Count : -1, nodes ?? "?", term ?? "?");
                    }
                    else
                    {
                        resInfo = "nullResult";
                    }
                }
                BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][2PAdapter] CompleteSearchCore: taskStatus={0} res={1} err={2}", status, resInfo, err));
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] CompleteSearchCoreDiagnosticPrefix err: " + ex.Message);
            }
        }

        public static void CancelSearchDiagnosticPrefix()
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] SolverController.CancelSearch called!");
        }

        public static void RecordSearchResultStaleDiagnosticPrefix()
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] SolverController.RecordSearchResultStale called!");
        }

        public static void DeployCurrentTurnDiagnosticPrefix()
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            CombatSolver2PHelper.InSolverDeployAsync.Value = true;
            BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] SolverController.DeployCurrentTurn entered!");
        }

        public static void DeployCurrentTurnDiagnosticPostfix()
        {            if (ObserverMode.IsObserverOnlyActive()) return;  // #5.184 P0 zero-intrusion

            CombatSolver2PHelper.InSolverDeployAsync.Value = false;
        }

        public static Exception DeployCurrentTurnDiagnosticFinalizer(Exception __exception)
        {            if (ObserverMode.IsObserverOnlyActive()) return null;  // #5.184 P0 zero-intrusion

            CombatSolver2PHelper.InSolverDeployAsync.Value = false;
            return __exception;
        }

        private static void PatchLocalContextGetMeDuringDeploy(Harmony harmony)
        {
            try
            {
                Type lc = typeof(LocalContext);
                MethodInfo mCombat = lc.GetMethod("GetMe", new Type[] { typeof(ICombatState) });
                if (mCombat != null)
                {
                    harmony.Patch(mCombat, new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "GetMeCombatStateDuringDeployPrefix"), null, null, null);
                }
                MethodInfo mCol = lc.GetMethod("GetMe", new Type[] { typeof(IPlayerCollection) });
                if (mCol != null)
                {
                    harmony.Patch(mCol, new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "GetMeCollectionDuringDeployPrefix"), null, null, null);
                }
                MethodInfo mEnum = lc.GetMethod("GetMe", new Type[] { typeof(IEnumerable<Player>) });
                if (mEnum != null)
                {
                    harmony.Patch(mEnum, new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "GetMeEnumerableDuringDeployPrefix"), null, null, null);
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][2PAdapter] PatchLocalContextGetMeDuringDeploy failed: " + ex.Message);
            }
        }

        public static bool GetMeCombatStateDuringDeployPrefix(ICombatState __0, ref Player __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            if (CombatSolver2PHelper.InSolverDeployAsync.Value && __0 != null && __0.Players != null && __0.Players.Count > 1)
            {
                __result = CombatSolver2PHelper.GetMeForSolver(__0);
                return false;
            }
            return true;
        }

        public static bool GetMeCollectionDuringDeployPrefix(IPlayerCollection __0, ref Player __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            if (CombatSolver2PHelper.InSolverDeployAsync.Value && __0 != null && __0.Players != null && __0.Players.Count > 1)
            {
                __result = CombatSolver2PHelper.GetMeForSolverCollection(__0);
                return false;
            }
            return true;
        }

        public static bool GetMeEnumerableDuringDeployPrefix(IEnumerable<Player> __0, ref Player __result)
        {            if (ObserverMode.IsObserverOnlyActive()) return true;  // #5.184 P0 zero-intrusion

            if (CombatSolver2PHelper.InSolverDeployAsync.Value && __0 != null)
            {
                Player p = CombatSolver2PHelper.GetTargetPlayer(__0);
                if (p != null)
                {
                    __result = p;
                    return false;
                }
            }
            return true;
        }

        private static bool IsPlayerCollectionCountMethod(MethodInfo m)
        {
            if (m == null) return false;
            if (m.Name == "get_Count" && m.ReturnType == typeof(int) && m.GetParameters().Length == 0 && m.DeclaringType != null)
            {
                Type dt = m.DeclaringType;
                if (dt == typeof(IReadOnlyCollection<Player>) ||
                    dt == typeof(IReadOnlyList<Player>) ||
                    dt == typeof(ICollection<Player>) ||
                    dt == typeof(IList<Player>) ||
                    dt == typeof(List<Player>))
                {
                    return true;
                }
            }
            if (m.Name == "Count" && m.DeclaringType == typeof(Enumerable) && m.IsGenericMethod)
            {
                Type[] ga = m.GetGenericArguments();
                if (ga.Length == 1 && ga[0] == typeof(Player) && m.GetParameters().Length == 1)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsCompareEqOrNeOneOpcode(OpCode op)
        {
            return op == OpCodes.Beq || op == OpCodes.Beq_S ||
                   op == OpCodes.Bne_Un || op == OpCodes.Bne_Un_S ||
                   op == OpCodes.Ceq;
        }

        private static bool IsPlayersGetter(MethodInfo m)
        {
            if (m == null || m.Name != "get_Players" || m.GetParameters().Length != 0) return false;
            return typeof(IEnumerable<Player>).IsAssignableFrom(m.ReturnType);
        }

        private static bool IsPlayerListIndexer(MethodInfo m)
        {
            if (m == null || m.Name != "get_Item" || m.ReturnType != typeof(Player)) return false;
            ParameterInfo[] ps = m.GetParameters();
            return ps.Length == 1 && ps[0].ParameterType == typeof(int);
        }

        public static IEnumerable<CodeInstruction> AdaptPlayerCountAndSingleTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> list = new List<CodeInstruction>(instructions);
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ci = list[i];
                if (ci.opcode != OpCodes.Call && ci.opcode != OpCodes.Callvirt) continue;
                MethodInfo m = ci.operand as MethodInfo;
                if (m == null) continue;

                // Rule A: Players.Count == 1 / != 1 -> GetEffectivePlayerCount(players) == 1 / != 1
                if (IsPlayerCollectionCountMethod(m) &&
                    ((i + 2 < list.Count && list[i + 1].opcode == OpCodes.Ldc_I4_1 && IsCompareEqOrNeOneOpcode(list[i + 2].opcode)) ||
                     (i + 4 < list.Count && list[i + 3].opcode == OpCodes.Ldc_I4_1 && IsCompareEqOrNeOneOpcode(list[i + 4].opcode))))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MGetEffectivePlayerCount;
                    continue;
                }

                // Rule A2: CombatRootSnapshot.get_PlayerCount() == 1 -> ClampPlayerCountToOne(get_PlayerCount()) == 1
                if (m.Name == "get_PlayerCount" && m.DeclaringType != null && m.DeclaringType.FullName == "CombatSolver.CombatRootSnapshot" &&
                    i + 2 < list.Count && list[i + 1].opcode == OpCodes.Ldc_I4_1 && IsCompareEqOrNeOneOpcode(list[i + 2].opcode))
                {
                    list.Insert(i + 1, new CodeInstruction(OpCodes.Call, MClampPlayerCountToOne));
                    i++;
                    continue;
                }

                // Rule B: Enumerable.Single<Player> / SingleOrDefault<Player> -> GetTargetPlayer(players)
                if ((m.Name == "Single" || m.Name == "SingleOrDefault") &&
                    m.DeclaringType == typeof(Enumerable) && m.IsGenericMethod && m.GetParameters().Length == 1)
                {
                    Type[] ga = m.GetGenericArguments();
                    if (ga.Length == 1 && ga[0] == typeof(Player))
                    {
                        ci.opcode = OpCodes.Call;
                        ci.operand = MGetTargetPlayer;
                        continue;
                    }
                }

                // Rule C: state.Players[0] -> GetTargetPlayer(state.Players)
                if (IsPlayersGetter(m) && i + 2 < list.Count &&
                    list[i + 1].opcode == OpCodes.Ldc_I4_0 &&
                    (list[i + 2].opcode == OpCodes.Callvirt || list[i + 2].opcode == OpCodes.Call) &&
                    IsPlayerListIndexer(list[i + 2].operand as MethodInfo))
                {
                    list[i + 1].opcode = OpCodes.Nop;
                    list[i + 1].operand = null;
                    list[i + 2].opcode = OpCodes.Call;
                    list[i + 2].operand = MGetTargetPlayer;
                    continue;
                }
            }
            return list;
        }

        private static MethodInfo ResolveReplacementGetMe(MethodInfo orig)
        {
            if (orig == null || orig.DeclaringType != typeof(LocalContext) || orig.Name != "GetMe") return null;
            ParameterInfo[] ps = orig.GetParameters();
            if (ps.Length != 1) return null;
            Type pt = ps[0].ParameterType;
            if (pt == typeof(ICombatState)) return MGetMeCombatState;
            if (pt == typeof(IPlayerCollection)) return MGetMeCollection;
            if (pt == typeof(IEnumerable<Player>)) return MGetMeEnumerable;
            if (pt == typeof(IEnumerable<Creature>)) return MGetMeCreature;
            if (pt == typeof(SerializableRun)) return MGetMeSerializable;
            return null;
        }

        public static IEnumerable<CodeInstruction> RedirectLocalContextGetMeTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> list = new List<CodeInstruction>(instructions);
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ci = list[i];
                if (ci.opcode != OpCodes.Call && ci.opcode != OpCodes.Callvirt) continue;
                MethodInfo m = ci.operand as MethodInfo;
                MethodInfo rep = ResolveReplacementGetMe(m);
                if (rep != null)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = rep;
                }
            }
            return list;
        }

        private static int PatchAllLocalContextGetMeInAssembly(Harmony harmony, Assembly csAsm)
        {
            int patchedCount = 0;
            HarmonyMethod tGetMe = new HarmonyMethod(typeof(CombatSolverHarmony2PAdapter), "RedirectLocalContextGetMeTranspiler");
            Type[] types;
            try
            {
                types = csAsm.GetTypes();
            }
            catch (ReflectionTypeLoadException rtle)
            {
                types = rtle.Types;
            }
            if (types == null) return 0;

            for (int ti = 0; ti < types.Length; ti++)
            {
                Type t = types[ti];
                if (t == null || t.IsGenericTypeDefinition) continue;

                MethodBase[] members = null;
                try
                {
                    List<MethodBase> mbList = new List<MethodBase>();
                    foreach (MethodInfo m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        mbList.Add(m);
                    foreach (ConstructorInfo c in t.GetConstructors(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        mbList.Add(c);
                    members = mbList.ToArray();
                }
                catch { continue; }

                for (int mi = 0; mi < members.Length; mi++)
                {
                    MethodBase mb = members[mi];
                    if (mb == null || mb.IsAbstract || mb.IsGenericMethodDefinition) continue;
                    try
                    {
                        if (mb.GetMethodBody() == null) continue;
                        List<CodeInstruction> ins = PatchProcessor.GetOriginalInstructions(mb);
                        bool hasGetMe = false;
                        for (int k = 0; k < ins.Count; k++)
                        {
                            if ((ins[k].opcode == OpCodes.Call || ins[k].opcode == OpCodes.Callvirt) &&
                                ResolveReplacementGetMe(ins[k].operand as MethodInfo) != null)
                            {
                                hasGetMe = true;
                                break;
                            }
                        }
                        if (hasGetMe)
                        {
                            harmony.Patch(mb, null, null, tGetMe, null);
                            patchedCount++;
                            if (t.FullName != null && t.FullName.Contains("DeployCurrentTurn"))
                            {
                                BattleTraceRecorder.SafePrint("[AiTeammate][2PAdapter] Patched GetMe in " + t.FullName + "." + mb.Name);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (t.FullName != null && t.FullName.Contains("SolverController") && !t.FullName.Contains("DeployCurrentTurn"))
                        {
                            BattleTraceRecorder.SafePrintErr("[AiTeammate][2PAdapter] Failed patching GetMe in " + t.FullName + "." + mb.Name + ": " + ex.Message);
                        }
                    }
                }
            }
            return patchedCount;
        }
    }
}
