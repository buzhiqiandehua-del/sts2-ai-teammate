using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.195: Zero-dependency DeepSets entity-set residual evaluator for dual-player
    /// card drafting: V(self_deck, ally_deck, team_relics, context) -> [-1, 1], plus
    /// O(1)-incremental marginal synergy dV(c) = V(self U {c}) - V(self) clamped to [-18, +18].
    /// Hot path uses [ThreadStatic] scratch buffers (zero heap allocations per candidate).
    /// </summary>
    public static class DeckDeepSetsEvaluator5_195
    {
        public const int Version = 2;
        public const int LegacyVersion1 = 1;
        public const int CardDim = 18;
        public const int CardHidden = 24;
        public const int RelicDim = 12;
        public const int RelicHidden = 16;
        public const int CtxDim = 11;
        public const int LegacyCtxDim = 10;
        public const int RhoInDim = CardHidden * 4 + RelicHidden * 2 + CtxDim; // 96 + 32 + 11 = 139
        public const int LegacyRhoInDim = CardHidden * 4 + RelicHidden * 2 + LegacyCtxDim; // 138
        public const int RhoH1 = 64;
        public const int RhoH2 = 32;
        public const double ResidualCap = 18.0;
        public const double NeutralCardResidualCap = 35.0;
        public const double RelicResidualCap = 35.0;
        public const double NeutralDraftAlpha = 42.0;

        static float[] _wCard, _bCard;
        static float[] _wRelic, _bRelic;
        static float[] _wRho1, _bRho1;
        static float[] _wRho2, _bRho2;
        static float[] _wRho3, _bRho3;
        static int _loadedVersion = Version;
        static double _alpha = 25.0, _scale = 1.0;
        static bool _loaded, _warned;
        static string _loadedPath = "";
        static long _lastProbeTick;
        static long _lastWriteUtc;
        static readonly object _loadLock = new object();

        public static double LastDelta = 0.0;
        public static double LastDsDelta = 0.0;
        public static double LastRelicDelta = 0.0;

        /// <summary>Returns true when AITEAMMATE_DRAFT_MODE is explicitly set to "legacy" (default is "neural").</summary>
        public static bool IsLegacyDraftMode()
        {
            try
            {
                string mode = Environment.GetEnvironmentVariable("AITEAMMATE_DRAFT_MODE");
                return string.Equals(mode, "legacy", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// #5.245 Task 1: Mean-centers raw neural residuals across a candidate screen.
        /// When includeSkipBaseline is true (card rewards, shops), includes 0.0 for the Skip option in the denominator.
        /// </summary>
        public static double[] CenterNeuralResiduals(double[] rawNnScores, bool includeSkipBaseline)
        {
            if (rawNnScores == null || rawNnScores.Length == 0) return new double[0];
            int n = rawNnScores.Length;
            double sum = 0.0;
            for (int i = 0; i < n; i++) sum += rawNnScores[i];
            double mean = sum / (double)(n + (includeSkipBaseline ? 1 : 0));
            double[] centered = new double[n];
            for (int i = 0; i < n; i++) centered[i] = rawNnScores[i] - mean;
            return centered;
        }

        [ThreadStatic] static float[] _cardIn;
        [ThreadStatic] static float[] _cardH;
        [ThreadStatic] static float[] _relicIn;
        [ThreadStatic] static float[] _relicH;
        [ThreadStatic] static float[] _selfSum;
        [ThreadStatic] static float[] _selfMean;
        [ThreadStatic] static float[] _selfMax;
        [ThreadStatic] static float[] _selfMeanNew;
        [ThreadStatic] static float[] _selfMaxNew;
        [ThreadStatic] static float[] _allySum;
        [ThreadStatic] static float[] _allyMean;
        [ThreadStatic] static float[] _allyMax;
        [ThreadStatic] static float[] _relicSum;
        [ThreadStatic] static float[] _relicMean;
        [ThreadStatic] static float[] _relicMax;
        [ThreadStatic] static float[] _relicMeanNew;
        [ThreadStatic] static float[] _relicMaxNew;
        [ThreadStatic] static float[] _ctxBuf;
        [ThreadStatic] static float[] _rhoIn;
        [ThreadStatic] static float[] _rhoH1;
        [ThreadStatic] static float[] _rhoH2;

        static void EnsureBuffers()
        {
            if (_cardIn == null) _cardIn = new float[CardDim];
            if (_cardH == null) _cardH = new float[CardHidden];
            if (_relicIn == null) _relicIn = new float[RelicDim];
            if (_relicH == null) _relicH = new float[RelicHidden];
            if (_selfSum == null) _selfSum = new float[CardHidden];
            if (_selfMean == null) _selfMean = new float[CardHidden];
            if (_selfMax == null) _selfMax = new float[CardHidden];
            if (_selfMeanNew == null) _selfMeanNew = new float[CardHidden];
            if (_selfMaxNew == null) _selfMaxNew = new float[CardHidden];
            if (_allySum == null) _allySum = new float[CardHidden];
            if (_allyMean == null) _allyMean = new float[CardHidden];
            if (_allyMax == null) _allyMax = new float[CardHidden];
            if (_relicSum == null) _relicSum = new float[RelicHidden];
            if (_relicMean == null) _relicMean = new float[RelicHidden];
            if (_relicMax == null) _relicMax = new float[RelicHidden];
            if (_relicMeanNew == null) _relicMeanNew = new float[RelicHidden];
            if (_relicMaxNew == null) _relicMaxNew = new float[RelicHidden];
            if (_ctxBuf == null) _ctxBuf = new float[CtxDim];
            if (_rhoIn == null) _rhoIn = new float[RhoInDim];
            if (_rhoH1 == null) _rhoH1 = new float[RhoH1];
            if (_rhoH2 == null) _rhoH2 = new float[RhoH2];
        }

        public static bool IsLoaded { get { return _loaded; } }
        public static string LoadedPath { get { return _loadedPath; } }
        public static double Alpha { get { return _alpha; } }
        public static double Scale { get { return _scale; } }

        internal static void EncodeCardRaw(float[] x18, float[] h24) { EncodeCard(x18, h24); }
        internal static void EncodeRelicRaw(float[] x12, float[] h16) { EncodeRelic(x12, h16); }
        internal static bool ForwardFromPooledRaw(
            float[] selfMean, float[] selfMax,
            float[] allyMean, float[] allyMax,
            float[] relicMean, float[] relicMax,
            float[] ctx10, out double value)
        {
            EnsureBuffers();
            return ForwardFromPooled(selfMean, selfMax, allyMean, allyMax, relicMean, relicMax, ctx10, out value);
        }
        internal static void PoolCardSetRaw(float[][] cards, int count, float[] sumOut, float[] meanOut, float[] maxOut)
        {
            EnsureBuffers();
            PoolCardSet(cards, count, sumOut, meanOut, maxOut);
        }
        internal static void PoolRelicSetRaw(float[][] relics, int count, float[] sumOut, float[] meanOut, float[] maxOut)
        {
            EnsureBuffers();
            PoolRelicSet(relics, count, sumOut, meanOut, maxOut);
        }

        public static string DefaultPath()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable("AITEAMMATE_DEEPSETS_WEIGHTS");
                if (!string.IsNullOrEmpty(env)) return env;
            }
            catch { }
            try
            {
                string dllDir = Path.GetDirectoryName(typeof(DeckDeepSetsEvaluator5_195).Assembly.Location);
                if (!string.IsNullOrEmpty(dllDir))
                {
                    string p = Path.Combine(dllDir, "deepsets_draft_weights.json");
                    if (File.Exists(p)) return p;
                }
            }
            catch { }
            string baseDir = AppContext.BaseDirectory ?? "";
            string[] candidates = new string[]
            {
                Path.Combine(baseDir, "mods", "AiTeammate", "deepsets_draft_weights.json"),
                Path.Combine(baseDir, "deepsets_draft_weights.json")
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i])) return candidates[i];
            }
            try
            {
                string dllDir2 = Path.GetDirectoryName(typeof(DeckDeepSetsEvaluator5_195).Assembly.Location);
                if (!string.IsNullOrEmpty(dllDir2)) return Path.Combine(dllDir2, "deepsets_draft_weights.json");
            }
            catch { }
            return candidates[0];
        }

        public static void MaybeReload()
        {
            long now = DateTime.UtcNow.Ticks;
            if (now - _lastProbeTick < TimeSpan.TicksPerSecond * 2) return;
            _lastProbeTick = now;
            string p = string.IsNullOrEmpty(_loadedPath) ? DefaultPath() : _loadedPath;
            if (string.IsNullOrEmpty(p) || !File.Exists(p)) return;
            try
            {
                long wt = File.GetLastWriteTimeUtc(p).Ticks;
                if (!_loaded || wt != _lastWriteUtc) LoadFromPath(p, false);
            }
            catch { }
        }

        public static bool Reload() { return LoadFromPath(DefaultPath(), true); }

        public static int LoadedVersion { get { return _loadedVersion; } }

        public static bool LoadFromJsonStringForTest(string json)
        {
            lock (_loadLock)
            {
                return LoadFromJsonInternal(json, "<test>", 0L);
            }
        }

        static bool LoadFromJsonInternal(string json, string sourceName, long wt)
        {
            if (string.IsNullOrEmpty(json)) { Warn("empty-json"); return false; }
            int ver = (int)ReadDouble(json, "deepsets_version", LegacyVersion1);
            if (ver != Version && ver != LegacyVersion1)
            {
                Warn("version-mismatch:" + ver);
                return false;
            }

            float[] wc = ReadArray(json, "w_card", CardHidden * CardDim);
            float[] bc = ReadArray(json, "b_card", CardHidden);
            float[] wr = ReadArray(json, "w_relic", RelicHidden * RelicDim);
            float[] br = ReadArray(json, "b_relic", RelicHidden);
            float[] wr1 = null;
            if (ver >= Version)
            {
                wr1 = ReadArray(json, "w_rho1", RhoH1 * RhoInDim);
            }
            else
            {
                float[] wr1Old = ReadArray(json, "w_rho1", RhoH1 * LegacyRhoInDim);
                if (wr1Old != null)
                {
                    wr1 = new float[RhoH1 * RhoInDim];
                    for (int o = 0; o < RhoH1; o++)
                    {
                        int srcOff = o * LegacyRhoInDim;
                        int dstOff = o * RhoInDim;
                        for (int i = 0; i < LegacyRhoInDim; i++) wr1[dstOff + i] = wr1Old[srcOff + i];
                        wr1[dstOff + LegacyRhoInDim] = 0f;
                    }
                }
            }
            float[] br1 = ReadArray(json, "b_rho1", RhoH1);
            float[] wr2 = ReadArray(json, "w_rho2", RhoH2 * RhoH1);
            float[] br2 = ReadArray(json, "b_rho2", RhoH2);
            float[] wr3 = ReadArray(json, "w_rho3", RhoH2);
            float[] br3 = ReadArray(json, "b_rho3", 1);

            if (wc == null || bc == null || wr == null || br == null
                || wr1 == null || br1 == null || wr2 == null || br2 == null || wr3 == null || br3 == null)
            {
                Warn("weights-shape-mismatch:" + sourceName);
                return false;
            }
            _wCard = wc; _bCard = bc;
            _wRelic = wr; _bRelic = br;
            _wRho1 = wr1; _bRho1 = br1;
            _wRho2 = wr2; _bRho2 = br2;
            _wRho3 = wr3; _bRho3 = br3;
            _loadedVersion = ver;
            _alpha = ReadDouble(json, "alpha", 25.0);
            _scale = ReadDouble(json, "scale", 1.0);
            _loadedPath = sourceName;
            _lastWriteUtc = wt;
            _loaded = true;
            _warned = false;
            BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture,
                "[AiTeammate][DeepSets] loaded {0} v{1} alpha={2:F1}", sourceName, ver, _alpha));
            return true;
        }

        public static bool LoadFromPath(string path, bool force)
        {
            lock (_loadLock)
            {
                try
                {
                    if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    {
                        if (force) Warn("weights-missing:" + (path ?? ""));
                        return false;
                    }
                    long wt = File.GetLastWriteTimeUtc(path).Ticks;
                    if (!force && _loaded && wt == _lastWriteUtc && _loadedPath == path) return true;

                    string json = File.ReadAllText(path, System.Text.Encoding.UTF8);
                    return LoadFromJsonInternal(json, path, wt);
                }
                catch (Exception ex)
                {
                    Warn("load-failed:" + ex.Message);
                    return false;
                }
            }
        }

        static void Warn(string msg)
        {
            if (_warned) return;
            _warned = true;
            BattleTraceRecorder.SafePrint("[AiTeammate][DeepSets] fail-open (" + msg + ")");
        }

        static double ReadDouble(string json, string key, double fallback)
        {
            string tag = "\"" + key + "\":";
            int idx = json.IndexOf(tag, StringComparison.Ordinal);
            if (idx < 0) return fallback;
            int s = idx + tag.Length;
            while (s < json.Length && char.IsWhiteSpace(json[s])) s++;
            int e = s;
            while (e < json.Length && "0123456789.-+eE".IndexOf(json[e]) >= 0) e++;
            double v;
            return double.TryParse(json.Substring(s, e - s), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && !double.IsNaN(v) && !double.IsInfinity(v)
                ? v : fallback;
        }

        static float[] ReadArray(string json, string key, int expectedLen)
        {
            string tag = "\"" + key + "\":[";
            int idx = json.IndexOf(tag, StringComparison.Ordinal);
            if (idx < 0) return null;
            int s = idx + tag.Length;
            int e = json.IndexOf(']', s);
            if (e < 0) return null;
            string[] parts = json.Substring(s, e - s).Split(',');
            if (parts.Length != expectedLen) return null;
            float[] arr = new float[expectedLen];
            for (int i = 0; i < expectedLen; i++)
            {
                float v;
                if (!float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) || float.IsNaN(v) || float.IsInfinity(v))
                    return null;
                arr[i] = v;
            }
            return arr;
        }

        public static uint StableHash(string s)
        {
            uint h = 2166136261u;
            if (string.IsNullOrEmpty(s)) return h;
            for (int i = 0; i < s.Length; i++)
            {
                h ^= (uint)s[i];
                h *= 16777619u;
            }
            return h;
        }

        static string NormalizeToken(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string u = raw.Trim().ToUpperInvariant();
            if (u.StartsWith("CARD.", StringComparison.Ordinal)) u = u.Substring(5);
            else if (u.StartsWith("RELIC.", StringComparison.Ordinal)) u = u.Substring(6);
            int plus = u.IndexOf('+');
            if (plus >= 0) u = u.Substring(0, plus);
            return u;
        }

        // ------------------------------------------------------------------------------------
        // 18-dim Card Entity Feature Extraction (ID-string path shared identically with Python)
        // ------------------------------------------------------------------------------------
        public static void ExtractCardFeaturesFromId(string formattedCardId, double cardEmaPrior, float[] dst)
        {
            if (dst == null || dst.Length < CardDim) return;
            for (int i = 0; i < CardDim; i++) dst[i] = 0f;
            if (string.IsNullOrEmpty(formattedCardId)) return;

            bool upg = formattedCardId.IndexOf("+1", StringComparison.Ordinal) >= 0;
            string u = NormalizeToken(formattedCardId);
            if (string.IsNullOrEmpty(u)) return;

            bool isStrike = u == "STRIKE" || u.StartsWith("STRIKE_", StringComparison.Ordinal);
            bool isDefend = u == "DEFEND" || u.StartsWith("DEFEND_", StringComparison.Ordinal);
            bool isStatusCurse = u.Contains("WOUND") || u.Contains("DAZED") || u.Contains("BURN") || u.Contains("SLIME")
                || u.Contains("VOID") || u.Contains("CURSE") || u.Contains("INJURY") || u.Contains("CLUMSY")
                || u.Contains("REGRET") || u.Contains("DECAY") || u.Contains("DOUBT") || u.Contains("PAIN")
                || u.Contains("WRITHE") || u.Contains("PARASITE") || u.Contains("SHAME") || u.Contains("ASCENDERS_BANE")
                || u.Contains("NECRONOMICURSE") || u.Contains("SMOG");

            bool isPower = !isStatusCurse && (u.Contains("FORM") || u.Contains("INFLAME") || u.Contains("BARRICADE")
                || u.Contains("DEMON") || u.Contains("FEEL_NO_PAIN") || u.Contains("DARK_EMBRACE") || u.Contains("CORRUPTION")
                || u.Contains("RUPTURE") || u.Contains("METALLICIZE") || u.Contains("JUGGERNAUT") || u.Contains("FOOTWORK")
                || u.Contains("ACCURACY") || u.Contains("AFTERIMAGE") || u.Contains("ENVENOM") || u.Contains("NOXIOUS")
                || u.Contains("THOUSAND_CUTS") || u.Contains("DEFRAGMENT") || u.Contains("LOOP") || u.Contains("BIASED")
                || u.Contains("CREATIVE_AI") || u.Contains("ECHO_FORM") || u.Contains("ELECTRODYNAMICS") || u.Contains("CAPACITOR")
                || u.Contains("ORBIT") || u.Contains("SEEKING_EDGE") || u.Contains("PHANTOM_BLADES") || u.Contains("TOOLS")
                || u.Contains("POWER") || u.Contains("ACCELERANT") || u.Contains("CALCIFY")
                || u == "COVERING_FIRE" || u == "SONG_PATH" || u == "VIOLENT_CHORD" || u == "LULLABY"
                || u == "SERRATED_ARROWS" || u == "EXPLOSIVE_ARROWS" || u == "YAH");

            bool isSkill = !isStatusCurse && !isPower && (isDefend || u.Contains("BLOCK") || u.Contains("GUARD")
                || u.Contains("SHIELD") || u.Contains("DEFENSE") || u.Contains("SHRUG") || u.Contains("BACKFLIP")
                || u.Contains("BLUR") || u.Contains("DODGE") || u.Contains("SURVIVOR") || u.Contains("ACROBATICS")
                || u.Contains("PREPARED") || u.Contains("CALCULATED") || u.Contains("CATALYST") || u.Contains("DEADLY_POISON")
                || u.Contains("BLADE_DANCE") || u.Contains("CLOAK") || u.Contains("BURST") || u.Contains("ADRENALINE")
                || u.Contains("OFFERING") || u.Contains("BATTLE_TRANCE") || u.Contains("GLACIER") || u.Contains("COOLHEADED")
                || u.Contains("CHARGE_BATTERY") || u.Contains("HOLOGRAM") || u.Contains("SEEK") || u.Contains("TURBO")
                || u.Contains("GATHER_LIGHT") || u.Contains("VENERATE") || u.Contains("SUMMON") || u.Contains("BODYGUARD")
                || u.Contains("FLAME_BARRIER") || u.Contains("ENTRENCH") || u.Contains("IMPERVIOUS") || u.Contains("FLEX")
                || u.Contains("SPOT_WEAKNESS") || u.Contains("ARMAMENTS") || u.Contains("TRUE_GRIT") || u.Contains("BURNING_PACT")
                || u.Contains("SECOND_WIND") || u.Contains("SHOCKWAVE") || u.Contains("TERROR") || u.Contains("PIERCING_WAIL")
                || u.Contains("LEG_SWEEP") || u.Contains("MALAISE") || u.Contains("DEFLECT") || u.Contains("REFLEX")
                || u.Contains("TACTICIAN") || u.Contains("CONCENTRATE") || u.Contains("OUTMANEUVER") || u.Contains("SKIP")
                || u == "KI_REST" || u == "RUMMAGE" || u == "TAKE_AIM");

            bool isAttack = !isStatusCurse && !isPower && !isSkill;

            float cost = 1f;
            if (u.Contains("WHIRLWIND") || u.Contains("SKEWER") || u.Contains("TEMPEST") || u.Contains("MALAISE")
                || u.Contains("MULTI_CAST") || u.Contains("REINFORCED_BODY")) cost = 2f;
            else if (u.Contains("BLUDGEON") || u.Contains("METEOR") || u.Contains("DEMON_FORM") || u.Contains("ECHO_FORM")
                || u.Contains("BARRICADE") || u.Contains("CORRUPTION") || u.Contains("WRAITH_FORM") || u.Contains("VOID_FORM")
                || u.Contains("SOVEREIGN_BLADE")) cost = 3f;
            else if (u.Contains("BASH") || u.Contains("UPPERCUT") || u.Contains("CARNAGE") || u.Contains("IMMOLATE")
                || u.Contains("FIEND_FIRE") || u.Contains("BLUDGEON") || u.Contains("CLOTHESLINE") || u.Contains("LEG_SWEEP")
                || u.Contains("PREDATOR") || u.Contains("DASH") || u.Contains("GLACIER") || u.Contains("DOOM_AND_GLOOM")
                || u.Contains("SUNDER") || u.Contains("FLAME_BARRIER") || u.Contains("IMPERVIOUS") || u.Contains("FALLING_STAR")) cost = 2f;
            else if (u.Contains("NEUTRALIZE") || u.Contains("FLEX") || u.Contains("ANGER") || u.Contains("CLASH")
                || u.Contains("BLOODLETTING") || u.Contains("WARCRY") || u.Contains("PREPARED") || u.Contains("DEFLECT")
                || u.Contains("SLICE") || u.Contains("BACKSTAB") || u.Contains("ENDLESS_AGONY") || u.Contains("ADRENALINE")
                || u.Contains("OFFERING") || u.Contains("GO_FOR_THE_EYES") || u.Contains("BEAM_CELL") || u.Contains("ZAP")
                || u.Contains("TURBO") || u.Contains("SEEK") || u.Contains("FINESSE") || u.Contains("FLASH_OF_STEEL")
                || u.Contains("MASTER_OF_STRATEGY") || u.Contains("SHIV") || u.Contains("ESCAPE_PLAN")) cost = 0f;

            float dmg = 0f;
            if (isAttack)
            {
                dmg = isStrike ? (upg ? 9f : 6f) : (cost >= 2f ? (upg ? 20f : 14f) : (upg ? 11f : 8f));
                if (u.Contains("BLUDGEON")) dmg = upg ? 42f : 32f;
                else if (u.Contains("CARNAGE") || u.Contains("IMMOLATE")) dmg = upg ? 28f : 20f;
                else if (u.Contains("SUNDER")) dmg = upg ? 32f : 24f;
            }
            float blk = 0f;
            if (isDefend) blk = upg ? 8f : 5f;
            else if (isSkill && (u.Contains("BLOCK") || u.Contains("SHRUG") || u.Contains("BACKFLIP") || u.Contains("SURVIVOR")
                || u.Contains("GLACIER") || u.Contains("FLAME_BARRIER") || u.Contains("IMPERVIOUS") || u.Contains("LEG_SWEEP")
                || u.Contains("DASH") || u.Contains("BODYGUARD") || u.Contains("BLUR") || u.Contains("DODGE")
                || u.Contains("DEFLECT") || u.Contains("ARMAMENTS") || u.Contains("TRUE_GRIT") || u.Contains("GATHER_LIGHT")))
            {
                blk = u.Contains("IMPERVIOUS") ? 30f : (cost >= 2f ? 12f : 8f);
                if (upg) blk += 3f;
            }

            bool isMulti = u.Contains("TWIN") || u.Contains("PUMMEL") || u.Contains("SWORD_BOOMERANG") || u.Contains("WHIRLWIND")
                || u.Contains("RIDDLE") || u.Contains("DAGGER_SPRAY") || u.Contains("BLADE_DANCE") || u.Contains("BARRAGE")
                || u.Contains("RIP_AND_TEAR") || u.Contains("FLURRY") || u.Contains("MULTI") || u.Contains("GLASS_KNIFE")
                || u.Contains("EVISCERATE") || u.Contains("SKEWER") || u.Contains("BANE");
            bool isAoe = u.Contains("CLEAVE") || u.Contains("WHIRLWIND") || u.Contains("IMMOLATE") || u.Contains("DAGGER_SPRAY")
                || u.Contains("ALL_OUT_ATTACK") || u.Contains("SWEEPING_BEAM") || u.Contains("DOOM_AND_GLOOM")
                || u.Contains("ELECTRODYNAMICS") || u.Contains("SHOCKWAVE") || u.Contains("PIERCING_WAIL") || u.Contains("CRIPPLING");
            float draw = 0f;
            if (u.Contains("ACROBATICS") || u.Contains("BACKFLIP") || u.Contains("SHRUG") || u.Contains("POMMEL")
                || u.Contains("COOLHEADED") || u.Contains("SKIM") || u.Contains("BATTLE_TRANCE") || u.Contains("OFFERING")
                || u.Contains("ADRENALINE") || u.Contains("MASTER_OF_STRATEGY") || u.Contains("PREDATOR")
                || u.Contains("EXPERTISE") || u.Contains("CALCULATED") || u.Contains("PREPARED") || u.Contains("FINESSE")
                || u.Contains("FLASH_OF_STEEL") || u.Contains("ESCAPE_PLAN") || u.Contains("BURNING_PACT"))
            {
                draw = (u.Contains("ACROBATICS") || u.Contains("SKIM") || u.Contains("BATTLE_TRANCE") || u.Contains("OFFERING")
                    || u.Contains("MASTER_OF_STRATEGY")) ? 3f : 1f;
            }
            bool energyGain = u.Contains("ADRENALINE") || u.Contains("OFFERING") || u.Contains("SEEING_RED")
                || u.Contains("BLOODLETTING") || u.Contains("TACTICIAN") || u.Contains("CONCENTRATE")
                || u.Contains("OUTMANEUVER") || u.Contains("TURBO") || u.Contains("AGGREGATE") || u.Contains("FUSION")
                || u.Contains("CHARGE_BATTERY") || u.Contains("ORBIT") || u.Contains("SUBROUTINE");
            bool debuff = u.Contains("BASH") || u.Contains("UPPERCUT") || u.Contains("SHOCKWAVE") || u.Contains("CLOTHESLINE")
                || u.Contains("NEUTRALIZE") || u.Contains("SUCKER") || u.Contains("LEG_SWEEP") || u.Contains("MALAISE")
                || u.Contains("TERROR") || u.Contains("POISON") || u.Contains("NOXIOUS") || u.Contains("CATALYST")
                || u.Contains("DOOM") || u.Contains("BEAM_CELL") || u.Contains("GO_FOR_THE_EYES") || u.Contains("TRIP")
                || u.Contains("BLIND") || u.Contains("BLIGHT");
            bool scaling = isPower || u.Contains("STRENGTH") || u.Contains("FLEX") || u.Contains("SPOT_WEAKNESS")
                || u.Contains("LIMIT_BREAK") || u.Contains("ORB") || u.Contains("FROST") || u.Contains("LIGHTNING")
                || u.Contains("DARK") || u.Contains("FOCUS") || u.Contains("DUALCAST") || u.Contains("ZAP")
                || u.Contains("STAR") || u.Contains("FORGE") || u.Contains("SOVEREIGN") || u.Contains("OSTY")
                || u.Contains("SHIV") || u.Contains("BLADE_DANCE") || u.Contains("DISCARD") || u.Contains("EXHAUST")
                || u.Contains("CATALYST") || u.Contains("DOOM") || u.Contains("SOUL")
                || u.Contains("AIM") || u.Contains("_SHOT") || u.StartsWith("WAH_") || u.StartsWith("KI_")
                || u.StartsWith("CHO_") || u == "RHYTHM_STRIKE" || u == "BOW_SMACK" || u == "ARROW_STAB";
            bool exhaust = u.Contains("OFFERING") || u.Contains("EXHUME") || u.Contains("FIEND_FIRE") || u.Contains("TRUE_GRIT")
                || u.Contains("BURNING_PACT") || u.Contains("SECOND_WIND") || u.Contains("IMPERVIOUS") || u.Contains("ADRENALINE")
                || u.Contains("CALCULATED") || u.Contains("MALAISE") || u.Contains("BACKSTAB") || u.Contains("SHIV")
                || u.Contains("SEEK") || u.Contains("BOOT_SEQUENCE") || u.Contains("CHILL") || u.Contains("VOID")
                || u.Contains("APPARITION") || u.Contains("MASTER_OF_STRATEGY");

            dst[0] = Clamp01(cost / 5f);
            dst[1] = isAttack ? 1f : 0f;
            dst[2] = isSkill ? 1f : 0f;
            dst[3] = isPower ? 1f : 0f;
            dst[4] = isStatusCurse ? 1f : 0f;
            dst[5] = upg ? 1f : 0f;
            dst[6] = isStrike ? 1f : 0f;
            dst[7] = isDefend ? 1f : 0f;
            dst[8] = Clamp01(dmg / 40f);
            dst[9] = Clamp01(blk / 40f);
            dst[10] = isMulti ? 1f : 0f;
            dst[11] = isAoe ? 1f : 0f;
            dst[12] = Clamp01(draw / 5f);
            dst[13] = energyGain ? 1f : 0f;
            dst[14] = debuff ? 1f : 0f;
            dst[15] = scaling ? 1f : 0f;
            dst[16] = exhaust ? 1f : 0f;
            dst[17] = (float)Math.Max(-1.0, Math.Min(1.0, cardEmaPrior / 10.0));
        }

        public static void ExtractCardFeatures(CardModel card, double cardEmaPrior, float[] dst)
        {
            if (dst == null || dst.Length < CardDim) return;
            string raw = "";
            if (card != null && card.Id != null)
            {
                raw = (card.Id.Entry ?? "") + (card.IsUpgraded ? "+1" : "+0");
            }
            ExtractCardFeaturesFromId(raw, cardEmaPrior, dst);
            if (card == null) return;
            try
            {
                dst[1] = card.Type == CardType.Attack ? 1f : 0f;
                dst[2] = card.Type == CardType.Skill ? 1f : 0f;
                dst[3] = card.Type == CardType.Power ? 1f : 0f;
                dst[4] = (card.Type == CardType.Status || card.Type == CardType.Curse) ? 1f : 0f;
                dst[5] = card.IsUpgraded ? 1f : 0f;
                if (card.EnergyCost != null)
                {
                    int c = Math.Max(0, card.EnergyCost.GetWithModifiers(CostModifiers.All));
                    dst[0] = Clamp01(c / 5f);
                }
                if (card.TargetType == TargetType.AllEnemies) dst[11] = 1f;
                if (card.DynamicVars != null)
                {
                    if (card.DynamicVars.ContainsKey("Damage"))
                    {
                        float dv = (float)card.DynamicVars["Damage"].BaseValue;
                        if (dv > 0f) dst[8] = Clamp01(dv / 40f);
                    }
                    if (card.DynamicVars.ContainsKey("Block"))
                    {
                        float bv = (float)card.DynamicVars["Block"].BaseValue;
                        if (bv > 0f) dst[9] = Clamp01(bv / 40f);
                    }
                    if (card.DynamicVars.ContainsKey("Cards"))
                    {
                        float dr = (float)card.DynamicVars["Cards"].BaseValue;
                        if (dr > 0f) dst[12] = Clamp01(dr / 5f);
                    }
                    if (card.DynamicVars.ContainsKey("Energy") && card.DynamicVars["Energy"].BaseValue > 0)
                        dst[13] = 1f;
                }
                if (Act1StrategyLive5_189.IsMultiHitAttackCard(card)) dst[10] = 1f;
            }
            catch { }
        }

        public static void ExtractRelicFeaturesFromId(string relicId, float[] dst)
        {
            if (dst == null || dst.Length < RelicDim) return;
            for (int i = 0; i < RelicDim; i++) dst[i] = 0f;
            string u = NormalizeToken(relicId);
            if (string.IsNullOrEmpty(u)) return;

            uint h = StableHash(u);
            int b0 = (int)(h % 4u);
            int b1 = (int)((h >> 2) % 4u);
            dst[b0] = 1f;
            if (b1 != b0) dst[b1] = 0.5f;

            if (u.Contains("LANTERN") || u.Contains("FLOWER") || u.Contains("SUNDIAL") || u.Contains("NUNCHAKU")
                || u.Contains("TEA_SET") || u.Contains("ENERGY") || u.Contains("SOZU") || u.Contains("ECTOPLASM")
                || u.Contains("CURSED_KEY") || u.Contains("COFFEE") || u.Contains("FUSION") || u.Contains("VELVET")
                || u.Contains("SLAVERS") || u.Contains("RUNIC_DOME") || u.Contains("PHILOSOPHER")
                || u.Contains("MUMMIFIED") || u.Contains("ART_OF_WAR") || u.Contains("ICE_CREAM")) dst[4] = 1f;
            if (u.Contains("BAG_OF_PREP") || u.Contains("CENTENNIAL") || u.Contains("GAMBLING") || u.Contains("INK_BOTTLE")
                || u.Contains("RING_OF") || u.Contains("SNECKO") || u.Contains("UNCEASING") || u.Contains("POCKETWATCH")
                || u.Contains("PYRAMID") || u.Contains("SCROLL") || u.Contains("DRAW")) dst[5] = 1f;
            if (u.Contains("SHURIKEN") || u.Contains("KUNAI") || u.Contains("GIRYA") || u.Contains("VAJRA")
                || u.Contains("SMOOTH_STONE") || u.Contains("SLING") || u.Contains("DU_VU") || u.Contains("MUTAGENIC")
                || u.Contains("RED_SKULL") || u.Contains("CLOCKWORK") || u.Contains("STRENGTH") || u.Contains("DEXTERITY")) dst[6] = 1f;
            if (u.Contains("ANCHOR") || u.Contains("HORN_CLEAT") || u.Contains("CAPTAINS_WHEEL") || u.Contains("FAN")
                || u.Contains("CALIPERS") || u.Contains("THREAD") || u.Contains("ORICHALCUM") || u.Contains("TORII")
                || u.Contains("TUNGSTEN") || u.Contains("BANDAGES") || u.Contains("ABACUS") || u.Contains("BLOCK")) dst[7] = 1f;
            if (u.Contains("BLOOD") || u.Contains("MEAT") || u.Contains("FEATHER") || u.Contains("PILLOW")
                || u.Contains("STRAWBERRY") || u.Contains("PEAR") || u.Contains("MANGO") || u.Contains("WAFFLE")
                || u.Contains("MEAL_TICKET") || u.Contains("ORNITHOPTER") || u.Contains("HEAL")) dst[8] = 1f;
            if (u.Contains("WHITE_BEAST") || u.Contains("POTION") || u.Contains("SACRED_BARK") || u.Contains("ORNITHOPTER")) dst[9] = 1f;
            if (u.Contains("CORE") || u.Contains("DATA_DISK") || u.Contains("CABLES") || u.Contains("EMOTION_CHIP")
                || u.Contains("INSERTER") || u.Contains("CAPACITOR") || u.Contains("VIRUS") || u.Contains("BATTERY")
                || u.Contains("ORB") || u.Contains("FOCUS")) dst[10] = 1f;
            if (u.Contains("STAR") || u.Contains("SOLAR") || u.Contains("REGENT") || u.Contains("OSTY")
                || u.Contains("SOUL") || u.Contains("DOOM") || u.Contains("NECRO") || u.Contains("FOOL")
                || u.Contains("ARROW") || u.Contains("SOVEREIGN") || u.Contains("DIVINE")) dst[11] = 1f;
        }

        public static float ComputePartySizeNorm(int partySize)
        {
            if (partySize <= 2) return 0f;
            if (partySize >= 4) return 1f;
            return (partySize - 2f) / 2f;
        }

        public static void ExtractContextFeatures(
            int act, int floor, int selfDeckSize, int allyDeckSize,
            double selfHpRatio, double allyHpRatio,
            bool bossIsVantom, bool mapIsOvergrowth, bool mapIsUnderdocks,
            string charId, float[] dst)
        {
            ExtractContextFeatures(act, floor, selfDeckSize, allyDeckSize, selfHpRatio, allyHpRatio,
                bossIsVantom, mapIsOvergrowth, mapIsUnderdocks, charId, 2, dst);
        }

        public static void ExtractContextFeatures(
            int act, int floor, int selfDeckSize, int allyDeckSize,
            double selfHpRatio, double allyHpRatio,
            bool bossIsVantom, bool mapIsOvergrowth, bool mapIsUnderdocks,
            string charId, int partySize, float[] dst)
        {
            if (dst == null || dst.Length < LegacyCtxDim) return;
            dst[0] = Clamp01(act / 3f);
            dst[1] = Clamp01(floor / 50f);
            dst[2] = Clamp01(selfDeckSize / 40f);
            dst[3] = Clamp01(allyDeckSize / 40f);
            dst[4] = Clamp01((float)selfHpRatio);
            dst[5] = Clamp01((float)allyHpRatio);
            dst[6] = bossIsVantom ? 1f : 0f;
            dst[7] = mapIsOvergrowth ? 1f : 0f;
            dst[8] = mapIsUnderdocks ? 1f : 0f;
            dst[9] = (StableHash(NormalizeToken(charId)) % 100u) / 100f;
            if (dst.Length >= CtxDim)
            {
                dst[10] = ComputePartySizeNorm(partySize);
            }
        }

        public static float Clamp01(float x)
        {
            return x < 0f ? 0f : (x > 1f ? 1f : x);
        }

        static void EncodeCard(float[] raw18, float[] dst24)
        {
            for (int o = 0; o < CardHidden; o++)
            {
                float acc = _bCard[o];
                int baseAt = o * CardDim;
                for (int i = 0; i < CardDim; i++) acc += _wCard[baseAt + i] * raw18[i];
                dst24[o] = Clamp01(acc);
            }
        }

        static void EncodeRelic(float[] raw12, float[] dst16)
        {
            for (int o = 0; o < RelicHidden; o++)
            {
                float acc = _bRelic[o];
                int baseAt = o * RelicDim;
                for (int i = 0; i < RelicDim; i++) acc += _wRelic[baseAt + i] * raw12[i];
                dst16[o] = Clamp01(acc);
            }
        }

        public static bool ForwardFromPooled(
            float[] selfMean, float[] selfMax,
            float[] allyMean, float[] allyMax,
            float[] relicMean, float[] relicMax,
            float[] ctx10, out double value)
        {
            value = 0.0;
            if (!_loaded) return false;
            EnsureBuffers();
            try
            {
                int k = 0;
                for (int i = 0; i < CardHidden; i++) _rhoIn[k++] = selfMean[i];
                for (int i = 0; i < CardHidden; i++) _rhoIn[k++] = selfMax[i];
                for (int i = 0; i < CardHidden; i++) _rhoIn[k++] = allyMean[i];
                for (int i = 0; i < CardHidden; i++) _rhoIn[k++] = allyMax[i];
                for (int i = 0; i < RelicHidden; i++) _rhoIn[k++] = relicMean[i];
                for (int i = 0; i < RelicHidden; i++) _rhoIn[k++] = relicMax[i];
                for (int i = 0; i < CtxDim; i++) _rhoIn[k++] = (ctx10 != null && i < ctx10.Length) ? ctx10[i] : 0f;

                for (int o = 0; o < RhoH1; o++)
                {
                    float acc = _bRho1[o];
                    int baseAt = o * RhoInDim;
                    for (int i = 0; i < RhoInDim; i++) acc += _wRho1[baseAt + i] * _rhoIn[i];
                    _rhoH1[o] = Clamp01(acc);
                }
                for (int o = 0; o < RhoH2; o++)
                {
                    float acc = _bRho2[o];
                    int baseAt = o * RhoH1;
                    for (int i = 0; i < RhoH1; i++) acc += _wRho2[baseAt + i] * _rhoH1[i];
                    _rhoH2[o] = Clamp01(acc);
                }
                float last = _bRho3[0];
                for (int i = 0; i < RhoH2; i++) last += _wRho3[i] * _rhoH2[i];
                double v = Math.Tanh((double)last);
                if (double.IsNaN(v) || double.IsInfinity(v)) return false;
                value = v;
                return true;
            }
            catch { return false; }
        }

        public static bool ForwardDeckRaw(
            float[][] selfCards, int selfCount,
            float[][] allyCards, int allyCount,
            float[][] relics, int relicCount,
            float[] ctx10, out double value)
        {
            value = 0.0;
            if (!_loaded || ctx10 == null || ctx10.Length < LegacyCtxDim) return false;
            EnsureBuffers();
            PoolCardSet(selfCards, selfCount, _selfSum, _selfMean, _selfMax);
            PoolCardSet(allyCards, allyCount, _allySum, _allyMean, _allyMax);
            PoolRelicSet(relics, relicCount, _relicSum, _relicMean, _relicMax);
            return ForwardFromPooled(_selfMean, _selfMax, _allyMean, _allyMax, _relicMean, _relicMax, ctx10, out value);
        }

        static void PoolCardSet(float[][] cards, int count, float[] sumOut, float[] meanOut, float[] maxOut)
        {
            for (int i = 0; i < CardHidden; i++) { sumOut[i] = 0f; meanOut[i] = 0f; maxOut[i] = 0f; }
            if (cards == null || count <= 0) return;
            for (int c = 0; c < count; c++)
            {
                if (cards[c] == null) continue;
                EncodeCard(cards[c], _cardH);
                for (int i = 0; i < CardHidden; i++)
                {
                    sumOut[i] += _cardH[i];
                    if (c == 0 || _cardH[i] > maxOut[i]) maxOut[i] = _cardH[i];
                }
            }
            float inv = 1f / count;
            for (int i = 0; i < CardHidden; i++) meanOut[i] = sumOut[i] * inv;
        }

        static void PoolRelicSet(float[][] relics, int count, float[] sumOut, float[] meanOut, float[] maxOut)
        {
            for (int i = 0; i < RelicHidden; i++) { sumOut[i] = 0f; meanOut[i] = 0f; maxOut[i] = 0f; }
            if (relics == null || count <= 0) return;
            for (int r = 0; r < count; r++)
            {
                if (relics[r] == null) continue;
                EncodeRelic(relics[r], _relicH);
                for (int i = 0; i < RelicHidden; i++)
                {
                    sumOut[i] += _relicH[i];
                    if (r == 0 || _relicH[i] > maxOut[i]) maxOut[i] = _relicH[i];
                }
            }
            float inv = 1f / count;
            for (int i = 0; i < RelicHidden; i++) meanOut[i] = sumOut[i] * inv;
        }

        public static bool MarginalSynergyFromRaw(
            float[][] selfCards, int selfCount,
            float[][] allyCards, int allyCount,
            float[][] relics, int relicCount,
            float[] ctx10, float[] candCard18, out double deltaV)
        {
            deltaV = 0.0;
            if (!_loaded || candCard18 == null || candCard18.Length < CardDim) return false;
            EnsureBuffers();
            PoolCardSet(selfCards, selfCount, _selfSum, _selfMean, _selfMax);
            PoolCardSet(allyCards, allyCount, _allySum, _allyMean, _allyMax);
            PoolRelicSet(relics, relicCount, _relicSum, _relicMean, _relicMax);

            double vBase;
            if (!ForwardFromPooled(_selfMean, _selfMax, _allyMean, _allyMax, _relicMean, _relicMax, ctx10, out vBase))
                return false;

            EncodeCard(candCard18, _cardH);
            float invNew = 1f / (selfCount + 1);
            for (int i = 0; i < CardHidden; i++)
            {
                _selfMeanNew[i] = (_selfSum[i] + _cardH[i]) * invNew;
                _selfMaxNew[i] = (selfCount <= 0 || _cardH[i] > _selfMax[i]) ? _cardH[i] : _selfMax[i];
            }
            double vNew;
            if (!ForwardFromPooled(_selfMeanNew, _selfMaxNew, _allyMean, _allyMax, _relicMean, _relicMax, ctx10, out vNew))
                return false;
            deltaV = vNew - vBase;
            return !double.IsNaN(deltaV) && !double.IsInfinity(deltaV);
        }

        static void PopulateLivePools(Player actor, RunState runState, out int selfCount, out int allyCount, out int relicCount)
        {
            selfCount = 0;
            allyCount = 0;
            relicCount = 0;
            for (int i = 0; i < CardHidden; i++) { _selfSum[i] = 0f; _selfMean[i] = 0f; _selfMax[i] = 0f; }
            for (int i = 0; i < CardHidden; i++) { _allySum[i] = 0f; _allyMean[i] = 0f; _allyMax[i] = 0f; }
            for (int i = 0; i < RelicHidden; i++) { _relicSum[i] = 0f; _relicMean[i] = 0f; _relicMax[i] = 0f; }

            if (actor != null && actor.Deck != null && actor.Deck.Cards != null)
            {
                var cards = actor.Deck.Cards;
                for (int i = 0; i < cards.Count; i++)
                {
                    var dc = cards[i];
                    if (dc == null || dc.Id == null) continue;
                    double ema = 0.0;
                    try { ema = LearnedValueStore.GetCardBonus(dc.Id.Entry); } catch { }
                    ExtractCardFeatures(dc, ema, _cardIn);
                    EncodeCard(_cardIn, _cardH);
                    for (int h = 0; h < CardHidden; h++)
                    {
                        _selfSum[h] += _cardH[h];
                        if (selfCount == 0 || _cardH[h] > _selfMax[h]) _selfMax[h] = _cardH[h];
                    }
                    selfCount++;
                }
                if (selfCount > 0)
                {
                    float inv = 1f / selfCount;
                    for (int h = 0; h < CardHidden; h++) _selfMean[h] = _selfSum[h] * inv;
                }
            }

            Player ally = null;
            if (runState != null && runState.Players != null)
            {
                for (int i = 0; i < runState.Players.Count; i++)
                {
                    var pl = runState.Players[i];
                    if (pl != null && !object.ReferenceEquals(pl, actor)) { ally = pl; break; }
                }
            }
            if (ally != null && ally.Deck != null && ally.Deck.Cards != null)
            {
                var ac = ally.Deck.Cards;
                for (int i = 0; i < ac.Count; i++)
                {
                    var dc = ac[i];
                    if (dc == null || dc.Id == null) continue;
                    double ema = 0.0;
                    try { ema = LearnedValueStore.GetCardBonus(dc.Id.Entry); } catch { }
                    ExtractCardFeatures(dc, ema, _cardIn);
                    EncodeCard(_cardIn, _cardH);
                    for (int h = 0; h < CardHidden; h++)
                    {
                        _allySum[h] += _cardH[h];
                        if (allyCount == 0 || _cardH[h] > _allyMax[h]) _allyMax[h] = _cardH[h];
                    }
                    allyCount++;
                }
                if (allyCount > 0)
                {
                    float inv = 1f / allyCount;
                    for (int h = 0; h < CardHidden; h++) _allyMean[h] = _allySum[h] * inv;
                }
            }

            if (runState != null && runState.Players != null)
            {
                for (int pi = 0; pi < runState.Players.Count; pi++)
                {
                    var pl = runState.Players[pi];
                    if (pl == null || pl.Relics == null) continue;
                    for (int ri = 0; ri < pl.Relics.Count; ri++)
                    {
                        var rel = pl.Relics[ri];
                        if (rel == null || rel.Id == null) continue;
                        ExtractRelicFeaturesFromId(rel.Id.Entry ?? rel.Id.ToString(), _relicIn);
                        EncodeRelic(_relicIn, _relicH);
                        for (int h = 0; h < RelicHidden; h++)
                        {
                            _relicSum[h] += _relicH[h];
                            if (relicCount == 0 || _relicH[h] > _relicMax[h]) _relicMax[h] = _relicH[h];
                        }
                        relicCount++;
                    }
                }
            }
            else if (actor != null && actor.Relics != null)
            {
                for (int ri = 0; ri < actor.Relics.Count; ri++)
                {
                    var rel = actor.Relics[ri];
                    if (rel == null || rel.Id == null) continue;
                    ExtractRelicFeaturesFromId(rel.Id.Entry ?? rel.Id.ToString(), _relicIn);
                    EncodeRelic(_relicIn, _relicH);
                    for (int h = 0; h < RelicHidden; h++)
                    {
                        _relicSum[h] += _relicH[h];
                        if (relicCount == 0 || _relicH[h] > _relicMax[h]) _relicMax[h] = _relicH[h];
                    }
                    relicCount++;
                }
            }
            if (relicCount > 0)
            {
                float inv = 1f / relicCount;
                for (int h = 0; h < RelicHidden; h++) _relicMean[h] = _relicSum[h] * inv;
            }

            int act = runState != null ? (runState.CurrentActIndex + 1) : 1;
            int floor = runState != null ? runState.TotalFloor : 0;
            double selfHpR = (actor != null && actor.Creature != null && actor.Creature.MaxHp > 0)
                ? (double)actor.Creature.CurrentHp / actor.Creature.MaxHp : 1.0;
            double allyHpR = (ally != null && ally.Creature != null && ally.Creature.MaxHp > 0)
                ? (double)ally.Creature.CurrentHp / ally.Creature.MaxHp : 0.0;
            string mapKind = "";
            string bossId = "";
            try
            {
                mapKind = Act1StrategyLive5_189.ReadMapKind(runState) ?? "";
                bossId = Act1StrategyLive5_189.ReadBossId(runState) ?? "";
            }
            catch { }
            string charId = (actor != null && actor.Character != null && actor.Character.Id != null)
                ? (actor.Character.Id.Entry ?? "") : "";
            int partySize = (runState != null && runState.Players != null && runState.Players.Count >= 2)
                ? runState.Players.Count : 2;
            ExtractContextFeatures(act, floor, selfCount, allyCount, selfHpR, allyHpR,
                bossId.ToUpperInvariant().Contains("VANTOM"),
                mapKind.ToUpperInvariant().Contains("OVERGROWTH"),
                mapKind.ToUpperInvariant().Contains("UNDERDOCKS"),
                charId, partySize, _ctxBuf);
        }

        /// <summary>Direct DeepSets card marginal residual V(D U {c}) - V(D), independent of CrossAttn.</summary>
        public static double ScoreCardDeepSetsResidual(CardModel candidate, Player actor, RunState runState)
        {
            LastDsDelta = 0.0;
            if (CombatCrossAttnReranker5_226.IsUnknownCharacterActor(actor)) return 0.0;
            MaybeReload();
            if (!_loaded || candidate == null) return 0.0;
            EnsureBuffers();
            try
            {
                int selfCount, allyCount, relicCount;
                PopulateLivePools(actor, runState, out selfCount, out allyCount, out relicCount);

                double vBase;
                if (!ForwardFromPooled(_selfMean, _selfMax, _allyMean, _allyMax, _relicMean, _relicMax, _ctxBuf, out vBase))
                    return 0.0;

                double candEma = 0.0;
                try { if (candidate.Id != null) candEma = LearnedValueStore.GetCardBonus(candidate.Id.Entry); } catch { }
                ExtractCardFeatures(candidate, candEma, _cardIn);
                EncodeCard(_cardIn, _cardH);
                float invNew = 1f / (selfCount + 1);
                for (int h = 0; h < CardHidden; h++)
                {
                    _selfMeanNew[h] = (_selfSum[h] + _cardH[h]) * invNew;
                    _selfMaxNew[h] = (selfCount == 0 || _cardH[h] > _selfMax[h]) ? _cardH[h] : _selfMax[h];
                }
                double vNew;
                if (!ForwardFromPooled(_selfMeanNew, _selfMaxNew, _allyMean, _allyMax, _relicMean, _relicMax, _ctxBuf, out vNew))
                    return 0.0;

                double deltaV = vNew - vBase;
                bool legacy = IsLegacyDraftMode();
                double effAlpha = !legacy ? Math.Max(_alpha, NeutralDraftAlpha) : _alpha;
                double cap = !legacy ? NeutralCardResidualCap : ResidualCap;
                double r = effAlpha * _scale * deltaV;
                if (double.IsNaN(r) || double.IsInfinity(r)) return 0.0;
                if (r > cap) r = cap;
                if (r < -cap) r = -cap;
                LastDsDelta = r;
                return r;
            }
            catch
            {
                return 0.0;
            }
        }

        /// <summary>DeepSets marginal residual for adding a relic V(R U {r}) - V(R) using _wRelic/_bRelic.</summary>
        public static double ScoreRelicMarginalResidual(RelicModel candidate, Player actor, RunState runState)
        {
            if (candidate == null || candidate.Id == null) { LastRelicDelta = 0.0; return 0.0; }
            return ScoreRelicIdMarginalResidual(candidate.Id.Entry ?? candidate.Id.ToString(), actor, runState);
        }

        /// <summary>DeepSets marginal residual for adding a relic ID V(R U {r}) - V(R) using _wRelic/_bRelic.</summary>
        public static double ScoreRelicIdMarginalResidual(string relicId, Player actor, RunState runState)
        {
            LastRelicDelta = 0.0;
            if (CombatCrossAttnReranker5_226.IsUnknownCharacterActor(actor)) return 0.0;
            MaybeReload();
            if (!_loaded || string.IsNullOrEmpty(relicId)) return 0.0;
            EnsureBuffers();
            try
            {
                int selfCount, allyCount, relicCount;
                PopulateLivePools(actor, runState, out selfCount, out allyCount, out relicCount);

                double vBase;
                if (!ForwardFromPooled(_selfMean, _selfMax, _allyMean, _allyMax, _relicMean, _relicMax, _ctxBuf, out vBase))
                    return 0.0;

                ExtractRelicFeaturesFromId(relicId, _relicIn);
                EncodeRelic(_relicIn, _relicH);
                float invNew = 1f / (relicCount + 1);
                for (int h = 0; h < RelicHidden; h++)
                {
                    _relicMeanNew[h] = (_relicSum[h] + _relicH[h]) * invNew;
                    _relicMaxNew[h] = (relicCount == 0 || _relicH[h] > _relicMax[h]) ? _relicH[h] : _relicMax[h];
                }
                double vNew;
                if (!ForwardFromPooled(_selfMean, _selfMax, _allyMean, _allyMax, _relicMeanNew, _relicMaxNew, _ctxBuf, out vNew))
                    return 0.0;

                double deltaV = vNew - vBase;
                double effAlpha = !IsLegacyDraftMode() ? Math.Max(_alpha, NeutralDraftAlpha) : _alpha;
                double r = effAlpha * _scale * deltaV;
                if (double.IsNaN(r) || double.IsInfinity(r)) return 0.0;
                if (r > RelicResidualCap) r = RelicResidualCap;
                if (r < -RelicResidualCap) r = -RelicResidualCap;
                LastRelicDelta = r;
                return r;
            }
            catch
            {
                return 0.0;
            }
        }

        /// <summary>
        /// Hot-path live residual for ScoreCardDraft (P1 &amp; P2).
        /// In "neural" mode sums DeepSets + CrossAttn instead of early-returning CrossAttn only.
        /// </summary>
        public static double ScoreMarginalResidual(CardModel candidate, Player actor, RunState runState)
        {
            LastDelta = 0.0;
            LastDsDelta = 0.0;
            CrossAttnDraftEvaluator5_208.LastCaDelta = 0.0;
            CrossAttnDraftEvaluator5_208.MaybeReload();

            if (IsLegacyDraftMode())
            {
                if (CrossAttnDraftEvaluator5_208.IsLoaded && candidate != null && actor != null)
                {
                    double caLegacy = CrossAttnDraftEvaluator5_208.ScoreCardMarginalResidual(candidate, actor, runState);
                    LastDelta = caLegacy;
                    return caLegacy;
                }
                double dsLegacy = ScoreCardDeepSetsResidual(candidate, actor, runState);
                LastDelta = dsLegacy;
                return dsLegacy;
            }

            if (candidate == null) return 0.0;
            double ds = ScoreCardDeepSetsResidual(candidate, actor, runState);
            double ca = (CrossAttnDraftEvaluator5_208.IsLoaded && actor != null)
                ? CrossAttnDraftEvaluator5_208.ScoreCardMarginalResidual(candidate, actor, runState)
                : 0.0;
            double total = ds + ca;
            LastDsDelta = ds;
            CrossAttnDraftEvaluator5_208.LastCaDelta = ca;
            LastDelta = total;
            return total;
        }
    }
}
