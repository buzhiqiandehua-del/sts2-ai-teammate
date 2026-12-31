using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// dev/v1.5.0 Sprint 3 (Pillar 3): Cross-turn Boss state machine predictor and
    /// 2-Turn TTK (time-to-kill) step valuation.
    ///
    /// Architectural invariants:
    /// - Strict C# 5 (csc.exe v4.0.319).
    /// - Zero intrusion for 1P, ObserverMode, or pure-human multiplayer rooms via double hard gate:
    ///     !ObserverMode.IsObserverOnlyActive() && cs != null && cs.Players != null && cs.Players.Count >= 2
    /// - Zero reflection in hot paths (EvaluateTerminalBeamScore / BuildBeamStateHash):
    ///   all MoveStateMachine / FollowUpState / Boss field reads execute once per turn in BuildRootSnapshot.
    /// - Strictly bounded adjustment clamped to [MinAdjustment, MaxAdjustment], and positive bonuses
    ///   are forced to 0.0 whenever the actor faces lethal incoming damage this turn.
    /// </summary>
    public static class CrossTurnBossPredictor5_325
    {
        public const double NormalMinAdjustment = -8.0;
        public const double NormalMaxAdjustment = 6.0;
        public const double BossEliteMinAdjustment = -18.0;
        public const double BossEliteMaxAdjustment = 24.0;
        public const double MinAdjustment = BossEliteMinAdjustment;
        public const double MaxAdjustment = BossEliteMaxAdjustment;
        public const int TestSubjectMaxRespawns = 2;

        public static bool IsEncounterBossOrElitePure(
            bool encounterIsBossOrElite,
            bool currentRoomIsBossOrElite,
            bool isKnownCoreBoss)
        {
            return encounterIsBossOrElite || currentRoomIsBossOrElite || isKnownCoreBoss;
        }

        private static double Clamp01(double v)
        {
            if (v <= 0.0) return 0.0;
            if (v >= 1.0) return 1.0;
            return v;
        }

        public sealed class EnemyNextTurnProfile
        {
            public Creature EnemyRef;
            public string EnemyKey = "";
            public string NormalizedMonsterId = "";
            public bool IsBoss;
            public bool IsBossOrElite;
            public int MaxHp;
            public int PreEffHp;
            public int PreWeakStacks;
            public int PreVulnStacks;
            public int PrePoisonStacks;

            // Deterministic 1-step MoveStateMachine lookahead
            public bool IsNextMoveDeterministic;
            public string NextMoveStateId = "";
            public int NextAttackBaseDamage;
            public int NextAttackHits;
            public bool NextIsMultiHit;
            public bool NextIsAoE;
            public int NextTeamTotalThreat;
            public bool NextIsHeavyThreat;
            public bool NextIsNonAttackTurn;

            // Four core Boss profiles (verified against sts2.dll)
            public bool IsTestSubject;
            public int TestSubjectRespawns;
            public int TestSubjectMultiClawCount;
            public bool HasPendingRespawn;

            public bool IsKnowledgeDemon;
            public int KnowledgeDemonCurseCounter;
            public bool KnowledgeDemonIsBurnt;

            public bool IsTheInsatiable;
            public bool InsatiableHasLiquified;
            public int InsatiableSandpitRemaining;

            public bool IsQueen;
            public bool QueenHasAmalgamDied;
            public bool QueenAmalgamAlive;
            public bool QueenInEnrageCycle;

            public bool IsAeonglass;
            public int AeonglassAdditionalStrength;
            public int AeonglassIncreasingIntensityTotalStrength;
            public int WitheringPresenceCardsLeft;

            // v1.6.0 PR-A2: KaiserCrab (Crusher + Rocket) cross-turn burst/scaling profile
            public bool IsCrusher;
            public bool IsRocket;
            public bool IsKaiserCrabBurstNext;
            public bool IsKaiserCrabScalingNext;
        }

        public sealed class CrossTurnRootSnapshot
        {
            public bool IsActive;
            public bool IsBoss;
            public bool IsElite;
            public bool IsBossOrElite;
            public int PartySize;
            public int LivingPlayers;
            public int EstimatedAct;
            public double BaseTeamNextTurnDpr;
            public bool ActorHasBlockRetention;
            public bool ActorHasHappyFlower;
            public bool ActorHappyFlowerNextTurnEnergy;
            public bool ActorHasPenNib;
            public int ActorRootPenNibCounter;
            public int ActorRootAttacksPlayed;
            public EnemyNextTurnProfile[] Profiles;
            public Dictionary<Creature, int> ProfileIndexByEnemy;
            public bool AnyDeterministicHeavyThreat;
            public bool AnyMultiHitHeavyThreat;
            public bool AllLivingEnemiesNonAttackNextTurn;
            public int MaxTestSubjectMultiClaw;
            public bool IsKnowledgeDemonHighPressure;
            public bool IsInsatiableSandpitUrgent;
            public bool IsQueenEnragedNext;
            public bool IsAeonglassPresent;
            public bool IsAeonglassIntensityNext;
            public int MinWitheringCardsLeft;
            public bool IsKaiserCrabBurstOrScalingNext;
        }

        private static readonly object _reflectLock = new object();
        private static bool _reflectInit;

        private static PropertyInfo _piMoveFollowUpState;
        private static PropertyInfo _piMoveFollowUpStateId;
        private static PropertyInfo _piMoveStateId;
        private static PropertyInfo _piMoveIntents;
        private static PropertyInfo _piMachineStates;
        private static FieldInfo _fiMachineCurrentState;
        private static PropertyInfo _piMachineStateLog;

        private static PropertyInfo _piTsRespawns;
        private static FieldInfo _fiTsRespawns;
        private static PropertyInfo _piTsMultiClawTotalCount;
        private static FieldInfo _fiTsExtraMultiClawCount;
        private static PropertyInfo _piTsDeadState;
        private static FieldInfo _fiTsDeadState;

        private static PropertyInfo _piKdCurseCounter;
        private static FieldInfo _fiKdCurseCounter;
        private static PropertyInfo _piKdIsBurnt;
        private static FieldInfo _fiKdIsBurnt;

        private static PropertyInfo _piTiHasLiquified;
        private static FieldInfo _fiTiHasLiquified;

        private static PropertyInfo _piQueenHasAmalgamDied;
        private static FieldInfo _fiQueenHasAmalgamDied;
        private static PropertyInfo _piQueenAmalgam;
        private static FieldInfo _fiQueenAmalgam;
        private static PropertyInfo _piQueenBurnBrightState;
        private static FieldInfo _fiQueenBurnBrightState;
        private static PropertyInfo _piQueenEnragedState;
        private static FieldInfo _fiQueenEnragedState;

        private static PropertyInfo _piAeonAdditionalStrength;
        private static FieldInfo _fiAeonAdditionalStrength;
        private static PropertyInfo _piAeonIncreasingIntensityTotalStrength;
        private static PropertyInfo _piWpDisplayAmount;

        private static void EnsureReflectionInitialized()
        {
            if (_reflectInit) return;
            lock (_reflectLock)
            {
                if (_reflectInit) return;
                const BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                try
                {
                    Type tMove = typeof(MoveState);
                    _piMoveFollowUpState = tMove.GetProperty("FollowUpState", bf);
                    _piMoveFollowUpStateId = tMove.GetProperty("FollowUpStateId", bf);
                    _piMoveStateId = tMove.GetProperty("StateId", bf);
                    _piMoveIntents = tMove.GetProperty("Intents", bf);

                    Type tMachine = typeof(MonsterMoveStateMachine);
                    _piMachineStates = tMachine.GetProperty("States", bf);
                    _fiMachineCurrentState = tMachine.GetField("_currentState", bf);
                    _piMachineStateLog = tMachine.GetProperty("StateLog", bf);

                    Assembly stsAsm = tMove.Assembly;
                    Type tTs = stsAsm.GetType("MegaCrit.Sts2.Core.Models.Monsters.TestSubject", false);
                    if (tTs != null)
                    {
                        _piTsRespawns = tTs.GetProperty("Respawns", bf);
                        _fiTsRespawns = tTs.GetField("_respawns", bf);
                        _piTsMultiClawTotalCount = tTs.GetProperty("MultiClawTotalCount", bf);
                        _fiTsExtraMultiClawCount = tTs.GetField("_extraMultiClawCount", bf);
                        _piTsDeadState = tTs.GetProperty("DeadState", bf);
                        _fiTsDeadState = tTs.GetField("_deadState", bf);
                    }

                    Type tKd = stsAsm.GetType("MegaCrit.Sts2.Core.Models.Monsters.KnowledgeDemon", false);
                    if (tKd != null)
                    {
                        _piKdCurseCounter = tKd.GetProperty("CurseOfKnowledgeCounter", bf);
                        _fiKdCurseCounter = tKd.GetField("_curseOfKnowledgeCounter", bf);
                        _piKdIsBurnt = tKd.GetProperty("IsBurnt", bf);
                        _fiKdIsBurnt = tKd.GetField("_isBurnt", bf);
                    }

                    Type tTi = stsAsm.GetType("MegaCrit.Sts2.Core.Models.Monsters.TheInsatiable", false);
                    if (tTi != null)
                    {
                        _piTiHasLiquified = tTi.GetProperty("HasLiquified", bf);
                        _fiTiHasLiquified = tTi.GetField("_hasLiquified", bf);
                    }

                    Type tQueen = stsAsm.GetType("MegaCrit.Sts2.Core.Models.Monsters.Queen", false);
                    if (tQueen != null)
                    {
                        _piQueenHasAmalgamDied = tQueen.GetProperty("HasAmalgamDied", bf);
                        _fiQueenHasAmalgamDied = tQueen.GetField("_hasAmalgamDied", bf);
                        _piQueenAmalgam = tQueen.GetProperty("Amalgam", bf);
                        _fiQueenAmalgam = tQueen.GetField("_amalgam", bf);
                        _piQueenBurnBrightState = tQueen.GetProperty("BurnBrightForMeState", bf);
                        _fiQueenBurnBrightState = tQueen.GetField("_burnBrightForMeState", bf);
                        _piQueenEnragedState = tQueen.GetProperty("EnragedState", bf);
                        _fiQueenEnragedState = tQueen.GetField("_enragedState", bf);
                    }

                    Type tAeon = stsAsm.GetType("MegaCrit.Sts2.Core.Models.Monsters.Aeonglass", false);
                    if (tAeon != null)
                    {
                        _piAeonAdditionalStrength = tAeon.GetProperty("AdditionalStrength", bf);
                        _fiAeonAdditionalStrength = tAeon.GetField("_additionalStrength", bf);
                        _piAeonIncreasingIntensityTotalStrength = tAeon.GetProperty("IncreasingIntensityTotalStrength", bf);
                    }

                    Type tWp = stsAsm.GetType("MegaCrit.Sts2.Core.Models.Powers.WitheringPresencePower", false);
                    if (tWp != null)
                    {
                        _piWpDisplayAmount = tWp.GetProperty("DisplayAmount", bf);
                    }
                }
                catch (Exception ex)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] Reflection init failed: " + ex.Message);
                }
                _reflectInit = true;
            }
        }

        private static bool TryReadIntMember(object obj, PropertyInfo pi, FieldInfo fi, out int val)
        {
            val = 0;
            if (obj == null) return false;
            try
            {
                if (fi != null)
                {
                    object fv = fi.GetValue(obj);
                    if (fv is int) { val = (int)fv; return true; }
                }
                if (pi != null)
                {
                    object pv = pi.GetValue(obj, null);
                    if (pv is int) { val = (int)pv; return true; }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] TryReadIntMember failed: " + ex.Message);
            }
            return false;
        }

        private static bool TryReadBoolMember(object obj, PropertyInfo pi, FieldInfo fi, out bool val)
        {
            val = false;
            if (obj == null) return false;
            try
            {
                if (fi != null)
                {
                    object fv = fi.GetValue(obj);
                    if (fv is bool) { val = (bool)fv; return true; }
                }
                if (pi != null)
                {
                    object pv = pi.GetValue(obj, null);
                    if (pv is bool) { val = (bool)pv; return true; }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] TryReadBoolMember failed: " + ex.Message);
            }
            return false;
        }

        private static object TryReadObjectMember(object obj, PropertyInfo pi, FieldInfo fi)
        {
            if (obj == null) return null;
            try
            {
                if (fi != null)
                {
                    object fv = fi.GetValue(obj);
                    if (fv != null) return fv;
                }
                if (pi != null)
                {
                    return pi.GetValue(obj, null);
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] TryReadObjectMember failed: " + ex.Message);
            }
            return null;
        }

        /// <summary>
        /// Resolves the deterministic follow-up MoveState for a monster's current NextMove.
        /// Explicitly rejects RandomBranchState and ConditionalBranchState so probabilistic or
        /// conditional transitions are never treated as deterministic intents.
        /// </summary>
        public static bool TryResolveDeterministicFollowUpMove(
            object nextMoveObj,
            object stateMachineObj,
            out MoveState deterministicNextMove)
        {
            deterministicNextMove = null;
            if (nextMoveObj == null) return false;
            EnsureReflectionInitialized();

            try
            {
                MoveState currentMove = nextMoveObj as MoveState;
                if (currentMove == null) return false;

                MonsterState followUp = currentMove.FollowUpState;
                if (followUp == null && _piMoveFollowUpState != null)
                {
                    followUp = _piMoveFollowUpState.GetValue(currentMove, null) as MonsterState;
                }

                if (followUp == null && stateMachineObj != null)
                {
                    string followUpId = null;
                    if (_piMoveFollowUpStateId != null)
                    {
                        followUpId = _piMoveFollowUpStateId.GetValue(currentMove, null) as string;
                    }
                    if (!string.IsNullOrEmpty(followUpId))
                    {
                        MonsterMoveStateMachine machine = stateMachineObj as MonsterMoveStateMachine;
                        Dictionary<string, MonsterState> states = null;
                        if (machine != null)
                        {
                            states = machine.States;
                        }
                        else if (_piMachineStates != null)
                        {
                            states = _piMachineStates.GetValue(stateMachineObj, null) as Dictionary<string, MonsterState>;
                        }
                        if (states != null)
                        {
                            MonsterState resolved;
                            if (states.TryGetValue(followUpId, out resolved))
                            {
                                followUp = resolved;
                            }
                        }
                    }
                }

                if (followUp == null) return false;
                if (followUp is RandomBranchState || followUp is ConditionalBranchState)
                {
                    return false;
                }

                MoveState nextMove = followUp as MoveState;
                if (nextMove == null) return false;

                deterministicNextMove = nextMove;
                return true;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] TryResolveDeterministicFollowUpMove failed: " + ex.Message);
                deterministicNextMove = null;
                return false;
            }
        }

        private static string GetCurrentStateIdSafely(object stateMachineObj)
        {
            if (stateMachineObj == null) return "";
            EnsureReflectionInitialized();
            try
            {
                if (_fiMachineCurrentState != null)
                {
                    MonsterState cur = _fiMachineCurrentState.GetValue(stateMachineObj) as MonsterState;
                    if (cur != null && !string.IsNullOrEmpty(cur.Id)) return cur.Id;
                }
                if (_piMachineStateLog != null)
                {
                    IList log = _piMachineStateLog.GetValue(stateMachineObj, null) as IList;
                    if (log != null && log.Count > 0)
                    {
                        MonsterState last = log[log.Count - 1] as MonsterState;
                        if (last != null && !string.IsNullOrEmpty(last.Id)) return last.Id;
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] GetCurrentStateIdSafely failed: " + ex.Message);
            }
            return "";
        }

        /// <summary>
        /// Reads Boss-specific state fields from a live sts2.dll MonsterModel instance (or test stub).
        /// Called strictly at root cache build time or from unit tests, never inside beam loops.
        /// </summary>
        public static void PopulateBossProfileFromMonster(
            object monsterObj,
            string normId,
            EnemyNextTurnProfile profile)
        {
            if (monsterObj == null || profile == null) return;
            EnsureReflectionInitialized();

            string upperId = (normId ?? "").Trim().ToUpperInvariant();
            string typeName = monsterObj.GetType().Name;

            if (upperId.IndexOf("TEST_SUBJECT", StringComparison.Ordinal) >= 0
                || string.Equals(typeName, "TestSubject", StringComparison.Ordinal))
            {
                profile.IsTestSubject = true;
                profile.IsBoss = true;
                profile.IsBossOrElite = true;
                int respawns = 0;
                if (TryReadIntMember(monsterObj, _piTsRespawns, _fiTsRespawns, out respawns))
                {
                    profile.TestSubjectRespawns = Math.Max(0, respawns);
                }
                profile.HasPendingRespawn = (profile.TestSubjectRespawns < TestSubjectMaxRespawns);

                int multiClaw = 0;
                bool readMulti = false;
                if (_piTsMultiClawTotalCount != null)
                {
                    try
                    {
                        object mv = _piTsMultiClawTotalCount.GetValue(monsterObj, null);
                        if (mv is int) { multiClaw = (int)mv; readMulti = true; }
                    }
                    catch (Exception exMc)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] MultiClawTotalCount fallback: " + exMc.Message);
                    }
                }
                if (!readMulti)
                {
                    int extra = 0;
                    TryReadIntMember(monsterObj, null, _fiTsExtraMultiClawCount, out extra);
                    multiClaw = 3 + Math.Max(0, extra);
                }
                profile.TestSubjectMultiClawCount = Math.Max(0, multiClaw);
                object deadState = TryReadObjectMember(monsterObj, _piTsDeadState, _fiTsDeadState);
                if (deadState == null && _piTsDeadState != null)
                {
                    // Property verified present; may be null before GenerateMoveStateMachine runs.
                    profile.IsTestSubject = true;
                }
            }
            else if (upperId.IndexOf("KNOWLEDGE_DEMON", StringComparison.Ordinal) >= 0
                || string.Equals(typeName, "KnowledgeDemon", StringComparison.Ordinal))
            {
                profile.IsKnowledgeDemon = true;
                profile.IsBoss = true;
                profile.IsBossOrElite = true;
                int cc = 0;
                if (TryReadIntMember(monsterObj, _piKdCurseCounter, _fiKdCurseCounter, out cc))
                {
                    profile.KnowledgeDemonCurseCounter = Math.Max(0, cc);
                }
                bool burnt = false;
                if (TryReadBoolMember(monsterObj, _piKdIsBurnt, _fiKdIsBurnt, out burnt))
                {
                    profile.KnowledgeDemonIsBurnt = burnt;
                }
            }
            else if (upperId.IndexOf("THE_INSATIABLE", StringComparison.Ordinal) >= 0
                || string.Equals(typeName, "TheInsatiable", StringComparison.Ordinal))
            {
                profile.IsTheInsatiable = true;
                profile.IsBoss = true;
                profile.IsBossOrElite = true;
                bool liq = false;
                if (TryReadBoolMember(monsterObj, _piTiHasLiquified, _fiTiHasLiquified, out liq))
                {
                    profile.InsatiableHasLiquified = liq;
                }
            }
            else if (upperId.IndexOf("QUEEN", StringComparison.Ordinal) >= 0
                || string.Equals(typeName, "Queen", StringComparison.Ordinal))
            {
                profile.IsQueen = true;
                profile.IsBoss = true;
                profile.IsBossOrElite = true;
                bool amalgamDied = false;
                if (TryReadBoolMember(monsterObj, _piQueenHasAmalgamDied, _fiQueenHasAmalgamDied, out amalgamDied))
                {
                    profile.QueenHasAmalgamDied = amalgamDied;
                }
                object amalgamObj = TryReadObjectMember(monsterObj, _piQueenAmalgam, _fiQueenAmalgam);
                Creature amalgamCreature = amalgamObj as Creature;
                if (amalgamCreature != null)
                {
                    profile.QueenAmalgamAlive = amalgamCreature.IsAlive && amalgamCreature.CurrentHp > 0;
                }
                else
                {
                    profile.QueenAmalgamAlive = !amalgamDied;
                }
                object enragedState = TryReadObjectMember(monsterObj, _piQueenEnragedState, _fiQueenEnragedState);
                object burnBrightState = TryReadObjectMember(monsterObj, _piQueenBurnBrightState, _fiQueenBurnBrightState);
                if (amalgamDied && (enragedState != null || burnBrightState != null))
                {
                    profile.QueenInEnrageCycle = true;
                }
            }
            else if (upperId.IndexOf("AEONGLASS", StringComparison.Ordinal) >= 0
                || string.Equals(typeName, "Aeonglass", StringComparison.Ordinal))
            {
                profile.IsAeonglass = true;
                profile.IsBoss = true;
                profile.IsBossOrElite = true;
                int addStr = 0;
                if (TryReadIntMember(monsterObj, _piAeonAdditionalStrength, _fiAeonAdditionalStrength, out addStr))
                {
                    profile.AeonglassAdditionalStrength = Math.Max(0, addStr);
                }
                int incTotal = 0;
                if (TryReadIntMember(monsterObj, _piAeonIncreasingIntensityTotalStrength, null, out incTotal))
                {
                    profile.AeonglassIncreasingIntensityTotalStrength = Math.Max(0, incTotal);
                }
            }
            else if (upperId.IndexOf("CRUSHER", StringComparison.Ordinal) >= 0
                || string.Equals(typeName, "Crusher", StringComparison.Ordinal))
            {
                profile.IsCrusher = true;
                profile.IsBoss = true;
                profile.IsBossOrElite = true;
            }
            else if (upperId.IndexOf("ROCKET", StringComparison.Ordinal) >= 0
                || string.Equals(typeName, "Rocket", StringComparison.Ordinal))
            {
                profile.IsRocket = true;
                profile.IsBoss = true;
                profile.IsBossOrElite = true;
            }
        }

        private static void PopulateDeterministicIntentMetrics(
            MoveState nextMove,
            Creature enemy,
            IList<Creature> livingPlayersList,
            int livingPlayerCount,
            EnemyNextTurnProfile profile)
        {
            if (nextMove == null || profile == null) return;
            profile.IsNextMoveDeterministic = true;
            profile.NextMoveStateId = !string.IsNullOrEmpty(nextMove.StateId)
                ? nextMove.StateId
                : (nextMove.Id ?? "");

            int totalBaseDmg = 0;
            int maxHits = 0;
            bool isMulti = false;
            bool isAoE = false;

            IReadOnlyList<AbstractIntent> intents = nextMove.Intents;
            if (intents != null)
            {
                for (int i = 0; i < intents.Count; i++)
                {
                    AbstractIntent intent = intents[i];
                    if (intent == null) continue;
                    AttackIntent atk = intent as AttackIntent;
                    if (atk == null) continue;

                    int singleDmg = 0;
                    int repeats = 1;
                    try
                    {
                        if (atk.Repeats > 0) repeats = atk.Repeats;
                    }
                    catch (Exception exRep)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] AttackIntent.Repeats read failed: " + exRep.Message);
                    }

                    try
                    {
                        if (atk.DamageCalc != null)
                        {
                            singleDmg = Math.Max(0, (int)atk.DamageCalc());
                        }
                        else if (enemy != null && livingPlayersList != null && livingPlayersList.Count > 0)
                        {
                            singleDmg = Math.Max(0, atk.GetSingleDamage(livingPlayersList, enemy));
                        }
                    }
                    catch (Exception exDmg)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] AttackIntent damage calc failed: " + exDmg.Message);
                    }

                    if (intent is MultiAttackIntent && repeats >= 2)
                    {
                        isMulti = true;
                    }
                    else if (repeats >= 2)
                    {
                        isMulti = true;
                    }

                    if (singleDmg > 0)
                    {
                        totalBaseDmg += singleDmg;
                        if (repeats > maxHits) maxHits = repeats;
                    }
                }
            }

            if (totalBaseDmg > 0 && maxHits <= 0) maxHits = 1;

            // Heuristic AoE detection from known multi-target move IDs
            string mid = (profile.NextMoveStateId ?? "").ToUpperInvariant();
            if (mid.IndexOf("ALL", StringComparison.Ordinal) >= 0
                || mid.IndexOf("AOE", StringComparison.Ordinal) >= 0
                || mid.IndexOf("SWEEP", StringComparison.Ordinal) >= 0
                || mid.IndexOf("CLEAVE", StringComparison.Ordinal) >= 0
                || mid.IndexOf("EXPLODE", StringComparison.Ordinal) >= 0
                || mid.IndexOf("BLAST", StringComparison.Ordinal) >= 0)
            {
                isAoE = true;
            }

            int singlePlayerTotal = totalBaseDmg * Math.Max(1, maxHits);
            int effPlayers = Math.Max(1, livingPlayerCount);
            int teamTotal = isAoE ? (singlePlayerTotal * effPlayers) : singlePlayerTotal;

            profile.NextAttackBaseDamage = totalBaseDmg;
            profile.NextAttackHits = maxHits;
            profile.NextIsMultiHit = isMulti;
            profile.NextIsAoE = isAoE;
            profile.NextTeamTotalThreat = teamTotal;
            profile.NextIsHeavyThreat = (singlePlayerTotal >= 22)
                || (isMulti && maxHits >= 3 && singlePlayerTotal >= 15)
                || (teamTotal >= 36);
            profile.NextIsNonAttackTurn = (totalBaseDmg <= 0);
        }

        private static int EstimateCurrentAct(CombatState cs)
        {
            try
            {
                RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                if (rs != null && rs.CurrentActIndex >= 0)
                {
                    return rs.CurrentActIndex + 1;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] EstimateCurrentAct RunState read failed: " + ex.Message);
            }
            if (cs == null) return 1;
            int maxEnemyHp = 0;
            if (cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e != null && e.MaxHp > maxEnemyHp) maxEnemyHp = e.MaxHp;
                }
            }
            if (maxEnemyHp >= 450) return 3;
            if (maxEnemyHp >= 180) return 2;
            return 1;
        }

        /// <summary>
        /// Precomputes cross-turn enemy intent predictions and Boss state profiles once at the
        /// beam root (inside BeginBeamRootCache). Strictly gated to 2P+ non-observer rooms.
        /// </summary>
        public static CrossTurnRootSnapshot BuildRootSnapshot(CombatState cs, Player actor)
        {
            if (ObserverMode.IsObserverOnlyActive() || cs == null || cs.Players == null || cs.Players.Count < 2)
            {
                return null;
            }

            EnsureReflectionInitialized();

            CrossTurnRootSnapshot snap = new CrossTurnRootSnapshot();
            snap.IsActive = true;
            snap.PartySize = cs.Players.Count;

            List<Creature> livingPlayersList = new List<Creature>();
            int teamStrSum = 0;
            for (int pi = 0; pi < cs.Players.Count; pi++)
            {
                Player p = cs.Players[pi];
                if (p == null || p.Creature == null || !p.Creature.IsAlive || p.Creature.CurrentHp <= 0) continue;
                livingPlayersList.Add(p.Creature);
                try
                {
                    teamStrSum += Math.Max(0, LearnedValueStore.GetPowerAmountExact(p.Creature, "STRENGTH_POWER", "StrengthPower"));
                }
                catch (Exception exStr)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] Strength read failed: " + exStr.Message);
                }
            }
            snap.LivingPlayers = Math.Max(1, livingPlayersList.Count);
            snap.EstimatedAct = EstimateCurrentAct(cs);

            try
            {
                snap.ActorHasBlockRetention = NativeTacticalRlEngine.HasBlockRetentionOrConversionSynergy(actor, null);
            }
            catch (Exception exBlk)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] BlockRetention probe failed: " + exBlk.Message);
            }

            if (actor != null)
            {
                try
                {
                    CombatRelicContext rCtx = RelicSemanticRegistry.BuildCombatContext(actor, cs);
                    if (rCtx != null)
                    {
                        snap.ActorHasHappyFlower = rCtx.Has("HAPPY_FLOWER");
                        snap.ActorHappyFlowerNextTurnEnergy = rCtx.HappyFlowerNextTurnEnergy;
                        snap.ActorHasPenNib = rCtx.Has("PEN_NIB");
                        snap.ActorRootPenNibCounter = rCtx.PenNibCounter;
                    }
                }
                catch (Exception exRel)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] Relic context probe failed: " + exRel.Message);
                }
            }

            List<EnemyNextTurnProfile> profiles = new List<EnemyNextTurnProfile>();
            Dictionary<Creature, int> indexMap = new Dictionary<Creature, int>();
            bool allNonAttack = true;
            bool anyLiving = false;
            int maxEnemyPoison = 0;

            bool encounterIsBoss = false;
            bool encounterIsElite = false;
            bool currentRoomIsBoss = false;
            bool currentRoomIsElite = false;
            try
            {
                if (cs.Encounter != null)
                {
                    RoomType ert = cs.Encounter.RoomType;
                    encounterIsBoss = (ert == RoomType.Boss);
                    encounterIsElite = (ert == RoomType.Elite);
                }
            }
            catch (Exception exEnc)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] Encounter.RoomType read failed: " + exEnc.Message);
            }
            try
            {
                RunState rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                if (rs != null && rs.CurrentRoom != null)
                {
                    RoomType rrt = rs.CurrentRoom.RoomType;
                    currentRoomIsBoss = (rrt == RoomType.Boss);
                    currentRoomIsElite = (rrt == RoomType.Elite);
                }
            }
            catch (Exception exRm)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] CurrentRoom.RoomType read failed: " + exRm.Message);
            }
            bool encounterBossOrElite = encounterIsBoss || encounterIsElite;
            bool currentRoomBossOrElite = currentRoomIsBoss || currentRoomIsElite;
            bool roomIsBoss = encounterIsBoss || currentRoomIsBoss;
            bool roomIsBossOrElite = IsEncounterBossOrElitePure(encounterBossOrElite, currentRoomBossOrElite, false);
            bool anyCoreBoss = false;
            snap.MinWitheringCardsLeft = 0;

            if (cs.Enemies != null)
            {
                for (int i = 0; i < cs.Enemies.Count; i++)
                {
                    Creature e = cs.Enemies[i];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    anyLiving = true;

                    EnemyNextTurnProfile prof = new EnemyNextTurnProfile();
                    prof.EnemyRef = e;
                    prof.EnemyKey = CoopIntentBlackboard5_320.GetEnemyKey(e);
                    prof.MaxHp = e.MaxHp;
                    prof.PreEffHp = e.CurrentHp + Math.Max(0, e.Block);
                    prof.IsBoss = roomIsBoss;
                    prof.IsBossOrElite = roomIsBossOrElite;

                    try
                    {
                        prof.PreWeakStacks = Math.Max(0, LearnedValueStore.GetPowerAmountExact(e, "WEAK_POWER", "WeakPower"));
                        prof.PreVulnStacks = Math.Max(0, LearnedValueStore.GetPowerAmountExact(e, "VULNERABLE_POWER", "VulnerablePower"));
                        prof.PrePoisonStacks = Math.Max(0, LearnedValueStore.GetPowerAmountExact(e, "POISON_POWER", "PoisonPower"));
                        if (prof.PrePoisonStacks > maxEnemyPoison) maxEnemyPoison = prof.PrePoisonStacks;
                    }
                    catch (Exception exPow)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] Enemy power read failed: " + exPow.Message);
                    }

                    if (e.Monster != null)
                    {
                        string entryId = (e.Monster.Id != null && e.Monster.Id.Entry != null) ? e.Monster.Id.Entry : "";
                        prof.NormalizedMonsterId = entryId.Trim().ToUpperInvariant();

                        PopulateBossProfileFromMonster(e.Monster, prof.NormalizedMonsterId, prof);
                        bool isCoreBoss = prof.IsTestSubject || prof.IsKnowledgeDemon || prof.IsTheInsatiable || prof.IsQueen || prof.IsAeonglass || prof.IsCrusher || prof.IsRocket;
                        if (isCoreBoss) anyCoreBoss = true;
                        prof.IsBoss = roomIsBoss || isCoreBoss;
                        prof.IsBossOrElite = IsEncounterBossOrElitePure(encounterBossOrElite, currentRoomBossOrElite, isCoreBoss);

                        if (prof.IsTheInsatiable)
                        {
                            try
                            {
                                prof.InsatiableSandpitRemaining = LearnedValueStore.GetSandpitRemaining(
                                    cs, null, actor != null ? actor.Creature : null);
                            }
                            catch (Exception exSp)
                            {
                                BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] Sandpit read failed: " + exSp.Message);
                            }
                            if (prof.InsatiableSandpitRemaining > 0 && prof.InsatiableSandpitRemaining <= 2)
                            {
                                snap.IsInsatiableSandpitUrgent = true;
                            }
                        }

                        if (prof.IsTestSubject)
                        {
                            if (prof.TestSubjectMultiClawCount > snap.MaxTestSubjectMultiClaw)
                            {
                                snap.MaxTestSubjectMultiClaw = prof.TestSubjectMultiClawCount;
                            }
                        }

                        if (prof.IsAeonglass)
                        {
                            snap.IsAeonglassPresent = true;
                            int wpLeft = 0;
                            try
                            {
                                object wpObj = LearnedValueStore.FindPowerExact(e, "WitheringPresencePower");
                                if (wpObj != null && _piWpDisplayAmount != null)
                                {
                                    object dispVal = _piWpDisplayAmount.GetValue(wpObj, null);
                                    if (dispVal is int) wpLeft = (int)dispVal;
                                }
                                if (wpLeft <= 0)
                                {
                                    wpLeft = LearnedValueStore.GetPowerAmountExact(e, "WITHERING_PRESENCE_POWER", "WitheringPresencePower");
                                }
                            }
                            catch (Exception exWp)
                            {
                                BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] WitheringPresence read failed: " + exWp.Message);
                            }
                            if (wpLeft > 0)
                            {
                                prof.WitheringPresenceCardsLeft = wpLeft;
                                if (snap.MinWitheringCardsLeft <= 0 || wpLeft < snap.MinWitheringCardsLeft)
                                {
                                    snap.MinWitheringCardsLeft = wpLeft;
                                }
                            }
                        }

                        MoveState nextDetMove;
                        if (TryResolveDeterministicFollowUpMove(e.Monster.NextMove, e.Monster.MoveStateMachine, out nextDetMove))
                        {
                            PopulateDeterministicIntentMetrics(nextDetMove, e, livingPlayersList, snap.LivingPlayers, prof);
                        }
                        else
                        {
                            prof.IsNextMoveDeterministic = false;
                            prof.NextMoveStateId = GetCurrentStateIdSafely(e.Monster.MoveStateMachine);
                        }

                        if (prof.IsKnowledgeDemon)
                        {
                            if (prof.KnowledgeDemonCurseCounter >= 3 || (prof.IsNextMoveDeterministic && prof.NextIsHeavyThreat))
                            {
                                snap.IsKnowledgeDemonHighPressure = true;
                            }
                        }

                        if (prof.IsQueen)
                        {
                            if (prof.QueenHasAmalgamDied || prof.QueenInEnrageCycle)
                            {
                                snap.IsQueenEnragedNext = true;
                            }
                            else if (prof.NextMoveStateId != null && prof.NextMoveStateId.IndexOf("ENRAGE", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                snap.IsQueenEnragedNext = true;
                            }
                        }

                        if (prof.IsAeonglass && prof.NextMoveStateId != null)
                        {
                            string aeonMove = prof.NextMoveStateId.ToUpperInvariant();
                            if (aeonMove.IndexOf("EYE_LASERS", StringComparison.Ordinal) >= 0)
                            {
                                prof.NextIsHeavyThreat = true;
                                prof.NextIsMultiHit = true;
                                snap.AnyDeterministicHeavyThreat = true;
                                snap.AnyMultiHitHeavyThreat = true;
                            }
                            else if (aeonMove.IndexOf("EBB", StringComparison.Ordinal) >= 0)
                            {
                                prof.NextIsHeavyThreat = true;
                                snap.AnyDeterministicHeavyThreat = true;
                            }
                            else if (aeonMove.IndexOf("INCREASING_INTENSITY", StringComparison.Ordinal) >= 0)
                            {
                                snap.IsAeonglassIntensityNext = true;
                            }
                        }

                        if (prof.IsCrusher || prof.IsRocket)
                        {
                            string kcCurMove = "";
                            try
                            {
                                if (e.Monster.NextMove != null && !string.IsNullOrEmpty(e.Monster.NextMove.StateId))
                                {
                                    kcCurMove = e.Monster.NextMove.StateId.ToUpperInvariant();
                                }
                            }
                            catch (Exception exKc)
                            {
                                BattleTraceRecorder.SafePrintErr("[AiTeammate][CrossTurn] KaiserCrab NextMove read failed: " + exKc.Message);
                            }
                            string kcNextMove = (prof.NextMoveStateId ?? "").ToUpperInvariant();
                            if (prof.IsRocket && (kcCurMove.IndexOf("CHARGE_UP", StringComparison.Ordinal) >= 0
                                || kcNextMove.IndexOf("ROCKET_CLAW", StringComparison.Ordinal) >= 0))
                            {
                                prof.IsKaiserCrabBurstNext = true;
                                prof.NextIsHeavyThreat = true;
                                snap.AnyDeterministicHeavyThreat = true;
                                snap.IsKaiserCrabBurstOrScalingNext = true;
                            }
                            if (kcCurMove.IndexOf("ADAPT", StringComparison.Ordinal) >= 0
                                || kcCurMove.IndexOf("CHARGE_UP", StringComparison.Ordinal) >= 0
                                || kcNextMove.IndexOf("ADAPT", StringComparison.Ordinal) >= 0
                                || kcNextMove.IndexOf("ENLARGING_STRIKE", StringComparison.Ordinal) >= 0)
                            {
                                prof.IsKaiserCrabScalingNext = true;
                                snap.IsKaiserCrabBurstOrScalingNext = true;
                            }
                        }
                    }

                    if (prof.IsNextMoveDeterministic)
                    {
                        if (prof.NextIsHeavyThreat)
                        {
                            snap.AnyDeterministicHeavyThreat = true;
                            if (prof.NextIsMultiHit) snap.AnyMultiHitHeavyThreat = true;
                        }
                        if (!prof.NextIsNonAttackTurn) allNonAttack = false;
                    }
                    else
                    {
                        allNonAttack = false;
                    }

                    indexMap[e] = profiles.Count;
                    profiles.Add(prof);
                }
            }

            snap.Profiles = profiles.ToArray();
            snap.ProfileIndexByEnemy = indexMap;
            snap.IsBoss = roomIsBoss || anyCoreBoss;
            snap.IsElite = !snap.IsBoss && (encounterIsElite || currentRoomIsElite);
            snap.IsBossOrElite = IsEncounterBossOrElitePure(encounterBossOrElite, currentRoomBossOrElite, anyCoreBoss);
            snap.AllLivingEnemiesNonAttackNextTurn = anyLiving && allNonAttack;
            snap.BaseTeamNextTurnDpr = EstimateTeamNextTurnDprPure(
                snap.LivingPlayers, snap.EstimatedAct, false, teamStrSum, maxEnemyPoison);
            return snap;
        }

        // ==================== PURE STATELESS SCORING FUNCTIONS ====================

        public static double EstimateTeamNextTurnDprPure(
            int livingPlayers,
            int estimatedAct,
            bool targetHasMultiTurnVuln,
            int teamStrengthSum,
            int enemyPoisonStacks)
        {
            int players = Math.Max(1, livingPlayers);
            double perPlayerBase = 13.0;
            if (estimatedAct >= 3) perPlayerBase = 25.0;
            else if (estimatedAct == 2) perPlayerBase = 18.0;

            double raw = players * perPlayerBase + Math.Max(0, teamStrengthSum) * 1.3;
            if (targetHasMultiTurnVuln) raw *= 1.25;
            if (enemyPoisonStacks > 0) raw += enemyPoisonStacks * 0.60;
            // Conservative cap to avoid inflating optimistic kill thresholds.
            return Math.Max(10.0, Math.Min(200.0, raw));
        }

        public static double EvaluateEnemyTtkStepPure(
            int preEffHp,
            int postEffHp,
            double teammatePlannedDmg,
            double teamNextTurnDpr,
            bool isBossOrElite,
            bool isNextMoveDeterministic,
            bool nextIsHeavyThreat,
            bool hasPendingRespawn)
        {
            return EvaluateEnemyTtkStepPure(
                preEffHp, postEffHp, preEffHp, teammatePlannedDmg, teamNextTurnDpr,
                isBossOrElite, isNextMoveDeterministic, nextIsHeavyThreat, hasPendingRespawn);
        }

        public static double EvaluateEnemyTtkStepPure(
            int preEffHp,
            int postEffHp,
            int enemyMaxHp,
            double teammatePlannedDmg,
            double teamNextTurnDpr,
            bool isBossOrElite,
            bool isNextMoveDeterministic,
            bool nextIsHeavyThreat,
            bool hasPendingRespawn)
        {
            if (teamNextTurnDpr <= 0.0) return 0.0;
            if (hasPendingRespawn)
            {
                // TestSubject with pending respawns is a phase-advance target, NOT a combat-ending kill.
                if (preEffHp > 0 && postEffHp <= 0) return 4.0;
                return 0.0;
            }

            if (postEffHp <= 0) return 0.0;
            int dmgDealt = preEffHp - postEffHp;
            double refMaxHp = Math.Max(enemyMaxHp, preEffHp);
            double minSubstantiveDmg = Math.Max(10.0, refMaxHp * 0.12);
            if (dmgDealt < minSubstantiveDmg) return 0.0;

            double threshold = teamNextTurnDpr * 0.90;
            double mate = Math.Max(0.0, teammatePlannedDmg);
            double preAdj = preEffHp - mate;
            double postAdj = postEffHp - mate;

            // Only credit crossing the 2-Turn TTK threshold after accounting for teammate planned damage.
            if (preAdj > threshold && postAdj <= threshold)
            {
                if (!isBossOrElite)
                {
                    return 2.5;
                }
                double bonus = 10.0;
                if (isNextMoveDeterministic && nextIsHeavyThreat)
                {
                    bonus *= 1.35;
                }
                return bonus;
            }
            return 0.0;
        }

        public static void EvaluateCrossTurnResourcesSplitPure(
            bool anyDeterministicHeavyThreat,
            bool allLivingNonAttackNextTurn,
            bool hasMultiHitHeavyThreat,
            int maxTestSubjectMultiClaw,
            int addedMultiTurnWeakCount,
            int addedPermStrLoss,
            bool actorHasBlockRetention,
            int surplusBlock,
            int simNextTurnBlock,
            int simNextTurnEnergy,
            bool happyFlowerNextTurnEnergy,
            int addedMultiTurnVulnCount,
            double simPowerInvestmentValue,
            int endPenNibCounter,
            bool isKnowledgeDemonHighPressure,
            bool isInsatiableSandpitUrgent,
            bool isQueenEnragedNext,
            out double offensiveAdj,
            out double defensiveAdj)
        {
            EvaluateCrossTurnResourcesSplitPure(
                anyDeterministicHeavyThreat, allLivingNonAttackNextTurn, hasMultiHitHeavyThreat,
                maxTestSubjectMultiClaw, addedMultiTurnWeakCount, addedPermStrLoss,
                actorHasBlockRetention, surplusBlock, simNextTurnBlock, simNextTurnEnergy,
                happyFlowerNextTurnEnergy, addedMultiTurnVulnCount, simPowerInvestmentValue,
                endPenNibCounter, isKnowledgeDemonHighPressure, isInsatiableSandpitUrgent,
                isQueenEnragedNext, false, out offensiveAdj, out defensiveAdj);
        }

        public static void EvaluateCrossTurnResourcesSplitPure(
            bool anyDeterministicHeavyThreat,
            bool allLivingNonAttackNextTurn,
            bool hasMultiHitHeavyThreat,
            int maxTestSubjectMultiClaw,
            int addedMultiTurnWeakCount,
            int addedPermStrLoss,
            bool actorHasBlockRetention,
            int surplusBlock,
            int simNextTurnBlock,
            int simNextTurnEnergy,
            bool happyFlowerNextTurnEnergy,
            int addedMultiTurnVulnCount,
            double simPowerInvestmentValue,
            int endPenNibCounter,
            bool isKnowledgeDemonHighPressure,
            bool isInsatiableSandpitUrgent,
            bool isQueenEnragedNext,
            bool isKaiserCrabBurstOrScalingNext,
            out double offensiveAdj,
            out double defensiveAdj)
        {
            offensiveAdj = 0.0;
            defensiveAdj = 0.0;

            if (anyDeterministicHeavyThreat || isKnowledgeDemonHighPressure)
            {
                if (addedMultiTurnWeakCount > 0)
                {
                    defensiveAdj += Math.Min(10.0, addedMultiTurnWeakCount * 4.5);
                }
                if (addedPermStrLoss > 0)
                {
                    double strMult = (hasMultiHitHeavyThreat || maxTestSubjectMultiClaw >= 3) ? 2.6 : 1.6;
                    if (maxTestSubjectMultiClaw >= 4) strMult += 0.6;
                    defensiveAdj += Math.Min(12.0, addedPermStrLoss * strMult);
                }
                if (actorHasBlockRetention && surplusBlock > 0)
                {
                    defensiveAdj += Math.Min(8.0, surplusBlock * 0.35);
                }
                if (simNextTurnBlock > 0)
                {
                    defensiveAdj += Math.Min(7.0, simNextTurnBlock * 0.45);
                }
                if (simNextTurnEnergy > 0)
                {
                    defensiveAdj += Math.Min(5.0, simNextTurnEnergy * 2.5);
                }
                if (happyFlowerNextTurnEnergy && surplusBlock >= 6 && actorHasBlockRetention)
                {
                    defensiveAdj += 2.0;
                }
            }

            if (allLivingNonAttackNextTurn)
            {
                if (addedMultiTurnVulnCount > 0)
                {
                    offensiveAdj += Math.Min(7.5, addedMultiTurnVulnCount * 3.5);
                }
                if (simPowerInvestmentValue > 0.0)
                {
                    offensiveAdj += Math.Min(6.0, simPowerInvestmentValue * 0.12);
                }
                if (endPenNibCounter == 9)
                {
                    offensiveAdj += 5.5;
                }
                if (simNextTurnBlock > 0)
                {
                    defensiveAdj -= Math.Min(5.0, simNextTurnBlock * 0.30);
                }
            }

            if (isInsatiableSandpitUrgent)
            {
                if (addedMultiTurnVulnCount > 0) offensiveAdj += 2.5;
                if (simNextTurnEnergy > 0) offensiveAdj += 2.0;
            }

            if (isQueenEnragedNext)
            {
                if (addedMultiTurnWeakCount > 0) defensiveAdj += 3.0;
                if (addedPermStrLoss > 0) defensiveAdj += Math.Min(4.0, addedPermStrLoss * 1.0);
            }

            if (isKaiserCrabBurstOrScalingNext)
            {
                if (addedMultiTurnWeakCount > 0) defensiveAdj += 3.5;
                if (addedPermStrLoss > 0) defensiveAdj += Math.Min(6.0, addedPermStrLoss * 1.8);
                if (simNextTurnBlock > 0) defensiveAdj += Math.Min(4.0, simNextTurnBlock * 0.25);
            }
        }

        public static double EvaluateCrossTurnResourcesPure(
            bool anyDeterministicHeavyThreat,
            bool allLivingNonAttackNextTurn,
            bool hasMultiHitHeavyThreat,
            int maxTestSubjectMultiClaw,
            int addedMultiTurnWeakCount,
            int addedPermStrLoss,
            bool actorHasBlockRetention,
            int surplusBlock,
            int simNextTurnBlock,
            int simNextTurnEnergy,
            bool happyFlowerNextTurnEnergy,
            int addedMultiTurnVulnCount,
            double simPowerInvestmentValue,
            int endPenNibCounter,
            bool isKnowledgeDemonHighPressure,
            bool isInsatiableSandpitUrgent,
            bool isQueenEnragedNext)
        {
            double off, def;
            EvaluateCrossTurnResourcesSplitPure(
                anyDeterministicHeavyThreat,
                allLivingNonAttackNextTurn,
                hasMultiHitHeavyThreat,
                maxTestSubjectMultiClaw,
                addedMultiTurnWeakCount,
                addedPermStrLoss,
                actorHasBlockRetention,
                surplusBlock,
                simNextTurnBlock,
                simNextTurnEnergy,
                happyFlowerNextTurnEnergy,
                addedMultiTurnVulnCount,
                simPowerInvestmentValue,
                endPenNibCounter,
                isKnowledgeDemonHighPressure,
                isInsatiableSandpitUrgent,
                isQueenEnragedNext,
                out off,
                out def);
            return off + def;
        }

        public static double ApplyTieredSafetyRedlineAndClampPure(
            double offensiveAdj,
            double defensiveAdj,
            int partySize,
            bool isObserverOnly,
            bool isBoss,
            bool isElite,
            double netHpLoss,
            double effectiveHp,
            double lethalIncomingPenalty)
        {
            if (isObserverOnly || partySize < 2) return 0.0;

            double off = offensiveAdj;
            double def = defensiveAdj;

            bool hardRedline = (netHpLoss >= effectiveHp)
                || (lethalIncomingPenalty > 0.0)
                || (effectiveHp > 0.0 && netHpLoss >= effectiveHp * 0.70);

            if (hardRedline)
            {
                // Absolute survival redline: never reward greedy cross-turn/TTK upside on lethal/near-lethal lines.
                if (off > 0.0) off = 0.0;
                if (def > 0.0) def = 0.0;
            }
            else if (netHpLoss > 0.0)
            {
                double offFactor;
                double defFactor;
                if (isBoss)
                {
                    offFactor = Clamp01(1.0 - netHpLoss / Math.Max(22.0, effectiveHp * 0.32));
                    defFactor = Clamp01(1.0 - netHpLoss / Math.Max(32.0, effectiveHp * 0.45));
                }
                else if (isElite)
                {
                    offFactor = Clamp01(1.0 - netHpLoss / 14.0);
                    defFactor = Clamp01(1.0 - netHpLoss / 24.0);
                }
                else
                {
                    // Normal fight: strictly preserve Sprint 3 convergence decay.
                    offFactor = Clamp01(1.0 - netHpLoss / 10.0);
                    defFactor = Clamp01(1.0 - netHpLoss / 20.0);
                }
                if (off > 0.0) off *= offFactor;
                if (def > 0.0) def *= defFactor;
            }

            double adj = off + def;
            bool isBossOrElite = isBoss || isElite;
            double lo = isBossOrElite ? BossEliteMinAdjustment : NormalMinAdjustment;
            double hi = isBossOrElite ? BossEliteMaxAdjustment : NormalMaxAdjustment;
            if (adj < lo) return lo;
            if (adj > hi) return hi;
            return adj;
        }

        public static void EvaluateBossEarlyScalingAndOverblockPure(
            int partySize,
            bool isObserverOnly,
            bool isBoss,
            int roundNumber,
            double simPowerInvestmentValue,
            double bossRemainingTotalHp,
            double teamNextTurnDpr,
            double netHpLoss,
            double effectiveHp,
            double lethalIncomingPenalty,
            int totalBlock,
            double remainingIncoming,
            bool actorHasBlockRetention,
            bool boardCleared,
            out double scalingBonus,
            out double overblockPenalty)
        {
            scalingBonus = 0.0;
            overblockPenalty = 0.0;
            if (isObserverOnly || partySize < 2 || !isBoss || boardCleared) return;

            if (roundNumber >= 1 && roundNumber <= 4
                && simPowerInvestmentValue > 0.0
                && lethalIncomingPenalty <= 0.0
                && effectiveHp > 0.0)
            {
                double postHp = effectiveHp - netHpLoss;
                if (netHpLoss < effectiveHp * 0.45 && postHp >= effectiveHp * 0.35)
                {
                    double estRemTurns = Math.Max(1.0, Math.Min(10.0, bossRemainingTotalHp / Math.Max(20.0, teamNextTurnDpr)));
                    double turnScale = Math.Max(0.4, Math.Min(1.5, estRemTurns / 4.0));
                    scalingBonus = Math.Min(14.0, simPowerInvestmentValue * 0.22 * turnScale);
                }
            }

            if (!actorHasBlockRetention && totalBlock > 0)
            {
                double excessBlk = (double)totalBlock - Math.Max(0.0, remainingIncoming);
                if (excessBlk > 12.0)
                {
                    overblockPenalty = Math.Min(8.0, (excessBlk - 12.0) * 0.35);
                }
            }
        }

        public static double EvaluateAeonglassWitheringFillerPenaltyPure(
            int partySize,
            bool isObserverOnly,
            int minWitheringCardsLeft,
            int simCardsPlayed,
            int totalSimDamage,
            int effectiveBlockGain,
            double simPowerInvestmentValue,
            bool boardCleared)
        {
            if (isObserverOnly || partySize < 2 || boardCleared) return 0.0;
            if (minWitheringCardsLeft == 1
                && simCardsPlayed > 0
                && totalSimDamage < 8
                && effectiveBlockGain < 6
                && simPowerInvestmentValue <= 0.0)
            {
                return 5.0;
            }
            return 0.0;
        }

        public static void EvaluateAeonglassZeroIncomingRushPure(
            int partySize,
            bool isObserverOnly,
            bool isAeonglassPresent,
            double remainingIncoming,
            int totalSimBlock,
            int baseBlock,
            int totalSimDamage,
            bool actorHasBlockRetention,
            bool boardCleared,
            out double extraOffBonus,
            out double extraOverblockPen)
        {
            extraOffBonus = 0.0;
            extraOverblockPen = 0.0;
            if (isObserverOnly || partySize < 2 || !isAeonglassPresent || boardCleared || remainingIncoming > 0.5)
            {
                return;
            }
            int gainedBlk = Math.Max(0, totalSimBlock - Math.Max(0, baseBlock));
            if (!actorHasBlockRetention && gainedBlk > 4)
            {
                extraOverblockPen = Math.Min(14.0, (gainedBlk - 4) * 0.55);
            }
            if (totalSimDamage > 0)
            {
                extraOffBonus = Math.Min(12.0, totalSimDamage * 0.14);
            }
        }

        public static double ComputeEnrage4PTerminalPenaltyPure(
            int partySize,
            bool isObserverOnly,
            int enrageSkillsPlayed,
            int totalAliveEnrageAmt,
            int livingPlayers,
            int enemyAttackingHitsThisTurn,
            bool isBossOrElite,
            bool savesImminentLethal,
            bool allEnrageEnemiesDead)
        {
            return ComputeEnrage4PTerminalPenaltyPure(
                partySize,
                isObserverOnly,
                enrageSkillsPlayed,
                enrageSkillsPlayed,
                totalAliveEnrageAmt,
                livingPlayers,
                enemyAttackingHitsThisTurn,
                isBossOrElite,
                savesImminentLethal,
                allEnrageEnemiesDead,
                0.0,
                0.0,
                0,
                false);
        }

        /// <summary>
        /// v1.6.2 PR-A4: 4P Beam Leaf Enrage penalty with defensive survival attenuation.
        /// Filler (non-blocking) Skills pay the full 4P Enrage tax; defensive Skills that block
        /// real incoming damage attenuate strongly (and drop to 0 under high crisis / Vulnerable)
        /// so 4P bots defend against TEST_SUBJECT instead of passing with unspent Energy.
        /// </summary>
        public static double ComputeEnrage4PTerminalPenaltyPure(
            int partySize,
            bool isObserverOnly,
            int enrageSkillsPlayed,
            int enrageFillerSkillsPlayed,
            int totalAliveEnrageAmt,
            int livingPlayers,
            int enemyAttackingHitsThisTurn,
            bool isBossOrElite,
            bool savesImminentLethal,
            bool allEnrageEnemiesDead,
            double blockedDamageGain,
            double preBlockUnblockedDamage,
            int actorHp,
            bool actorVulnerable)
        {
            if (isObserverOnly || partySize < 2) return 0.0;
            if (enrageSkillsPlayed <= 0 || totalAliveEnrageAmt <= 0 || savesImminentLethal || allEnrageEnemiesDead)
            {
                return 0.0;
            }
            int effPlayers = Math.Max(2, livingPlayers);
            double perSkill = totalAliveEnrageAmt * (effPlayers * 3.5 + Math.Max(0, enemyAttackingHitsThisTurn) * 2.5 + (isBossOrElite ? 6.0 : 3.0));

            int fillerSkills = Math.Max(0, Math.Min(enrageSkillsPlayed, enrageFillerSkillsPlayed));
            int defSkills = Math.Max(0, enrageSkillsPlayed - fillerSkills);

            double fillerPen = fillerSkills * perSkill;
            double defPen = 0.0;
            if (defSkills > 0)
            {
                if (preBlockUnblockedDamage <= 0.0 || blockedDamageGain <= 0.0)
                {
                    defPen = defSkills * perSkill;
                }
                else
                {
                    double blockCoverage = Math.Min(1.0, blockedDamageGain / Math.Max(1.0, preBlockUnblockedDamage));
                    bool highCrisis = (actorHp > 0 && preBlockUnblockedDamage >= actorHp * 0.30) || actorVulnerable;
                    if (highCrisis)
                    {
                        if (blockedDamageGain >= 8.0 || blockCoverage >= 0.40)
                        {
                            defPen = 0.0;
                        }
                        else
                        {
                            defPen = defSkills * perSkill * 0.15 * (1.0 - blockCoverage);
                        }
                    }
                    else
                    {
                        defPen = defSkills * perSkill * 0.60 * Math.Max(0.15, 1.0 - 0.75 * blockCoverage);
                    }
                }
            }
            return Math.Min(300.0, fillerPen + defPen);
        }

        public static double ApplySplitSafetyRedlineAndClampPure(
            double offensiveAdj,
            double defensiveAdj,
            int partySize,
            bool isObserverOnly,
            bool isBossOrElite,
            double netHpLoss,
            double effectiveHp,
            double lethalIncomingPenalty)
        {
            if (isObserverOnly || partySize < 2) return 0.0;

            double off = offensiveAdj;
            double def = defensiveAdj;

            bool hardRedline = (netHpLoss >= effectiveHp)
                || (lethalIncomingPenalty > 0.0)
                || (effectiveHp > 0.0 && netHpLoss >= effectiveHp * 0.70);

            if (hardRedline)
            {
                // Absolute survival redline: never reward greedy cross-turn/TTK upside on lethal/near-lethal lines.
                if (off > 0.0) off = 0.0;
                if (def > 0.0) def = 0.0;
            }
            else if (netHpLoss > 0.0)
            {
                double offFactor = Clamp01(1.0 - netHpLoss / 10.0);
                double defFactor = Clamp01(1.0 - netHpLoss / 20.0);
                if (off > 0.0) off *= offFactor;
                if (def > 0.0) def *= defFactor;
            }

            double adj = off + def;
            double lo = isBossOrElite ? BossEliteMinAdjustment : NormalMinAdjustment;
            double hi = isBossOrElite ? BossEliteMaxAdjustment : NormalMaxAdjustment;
            if (adj < lo) return lo;
            if (adj > hi) return hi;
            return adj;
        }

        public static double ApplySafetyRedlineAndClampPure(
            double rawAdj,
            int partySize,
            bool isObserverOnly,
            double netHpLoss,
            double effectiveHp,
            double lethalIncomingPenalty)
        {
            return ApplySplitSafetyRedlineAndClampPure(
                rawAdj, 0.0, partySize, isObserverOnly, true, netHpLoss, effectiveHp, lethalIncomingPenalty);
        }

        /// <summary>
        /// Zero-reflection terminal evaluator called from P2DecisionEngine.EvaluateTerminalBeamScore.
        /// </summary>
        public static double EvaluateLiveTerminalAdjustment(
            CombatState cs,
            Player actor,
            LearnedValueStore.SimCombatOverlay sim,
            CrossTurnRootSnapshot snap,
            int baseBlk,
            int totalBlk,
            double remainingIncoming,
            double netHpLoss,
            double effectiveHp,
            double lethalIncomingPenalty,
            bool boardCleared)
        {
            bool isObs = ObserverMode.IsObserverOnlyActive();
            if (isObs || cs == null || cs.Players == null || cs.Players.Count < 2 || snap == null || !snap.IsActive)
            {
                return 0.0;
            }
            if (sim == null || snap.Profiles == null || snap.Profiles.Length == 0)
            {
                return 0.0;
            }

            bool hasPendingRespawnAny = false;
            for (int ri = 0; ri < snap.Profiles.Length; ri++)
            {
                if (snap.Profiles[ri] != null && snap.Profiles[ri].HasPendingRespawn)
                {
                    hasPendingRespawnAny = true;
                    break;
                }
            }
            if (boardCleared && !hasPendingRespawnAny)
            {
                return 0.0;
            }

            ulong selfNetId = (actor != null) ? actor.NetId : 0UL;
            double offensiveAdj = 0.0;
            double defensiveAdj = 0.0;
            int addedMultiWeak = 0;
            int addedMultiVuln = 0;
            int addedPermStrLoss = 0;
            double bossRemainingTotalHp = 0.0;
            int totalSimDamage = 0;

            for (int i = 0; i < snap.Profiles.Length; i++)
            {
                EnemyNextTurnProfile prof = snap.Profiles[i];
                if (prof == null || prof.EnemyRef == null) continue;

                int addedSimBlk = 0;
                if (sim.HasSimEnemyAddedBlock)
                {
                    sim.SimEnemyAddedBlock.TryGetValue(prof.EnemyRef, out addedSimBlk);
                }
                int extraDmg = 0;
                if (sim.HasSimExtraDamage)
                {
                    sim.SimExtraDamage.TryGetValue(prof.EnemyRef, out extraDmg);
                }
                totalSimDamage += Math.Max(0, extraDmg);
                int postEffHp = prof.PreEffHp + Math.Max(0, addedSimBlk) - Math.Max(0, extraDmg);
                if (postEffHp > 0)
                {
                    bossRemainingTotalHp += postEffHp;
                }

                double teammatePlannedDmg = CoopIntentBlackboard5_320.GetTeammatePlannedDamageForEnemyPure(selfNetId, prof.EnemyKey);
                bool addedVulnHere = sim.HasSimAddedVulnerable && sim.SimAddedVulnerable.Contains(prof.EnemyRef);
                bool hasMultiVuln = (prof.PreVulnStacks >= 2) || (addedVulnHere && prof.PreVulnStacks >= 1);
                double enemyDpr = snap.BaseTeamNextTurnDpr;
                if (hasMultiVuln) enemyDpr *= 1.25;
                if (prof.PrePoisonStacks > 0) enemyDpr += Math.Min(25.0, prof.PrePoisonStacks * 0.6);

                offensiveAdj += EvaluateEnemyTtkStepPure(
                    prof.PreEffHp,
                    postEffHp,
                    prof.MaxHp,
                    teammatePlannedDmg,
                    enemyDpr,
                    prof.IsBossOrElite,
                    prof.IsNextMoveDeterministic,
                    prof.NextIsHeavyThreat,
                    prof.HasPendingRespawn);

                if (postEffHp > 0 || prof.HasPendingRespawn)
                {
                    if (sim.HasSimAddedWeak && sim.SimAddedWeak.Contains(prof.EnemyRef))
                    {
                        addedMultiWeak++;
                    }
                    if (addedVulnHere)
                    {
                        addedMultiVuln++;
                    }
                    if (sim.HasSimEnemyPermStrengthLoss)
                    {
                        int sl = 0;
                        if (sim.SimEnemyPermStrengthLoss.TryGetValue(prof.EnemyRef, out sl) && sl > 0)
                        {
                            addedPermStrLoss += sl;
                        }
                    }
                }
            }

            int surplusBlock = Math.Max(0, totalBlk - (int)Math.Ceiling(Math.Max(0.0, remainingIncoming)));
            int endPenNib = -1;
            if (snap.ActorHasPenNib)
            {
                int atkDelta = Math.Max(0, sim.SimAttacksPlayedThisTurn - sim.SimRootAttacksPlayedThisTurn);
                endPenNib = ((snap.ActorRootPenNibCounter + atkDelta) % 10 + 10) % 10;
            }

            double resOff, resDef;
            EvaluateCrossTurnResourcesSplitPure(
                snap.AnyDeterministicHeavyThreat,
                snap.AllLivingEnemiesNonAttackNextTurn,
                snap.AnyMultiHitHeavyThreat,
                snap.MaxTestSubjectMultiClaw,
                addedMultiWeak,
                addedPermStrLoss,
                snap.ActorHasBlockRetention,
                surplusBlock,
                Math.Max(0, sim.SimNextTurnBlock),
                Math.Max(0, sim.SimNextTurnEnergy),
                snap.ActorHappyFlowerNextTurnEnergy,
                addedMultiVuln,
                sim.SimPowerInvestmentValue,
                endPenNib,
                snap.IsKnowledgeDemonHighPressure,
                snap.IsInsatiableSandpitUrgent,
                snap.IsQueenEnragedNext,
                snap.IsKaiserCrabBurstOrScalingNext,
                out resOff,
                out resDef);
            offensiveAdj += resOff;
            defensiveAdj += resDef;

            if (snap.IsAeonglassIntensityNext)
            {
                if (addedMultiVuln > 0) offensiveAdj += 3.5;
                if (sim.SimNextTurnEnergy > 0) offensiveAdj += 2.0;
            }
            int effBlkGain = Math.Max(0, Math.Min(totalBlk, (int)Math.Ceiling(Math.Max(0.0, remainingIncoming))) - Math.Max(0, baseBlk));
            double witherFillerPen = EvaluateAeonglassWitheringFillerPenaltyPure(
                cs.Players.Count,
                isObs,
                snap.MinWitheringCardsLeft,
                sim.SimCardsPlayedThisTurn,
                totalSimDamage,
                effBlkGain,
                sim.SimPowerInvestmentValue,
                boardCleared);
            if (witherFillerPen > 0.0)
            {
                defensiveAdj -= witherFillerPen;
            }

            double bossScalingBonus;
            double bossOverblockPen;
            EvaluateBossEarlyScalingAndOverblockPure(
                cs.Players.Count,
                isObs,
                snap.IsBoss,
                cs.RoundNumber,
                sim.SimPowerInvestmentValue,
                bossRemainingTotalHp,
                snap.BaseTeamNextTurnDpr,
                netHpLoss,
                effectiveHp,
                lethalIncomingPenalty,
                totalBlk,
                remainingIncoming,
                snap.ActorHasBlockRetention,
                boardCleared,
                out bossScalingBonus,
                out bossOverblockPen);
            offensiveAdj += bossScalingBonus;
            defensiveAdj -= bossOverblockPen;

            double aeonZeroOff;
            double aeonZeroOverblkPen;
            EvaluateAeonglassZeroIncomingRushPure(
                cs.Players.Count,
                isObs,
                snap.IsAeonglassPresent,
                remainingIncoming,
                totalBlk,
                baseBlk,
                totalSimDamage,
                snap.ActorHasBlockRetention,
                boardCleared,
                out aeonZeroOff,
                out aeonZeroOverblkPen);
            offensiveAdj += aeonZeroOff;
            defensiveAdj -= aeonZeroOverblkPen;

            return ApplyTieredSafetyRedlineAndClampPure(
                offensiveAdj,
                defensiveAdj,
                cs.Players.Count,
                isObs,
                snap.IsBoss,
                snap.IsElite,
                netHpLoss,
                effectiveHp,
                lethalIncomingPenalty);
        }

        /// <summary>
        /// Discrete hash buckets for P2DecisionEngine.BuildBeamStateHash (zero reflection, zero floats).
        /// Tightly bounded: normal fights always return (0, 0); Boss/Elite fights use at most
        /// 1 bit for TTK cross + 2 bits for heavy-threat mitigation (max 4 mitigation buckets).
        /// </summary>
        public static void ComputeBeamHashBuckets(
            CrossTurnRootSnapshot snap,
            LearnedValueStore.SimCombatOverlay sim,
            out int ttkCrossCount,
            out int mitigationMask)
        {
            ttkCrossCount = 0;
            mitigationMask = 0;
            if (snap == null || !snap.IsActive || !snap.IsBossOrElite || sim == null || snap.Profiles == null) return;

            double threshold = snap.BaseTeamNextTurnDpr * 0.90;
            bool hasWeakOrPermStr = false;

            for (int i = 0; i < snap.Profiles.Length; i++)
            {
                EnemyNextTurnProfile prof = snap.Profiles[i];
                if (prof == null || prof.EnemyRef == null) continue;
                int addedSimBlk = 0;
                if (sim.HasSimEnemyAddedBlock)
                {
                    sim.SimEnemyAddedBlock.TryGetValue(prof.EnemyRef, out addedSimBlk);
                }
                int extraDmg = 0;
                if (sim.HasSimExtraDamage)
                {
                    sim.SimExtraDamage.TryGetValue(prof.EnemyRef, out extraDmg);
                }
                int postEffHp = prof.PreEffHp + Math.Max(0, addedSimBlk) - Math.Max(0, extraDmg);
                int dmgDealt = prof.PreEffHp - postEffHp;
                double minSubstantiveDmg = Math.Max(10.0, Math.Max(prof.MaxHp, prof.PreEffHp) * 0.12);
                if (!prof.HasPendingRespawn && postEffHp > 0 && dmgDealt >= minSubstantiveDmg
                    && prof.PreEffHp > threshold && postEffHp <= threshold)
                {
                    ttkCrossCount = 1;
                }
                if (!hasWeakOrPermStr)
                {
                    if (sim.HasSimAddedWeak && sim.SimAddedWeak.Contains(prof.EnemyRef))
                    {
                        hasWeakOrPermStr = true;
                    }
                    else if (sim.HasSimEnemyPermStrengthLoss)
                    {
                        int sl = 0;
                        if (sim.SimEnemyPermStrengthLoss.TryGetValue(prof.EnemyRef, out sl) && sl > 0)
                        {
                            hasWeakOrPermStr = true;
                        }
                    }
                }
            }

            if (snap.AnyDeterministicHeavyThreat || snap.IsKnowledgeDemonHighPressure)
            {
                if (hasWeakOrPermStr) mitigationMask |= 1;
                if (sim.SimNextTurnBlock > 0 || sim.SimNextTurnEnergy > 0
                    || (snap.ActorHasBlockRetention && sim.SimActorBlock > 0))
                {
                    mitigationMask |= 2;
                }
            }
        }
    }
}
