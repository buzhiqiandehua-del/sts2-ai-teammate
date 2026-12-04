// Directive #5.176 - real OnUpgrade diff evaluator for every upgradeable card in sts2.dll.
//
// Ground truth (sts2.dll reflection only, tests/probe_5_176_upg*.cs):
//   CardModel.UpgradeInternal() (public, instance) runs the card's real per-card OnUpgrade()
//   override + EnergyCost.FinalizeUpgrade + DynamicVars.FinalizeUpgrade + marks IsUpgraded.
//   A canonical (Activator-created) instance throws CanonicalModelException; setting the
//   AbstractModel backing field `<IsMutable>k__BackingField = true` turns it into a detached
//   mutable instance so UpgradeInternal() can run with ZERO game-state / UI / deck side effects.
//   The effective energy cost after upgrade lives in CardEnergyCost._base (NOT Canonical,
//   which stays at the printed base cost). Keywords = CardModel.Keywords (IReadOnlySet).
//   Dynamic var magnitudes = DynamicVarSet[key].BaseValue (decimal).
//
// Godot-free: this module touches no Node/Control/scene object; it is pure reflection + math
// so it can be exercised in a standalone unit-test process with no live game.

using System;
using System.Collections.Generic;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>Immutable snapshot of a card's real before/after OnUpgrade state.</summary>
    public sealed class CardUpgradeDiff
    {
        public string CardId = "";
        public string TypeName = "";
        public bool Valid;
        public string Error = "";

        public int CostBefore;
        public int CostAfter;
        public int StarBefore;
        public int StarAfter;

        public readonly List<string> KeywordsBefore = new List<string>();
        public readonly List<string> KeywordsAfter = new List<string>();
        public readonly Dictionary<string, decimal> VarsBefore = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, decimal> VarsAfter = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        public int CostDelta { get { return CostBefore - CostAfter; } }   // positive = cheaper
        public int StarDelta { get { return StarBefore - StarAfter; } }

        public bool AddedKeyword(string kw) { return KeywordsAfter.Contains(kw) && !KeywordsBefore.Contains(kw); }
        public bool RemovedKeyword(string kw) { return KeywordsBefore.Contains(kw) && !KeywordsAfter.Contains(kw); }

        public decimal VarDelta(string key)
        {
            decimal a = 0m, b = 0m;
            VarsBefore.TryGetValue(key, out a);
            VarsAfter.TryGetValue(key, out b);
            return b - a;
        }
    }

    public static class CardUpgradeDiffEvaluator
    {
        private static readonly object _lock = new object();
        private static readonly Dictionary<string, CardUpgradeDiff> _cache =
            new Dictionary<string, CardUpgradeDiff>(StringComparer.OrdinalIgnoreCase);

        // --- cached reflection members -------------------------------------------------------
        private static FieldInfo _mutableField;
        private static MethodInfo _upgradeInternal;
        private static FieldInfo _costBaseField;
        private static bool _reflectionReady;
        private static bool _reflectionFailed;

        private static bool EnsureReflection()
        {
            if (_reflectionReady) return true;
            if (_reflectionFailed) return false;
            try
            {
                _mutableField = typeof(AbstractModel).GetField("<IsMutable>k__BackingField",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _upgradeInternal = typeof(CardModel).GetMethod("UpgradeInternal",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _costBaseField = typeof(CardEnergyCost).GetField("_base",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _reflectionReady = _mutableField != null && _upgradeInternal != null && _costBaseField != null;
            }
            catch { }
            if (!_reflectionReady) _reflectionFailed = true;
            return _reflectionReady;
        }

        private static string CardKey(CardModel card)
        {
            if (card == null) return "";
            try { if (card.Id != null && !string.IsNullOrEmpty(card.Id.Entry)) return card.Id.Entry; } catch { }
            return card.GetType().FullName;
        }

        private static int ReadEffectiveCost(CardModel c)
        {
            try
            {
                CardEnergyCost ec = c.EnergyCost;
                if (ec == null) return -1;
                if (_costBaseField != null) return Convert.ToInt32(_costBaseField.GetValue(ec));
                return ec.Canonical;
            }
            catch { return -1; }
        }

        private static void SnapshotVars(CardModel c, Dictionary<string, decimal> into)
        {
            into.Clear();
            try
            {
                DynamicVarSet dvs = c.DynamicVars;
                if (dvs == null) return;
                foreach (string k in dvs.Keys)
                {
                    if (string.IsNullOrEmpty(k)) continue;
                    object v = dvs[k];
                    if (v == null) { into[k] = 0m; continue; }
                    decimal bv = 0m;
                    try
                    {
                        PropertyInfo bp = v.GetType().GetProperty("BaseValue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (bp != null) bv = Convert.ToDecimal(bp.GetValue(v, null));
                    }
                    catch { }
                    into[k] = bv;
                }
            }
            catch { }
        }

        private static void SnapshotKeywords(CardModel c, List<string> into)
        {
            into.Clear();
            try
            {
                if (c.Keywords == null) return;
                foreach (CardKeyword kw in c.Keywords) into.Add(kw.ToString());
            }
            catch { }
        }

        /// <summary>
        /// Computes (and caches by CardId.Entry) the real OnUpgrade diff for a card. Never throws;
        /// a failure produces a diff with Valid=false. The source card object is never mutated.
        /// </summary>
        public static CardUpgradeDiff GetDiff(CardModel card)
        {
            if (card == null) return new CardUpgradeDiff();
            string key = CardKey(card);
            if (string.IsNullOrEmpty(key)) return new CardUpgradeDiff();
            lock (_lock)
            {
                CardUpgradeDiff cached;
                if (_cache.TryGetValue(key, out cached)) return cached;

                CardUpgradeDiff d = new CardUpgradeDiff();
                d.CardId = key;
                d.TypeName = card.GetType().Name;
                try
                {
                    if (!EnsureReflection()) throw new InvalidOperationException("upgrade reflection unavailable");
                    CardModel work = (CardModel)Activator.CreateInstance(card.GetType(), true);
                    if (work == null) throw new InvalidOperationException("detached card creation failed");
                    _mutableField.SetValue(work, true);  // detach from canonical guard

                    d.CostBefore = ReadEffectiveCost(work);
                    d.StarBefore = work.CanonicalStarCost;
                    SnapshotKeywords(work, d.KeywordsBefore);
                    SnapshotVars(work, d.VarsBefore);

                    int upgParamCount = _upgradeInternal.GetParameters().Length;
                    _upgradeInternal.Invoke(work, upgParamCount == 0 ? null : new object[] { true });

                    d.CostAfter = ReadEffectiveCost(work);
                    d.StarAfter = work.CanonicalStarCost;
                    SnapshotKeywords(work, d.KeywordsAfter);
                    SnapshotVars(work, d.VarsAfter);
                    d.Valid = true;
                }
                catch (Exception ex)
                {
                    d.Valid = false;
                    d.Error = ex.GetType().Name + ":" + ex.Message;
                }
                _cache[key] = d;
                return d;
            }
        }

        // --- quality scoring -----------------------------------------------------------------

        private static double VarGain(CardUpgradeDiff d, string key, double perPoint, double cap)
        {
            double delta = (double)d.VarDelta(key);
            if (delta <= 0.0) return 0.0;
            return Math.Min(cap, delta * perPoint);
        }

        /// <summary>
        /// Logic-level upgrade table: cards whose OnUpgrade changes OnPlay behaviour rather than
        /// (or in addition to) a DynamicVar / keyword / cost number.
        /// </summary>
        private static double LogicBonus(string id)
        {
            switch (id)
            {
                case "APOTHEOSIS": return 34.0;      // upgrade every card in hand + draw pile
                case "ARMAMENTS": return 32.0;       // upgrades all cards in hand
                case "MALAISE": return 28.0;         // X +1 (scales with energy)
                case "SEEK": return 24.0;            // search depth / reliability
                case "TRUE_GRIT": return 26.0;       // random exhaust -> choose exhaust
                case "STORM_OF_STEEL": return 22.0;  // created Shivs come upgraded
                case "HIDDEN_DAGGERS": return 22.0;
                case "KNIFE_TRAP": return 22.0;
                case "SEARING_BLOW": return 30.0;    // infinite growth each upgrade
                case "WARCRY": return 18.0;
                case "HOLOGRAM": return 12.0;        // +block in addition to Exhaust removal
                case "CORRUPTION": return 20.0;      // cost 3->2 + logic
                case "WELL_LAID_PLANS": return 14.0; // cost 2->1 + logic
                case "BLUR": return 14.0;
                case "REBOUND": return 14.0;
                case "FINISHER": return 16.0;
                case "TRUE_GRIT_UPGRADED": return 10.0;
                default: return 0.0;
            }
        }

        /// <summary>
        /// Quantifies a real upgrade: "transformation" upgrades (cost down / debuff removed /
        /// mechanic multiplier up) score far above a plain +2~+3 Strike damage bump.
        /// Returns roughly 0..60; callers clamp/scale to their own 0..35 band.
        /// </summary>
        public static double UpgradeQualityScore(CardUpgradeDiff diff, CardModel card, Player actor, RunState runState)
        {
            if (diff == null || !diff.Valid || card == null) return 0.0;
            double q = 0.0;
            string id = string.IsNullOrEmpty(diff.CardId) ? CardKey(card) : diff.CardId;
            string u = id.ToUpperInvariant();

            // ---------------------------------------------------------------------------------
            // #5.243 Universal 3-Tier Upgrade Delta Formula (zero per-card blacklists):
            //   Tier 1 (+24..+48): Cost/Star reduction, negative keyword removal, draw/energy/
            //                      stars/hit-count/repeat/core-power scaling gains.
            //   Tier 2 (+14..+24): Positive keywords (Innate/Retain/Sly), debuff duration/stack
            //                      (Weak/Vulnerable/Doom), and AOE damage upgrades (1.6x).
            //   Tier 3 (<= 9.0)  : Pure single-target Damage or Block deltas (strictly capped).
            // ---------------------------------------------------------------------------------

            // Tier 1: Cost / Star reduction
            int cd = diff.CostDelta;
            if (cd > 0)
            {
                if (diff.CostBefore > 0 && diff.CostAfter <= 0) q += 44.0;
                else q += 34.0 * Math.Min(2, cd);
            }
            int sd = diff.StarDelta;
            if (sd > 0) q += 28.0 * Math.Min(2, sd);

            // Tier 1: Negative keyword removal
            if (diff.RemovedKeyword("Exhaust")) q += 36.0;
            if (diff.RemovedKeyword("Ethereal")) q += 34.0;
            if (diff.RemovedKeyword("Unplayable")) q += 32.0;

            // Tier 1: Draw / Energy / Stars / Multi-hit / Core engine scalers
            q += VarGain(diff, "HitCount", 30.0, 44.0);
            q += VarGain(diff, "Repeat", 28.0, 42.0);
            q += VarGain(diff, "IntangiblePower", 30.0, 44.0);
            q += VarGain(diff, "Cards", 26.0, 42.0);
            q += VarGain(diff, "Energy", 26.0, 42.0);
            q += VarGain(diff, "Shivs", 20.0, 36.0);
            q += VarGain(diff, "Summon", 20.0, 36.0);
            q += VarGain(diff, "Stars", 24.0, 38.0);
            q += VarGain(diff, "StarNextTurnPower", 24.0, 38.0);
            q += VarGain(diff, "OstyDamage", 14.0, 26.0);

            string[] tier1Powers = { "Strength", "Dexterity", "Focus", "Accuracy", "PhantomBladesPower",
                "PhantomBlades", "Poison", "AfterimagePower", "Afterimage", "EnvenomPower", "BurstPower",
                "ThornsPower", "Artifact" };
            for (int i = 0; i < tier1Powers.Length; i++)
            {
                q += VarGain(diff, tier1Powers[i], 24.0, 40.0);
            }

            // Tier 2: Positive keyword addition
            if (diff.AddedKeyword("Innate")) q += 20.0;
            if (diff.AddedKeyword("Retain")) q += 18.0;
            if (diff.AddedKeyword("Sly")) q += 14.0;

            // Tier 2: Debuff duration / stack increases
            string[] tier2Debuffs = { "Weak", "Vulnerable", "WeakPower", "VulnerablePower", "Doom" };
            for (int i = 0; i < tier2Debuffs.Length; i++)
            {
                q += VarGain(diff, tier2Debuffs[i], 15.0, 22.0);
            }

            // Tier 2 (AOE Damage) vs Tier 3 (Single-target flat Damage / Block capped <= 9.0)
            bool isAoe = false;
            try { isAoe = card.TargetType == TargetType.AllEnemies; } catch { }
            double dmg = (double)diff.VarDelta("Damage");
            if (dmg > 0.0)
            {
                bool basic = u.StartsWith("STRIKE") || u.StartsWith("DEFEND") || u.Contains("BASIC");
                if (isAoe)
                {
                    // Tier 2 AOE damage upgrade: 1.6x damage-delta boost above Tier 3 single-target,
                    // capped strictly <= 18.0 so Tier 1 transformations (+24..+48) still dominate.
                    q += Math.Min(18.0, Math.Max(14.0, dmg * 1.6 + 8.0));
                }
                else
                {
                    q += Math.Min(9.0, dmg * (basic ? 1.0 : 1.5));
                }
            }
            double blk = (double)diff.VarDelta("Block");
            if (blk > 0.0)
            {
                bool basic = u.StartsWith("DEFEND") || u.StartsWith("STRIKE") || u.Contains("BASIC");
                double blkGain = Math.Min(9.0, blk * (basic ? 1.0 : 1.5));
                // Keep pure single-target flat Damage + Block combined strictly <= 9.0 when no AOE
                if (!isAoe)
                {
                    q = Math.Min(q + blkGain, Math.Max(q, 9.0));
                }
                else
                {
                    q += blkGain;
                }
            }
            // Heal / HpLoss / Gold style scalars are minor.
            q += VarGain(diff, "Heal", 2.0, 8.0);
            q += Math.Max(0.0, VarGain(diff, "Gold", 0.15, 8.0));

            // 6) Logic-level supplement.
            q += LogicBonus(id);

            return q;
        }

        /// <summary>Convenience: diff + quality for a card (the real card object is untouched).</summary>
        public static double ScoreUpgrade(CardModel card, Player actor, RunState runState)
        {
            return UpgradeQualityScore(GetDiff(card), card, actor, runState);
        }

        /// <summary>Audit helper used by tests: compute diffs for every upgradeable card, no throw.</summary>
        public static int SweepAllUpgradeable()
        {
            int computed = 0;
            try
            {
                Type[] types = typeof(CardModel).Assembly.GetTypes();
                for (int i = 0; i < types.Length; i++)
                {
                    Type t = types[i];
                    if (t == null || t.IsAbstract || !typeof(CardModel).IsAssignableFrom(t)) continue;
                    CardModel c = null;
                    try { c = (CardModel)Activator.CreateInstance(t, true); } catch { continue; }
                    bool up;
                    try { up = c.IsUpgradable; } catch { continue; }
                    if (!up) continue;
                    CardUpgradeDiff d = GetDiff(c);
                    if (d != null) computed++;
                }
            }
            catch { }
            return computed;
        }
    }
}
