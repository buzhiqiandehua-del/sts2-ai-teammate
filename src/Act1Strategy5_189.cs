// Directive #5.189 - Act 1 dual-map strategy, boss-preview drafting and twelve encounter
// policies, all expressed as pure functions so they can be unit-tested without Godot.
//
// Ground truth (sts2.dll, read-only reflection / IL - tests/probe_5_189_*.cs):
//   * PowerModel Id.Entry: ASLEEP_POWER / SLIPPERY_POWER / PLOW_POWER / SHRIEK_POWER /
//     SKITTISH_POWER / SLOW_POWER / ARTIFACT_POWER (types: AsleepPower, SlipperyPower,
//     PlowPower, ShriekPower, SkittishPower, SlowPower, ArtifactPower).
//   * AsleepPower.AfterDamageReceived: any non-zero `DamageResult.UnblockedDamage` from a
//     card removes the power, plays the Wake anim and stuns the owner for one move.
//     => there is NO "safe chip": every 1-damage attack throws the sleep window away.
//   * PlowPower.AfterDamageReceived: if `UnblockedDamage > 0` AND
//     `target.CurrentHp <= PlowPower.Amount` the plow breaks (power removed, beast stunned).
//     => `PlowPower.Amount` IS the stun threshold; distance to it is `CurrentHp - Amount`.
//   * ShriekPower.AfterDamageReceived: identical shape -> `CurrentHp <= Amount` stuns the eel.
//   * SkittishPower.AfterAttack: the FIRST attack that lands on a gardener each turn grants
//     `SkittishPower.Amount` Block (10). Splitting damage across gardeners re-arms it.
//   * SlowPower.ModifyDamageMultiplicative: 1 + 0.1 * stacks; AfterCardPlayed adds +1 stack
//     per card played, AfterSideTurnStart resets. => low damage first, high damage last.
//   * ArtifactPower.TryModifyPowerAmountReceived: consumes one stack per incoming debuff and
//     nulls it. => cheap/secondary debuffs must strip before the core debuff.
//   * Beckon.OnTurnEndInHand: 6 unblockable HP loss if it is still in hand at end of turn.
//   * CardReward+<OnSelect>d__50.MoveNext: an index is legal only when
//     `index < _cards.Count + CardRewardAlternative.Generate(reward).Count`; anything else
//     logs "Received bad player choice index N ...". Card picks must never index into the
//     alternatives range.
//   * RunState.Act returns ActModel; ActModel.BossEncounter returns the act boss EncounterModel.

using System;
using System.Collections.Generic;
using System.Reflection;

namespace AiTeammate
{
    /// <summary>Which Act-1 map the run is on. `RunState.Act` is the authoritative source.</summary>
    public static class Act1MapKind5_189
    {
        public const string Overgrowth = "OVERGROWTH";
        public const string Underdocks = "UNDERDOCKS";
        public const string Unknown = "UNKNOWN";

        /// <summary>Resolves the map from the live ActModel type name and/or FilePathIdentifier.</summary>
        public static string Resolve(string actTypeName, string actFilePathIdentifier)
        {
            string a = (actTypeName ?? "").ToUpperInvariant();
            string b = (actFilePathIdentifier ?? "").ToUpperInvariant();
            if (a.IndexOf("OVERGROWTH", StringComparison.Ordinal) >= 0 || b.IndexOf("OVERGROWTH", StringComparison.Ordinal) >= 0)
                return Overgrowth;
            if (a.IndexOf("UNDERDOCKS", StringComparison.Ordinal) >= 0 || b.IndexOf("UNDERDOCKS", StringComparison.Ordinal) >= 0)
                return Underdocks;
            return Unknown;
        }

        public static bool IsOvergrowth(string kind)
        {
            return string.Equals(kind, Overgrowth, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsUnderdocks(string kind)
        {
            return string.Equals(kind, Underdocks, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Out-of-combat (card reward / shop) bias for the two Act-1 maps + boss preview.</summary>
    public static class Act1DraftPolicy5_189
    {
        public const double VantomMultiHitBonus = 18.0;
        public const double VantomMultiHitBonusWhenMissing = 24.0;
        public const double MapAttackBonus = 6.0;
        public const double MapAoeBonus = 7.0;
        public const double MapDefenseBonus = 7.0;

        /// <summary>
        /// Overgrowth leans offence (quality damage + AoE), Underdocks leans defence
        /// (Block / Weak / damage reduction). Values are small on purpose: a map tilt must
        /// never outvote a genuinely stronger card, only break close calls.
        /// </summary>
        public static double MapBias(string mapKind, bool isAttack, bool isAoe, bool isBlockSkill,
            bool appliesWeak, bool appliesVulnerable, int cost, double printedDamage)
        {
            if (string.IsNullOrEmpty(mapKind) || mapKind == Act1MapKind5_189.Unknown) return 0.0;
            double bias = 0.0;
            if (Act1MapKind5_189.IsOvergrowth(mapKind))
            {
                if (isAttack && printedDamage >= 6.0) bias += MapAttackBonus;
                if (isAoe && isAttack) bias += MapAoeBonus;
                else if (isAoe) bias += MapAoeBonus * 0.6;
                if (appliesVulnerable) bias += 2.5;
                if (isBlockSkill && !isAoe) bias -= 2.0;      // offence map: pure defence is filler
            }
            else if (Act1MapKind5_189.IsUnderdocks(mapKind))
            {
                if (isBlockSkill) bias += MapDefenseBonus;
                if (appliesWeak) bias += 5.0;
                if (isAttack && cost >= 2 && printedDamage < 10.0) bias -= 2.5;
                if (isAoe && isAttack) bias -= 1.5;            // AoE is less urgent than mitigation
            }
            return bias;
        }

        public static bool BossIsVantom(string bossId)
        {
            if (string.IsNullOrEmpty(bossId)) return false;
            return bossId.ToUpperInvariant().IndexOf("VANTOM", StringComparison.Ordinal) >= 0;
        }

        /// <summary>
        /// Pre-boss drafting: VANTOM opens with SLIPPERY_POWER:18 (each hit is clamped to 1 until
        /// the stacks are gone), so a deck with zero multi-hit Attacks cannot open the boss.
        /// The first 1-2 multi-hit cards are worth far more than their printed score.
        /// </summary>
        public static double BossPreviewBias(string bossId, bool candidateIsMultiHitAttack,
            bool candidateIsZeroCostAttack, int deckMultiHitCount, int deckSize)
        {
            if (!BossIsVantom(bossId) || !candidateIsMultiHitAttack) return 0.0;
            if (deckMultiHitCount <= 0) return VantomMultiHitBonusWhenMissing + (candidateIsZeroCostAttack ? 4.0 : 0.0);
            if (deckMultiHitCount == 1) return VantomMultiHitBonus * 0.5;
            if (deckMultiHitCount >= 3) return 2.0;
            return VantomMultiHitBonus * 0.25;
        }

        /// <summary>0-cost attacks (Shiv-likes) still consume a Slippery stack per hit.</summary>
        public static bool IsCheapStripper(int cost, int hits, bool isAttack)
        {
            return isAttack && hits >= 2 && cost <= 1;
        }
    }

    /// <summary>In-combat policies shared by both players' beam search.</summary>
    public static class Act1CombatPolicy5_189
    {
        /// <summary>Minimum burst (hand damage this turn) that justifies waking a sleeper.</summary>
        public const double WakeBurstThreshold = 24.0;
        public const double RaceDamageScale = 0.14;
        public const double RaceDamageCap = 12.0;
        public const double RaceBlockPenaltyScale = 0.35;
        public const double RaceBlockPenaltyCap = 8.0;

        /// <summary>
        /// LAGAVULIN_MATRIARCH / BYGONE_EFFIGY while ASLEEP_POWER is up.
        /// AsleepPower is removed by ANY unblocked damage, so a small chip attack is strictly
        /// worse than a Power/Skill: it converts a free setup turn into a live boss turn.
        /// </summary>
        public static double SleepWindowAdjustment(bool asleep, bool isAttack, bool isPowerOrSkill,
            double burstAvailableThisTurn, double targetHp, bool targetKillableThisTurn)
        {
            if (!asleep) return 0.0;
            if (isPowerOrSkill) return 14.0;                     // free setup, no wake risk
            if (!isAttack) return 4.0;
            if (targetKillableThisTurn) return 30.0;             // wake + kill is perfect
            if (burstAvailableThisTurn >= WakeBurstThreshold) return 10.0;  // planned burst wake
            double shortfall = WakeBurstThreshold - Math.Max(0.0, burstAvailableThisTurn);
            return -(10.0 + Math.Min(18.0, shortfall * 0.5));    // chip-wake: hard penalty
        }

        /// <summary>WATERFALL_GIANT / BYRDONIS: the fight is lost by turn count, not by chip.</summary>
        public static double RaceModeAdjustment(bool race, bool isAttack, double effDamage, double effBlock)
        {
            if (!race) return 0.0;
            double bias = 0.0;
            if (isAttack && effDamage > 0.0) bias += Math.Min(RaceDamageCap, effDamage * RaceDamageScale);
            if (effBlock > 0.0) bias -= Math.Min(RaceBlockPenaltyCap, effBlock * RaceBlockPenaltyScale);
            return bias;
        }

        /// <summary>
        /// PLOW_POWER / SHRIEK_POWER threshold line.
        /// `hpToThreshold` = CurrentHp - power.Amount (stun when the NEXT unblocked hit brings HP
        /// to or below Amount). If this card crosses the line while no follow-up damage is left,
        /// and next turn's draw pile can actually punish the stun, hold one point above it.
        /// </summary>
        public static double StunLineAdjustment(int hpToThreshold, double damageNow, bool killNow,
            bool damageLeftAfterThis, bool nextTurnBurstFromDrawPile, bool isAttack)
        {
            if (!isAttack || killNow || hpToThreshold <= 0) return 0.0;
            bool crosses = damageNow >= hpToThreshold;
            if (!crosses) return 0.0;
            if (damageLeftAfterThis) return 6.0;                 // break it and keep punching
            if (nextTurnBurstFromDrawPile) return -16.0;         // hold at the line, cash next turn
            return 4.0;                                          // no payoff next turn: just break it
        }

        /// <summary>
        /// CUBEX_CONSTRUCT / ARTIFACT_POWER: cheap secondary debuffs must strip the artifact
        /// before a core Vulnerable/Weak is spent into it.
        /// </summary>
        public static double ArtifactStripAdjustment(int artifactStacks, bool appliesDebuff,
            bool coreDebuff, int cost, double effDamage)
        {
            if (artifactStacks <= 0 || !appliesDebuff) return 0.0;
            if (coreDebuff)
            {
                // A high-value debuff wasted on a stack is a tempo loss; a card that also deals
                // real damage keeps most of its value.
                return effDamage >= 10.0 ? -4.0 : -14.0;
            }
            return cost <= 1 ? 9.0 : 5.0;                        // cheap strip first
        }

        /// <summary>
        /// SOUL_FYSH CARD.BECKON: 6 unblockable HP at end of turn. With no Dexterity, playing the
        /// Beckon (removing it) beats a plain 5-Block Defend; with Dexterity the Block can win.
        /// </summary>
        public static double BeckonAdjustment(bool cardIsBeckon, bool handHasBeckon, bool isBlockSkill,
            int dexterity, double effBlock)
        {
            if (cardIsBeckon) return dexterity <= 0 ? 20.0 : 10.0;
            if (!handHasBeckon) return 0.0;
            if (isBlockSkill && dexterity <= 0 && effBlock <= 6.0) return -6.0;
            return 0.0;
        }

        /// <summary>
        /// Single-target focus. Spreading light hits is only correct for AoE; a plain attack on a
        /// second target while the first is nearly dead wastes the kill.
        /// </summary>
        public static double FocusFireAdjustment(bool multiEnemy, bool aoe, bool targetIsLowestHp,
            bool targetAlreadyDamaged, double targetHpRatio, bool lethal)
        {
            if (!multiEnemy || aoe) return 0.0;
            if (lethal) return 14.0;
            double bias = 0.0;
            if (targetAlreadyDamaged) bias += 4.0;
            if (targetIsLowestHp) bias += 5.0;
            if (targetHpRatio <= 0.35) bias += 4.0;
            return bias;
        }

        /// <summary>SLOW_POWER ordering: low damage first so later cards inherit the stacks.</summary>
        public static double SlowOrderAdjustment(double effDamage, int cardsPlayedThisTurn)
        {
            if (effDamage <= 0.0) return 0.0;
            // The 0.1/card multiplier is already inside the damage estimate; this tiny term only
            // breaks ties between two otherwise equal attacks (cheap/low first).
            return cardsPlayedThisTurn <= 0 ? 1.5 : 0.0;
        }

        /// <summary>PHANTASMAL_GARDENERS: finish a kill, or commit to one target; AoE is premium.</summary>
        public static double GardenerAdjustment(bool killable, bool aoe, double targetHpRatio, bool skittishUp)
        {
            double bias = 0.0;
            if (killable) bias += 26.0;
            if (aoe) bias += 12.0;
            if (skittishUp && !killable && targetHpRatio > 0.5) bias -= 6.0;
            return bias;
        }

        /// <summary>THE_KIN: weaken the enemy whose telegraphed hit hurts the most.</summary>
        public static double WeakToHighestIntentAdjustment(bool appliesWeak, bool targetIsHighestIntent,
            int targetIncomingDamage)
        {
            if (!appliesWeak || !targetIsHighestIntent) return 0.0;
            return Math.Min(12.0, 3.0 + Math.Max(0, targetIncomingDamage) * 0.35);
        }

        /// <summary>Map tilt inside combat: Overgrowth presses damage, Underdocks buys survival.</summary>
        public static double MapCombatBias(string mapKind, bool isAttack, double effDamage, double effBlock)
        {
            if (Act1MapKind5_189.IsOvergrowth(mapKind))
                return isAttack ? Math.Min(6.0, effDamage * 0.05) : 0.0;
            if (Act1MapKind5_189.IsUnderdocks(mapKind))
            {
                double bias = effBlock > 0.0 ? Math.Min(7.0, effBlock * 0.10) : 0.0;
                if (isAttack) bias -= Math.Min(2.5, effDamage * 0.02);
                return bias;
            }
            return 0.0;
        }
    }

    /// <summary>DENSE_VEGETATION: TRUDGE_ON by default; only a real AoE team takes the fight.</summary>
    public static class DenseVegetationPolicy5_189
    {
        public const int AoeThreshold = 2;
        public const string TrudgeOn = "TRUDGE_ON";
        public const string Rest = "REST";
        public const string Fight = "FIGHT";

        /// <summary>
        /// Returns the preferred option key. REST (heal -> Wriggler fight) is only acceptable when
        /// the team brings at least two quality AoE cards; otherwise pay 8 HP and take the gold.
        /// </summary>
        public static string PreferOption(bool hasTrudgeOn, bool hasRest, bool hasFight,
            int teamAoeCount, double minTeamHpRatio)
        {
            bool aoeViable = IsAoeRunViable(teamAoeCount, minTeamHpRatio);
            if (hasRest && aoeViable) return Rest;          // AoE team may take the combat branch
            if (hasTrudgeOn) return TrudgeOn;                // default: pay 8 HP, take the gold
            if (hasFight && aoeViable) return Fight;
            if (hasRest) return aoeViable ? Rest : TrudgeOn;
            return TrudgeOn;
        }

        /// <summary>Score delta that makes the policy win inside the generic evaluator.</summary>
        public static double OptionBias(string optionKey, int teamAoeCount, double minTeamHpRatio)
        {
            string k = (optionKey ?? "").ToUpperInvariant();
            if (k.IndexOf("TRUDGE", StringComparison.Ordinal) >= 0)
                return minTeamHpRatio >= 0.6 ? 18.0 : 26.0;
            if (k.IndexOf("FIGHT", StringComparison.Ordinal) >= 0)
                return teamAoeCount >= AoeThreshold ? 8.0 : -22.0;
            // heal-then-fight option: only worth it with AoE
            return teamAoeCount >= AoeThreshold && minTeamHpRatio < 0.5 ? 10.0 : -28.0;
        }

        public static bool IsAoeRunViable(int teamAoeCount, double minTeamHpRatio)
        {
            return teamAoeCount >= AoeThreshold && minTeamHpRatio >= 0.45;
        }
    }

    /// <summary>
    /// Card reward index legality.
    /// CardReward.OnSelect accepts `index &lt; _cards.Count + alternatives.Count`; our picks are
    /// always card indices, so they must stay strictly below `_cards.Count`. A stale pending
    /// choice from another screen (card-select grid, Orrery, ...) must never be submitted here.
    /// </summary>
    public static class CardRewardIndexPolicy5_189
    {
        public static int MaxValidIndex(int cardCount, int alternativeCount)
        {
            int n = Math.Max(0, cardCount) + Math.Max(0, alternativeCount);
            return n <= 0 ? 0 : n - 1;
        }

        public static bool IsValid(int index, int cardCount, int alternativeCount)
        {
            return index >= 0 && index < Math.Max(0, cardCount);
        }

        public static bool IsValidForChoice(int index, int cardCount, int alternativeCount)
        {
            return index >= 0 && index <= MaxValidIndex(cardCount, alternativeCount);
        }

        public static int ClampCardPick(int index, int cardCount)
        {
            if (cardCount <= 0) return 0;
            if (index < 0) return 0;
            if (index >= cardCount) return cardCount - 1;
            return index;
        }

        /// <summary>
        /// Resolves the index to submit for a live card-reward choice. When the queued card id is
        /// present in the on-screen options, its real position wins (immune to queue drift);
        /// otherwise the queued index is clamped into the card range, never into alternatives.
        /// </summary>
        public static int ResolvePickIndex(string pendingCardId, int pendingIndex, string[] optionCardIds,
            int cardCount, int alternativeCount)
        {
            if (optionCardIds != null && !string.IsNullOrEmpty(pendingCardId))
            {
                for (int i = 0; i < optionCardIds.Length && i < cardCount; i++)
                {
                    if (string.Equals(optionCardIds[i], pendingCardId, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }
            return ClampCardPick(pendingIndex, cardCount);
        }
    }

    /// <summary>
    /// Live-board bridge. Every read is reflection-safe and fail-open; nothing here mutates state.
    /// </summary>
    public static class Act1StrategyLive5_189
    {
        public static string ReadMapKind(object runState)
        {
            try
            {
                if (runState == null) return Act1MapKind5_189.Unknown;
                object act = GetMember(runState, "Act");
                if (act == null) return Act1MapKind5_189.Unknown;
                string typeName = act.GetType().Name;
                string fileId = null;
                try
                {
                    PropertyInfo p = act.GetType().GetProperty("FilePathIdentifier",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (p != null) fileId = Convert.ToString(p.GetValue(act, null));
                }
                catch { }
                return Act1MapKind5_189.Resolve(typeName, fileId);
            }
            catch { return Act1MapKind5_189.Unknown; }
        }

        public static string ReadBossId(object runState)
        {
            try
            {
                if (runState == null) return "";
                object act = GetMember(runState, "Act");
                if (act == null) return "";
                object boss = GetMember(act, "BossEncounter");
                return boss != null ? boss.GetType().Name : "";
            }
            catch { return ""; }
        }

        /// <summary>Counts multi-hit Attacks in a deck using live DynamicVars (Hits/HitCount/Repeat).</summary>
        public static int CountDeckMultiHitAttacks(object player)
        {
            try
            {
                if (player == null) return 0;
                object deck = GetMember(player, "Deck");
                if (deck == null) return 0;
                object cards = GetMember(deck, "Cards");
                System.Collections.IEnumerable seq = cards as System.Collections.IEnumerable;
                if (seq == null) return 0;
                int n = 0;
                foreach (object c in seq)
                {
                    if (c == null) continue;
                    if (IsMultiHitAttackCard(c)) n++;
                }
                return n;
            }
            catch { return 0; }
        }

        public static bool IsMultiHitAttackCard(object card)
        {
            try
            {
                if (card == null) return false;
                object type = GetMember(card, "Type");
                string ts = type != null ? type.ToString() : "";
                if (ts.IndexOf("Attack", StringComparison.OrdinalIgnoreCase) < 0) return false;
                object dv = GetMember(card, "DynamicVars");
                if (dv != null)
                {
                    string[] keys = new string[] { "Hits", "HitCount", "Repeat" };
                    for (int i = 0; i < keys.Length; i++)
                    {
                        object var = GetIndexer(dv, keys[i]);
                        if (var == null) continue;
                        object bv = GetMember(var, "BaseValue");
                        if (bv != null && Convert.ToInt32(bv) >= 2) return true;
                    }
                }
                string id = GetCardId(card).ToUpperInvariant();
                return id.IndexOf("SWORD_BOOMERANG", StringComparison.Ordinal) >= 0
                    || id.IndexOf("BARRAGE", StringComparison.Ordinal) >= 0
                    || id.IndexOf("FIEND_FIRE", StringComparison.Ordinal) >= 0
                    || id.IndexOf("FLAK_CANNON", StringComparison.Ordinal) >= 0
                    || id.IndexOf("HELIX_DRILL", StringComparison.Ordinal) >= 0
                    || id.IndexOf("MULTI_CAST", StringComparison.Ordinal) >= 0;
            }
            catch { return false; }
        }

        public static string GetCardId(object card)
        {
            try
            {
                object id = GetMember(card, "Id");
                if (id == null) return "";
                object entry = GetMember(id, "Entry");
                return entry != null ? entry.ToString() : "";
            }
            catch { return ""; }
        }

        /// <summary>
        /// Rough "how much damage can this hand deal right now" for the sleep-wake decision.
        /// Uses printed Damage x hits, capped by available energy; deliberately ignores relics so
        /// it under-estimates rather than over-estimates (a wrong "wake" is the costly mistake).
        /// </summary>
        public static double EstimateHandBurst(object player, int energy)
        {
            try
            {
                if (player == null) return 0.0;
                object pcs = GetMember(player, "PlayerCombatState");
                if (pcs == null) return 0.0;
                object hand = GetMember(pcs, "Hand");
                if (hand == null) return 0.0;
                object cards = GetMember(hand, "Cards");
                System.Collections.IEnumerable seq = cards as System.Collections.IEnumerable;
                if (seq == null) return 0.0;
                double total = 0.0;
                int energyLeft = Math.Max(0, energy);
                foreach (object c in seq)
                {
                    if (c == null) continue;
                    int cost = ReadCardCost(c);
                    if (cost > energyLeft) continue;
                    double dmg = ReadPrintedDamage(c);
                    if (dmg <= 0.0) continue;
                    int hits = ReadHitCount(c);
                    total += dmg * Math.Max(1, hits);
                    energyLeft -= cost;
                    if (energyLeft <= 0) break;
                }
                return total;
            }
            catch { return 0.0; }
        }

        /// <summary>
        /// Next-turn burst estimate from the top of the draw pile. Only Attacks whose printed
        /// damage sums above `threshold` count as "a real punish turn".
        /// </summary>
        public static bool DrawPileHasBurst(object player, int lookAt, double threshold)
        {
            try
            {
                if (player == null) return false;
                object pcs = GetMember(player, "PlayerCombatState");
                if (pcs == null) return false;
                object pile = GetMember(pcs, "DrawPile");
                if (pile == null) return false;
                object cards = GetMember(pile, "Cards");
                System.Collections.IEnumerable seq = cards as System.Collections.IEnumerable;
                if (seq == null) return false;
                double total = 0.0;
                int seen = 0;
                foreach (object c in seq)
                {
                    if (c == null) continue;
                    if (seen++ >= Math.Max(1, lookAt)) break;
                    double dmg = ReadPrintedDamage(c);
                    if (dmg > 0.0) total += dmg * Math.Max(1, ReadHitCount(c));
                }
                return total >= threshold;
            }
            catch { return false; }
        }

        public static double ReadPrintedDamage(object card)
        {
            try
            {
                object dv = GetMember(card, "DynamicVars");
                if (dv == null) return 0.0;
                object dmg = GetIndexer(dv, "Damage");
                if (dmg == null) return 0.0;
                object bv = GetMember(dmg, "BaseValue");
                return bv != null ? Math.Max(0.0, Convert.ToDouble(bv)) : 0.0;
            }
            catch { return 0.0; }
        }

        public static int ReadHitCount(object card)
        {
            try
            {
                object dv = GetMember(card, "DynamicVars");
                if (dv == null) return 1;
                string[] keys = new string[] { "Hits", "HitCount", "Repeat" };
                for (int i = 0; i < keys.Length; i++)
                {
                    object var = GetIndexer(dv, keys[i]);
                    if (var == null) continue;
                    object bv = GetMember(var, "BaseValue");
                    if (bv != null) return Math.Max(1, Convert.ToInt32(bv));
                }
            }
            catch { }
            return 1;
        }

        public static int ReadCardCost(object card)
        {
            try
            {
                object ec = GetMember(card, "EnergyCost");
                if (ec == null) return 1;
                MethodInfo m = ec.GetType().GetMethod("GetWithModifiers",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (m == null) return 1;
                ParameterInfo[] ps = m.GetParameters();
                object vm = ps.Length == 1 && ps[0].ParameterType.IsEnum
                    ? Enum.ToObject(ps[0].ParameterType, 0) : null;
                object v = vm != null ? m.Invoke(ec, new object[] { vm }) : m.Invoke(ec, null);
                return Math.Max(0, Convert.ToInt32(v));
            }
            catch { return 1; }
        }

        private static object GetIndexer(object o, string key)
        {
            try
            {
                PropertyInfo idx = o.GetType().GetProperty("Item", new Type[] { typeof(string) });
                if (idx != null) return idx.GetValue(o, new object[] { key });
            }
            catch { }
            return null;
        }

        private static object GetMember(object o, string name)
        {
            if (o == null) return null;
            try
            {
                PropertyInfo p = o.GetType().GetProperty(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
                if (p != null) return p.GetValue(o, null);
                FieldInfo f = o.GetType().GetField(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
                if (f != null) return f.GetValue(o);
            }
            catch { }
            return null;
        }
    }
}
