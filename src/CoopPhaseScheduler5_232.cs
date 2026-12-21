using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.232 Task 1: Phase-Aware Cooperative Turn Scheduler.
    /// Assigns living, non-ended AI teammates (and AI P1 in auto-climb) to 4 priority tiers
    /// plus lethal bypass:
    ///   Tier 0 (special): LethalBypass - can directly kill the remaining living enemy/board
    ///   Tier 1: TeamSetup    - enemy debuffs (Vulnerable/Weak/Poison/StrDown) or ally/team buffs
    ///   Tier 2: CycleSetup   - draw/energy/seek/scry/power starters when DrawPile holds TeamSetup
    ///                          or enemies still lack Vulnerable (capped at 4 consecutive/round per AI)
    ///   Tier 3: DamageOrBlock - attacks, block, potions, Round-Robin across Tier 3 members
    ///   Tier 4: DeferEndTurn  - delay EndTurn while another teammate is in TeamSetup or CycleSetup
    ///                           (bounded by hard count + millisecond caps to guarantee zero deadlock).
    /// Pure decision core has zero engine side effects for offline unit testing.
    /// </summary>
    public static class CoopPhaseScheduler5_232
    {
        public enum CoopTurnPhase
        {
            LethalBypass = 0,
            TeamSetup = 1,
            CycleSetup = 2,
            DamageOrBlock = 3,
            DeferEndTurn = 4,
            EndTurn = 5
        }

        public struct ActorPhaseSnapshot
        {
            public ulong NetId;
            public bool IsAlive;
            public bool IsReadyToEndTurn;
            public bool HasLethalClear;
            public bool HasPlayableTeamSetup;
            public bool HasPlayableWeakOrAtkDown;
            public bool HasPlayableCycle;
            public bool HasPlayableDrawOrEnergy;
            public bool DrawPileHasTeamSetup;
            public bool HasPlayableNonAttackAction;
            public bool HasAnyPlayableAction;
        }

        public struct CoopScheduleDecision
        {
            public ulong ChosenNetId;
            public CoopTurnPhase Phase;
            public bool ShouldDeferEndTurn;
            public string Reason;
        }

        public const int MaxConsecutiveCyclePlays = 4;
        public const int MaxEndTurnDefersPerBot = 6;
        public const long MaxEndTurnDeferMs = 4500L;

        private static readonly object _stateLock = new object();
        private static int _currentRound = -1;
        private static int _currentGeneration = -1;
        private static ulong _activeCycleOwnerNetId = 0UL;
        private static readonly Dictionary<ulong, int> _cyclePlaysInRound = new Dictionary<ulong, int>();
        private static readonly Dictionary<ulong, int> _endTurnDefers = new Dictionary<ulong, int>();
        private static readonly Dictionary<ulong, long> _endTurnDeferStartMs = new Dictionary<ulong, long>();
        private static int _lastLoggedPhaseRound = -1;
        private static ulong _lastLoggedOwnerNetId = 0UL;
        private static CoopTurnPhase _lastLoggedPhase = CoopTurnPhase.EndTurn;

        public static void ResetAll()
        {
            lock (_stateLock)
            {
                _currentRound = -1;
                _currentGeneration = -1;
                _activeCycleOwnerNetId = 0UL;
                _cyclePlaysInRound.Clear();
                _endTurnDefers.Clear();
                _endTurnDeferStartMs.Clear();
                _lastLoggedPhaseRound = -1;
                _lastLoggedOwnerNetId = 0UL;
                _lastLoggedPhase = CoopTurnPhase.EndTurn;
            }
        }

        public static void ResetForNewRound(int round)
        {
            int gen = TurnCoordinator.CombatGeneration;
            lock (_stateLock)
            {
                if (_currentRound != round || _currentGeneration != gen)
                {
                    _currentRound = round;
                    _currentGeneration = gen;
                    _activeCycleOwnerNetId = 0UL;
                    _cyclePlaysInRound.Clear();
                    _endTurnDefers.Clear();
                    _endTurnDeferStartMs.Clear();
                    _lastLoggedPhaseRound = -1;
                    _lastLoggedOwnerNetId = 0UL;
                    _lastLoggedPhase = CoopTurnPhase.EndTurn;
                }
            }
        }

        public static void NotifyCardPlayed(int round, ulong actorNetId, CoopTurnPhase cardPhase)
        {
            if (actorNetId == 0UL) return;
            ResetForNewRound(round);
            lock (_stateLock)
            {
                if (cardPhase == CoopTurnPhase.CycleSetup)
                {
                    int cur;
                    _cyclePlaysInRound.TryGetValue(actorNetId, out cur);
                    _cyclePlaysInRound[actorNetId] = cur + 1;
                    _activeCycleOwnerNetId = actorNetId;
                }
                else
                {
                    if (_activeCycleOwnerNetId == actorNetId && cardPhase == CoopTurnPhase.TeamSetup)
                    {
                        _activeCycleOwnerNetId = 0UL;
                    }
                }
            }
        }

        public static void ClearDeferState(ulong botNetId)
        {
            lock (_stateLock)
            {
                _endTurnDefers.Remove(botNetId);
                _endTurnDeferStartMs.Remove(botNetId);
            }
        }

        public static int GetTierOrder(CoopTurnPhase phase)
        {
            switch (phase)
            {
                case CoopTurnPhase.LethalBypass: return 0;
                case CoopTurnPhase.TeamSetup: return 1;
                case CoopTurnPhase.CycleSetup: return 2;
                case CoopTurnPhase.DamageOrBlock: return 3;
                case CoopTurnPhase.DeferEndTurn: return 4;
                default: return 5;
            }
        }

        public static bool IsCyclePriorityEligible(ActorPhaseSnapshot actor, bool allAliveEnemiesVulnerable, int cyclePlaysUsed)
        {
            if (!actor.IsAlive || actor.IsReadyToEndTurn) return false;
            if (!actor.HasPlayableCycle) return false;
            if (cyclePlaysUsed >= MaxConsecutiveCyclePlays) return false;
            return actor.DrawPileHasTeamSetup || (!allAliveEnemiesVulnerable && actor.HasPlayableDrawOrEnergy);
        }

        public static CoopTurnPhase EvaluateEffectivePhase(
            ActorPhaseSnapshot actor,
            bool allAliveEnemiesVulnerable,
            int cyclePlaysUsed)
        {
            if (!actor.IsAlive || actor.IsReadyToEndTurn) return CoopTurnPhase.EndTurn;
            if (actor.HasLethalClear) return CoopTurnPhase.LethalBypass;
            if (actor.HasPlayableTeamSetup) return CoopTurnPhase.TeamSetup;
            if (IsCyclePriorityEligible(actor, allAliveEnemiesVulnerable, cyclePlaysUsed)) return CoopTurnPhase.CycleSetup;
            if (actor.HasAnyPlayableAction) return CoopTurnPhase.DamageOrBlock;
            return CoopTurnPhase.EndTurn;
        }

        public static ulong PickLowestNetId(IList<ulong> netIds)
        {
            if (netIds == null || netIds.Count == 0) return 0UL;
            ulong lowest = 0UL;
            for (int i = 0; i < netIds.Count; i++)
            {
                ulong nid = netIds[i];
                if (nid == 0UL) continue;
                if (lowest == 0UL || nid < lowest) lowest = nid;
            }
            return lowest;
        }

        public static ulong PickNextNetIdRoundRobin(IList<ulong> netIds, ulong lastActedNetId)
        {
            if (netIds == null || netIds.Count == 0) return 0UL;
            ulong nextGreater = 0UL;
            ulong lowest = 0UL;
            for (int i = 0; i < netIds.Count; i++)
            {
                ulong nid = netIds[i];
                if (nid == 0UL) continue;
                if (lowest == 0UL || nid < lowest) lowest = nid;
                if (nid > lastActedNetId && (nextGreater == 0UL || nid < nextGreater))
                {
                    nextGreater = nid;
                }
            }
            return nextGreater != 0UL ? nextGreater : lowest;
        }

        private static bool HasTeammateInSetupOrCycle(
            ulong excludeNetId,
            IList<ActorPhaseSnapshot> teamActors,
            bool allAliveEnemiesVulnerable,
            IDictionary<ulong, int> cyclePlaysByActor)
        {
            if (teamActors == null) return false;
            for (int i = 0; i < teamActors.Count; i++)
            {
                ActorPhaseSnapshot a = teamActors[i];
                if (a.NetId == excludeNetId || !a.IsAlive || a.IsReadyToEndTurn) continue;
                int used = 0;
                if (cyclePlaysByActor != null) cyclePlaysByActor.TryGetValue(a.NetId, out used);
                CoopTurnPhase ph = EvaluateEffectivePhase(a, allAliveEnemiesVulnerable, used);
                if (ph == CoopTurnPhase.LethalBypass || ph == CoopTurnPhase.TeamSetup || ph == CoopTurnPhase.CycleSetup)
                {
                    return true;
                }
            }
            return false;
        }

        public static bool ShouldActorDeferEndTurn(
            ulong candidateNetId,
            IList<ActorPhaseSnapshot> teamActors,
            bool allAliveEnemiesVulnerable,
            IDictionary<ulong, int> cyclePlaysByActor,
            IDictionary<ulong, int> deferCounts,
            IDictionary<ulong, long> deferStartMs,
            long nowMs)
        {
            return ShouldActorDeferEndTurn(
                candidateNetId,
                teamActors,
                allAliveEnemiesVulnerable,
                cyclePlaysByActor,
                deferCounts,
                deferStartMs,
                nowMs,
                false);
        }

        public static bool ShouldActorDeferEndTurn(
            ulong candidateNetId,
            IList<ActorPhaseSnapshot> teamActors,
            bool allAliveEnemiesVulnerable,
            IDictionary<ulong, int> cyclePlaysByActor,
            IDictionary<ulong, int> deferCounts,
            IDictionary<ulong, long> deferStartMs,
            long nowMs,
            bool deterministicMode)
        {
            if (candidateNetId == 0UL) return false;
            if (!HasTeammateInSetupOrCycle(candidateNetId, teamActors, allAliveEnemiesVulnerable, cyclePlaysByActor))
            {
                return false;
            }
            int count = 0;
            if (deferCounts != null) deferCounts.TryGetValue(candidateNetId, out count);
            if (count >= MaxEndTurnDefersPerBot) return false;

            if (!deterministicMode)
            {
                long startMs;
                if (deferStartMs != null && deferStartMs.TryGetValue(candidateNetId, out startMs) && startMs > 0L)
                {
                    if ((nowMs - startMs) >= MaxEndTurnDeferMs) return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Pure cooperative actor selector. Selects from `candidateActors` (typically P2..P4),
        /// while optionally inspecting `teamActors` (typically P1..P4) for DeferEndTurn awareness.
        /// </summary>
        public static CoopScheduleDecision SelectNextActorCore(
            IList<ActorPhaseSnapshot> candidateActors,
            IList<ActorPhaseSnapshot> teamActors,
            bool allAliveEnemiesVulnerable,
            ulong lastActedNetId,
            ulong currentCycleOwnerNetId,
            IDictionary<ulong, int> cyclePlaysByActor,
            IDictionary<ulong, int> deferCounts,
            IDictionary<ulong, long> deferStartMs,
            long nowMs)
        {
            return SelectNextActorCore(
                candidateActors,
                teamActors,
                allAliveEnemiesVulnerable,
                lastActedNetId,
                currentCycleOwnerNetId,
                cyclePlaysByActor,
                deferCounts,
                deferStartMs,
                nowMs,
                false);
        }

        /// <summary>
        /// Deterministic-capable cooperative actor selector.
        /// When deterministicMode=true, wall-clock timeouts are disabled (count cap only)
        /// and all same-tier ties break strictly by ascending NetId for 100% seed reproducibility.
        /// </summary>
        public static CoopScheduleDecision SelectNextActorCore(
            IList<ActorPhaseSnapshot> candidateActors,
            IList<ActorPhaseSnapshot> teamActors,
            bool allAliveEnemiesVulnerable,
            ulong lastActedNetId,
            ulong currentCycleOwnerNetId,
            IDictionary<ulong, int> cyclePlaysByActor,
            IDictionary<ulong, int> deferCounts,
            IDictionary<ulong, long> deferStartMs,
            long nowMs,
            bool deterministicMode)
        {
            var result = new CoopScheduleDecision
            {
                ChosenNetId = 0UL,
                Phase = CoopTurnPhase.EndTurn,
                ShouldDeferEndTurn = false,
                Reason = "none"
            };
            if (candidateActors == null || candidateActors.Count == 0) return result;

            var lethalIds = new List<ulong>();
            var setupIds = new List<ulong>();
            var cycleIds = new List<ulong>();
            var dmgBlockIds = new List<ulong>();
            var endIds = new List<ulong>();

            for (int i = 0; i < candidateActors.Count; i++)
            {
                ActorPhaseSnapshot a = candidateActors[i];
                if (!a.IsAlive || a.IsReadyToEndTurn) continue;
                int used = 0;
                if (cyclePlaysByActor != null) cyclePlaysByActor.TryGetValue(a.NetId, out used);
                CoopTurnPhase ph = EvaluateEffectivePhase(a, allAliveEnemiesVulnerable, used);
                if (ph == CoopTurnPhase.LethalBypass) lethalIds.Add(a.NetId);
                else if (ph == CoopTurnPhase.TeamSetup) setupIds.Add(a.NetId);
                else if (ph == CoopTurnPhase.CycleSetup) cycleIds.Add(a.NetId);
                else if (ph == CoopTurnPhase.DamageOrBlock) dmgBlockIds.Add(a.NetId);
                else endIds.Add(a.NetId);
            }

            if (lethalIds.Count > 0)
            {
                result.ChosenNetId = deterministicMode
                    ? PickLowestNetId(lethalIds)
                    : PickNextNetIdRoundRobin(lethalIds, lastActedNetId);
                result.Phase = CoopTurnPhase.LethalBypass;
                result.Reason = "lethal_bypass";
                return result;
            }
            if (setupIds.Count > 0)
            {
                var weakSetupIds = new List<ulong>();
                for (int wi = 0; wi < setupIds.Count; wi++)
                {
                    ulong sid = setupIds[wi];
                    for (int ai = 0; ai < candidateActors.Count; ai++)
                    {
                        if (candidateActors[ai].NetId == sid && candidateActors[ai].HasPlayableWeakOrAtkDown)
                        {
                            weakSetupIds.Add(sid);
                            break;
                        }
                    }
                }
                if (weakSetupIds.Count > 0)
                {
                    result.ChosenNetId = deterministicMode
                        ? PickLowestNetId(weakSetupIds)
                        : PickNextNetIdRoundRobin(weakSetupIds, lastActedNetId);
                    result.Phase = CoopTurnPhase.TeamSetup;
                    result.Reason = "team_setup_weak_first";
                    return result;
                }
                result.ChosenNetId = deterministicMode
                    ? PickLowestNetId(setupIds)
                    : PickNextNetIdRoundRobin(setupIds, lastActedNetId);
                result.Phase = CoopTurnPhase.TeamSetup;
                result.Reason = "team_setup";
                return result;
            }
            if (cycleIds.Count > 0)
            {
                if (currentCycleOwnerNetId != 0UL)
                {
                    for (int i = 0; i < cycleIds.Count; i++)
                    {
                        if (cycleIds[i] == currentCycleOwnerNetId)
                        {
                            result.ChosenNetId = currentCycleOwnerNetId;
                            result.Phase = CoopTurnPhase.CycleSetup;
                            result.Reason = "cycle_setup_continue";
                            return result;
                        }
                    }
                }
                result.ChosenNetId = deterministicMode
                    ? PickLowestNetId(cycleIds)
                    : PickNextNetIdRoundRobin(cycleIds, currentCycleOwnerNetId != 0UL ? currentCycleOwnerNetId : lastActedNetId);
                result.Phase = CoopTurnPhase.CycleSetup;
                result.Reason = "cycle_setup_start";
                return result;
            }
            if (dmgBlockIds.Count > 0)
            {
                result.ChosenNetId = deterministicMode
                    ? PickLowestNetId(dmgBlockIds)
                    : PickNextNetIdRoundRobin(dmgBlockIds, lastActedNetId);
                result.Phase = CoopTurnPhase.DamageOrBlock;
                result.Reason = deterministicMode ? "damage_or_block_det" : "damage_or_block_rr";
                return result;
            }
            if (endIds.Count > 0)
            {
                ulong candEndId = deterministicMode
                    ? PickLowestNetId(endIds)
                    : PickNextNetIdRoundRobin(endIds, lastActedNetId);
                IList<ActorPhaseSnapshot> teamScope = (teamActors != null && teamActors.Count > 0) ? teamActors : candidateActors;
                if (ShouldActorDeferEndTurn(candEndId, teamScope, allAliveEnemiesVulnerable, cyclePlaysByActor, deferCounts, deterministicMode ? null : deferStartMs, deterministicMode ? 0L : nowMs, deterministicMode))
                {
                    result.ChosenNetId = candEndId;
                    result.Phase = CoopTurnPhase.DeferEndTurn;
                    result.ShouldDeferEndTurn = true;
                    result.Reason = "defer_end_turn_for_teammate";
                    return result;
                }
                result.ChosenNetId = candEndId;
                result.Phase = CoopTurnPhase.EndTurn;
                result.ShouldDeferEndTurn = false;
                result.Reason = "end_turn_ready";
                return result;
            }
            return result;
        }

        /// <summary>
        /// Pure asymmetric yield helper for P1 AI vs Bots: returns true ONLY when actorPhase is strictly
        /// lower priority (higher TierOrder) than the best teammate phase. Irreflexive order prevents
        /// mutual waiting deadlock.
        /// </summary>
        public static bool ShouldYieldPureAttackByPhase(CoopTurnPhase actorPhase, CoopTurnPhase bestOtherPhase)
        {
            if (actorPhase == CoopTurnPhase.LethalBypass || actorPhase == CoopTurnPhase.TeamSetup) return false;
            return GetTierOrder(actorPhase) > GetTierOrder(bestOtherPhase)
                && (bestOtherPhase == CoopTurnPhase.LethalBypass
                    || bestOtherPhase == CoopTurnPhase.TeamSetup
                    || bestOtherPhase == CoopTurnPhase.CycleSetup);
        }

        // ---------------------------------------------------------------------------
        // Live STS2 CombatState inspection & stateful round integration
        // ---------------------------------------------------------------------------

        public static bool AllAliveEnemiesVulnerable(CombatState cs)
        {
            if (cs == null || cs.Enemies == null) return true;
            int aliveCount = 0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                aliveCount++;
                bool hasVuln = false;
                try
                {
                    if (e.Powers != null)
                    {
                        for (int pi = 0; pi < e.Powers.Count; pi++)
                        {
                            var pw = e.Powers[pi];
                            if (pw != null && pw.Amount > 0 && pw.GetType().Name.IndexOf("Vulnerable", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                hasVuln = true;
                                break;
                            }
                        }
                    }
                }
                catch { }
                if (!hasVuln) return false;
            }
            return aliveCount > 0;
        }

        public static bool IsWeakOrAtkDownCard(CardModel card, out bool isWeakApplier, out bool isAtkDown)
        {
            isWeakApplier = false;
            isAtkDown = false;
            if (card == null) return false;
            try
            {
                if (card.Type == CardType.Curse || card.Type == CardType.Status) return false;
                if (card.DynamicVars != null)
                {
                    foreach (var kv in card.DynamicVars)
                    {
                        if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                        if (kv.Value.BaseValue <= 0m) continue;
                        string ku = kv.Key.ToUpperInvariant();
                        if (ku == "WEAK" || ku == "WEAKPOWER" || ku.Contains("WEAKPOWER"))
                        {
                            isWeakApplier = true;
                        }
                    }
                }
                string idUpper = (card.Id != null && card.Id.Entry != null)
                    ? card.Id.Entry.ToUpperInvariant()
                    : card.GetType().Name.ToUpperInvariant();
                if (idUpper.Contains("NEUTRALIZE") || idUpper.Contains("SUCKER_PUNCH") || idUpper.Contains("SUCKERPUNCH")
                    || idUpper.Contains("CLOTHESLINE") || idUpper.Contains("UPPERCUT")
                    || idUpper.Contains("LEG_SWEEP") || idUpper.Contains("LEGSWEEP")
                    || idUpper.Contains("BLIND") || idUpper.Contains("SUPPRESS")
                    || idUpper.Contains("VITRIOL") || idUpper.Contains("CRIPPLING")
                    || idUpper.Contains("INTIMIDATE") || idUpper.Contains("MALAISE"))
                {
                    isWeakApplier = true;
                }
                if (idUpper.Contains("PIERCING_WAIL") || idUpper.Contains("PIERCINGWAIL")
                    || idUpper.Contains("DARK_SHACKLES") || idUpper.Contains("DARKSHACKLES")
                    || idUpper.Contains("SHACKLE") || idUpper.Contains("DISARM")
                    || idUpper.Contains("ENFEEBLING") || idUpper.Contains("MALAISE"))
                {
                    isAtkDown = true;
                }
            }
            catch { }
            return isWeakApplier || isAtkDown;
        }

        public static bool HasPlayableWeakOrAtkDownAgainstBoard(CombatState cs, CardModel card)
        {
            bool isWeakApplier;
            bool isAtkDown;
            if (!IsWeakOrAtkDownCard(card, out isWeakApplier, out isAtkDown)) return false;
            if (cs == null || cs.Enemies == null) return false;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                bool isAttacking = false;
                try { isAttacking = LearnedValueStore.IsEnemyAttacking(e); } catch { }
                if (!isAttacking) continue;
                if (isAtkDown) return true;
                bool alreadyWeak = false;
                try { alreadyWeak = LearnedValueStore.HasPowerEntry(e, "WEAK"); } catch { }
                if (isWeakApplier && !alreadyWeak) return true;
            }
            return false;
        }

        public static bool IsTeamSetupCard(CardModel card)
        {
            if (card == null) return false;
            try
            {
                if (card.Type == CardType.Curse || card.Type == CardType.Status) return false;
            }
            catch { }
            try
            {
                string ignored;
                if (TurnCoordinator.CardIsTeamSetup(card, out ignored)) return true;
                if (LocalDuoHost.IsCardApplyingVulnerable(card)) return true;
                if (TurnCoordinator.CardDebuffsEnemy(card)) return true;
                TargetType tt = card.TargetType;
                if (tt == TargetType.AnyAlly || tt == TargetType.AllAllies || tt == TargetType.AnyPlayer) return true;
            }
            catch { }
            return false;
        }

        public static bool ClassifyCycleCard(CardModel card, Player owner, out bool isDrawOrEnergy)
        {
            isDrawOrEnergy = false;
            if (card == null) return false;
            try
            {
                if (card.Type == CardType.Curse || card.Type == CardType.Status) return false;
            }
            catch { }
            if (IsTeamSetupCard(card)) return false;

            int energyGain;
            if (LearnedValueStore.IsPureEnergyGainCard(card, out energyGain) && energyGain > 0)
            {
                isDrawOrEnergy = true;
                return true;
            }
            try
            {
                string rawId = card.Id != null ? card.Id.Entry : "";
                if (TurnCoordinator.IsAllyEnergyWhitelist(rawId))
                {
                    isDrawOrEnergy = true;
                    return true;
                }
                ColorlessCardTags tags = ColorlessCardClassifier.Classify(card);
                if (tags.IsDrawCard || tags.IsPureEnergy)
                {
                    isDrawOrEnergy = true;
                    return true;
                }

                if (card.DynamicVars != null)
                {
                    foreach (var kv in card.DynamicVars)
                    {
                        if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                        if (kv.Value.BaseValue <= 0m) continue;
                        string ku = kv.Key.ToUpperInvariant();
                        if (ku == "CARDS" || ku.Contains("DRAW") || ku == "ENERGY" || ku.Contains("ENERGY"))
                        {
                            isDrawOrEnergy = true;
                            return true;
                        }
                        if (ku.Contains("SCRY") || ku.Contains("SEEK"))
                        {
                            return true;
                        }
                    }
                }

                string u = rawId.ToUpperInvariant();
                if (u.Contains("DRAW") || u.Contains("ACROBAT") || u.Contains("BACKFLIP") || u.Contains("PREPARED")
                    || u.Contains("GAMBLE") || u.Contains("ADRENALINE") || u.Contains("OFFERING")
                    || u.Contains("TRANCE") || u.Contains("COOLHEADED") || u.Contains("SKIM")
                    || u.Contains("COMPILE") || u.Contains("OVERCLOCK") || u.Contains("CHARGE_BATTERY")
                    || u.Contains("AGGREGATE") || u.Contains("TURBO") || u.Contains("SEEING_RED")
                    || u.Contains("BLOODLETTING") || u.Contains("FUSION") || u.Contains("RECYCLE")
                    || u.Contains("DARK_EMBRACE") || u.Contains("INSIGHT") || u.Contains("CUT_THROUGH"))
                {
                    isDrawOrEnergy = true;
                    return true;
                }
                if (u.Contains("SEEK") || u.Contains("SCRY") || u.Contains("TUTOR")
                    || u.Contains("HOLOGRAM") || u.Contains("THIRD_EYE") || u.Contains("FOREHOUGHT")
                    || u.Contains("THINKING_AHEAD") || u.Contains("SECRET_TECHNIQUE") || u.Contains("SECRET_WEAPON"))
                {
                    return true;
                }

                if (card.Type == CardType.Power)
                {
                    return true;
                }

                if (card.Type == CardType.Skill && owner != null)
                {
                    int cost = 99;
                    try { cost = LearnedValueStore.GetEffectiveCardEnergyCost(card, owner); } catch { }
                    if (cost == 0 && (u.Contains("PLAN") || u.Contains("FINESSE") || u.Contains("FLASH")
                        || u.Contains("STRATEGY") || u.Contains("CALCULATE") || u.Contains("PURITY")))
                    {
                        isDrawOrEnergy = true;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static CoopTurnPhase ClassifyCardPhase(CardModel card, Player owner, bool allAliveEnemiesVulnerable)
        {
            if (card == null) return CoopTurnPhase.DamageOrBlock;
            if (IsTeamSetupCard(card)) return CoopTurnPhase.TeamSetup;
            bool isDrawOrEnergy;
            if (ClassifyCycleCard(card, owner, out isDrawOrEnergy))
            {
                if (DrawPileHasTeamSetup(owner) || (!allAliveEnemiesVulnerable && isDrawOrEnergy))
                {
                    return CoopTurnPhase.CycleSetup;
                }
            }
            return CoopTurnPhase.DamageOrBlock;
        }

        public static bool DrawPileHasTeamSetup(Player player)
        {
            if (player == null || player.PlayerCombatState == null || player.PlayerCombatState.DrawPile == null) return false;
            try
            {
                var cards = player.PlayerCombatState.DrawPile.Cards;
                if (cards == null) return false;
                for (int i = 0; i < cards.Count; i++)
                {
                    if (IsTeamSetupCard(cards[i])) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool HasDirectLethalClear(CombatState cs, Player actor)
        {
            if (cs == null || cs.Enemies == null || actor == null || actor.PlayerCombatState == null) return false;
            var hand = actor.PlayerCombatState.Hand != null ? actor.PlayerCombatState.Hand.Cards : null;
            if (hand == null || hand.Count == 0) return false;

            int aliveCount = 0;
            Creature singleEnemy = null;
            int totalEnemyEffHp = 0;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                aliveCount++;
                singleEnemy = e;
                try
                {
                    if (LearnedValueStore.GetHardenedShellRemaining(e, null) > 0 && LearnedValueStore.GetHardenedShellRemaining(e, null) < e.CurrentHp)
                        return false;
                }
                catch { }
                totalEnemyEffHp += e.CurrentHp + Math.Max(0, e.Block);
            }
            if (aliveCount <= 0 || totalEnemyEffHp <= 0) return false;

            for (int hi = 0; hi < hand.Count; hi++)
            {
                CardModel hc = hand[hi];
                if (hc == null || hc.Type != CardType.Attack) continue;
                if (!TurnCoordinator.CheckIsPlayable(hc) || !TurnCoordinator.IsAffordable(hc, actor)) continue;
                TargetType tt = TargetType.None;
                try { tt = hc.TargetType; } catch { }
                if (aliveCount == 1 && (tt == TargetType.AnyEnemy || tt == TargetType.RandomEnemy || tt == TargetType.AllEnemies))
                {
                    double dmg = 0.0;
                    try { dmg = LearnedValueStore.EstimateCardEffectiveDamage(hc, actor, singleEnemy, 1, null, 0, cs); } catch { }
                    if (dmg >= totalEnemyEffHp) return true;
                }
                else if (tt == TargetType.AllEnemies)
                {
                    bool killsAll = true;
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        Creature e = cs.Enemies[ei];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        double dmg = 0.0;
                        try { dmg = LearnedValueStore.EstimateCardEffectiveDamage(hc, actor, e, 1, null, 0, cs); } catch { }
                        if (dmg < (e.CurrentHp + Math.Max(0, e.Block)))
                        {
                            killsAll = false;
                            break;
                        }
                    }
                    if (killsAll) return true;
                }
            }
            return false;
        }

        public static ActorPhaseSnapshot BuildPlayerSnapshot(CombatState cs, CombatManager cm, Player p)
        {
            var snap = new ActorPhaseSnapshot
            {
                NetId = p != null ? p.NetId : 0UL,
                IsAlive = false,
                IsReadyToEndTurn = true,
                HasLethalClear = false,
                HasPlayableTeamSetup = false,
                HasPlayableWeakOrAtkDown = false,
                HasPlayableCycle = false,
                HasPlayableDrawOrEnergy = false,
                DrawPileHasTeamSetup = false,
                HasPlayableNonAttackAction = false,
                HasAnyPlayableAction = false
            };
            if (cs == null || cm == null || p == null || p.Creature == null) return snap;
            snap.IsAlive = p.Creature.IsAlive && p.Creature.CurrentHp > 0;
            try { snap.IsReadyToEndTurn = cm.IsPlayerReadyToEndTurn(p); } catch { snap.IsReadyToEndTurn = true; }
            if (!snap.IsAlive || snap.IsReadyToEndTurn) return snap;

            snap.DrawPileHasTeamSetup = DrawPileHasTeamSetup(p);
            snap.HasLethalClear = HasDirectLethalClear(cs, p);

            var hand = (p.PlayerCombatState != null && p.PlayerCombatState.Hand != null) ? p.PlayerCombatState.Hand.Cards : null;
            if (hand != null)
            {
                for (int i = 0; i < hand.Count; i++)
                {
                    CardModel c = hand[i];
                    if (c == null) continue;
                    if (!TurnCoordinator.CheckIsPlayable(c) || !TurnCoordinator.IsAffordable(c, p)) continue;
                    snap.HasAnyPlayableAction = true;
                    try
                    {
                        if (c.Type != CardType.Attack) snap.HasPlayableNonAttackAction = true;
                    }
                    catch { }
                    if (IsTeamSetupCard(c)) snap.HasPlayableTeamSetup = true;
                    if (HasPlayableWeakOrAtkDownAgainstBoard(cs, c)) snap.HasPlayableWeakOrAtkDown = true;
                    bool isDrawOrEnergy;
                    if (ClassifyCycleCard(c, p, out isDrawOrEnergy))
                    {
                        snap.HasPlayableCycle = true;
                        if (isDrawOrEnergy) snap.HasPlayableDrawOrEnergy = true;
                    }
                }
            }
            if (!snap.HasAnyPlayableAction && p.PotionSlots != null)
            {
                for (int si = 0; si < p.PotionSlots.Count; si++)
                {
                    PotionModel pot = p.PotionSlots[si];
                    if (pot == null) continue;
                    Creature potTgt;
                    if (!LearnedValueStore.ResolvePotionTarget(cs, p, pot, out potTgt)) continue;
                    PotionEntry pFull = PotionFullRegistry.GetById(pot.Id != null ? pot.Id.ToString() : "");
                    if (pFull != null && !pFull.IsNonPlayable
                        && LearnedValueStore.ScoreCombatPotionUse(cs, p, pot, si, potTgt) > 74.99)
                    {
                        snap.HasAnyPlayableAction = true;
                        break;
                    }
                }
            }
            return snap;
        }

        public static CoopTurnPhase EvaluatePlayerPhase(CombatState cs, CombatManager cm, Player p, bool allAliveEnemiesVulnerable)
        {
            if (p == null) return CoopTurnPhase.EndTurn;
            ActorPhaseSnapshot snap = BuildPlayerSnapshot(cs, cm, p);
            int used = 0;
            lock (_stateLock)
            {
                _cyclePlaysInRound.TryGetValue(p.NetId, out used);
            }
            return EvaluateEffectivePhase(snap, allAliveEnemiesVulnerable, used);
        }

        public static CoopScheduleDecision PickNextCombatBot(
            CombatState cs,
            CombatManager cm,
            ulong previousActiveBotId,
            ulong lastActedBotId,
            long nowMs)
        {
            return PickNextCombatBot(cs, cm, previousActiveBotId, lastActedBotId, nowMs, false);
        }

        public static CoopScheduleDecision PickNextCombatBot(
            CombatState cs,
            CombatManager cm,
            ulong previousActiveBotId,
            ulong lastActedBotId,
            long nowMs,
            bool deterministicMode)
        {
            var empty = new CoopScheduleDecision { ChosenNetId = 0UL, Phase = CoopTurnPhase.EndTurn, ShouldDeferEndTurn = false, Reason = "no_state" };
            if (ObserverMode.IsObserverOnlyActive() || cs == null || cm == null || cs.Players == null || cs.Players.Count < 2) return empty;
            ResetForNewRound(cs.RoundNumber);

            bool allVuln = AllAliveEnemiesVulnerable(cs);
            bool includeP1InTeam = LocalDuoHost.IsAutoClimbP1Active || HeadlessClimbRuntime.IsHeadlessActive;
            var botSnaps = new List<ActorPhaseSnapshot>();
            var teamSnaps = new List<ActorPhaseSnapshot>();
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player p = cs.Players[i];
                if (p == null) continue;
                ActorPhaseSnapshot snap = BuildPlayerSnapshot(cs, cm, p);
                if (LocalSquadManager5_209.IsAiBot(p))
                {
                    botSnaps.Add(snap);
                    teamSnaps.Add(snap);
                }
                else if (includeP1InTeam)
                {
                    teamSnaps.Add(snap);
                }
            }

            CoopScheduleDecision decision;
            bool shouldLog = false;
            lock (_stateLock)
            {
                decision = SelectNextActorCore(
                    botSnaps,
                    teamSnaps,
                    allVuln,
                    deterministicMode ? 0UL : lastActedBotId,
                    _activeCycleOwnerNetId,
                    _cyclePlaysInRound,
                    _endTurnDefers,
                    deterministicMode ? null : _endTurnDeferStartMs,
                    deterministicMode ? 0L : nowMs,
                    deterministicMode);

                if (decision.Phase == CoopTurnPhase.DeferEndTurn && decision.ChosenNetId != 0UL)
                {
                    int curDefers;
                    _endTurnDefers.TryGetValue(decision.ChosenNetId, out curDefers);
                    _endTurnDefers[decision.ChosenNetId] = curDefers + 1;
                    if (!deterministicMode
                        && (!_endTurnDeferStartMs.ContainsKey(decision.ChosenNetId) || _endTurnDeferStartMs[decision.ChosenNetId] <= 0L))
                    {
                        _endTurnDeferStartMs[decision.ChosenNetId] = nowMs;
                    }
                }

                if (_lastLoggedPhaseRound != cs.RoundNumber
                    || _lastLoggedOwnerNetId != decision.ChosenNetId
                    || _lastLoggedPhase != decision.Phase)
                {
                    _lastLoggedPhaseRound = cs.RoundNumber;
                    _lastLoggedOwnerNetId = decision.ChosenNetId;
                    _lastLoggedPhase = decision.Phase;
                    shouldLog = decision.ChosenNetId != 0UL;
                }
            }

            if (shouldLog)
            {
                BattleTraceRecorder.SafePrint(string.Format(
                    "[AiTeammate][Coord] coop-phase-pick round={0} owner=P{1} phase={2} prev=P{3}{4}",
                    cs.RoundNumber,
                    decision.ChosenNetId,
                    decision.Phase.ToString(),
                    previousActiveBotId,
                    deterministicMode ? " det=1" : ""));
            }
            return decision;
        }

        /// <summary>
        /// Deterministic team-wide (P1..P4) cooperative scheduler for headless multiplayer combat.
        /// Uses ascending NetId tie-break and count-only DeferEndTurn caps (zero wall-clock dependency).
        /// </summary>
        public static CoopScheduleDecision PickNextHeadlessTeamActor(CombatState cs, CombatManager cm)
        {
            var empty = new CoopScheduleDecision { ChosenNetId = 0UL, Phase = CoopTurnPhase.EndTurn, ShouldDeferEndTurn = false, Reason = "no_state" };
            if (ObserverMode.IsObserverOnlyActive() || cs == null || cm == null || cs.Players == null || cs.Players.Count < 2) return empty;
            ResetForNewRound(cs.RoundNumber);

            bool allVuln = AllAliveEnemiesVulnerable(cs);
            var allSnaps = new List<ActorPhaseSnapshot>(cs.Players.Count);
            for (int i = 0; i < cs.Players.Count; i++)
            {
                Player p = cs.Players[i];
                if (p == null) continue;
                allSnaps.Add(BuildPlayerSnapshot(cs, cm, p));
            }

            CoopScheduleDecision decision;
            bool shouldLog = false;
            ulong prevLoggedOwner = 0UL;
            lock (_stateLock)
            {
                prevLoggedOwner = _lastLoggedOwnerNetId;
                decision = SelectNextActorCore(
                    allSnaps,
                    allSnaps,
                    allVuln,
                    0UL,
                    _activeCycleOwnerNetId,
                    _cyclePlaysInRound,
                    _endTurnDefers,
                    null,
                    0L,
                    true);

                if (decision.Phase == CoopTurnPhase.DeferEndTurn && decision.ChosenNetId != 0UL)
                {
                    int curDefers;
                    _endTurnDefers.TryGetValue(decision.ChosenNetId, out curDefers);
                    _endTurnDefers[decision.ChosenNetId] = curDefers + 1;
                }

                if (_lastLoggedPhaseRound != cs.RoundNumber
                    || _lastLoggedOwnerNetId != decision.ChosenNetId
                    || _lastLoggedPhase != decision.Phase)
                {
                    _lastLoggedPhaseRound = cs.RoundNumber;
                    _lastLoggedOwnerNetId = decision.ChosenNetId;
                    _lastLoggedPhase = decision.Phase;
                    shouldLog = decision.ChosenNetId != 0UL;
                }
            }

            if (shouldLog)
            {
                BattleTraceRecorder.SafePrint(string.Format(
                    "[AiTeammate][Coord] coop-phase-pick round={0} owner=P{1} phase={2} prev=P{3} det=1 headlessTeam=1",
                    cs.RoundNumber,
                    decision.ChosenNetId,
                    decision.Phase.ToString(),
                    prevLoggedOwner));
            }
            return decision;
        }
    }
}
