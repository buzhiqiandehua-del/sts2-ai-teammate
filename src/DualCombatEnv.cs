using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.ValueProps;

namespace AiTeammate
{
    public class DualEnvAction
    {
        public string Kind = "end_turn"; // "play_card" | "use_potion" | "end_turn"
        public int Actor = 0;
        public int HandIndex = -1;
        public int PotionSlot = -1;
        public int TargetEnemyIndex = -1;
    }

    public class DualEnvLegalAction
    {
        public string Kind;
        public int Actor;
        public int HandIndex = -1;
        public int PotionSlot = -1;
        public int TargetEnemyIndex = -1;
        public string CardId;
        public string CardName;
        public string CardType;
        public int EnergyCost;
        public string TargetType;
        public string PotionId;
    }

    public class DualEnvPlayerSnapshot
    {
        public int ActorIndex;
        public string ActorName;
        public ulong NetId;
        public string CharacterId;
        public int Hp;
        public int MaxHp;
        public int Block;
        public int Energy;
        public int Stars;
        public bool IsAlive;
        public int DrawCount;
        public int DiscardCount;
        public int ExhaustCount;
        public List<string> HandCards = new List<string>();
        public List<string> PotionIds = new List<string>();
        public List<string> Powers = new List<string>();
    }

    public class DualEnvEnemySnapshot
    {
        public int Index;
        public string Id;
        public string Name;
        public int Hp;
        public int MaxHp;
        public int Block;
        public bool IsAlive;
        public string Intent;
        public int IntentDamage;
        public int IntentHits;
        public List<string> Powers = new List<string>();
    }

    public class DualEnvStateSnapshot
    {
        public int RoundNumber;
        public int ActiveActor;
        public bool[] PlayerEndedTurn;
        public string TerminalStatus;
        public int StepCount;
        public bool HasRisk;
        public List<DualEnvPlayerSnapshot> Players = new List<DualEnvPlayerSnapshot>();
        public List<DualEnvEnemySnapshot> Enemies = new List<DualEnvEnemySnapshot>();
    }

    public class DualEnvStepResult
    {
        public bool Ok;
        public string Error;
        public bool Done;
        public string TerminalStatus;
        public int RoundNumber;
        public int ActiveActor;
        public int StepCount;
        public double StepMs;
        public string StateJson;
        public string LegalActionsJson;
        public List<string> RiskWarnings = new List<string>();
    }

    public interface IDualSimBackend
    {
        int PlayerCount { get; }
        int RoundNumber { get; }
        bool IsPlayerAlive(int actor);
        bool IsCombatWin();
        bool IsCombatDefeat();
        bool HasPredictionRisk();
        List<DualEnvLegalAction> GetLegalActions(int actor);
        bool TryPlayCard(int actor, int handIndex, int targetEnemyIndex, out string error);
        bool TryUsePotion(int actor, int potionSlot, int targetEnemyIndex, out string error);
        void FinishAllPlayersTurnAndRollover(out string error);
        DualEnvStateSnapshot CaptureSnapshot(int roundNumber, int activeActor, bool[] playerEndedTurn, string terminalStatus, int stepCount);
        IDualSimBackend Fork();
    }

    public class CombatSolverDualSimBackend : IDualSimBackend
    {
        private readonly object _simulator;
        private readonly object _simState;
        private readonly object _simulatedCombat;
        private readonly List<Player> _players;
        private readonly List<Creature> _rootEnemies;
        private readonly int[] _lastObservedIntentDmg;
        private readonly int[] _lastObservedIntentHits;

        // Cached reflection metadata
        private static readonly object _metaLock = new object();
        private static bool _metaInit = false;
        private static Assembly _csAsm;
        private static Type _cpsType;
        private static Type _scsType;
        private static PropertyInfo _cpsStateProp;
        private static PropertyInfo _cpsIsInProgressProp;
        private static PropertyInfo _cpsIsAboutToLoseProp;
        private static PropertyInfo _cpsHasRiskProp;
        private static MethodInfo _cpsForkMethod;
        private static MethodInfo _cpsCanPlay1Method;
        private static MethodInfo _cpsManualPlayMethod;
        private static MethodInfo _cpsManualUseMethod;
        private static MethodInfo _cpsDrawIntMethod;
        private static MethodInfo _cpsCheckWinMethod;
        private static MethodInfo _cpsIsCombatEndingMethod;

        private static PropertyInfo _simStateCombatStateProp;
        private static PropertyInfo _simStateEnemiesProp;
        private static MethodInfo _simStateGetPlayerCombatState;
        private static MethodInfo _simStateGetCreature;

        private static MethodInfo _scsGetPlayerTurnNumber;
        private static MethodInfo _scsAdvancePlayerTurn;
        private static MethodInfo _scsBeginSideTurn;
        private static MethodInfo _scsSnapshotPowerAmounts;
        private static MethodInfo _scsShouldClearBlock;
        private static MethodInfo _scsConsumeEnergyNextTurn;
        private static MethodInfo _scsPrepareBeforeHandDraw;
        private static MethodInfo _scsGetMaxHandSize;
        private static MethodInfo _scsTriggerAfterPlayerTurnStart;
        private static MethodInfo _scsTriggerSideTurnStart;
        private static MethodInfo _scsTriggerAutoPrePlayEarly;
        private static MethodInfo _scsCommitHistoryCourseTurn;
        private static MethodInfo _scsNormalizeWithers;
        private static MethodInfo _scsNormalizeAfflictions;
        private static MethodInfo _scsCountEtherealInHand;
        private static MethodInfo _scsGetPotionAtSlot;
        private static MethodInfo _scsIsPotionAvailable;
        private static MethodInfo _scsCanPerformMonsterMove;
        private static MethodInfo _scsCurrentMonsterMove;
        private static MethodInfo _scsConsumeStunNextMove;
        private static MethodInfo _scsTryConsumeForcedMove;
        private static MethodInfo _scsAdjustMonsterMoveDamage;
        private static MethodInfo _scsPrepareMonsterMovesNextRound;
        private static MethodInfo _scsEffectivePowersMethod;
        private static PropertyInfo _scsRoundNumberProp;
        private static PropertyInfo _scsCurrentSideProp;
        private static PropertyInfo _scsEnemiesProp;
        private static PropertyInfo _scsKnownEnemiesProp;
        private static PropertyInfo _scsBattlewornTimedOutProp;

        private static MethodInfo _pteRunPhaseOne;
        private static MethodInfo _pteRunPhaseTwo;
        private static MethodInfo _cpsTriggerPoison;
        private static MethodInfo _cpsTriggerEnemySideTurnEnd;
        private static MethodInfo _cpsTriggerAfterBlockCleared;
        private static MethodInfo _cpsApplyEnemyDeathPowers;
        private static MethodInfo _cpsFlushHandAtTurnEnd;
        private static MethodInfo _mmsDamagePlayer;
        private static MethodInfo _mmeApplyBeforeAttack;
        private static MethodInfo _mmeApply;
        private static MethodInfo _hmBeforeSideTurnStart;
        private static MethodInfo _hmShouldTakeExtraTurn;
        private static MethodInfo _trsTriggerBeforeSideTurnStart;
        private static MethodInfo _trsTriggerAfterEnergyReset;
        private static MethodInfo _trsTriggerAfterEnergyResetLate;
        private static MethodInfo _tpsTriggerBeforeSideTurnStart;
        private static MethodInfo _ppsShouldResetEnergy;
        private static MethodInfo _ppsTriggerAfterPreventBlockClear;
        private static MethodInfo _persPowerGetModifiedMaxEnergy;
        private static MethodInfo _persPowerConsumeModifiedHandDraw;
        private static MethodInfo _persPowerTriggerAfterEnergyReset;
        private static MethodInfo _elsTriggerAfterTurnStartOrbs;
        private static MethodInfo _olsTriggerBeforeTurnEnd;
        private static MethodInfo _plsResolvePowerChanges;
        private static MethodInfo _tpsCompensateHistory;
        private static MethodInfo _scsBeginActionChoicesCursor;
        private static MethodInfo _scsEndActionChoices;
        private static MethodInfo _ccsBuildAutoPolicyChoice;
        private static PropertyInfo _reqSpecProp;
        private static PropertyInfo _reqEffectProp;
        private static PropertyInfo _reqSourcePileProp;
        private static PropertyInfo _reqSourceIdProp;
        private static PropertyInfo _reqContextIdProp;
        private static PropertyInfo _reqTimingProp;
        private static ConstructorInfo _pccCtor;
        private static object _emptyPlanCardTokenList;
        private static object _autoChoiceCursor;
        private static Type _processedDeathSetElemType;

        public static CombatSolverDualSimBackend CreateFromLiveCombat(CombatState combatState)
        {
            if (combatState == null) throw new ArgumentNullException("combatState");
            EnsureMetadataInitialized();
            if (_cpsType == null) throw new InvalidOperationException("CombatPredictionSimulator type not found in loaded CombatSolver assembly.");

            List<Player> players = new List<Player>();
            if (combatState.Players != null)
            {
                for (int i = 0; i < combatState.Players.Count; i++)
                {
                    if (combatState.Players[i] != null) players.Add(combatState.Players[i]);
                }
            }
            if (players.Count == 0) throw new InvalidOperationException("CombatState contains no players.");

            List<Creature> enemies = new List<Creature>();
            if (combatState.Enemies != null)
            {
                for (int i = 0; i < combatState.Enemies.Count; i++)
                {
                    if (combatState.Enemies[i] != null) enemies.Add(combatState.Enemies[i]);
                }
            }

            object oldOverride = CombatSolverInsurancePatches.ActiveSimPlayerOverride;
            try
            {
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = players[0];
                object forkedSim = null;
                Type snapType = _csAsm != null ? _csAsm.GetType("CombatSolver.CombatRootSnapshot") : null;
                MethodInfo mCapture = snapType != null ? snapType.GetMethod("Capture", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(CombatState), typeof(bool) }, null) : null;
                MethodInfo mForkSim = snapType != null ? snapType.GetMethod("ForkSimulator", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) : null;
                if (mCapture != null && mForkSim != null)
                {
                    object rootSnap = null;
                    try
                    {
                        rootSnap = mCapture.Invoke(null, new object[] { combatState, false });
                    }
                    catch (TargetInvocationException tie)
                    {
                        Exception inner = tie.InnerException ?? (Exception)tie;
                        throw new InvalidOperationException("CombatRootSnapshot.Capture failed: " + inner.GetType().Name + ": " + inner.Message, inner);
                    }
                    if (rootSnap == null)
                    {
                        throw new InvalidOperationException("CombatRootSnapshot.Capture returned null for 2P live combat.");
                    }
                    forkedSim = mForkSim.Invoke(rootSnap, null);
                }
                else
                {
                    ConstructorInfo ctor = _cpsType.GetConstructor(new Type[] { typeof(ICombatState) });
                    if (ctor == null) throw new MissingMethodException("CombatPredictionSimulator..ctor(ICombatState)");
                    object rootSim = ctor.Invoke(new object[] { combatState });
                    forkedSim = _cpsForkMethod.Invoke(rootSim, null);
                }
                return new CombatSolverDualSimBackend(forkedSim, players, enemies, null, null);
            }
            finally
            {
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = oldOverride;
            }
        }

        private CombatSolverDualSimBackend(
            object simulator,
            List<Player> players,
            List<Creature> rootEnemies,
            int[] prevIntentDmg,
            int[] prevIntentHits)
        {
            _simulator = simulator;
            _simState = _cpsStateProp != null ? _cpsStateProp.GetValue(_simulator, null) : null;
            _simulatedCombat = (_simState != null && _simStateCombatStateProp != null) ? _simStateCombatStateProp.GetValue(_simState, null) : null;
            _players = players;
            _rootEnemies = rootEnemies;
            int enemyCount = rootEnemies != null ? rootEnemies.Count : 0;
            _lastObservedIntentDmg = new int[Math.Max(1, enemyCount)];
            _lastObservedIntentHits = new int[Math.Max(1, enemyCount)];
            if (prevIntentDmg != null) Array.Copy(prevIntentDmg, _lastObservedIntentDmg, Math.Min(prevIntentDmg.Length, _lastObservedIntentDmg.Length));
            if (prevIntentHits != null) Array.Copy(prevIntentHits, _lastObservedIntentHits, Math.Min(prevIntentHits.Length, _lastObservedIntentHits.Length));
        }

        public int PlayerCount
        {
            get { return _players.Count; }
        }

        public int RoundNumber
        {
            get
            {
                try
                {
                    if (_simulatedCombat != null && _scsRoundNumberProp != null)
                    {
                        return Convert.ToInt32(_scsRoundNumberProp.GetValue(_simulatedCombat, null));
                    }
                }
                catch { }
                return 1;
            }
        }

        private object GetPlayerSimCombat(int actor)
        {
            if (actor < 0 || actor >= _players.Count || _simState == null || _simStateGetPlayerCombatState == null) return null;
            return _simStateGetPlayerCombatState.Invoke(_simState, new object[] { _players[actor] });
        }

        private object GetSimCreature(Creature c)
        {
            if (c == null || _simState == null || _simStateGetCreature == null) return null;
            try { return _simStateGetCreature.Invoke(_simState, new object[] { c }); }
            catch { return null; }
        }

        private IList<Creature> GetCurrentEnemies()
        {
            var result = new List<Creature>();
            try
            {
                IEnumerable list = (_simulatedCombat != null && _scsEnemiesProp != null)
                    ? (_scsEnemiesProp.GetValue(_simulatedCombat, null) as IEnumerable)
                    : null;
                if (list == null && _simState != null && _simStateEnemiesProp != null)
                {
                    list = _simStateEnemiesProp.GetValue(_simState, null) as IEnumerable;
                }
                if (list != null)
                {
                    foreach (object o in list)
                    {
                        Creature c = o as Creature;
                        if (c != null) result.Add(c);
                    }
                }
            }
            catch { }
            if (result.Count == 0 && _rootEnemies != null)
            {
                result.AddRange(_rootEnemies);
            }
            return result;
        }

        public bool IsPlayerAlive(int actor)
        {
            if (actor < 0 || actor >= _players.Count) return false;
            Player p = _players[actor];
            if (p == null || p.Creature == null) return false;
            object sc = GetSimCreature(p.Creature);
            if (sc == null) return p.Creature.IsAlive;
            return ReadBoolProp(sc, "IsAlive", ReadIntProp(sc, "CurrentHp", 0) > 0);
        }

        private bool IsCreatureAlive(Creature c)
        {
            if (c == null) return false;
            object sc = GetSimCreature(c);
            if (sc == null) return false;
            return ReadBoolProp(sc, "IsAlive", ReadIntProp(sc, "CurrentHp", 0) > 0);
        }

        public bool IsCombatWin()
        {
            try
            {
                var enemies = GetCurrentEnemies();
                if (enemies.Count > 0)
                {
                    bool anyAlive = false;
                    for (int i = 0; i < enemies.Count; i++)
                    {
                        if (IsCreatureAlive(enemies[i])) { anyAlive = true; break; }
                    }
                    if (!anyAlive) return true;
                }
                if (_cpsIsInProgressProp != null && _cpsIsAboutToLoseProp != null)
                {
                    bool inProg = Convert.ToBoolean(_cpsIsInProgressProp.GetValue(_simulator, null));
                    bool losing = Convert.ToBoolean(_cpsIsAboutToLoseProp.GetValue(_simulator, null));
                    if (!inProg && !losing) return true;
                }
            }
            catch { }
            return false;
        }

        public bool IsCombatDefeat()
        {
            try
            {
                if (_cpsIsAboutToLoseProp != null && Convert.ToBoolean(_cpsIsAboutToLoseProp.GetValue(_simulator, null)))
                {
                    return true;
                }
                for (int i = 0; i < _players.Count; i++)
                {
                    if (IsPlayerAlive(i)) return false;
                }
                return true;
            }
            catch { return false; }
        }

        public bool HasPredictionRisk()
        {
            try
            {
                if (_cpsHasRiskProp != null)
                {
                    return Convert.ToBoolean(_cpsHasRiskProp.GetValue(_simulator, null));
                }
            }
            catch { }
            return false;
        }

        public IDualSimBackend Fork()
        {
            object oldOverride = CombatSolverInsurancePatches.ActiveSimPlayerOverride;
            try
            {
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = _players.Count > 0 ? _players[0] : null;
                object forked = _cpsForkMethod.Invoke(_simulator, null);
                var clonedEnemies = new List<Creature>(_rootEnemies != null ? _rootEnemies.Count : 0);
                if (_rootEnemies != null) clonedEnemies.AddRange(_rootEnemies);
                return new CombatSolverDualSimBackend(forked, new List<Player>(_players), clonedEnemies, _lastObservedIntentDmg, _lastObservedIntentHits);
            }
            finally
            {
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = oldOverride;
            }
        }

        public List<DualEnvLegalAction> GetLegalActions(int actor)
        {
            var list = new List<DualEnvLegalAction>();
            if (actor < 0 || actor >= _players.Count || !IsPlayerAlive(actor)) return list;

            Player player = _players[actor];
            object pCombat = GetPlayerSimCombat(actor);
            if (pCombat == null) return list;

            object oldOverride = CombatSolverInsurancePatches.ActiveSimPlayerOverride;
            try
            {
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = player;
                var enemies = GetCurrentEnemies();
                List<int> aliveEnemyIndices = new List<int>();
                for (int e = 0; e < enemies.Count; e++)
                {
                    if (IsCreatureAlive(enemies[e])) aliveEnemyIndices.Add(e);
                }

                // Hand cards
                object handPile = ReadPropValue(pCombat, "Hand");
                IEnumerable handCards = handPile != null ? (ReadPropValue(handPile, "Cards") as IEnumerable) : null;
                if (handCards != null && _cpsCanPlay1Method != null)
                {
                    int hIdx = 0;
                    foreach (object predCard in handCards)
                    {
                        if (predCard != null)
                        {
                            bool canPlay = false;
                            try { canPlay = Convert.ToBoolean(_cpsCanPlay1Method.Invoke(_simulator, new object[] { predCard })); }
                            catch { canPlay = false; }

                            if (canPlay)
                            {
                                CardModel preview = ReadPropValue(predCard, "Preview") as CardModel;
                                string cid = preview != null ? (preview.Id + "+" + preview.CurrentUpgradeLevel) : "unknown+0";
                                string cname = preview != null ? preview.Title : cid;
                                string ctype = preview != null ? preview.Type.ToString() : "";
                                int cost = ReadCardCost(preview);
                                TargetType tt = preview != null ? preview.TargetType : TargetType.None;
                                if (tt == TargetType.AnyEnemy)
                                {
                                    for (int k = 0; k < aliveEnemyIndices.Count; k++)
                                    {
                                        list.Add(new DualEnvLegalAction
                                        {
                                            Kind = "play_card",
                                            Actor = actor,
                                            HandIndex = hIdx,
                                            TargetEnemyIndex = aliveEnemyIndices[k],
                                            CardId = cid,
                                            CardName = cname,
                                            CardType = ctype,
                                            EnergyCost = cost,
                                            TargetType = tt.ToString()
                                        });
                                    }
                                }
                                else
                                {
                                    list.Add(new DualEnvLegalAction
                                    {
                                        Kind = "play_card",
                                        Actor = actor,
                                        HandIndex = hIdx,
                                        TargetEnemyIndex = -1,
                                        CardId = cid,
                                        CardName = cname,
                                        CardType = ctype,
                                        EnergyCost = cost,
                                        TargetType = tt.ToString()
                                    });
                                }
                            }
                        }
                        hIdx++;
                    }
                }

                // Potions
                if (_simulatedCombat != null && _scsGetPotionAtSlot != null && _scsIsPotionAvailable != null)
                {
                    int slots = Math.Max(0, player.MaxPotionCount);
                    if (slots == 0 && player.PotionSlots != null) slots = player.PotionSlots.Count;
                    for (int slot = 0; slot < slots; slot++)
                    {
                        bool avail = false;
                        try { avail = Convert.ToBoolean(_scsIsPotionAvailable.Invoke(_simulatedCombat, new object[] { player, slot })); }
                        catch { avail = false; }
                        if (!avail) continue;

                        PotionModel pot = _scsGetPotionAtSlot.Invoke(_simulatedCombat, new object[] { player, slot }) as PotionModel;
                        if (pot == null) continue;
                        if (pot.Usage == MegaCrit.Sts2.Core.Entities.Potions.PotionUsage.Automatic ||
                            pot.Usage == MegaCrit.Sts2.Core.Entities.Potions.PotionUsage.None)
                        {
                            continue;
                        }
                        if (!pot.PassesCustomUsabilityCheck) continue;

                        if (pot.TargetType == TargetType.AnyEnemy)
                        {
                            for (int k = 0; k < aliveEnemyIndices.Count; k++)
                            {
                                Creature targetE = enemies[aliveEnemyIndices[k]];
                                if (pot.IsValidTarget(targetE))
                                {
                                    list.Add(new DualEnvLegalAction
                                    {
                                        Kind = "use_potion",
                                        Actor = actor,
                                        PotionSlot = slot,
                                        TargetEnemyIndex = aliveEnemyIndices[k],
                                        PotionId = pot.Id.ToString(),
                                        TargetType = pot.TargetType.ToString()
                                    });
                                }
                            }
                        }
                        else
                        {
                            Creature autoTgt = ResolveNonEnemyPotionTarget(player, pot);
                            if (pot.IsValidTarget(autoTgt))
                            {
                                list.Add(new DualEnvLegalAction
                                {
                                    Kind = "use_potion",
                                    Actor = actor,
                                    PotionSlot = slot,
                                    TargetEnemyIndex = -1,
                                    PotionId = pot.Id.ToString(),
                                    TargetType = pot.TargetType.ToString()
                                });
                            }
                        }
                    }
                }

                // End turn is always legal for alive active actor
                list.Add(new DualEnvLegalAction
                {
                    Kind = "end_turn",
                    Actor = actor
                });
            }
            finally
            {
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = oldOverride;
            }
            return list;
        }

        private Creature ResolveNonEnemyPotionTarget(Player player, PotionModel pot)
        {
            if (pot == null || player == null) return null;
            if (pot.TargetType == TargetType.Self || pot.TargetType == TargetType.AnyPlayer || pot.TargetType == TargetType.AnyAlly)
            {
                return player.Creature;
            }
            if (pot.TargetType == TargetType.Osty)
            {
                return player.Osty;
            }
            return null;
        }

        public bool TryPlayCard(int actor, int handIndex, int targetEnemyIndex, out string error)
        {
            error = null;
            if (actor < 0 || actor >= _players.Count)
            {
                error = "invalid_actor:" + actor;
                return false;
            }
            Player player = _players[actor];
            object pCombat = GetPlayerSimCombat(actor);
            if (pCombat == null)
            {
                error = "missing_player_combat_state";
                return false;
            }

            object handPile = ReadPropValue(pCombat, "Hand");
            IList handCards = handPile != null ? (ReadPropValue(handPile, "Cards") as IList) : null;
            if (handCards == null || handIndex < 0 || handIndex >= handCards.Count)
            {
                error = string.Format("invalid_hand_index:{0}/count={1}", handIndex, handCards != null ? handCards.Count : 0);
                return false;
            }

            object predCard = handCards[handIndex];
            if (predCard == null)
            {
                error = "null_predicted_card";
                return false;
            }

            object oldOverride = CombatSolverInsurancePatches.ActiveSimPlayerOverride;
            try
            {
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = player;
                bool canPlay = _cpsCanPlay1Method != null && Convert.ToBoolean(_cpsCanPlay1Method.Invoke(_simulator, new object[] { predCard }));
                if (!canPlay)
                {
                    error = "card_not_playable";
                    return false;
                }

                CardModel preview = ReadPropValue(predCard, "Preview") as CardModel;
                TargetType tt = preview != null ? preview.TargetType : TargetType.None;
                Creature target = null;
                if (tt == TargetType.AnyEnemy)
                {
                    var enemies = GetCurrentEnemies();
                    if (targetEnemyIndex < 0 || targetEnemyIndex >= enemies.Count)
                    {
                        error = "invalid_target_enemy_index:" + targetEnemyIndex;
                        return false;
                    }
                    target = enemies[targetEnemyIndex];
                    if (!IsCreatureAlive(target))
                    {
                        error = "target_enemy_dead:" + targetEnemyIndex;
                        return false;
                    }
                }
                else if (tt == TargetType.Self || tt == TargetType.AnyPlayer || tt == TargetType.AnyAlly)
                {
                    target = player.Creature;
                }

                object[] args = new object[] { predCard, target, null };
                object choiceScope = PushAutoActionChoices();
                bool ok;
                try
                {
                    ok = Convert.ToBoolean(_cpsManualPlayMethod.Invoke(_simulator, args));
                }
                finally
                {
                    PopAutoActionChoices(choiceScope);
                }
                if (!ok)
                {
                    error = "manual_play_returned_false";
                    return false;
                }
                return true;
            }
            catch (TargetInvocationException tie)
            {
                Exception inner = tie.InnerException != null ? tie.InnerException : tie;
                error = inner.GetType().Name + ": " + inner.Message + " @ " + inner.StackTrace;
                return false;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace;
                return false;
            }
            finally
            {
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = oldOverride;
            }
        }

        public bool TryUsePotion(int actor, int potionSlot, int targetEnemyIndex, out string error)
        {
            error = null;
            if (actor < 0 || actor >= _players.Count)
            {
                error = "invalid_actor:" + actor;
                return false;
            }
            Player player = _players[actor];
            if (_simulatedCombat == null || _scsIsPotionAvailable == null || _scsGetPotionAtSlot == null || _cpsManualUseMethod == null)
            {
                error = "potion_api_unavailable";
                return false;
            }

            object oldOverride = CombatSolverInsurancePatches.ActiveSimPlayerOverride;
            try
            {
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = player;
                bool avail = Convert.ToBoolean(_scsIsPotionAvailable.Invoke(_simulatedCombat, new object[] { player, potionSlot }));
                if (!avail)
                {
                    error = "potion_slot_unavailable:" + potionSlot;
                    return false;
                }

                PotionModel pot = _scsGetPotionAtSlot.Invoke(_simulatedCombat, new object[] { player, potionSlot }) as PotionModel;
                if (pot == null)
                {
                    error = "null_potion_model";
                    return false;
                }

                Creature target = null;
                if (pot.TargetType == TargetType.AnyEnemy)
                {
                    var enemies = GetCurrentEnemies();
                    if (targetEnemyIndex < 0 || targetEnemyIndex >= enemies.Count)
                    {
                        error = "invalid_potion_target_index:" + targetEnemyIndex;
                        return false;
                    }
                    target = enemies[targetEnemyIndex];
                    if (!IsCreatureAlive(target))
                    {
                        error = "potion_target_dead:" + targetEnemyIndex;
                        return false;
                    }
                }
                else
                {
                    target = ResolveNonEnemyPotionTarget(player, pot);
                }

                if (!pot.IsValidTarget(target))
                {
                    error = "potion_invalid_target";
                    return false;
                }

                object[] args = new object[] { pot, target, null };
                object choiceScope = PushAutoActionChoices();
                bool ok;
                try
                {
                    ok = Convert.ToBoolean(_cpsManualUseMethod.Invoke(_simulator, args));
                }
                finally
                {
                    PopAutoActionChoices(choiceScope);
                }
                if (!ok)
                {
                    error = "manual_use_returned_false";
                    return false;
                }
                return true;
            }
            catch (TargetInvocationException tie)
            {
                Exception inner = tie.InnerException != null ? tie.InnerException : tie;
                error = inner.GetType().Name + ": " + inner.Message + " @ " + inner.StackTrace;
                return false;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace;
                return false;
            }
            finally
            {
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = oldOverride;
            }
        }

        public void FinishAllPlayersTurnAndRollover(out string error)
        {
            error = null;
            object oldOverride = CombatSolverInsurancePatches.ActiveSimPlayerOverride;
            object choiceScope = PushAutoActionChoices();
            try
            {
                List<Player> alivePlayers = new List<Player>();
                List<Creature> alivePlayerCreatures = new List<Creature>();
                for (int i = 0; i < _players.Count; i++)
                {
                    if (IsPlayerAlive(i))
                    {
                        alivePlayers.Add(_players[i]);
                        alivePlayerCreatures.Add(_players[i].Creature);
                    }
                }
                if (alivePlayers.Count == 0) return;

                Player primaryPlayer = alivePlayers[0];
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = primaryPlayer;

                IReadOnlyList<Creature> playerCreaturesRo = alivePlayerCreatures.AsReadOnly();
                int totalEthereal = 0;
                for (int i = 0; i < alivePlayers.Count; i++)
                {
                    if (_scsCountEtherealInHand != null)
                    {
                        totalEthereal += Convert.ToInt32(_scsCountEtherealInHand.Invoke(_simulatedCombat, new object[] { _simulator, alivePlayers[i] }));
                    }
                }

                // 1. Player Side Turn End Phase 1 (BeforeOrbPassives, Orbs, DoTurnEnd for all Players, CompleteEarly)
                if (_pteRunPhaseOne != null)
                {
                    _pteRunPhaseOne.Invoke(null, new object[] { _simulator, _simulatedCombat, primaryPlayer, playerCreaturesRo });
                }
                // Trigger orbs for additional alive players (RunPhaseOne only calls OrbLifecycleSupport.TriggerBeforeTurnEnd on primaryPlayer)
                for (int i = 1; i < alivePlayers.Count; i++)
                {
                    CombatSolverInsurancePatches.ActiveSimPlayerOverride = alivePlayers[i];
                    if (_olsTriggerBeforeTurnEnd != null)
                    {
                        _olsTriggerBeforeTurnEnd.Invoke(null, new object[] { _simulator, _simulatedCombat, alivePlayers[i] });
                    }
                }
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = primaryPlayer;

                for (int i = 0; i < alivePlayers.Count; i++)
                {
                    if (_scsCommitHistoryCourseTurn != null) _scsCommitHistoryCourseTurn.Invoke(_simulatedCombat, new object[] { alivePlayers[i] });
                }
                if (_scsNormalizeWithers != null) _scsNormalizeWithers.Invoke(_simulatedCombat, new object[] { _simulator });
                if (_scsNormalizeAfflictions != null) _scsNormalizeAfflictions.Invoke(_simulatedCombat, new object[] { _simulator });

                IReadOnlyList<Creature> knownEnemies = (_scsKnownEnemiesProp != null)
                    ? (_scsKnownEnemiesProp.GetValue(_simulatedCombat, null) as IReadOnlyList<Creature>)
                    : new List<Creature>(GetCurrentEnemies()).AsReadOnly();
                object processedEnemyDeaths = CreateProcessedDeathSet();
                if (_cpsApplyEnemyDeathPowers != null)
                {
                    _cpsApplyEnemyDeathPowers.Invoke(null, new object[] { _simulator, _simulatedCombat, knownEnemies, processedEnemyDeaths });
                }

                if (IsCombatWin() || IsCombatDefeat()) return;

                // Flush hands & RunPhaseTwo
                for (int i = 0; i < alivePlayers.Count; i++)
                {
                    if (_cpsFlushHandAtTurnEnd != null)
                    {
                        _cpsFlushHandAtTurnEnd.Invoke(null, new object[] { _simulator, _simulatedCombat, alivePlayers[i] });
                    }
                }
                if (_pteRunPhaseTwo != null)
                {
                    _pteRunPhaseTwo.Invoke(null, new object[] { _simulator, _simulatedCombat, playerCreaturesRo, totalEthereal });
                }
                if (_cpsApplyEnemyDeathPowers != null)
                {
                    knownEnemies = (_scsKnownEnemiesProp != null)
                        ? (_scsKnownEnemiesProp.GetValue(_simulatedCombat, null) as IReadOnlyList<Creature>)
                        : new List<Creature>(GetCurrentEnemies()).AsReadOnly();
                    _cpsApplyEnemyDeathPowers.Invoke(null, new object[] { _simulator, _simulatedCombat, knownEnemies, processedEnemyDeaths });
                }
                if (IsCombatWin() || IsCombatDefeat()) return;

                // 2. Enemy Side Turn Start
                if (_scsCurrentSideProp != null) _scsCurrentSideProp.SetValue(_simulatedCombat, CombatSide.Enemy, null);
                IList<Creature> enemiesList = GetCurrentEnemies();
                IReadOnlyList<Creature> enemiesRo = new List<Creature>(enemiesList).AsReadOnly();

                for (int i = 0; i < enemiesList.Count; i++)
                {
                    if (_scsBeginSideTurn != null) _scsBeginSideTurn.Invoke(_simulatedCombat, new object[] { enemiesList[i] });
                }
                if (_scsSnapshotPowerAmounts != null) _scsSnapshotPowerAmounts.Invoke(_simulatedCombat, new object[] { enemiesRo });
                if (_trsTriggerBeforeSideTurnStart != null) _trsTriggerBeforeSideTurnStart.Invoke(null, new object[] { _simulator, _simulatedCombat, enemiesRo });
                if (_tpsTriggerBeforeSideTurnStart != null) _tpsTriggerBeforeSideTurnStart.Invoke(null, new object[] { _simulator, _simulatedCombat, enemiesRo });

                // Clear enemy block
                for (int i = 0; i < enemiesList.Count; i++)
                {
                    Creature enemy = enemiesList[i];
                    object simEnemy = GetSimCreature(enemy);
                    if (simEnemy == null) continue;
                    int blk = ReadIntProp(simEnemy, "Block", 0);
                    if (blk > 0 && _scsShouldClearBlock != null)
                    {
                        object[] clrArgs = new object[] { enemy, null };
                        bool shouldClear = Convert.ToBoolean(_scsShouldClearBlock.Invoke(_simulatedCombat, clrArgs));
                        if (shouldClear)
                        {
                            DamageSimBlock(simEnemy, (decimal)blk);
                            if (_cpsTriggerAfterBlockCleared != null)
                            {
                                _cpsTriggerAfterBlockCleared.Invoke(null, new object[] { _simulator, _simulatedCombat, enemy });
                            }
                        }
                        else if (clrArgs[1] != null && _ppsTriggerAfterPreventBlockClear != null)
                        {
                            _ppsTriggerAfterPreventBlockClear.Invoke(null, new object[] { _simulator, clrArgs[1], enemy });
                        }
                    }
                }

                if (_scsTriggerSideTurnStart != null)
                {
                    _scsTriggerSideTurnStart.Invoke(_simulatedCombat, new object[] { _simulator, CombatSide.Enemy, enemiesRo, true, false });
                }
                if (_cpsTriggerPoison != null)
                {
                    _cpsTriggerPoison.Invoke(null, new object[] { _simulator, _simulatedCombat, enemiesList });
                }
                if (_cpsApplyEnemyDeathPowers != null)
                {
                    knownEnemies = (_scsKnownEnemiesProp != null) ? (_scsKnownEnemiesProp.GetValue(_simulatedCombat, null) as IReadOnlyList<Creature>) : enemiesRo;
                    _cpsApplyEnemyDeathPowers.Invoke(null, new object[] { _simulator, _simulatedCombat, knownEnemies, processedEnemyDeaths });
                }
                if (IsCombatWin() || IsCombatDefeat()) return;

                // 3. Execute Monster Moves against alive players
                var performedMoves = CreateMoveStateDictionary();
                for (int eIdx = 0; eIdx < enemiesList.Count; eIdx++)
                {
                    Creature enemy = enemiesList[eIdx];
                    if (!IsCreatureAlive(enemy)) continue;
                    bool canMove = _scsCanPerformMonsterMove != null && Convert.ToBoolean(_scsCanPerformMonsterMove.Invoke(_simulatedCombat, new object[] { _simulator, enemy }));
                    if (!canMove) continue;

                    object forecastMove = _scsCurrentMonsterMove != null ? _scsCurrentMonsterMove.Invoke(_simulatedCombat, new object[] { enemy }) : null;
                    if (forecastMove == null) continue;

                    bool stunned = _scsConsumeStunNextMove != null && Convert.ToBoolean(_scsConsumeStunNextMove.Invoke(_simulatedCombat, new object[] { enemy }));
                    object moveObj = ReadPropValue(forecastMove, "Move");
                    if (stunned)
                    {
                        RecordPerformedMove(performedMoves, enemy, moveObj);
                        continue;
                    }

                    object[] forcedArgs = new object[] { enemy, null, 0 };
                    bool forced = _scsTryConsumeForcedMove != null && Convert.ToBoolean(_scsTryConsumeForcedMove.Invoke(_simulatedCombat, forcedArgs));
                    if (forced && string.Equals(forcedArgs[1] as string, "DAMAGE_MOVE", StringComparison.Ordinal))
                    {
                        int forcedDmg = Convert.ToInt32(forcedArgs[2]);
                        for (int pIdx = 0; pIdx < alivePlayers.Count; pIdx++)
                        {
                            Creature pCreature = alivePlayers[pIdx].Creature;
                            if (!IsCreatureAlive(pCreature)) continue;
                            _mmsDamagePlayer.Invoke(null, new object[] { _simulator, _simulatedCombat, enemy, pCreature, forcedDmg });
                        }
                        RecordPerformedMove(performedMoves, enemy, moveObj);
                        continue;
                    }

                    // Dual-player safe move execution:
                    // DamagePlayer per alive player for each attack hit, plus MonsterMoveEffects.Apply once for move side effects
                    ExecuteForecastMoveForPlayers(forecastMove, alivePlayers);
                    RecordPerformedMove(performedMoves, enemy, moveObj);

                    if (_cpsApplyEnemyDeathPowers != null)
                    {
                        knownEnemies = (_scsKnownEnemiesProp != null) ? (_scsKnownEnemiesProp.GetValue(_simulatedCombat, null) as IReadOnlyList<Creature>) : enemiesRo;
                        _cpsApplyEnemyDeathPowers.Invoke(null, new object[] { _simulator, _simulatedCombat, knownEnemies, processedEnemyDeaths });
                    }
                    if (IsCombatWin() || IsCombatDefeat()) return;
                }

                // 4. Enemy Side Turn End + Prepare Next Round Monster Intents
                if (_cpsTriggerEnemySideTurnEnd != null)
                {
                    _cpsTriggerEnemySideTurnEnd.Invoke(null, new object[] { _simulator, _simulatedCombat, enemiesList });
                }
                if (_cpsApplyEnemyDeathPowers != null)
                {
                    knownEnemies = (_scsKnownEnemiesProp != null) ? (_scsKnownEnemiesProp.GetValue(_simulatedCombat, null) as IReadOnlyList<Creature>) : enemiesRo;
                    _cpsApplyEnemyDeathPowers.Invoke(null, new object[] { _simulator, _simulatedCombat, knownEnemies, processedEnemyDeaths });
                }
                if (_cpsTriggerPoison != null)
                {
                    _cpsTriggerPoison.Invoke(null, new object[] { _simulator, _simulatedCombat, alivePlayerCreatures });
                }
                if (IsCombatWin() || IsCombatDefeat()) return;

                if (_scsPrepareMonsterMovesNextRound != null)
                {
                    _scsPrepareMonsterMovesNextRound.Invoke(_simulatedCombat, new object[] { _simulator, performedMoves });
                }

                // 5. Next Round Player Start Rollover (All alive players)
                if (_scsCurrentSideProp != null) _scsCurrentSideProp.SetValue(_simulatedCombat, CombatSide.Player, null);
                int curRound = RoundNumber;
                if (_scsRoundNumberProp != null) _scsRoundNumberProp.SetValue(_simulatedCombat, curRound + 1, null);

                // Refresh alive players after enemy turn
                alivePlayers.Clear();
                alivePlayerCreatures.Clear();
                for (int i = 0; i < _players.Count; i++)
                {
                    if (IsPlayerAlive(i))
                    {
                        alivePlayers.Add(_players[i]);
                        alivePlayerCreatures.Add(_players[i].Creature);
                    }
                }
                if (alivePlayers.Count == 0) return;
                playerCreaturesRo = alivePlayerCreatures.AsReadOnly();

                for (int i = 0; i < alivePlayers.Count; i++)
                {
                    Player p = alivePlayers[i];
                    if (_scsAdvancePlayerTurn != null) _scsAdvancePlayerTurn.Invoke(_simulatedCombat, new object[] { p });
                    if (_scsBeginSideTurn != null) _scsBeginSideTurn.Invoke(_simulatedCombat, new object[] { p.Creature });
                }
                if (_scsSnapshotPowerAmounts != null) _scsSnapshotPowerAmounts.Invoke(_simulatedCombat, new object[] { playerCreaturesRo });
                if (_hmBeforeSideTurnStart != null) _hmBeforeSideTurnStart.Invoke(null, new object[] { _simulator, CombatSide.Player, playerCreaturesRo });

                for (int i = 0; i < alivePlayers.Count; i++)
                {
                    Player p = alivePlayers[i];
                    CombatSolverInsurancePatches.ActiveSimPlayerOverride = p;
                    object simPState = GetPlayerSimCombat(GetPlayerIndex(p));
                    object simPCreature = GetSimCreature(p.Creature);

                    if (simPCreature != null && _scsShouldClearBlock != null)
                    {
                        int blk = ReadIntProp(simPCreature, "Block", 0);
                        if (blk > 0)
                        {
                            object[] clrArgs = new object[] { p.Creature, null };
                            if (Convert.ToBoolean(_scsShouldClearBlock.Invoke(_simulatedCombat, clrArgs)))
                            {
                                DamageSimBlock(simPCreature, (decimal)blk);
                                if (_cpsTriggerAfterBlockCleared != null) _cpsTriggerAfterBlockCleared.Invoke(null, new object[] { _simulator, _simulatedCombat, p.Creature });
                            }
                            else if (clrArgs[1] != null && _ppsTriggerAfterPreventBlockClear != null)
                            {
                                _ppsTriggerAfterPreventBlockClear.Invoke(null, new object[] { _simulator, clrArgs[1], p.Creature });
                            }
                        }
                    }

                    if (simPState != null)
                    {
                        bool resetE = _ppsShouldResetEnergy == null || Convert.ToBoolean(_ppsShouldResetEnergy.Invoke(null, new object[] { _simulatedCombat, p }));
                        if (resetE)
                        {
                            int curE = ReadIntProp(simPState, "Energy", 0);
                            if (curE > 0) InvokeLoseEnergy(simPState, curE);
                        }
                        int modMaxE = _persPowerGetModifiedMaxEnergy != null
                            ? Convert.ToInt32(_persPowerGetModifiedMaxEnergy.Invoke(null, new object[] { _simulatedCombat, p }))
                            : p.MaxEnergy;
                        int nextE = _scsConsumeEnergyNextTurn != null
                            ? Convert.ToInt32(_scsConsumeEnergyNextTurn.Invoke(_simulatedCombat, new object[] { p }))
                            : 0;
                        int totalGain = Math.Max(0, modMaxE + nextE);
                        if (totalGain > 0) InvokeGainEnergy(simPState, totalGain);

                        if (_persPowerTriggerAfterEnergyReset != null) _persPowerTriggerAfterEnergyReset.Invoke(null, new object[] { _simulator, _simulatedCombat, p });
                        if (_trsTriggerAfterEnergyReset != null) _trsTriggerAfterEnergyReset.Invoke(null, new object[] { _simulator, _simulatedCombat, p });
                        if (_trsTriggerAfterEnergyResetLate != null) _trsTriggerAfterEnergyResetLate.Invoke(null, new object[] { _simulator, _simulatedCombat, p });
                    }

                    if (_scsPrepareBeforeHandDraw != null) _scsPrepareBeforeHandDraw.Invoke(_simulatedCombat, new object[] { _simulator, p });
                    if (_plsResolvePowerChanges != null) _plsResolvePowerChanges.Invoke(null, new object[] { _simulator, _simulatedCombat });

                    int baseDraw = 5;
                    int drawCount = _persPowerConsumeModifiedHandDraw != null
                        ? Convert.ToInt32(_persPowerConsumeModifiedHandDraw.Invoke(null, new object[] { _simulatedCombat, p, baseDraw }))
                        : baseDraw;
                    int maxHand = _scsGetMaxHandSize != null ? Convert.ToInt32(_scsGetMaxHandSize.Invoke(_simulatedCombat, new object[] { p })) : 10;
                    int curHand = 0;
                    if (simPState != null)
                    {
                        object hp = ReadPropValue(simPState, "Hand");
                        IList hCards = hp != null ? (ReadPropValue(hp, "Cards") as IList) : null;
                        curHand = hCards != null ? hCards.Count : 0;
                    }
                    int actualDraw = Math.Min(Math.Max(0, drawCount), Math.Max(0, maxHand - curHand));
                    if (actualDraw > 0 && _cpsDrawIntMethod != null)
                    {
                        _cpsDrawIntMethod.Invoke(_simulator, new object[] { p, actualDraw, true });
                    }

                    if (_scsTriggerAfterPlayerTurnStart != null) _scsTriggerAfterPlayerTurnStart.Invoke(_simulatedCombat, new object[] { _simulator, p.Creature, null });
                    if (_elsTriggerAfterTurnStartOrbs != null) _elsTriggerAfterTurnStartOrbs.Invoke(null, new object[] { _simulator, p });
                    if (_scsTriggerAutoPrePlayEarly != null)
                    {
                        int pTurn = _scsGetPlayerTurnNumber != null ? Convert.ToInt32(_scsGetPlayerTurnNumber.Invoke(_simulatedCombat, new object[] { p })) : RoundNumber;
                        _scsTriggerAutoPrePlayEarly.Invoke(_simulatedCombat, new object[] { _simulator, p, pTurn, processedEnemyDeaths });
                    }
                }

                CombatSolverInsurancePatches.ActiveSimPlayerOverride = primaryPlayer;
                if (_scsTriggerSideTurnStart != null)
                {
                    _scsTriggerSideTurnStart.Invoke(_simulatedCombat, new object[] { _simulator, CombatSide.Player, playerCreaturesRo, false, false });
                }
                if (_cpsApplyEnemyDeathPowers != null)
                {
                    knownEnemies = (_scsKnownEnemiesProp != null) ? (_scsKnownEnemiesProp.GetValue(_simulatedCombat, null) as IReadOnlyList<Creature>) : enemiesRo;
                    _cpsApplyEnemyDeathPowers.Invoke(null, new object[] { _simulator, _simulatedCombat, knownEnemies, processedEnemyDeaths });
                }
                if (_scsNormalizeWithers != null) _scsNormalizeWithers.Invoke(_simulatedCombat, new object[] { _simulator });
                if (_scsNormalizeAfflictions != null) _scsNormalizeAfflictions.Invoke(_simulatedCombat, new object[] { _simulator });
            }
            catch (TargetInvocationException tie)
            {
                Exception inner = tie.InnerException != null ? tie.InnerException : tie;
                error = inner.GetType().Name + ": " + inner.Message + " @ " + inner.StackTrace;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace;
            }
            finally
            {
                PopAutoActionChoices(choiceScope);
                CombatSolverInsurancePatches.ActiveSimPlayerOverride = oldOverride;
            }
        }

        private void ExecuteForecastMoveForPlayers(object forecastMove, List<Player> alivePlayers)
        {
            Creature owner = ReadPropValue(forecastMove, "Owner") as Creature;
            object move = ReadPropValue(forecastMove, "Move");
            IEnumerable hits = ReadPropValue(forecastMove, "AttackHits") as IEnumerable;
            string moveId = move != null ? (ReadPropValue(move, "Id") as string) : null;

            bool ownerHasBackAttack = HasEnemyPowerPrefix(owner, "BACK_ATTACK_LEFT") || HasEnemyPowerPrefix(owner, "BACK_ATTACK_RIGHT");
            List<int> hitDamages = new List<int>();
            if (hits != null)
            {
                foreach (object h in hits)
                {
                    int baseDmg = ReadIntProp(h, "BaseDamage", 0);
                    int adj = (owner != null && !string.IsNullOrEmpty(moveId) && _scsAdjustMonsterMoveDamage != null)
                        ? Convert.ToInt32(_scsAdjustMonsterMoveDamage.Invoke(_simulatedCombat, new object[] { owner, moveId, baseDmg }))
                        : baseDmg;
                    if (ownerHasBackAttack) adj = DualCombatEnv.ComputeBackAttackAdjustedDamage(adj, true, true);
                    hitDamages.Add(Math.Max(0, adj));
                }
            }

            Player primary = alivePlayers[0];
            if (_mmeApplyBeforeAttack != null)
            {
                _mmeApplyBeforeAttack.Invoke(null, new object[] { _simulator, _simulatedCombat, forecastMove, primary.Creature });
            }

            if (hitDamages.Count > 0 && _mmsDamagePlayer != null && owner != null)
            {
                for (int pIdx = 0; pIdx < alivePlayers.Count; pIdx++)
                {
                    Creature targetCreature = alivePlayers[pIdx].Creature;
                    if (!IsCreatureAlive(targetCreature)) continue;
                    for (int hIdx = 0; hIdx < hitDamages.Count; hIdx++)
                    {
                        if (!IsCreatureAlive(targetCreature) || !IsCreatureAlive(owner)) break;
                        _mmsDamagePlayer.Invoke(null, new object[] { _simulator, _simulatedCombat, owner, targetCreature, hitDamages[hIdx] });
                    }
                }
            }

            if (_mmeApply != null)
            {
                object[] applyArgs = new object[] { _simulator, _simulatedCombat, forecastMove, primary.Creature, false, null };
                _mmeApply.Invoke(null, applyArgs);
            }
        }

        public DualEnvStateSnapshot CaptureSnapshot(int roundNumber, int activeActor, bool[] playerEndedTurn, string terminalStatus, int stepCount)
        {
            var snap = new DualEnvStateSnapshot();
            snap.RoundNumber = roundNumber;
            snap.ActiveActor = activeActor;
            snap.PlayerEndedTurn = (bool[])playerEndedTurn.Clone();
            snap.TerminalStatus = terminalStatus;
            snap.StepCount = stepCount;
            snap.HasRisk = HasPredictionRisk();

            IList effPowers = (_simulatedCombat != null && _scsEffectivePowersMethod != null)
                ? (_scsEffectivePowersMethod.Invoke(_simulatedCombat, null) as IList)
                : null;

            for (int i = 0; i < _players.Count; i++)
            {
                Player p = _players[i];
                object simP = GetPlayerSimCombat(i);
                object simC = p != null ? GetSimCreature(p.Creature) : null;

                var ps = new DualEnvPlayerSnapshot();
                ps.ActorIndex = i;
                ps.ActorName = "P" + (i + 1);
                ps.NetId = p != null ? p.NetId : 0;
                ps.CharacterId = (p != null && p.Character != null && p.Character.Id != null) ? (p.Character.Id.Entry ?? p.Character.Id.ToString()) : "unknown";
                ps.Hp = simC != null ? ReadIntProp(simC, "CurrentHp", 0) : 0;
                ps.MaxHp = simC != null ? ReadIntProp(simC, "MaxHp", 0) : 0;
                ps.Block = simC != null ? ReadIntProp(simC, "Block", 0) : 0;
                ps.IsAlive = IsPlayerAlive(i);
                ps.Energy = simP != null ? ReadIntProp(simP, "Energy", 0) : 0;
                ps.Stars = simP != null ? ReadIntProp(simP, "Stars", 0) : 0;

                if (simP != null)
                {
                    ps.DrawCount = CountPile(ReadPropValue(simP, "DrawPile"));
                    ps.DiscardCount = CountPile(ReadPropValue(simP, "DiscardPile"));
                    ps.ExhaustCount = CountPile(ReadPropValue(simP, "ExhaustPile"));

                    object handPile = ReadPropValue(simP, "Hand");
                    IEnumerable hCards = handPile != null ? (ReadPropValue(handPile, "Cards") as IEnumerable) : null;
                    if (hCards != null)
                    {
                        foreach (object pc in hCards)
                        {
                            CardModel preview = ReadPropValue(pc, "Preview") as CardModel;
                            ps.HandCards.Add(preview != null ? (preview.Id + "+" + preview.CurrentUpgradeLevel) : "unknown+0");
                        }
                    }
                }

                if (_simulatedCombat != null && _scsGetPotionAtSlot != null && p != null)
                {
                    int slots = Math.Max(0, p.MaxPotionCount);
                    if (slots == 0 && p.PotionSlots != null) slots = p.PotionSlots.Count;
                    for (int s = 0; s < slots; s++)
                    {
                        bool avail = _scsIsPotionAvailable != null && Convert.ToBoolean(_scsIsPotionAvailable.Invoke(_simulatedCombat, new object[] { p, s }));
                        PotionModel pot = avail ? (_scsGetPotionAtSlot.Invoke(_simulatedCombat, new object[] { p, s }) as PotionModel) : null;
                        ps.PotionIds.Add(pot != null ? pot.Id.ToString() : "");
                    }
                }

                CollectCreaturePowers(effPowers, p != null ? p.Creature : null, ps.Powers);
                snap.Players.Add(ps);
            }

            var enemies = GetCurrentEnemies();
            for (int e = 0; e < enemies.Count; e++)
            {
                Creature enemy = enemies[e];
                object simE = GetSimCreature(enemy);
                var es = new DualEnvEnemySnapshot();
                es.Index = e;
                es.Id = (enemy != null && enemy.Monster != null) ? enemy.Monster.Id.ToString() : "unknown";
                es.Name = enemy != null && enemy.Name != null ? enemy.Name : es.Id;
                es.Hp = simE != null ? ReadIntProp(simE, "CurrentHp", 0) : 0;
                es.MaxHp = simE != null ? ReadIntProp(simE, "MaxHp", 0) : 0;
                es.Block = simE != null ? ReadIntProp(simE, "Block", 0) : 0;
                es.IsAlive = IsCreatureAlive(enemy);
                es.Intent = "None";

                CollectCreaturePowers(effPowers, enemy, es.Powers);
                if (_simulatedCombat != null && _scsCurrentMonsterMove != null && enemy != null && es.IsAlive)
                {
                    try
                    {
                        bool enemyBackAttack = DualCombatEnv.HasPowerInList(es.Powers, "BACK_ATTACK_LEFT")
                            || DualCombatEnv.HasPowerInList(es.Powers, "BACK_ATTACK_RIGHT");
                        object fm = _scsCurrentMonsterMove.Invoke(_simulatedCombat, new object[] { enemy });
                        if (fm != null)
                        {
                            object move = ReadPropValue(fm, "Move");
                            string mId = move != null ? (ReadPropValue(move, "Id") as string) : null;
                            IEnumerable hits = ReadPropValue(fm, "AttackHits") as IEnumerable;
                            int hitCount = 0;
                            int firstHitDmg = 0;
                            if (hits != null)
                            {
                                foreach (object h in hits)
                                {
                                    int baseD = ReadIntProp(h, "BaseDamage", 0);
                                    int adj = (!string.IsNullOrEmpty(mId) && _scsAdjustMonsterMoveDamage != null)
                                        ? Convert.ToInt32(_scsAdjustMonsterMoveDamage.Invoke(_simulatedCombat, new object[] { enemy, mId, baseD }))
                                        : baseD;
                                    if (enemyBackAttack) adj = DualCombatEnv.ComputeBackAttackAdjustedDamage(adj, true, true);
                                    if (hitCount == 0) firstHitDmg = adj;
                                    hitCount++;
                                }
                            }
                            es.Intent = !string.IsNullOrEmpty(mId) ? mId : "UnknownMove";
                            es.IntentDamage = firstHitDmg;
                            es.IntentHits = hitCount;
                        }
                    }
                    catch { }
                }

                snap.Enemies.Add(es);
            }

            return snap;
        }

        private bool HasEnemyPowerPrefix(Creature owner, string prefix)
        {
            if (owner == null || _simulatedCombat == null || _scsEffectivePowersMethod == null) return false;
            try
            {
                IList effPowers = _scsEffectivePowersMethod.Invoke(_simulatedCombat, null) as IList;
                if (effPowers == null) return false;
                for (int i = 0; i < effPowers.Count; i++)
                {
                    PowerModel pm = effPowers[i] as PowerModel;
                    if (pm == null || pm.Owner != owner || pm.Amount == 0 || pm.Id == null) continue;
                    string idStr = pm.Id.ToString().ToUpperInvariant();
                    if (idStr.Contains(prefix)) return true;
                }
            }
            catch { }
            return false;
        }

        private void CollectCreaturePowers(IList effPowers, Creature owner, List<string> output)
        {
            if (effPowers == null || owner == null) return;
            for (int i = 0; i < effPowers.Count; i++)
            {
                PowerModel pm = effPowers[i] as PowerModel;
                if (pm == null || pm.Owner != owner || pm.Amount == 0) continue;
                output.Add(pm.Id + ":" + pm.Amount);
            }
        }

        private static object CreateMoveStateDictionary()
        {
            Type msType = typeof(MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine.MoveState);
            Type dictType = typeof(Dictionary<,>).MakeGenericType(typeof(Creature), msType);
            return Activator.CreateInstance(dictType);
        }

        private static void RecordPerformedMove(object dictObj, Creature enemy, object moveState)
        {
            if (dictObj == null || enemy == null || moveState == null) return;
            IDictionary dict = dictObj as IDictionary;
            if (dict != null) dict[enemy] = moveState;
        }

        private int GetPlayerIndex(Player p)
        {
            for (int i = 0; i < _players.Count; i++) if (_players[i] == p) return i;
            return 0;
        }

        private static int CountPile(object pileObj)
        {
            if (pileObj == null) return 0;
            IList cards = ReadPropValue(pileObj, "Cards") as IList;
            return cards != null ? cards.Count : 0;
        }

        private static void DamageSimBlock(object simCreature, decimal amt)
        {
            MethodInfo m = simCreature.GetType().GetMethod("DamageBlock", BindingFlags.Public | BindingFlags.Instance);
            if (m != null) m.Invoke(simCreature, new object[] { amt, ValueProp.Unblockable });
        }

        private static void InvokeLoseEnergy(object simPlayerState, int amt)
        {
            MethodInfo m = simPlayerState.GetType().GetMethod("LoseEnergy", BindingFlags.Public | BindingFlags.Instance);
            if (m != null) m.Invoke(simPlayerState, new object[] { (decimal)amt });
        }

        private static void InvokeGainEnergy(object simPlayerState, int amt)
        {
            MethodInfo m = simPlayerState.GetType().GetMethod("GainEnergy", BindingFlags.Public | BindingFlags.Instance);
            if (m != null) m.Invoke(simPlayerState, new object[] { (decimal)amt });
        }

        private static int ReadCardCost(CardModel card)
        {
            if (card == null) return 0;
            try { return card.EnergyCost != null ? card.EnergyCost.GetResolved() : 0; }
            catch { return 0; }
        }

        private static object ReadPropValue(object obj, string propName)
        {
            if (obj == null) return null;
            PropertyInfo p = obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return p != null ? p.GetValue(obj, null) : null;
        }

        private static int ReadIntProp(object obj, string propName, int fallback)
        {
            object v = ReadPropValue(obj, propName);
            if (v == null) return fallback;
            try { return Convert.ToInt32(v); } catch { return fallback; }
        }

        private static bool ReadBoolProp(object obj, string propName, bool fallback)
        {
            object v = ReadPropValue(obj, propName);
            if (v is bool) return (bool)v;
            return fallback;
        }

        private static void EnsureMetadataInitialized()
        {
            if (_metaInit) return;
            lock (_metaLock)
            {
                if (_metaInit) return;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name == "CombatSolver") { _csAsm = asm; break; }
                }
                if (_csAsm != null)
                {
                    _cpsType = _csAsm.GetType("CombatSolver.Engine.InCombat.Simulation.CombatPredictionSimulator");
                    if (_cpsType != null)
                    {
                        BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                        _cpsStateProp = _cpsType.GetProperty("State", bf);
                        _cpsIsInProgressProp = _cpsType.GetProperty("IsInProgress", bf);
                        _cpsIsAboutToLoseProp = _cpsType.GetProperty("IsAboutToLose", bf);
                        _cpsHasRiskProp = _cpsType.GetProperty("HasRisk", bf);
                        _cpsForkMethod = _cpsType.GetMethod("Fork", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                        _cpsCanPlay1Method = FindMethod(_cpsType, "CanPlay", 1);
                        _cpsManualPlayMethod = FindMethod(_cpsType, "ManualPlay", 3);
                        _cpsManualUseMethod = FindMethod(_cpsType, "ManualUse", 3);
                        foreach (var m in _cpsType.GetMethods(bf))
                        {
                            if (m.Name == "Draw" && m.GetParameters().Length == 3 && m.GetParameters()[1].ParameterType == typeof(int))
                            {
                                _cpsDrawIntMethod = m;
                                break;
                            }
                        }
                        _cpsCheckWinMethod = FindMethod(_cpsType, "CheckWinCondition", 1);
                        _cpsIsCombatEndingMethod = FindMethod(_cpsType, "IsCombatEnding", 0);
                    }

                    Type stType = _csAsm.GetType("CombatSolver.Engine.InCombat.Simulation.CombatPredictionState");
                    if (stType != null)
                    {
                        _simStateCombatStateProp = stType.GetProperty("CombatState", BindingFlags.Public | BindingFlags.Instance);
                        _simStateEnemiesProp = stType.GetProperty("Enemies", BindingFlags.Public | BindingFlags.Instance);
                        _simStateGetPlayerCombatState = stType.GetMethod("GetPlayerCombatState", new Type[] { typeof(Player) });
                        _simStateGetCreature = stType.GetMethod("GetCreature", new Type[] { typeof(Creature) });
                    }

                    _scsType = _csAsm.GetType("CombatSolver.SimulatedCombatState");
                    if (_scsType != null)
                    {
                        BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                        _scsRoundNumberProp = _scsType.GetProperty("RoundNumber", bf);
                        _scsCurrentSideProp = _scsType.GetProperty("CurrentSide", bf);
                        _scsEnemiesProp = _scsType.GetProperty("Enemies", bf);
                        _scsKnownEnemiesProp = _scsType.GetProperty("KnownEnemies", bf);
                        _scsBattlewornTimedOutProp = _scsType.GetProperty("BattlewornDummyTimedOut", bf);

                        _scsGetPlayerTurnNumber = FindMethod(_scsType, "GetPlayerTurnNumber", 1);
                        _scsAdvancePlayerTurn = FindMethod(_scsType, "AdvancePlayerTurn", 1);
                        _scsBeginSideTurn = FindMethod(_scsType, "BeginSideTurn", 1);
                        _scsSnapshotPowerAmounts = FindMethod(_scsType, "SnapshotPowerAmountsAtTurnStart", 1);
                        _scsShouldClearBlock = FindMethod(_scsType, "ShouldClearBlock", 2);
                        _scsConsumeEnergyNextTurn = FindMethod(_scsType, "ConsumeEnergyNextTurn", 1);
                        _scsPrepareBeforeHandDraw = FindMethod(_scsType, "PrepareBeforeHandDraw", 2);
                        _scsGetMaxHandSize = FindMethod(_scsType, "GetMaxHandSize", 1);
                        _scsTriggerAfterPlayerTurnStart = FindMethod(_scsType, "TriggerAfterPlayerTurnStart", 3);
                        _scsTriggerSideTurnStart = FindMethod(_scsType, "TriggerSideTurnStart", 5);
                        _scsTriggerAutoPrePlayEarly = FindMethod(_scsType, "TriggerAutoPrePlayEarly", 4);
                        _scsCommitHistoryCourseTurn = FindMethod(_scsType, "CommitHistoryCourseTurn", 1);
                        _scsNormalizeWithers = FindMethod(_scsType, "NormalizeAeonglassWithers", 1);
                        _scsNormalizeAfflictions = FindMethod(_scsType, "NormalizeCardAfflictions", 1);
                        _scsCountEtherealInHand = FindMethod(_scsType, "CountEtherealCardsInHand", 2);
                        _scsGetPotionAtSlot = FindMethod(_scsType, "GetPotionAtSlot", 2);
                        _scsIsPotionAvailable = FindMethod(_scsType, "IsPotionAvailable", 2);
                        _scsCanPerformMonsterMove = FindMethod(_scsType, "CanPerformMonsterMove", 2);
                        _scsCurrentMonsterMove = FindMethod(_scsType, "CurrentMonsterMove", 1);
                        _scsConsumeStunNextMove = FindMethod(_scsType, "ConsumeStunNextMove", 1);
                        _scsTryConsumeForcedMove = FindMethod(_scsType, "TryConsumeForcedMonsterMove", 3);
                        _scsAdjustMonsterMoveDamage = FindMethod(_scsType, "AdjustMonsterMoveDamage", 3);
                        _scsPrepareMonsterMovesNextRound = FindMethod(_scsType, "PrepareMonsterMovesForNextRound", 2);
                        _scsEffectivePowersMethod = FindMethod(_scsType, "EffectivePowers", 0);
                    }

                    _pteRunPhaseOne = FindStaticMethod("CombatSolver.PlayerTurnEndLifecycle", "RunPhaseOne", 4);
                    _pteRunPhaseTwo = FindStaticMethod("CombatSolver.PlayerTurnEndLifecycle", "RunPhaseTwo", 4);
                    _cpsTriggerPoison = FindStaticMethod("CombatSolver.CorePowerSupport", "TriggerPoison", 3);
                    _cpsTriggerEnemySideTurnEnd = FindStaticMethod("CombatSolver.CorePowerSupport", "TriggerEnemySideTurnEndEffects", 3);
                    _cpsTriggerAfterBlockCleared = FindStaticMethod("CombatSolver.CorePowerSupport", "TriggerAfterBlockCleared", 3);
                    _cpsApplyEnemyDeathPowers = FindStaticMethod("CombatSolver.CorePowerSupport", "ApplyEnemyDeathPowers", 4);
                    _cpsFlushHandAtTurnEnd = FindStaticMethod("CombatSolver.CorePowerSupport", "FlushPlayerHandAtTurnEnd", 3);
                    _mmsDamagePlayer = FindStaticMethod("CombatSolver.MonsterMoveSemantics", "DamagePlayer", 5);
                    _mmeApplyBeforeAttack = FindStaticMethod("CombatSolver.MonsterMoveEffects", "ApplyBeforeAttack", 4);
                    _mmeApply = FindStaticMethod("CombatSolver.MonsterMoveEffects", "Apply", 6);
                    _hmBeforeSideTurnStart = FindStaticMethod("CombatSolver.HookMirrors", "BeforeSideTurnStart", 3)
                        ?? FindStaticMethod("CombatSolver.Engine.InCombat.Mirrors.HookMirrors", "BeforeSideTurnStart", 3);
                    _hmShouldTakeExtraTurn = FindStaticMethod("CombatSolver.HookMirrors", "ShouldTakeExtraTurn", 3)
                        ?? FindStaticMethod("CombatSolver.Engine.InCombat.Mirrors.HookMirrors", "ShouldTakeExtraTurn", 3);
                    if (_cpsApplyEnemyDeathPowers != null)
                    {
                        var prms = _cpsApplyEnemyDeathPowers.GetParameters();
                        if (prms.Length >= 4 && prms[3].ParameterType.IsGenericType)
                        {
                            var gargs = prms[3].ParameterType.GetGenericArguments();
                            if (gargs.Length == 1) _processedDeathSetElemType = gargs[0];
                        }
                    }
                    _trsTriggerBeforeSideTurnStart = FindStaticMethod("CombatSolver.TurnStartRelicSupport", "TriggerBeforeSideTurnStart", 3);
                    _trsTriggerAfterEnergyReset = FindStaticMethod("CombatSolver.TurnStartRelicSupport", "TriggerAfterEnergyReset", 3);
                    _trsTriggerAfterEnergyResetLate = FindStaticMethod("CombatSolver.TurnStartRelicSupport", "TriggerAfterEnergyResetLate", 3);
                    _tpsTriggerBeforeSideTurnStart = FindStaticMethod("CombatSolver.TurnStartPowerSupport", "TriggerBeforeSideTurnStart", 3);
                    _ppsShouldResetEnergy = FindStaticMethod("CombatSolver.PersistentRelicSupport", "ShouldPlayerResetEnergy", 2);
                    _ppsTriggerAfterPreventBlockClear = FindStaticMethod("CombatSolver.PersistentRelicSupport", "TriggerAfterPreventingBlockClear", 3);
                    _persPowerGetModifiedMaxEnergy = FindStaticMethod("CombatSolver.PersistentPowerSupport", "GetModifiedMaxEnergy", 2);
                    _persPowerConsumeModifiedHandDraw = FindStaticMethod("CombatSolver.PersistentPowerSupport", "ConsumeModifiedHandDraw", 3);
                    _persPowerTriggerAfterEnergyReset = FindStaticMethod("CombatSolver.PersistentPowerSupport", "TriggerAfterEnergyReset", 3);
                    _elsTriggerAfterTurnStartOrbs = FindStaticMethod("CombatSolver.EnchantmentLifecycleSupport", "TriggerAfterTurnStartOrbs", 2);
                    _olsTriggerBeforeTurnEnd = FindStaticMethod("CombatSolver.OrbLifecycleSupport", "TriggerBeforeTurnEnd", 3);
                    _plsResolvePowerChanges = FindStaticMethod("CombatSolver.PowerLifecycleSupport", "ResolvePowerAmountChanges", 2);
                    _tpsCompensateHistory = FindStaticMethod("CombatSolver.TriggeredPowerSupport", "CompensateHistorySince", 3);

                    Type tccType = _csAsm.GetType("CombatSolver.TurnStartChoiceCursor");
                    Type reqType = _csAsm.GetType("CombatSolver.TurnStartChoiceRequest");
                    Type pccType = _csAsm.GetType("CombatSolver.PlanCardChoice");
                    Type pctType = _csAsm.GetType("CombatSolver.PlanCardToken");
                    Type ccsType = _csAsm.GetType("CombatSolver.CardChoiceSupport");
                    if (_scsType != null && tccType != null)
                    {
                        BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                        _scsBeginActionChoicesCursor = _scsType.GetMethod("BeginActionChoices", bf, null, new Type[] { tccType }, null);
                        _scsEndActionChoices = _scsType.GetMethod("EndActionChoices", bf, null, Type.EmptyTypes, null);
                    }
                    if (ccsType != null)
                    {
                        _ccsBuildAutoPolicyChoice = ccsType.GetMethod("BuildAutomaticPolicyChoice", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    }
                    if (reqType != null && pccType != null && tccType != null)
                    {
                        _reqSpecProp = reqType.GetProperty("Spec");
                        _reqEffectProp = reqType.GetProperty("Effect");
                        _reqSourcePileProp = reqType.GetProperty("SourcePile");
                        _reqSourceIdProp = reqType.GetProperty("SourceId");
                        _reqContextIdProp = reqType.GetProperty("ContextId");
                        _reqTimingProp = reqType.GetProperty("Timing");
                        _pccCtor = pccType.GetConstructors().Length > 0 ? pccType.GetConstructors()[0] : null;
                        if (pctType != null)
                        {
                            _emptyPlanCardTokenList = Activator.CreateInstance(typeof(List<>).MakeGenericType(pctType));
                        }
                        MethodInfo mAuto = tccType.GetMethod("ForAutomaticPolicy", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        MethodInfo mResolve = typeof(CombatSolverDualSimBackend).GetMethod("AutoResolveChoiceRequestInternal", BindingFlags.NonPublic | BindingFlags.Static);
                        if (mAuto != null && mResolve != null)
                        {
                            var param = Expression.Parameter(reqType, "req");
                            var call = Expression.Call(mResolve, Expression.Convert(param, typeof(object)));
                            var delType = typeof(Func<,>).MakeGenericType(reqType, pccType);
                            var lambda = Expression.Lambda(delType, Expression.Convert(call, pccType), param);
                            _autoChoiceCursor = mAuto.Invoke(null, new object[] { lambda.Compile() });
                        }
                    }
                }
                _metaInit = true;
            }
        }

        private static object CreateProcessedDeathSet()
        {
            Type elem = _processedDeathSetElemType ?? typeof(uint);
            return Activator.CreateInstance(typeof(HashSet<>).MakeGenericType(elem));
        }

        private object PushAutoActionChoices()
        {
            try
            {
                if (_simulatedCombat != null && _scsBeginActionChoicesCursor != null && _autoChoiceCursor != null)
                {
                    return _scsBeginActionChoicesCursor.Invoke(_simulatedCombat, new object[] { _autoChoiceCursor });
                }
            }
            catch { }
            return null;
        }

        private void PopAutoActionChoices(object prevCursor)
        {
            try
            {
                if (_simulatedCombat != null && _scsEndActionChoices != null && _autoChoiceCursor != null)
                {
                    _scsEndActionChoices.Invoke(_simulatedCombat, null);
                }
            }
            catch { }
        }

        private static object AutoResolveChoiceRequestInternal(object requestObj)
        {
            if (requestObj == null) return null;
            try
            {
                object spec = _reqSpecProp != null ? _reqSpecProp.GetValue(requestObj, null) : null;
                if (spec != null && _ccsBuildAutoPolicyChoice != null)
                {
                    object built = _ccsBuildAutoPolicyChoice.Invoke(null, new object[] { spec });
                    if (built != null) return built;
                }
                if (_pccCtor != null && _emptyPlanCardTokenList != null)
                {
                    return _pccCtor.Invoke(new object[]
                    {
                        _reqEffectProp != null ? _reqEffectProp.GetValue(requestObj, null) : null,
                        _reqSourcePileProp != null ? _reqSourcePileProp.GetValue(requestObj, null) : null,
                        _emptyPlanCardTokenList,
                        _reqSourceIdProp != null ? (_reqSourceIdProp.GetValue(requestObj, null) as string) ?? "" : "",
                        _reqContextIdProp != null ? (_reqContextIdProp.GetValue(requestObj, null) as string) ?? "" : "",
                        _reqTimingProp != null ? _reqTimingProp.GetValue(requestObj, null) : null
                    });
                }
            }
            catch { }
            return null;
        }

        private static MethodInfo FindMethod(Type t, string name, int paramCount)
        {
            if (t == null) return null;
            BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            foreach (var m in t.GetMethods(bf))
            {
                if (m.Name == name && m.GetParameters().Length == paramCount) return m;
            }
            return null;
        }

        private static MethodInfo FindStaticMethod(string typeName, string methodName, int paramCount)
        {
            if (_csAsm == null) return null;
            Type t = _csAsm.GetType(typeName);
            return FindMethod(t, methodName, paramCount);
        }
    }

    /// <summary>
    /// Directive #5.105 Phase 2: Formal Fork-safe Dual-Player Headless Combat Environment wrapper.
    /// Wraps CombatPredictionSimulator (or mock IDualSimBackend for unit testing) with dual-player
    /// turn cursor, unified action mask, enemy turn + cross-round rollover, and isomorphic observation JSON.
    /// </summary>
    public class DualCombatEnv
    {
        private IDualSimBackend _backend;
        private readonly IDualSimBackend _initialBackend;
        private readonly int _initialRoundNumber;
        private readonly DualCombatEnv _rootEnv;
        private int _roundNumber;
        private int _activeActor;
        private readonly bool[] _playerEndedTurn;
        private string _terminalStatus;
        private readonly int _maxRounds;
        private int _stepCount;
        private readonly List<string> _riskWarnings = new List<string>();
        private int _simHiveDazedDebt;
        private double _simEnrageSkillPenalty;
        private int _simCardsPlayedThisTurn;
        private double _simWitheringPlayPenalty;
        private double _simIntangiblePenalty;
        private readonly HashSet<int> _simSkittishTriggeredThisTurn = new HashSet<int>();
        private readonly HashSet<int> _simCrabRageKillApplied = new HashSet<int>();

        public int RoundNumber { get { return _roundNumber; } }
        public int ActiveActor { get { return _activeActor; } }
        public string TerminalStatus { get { return _terminalStatus; } }
        public int StepCount { get { return _stepCount; } }
        public int MaxRounds { get { return _maxRounds; } }
        public bool IsDone { get { return !string.Equals(_terminalStatus, "Ongoing", StringComparison.Ordinal); } }

        public DualCombatEnv(IDualSimBackend backend, int maxRounds = 50)
            : this(backend, null, backend != null ? backend.RoundNumber : 1, 0, null, "Ongoing", maxRounds, 0)
        {
        }

        private DualCombatEnv(
            IDualSimBackend backend,
            DualCombatEnv rootEnv,
            int roundNumber,
            int activeActor,
            bool[] playerEndedTurn,
            string terminalStatus,
            int maxRounds,
            int stepCount)
        {
            if (backend == null) throw new ArgumentNullException("backend");
            _backend = backend;
            _rootEnv = rootEnv;
            _initialBackend = (rootEnv != null && rootEnv._initialBackend != null) ? rootEnv._initialBackend : backend.Fork();
            _initialRoundNumber = (rootEnv != null) ? rootEnv._initialRoundNumber : roundNumber;
            _roundNumber = roundNumber;
            _maxRounds = Math.Max(1, maxRounds);
            _stepCount = stepCount;
            _terminalStatus = terminalStatus ?? "Ongoing";

            int pc = Math.Max(1, backend.PlayerCount);
            _playerEndedTurn = new bool[pc];
            if (playerEndedTurn != null)
            {
                Array.Copy(playerEndedTurn, _playerEndedTurn, Math.Min(playerEndedTurn.Length, pc));
            }
            else
            {
                for (int i = 0; i < pc; i++)
                {
                    _playerEndedTurn[i] = !backend.IsPlayerAlive(i);
                }
            }

            _activeActor = activeActor;
            if (!IsDone && (_activeActor < 0 || _activeActor >= pc || _playerEndedTurn[_activeActor] || !backend.IsPlayerAlive(_activeActor)))
            {
                _activeActor = FindNextAlivePendingActor(-1);
            }
            EvaluateTerminalStatus();
        }

        public static DualCombatEnv AttachLive(CombatState combatState, int maxRounds = 50)
        {
            var backend = CombatSolverDualSimBackend.CreateFromLiveCombat(combatState);
            var env = new DualCombatEnv(backend, maxRounds);
            return env;
        }

        public DualCombatEnv Fork()
        {
            IDualSimBackend clonedBackend = _backend.Fork();
            var forked = new DualCombatEnv(
                clonedBackend,
                _rootEnv ?? this,
                _roundNumber,
                _activeActor,
                _playerEndedTurn,
                _terminalStatus,
                _maxRounds,
                _stepCount);
            forked._simHiveDazedDebt = _simHiveDazedDebt;
            forked._simEnrageSkillPenalty = _simEnrageSkillPenalty;
            forked._simCardsPlayedThisTurn = _simCardsPlayedThisTurn;
            forked._simWitheringPlayPenalty = _simWitheringPlayPenalty;
            forked._simIntangiblePenalty = _simIntangiblePenalty;
            foreach (int idx in _simSkittishTriggeredThisTurn) forked._simSkittishTriggeredThisTurn.Add(idx);
            foreach (int idx in _simCrabRageKillApplied) forked._simCrabRageKillApplied.Add(idx);
            return forked;
        }

        public DualCombatEnv Reset()
        {
            _backend = _initialBackend.Fork();
            _roundNumber = _initialRoundNumber;
            _stepCount = 0;
            _terminalStatus = "Ongoing";
            _riskWarnings.Clear();
            _simHiveDazedDebt = 0;
            _simEnrageSkillPenalty = 0.0;
            _simCardsPlayedThisTurn = 0;
            _simWitheringPlayPenalty = 0.0;
            _simIntangiblePenalty = 0.0;
            _simSkittishTriggeredThisTurn.Clear();
            _simCrabRageKillApplied.Clear();
            for (int i = 0; i < _playerEndedTurn.Length; i++)
            {
                _playerEndedTurn[i] = !_backend.IsPlayerAlive(i);
            }
            _activeActor = FindNextAlivePendingActor(-1);
            EvaluateTerminalStatus();
            return this;
        }

        public List<DualEnvLegalAction> GetLegalActions()
        {
            if (IsDone || _activeActor < 0) return new List<DualEnvLegalAction>();
            return _backend.GetLegalActions(_activeActor);
        }

        public DualEnvStepResult Step(DualEnvAction action)
        {
            Stopwatch sw = Stopwatch.StartNew();
            var res = new DualEnvStepResult();

            if (IsDone)
            {
                sw.Stop();
                res.Ok = false;
                res.Error = "episode_already_terminal:" + _terminalStatus;
                res.Done = true;
                res.TerminalStatus = _terminalStatus;
                res.RoundNumber = _roundNumber;
                res.ActiveActor = _activeActor;
                res.StepCount = _stepCount;
                res.StepMs = sw.Elapsed.TotalMilliseconds;
                res.StateJson = GetStateJson();
                res.LegalActionsJson = GetLegalActionsJson();
                return res;
            }

            if (action == null)
            {
                sw.Stop();
                res.Ok = false;
                res.Error = "null_action";
                res.Done = false;
                res.TerminalStatus = _terminalStatus;
                res.RoundNumber = _roundNumber;
                res.ActiveActor = _activeActor;
                res.StepCount = _stepCount;
                res.StepMs = sw.Elapsed.TotalMilliseconds;
                res.StateJson = GetStateJson();
                res.LegalActionsJson = GetLegalActionsJson();
                return res;
            }

            if (action.Actor != _activeActor)
            {
                sw.Stop();
                res.Ok = false;
                res.Error = string.Format("wrong_active_actor:expected={0},got={1}", _activeActor, action.Actor);
                res.Done = false;
                res.TerminalStatus = _terminalStatus;
                res.RoundNumber = _roundNumber;
                res.ActiveActor = _activeActor;
                res.StepCount = _stepCount;
                res.StepMs = sw.Elapsed.TotalMilliseconds;
                res.StateJson = GetStateJson();
                res.LegalActionsJson = GetLegalActionsJson();
                return res;
            }

            string err = null;
            bool ok = false;
            string kind = action.Kind != null ? action.Kind.ToLowerInvariant() : "";

            try
            {
                if (kind == "play_card")
                {
                    DualEnvStateSnapshot preSnap = null;
                    DualEnvLegalAction chosenLegal = null;
                    try
                    {
                        preSnap = GetSnapshot();
                        var legals = _backend.GetLegalActions(action.Actor);
                        for (int li = 0; li < legals.Count; li++)
                        {
                            var la = legals[li];
                            if (la != null && string.Equals(la.Kind, "play_card", StringComparison.OrdinalIgnoreCase)
                                && la.HandIndex == action.HandIndex && la.TargetEnemyIndex == action.TargetEnemyIndex)
                            {
                                chosenLegal = la;
                                break;
                            }
                        }
                    }
                    catch { }
                    ok = _backend.TryPlayCard(action.Actor, action.HandIndex, action.TargetEnemyIndex, out err);
                    if (ok && preSnap != null)
                    {
                        TrackPostPlayMechanics(preSnap, GetSnapshot(), chosenLegal, action.TargetEnemyIndex);
                    }
                }
                else if (kind == "use_potion")
                {
                    ok = _backend.TryUsePotion(action.Actor, action.PotionSlot, action.TargetEnemyIndex, out err);
                }
                else if (kind == "end_turn")
                {
                    ok = true;
                    _playerEndedTurn[action.Actor] = true;
                    int nextActor = FindNextAlivePendingActor(action.Actor);
                    if (nextActor >= 0)
                    {
                        _activeActor = nextActor;
                    }
                    else
                    {
                        _simSkittishTriggeredThisTurn.Clear();
                        _simCardsPlayedThisTurn = 0;
                        _simWitheringPlayPenalty = 0.0;
                        _simIntangiblePenalty = 0.0;
            _simIntangiblePenalty = 0.0;
                        string rolloverErr;
                        _backend.FinishAllPlayersTurnAndRollover(out rolloverErr);
                        if (!string.IsNullOrEmpty(rolloverErr))
                        {
                            _riskWarnings.Add(rolloverErr);
                            err = rolloverErr;
                            ok = false;
                        }
                        EvaluateTerminalStatus();
                        if (!IsDone)
                        {
                            _roundNumber = _backend.RoundNumber > _roundNumber ? _backend.RoundNumber : (_roundNumber + 1);
                            if (_roundNumber > _maxRounds)
                            {
                                _terminalStatus = "Truncated";
                            }
                            else
                            {
                                for (int i = 0; i < _playerEndedTurn.Length; i++)
                                {
                                    _playerEndedTurn[i] = !_backend.IsPlayerAlive(i);
                                }
                                _activeActor = FindNextAlivePendingActor(-1);
                            }
                        }
                    }
                }
                else
                {
                    err = "unknown_action_kind:" + kind;
                }
            }
            catch (Exception ex)
            {
                ok = false;
                err = ex.GetType().Name + ": " + ex.Message;
                _riskWarnings.Add(err);
            }

            if (ok)
            {
                _stepCount++;
            }

            EvaluateTerminalStatus();
            sw.Stop();

            if (_backend.HasPredictionRisk())
            {
                _riskWarnings.Add("simulator_prediction_risk");
            }

            res.Ok = ok;
            res.Error = err;
            res.Done = IsDone;
            res.TerminalStatus = _terminalStatus;
            res.RoundNumber = _roundNumber;
            res.ActiveActor = _activeActor;
            res.StepCount = _stepCount;
            res.StepMs = sw.Elapsed.TotalMilliseconds;
            res.StateJson = GetStateJson();
            res.LegalActionsJson = GetLegalActionsJson();
            res.RiskWarnings.AddRange(_riskWarnings);
            return res;
        }

        private int FindNextAlivePendingActor(int afterActor)
        {
            int pc = _playerEndedTurn.Length;
            for (int offset = 1; offset <= pc; offset++)
            {
                int idx = (afterActor + offset + pc) % pc;
                if (idx == afterActor && afterActor >= 0) continue;
                if (!_playerEndedTurn[idx] && _backend.IsPlayerAlive(idx))
                {
                    return idx;
                }
            }
            // Fallback check starting from 0
            for (int i = 0; i < pc; i++)
            {
                if (!_playerEndedTurn[i] && _backend.IsPlayerAlive(i)) return i;
            }
            return -1;
        }

        private void EvaluateTerminalStatus()
        {
            if (IsDone) return;
            if (_backend.IsCombatWin())
            {
                _terminalStatus = "Victory";
                _activeActor = -1;
            }
            else if (_backend.IsCombatDefeat())
            {
                _terminalStatus = "Defeat";
                _activeActor = -1;
            }
        }

        public DualEnvStateSnapshot GetSnapshot()
        {
            return _backend.CaptureSnapshot(_roundNumber, _activeActor, _playerEndedTurn, _terminalStatus, _stepCount);
        }

        public string GetStateJson()
        {
            DualEnvStateSnapshot snap = GetSnapshot();
            StringBuilder sb = new StringBuilder(2048);
            sb.Append("{\"turn\":").Append(snap.RoundNumber)
              .Append(",\"round\":").Append(snap.RoundNumber)
              .Append(",\"active_actor\":").Append(snap.ActiveActor)
              .Append(",\"actor\":\"").Append(snap.ActiveActor >= 0 ? ("P" + (snap.ActiveActor + 1)) : "NONE").Append("\"")
              .Append(",\"terminal_status\":\"").Append(BattleTraceRecorder.EscapeJson(snap.TerminalStatus)).Append("\"")
              .Append(",\"step_count\":").Append(snap.StepCount)
              .Append(",\"has_risk\":").Append(snap.HasRisk ? "true" : "false")
              .Append(",\"player_ended_turn\":[");
            for (int i = 0; i < snap.PlayerEndedTurn.Length; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append(snap.PlayerEndedTurn[i] ? "true" : "false");
            }
            sb.Append("],\"players\":[");
            for (int i = 0; i < snap.Players.Count; i++)
            {
                DualEnvPlayerSnapshot p = snap.Players[i];
                if (i > 0) sb.Append(",");
                sb.Append("{\"actor\":\"").Append(BattleTraceRecorder.EscapeJson(p.ActorName))
                  .Append("\",\"idx\":").Append(p.ActorIndex)
                  .Append(",\"character\":\"").Append(BattleTraceRecorder.EscapeJson(p.CharacterId))
                  .Append("\",\"hp\":").Append(p.Hp)
                  .Append(",\"max_hp\":").Append(p.MaxHp)
                  .Append(",\"block\":").Append(p.Block)
                  .Append(",\"energy\":").Append(p.Energy)
                  .Append(",\"stars\":").Append(p.Stars)
                  .Append(",\"alive\":").Append(p.IsAlive ? "true" : "false")
                  .Append(",\"draw_n\":").Append(p.DrawCount)
                  .Append(",\"disc_n\":").Append(p.DiscardCount)
                  .Append(",\"exhaust_n\":").Append(p.ExhaustCount)
                  .Append(",\"hand\":[");
                for (int h = 0; h < p.HandCards.Count; h++)
                {
                    if (h > 0) sb.Append(",");
                    sb.Append("\"").Append(BattleTraceRecorder.EscapeJson(p.HandCards[h])).Append("\"");
                }
                sb.Append("],\"potions\":[");
                for (int pt = 0; pt < p.PotionIds.Count; pt++)
                {
                    if (pt > 0) sb.Append(",");
                    sb.Append("\"").Append(BattleTraceRecorder.EscapeJson(p.PotionIds[pt])).Append("\"");
                }
                sb.Append("],\"powers\":[");
                for (int pw = 0; pw < p.Powers.Count; pw++)
                {
                    if (pw > 0) sb.Append(",");
                    sb.Append("\"").Append(BattleTraceRecorder.EscapeJson(p.Powers[pw])).Append("\"");
                }
                sb.Append("]}");
            }
            sb.Append("],\"enemies\":[");
            for (int i = 0; i < snap.Enemies.Count; i++)
            {
                DualEnvEnemySnapshot e = snap.Enemies[i];
                if (i > 0) sb.Append(",");
                sb.Append("{\"idx\":").Append(e.Index)
                  .Append(",\"id\":\"").Append(BattleTraceRecorder.EscapeJson(e.Id))
                  .Append("\",\"name\":\"").Append(BattleTraceRecorder.EscapeJson(e.Name))
                  .Append("\",\"hp\":").Append(e.Hp)
                  .Append(",\"max_hp\":").Append(e.MaxHp)
                  .Append(",\"block\":").Append(e.Block)
                  .Append(",\"alive\":").Append(e.IsAlive ? "true" : "false")
                  .Append(",\"intent\":\"").Append(BattleTraceRecorder.EscapeJson(e.Intent))
                  .Append("\",\"intent_dmg\":").Append(e.IntentDamage)
                  .Append(",\"intent_hits\":").Append(e.IntentHits)
                  .Append(",\"powers\":[");
                for (int pw = 0; pw < e.Powers.Count; pw++)
                {
                    if (pw > 0) sb.Append(",");
                    sb.Append("\"").Append(BattleTraceRecorder.EscapeJson(e.Powers[pw])).Append("\"");
                }
                sb.Append("]}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        public string GetLegalActionsJson()
        {
            List<DualEnvLegalAction> actions = GetLegalActions();
            StringBuilder sb = new StringBuilder(512);
            sb.Append("[");
            for (int i = 0; i < actions.Count; i++)
            {
                DualEnvLegalAction a = actions[i];
                if (i > 0) sb.Append(",");
                sb.Append("{\"kind\":\"").Append(BattleTraceRecorder.EscapeJson(a.Kind))
                  .Append("\",\"actor\":").Append(a.Actor)
                  .Append(",\"hand_index\":").Append(a.HandIndex)
                  .Append(",\"potion_slot\":").Append(a.PotionSlot)
                  .Append(",\"target_enemy_index\":").Append(a.TargetEnemyIndex)
                  .Append(",\"card_id\":\"").Append(BattleTraceRecorder.EscapeJson(a.CardId ?? ""))
                  .Append("\",\"energy_cost\":").Append(a.EnergyCost)
                  .Append(",\"target_type\":\"").Append(BattleTraceRecorder.EscapeJson(a.TargetType ?? ""))
                  .Append("\",\"potion_id\":\"").Append(BattleTraceRecorder.EscapeJson(a.PotionId ?? ""))
                  .Append("\"}");
            }
            sb.Append("]");
            return sb.ToString();
        }

        /// <summary>
        /// Directive #5.236 Task 3: Pure lookahead terminal evaluator for THE_INSATIABLE (Sandpit countdown +
        /// FRANTIC_ESCAPE survival) vs lethal bypass. Ending turn with sandpit <= 1 while boss lives is lethal (-15000).
        /// </summary>
        public static double EvaluateInsatiableLookaheadPure(
            int sandpitRemainingAfterSim,
            bool boardCleared,
            double simDamage)
        {
            if (boardCleared) return 120.0;
            double adj = (sandpitRemainingAfterSim > 0 && sandpitRemainingAfterSim <= 2)
                ? simDamage * 0.70
                : simDamage * 0.45;
            if (sandpitRemainingAfterSim > 0 && sandpitRemainingAfterSim <= 1)
            {
                adj -= 15000.0;
            }
            return adj;
        }

        /// <summary>
        /// Directive #5.236 Task 3 & #5.254: Pure lookahead terminal evaluator for KNOWLEDGE_DEMON (957 HP CurseOfKnowledge + DPS race).
        /// Boosts early-round (T1-T4) core scaling powers, team Vulnerable burst setup, and high-efficiency damage
        /// while discouraging passive over-blocking on non-attack / low-attack turns.
        /// </summary>
        public static double EvaluateKnowledgeDemonLookaheadPure(
            int roundNumber,
            bool boardCleared,
            double simDamage,
            double powerInvestmentValue,
            bool appliedVulnerableThisTurn,
            int disintegrationStacks,
            double endBlockGain,
            bool savedLethalIncoming)
        {
            if (boardCleared) return 120.0;
            bool earlyRace = roundNumber <= 4;
            double dmgWeight = earlyRace ? 0.65 : 0.45;
            if (disintegrationStacks > 0) dmgWeight += 0.25;
            double adj = simDamage * dmgWeight;
            if (powerInvestmentValue > 0.0)
            {
                adj += powerInvestmentValue * (earlyRace ? 0.55 : 0.25);
            }
            if (appliedVulnerableThisTurn)
            {
                adj += earlyRace ? 32.0 : 18.0;
            }
            if (earlyRace && !savedLethalIncoming && simDamage <= 0.0 && powerInvestmentValue <= 0.0
                && !appliedVulnerableThisTurn && endBlockGain > 0.0)
            {
                adj -= 16.0;
            }
            return adj;
        }

        public static bool HasPowerInList(List<string> powers, string prefix)
        {
            return GetPowerAmountFromList(powers, prefix) > 0;
        }

        public static int GetPowerAmountFromList(List<string> powers, string prefix)
        {
            if (powers == null || string.IsNullOrEmpty(prefix)) return 0;
            string uPref = prefix.ToUpperInvariant();
            int best = 0;
            for (int i = 0; i < powers.Count; i++)
            {
                string raw = powers[i];
                if (string.IsNullOrEmpty(raw)) continue;
                string up = raw.ToUpperInvariant();
                if (!up.Contains(uPref)) continue;
                int idx = up.LastIndexOf(':');
                int val = 1;
                if (idx >= 0)
                {
                    int parsed;
                    if (int.TryParse(up.Substring(idx + 1), out parsed)) val = parsed;
                }
                if (val > best) best = val;
            }
            return best;
        }

        public static int ComputeBackAttackAdjustedDamage(int rawDamage, bool hasBackAttack, bool facingAway)
        {
            if (rawDamage <= 0 || !hasBackAttack || !facingAway) return Math.Max(0, rawDamage);
            return (int)Math.Floor(rawDamage * 1.5);
        }

        public static int ComputeSnapshotTotalIncomingDamage(DualEnvStateSnapshot snap)
        {
            if (snap == null || snap.Enemies == null) return 0;
            int total = 0;
            for (int i = 0; i < snap.Enemies.Count; i++)
            {
                DualEnvEnemySnapshot e = snap.Enemies[i];
                if (e == null || !e.IsAlive || e.Hp <= 0) continue;
                int hits = Math.Max(1, e.IntentHits);
                if (e.IntentDamage <= 0) continue;
                bool hasBack = HasPowerInList(e.Powers, "BACK_ATTACK_LEFT") || HasPowerInList(e.Powers, "BACK_ATTACK_RIGHT");
                int perHit = hasBack ? ComputeBackAttackAdjustedDamage(e.IntentDamage, true, true) : e.IntentDamage;
                total += perHit * hits;
            }
            return total;
        }

        public static int ApplyCrabRageKillTrigger(DualEnvStateSnapshot snap, int killedEnemyIndex)
        {
            if (snap == null || snap.Enemies == null) return 0;
            int triggered = 0;
            for (int i = 0; i < snap.Enemies.Count; i++)
            {
                if (i == killedEnemyIndex) continue;
                DualEnvEnemySnapshot e = snap.Enemies[i];
                if (e == null || !e.IsAlive || e.Hp <= 0) continue;
                if (!HasPowerInList(e.Powers, "CRAB_RAGE")) continue;
                e.Block += 99;
                AddOrIncrementPowerInList(e.Powers, "POWER.STRENGTH_POWER", 5);
                triggered++;
            }
            return triggered;
        }

        private static void AddOrIncrementPowerInList(List<string> powers, string powerKey, int delta)
        {
            if (powers == null || string.IsNullOrEmpty(powerKey) || delta == 0) return;
            string uKey = powerKey.ToUpperInvariant();
            for (int i = 0; i < powers.Count; i++)
            {
                string raw = powers[i];
                if (string.IsNullOrEmpty(raw)) continue;
                string up = raw.ToUpperInvariant();
                if (!up.Contains(uKey) && !up.Contains("STRENGTH_POWER")) continue;
                int idx = raw.LastIndexOf(':');
                int cur = 0;
                if (idx >= 0) int.TryParse(raw.Substring(idx + 1), out cur);
                string baseId = idx >= 0 ? raw.Substring(0, idx) : raw;
                powers[i] = baseId + ":" + (cur + delta);
                return;
            }
            powers.Add(powerKey + ":" + delta);
        }

        public static double ComputeVitalSparkSkillPenalty(
            int vitalSparkAmount,
            int prismAttackHits,
            bool isSkill,
            double effBlock,
            double incomingDamage,
            int actorHp)
        {
            if (!isSkill || vitalSparkAmount <= 0) return 0.0;
            int hits = Math.Max(1, prismAttackHits);
            double corruptionCost = vitalSparkAmount * hits * 3.5;
            bool savesLethal = incomingDamage >= actorHp && effBlock > vitalSparkAmount;
            if (savesLethal) return 0.0;
            if (incomingDamage <= 0.0 || effBlock <= corruptionCost)
            {
                return -(corruptionCost + 8.0);
            }
            return -(vitalSparkAmount * 2.5);
        }

        public static int ComputePersonalHiveDazedAdded(int attackHits, int personalHiveAmount, bool targetKilled)
        {
            if (targetKilled || personalHiveAmount <= 0 || attackHits <= 0) return 0;
            return attackHits * personalHiveAmount;
        }

        public static double ComputePersonalHiveDazedPenalty(int totalDazedDebt)
        {
            if (totalDazedDebt <= 0) return 0.0;
            return -(totalDazedDebt * 12.0);
        }

        public static double EvaluateInfestedPowerLookaheadPure(
            int infestedAmount,
            int roundNumber,
            double simDamage,
            bool killedInfestedBody,
            bool keepsAoeOrEnergy)
        {
            if (infestedAmount <= 0) return 0.0;
            double adj = simDamage * (roundNumber <= 5 ? 0.55 : 0.40);
            if (killedInfestedBody)
            {
                double spawnThreat = 18.0 * infestedAmount;
                if (keepsAoeOrEnergy) spawnThreat *= 0.45;
                adj += 25.0 - spawnThreat;
            }
            return adj;
        }

        public static int ComputeSkittishEffectiveDamage(
            int attackDamage,
            int targetCurrentBlock,
            int skittishAmount,
            bool skittishAlreadyTriggeredThisTurn,
            out int triggeredBlock)
        {
            triggeredBlock = 0;
            if (attackDamage <= 0) return 0;
            int postBlock = attackDamage - Math.Max(0, targetCurrentBlock);
            if (postBlock <= 0) return 0;
            if (!skittishAlreadyTriggeredThisTurn && skittishAmount > 0)
            {
                triggeredBlock = skittishAmount;
                return Math.Max(0, postBlock - skittishAmount);
            }
            return postBlock;
        }

        public static double ScoreSkittishTargetFocus(
            int targetHp,
            int targetMaxHp,
            int skittishAmount,
            bool targetSkittishAlreadyTriggered,
            int attackDamage,
            bool hasFollowUpBreakthrough,
            bool isLowestHpTarget)
        {
            if (skittishAmount <= 0) return 0.0;
            double adj = 0.0;
            if (targetSkittishAlreadyTriggered)
            {
                adj += 28.0;
            }
            else if (attackDamage > 0 && attackDamage <= skittishAmount && !hasFollowUpBreakthrough)
            {
                adj -= 26.0;
            }
            if (isLowestHpTarget) adj += 14.0;
            else if (targetMaxHp > 0 && targetHp < targetMaxHp) adj += 6.0;
            return adj;
        }

        public static double ComputeEnrageSkillPenalty(
            int enrageAmount,
            bool isSkill,
            double effBlock,
            double incomingDamage,
            int actorHp)
        {
            if (!isSkill || enrageAmount <= 0) return 0.0;
            bool savesLethal = actorHp > 0 && incomingDamage >= actorHp && (incomingDamage - effBlock) < actorHp;
            if (savesLethal) return 0.0;
            double enrageCost = enrageAmount * 14.0 + 10.0;
            if (incomingDamage > 0.0 && effBlock >= incomingDamage && effBlock > enrageCost)
            {
                return -(enrageAmount * 6.0);
            }
            return -enrageCost;
        }

        public static double ComputePainfulStabsBlockBonus(
            int stabsAmount,
            double incomingDamage,
            double playerBlock)
        {
            if (stabsAmount <= 0 || incomingDamage <= 0.0) return 0.0;
            if (playerBlock >= incomingDamage)
            {
                return 28.0 + Math.Min(12.0, stabsAmount * 4.0);
            }
            double unblocked = incomingDamage - Math.Max(0.0, playerBlock);
            return -Math.Min(36.0, 12.0 + stabsAmount * 6.0 + unblocked * 0.5);
        }

        public static double EvaluateAeonglassDoomLookaheadPure(
            int playerDoom,
            int playerHp,
            double bossMissingHp,
            double playerBlock,
            int roundNumber)
        {
            if (playerHp > 0 && playerDoom >= playerHp)
            {
                return -12000.0;
            }
            bool highUrgency = (playerHp > 0 && playerDoom >= playerHp * 0.45) || roundNumber >= 5;
            double dmgWeight = highUrgency ? 0.75 : 0.45;
            double adj = bossMissingHp * dmgWeight;
            if (highUrgency && bossMissingHp <= 0.0 && playerBlock > 0.0)
            {
                adj -= Math.Min(20.0, playerBlock * 0.35);
            }
            return adj;
        }

        public static double ComputeWitheringPlayPenalty(
            int witheringAmount,
            int cardsPlayedThisTurn,
            double cardValue)
        {
            if (witheringAmount <= 0 || cardsPlayedThisTurn <= 0) return 0.0;
            if (cardValue >= 18.0) return -(witheringAmount * 1.5);
            return -(witheringAmount * 4.0);
        }

        public static double ComputeQueenFocusWeightedDamage(
            bool hasAliveQueen,
            bool isQueen,
            bool isMinion,
            double missingHp,
            bool minionKilled)
        {
            if (missingHp <= 0.0) return 0.0;
            if (!hasAliveQueen) return missingHp;
            if (isQueen) return missingHp * 1.4;
            if (isMinion) return missingHp * (minionKilled ? 0.75 : 0.25);
            return missingHp;
        }

        public static int ComputeIntangibleCappedDamage(int rawDamage, int hits, bool targetHasIntangible)
        {
            if (rawDamage <= 0 || hits <= 0) return 0;
            if (targetHasIntangible) return Math.Min(1, rawDamage) * hits;
            return rawDamage * hits;
        }

        public static double ScoreIntangibleTurnAction(
            bool targetHasIntangible,
            bool isAttack,
            int rawDamage,
            int hits,
            bool isPowerOrSetup,
            bool isBlock)
        {
            if (!targetHasIntangible) return 0.0;
            if (isAttack && hits <= 1 && rawDamage >= 10) return -26.0;
            if (isPowerOrSetup || isBlock) return 16.0;
            return 0.0;
        }

        private void TrackPostPlayMechanics(DualEnvStateSnapshot preSnap, DualEnvStateSnapshot postSnap, DualEnvLegalAction legal, int targetEnemyIndex)
        {
            if (preSnap == null || preSnap.Enemies == null) return;
            _simCardsPlayedThisTurn++;
            bool isAttack = legal != null && !string.IsNullOrEmpty(legal.CardId) && postSnap != null
                && (string.IsNullOrEmpty(legal.CardType) || string.Equals(legal.CardType, "Attack", StringComparison.OrdinalIgnoreCase));
            bool isSkill = legal != null && string.Equals(legal.CardType, "Skill", StringComparison.OrdinalIgnoreCase);
            bool isPower = legal != null && string.Equals(legal.CardType, "Power", StringComparison.OrdinalIgnoreCase);

            int maxEnrage = 0;
            int maxWithering = 0;
            bool anyAliveIntangible = false;
            bool targetHasIntangible = false;
            int totalDmgDealt = 0;
            // Detect enemy kills during play_card for CrabRage trigger tracking
            if (postSnap != null && postSnap.Enemies != null)
            {
                for (int i = 0; i < preSnap.Enemies.Count && i < postSnap.Enemies.Count; i++)
                {
                    DualEnvEnemySnapshot before = preSnap.Enemies[i];
                    DualEnvEnemySnapshot after = postSnap.Enemies[i];
                    if (before != null && before.IsAlive && before.Hp > 0)
                    {
                        int enr = GetPowerAmountFromList(before.Powers, "ENRAGE_POWER");
                        if (enr > maxEnrage) maxEnrage = enr;
                        int wth = GetPowerAmountFromList(before.Powers, "WITHERING_PRESENCE_POWER");
                        if (wth > maxWithering) maxWithering = wth;
                        if (HasPowerInList(before.Powers, "INTANGIBLE_POWER"))
                        {
                            anyAliveIntangible = true;
                            if (i == targetEnemyIndex || targetEnemyIndex < 0) targetHasIntangible = true;
                        }
                    }
                    if (before != null && before.IsAlive && before.Hp > 0 && after != null && (!after.IsAlive || after.Hp <= 0))
                    {
                        if (_simCrabRageKillApplied.Add(i))
                        {
                            ApplyCrabRageKillTrigger(postSnap, i);
                        }
                    }
                    if (before != null && after != null)
                    {
                        int dmgDealt = Math.Max(0, before.Hp - after.Hp);
                        totalDmgDealt += dmgDealt;
                        if (dmgDealt > 0)
                        {
                            int skAmt = GetPowerAmountFromList(before.Powers, "SKITTISH_POWER");
                            if (skAmt > 0) _simSkittishTriggeredThisTurn.Add(i);
                            int hiveAmt = GetPowerAmountFromList(before.Powers, "PERSONAL_HIVE_POWER");
                            if (hiveAmt > 0 && after.IsAlive && after.Hp > 0 && isAttack)
                            {
                                _simHiveDazedDebt += ComputePersonalHiveDazedAdded(1, hiveAmt, false);
                            }
                        }
                    }
                }
            }
            if ((maxEnrage > 0 || maxWithering > 0 || anyAliveIntangible) && legal != null && preSnap.Players != null && postSnap != null && postSnap.Players != null)
            {
                int aIdx = legal.Actor;
                if (aIdx >= 0 && aIdx < preSnap.Players.Count && aIdx < postSnap.Players.Count)
                {
                    var preP = preSnap.Players[aIdx];
                    var postP = postSnap.Players[aIdx];
                    if (preP != null && postP != null)
                    {
                        double effBlk = Math.Max(0, postP.Block - preP.Block);
                        if (maxEnrage > 0 && isSkill)
                        {
                            double incDmg = ComputeSnapshotTotalIncomingDamage(preSnap);
                            _simEnrageSkillPenalty += ComputeEnrageSkillPenalty(maxEnrage, true, effBlk, incDmg, preP.Hp);
                        }
                        if (maxWithering > 0)
                        {
                            double cardVal = totalDmgDealt + effBlk;
                            _simWitheringPlayPenalty += ComputeWitheringPlayPenalty(maxWithering, _simCardsPlayedThisTurn, cardVal);
                        }
                        if (anyAliveIntangible)
                        {
                            int estRaw = totalDmgDealt >= 10 ? totalDmgDealt : (legal.EnergyCost >= 1 ? 10 : totalDmgDealt);
                            _simIntangiblePenalty += ScoreIntangibleTurnAction(
                                targetHasIntangible, isAttack, estRaw, 1, isPower, effBlk > 0.0 && !isAttack);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Rollout snapshot lookahead heuristic using live DualEnvStateSnapshot (supports Insatiable, KnowledgeDemon,
        /// CrabRage/BackAttack, VitalSpark, PersonalHive, Infested, Skittish, TestSubject, Aeonglass, and Queen).
        /// </summary>
        public double EvaluateRolloutStateHeuristic(int actorIndex = 0)
        {
            return EvaluateRolloutStateHeuristicCore(
                GetSnapshot(), actorIndex, _simHiveDazedDebt, _simSkittishTriggeredThisTurn,
                _simEnrageSkillPenalty, _simWitheringPlayPenalty, _simIntangiblePenalty);
        }

        public static double EvaluateRolloutStateHeuristicSnapshot(DualEnvStateSnapshot snap, int actorIndex = 0)
        {
            return EvaluateRolloutStateHeuristicCore(snap, actorIndex, 0, null, 0.0, 0.0, 0.0);
        }

        private static double EvaluateRolloutStateHeuristicCore(
            DualEnvStateSnapshot snap,
            int actorIndex,
            int simHiveDazedDebt,
            HashSet<int> simSkittishTriggeredThisTurn,
            double simEnrageSkillPenalty,
            double simWitheringPlayPenalty,
            double simIntangiblePenalty)
        {
            if (snap == null) return 0.0;
            if (string.Equals(snap.TerminalStatus, "Defeat", StringComparison.Ordinal)) return -15000.0;

            bool hasAdaptableEnemy = false;
            bool hasAliveQueen = false;
            bool hasQueenMinion = false;
            if (snap.Enemies != null)
            {
                for (int i = 0; i < snap.Enemies.Count; i++)
                {
                    var e = snap.Enemies[i];
                    if (e == null) continue;
                    string eid = (e.Id ?? "").ToUpperInvariant();
                    if (HasPowerInList(e.Powers, "ADAPTABLE_POWER") || HasPowerInList(e.Powers, "ADAPTABLE"))
                    {
                        hasAdaptableEnemy = true;
                    }
                    if (e.IsAlive && e.Hp > 0 && eid.Contains("QUEEN"))
                    {
                        hasAliveQueen = true;
                    }
                    if (HasPowerInList(e.Powers, "MINION_POWER"))
                    {
                        hasQueenMinion = true;
                    }
                }
            }
            bool isVictory = string.Equals(snap.TerminalStatus, "Victory", StringComparison.Ordinal);
            if (isVictory && !hasAdaptableEnemy) return 5000.0;

            bool hasInsatiable = false;
            bool hasKnowledgeDemon = false;
            bool hasAeonglass = false;
            bool hasCrabRage = false;
            bool crabPartnerDiedWithAlive = false;
            int crabSurvivingCount = 0;
            int crabDeadCount = 0;
            int vitalSparkMax = 0;
            int prismHits = 0;
            int infestedMax = 0;
            double infestedMissingHp = 0.0;
            bool infestedKilledAny = false;
            int skittishMax = 0;
            int skittishTriggeredCount = 0;
            int stabsMax = 0;
            int sandpit = 0;
            int disint = 0;
            int playerDoom = 0;
            double bossMissingHp = 0.0;
            bool anyVulnOnBoss = false;
            bool queenFocusMode = hasAliveQueen && hasQueenMinion;

            if (snap.Enemies != null)
            {
                for (int i = 0; i < snap.Enemies.Count; i++)
                {
                    var e = snap.Enemies[i];
                    if (e == null) continue;
                    string eid = (e.Id ?? "").ToUpperInvariant();
                    bool cr = HasPowerInList(e.Powers, "CRAB_RAGE");
                    bool isQueen = eid.Contains("QUEEN");
                    bool isMinion = HasPowerInList(e.Powers, "MINION_POWER");
                    if (e.IsAlive && e.Hp > 0)
                    {
                        if (cr) crabSurvivingCount++;
                        int vsAmt = GetPowerAmountFromList(e.Powers, "VITAL_SPARK_POWER");
                        if (vsAmt > vitalSparkMax)
                        {
                            vitalSparkMax = vsAmt;
                            prismHits = Math.Max(prismHits, e.IntentHits);
                        }
                        int infAmt = GetPowerAmountFromList(e.Powers, "INFESTED_POWER");
                        if (infAmt > infestedMax) infestedMax = infAmt;
                        if (infAmt > 0) infestedMissingHp += Math.Max(0, e.MaxHp - e.Hp);
                        int skAmt = GetPowerAmountFromList(e.Powers, "SKITTISH_POWER");
                        if (skAmt > skittishMax) skittishMax = skAmt;
                        if (skAmt > 0 && simSkittishTriggeredThisTurn != null && simSkittishTriggeredThisTurn.Contains(e.Index)) skittishTriggeredCount++;
                        int stAmt = GetPowerAmountFromList(e.Powers, "PAINFUL_STABS_POWER");
                        if (stAmt > stabsMax) stabsMax = stAmt;

                        double eMissing = Math.Max(0, e.MaxHp - e.Hp);
                        bossMissingHp += queenFocusMode
                            ? ComputeQueenFocusWeightedDamage(true, isQueen, isMinion, eMissing, false)
                            : eMissing;
                        if (eid.Contains("THE_INSATIABLE")) hasInsatiable = true;
                        if (eid.Contains("KNOWLEDGE_DEMON")) hasKnowledgeDemon = true;
                        if (eid.Contains("AEONGLASS") || HasPowerInList(e.Powers, "WITHERING_PRESENCE_POWER")) hasAeonglass = true;
                        if (e.Powers != null)
                        {
                            for (int pi = 0; pi < e.Powers.Count; pi++)
                            {
                                string pw = (e.Powers[pi] ?? "").ToUpperInvariant();
                                if (pw.Contains("SANDPIT"))
                                {
                                    int idx = pw.LastIndexOf(':');
                                    int val;
                                    if (idx >= 0 && int.TryParse(pw.Substring(idx + 1), out val) && val > 0 && (sandpit == 0 || val < sandpit)) sandpit = val;
                                }
                                if (pw.Contains("VULNERABLE")) anyVulnOnBoss = true;
                            }
                        }
                    }
                    else
                    {
                        if (cr) crabDeadCount++;
                        if (HasPowerInList(e.Powers, "INFESTED_POWER")) infestedKilledAny = true;
                        bossMissingHp += queenFocusMode
                            ? ComputeQueenFocusWeightedDamage(true, isQueen, isMinion, e.MaxHp, true)
                            : e.MaxHp;
                    }
                }
            }
            if (crabSurvivingCount > 0 && (crabDeadCount > 0 || crabSurvivingCount >= 2)) hasCrabRage = true;
            if (crabDeadCount > 0 && crabSurvivingCount > 0) crabPartnerDiedWithAlive = true;

            double playerBlk = 0.0;
            int playerEnergy = 0;
            int actorHp = 0;
            if (snap.Players != null)
            {
                for (int i = 0; i < snap.Players.Count; i++)
                {
                    var p = snap.Players[i];
                    if (p == null) continue;
                    if (i == actorIndex)
                    {
                        playerBlk = p.Block;
                        playerEnergy = p.Energy;
                        actorHp = p.Hp;
                    }
                    if (p.Powers != null)
                    {
                        for (int pi = 0; pi < p.Powers.Count; pi++)
                        {
                            string pw = (p.Powers[pi] ?? "").ToUpperInvariant();
                            int idx = pw.LastIndexOf(':');
                            int val = 0;
                            if (idx >= 0) int.TryParse(pw.Substring(idx + 1), out val);
                            if (pw.Contains("SANDPIT") && val > 0 && (sandpit == 0 || val < sandpit)) sandpit = val;
                            if (pw.Contains("DISINTEGRATION") && val > disint) disint = val;
                            if (pw.Contains("DOOM_POWER") && val > playerDoom) playerDoom = val;
                        }
                    }
                }
            }

            double score = bossMissingHp;
            if (isVictory && hasAdaptableEnemy)
            {
                score += 220.0; // Phase P1/P2 respawn progress bonus (NOT terminal +5000 Victory)
            }
            if (hasInsatiable)
            {
                score += EvaluateInsatiableLookaheadPure(sandpit, false, bossMissingHp);
            }
            if (hasKnowledgeDemon)
            {
                score += EvaluateKnowledgeDemonLookaheadPure(
                    snap.RoundNumber, false, bossMissingHp, 0.0, anyVulnOnBoss, disint, playerBlk, false);
            }
            if (hasAeonglass || playerDoom > 0)
            {
                score += EvaluateAeonglassDoomLookaheadPure(playerDoom, actorHp, bossMissingHp, playerBlk, snap.RoundNumber);
            }
            if (stabsMax > 0)
            {
                double totalIncoming = ComputeSnapshotTotalIncomingDamage(snap);
                score += ComputePainfulStabsBlockBonus(stabsMax, totalIncoming, playerBlk);
            }
            if (hasCrabRage && crabPartnerDiedWithAlive)
            {
                score -= 45.0; // Unfinished enraged partner penalty vs clean dual burn
            }
            if (simHiveDazedDebt > 0)
            {
                score += ComputePersonalHiveDazedPenalty(simHiveDazedDebt);
            }
            if (simEnrageSkillPenalty != 0.0)
            {
                score += simEnrageSkillPenalty;
            }
            if (simWitheringPlayPenalty != 0.0)
            {
                score += simWitheringPlayPenalty;
            }
            if (simIntangiblePenalty != 0.0)
            {
                score += simIntangiblePenalty;
            }
            if (infestedMax > 0)
            {
                score += EvaluateInfestedPowerLookaheadPure(infestedMax, snap.RoundNumber, infestedMissingHp, infestedKilledAny, playerEnergy >= 1);
            }
            if (skittishMax > 0 && skittishTriggeredCount > 0)
            {
                // Favor consolidating hits on 1 triggered eel rather than spreading across 4 eels
                score += (skittishTriggeredCount == 1 ? 18.0 : -(skittishTriggeredCount - 1) * 14.0);
            }
            return score;
        }
    }
}
