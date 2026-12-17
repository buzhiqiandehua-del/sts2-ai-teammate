using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Models;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.269 Module 1:
    /// Cold-start bilingual (CN/EN) text semantic parser for third-party Mod entities.
    /// Strictly gated by IsThirdPartyModEntity (Assembly != typeof(CardModel).Assembly).
    /// Results are cached per ModelId / cacheKey in a thread-safe process cache.
    /// Strict C# 5 compatible.
    /// </summary>
    public static class ModTextSemanticScorer
    {
        public const double CardMinScore = -15.0;
        public const double CardMaxScore = 45.0;
        public const double RelicMinScore = -15.0;
        public const double RelicMaxScore = 55.0;

        private static readonly ConcurrentDictionary<string, double> _cardTextCache =
            new ConcurrentDictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, double> _relicTextCache =
            new ConcurrentDictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        // Rich-text stripping patterns: BBCode tags [gold]...[/gold] and template vars {Var}
        private static readonly Regex RxBbCodeTags = new Regex(@"\[/?[A-Za-z0-9_=#:\-]+\]", RegexOptions.Compiled);
        private static readonly Regex RxTemplateVars = new Regex(@"\{[A-Za-z0-9_:(),.\-\s]+\}", RegexOptions.Compiled);
        private static readonly Regex RxMultiSpace = new Regex(@"\s+", RegexOptions.Compiled);

        // Positive bilingual feature matchers
        private static readonly Regex RxEnergy = new Regex(
            @"(能量|回费|获得\s*\d*\s*点?\s*费|\+\s*\d+\s*点?\s*费|gain\s*(\+?\d+\s*)?energy|\+\s*\d+\s*energy|\benergy\b)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxDraw = new Regex(
            @"(抽\s*\d*\s*张牌|摸\s*\d*\s*张?牌|抽一张牌|draw\s+(\d+|a|one|two|three|four)\s+cards?)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxCoreScalingPower = new Regex(
            @"(力量|敏捷|集中|\bstrength\b|\bdexterity\b|\bfocus\b)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxAoe = new Regex(
            @"(所有敌人|全体敌人|全体|\ball enemies\b)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxBlock = new Regex(
            @"(格挡|护甲|\bblock\b|\barmor\b)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxTeamDebuff = new Regex(
            @"(易伤|虚弱|中毒|\bvulnerable\b|\bweak\b|\bpoison\b)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxTempoAndFrequency = new Regex(
            @"(每回合|回合开始|保留|固有|0\s*费|耗能减少|at the start of each turn|each turn|\bretain\b|\binnate\b|costs?\s*0\b|0\s*cost)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxDamageHint = new Regex(
            @"(造成\s*\d*\s*点?\s*伤害|\bdeal\s+\d*\s*damage\b)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // Negative risk matchers
        private static readonly Regex RxCurseOrJunk = new Regex(
            @"(诅咒|加入.*诅咒|伤口|灼伤|add\b.*\b(curse|wound|burn)\b|\bcurse\b)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxSelfHpLoss = new Regex(
            @"(失去\s*\d*\s*点?\s*生命|lose\s+\d+\s+hp)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxSevereRestriction = new Regex(
            @"(无法获得格挡|不能获得格挡|无法抽牌|不能抽牌|能量上限减少|减少\s*\d*\s*点?\s*能量上限|cannot gain block|cannot draw|lose\s*\d*\s*max energy)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxMaxHpLossPenalty = new Regex(
            @"(最大生命(?:值)?(?:减少|降低|失去|下降)|减少\s*\d*\s*点?\s*最大生命|失去\s*\d*\s*点?\s*最大生命|lose\s+\d*\s*max\s*hp|max\s*hp\s*(reduced|decreased|-\s*\d+)|reduce\s+max\s*hp)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxPerTurnHpDrainPenalty = new Regex(
            @"(每回合(?:开始|结束)?[^。.;；\n]{0,12}(?:失去|扣除|扣|流失)\s*\d*\s*点?\s*生命|每回合扣血|每回合流失|持续流血|流血不止|lose\s+\d*\s*hp\s+(at\s+the\s+(start|end)\s+of\s+)?each\s+turn|each\s+turn[^.;\n]{0,20}lose\s+\d*\s*hp|hp\s+drain\s+each\s+turn)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxUnremovableDebuffPenalty = new Regex(
            @"(不可移除|无法移除|无法净化|永久(?:负面|减益|诅咒|虚弱|易伤|脆弱|中毒)|无法被(?:移除|净化)|cannot\s+be\s+removed|unremovable\s+(debuff|curse|status)|permanent\s+(debuff|curse|weak|vulnerable|frail))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxSafeExitOrDeclineText = new Regex(
            @"(离开|拒绝|无视|放弃|跳过|继续前进|直接离开|离去|不拿|转身离开|算了|\b(leave|exit|proceed|decline|refuse|ignore|walk\s+away|move\s+on|skip|pass|nothing)\b)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RxFirstNumber = new Regex(@"\d+", RegexOptions.Compiled);

        public static bool IsThirdPartyModEntity(AbstractModel model)
        {
            return model != null && model.GetType().Assembly != typeof(CardModel).Assembly;
        }

        public static string StripRichTextTags(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = RxBbCodeTags.Replace(raw, " ");
            s = RxTemplateVars.Replace(s, " ");
            s = s.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            s = RxMultiSpace.Replace(s, " ").Trim();
            return s;
        }

        public static bool TryExtractLocalizedText(object model, out string displayName, out string plainDescription)
        {
            displayName = "";
            plainDescription = "";
            if (model == null) return false;

            try
            {
                Type t = model.GetType();
                BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                string rawTitle = ReadTextMember(t, model, "DynamicTitle", flags);
                if (string.IsNullOrEmpty(rawTitle))
                {
                    rawTitle = ReadTextMember(t, model, "Title", flags);
                }

                string rawDesc = ReadTextMember(t, model, "DynamicDescription", flags);
                if (string.IsNullOrEmpty(rawDesc))
                {
                    rawDesc = ReadTextMember(t, model, "Description", flags);
                }

                displayName = StripRichTextTags(rawTitle);
                plainDescription = StripRichTextTags(rawDesc);

                if (string.IsNullOrEmpty(displayName))
                {
                    AbstractModel am = model as AbstractModel;
                    if (am != null && am.Id != null)
                    {
                        displayName = am.Id.Entry ?? "";
                    }
                }
                return !string.IsNullOrEmpty(displayName) || !string.IsNullOrEmpty(plainDescription);
            }
            catch
            {
                return false;
            }
        }

        private static readonly ConcurrentDictionary<Type, MethodInfo> _rawTextMethodCache =
            new ConcurrentDictionary<Type, MethodInfo>();

        private static string ReadTextMember(Type t, object instance, string propName, BindingFlags flags)
        {
            try
            {
                PropertyInfo pi = null;
                Type cur = t;
                while (cur != null && pi == null)
                {
                    pi = cur.GetProperty(propName, flags | BindingFlags.DeclaredOnly);
                    cur = cur.BaseType;
                }
                if (pi == null) return "";
                object val = pi.GetValue(instance, null);
                if (val == null) return "";
                string str = val as string;
                if (str != null) return str;

                // Directive v1.2.1-Perf-1 (Task 2): ALWAYS prefer GetRawText() and NEVER call GetFormattedText()
                // to prevent SmartFormat from throwing 40-line exceptions into godot.log on unbound DynamicVars.
                Type vt = val.GetType();
                MethodInfo mRaw;
                if (!_rawTextMethodCache.TryGetValue(vt, out mRaw))
                {
                    mRaw = vt.GetMethod("GetRawText", Type.EmptyTypes);
                    _rawTextMethodCache[vt] = mRaw;
                }
                if (mRaw != null)
                {
                    try
                    {
                        string raw = mRaw.Invoke(val, null) as string;
                        if (!string.IsNullOrEmpty(raw)) return raw;
                    }
                    catch { }
                }
                return val.ToString() ?? "";
            }
            catch
            {
                return "";
            }
        }

        public static double ScoreCardText(string title, string plainDesc, int energyCost)
        {
            string combined = string.Concat(title ?? "", " ", plainDesc ?? "").Trim();
            if (combined.Length == 0)
            {
                return Clamp(energyCost == 0 ? 4.0 : 0.0, CardMinScore, CardMaxScore);
            }

            double score = EvaluateCommonSemanticScore(combined, false);

            // Cost ergonomics for cards
            if (energyCost == 0)
            {
                score += 3.5;
            }
            else if (energyCost >= 3)
            {
                score -= 3.5;
            }
            else if (energyCost == 2 && score < 10.0)
            {
                score -= 1.5;
            }

            return Clamp(score, CardMinScore, CardMaxScore);
        }

        public static double ScoreRelicOrRuneText(string title, string plainDesc)
        {
            string combined = string.Concat(title ?? "", " ", plainDesc ?? "").Trim();
            if (combined.Length == 0) return 0.0;

            double score = EvaluateCommonSemanticScore(combined, true);
            return Clamp(score, RelicMinScore, RelicMaxScore);
        }

        public static double GetOrComputeCardScore(CardModel card)
        {
            if (!IsThirdPartyModEntity(card)) return 0.0;
            string key = BuildEntityCacheKey("card", card);
            double cached;
            if (_cardTextCache.TryGetValue(key, out cached)) return cached;

            double computed = 0.0;
            try
            {
                string title;
                string desc;
                TryExtractLocalizedText(card, out title, out desc);

                int cost = 1;
                try
                {
                    if (card.EnergyCost != null)
                    {
                        cost = card.EnergyCost.GetAmountToSpend();
                    }
                }
                catch { cost = 1; }

                computed = ScoreCardText(title, desc, cost);

                // Safely supplement numeric hint from card.DynamicVars without triggering SmartFormat.
                try
                {
                    if (card.DynamicVars != null)
                    {
                        if (card.DynamicVars.ContainsKey("Damage")) computed += Math.Min(4.0, (double)card.DynamicVars.Damage.BaseValue * 0.2);
                        if (card.DynamicVars.ContainsKey("Block")) computed += Math.Min(4.0, (double)card.DynamicVars.Block.BaseValue * 0.2);
                        computed = Clamp(computed, CardMinScore, CardMaxScore);
                    }
                }
                catch { }
            }
            catch
            {
                computed = 0.0;
            }
            _cardTextCache[key] = computed;
            return computed;
        }

        public static double GetOrComputeRelicOrRuneScore(AbstractModel relicOrRune)
        {
            if (!IsThirdPartyModEntity(relicOrRune)) return 0.0;
            string key = BuildEntityCacheKey("relic", relicOrRune);
            double cached;
            if (_relicTextCache.TryGetValue(key, out cached)) return cached;

            string title;
            string desc;
            TryExtractLocalizedText(relicOrRune, out title, out desc);

            double computed = ScoreRelicOrRuneText(title, desc);
            _relicTextCache[key] = computed;
            return computed;
        }

        public static int CachedCardCountForTests
        {
            get { return _cardTextCache.Count; }
        }

        public static int CachedRelicCountForTests
        {
            get { return _relicTextCache.Count; }
        }

        public static void ClearCachesForTests()
        {
            _cardTextCache.Clear();
            _relicTextCache.Clear();
        }

        private static string BuildEntityCacheKey(string prefix, AbstractModel model)
        {
            string id = (model != null && model.Id != null) ? (model.Id.ToString() ?? "") : "";
            CardModel cm = model as CardModel;
            if (cm != null)
            {
                return string.Concat(prefix, ":", id, cm.IsUpgraded ? "+1" : "+0");
            }
            return string.Concat(prefix, ":", id);
        }

        private static double EvaluateCommonSemanticScore(string text, bool isRelicOrRune)
        {
            double pos = 0.0;
            double neg = 0.0;

            // Positive capped contributions
            Match mEnergy = RxEnergy.Match(text);
            if (mEnergy.Success)
            {
                int mag = ExtractBoundedMagnitude(mEnergy.Value, 1, 3);
                pos += Clamp((isRelicOrRune ? 14.0 : 11.0) + (mag - 1) * 3.5, 0.0, 20.0);
            }

            Match mDraw = RxDraw.Match(text);
            if (mDraw.Success)
            {
                int mag = ExtractBoundedMagnitude(mDraw.Value, 1, 4);
                pos += Clamp(9.5 + (mag - 1) * 2.5, 0.0, 17.0);
            }

            Match mPower = RxCoreScalingPower.Match(text);
            if (mPower.Success)
            {
                int mag = ExtractBoundedMagnitude(text, mPower.Index, 1, 4);
                pos += Clamp(9.5 + (mag - 1) * 2.5, 0.0, 16.0);
            }

            if (RxAoe.IsMatch(text))
            {
                pos += 7.5;
            }

            Match mBlk = RxBlock.Match(text);
            if (mBlk.Success && !RxSevereRestriction.IsMatch(text))
            {
                int mag = ExtractBoundedMagnitude(text, mBlk.Index, 4, 20);
                pos += Clamp(5.0 + Math.Max(0, mag - 5) * 0.25, 0.0, 9.0);
            }

            if (RxTeamDebuff.IsMatch(text))
            {
                pos += 6.5;
            }

            if (RxTempoAndFrequency.IsMatch(text))
            {
                pos += isRelicOrRune ? 9.5 : 7.5;
            }

            if (RxDamageHint.IsMatch(text))
            {
                pos += 4.5;
            }

            // Cap cumulative raw positive features cleanly
            pos = Math.Min(pos, isRelicOrRune ? 55.0 : 45.0);

            // Negative risk deductions
            if (RxCurseOrJunk.IsMatch(text))
            {
                neg += 14.0;
            }
            if (RxSelfHpLoss.IsMatch(text))
            {
                neg += 10.0;
            }
            if (RxSevereRestriction.IsMatch(text))
            {
                neg += 17.0;
            }
            if (RxMaxHpLossPenalty.IsMatch(text))
            {
                neg += 14.0;
            }
            if (RxPerTurnHpDrainPenalty.IsMatch(text))
            {
                neg += 16.0;
            }
            if (RxUnremovableDebuffPenalty.IsMatch(text))
            {
                neg += 18.0;
            }

            return pos - neg;
        }

        public static double EvaluateThirdPartyPenaltyScore(string title, string plainDesc, out string matchedReasons)
        {
            matchedReasons = "";
            string cleanTitle = StripRichTextTags(title);
            string cleanDesc = StripRichTextTags(plainDesc);
            string combined = string.Concat(cleanTitle, " ", cleanDesc).Trim();
            if (combined.Length == 0) return 0.0;

            double penalty = 0.0;
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            if (RxCurseOrJunk.IsMatch(combined))
            {
                penalty += 14.0;
                sb.Append("curse");
            }
            if (RxSelfHpLoss.IsMatch(combined))
            {
                penalty += 10.0;
                if (sb.Length > 0) sb.Append(",");
                sb.Append("hp_loss");
            }
            if (RxSevereRestriction.IsMatch(combined))
            {
                penalty += 17.0;
                if (sb.Length > 0) sb.Append(",");
                sb.Append("restriction");
            }
            if (RxMaxHpLossPenalty.IsMatch(combined))
            {
                penalty += 14.0;
                if (sb.Length > 0) sb.Append(",");
                sb.Append("max_hp_loss");
            }
            if (RxPerTurnHpDrainPenalty.IsMatch(combined))
            {
                penalty += 16.0;
                if (sb.Length > 0) sb.Append(",");
                sb.Append("per_turn_drain");
            }
            if (RxUnremovableDebuffPenalty.IsMatch(combined))
            {
                penalty += 18.0;
                if (sb.Length > 0) sb.Append(",");
                sb.Append("unremovable_debuff");
            }
            matchedReasons = sb.ToString();
            return Clamp(-penalty, -45.0, 0.0);
        }

        public static bool IsSafeExitOrDeclineOption(string optionKey, string title, string plainDesc, bool isProceed)
        {
            string dummy;
            if (EvaluateThirdPartyPenaltyScore(title, plainDesc, out dummy) < 0.0)
            {
                return false;
            }
            if (isProceed) return true;
            string k = (optionKey ?? "").Trim().ToUpperInvariant();
            int dot = k.LastIndexOf('.');
            if (dot >= 0 && dot < k.Length - 1) k = k.Substring(dot + 1);
            if (k == "LEAVE" || k == "EXIT" || k == "PROCEED" || k == "ABSTAIN" || k == "DEPART"
                || k == "DECLINE" || k == "REFUSE" || k == "IGNORE" || k == "SKIP" || k == "PASS"
                || k == "WALK_AWAY" || k == "BACK")
            {
                return true;
            }
            string combined = string.Concat(StripRichTextTags(title), " ", StripRichTextTags(plainDesc)).Trim();
            if (combined.Length > 0 && RxSafeExitOrDeclineText.IsMatch(combined))
            {
                return true;
            }
            return false;
        }

        private static int ExtractBoundedMagnitude(string snippet, int defaultVal, int maxVal)
        {
            if (string.IsNullOrEmpty(snippet)) return defaultVal;
            Match m = RxFirstNumber.Match(snippet);
            int val;
            if (m.Success && int.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
            {
                if (val < 1) val = 1;
                if (val > maxVal) val = maxVal;
                return val;
            }
            return defaultVal;
        }

        private static int ExtractBoundedMagnitude(string fullText, int anchorIdx, int defaultVal, int maxVal)
        {
            if (string.IsNullOrEmpty(fullText)) return defaultVal;
            int start = Math.Max(0, anchorIdx - 10);
            int len = Math.Min(fullText.Length - start, 24);
            if (len <= 0) return defaultVal;
            return ExtractBoundedMagnitude(fullText.Substring(start, len), defaultVal, maxVal);
        }

        private static double Clamp(double v, double lo, double hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }
    }
}
