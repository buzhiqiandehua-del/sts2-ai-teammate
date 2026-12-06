using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.269 Module 2:
    /// In-combat black-box measurement probe for unknown third-party Mod cards.
    /// Captures pre-play combat snapshot on PlayCardAction.ExecuteAction Prefix and computes
    /// clamped outcome deltas on ActionExecutor.AfterActionFinished Postfix (EMA alpha=0.35).
    /// Strict C# 5 compatible.
    /// </summary>
    public static class CombatModCardProbe
    {
        public const double MaxDamage = 80.0;
        public const double MaxBlock = 60.0;
        public const double MaxDraw = 5.0;
        public const double MaxEnergy = 4.0;
        public const double MaxSelfHpLost = 25.0;
        public const double MaxPowerDelta = 20.0;

        public sealed class PendingPlayProbe
        {
            public string CardId;
            public string DisplayName;
            public double ColdStartScore;
            public ulong ActorNetId;
            public int CombatGen;
            public int RoundNumber;
            public long StartedAtMs;
            public int CardCost;
            public Dictionary<Creature, int> EnemyHpByCreature;
            public int TeamTotalBlock;
            public int ActorHandCount;
            public int ActorEnergy;
            public int ActorSelfHp;
            public Dictionary<string, int> TeamPowerSums;
        }

        private static readonly object _probeLock = new object();
        private static readonly Dictionary<ulong, PendingPlayProbe> _pendingByActor =
            new Dictionary<ulong, PendingPlayProbe>();

        public static void BeginPlayProbe(CombatState cs, Player actor, CardModel card)
        {
            if (!ModAdaptiveLedger.Enabled || cs == null || actor == null) return;
            if (!ModTextSemanticScorer.IsThirdPartyModEntity(card)) return;

            try
            {
                string cardId = ModAdaptiveLedger.ExtractModelId(card);
                if (string.IsNullOrEmpty(cardId)) return;

                string title, desc;
                ModTextSemanticScorer.TryExtractLocalizedText(card, out title, out desc);
                double coldScore = ModTextSemanticScorer.GetOrComputeCardScore(card);

                PendingPlayProbe probe = new PendingPlayProbe();
                probe.CardId = cardId;
                probe.DisplayName = string.IsNullOrEmpty(title) ? cardId : title;
                probe.ColdStartScore = coldScore;
                probe.ActorNetId = actor.NetId;
                probe.CombatGen = ReloadGenerationWatchdog5_262.CombatGen;
                probe.RoundNumber = cs.RoundNumber;
                probe.StartedAtMs = Environment.TickCount;
                probe.CardCost = ReadCardCostSafe(card);
                probe.EnemyHpByCreature = SnapshotEnemyHps(cs);
                probe.TeamTotalBlock = SnapshotTeamTotalBlock(cs);
                probe.ActorHandCount = ReadHandCount(actor);
                probe.ActorEnergy = ReadEnergy(actor);
                probe.ActorSelfHp = (actor.Creature != null && actor.Creature.IsAlive) ? Math.Max(0, actor.Creature.CurrentHp) : 0;
                probe.TeamPowerSums = SnapshotTrackedPowers(cs);

                lock (_probeLock)
                {
                    _pendingByActor[actor.NetId] = probe;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][ModProbe] BeginPlayProbe error: " + ex.Message);
            }
        }

        public static void CompletePlayProbe(CombatState cs, GameAction action)
        {
            PlayCardAction pca = action as PlayCardAction;
            if (pca == null) return;

            ulong actorNetId = 0UL;
            try { actorNetId = pca.Player != null ? pca.Player.NetId : pca.OwnerId; }
            catch { actorNetId = 0UL; }

            PendingPlayProbe probe = null;
            lock (_probeLock)
            {
                if (_pendingByActor.TryGetValue(actorNetId, out probe))
                {
                    _pendingByActor.Remove(actorNetId);
                }
            }
            if (probe == null) return;

            try
            {
                if (!ModAdaptiveLedger.Enabled || cs == null) return;
                if (!ReloadGenerationWatchdog5_262.IsCombatGenCurrent(probe.CombatGen)) return;
                if (cs.RoundNumber != probe.RoundNumber) return;
                if (pca.State == MegaCrit.Sts2.Core.Entities.Actions.GameActionState.Canceled) return;

                Player actor = pca.Player;
                int totalDmg = 0;
                int damagedEnemies = 0;
                if (probe.EnemyHpByCreature != null)
                {
                    foreach (KeyValuePair<Creature, int> kv in probe.EnemyHpByCreature)
                    {
                        Creature e = kv.Key;
                        int preHp = kv.Value;
                        int postHp = (e != null && e.IsAlive) ? Math.Max(0, e.CurrentHp) : 0;
                        int dealt = Math.Max(0, preHp - postHp);
                        if (dealt > 0)
                        {
                            totalDmg += dealt;
                            damagedEnemies++;
                        }
                    }
                }

                int postTeamBlock = SnapshotTeamTotalBlock(cs);
                int teamBlockGained = Math.Max(0, postTeamBlock - probe.TeamTotalBlock);

                int postHandCount = ReadHandCount(actor);
                int expectedHandAfterPlay = Math.Max(0, probe.ActorHandCount - 1);
                int netDraw = Math.Max(0, postHandCount - expectedHandAfterPlay);

                int postEnergy = ReadEnergy(actor);
                int expectedEnergyAfterPlay = Math.Max(0, probe.ActorEnergy - Math.Max(0, probe.CardCost));
                int netEnergy = Math.Max(0, postEnergy - expectedEnergyAfterPlay);

                int postSelfHp = (actor != null && actor.Creature != null && actor.Creature.IsAlive)
                    ? Math.Max(0, actor.Creature.CurrentHp)
                    : 0;
                int selfHpLost = Math.Max(0, probe.ActorSelfHp - postSelfHp);

                Dictionary<string, int> postPowers = SnapshotTrackedPowers(cs);
                double powerDelta = ComputePowerDeltaScore(probe.TeamPowerSums, postPowers);

                ApplyObservedOutcome(
                    probe.CardId,
                    probe.DisplayName,
                    probe.ColdStartScore,
                    totalDmg,
                    damagedEnemies,
                    teamBlockGained,
                    netDraw,
                    netEnergy,
                    powerDelta,
                    selfHpLost);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][ModProbe] CompletePlayProbe error: " + ex.Message);
            }
        }

        /// <summary>
        /// Pure clamping + EMA updater usable by both live CombatState completion and offline C# unit tests.
        /// </summary>
        public static void ApplyObservedOutcome(
            string cardId,
            string displayName,
            double coldStartScore,
            int totalEnemyDamage,
            int damagedEnemyCount,
            int teamBlockGained,
            int netCardsDrawn,
            int netEnergyGained,
            double powerDeltaScore,
            int selfHpLost)
        {
            if (!ModAdaptiveLedger.Enabled || string.IsNullOrEmpty(cardId)) return;

            double dmg = Clamp(totalEnemyDamage, 0.0, MaxDamage);
            double blk = Clamp(teamBlockGained, 0.0, MaxBlock);
            double draw = Clamp(netCardsDrawn, 0.0, MaxDraw);
            double energy = Clamp(netEnergyGained, 0.0, MaxEnergy);
            double hpLost = Clamp(selfHpLost, 0.0, MaxSelfHpLost);
            double power = Clamp(powerDeltaScore, 0.0, MaxPowerDelta);
            double aoeFlag = damagedEnemyCount >= 2 ? 1.0 : 0.0;

            ModAdaptiveLedger.RecordCombatProbeObservation(
                cardId,
                displayName,
                coldStartScore,
                dmg,
                blk,
                draw,
                energy,
                aoeFlag,
                power,
                hpLost);
        }

        public static void DiscardPending(string reason)
        {
            int count = 0;
            lock (_probeLock)
            {
                count = _pendingByActor.Count;
                _pendingByActor.Clear();
            }
            if (count > 0)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][ModProbe] Discarded " + count + " pending probe(s) reason=" + (reason ?? "reload"));
            }
        }

        public static int PendingCountForTests
        {
            get { lock (_probeLock) { return _pendingByActor.Count; } }
        }

        public static void InjectPendingForTests(ulong actorNetId, string cardId, int combatGen, int roundNumber)
        {
            lock (_probeLock)
            {
                _pendingByActor[actorNetId] = new PendingPlayProbe
                {
                    CardId = cardId,
                    DisplayName = cardId,
                    ActorNetId = actorNetId,
                    CombatGen = combatGen,
                    RoundNumber = roundNumber,
                    EnemyHpByCreature = new Dictionary<Creature, int>(),
                    TeamPowerSums = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                };
            }
        }

        // --- In-Combat Proxy Lookups (strictly for third-party mod cards with zero printed value) ---

        public static double GetProxyDamage(string cardId)
        {
            if (!ModAdaptiveLedger.Enabled || string.IsNullOrEmpty(cardId)) return 0.0;
            ModAdaptiveEntry e;
            if (!ModAdaptiveLedger.TryGetEntry("card", cardId, out e) || e == null || e.ObservedPlayCount <= 0)
            {
                return 0.0;
            }
            return Clamp(e.EmaDamage, 0.0, MaxDamage);
        }

        public static double GetProxyBlock(string cardId)
        {
            if (!ModAdaptiveLedger.Enabled || string.IsNullOrEmpty(cardId)) return 0.0;
            ModAdaptiveEntry e;
            if (!ModAdaptiveLedger.TryGetEntry("card", cardId, out e) || e == null || e.ObservedPlayCount <= 0)
            {
                return 0.0;
            }
            return Clamp(e.EmaBlock, 0.0, MaxBlock);
        }

        public static bool IsProxyAoeCard(string cardId)
        {
            if (!ModAdaptiveLedger.Enabled || string.IsNullOrEmpty(cardId)) return false;
            ModAdaptiveEntry e;
            if (!ModAdaptiveLedger.TryGetEntry("card", cardId, out e) || e == null || e.ObservedPlayCount <= 0)
            {
                return false;
            }
            return e.EmaAoeRate >= 0.45;
        }

        public static double GetProxyUtilityBonus(CardModel card)
        {
            if (!ModAdaptiveLedger.Enabled || !ModTextSemanticScorer.IsThirdPartyModEntity(card)) return 0.0;
            string cardId = ModAdaptiveLedger.ExtractModelId(card);
            if (string.IsNullOrEmpty(cardId)) return 0.0;

            ModAdaptiveEntry e;
            if (ModAdaptiveLedger.TryGetEntry("card", cardId, out e) && e != null && e.ObservedPlayCount > 0)
            {
                double utility = e.EmaDraw * 12.0 + e.EmaEnergy * 16.0 + e.EmaPowerBonus * 2.0 - e.EmaSelfHpLost * 1.2;
                return Clamp(utility, -12.0, 42.0);
            }

            // Cold-start text fallback on play 0 when static numbers are absent
            double cold = ModTextSemanticScorer.GetOrComputeCardScore(card);
            return Clamp(cold * 0.4, -6.0, 18.0);
        }

        // --- Snapshot helpers ---

        private static Dictionary<Creature, int> SnapshotEnemyHps(CombatState cs)
        {
            Dictionary<Creature, int> map = new Dictionary<Creature, int>();
            if (cs == null || cs.Enemies == null) return map;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e != null && e.IsAlive && e.CurrentHp > 0)
                {
                    map[e] = e.CurrentHp;
                }
            }
            return map;
        }

        private static int SnapshotTeamTotalBlock(CombatState cs)
        {
            if (cs == null || cs.Allies == null) return 0;
            int total = 0;
            for (int i = 0; i < cs.Allies.Count; i++)
            {
                Creature a = cs.Allies[i];
                if (a != null && a.IsAlive)
                {
                    total += Math.Max(0, a.Block);
                }
            }
            return total;
        }

        private static int ReadHandCount(Player actor)
        {
            try
            {
                if (actor != null && actor.PlayerCombatState != null
                    && actor.PlayerCombatState.Hand != null && actor.PlayerCombatState.Hand.Cards != null)
                {
                    return actor.PlayerCombatState.Hand.Cards.Count;
                }
            }
            catch { }
            return 0;
        }

        private static int ReadEnergy(Player actor)
        {
            try
            {
                if (actor != null && actor.PlayerCombatState != null)
                {
                    return Math.Max(0, actor.PlayerCombatState.Energy);
                }
            }
            catch { }
            return 0;
        }

        private static int ReadCardCostSafe(CardModel card)
        {
            try
            {
                if (card != null && card.EnergyCost != null)
                {
                    return Math.Max(0, card.EnergyCost.GetAmountToSpend());
                }
            }
            catch { }
            return 0;
        }

        private static Dictionary<string, int> SnapshotTrackedPowers(CombatState cs)
        {
            Dictionary<string, int> sums = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (cs == null) return sums;

            AccumulatePowersForList(cs.Allies, "ALLY:", sums);
            AccumulatePowersForList(cs.Enemies, "ENEMY:", sums);
            return sums;
        }

        private static void AccumulatePowersForList(IReadOnlyList<Creature> list, string sidePrefix, Dictionary<string, int> sums)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                Creature c = list[i];
                if (c == null || !c.IsAlive || c.Powers == null) continue;
                for (int pi = 0; pi < c.Powers.Count; pi++)
                {
                    PowerModel pm = c.Powers[pi];
                    if (pm == null || pm.Id == null) continue;
                    string entry = pm.Id.Entry ?? "";
                    if (string.IsNullOrEmpty(entry)) continue;
                    string upper = entry.ToUpperInvariant();
                    string bucket = null;
                    if (upper.Contains("STRENGTH")) bucket = "STRENGTH";
                    else if (upper.Contains("DEXTERITY")) bucket = "DEXTERITY";
                    else if (upper.Contains("FOCUS")) bucket = "FOCUS";
                    else if (upper.Contains("VULNERABLE")) bucket = "VULNERABLE";
                    else if (upper.Contains("WEAK")) bucket = "WEAK";
                    else if (upper.Contains("POISON")) bucket = "POISON";
                    if (bucket == null) continue;

                    string k = sidePrefix + bucket;
                    int prev = 0;
                    sums.TryGetValue(k, out prev);
                    sums[k] = prev + pm.Amount;
                }
            }
        }

        private static double ComputePowerDeltaScore(Dictionary<string, int> pre, Dictionary<string, int> post)
        {
            if (pre == null || post == null) return 0.0;
            double score = 0.0;
            score += Math.Max(0, GetSum(post, "ALLY:STRENGTH") - GetSum(pre, "ALLY:STRENGTH")) * 3.5;
            score += Math.Max(0, GetSum(post, "ALLY:DEXTERITY") - GetSum(pre, "ALLY:DEXTERITY")) * 3.5;
            score += Math.Max(0, GetSum(post, "ALLY:FOCUS") - GetSum(pre, "ALLY:FOCUS")) * 3.5;
            score += Math.Max(0, GetSum(post, "ENEMY:VULNERABLE") - GetSum(pre, "ENEMY:VULNERABLE")) * 2.5;
            score += Math.Max(0, GetSum(post, "ENEMY:WEAK") - GetSum(pre, "ENEMY:WEAK")) * 2.5;
            score += Math.Max(0, GetSum(post, "ENEMY:POISON") - GetSum(pre, "ENEMY:POISON")) * 2.0;
            return Clamp(score, 0.0, MaxPowerDelta);
        }

        private static int GetSum(Dictionary<string, int> dict, string key)
        {
            int v;
            return dict.TryGetValue(key, out v) ? v : 0;
        }

        private static double Clamp(double v, double lo, double hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }
    }
}
