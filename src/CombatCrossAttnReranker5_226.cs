using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.235 / #5.305 (v5): Zero-dependency, zero-allocation 2-head Scaled Dot-Product
    /// Cross-Attention combat terminal reranker with Shared + Per-Class Residual Heads + multiplayer coop context.
    ///
    /// - Query tokens (max 4, QDim=24): 16 combat numerical features + 8-dim Character Embedding.
    /// - Key/Value tokens (max 5, KDim=24): 16 enemy numerical features + 8-dim Monster ID Embedding.
    /// - Global context (15 dims in v5) -> Rho1 (63 -> 32) -> Shared (w_rho2, b_rho2) + Per-Class (w_rho2_cls[c], b_rho2_cls[c]).
    /// - Supports VERSION=5 (ctx=15) and backwards-compatible VERSION=4 (ctx=9, zero-pads 57..62) and VERSION=3/2 (ctx=8, zero-pads 56..62).
    /// </summary>
    public static class CombatCrossAttnReranker5_226
    {
        public const int Version = 5;
        public const int LegacyVersion4 = 4;
        public const int LegacyVersion3 = 3;
        public const int LegacyVersion2 = 2;
        public const int MaxQueries = 4;
        public const int MaxKeys = 5;
        public const int QNumDim = 16;
        public const int KNumDim = 16;
        public const int CharEmbDim = 8;
        public const int CharVocabSize = 7; // 0=UNK, 1=IRONCLAD, 2=SILENT, 3=DEFECT, 4=NECROBINDER, 5=REGENT, 6=FOOL
        public const int MonsterEmbDim = 8;
        public const int QDim = QNumDim + CharEmbDim;     // 24
        public const int KDim = KNumDim + MonsterEmbDim;  // 24
        public const int AttnDim = 24;
        public const int Heads = 2;
        public const int HeadDim = 12;
        public const int CtxDim = 15;
        public const int LegacyCtxDimV4 = 9;
        public const int LegacyCtxDim = 8;
        public const int RhoInDim = AttnDim * 2 + CtxDim; // 24 + 24 + 15 = 63
        public const int LegacyRhoInDimV4 = AttnDim * 2 + LegacyCtxDimV4; // 57
        public const int LegacyRhoInDim = AttnDim * 2 + LegacyCtxDim; // 56
        public const int RhoH1 = 32;
        public const double DefaultAlpha = 45.0;
        public const string EnvAlphaMult = "AITEAMMATE_CA_ALPHA_MULT";
        public const double MinAlphaMult = 0.0;
        public const double MaxAlphaMult = 10.0;

        static float[] _wq, _bq, _wk, _bk, _wv, _bv;
        static float[] _wRho1, _bRho1, _wRho2, _bRho2;
        static float[] _wRho2Cls, _bRho2Cls;
        static float[] _charEmb, _monsterEmb;
        static int _monsterVocabCount;
        static int _loadedVersion;
        static Dictionary<string, int> _monsterLookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static double _alpha = DefaultAlpha;
        static double _scale = 1.0;
        static bool _loaded;
        static bool _warned;
        static string _loadedPath = "";
        static long _lastProbeTick;
        static long _lastWriteUtc;
        static bool _probedOnce;
        static readonly object _loadLock = new object();

        // Runtime / A-B diagnostics
        public static long LastRerankCallCount;
        public static long LastRerankChangedCount;
        public static double LastRerankTotalMs;
        public static double LastRerankSumMs;
        public static double LastTop1Delta;

        [ThreadStatic] static float[] _queriesBuf;   // MaxQueries * QDim (96)
        [ThreadStatic] static float[] _keysBuf;      // MaxKeys * KDim (120)
        [ThreadStatic] static float[] _ctxBuf;       // CtxDim (15)
        [ThreadStatic] static float[] _qProj;        // MaxQueries * AttnDim (96)
        [ThreadStatic] static float[] _kProj;        // MaxKeys * AttnDim (120)
        [ThreadStatic] static float[] _vProj;        // MaxKeys * AttnDim (120)
        [ThreadStatic] static float[] _scores;       // MaxKeys (5)
        [ThreadStatic] static float[] _qAttn;        // MaxQueries * AttnDim (96)
        [ThreadStatic] static float[] _rhoIn;        // RhoInDim (63)
        [ThreadStatic] static float[] _rhoH1;        // RhoH1 (32)
        [ThreadStatic] static List<Creature> _singleTargetBuf;

        static string _lastLoggedEnvOverridePath = "";
        static string _lastWarnedMissingEnvPath = "";
        static double _lastLoggedAlphaMult = 1.0;

        static void EnsureBuffers()
        {
            if (_queriesBuf == null || _queriesBuf.Length < MaxQueries * QDim) _queriesBuf = new float[MaxQueries * QDim];
            if (_keysBuf == null || _keysBuf.Length < MaxKeys * KDim) _keysBuf = new float[MaxKeys * KDim];
            if (_ctxBuf == null || _ctxBuf.Length < CtxDim) _ctxBuf = new float[CtxDim];
            if (_qProj == null) _qProj = new float[MaxQueries * AttnDim];
            if (_kProj == null) _kProj = new float[MaxKeys * AttnDim];
            if (_vProj == null) _vProj = new float[MaxKeys * AttnDim];
            if (_scores == null) _scores = new float[MaxKeys];
            if (_qAttn == null) _qAttn = new float[MaxQueries * AttnDim];
            if (_rhoIn == null || _rhoIn.Length < RhoInDim) _rhoIn = new float[RhoInDim];
            if (_rhoH1 == null) _rhoH1 = new float[RhoH1];
        }

        public static int LoadedVersion { get { return _loadedVersion; } }

        public static bool IsLoaded { get { return _loaded; } }
        public static string LoadedPath { get { return _loadedPath; } }
        public static double Alpha { get { return GetEffectiveAlpha(); } }
        public static double Scale { get { return _scale; } }
        public static int MonsterVocabCount { get { return _monsterVocabCount; } }

        public static double ParseAlphaMult(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return 1.0;
            double v;
            if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)
                || double.IsNaN(v) || double.IsInfinity(v))
            {
                return 1.0;
            }
            if (v < MinAlphaMult) return MinAlphaMult;
            if (v > MaxAlphaMult) return MaxAlphaMult;
            return v;
        }

        public static double GetAlphaMult()
        {
            double m = 1.0;
            try
            {
                string raw = Environment.GetEnvironmentVariable(EnvAlphaMult);
                m = ParseAlphaMult(raw);
                if (Math.Abs(m - 1.0) > 1e-12 && Math.Abs(_lastLoggedAlphaMult - m) > 1e-12)
                {
                    _lastLoggedAlphaMult = m;
                    BattleTraceRecorder.SafePrint(string.Format(
                        CultureInfo.InvariantCulture,
                        "[AiTeammate][CombatCrossAttn] override=env {0}={1:0.###}",
                        EnvAlphaMult, m));
                }
            }
            catch { }
            return m;
        }

        public static double GetEffectiveAlpha()
        {
            double a = _alpha;
            try
            {
                string env = Environment.GetEnvironmentVariable("AITEAMMATE_COMBAT_CROSS_ATTN_ALPHA");
                if (!string.IsNullOrEmpty(env))
                {
                    double ov;
                    if (double.TryParse(env.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out ov)
                        && !double.IsNaN(ov) && !double.IsInfinity(ov) && ov > 0.0)
                    {
                        a = ov;
                    }
                }
            }
            catch { }
            double mult = GetAlphaMult();
            return (mult == 1.0) ? a : (a * mult);
        }

        public static int ResolveCharacterIndexFromString(string charId)
        {
            if (string.IsNullOrEmpty(charId)) return 0;
            string u = charId.ToUpperInvariant();
            if (u.Contains("IRONCLAD")) return 1;
            if (u.Contains("SILENT")) return 2;
            if (u.Contains("DEFECT")) return 3;
            if (u.Contains("NECROBINDER")) return 4;
            if (u.Contains("REGENT")) return 5;
            if (u.Contains("FOOL")) return 6;
            return 0;
        }

        internal static int ResolveCharacterIndex(Player p)
        {
            if (p == null) return 0;
            try
            {
                if (p.Character != null)
                {
                    if (ModTextSemanticScorer.IsThirdPartyModEntity(p.Character)) return 0;
                    if (p.Character.Id != null) return ResolveCharacterIndexFromString(p.Character.Id.Entry ?? p.Character.Id.ToString());
                    return ResolveCharacterIndexFromString(p.Character.GetType().Name);
                }
            }
            catch { }
            return 0;
        }

        internal static bool IsUnknownCharacterActor(Player p)
        {
            if (p == null || p.Character == null) return false;
            return ResolveCharacterIndex(p) == 0;
        }

        public static int ResolveMonsterIndexFromString(string monsterId)
        {
            if (string.IsNullOrEmpty(monsterId) || _monsterLookup == null || _monsterLookup.Count == 0) return 0;
            int idx;
            if (_monsterLookup.TryGetValue(monsterId, out idx)) return idx;
            int dot = monsterId.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < monsterId.Length)
            {
                string bare = monsterId.Substring(dot + 1);
                if (_monsterLookup.TryGetValue(bare, out idx)) return idx;
            }
            return 0;
        }

        static int ResolveMonsterIndex(Creature e)
        {
            if (e == null) return 0;
            try
            {
                string idStr = null;
                if (e.Monster != null && e.Monster.Id != null) idStr = e.Monster.Id.Entry ?? e.Monster.Id.ToString();
                else if (e.ModelId != null) idStr = e.ModelId.Entry ?? e.ModelId.ToString();
                if (!string.IsNullOrEmpty(idStr))
                {
                    int idx = ResolveMonsterIndexFromString(idStr);
                    if (idx > 0) return idx;
                }
                if (e.Monster != null) return ResolveMonsterIndexFromString(e.Monster.GetType().Name);
            }
            catch { }
            return 0;
        }

        public static string DefaultPath()
        {
            try
            {
                string expEnv = Environment.GetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH");
                if (!string.IsNullOrEmpty(expEnv))
                {
                    if (File.Exists(expEnv))
                    {
                        if (!string.Equals(_lastLoggedEnvOverridePath, expEnv, StringComparison.OrdinalIgnoreCase))
                        {
                            _lastLoggedEnvOverridePath = expEnv;
                            BattleTraceRecorder.SafePrint("[AiTeammate][CombatCrossAttn] override=env path=" + expEnv);
                        }
                        return expEnv;
                    }
                    if (!string.Equals(_lastWarnedMissingEnvPath, expEnv, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastWarnedMissingEnvPath = expEnv;
                        BattleTraceRecorder.SafePrint("[AiTeammate][CombatCrossAttn] WARN env override=env file missing path=" + expEnv + "; falling back to default");
                    }
                }
            }
            catch { }
            try
            {
                string env = Environment.GetEnvironmentVariable("AITEAMMATE_COMBAT_CROSS_ATTN_WEIGHTS");
                if (!string.IsNullOrEmpty(env)) return env;
            }
            catch { }
            try
            {
                string dllDir = Path.GetDirectoryName(typeof(CombatCrossAttnReranker5_226).Assembly.Location);
                if (!string.IsNullOrEmpty(dllDir))
                {
                    string p = Path.Combine(dllDir, "combat_cross_attn_weights.json");
                    if (File.Exists(p)) return p;
                }
            }
            catch { }
            string baseDir = AppContext.BaseDirectory ?? "";
            string modSub = Path.Combine(baseDir, "mods", "AiTeammate", "combat_cross_attn_weights.json");
            if (File.Exists(modSub)) return modSub;
            try
            {
                string dllDir2 = Path.GetDirectoryName(typeof(CombatCrossAttnReranker5_226).Assembly.Location);
                if (!string.IsNullOrEmpty(dllDir2)) return Path.Combine(dllDir2, "combat_cross_attn_weights.json");
            }
            catch { }
            return modSub;
        }

        static void WarnOnce(string reason)
        {
            if (_warned) return;
            _warned = true;
            try { BattleTraceRecorder.SafePrint("[AiTeammate][CombatCrossAttn] disabled fail-open reason=" + reason); } catch { }
        }

        public static void UnloadForTest()
        {
            lock (_loadLock)
            {
                _loaded = false;
                _loadedPath = "";
                _lastWriteUtc = 0;
                _lastLoggedEnvOverridePath = "";
                _lastWarnedMissingEnvPath = "";
                _lastLoggedAlphaMult = 1.0;
                _probedOnce = false;
                _monsterVocabCount = 0;
                _monsterLookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            }
        }

        public static void InitZeroHeadForTest(double alpha = DefaultAlpha)
        {
            lock (_loadLock)
            {
                _wq = new float[AttnDim * QDim];
                _bq = new float[AttnDim];
                _wk = new float[AttnDim * KDim];
                _bk = new float[AttnDim];
                _wv = new float[AttnDim * KDim];
                _bv = new float[AttnDim];
                _wRho1 = new float[RhoH1 * RhoInDim];
                _bRho1 = new float[RhoH1];
                _wRho2 = new float[RhoH1];
                _bRho2 = new float[1];
                _wRho2Cls = new float[CharVocabSize * RhoH1];
                _bRho2Cls = new float[CharVocabSize];
                _charEmb = new float[CharVocabSize * CharEmbDim];
                _monsterVocabCount = 2;
                _monsterEmb = new float[_monsterVocabCount * MonsterEmbDim];
                _loadedVersion = Version;
                _monsterLookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                _monsterLookup["<UNK>"] = 0;
                _monsterLookup["BYGONE_EFFIGY"] = 1;
                _monsterLookup["MONSTER.BYGONE_EFFIGY"] = 1;
                for (int i = 0; i < _wq.Length; i++) _wq[i] = 0.05f * ((i % 5) - 2);
                for (int i = 0; i < _wk.Length; i++) _wk[i] = 0.05f * ((i % 7) - 3);
                for (int i = 0; i < _wv.Length; i++) _wv[i] = 0.05f * ((i % 3) - 1);
                for (int i = 0; i < _wRho1.Length; i++) _wRho1[i] = 0.04f;
                for (int i = 0; i < _charEmb.Length; i++) _charEmb[i] = 0.02f * (i % 5);
                for (int i = 0; i < _monsterEmb.Length; i++) _monsterEmb[i] = 0.03f * (i % 4);
                _alpha = alpha;
                _scale = 1.0;
                _loaded = true;
                _warned = false;
                _loadedPath = "<test-zero-head>";
            }
        }

        public static bool LoadFromJsonStringForTest(string json)
        {
            lock (_loadLock)
            {
                return ParseWeightsJson(json, "<test-json>");
            }
        }

        private static int _diskReloadCount = 0;
        public static int DiskReloadCountForTests { get { return _diskReloadCount; } }

        public static bool Reload(string path = null)
        {
            lock (_loadLock)
            {
                string p = string.IsNullOrEmpty(path) ? DefaultPath() : path;
                if (!string.IsNullOrEmpty(p) && File.Exists(p))
                {
                    long writeUtc = 0;
                    try { writeUtc = File.GetLastWriteTimeUtc(p).Ticks; } catch { }
                    if (_loaded && writeUtc == _lastWriteUtc && string.Equals(p, _loadedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                _loaded = false;
                _loadedPath = "";
                _lastWriteUtc = 0;
                if (string.IsNullOrEmpty(p) || !File.Exists(p))
                {
                    WarnOnce("missing-weights");
                    return false;
                }
                string json;
                try { _diskReloadCount++; json = File.ReadAllText(p); }
                catch { WarnOnce("read-failed"); return false; }

                bool ok = ParseWeightsJson(json, p);
                if (ok)
                {
                    try { _lastWriteUtc = File.GetLastWriteTimeUtc(p).Ticks; } catch { }
                    try
                    {
                        double effAlpha = GetEffectiveAlpha();
                        double alphaMult = GetAlphaMult();
                        BattleTraceRecorder.SafePrint(string.Format(
                            CultureInfo.InvariantCulture,
                            "[AiTeammate][CombatCrossAttn] loaded {0} v{1} alpha={2:F1} alpha_mult={3:0.###} monster_vocab={4} per_class_head={5}",
                            p, _loadedVersion, effAlpha, alphaMult, _monsterVocabCount, _loadedVersion >= Version ? 1 : 0));
                    }
                    catch { }
                }
                return ok;
            }
        }

        static bool ParseWeightsJson(string json, string sourceName)
        {
            _loaded = false;
            _loadedPath = "";
            if (string.IsNullOrEmpty(json)) { WarnOnce("empty-json"); return false; }
            int ver = (int)ReadDouble(json, "combat_cross_attn_version", -1);
            if (ver != Version && ver != LegacyVersion4 && ver != LegacyVersion3 && ver != LegacyVersion2)
            {
                WarnOnce("version-mismatch-expected-v2-to-v5");
                return false;
            }

            string[] monsterVocab;
            if (!ReadStringArray(json, "monster_vocab", out monsterVocab) || monsterVocab == null || monsterVocab.Length < 1)
            {
                WarnOnce("bad-monster-vocab");
                return false;
            }

            float[] wq, bq, wk, bk, wv, bv, wr1, br1, wr2, br2, charEmb, monsterEmb;
            if (!ReadArray(json, "w_q", AttnDim * QDim, out wq)
                || !ReadArray(json, "b_q", AttnDim, out bq)
                || !ReadArray(json, "w_k", AttnDim * KDim, out wk)
                || !ReadArray(json, "b_k", AttnDim, out bk)
                || !ReadArray(json, "w_v", AttnDim * KDim, out wv)
                || !ReadArray(json, "b_v", AttnDim, out bv)
                || !ReadArray(json, "b_rho1", RhoH1, out br1)
                || !ReadArray(json, "w_rho2", RhoH1, out wr2)
                || !ReadArray(json, "b_rho2", 1, out br2)
                || !ReadArray(json, "char_emb", CharVocabSize * CharEmbDim, out charEmb)
                || !ReadArray(json, "monster_emb", monsterVocab.Length * MonsterEmbDim, out monsterEmb))
            {
                WarnOnce("bad-arrays");
                return false;
            }

            if (ver >= Version)
            {
                if (!ReadArray(json, "w_rho1", RhoH1 * RhoInDim, out wr1))
                {
                    WarnOnce("bad-w_rho1-v5");
                    return false;
                }
            }
            else if (ver == LegacyVersion4)
            {
                float[] wr1V4;
                if (!ReadArray(json, "w_rho1", RhoH1 * LegacyRhoInDimV4, out wr1V4))
                {
                    WarnOnce("bad-w_rho1-v4");
                    return false;
                }
                wr1 = new float[RhoH1 * RhoInDim];
                for (int r = 0; r < RhoH1; r++)
                {
                    int srcOff = r * LegacyRhoInDimV4;
                    int dstOff = r * RhoInDim;
                    for (int c = 0; c < LegacyRhoInDimV4; c++) wr1[dstOff + c] = wr1V4[srcOff + c];
                    for (int c = LegacyRhoInDimV4; c < RhoInDim; c++) wr1[dstOff + c] = 0f;
                }
            }
            else
            {
                float[] wr1Old;
                if (!ReadArray(json, "w_rho1", RhoH1 * LegacyRhoInDim, out wr1Old))
                {
                    WarnOnce("bad-w_rho1-legacy");
                    return false;
                }
                wr1 = new float[RhoH1 * RhoInDim];
                for (int r = 0; r < RhoH1; r++)
                {
                    int srcOff = r * LegacyRhoInDim;
                    int dstOff = r * RhoInDim;
                    for (int c = 0; c < LegacyRhoInDim; c++) wr1[dstOff + c] = wr1Old[srcOff + c];
                    for (int c = LegacyRhoInDim; c < RhoInDim; c++) wr1[dstOff + c] = 0f;
                }
            }

            float[] wr2Cls, br2Cls;
            if (ver >= LegacyVersion3)
            {
                if (!ReadArray(json, "w_rho2_cls", CharVocabSize * RhoH1, out wr2Cls)
                    || !ReadArray(json, "b_rho2_cls", CharVocabSize, out br2Cls))
                {
                    WarnOnce("bad-per-class-head-arrays");
                    return false;
                }
            }
            else
            {
                // Backwards compatibility with v2 weights: class residual heads default to 0.
                wr2Cls = new float[CharVocabSize * RhoH1];
                br2Cls = new float[CharVocabSize];
            }

            var lookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < monsterVocab.Length; i++)
            {
                string tok = monsterVocab[i];
                if (string.IsNullOrEmpty(tok)) continue;
                if (!lookup.ContainsKey(tok)) lookup[tok] = i;
                if (!tok.StartsWith("MONSTER.", StringComparison.OrdinalIgnoreCase))
                {
                    string pref = "MONSTER." + tok;
                    if (!lookup.ContainsKey(pref)) lookup[pref] = i;
                }
                else if (tok.Length > 8)
                {
                    string bare = tok.Substring(8);
                    if (!lookup.ContainsKey(bare)) lookup[bare] = i;
                }
            }

            _wq = wq; _bq = bq;
            _wk = wk; _bk = bk;
            _wv = wv; _bv = bv;
            _wRho1 = wr1; _bRho1 = br1;
            _wRho2 = wr2; _bRho2 = br2;
            _wRho2Cls = wr2Cls; _bRho2Cls = br2Cls;
            _charEmb = charEmb;
            _monsterEmb = monsterEmb;
            _monsterVocabCount = monsterVocab.Length;
            _loadedVersion = ver;
            _monsterLookup = lookup;
            _alpha = ReadDouble(json, "alpha", DefaultAlpha);
            _scale = ReadDouble(json, "scale", 1.0);
            if (double.IsNaN(_alpha) || double.IsInfinity(_alpha) || _alpha <= 0.0) _alpha = DefaultAlpha;
            if (double.IsNaN(_scale) || double.IsInfinity(_scale)) _scale = 1.0;

            _loaded = true;
            _warned = false;
            _loadedPath = sourceName ?? "";
            return true;
        }

        public static void MaybeReload()
        {
            long now = Environment.TickCount;
            if (_probedOnce && unchecked(now - _lastProbeTick) < 2000) return;
            _probedOnce = true;
            _lastProbeTick = now;
            string envExp = "";
            try { envExp = Environment.GetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS_PATH") ?? ""; } catch { }
            string p = (!string.IsNullOrEmpty(envExp) || string.IsNullOrEmpty(_loadedPath) || _loadedPath.StartsWith("<", StringComparison.Ordinal))
                ? DefaultPath()
                : _loadedPath;
            if (string.IsNullOrEmpty(p) || !File.Exists(p)) return;
            try
            {
                long ticks = File.GetLastWriteTimeUtc(p).Ticks;
                if (!_loaded || ticks != _lastWriteUtc || !string.Equals(p, _loadedPath, StringComparison.OrdinalIgnoreCase)) Reload(p);
            }
            catch { }
        }

        public struct CoopTeamSnapshot
        {
            public int AliveAllies;
            public int UnendedAllies;
            public double AllyMaxNetIncoming;
            public bool AllyLethalThreatAny;
            public float SharedDebuffBurstPotential;
            public bool TeamBlockSynergyActive;
            public float AllyMeanHpRatio;
            public float AllyMeanBlock;
            public float AllySpecialResourceNorm;
        }

        public static void EstimatePlayerIncomingAndNetDamage(
            CombatState cs,
            Player targetPlayer,
            LearnedValueStore.SimCombatOverlay sim,
            out int rawIncoming,
            out int netIncoming)
        {
            rawIncoming = 0;
            netIncoming = 0;
            if (cs == null || targetPlayer == null || targetPlayer.Creature == null) return;
            if (!targetPlayer.Creature.IsAlive || targetPlayer.Creature.CurrentHp <= 0) return;
            if (_singleTargetBuf == null) _singleTargetBuf = new List<Creature>(1);
            _singleTargetBuf.Clear();
            _singleTargetBuf.Add(targetPlayer.Creature);
            double rawTotal = 0.0;
            try
            {
                if (cs.Enemies != null)
                {
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        Creature e = cs.Enemies[ei];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        if (sim != null)
                        {
                            int addedSimBlk = sim.SimEnemyAddedBlock.ContainsKey(e) ? sim.SimEnemyAddedBlock[e] : 0;
                            int rawBlk = Math.Max(0, e.Block + addedSimBlk)
                                + LearnedValueStore.GetSimSkittishBlock(e, sim)
                                + LearnedValueStore.GetSimCrabRageBlock(e, sim);
                            int extraDmg = sim.SimExtraDamage.ContainsKey(e) ? sim.SimExtraDamage[e] : 0;
                            int totalDoom = LearnedValueStore.GetCreatureTotalDoom(e, sim);
                            int totalPoison = LearnedValueStore.EstimatePoisonDamageNextTurn(e, sim);
                            int absorbedBlk = Math.Min(rawBlk, extraDmg);
                            int hpDmg = Math.Max(0, extraDmg - absorbedBlk);
                            int remHp = Math.Max(0, e.CurrentHp - hpDmg);
                            bool isDotKill = (remHp > 0 && remHp <= (totalDoom + totalPoison));
                            if (remHp <= 0 || isDotKill) continue;
                            if (sim.SimEnemyStunned.Contains(e)) continue;
                        }
                        if (e.Monster != null && e.Monster.NextMove != null && e.Monster.NextMove.Intents != null)
                        {
                            bool existingWeak = LearnedValueStore.HasPowerEntry(e, "WEAK");
                            bool simWeak = sim != null && sim.SimAddedWeak.Contains(e) && !existingWeak;
                            int simStrGain = (sim != null && sim.SimEnemyStrengthDelta.ContainsKey(e)) ? sim.SimEnemyStrengthDelta[e] : 0;
                            int simCrabStr = sim != null ? LearnedValueStore.GetSimCrabRageStrength(e, sim) : 0;
                            bool simShrunk = sim != null && sim.SimEnemyShrunk.Contains(e);
                            bool baseHasWeak = existingWeak && e.CombatState != null;
                            foreach (var intent in e.Monster.NextMove.Intents)
                            {
                                var ai = intent as AttackIntent;
                                if (ai == null) continue;
                                int h = Math.Max(1, ai.Repeats);
                                double baseInc = LearnedValueStore.ComputeEnemyAttackIntentDamage(ai, _singleTargetBuf, e, false, false);
                                rawTotal += LearnedValueStore.ApplyCombatAttackIntentModifiers(
                                    baseInc, h, simCrabStr + simStrGain, simWeak, existingWeak, simShrunk, false, 0, baseHasWeak);
                            }
                        }
                    }
                }
            }
            catch { }
            int blk = Math.Max(0, targetPlayer.Creature.Block);
            if (sim != null)
            {
                int addBlk = 0;
                if (sim.HasSimAllyAddedBlock && sim.SimAllyAddedBlock.TryGetValue(targetPlayer.Creature, out addBlk)) blk += Math.Max(0, addBlk);
                blk += Math.Max(0, sim.SimTeamBlockGained);
            }
            int ostyHp = LearnedValueStore.GetActorOstyHp(targetPlayer, null);
            rawIncoming = (int)Math.Round(Math.Max(0.0, rawTotal));
            netIncoming = (int)Math.Max(0.0, rawTotal - blk - Math.Max(0, ostyHp));
        }

        private static bool HasTeamBlockSynergy(CombatState cs, Player actor, LearnedValueStore.SimCombatOverlay sim)
        {
            if (sim != null && (sim.SimTeamBlockGained > 0 || sim.SimBeaconOfHopeActive || sim.HasSimAllyAddedBlock)) return true;
            try
            {
                if (cs != null && cs.Players != null)
                {
                    for (int i = 0; i < cs.Players.Count; i++)
                    {
                        Player pl = cs.Players[i];
                        if (pl == null || pl.Creature == null || !pl.Creature.IsAlive) continue;
                        if (LearnedValueStore.HasPowerExact(pl.Creature, "BEACON_OF_HOPE", "BeaconOfHopePower")) return true;
                        var relics = pl.Relics;
                        if (relics != null)
                        {
                            for (int ri = 0; ri < relics.Count; ri++)
                            {
                                RelicModel rel = relics[ri];
                                if (rel != null && rel.Id != null && rel.Id.Entry != null
                                    && rel.Id.Entry.IndexOf("BEACON_OF_HOPE", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    return true;
                                }
                            }
                        }
                    }
                }
                else if (actor != null && actor.Creature != null && actor.Creature.IsAlive)
                {
                    if (LearnedValueStore.HasPowerExact(actor.Creature, "BEACON_OF_HOPE", "BeaconOfHopePower")) return true;
                }
            }
            catch { }
            return false;
        }

        public static void ExtractCoopTeamSnapshot(
            CombatState cs,
            Player actor,
            LearnedValueStore.SimCombatOverlay sim,
            bool boardCleared,
            out CoopTeamSnapshot snap)
        {
            snap = default(CoopTeamSnapshot);
            if (cs == null || cs.Players == null) return;
            double hpRatioSum = 0.0;
            double blockSum = 0.0;
            double specialSum = 0.0;
            int unendedAllyAtkCards = 0;

            for (int pi = 0; pi < cs.Players.Count; pi++)
            {
                Player pl = cs.Players[pi];
                if (pl == null || pl.Creature == null) continue;
                if (object.ReferenceEquals(pl, actor)) continue;
                bool alive = pl.Creature.IsAlive && pl.Creature.CurrentHp > 0;
                if (!alive) continue;

                snap.AliveAllies++;
                bool endedTurn = false;
                try
                {
                    if (CombatManager.Instance != null && CombatManager.Instance.IsPlayerReadyToEndTurn(pl))
                        endedTurn = true;
                }
                catch { }
                if (!endedTurn)
                {
                    snap.UnendedAllies++;
                    try
                    {
                        if (pl.PlayerCombatState != null && pl.PlayerCombatState.Hand != null && pl.PlayerCombatState.Hand.Cards != null)
                        {
                            var cards = pl.PlayerCombatState.Hand.Cards;
                            for (int hi = 0; hi < cards.Count; hi++)
                            {
                                CardModel hc = cards[hi];
                                if (hc != null && hc.Type == CardType.Attack) unendedAllyAtkCards++;
                            }
                        }
                    }
                    catch { }
                }

                float maxHp = Math.Max(1f, pl.Creature.MaxHp);
                float curHp = Math.Max(0f, pl.Creature.CurrentHp);
                hpRatioSum += curHp / maxHp;

                float allyBlk = Math.Max(0f, pl.Creature.Block);
                if (sim != null)
                {
                    int addBlk = 0;
                    if (sim.HasSimAllyAddedBlock && sim.SimAllyAddedBlock.TryGetValue(pl.Creature, out addBlk)) allyBlk += Math.Max(0, addBlk);
                    allyBlk += Math.Max(0, sim.SimTeamBlockGained);
                }
                blockSum += allyBlk;

                int ostyHp = LearnedValueStore.GetActorOstyHp(pl, null);
                int stars = LearnedValueStore.GetActorAvailableStars(pl, null);
                int orbs = 0;
                try
                {
                    if (pl.PlayerCombatState != null && pl.PlayerCombatState.OrbQueue != null && pl.PlayerCombatState.OrbQueue.Orbs != null)
                        orbs = pl.PlayerCombatState.OrbQueue.Orbs.Count;
                }
                catch { }
                specialSum += (ostyHp / 60.0) + (stars / 6.0) + (orbs / 6.0);

                if (!boardCleared)
                {
                    int rawInc, netInc;
                    EstimatePlayerIncomingAndNetDamage(cs, pl, sim, out rawInc, out netInc);
                    if (netInc > snap.AllyMaxNetIncoming) snap.AllyMaxNetIncoming = netInc;
                    if (netInc >= pl.Creature.CurrentHp && pl.Creature.CurrentHp > 0) snap.AllyLethalThreatAny = true;
                }
            }

            if (snap.AliveAllies > 0)
            {
                snap.AllyMeanHpRatio = Clamp01(hpRatioSum / snap.AliveAllies);
                snap.AllyMeanBlock = (float)(blockSum / snap.AliveAllies);
                snap.AllySpecialResourceNorm = Clamp01(specialSum);
            }
            snap.TeamBlockSynergyActive = HasTeamBlockSynergy(cs, actor, sim);

            bool anySharedDebuff = false;
            try
            {
                if (!boardCleared && cs.Enemies != null)
                {
                    for (int ei = 0; ei < cs.Enemies.Count; ei++)
                    {
                        Creature e = cs.Enemies[ei];
                        if (!LearnedValueStore.IsEnemyDebuffActiveAfterSim(cs, e, sim)) continue;
                        bool isVuln = LearnedValueStore.HasPowerEntry(e, "VULNERABLE") || (sim != null && sim.HasSimAddedVulnerable && sim.SimAddedVulnerable.Contains(e));
                        bool isWeak = LearnedValueStore.HasPowerEntry(e, "WEAK") || (sim != null && sim.HasSimAddedWeak && sim.SimAddedWeak.Contains(e));
                        int totalDoom = LearnedValueStore.GetCreatureTotalDoom(e, sim);
                        if (isVuln || isWeak || totalDoom > 0)
                        {
                            anySharedDebuff = true;
                            break;
                        }
                    }
                }
            }
            catch { }

            if (anySharedDebuff && snap.UnendedAllies > 0)
            {
                snap.SharedDebuffBurstPotential = Clamp01((0.20 * unendedAllyAtkCards) + (0.10 * snap.UnendedAllies));
            }
        }

        static float Clamp01(double v) { return v < 0.0 ? 0f : (v > 1.0 ? 1f : (float)v); }
        static float Clamp11(double v) { return v < -1.0 ? -1f : (v > 1.0 ? 1f : (float)v); }

        /// <summary>
        /// Zero-allocation forward pass over pre-packed query (numQueries * 24), key (numKeys * 24),
        /// and global context (8) buffers. Returns CrossAttnDelta in (-1, 1).
        /// Strictly returns 0.0 when unloaded or when head weights/bias are zero.
        /// </summary>
        public static double ForwardRaw(float[] queries24, int numQueries, float[] keys24, int numKeys, float[] ctx8, int actorCharIdx = 0)
        {
            if (!_loaded || _wq == null || _wRho2 == null || numQueries <= 0) return 0.0;
            EnsureBuffers();

            int nq = numQueries > MaxQueries ? MaxQueries : numQueries;
            int nk = numKeys > MaxKeys ? MaxKeys : (numKeys < 0 ? 0 : numKeys);

            // Project Queries: Q_i = W_q * q_i + b_q
            for (int qi = 0; qi < nq; qi++)
            {
                int qOff = qi * QDim;
                int pOff = qi * AttnDim;
                for (int r = 0; r < AttnDim; r++)
                {
                    double acc = _bq[r];
                    int row = r * QDim;
                    for (int c = 0; c < QDim; c++) acc += _wq[row + c] * queries24[qOff + c];
                    _qProj[pOff + r] = (float)acc;
                }
            }

            // Project Keys & Values: K_j, V_j
            for (int kj = 0; kj < nk; kj++)
            {
                int kOff = kj * KDim;
                int pOff = kj * AttnDim;
                for (int r = 0; r < AttnDim; r++)
                {
                    double accK = _bk[r];
                    double accV = _bv[r];
                    int row = r * KDim;
                    for (int c = 0; c < KDim; c++)
                    {
                        float x = keys24[kOff + c];
                        accK += _wk[row + c] * x;
                        accV += _wv[row + c] * x;
                    }
                    _kProj[pOff + r] = (float)accK;
                    _vProj[pOff + r] = (float)accV;
                }
            }

            // 2-head Scaled Dot-Product Attention for each Query token
            for (int i = 0; i < nq * AttnDim; i++) _qAttn[i] = 0f;
            if (nk > 0)
            {
                double invSqrtD = 1.0 / Math.Sqrt(HeadDim);
                for (int qi = 0; qi < nq; qi++)
                {
                    int qBase = qi * AttnDim;
                    for (int h = 0; h < Heads; h++)
                    {
                        int hdOff = h * HeadDim;
                        float maxS = -1e30f;
                        for (int kj = 0; kj < nk; kj++)
                        {
                            int kBase = kj * AttnDim + hdOff;
                            double dot = 0.0;
                            for (int d = 0; d < HeadDim; d++) dot += _qProj[qBase + hdOff + d] * _kProj[kBase + d];
                            float s = (float)(dot * invSqrtD);
                            _scores[kj] = s;
                            if (s > maxS) maxS = s;
                        }
                        double sumExp = 0.0;
                        for (int kj = 0; kj < nk; kj++)
                        {
                            double ew = Math.Exp(_scores[kj] - maxS);
                            _scores[kj] = (float)ew;
                            sumExp += ew;
                        }
                        double invSum = sumExp > 1e-12 ? (1.0 / sumExp) : (1.0 / nk);
                        for (int kj = 0; kj < nk; kj++)
                        {
                            float wt = (float)(_scores[kj] * invSum);
                            int vBase = kj * AttnDim + hdOff;
                            for (int d = 0; d < HeadDim; d++)
                            {
                                _qAttn[qBase + hdOff + d] += wt * _vProj[vBase + d];
                            }
                        }
                    }
                }
            }

            // Pool into rho_in = [attn_self (24), attn_ally_mean (24), ctx (8)]
            for (int d = 0; d < AttnDim; d++)
            {
                _rhoIn[d] = _qAttn[d];
                double allyAcc = 0.0;
                if (nq > 1)
                {
                    for (int qi = 1; qi < nq; qi++) allyAcc += _qAttn[qi * AttnDim + d];
                    allyAcc /= (nq - 1);
                }
                _rhoIn[AttnDim + d] = (float)allyAcc;
            }
            for (int c = 0; c < CtxDim; c++)
            {
                _rhoIn[AttnDim * 2 + c] = ctx8 != null && c < ctx8.Length ? ctx8[c] : 0f;
            }

            // Rho MLP: 56 -> 32 (ClipReLU 0..1) -> 1 (tanh)
            for (int r = 0; r < RhoH1; r++)
            {
                double acc = _bRho1[r];
                int row = r * RhoInDim;
                for (int c = 0; c < RhoInDim; c++) acc += _wRho1[row + c] * _rhoIn[c];
                _rhoH1[r] = acc <= 0.0 ? 0f : (acc >= 1.0 ? 1f : (float)acc);
            }

            int clsIdx = (actorCharIdx >= 0 && actorCharIdx < CharVocabSize) ? actorCharIdx : 0;
            int clsOff = clsIdx * RhoH1;
            double outRaw = _bRho2[0] + (_bRho2Cls != null ? _bRho2Cls[clsIdx] : 0f);
            for (int r = 0; r < RhoH1; r++)
            {
                double wEff = _wRho2[r] + (_wRho2Cls != null ? _wRho2Cls[clsOff + r] : 0f);
                outRaw += wEff * _rhoH1[r];
            }
            double delta = Math.Tanh(_scale * outRaw);
            if (double.IsNaN(delta) || double.IsInfinity(delta)) return 0.0;
            return delta;
        }

        static void WriteCharEmbedding(int bufBaseOffset, int charIdx)
        {
            if (_charEmb == null || charIdx < 0 || charIdx >= CharVocabSize) charIdx = 0;
            int embOff = charIdx * CharEmbDim;
            for (int k = 0; k < CharEmbDim; k++)
            {
                _queriesBuf[bufBaseOffset + QNumDim + k] = _charEmb != null ? _charEmb[embOff + k] : 0f;
            }
        }

        static void WriteMonsterEmbedding(int bufBaseOffset, int monsterIdx)
        {
            if (_monsterEmb == null || monsterIdx < 0 || monsterIdx >= _monsterVocabCount) monsterIdx = 0;
            int embOff = monsterIdx * MonsterEmbDim;
            for (int k = 0; k < MonsterEmbDim; k++)
            {
                _keysBuf[bufBaseOffset + KNumDim + k] = _monsterEmb != null && embOff + k < _monsterEmb.Length ? _monsterEmb[embOff + k] : 0f;
            }
        }

        static void AnalyzePlayerHand(
            Player p,
            HashSet<CardModel> used,
            HashSet<CardModel> discarded,
            HashSet<CardModel> exhausted,
            out int handCount,
            out int atkCount,
            out int blkCount,
            out float hasHighBurst,
            out float hasDebuff,
            out float hasAoe)
        {
            handCount = 0;
            atkCount = 0;
            blkCount = 0;
            hasHighBurst = 0f;
            hasDebuff = 0f;
            hasAoe = 0f;
            if (p == null || p.PlayerCombatState == null || p.PlayerCombatState.Hand == null || p.PlayerCombatState.Hand.Cards == null)
                return;

            var cards = p.PlayerCombatState.Hand.Cards;
            for (int i = 0; i < cards.Count; i++)
            {
                CardModel c = cards[i];
                if (c == null) continue;
                if (used != null && used.Contains(c)) continue;
                if (discarded != null && discarded.Contains(c)) continue;
                if (exhausted != null && exhausted.Contains(c)) continue;

                handCount++;
                if (c.Type == CardType.Attack)
                {
                    atkCount++;
                    double dmg = 0.0;
                    try
                    {
                        if (c.DynamicVars != null && c.DynamicVars.ContainsKey("Damage"))
                            dmg = (double)c.DynamicVars["Damage"].BaseValue;
                    }
                    catch { }
                    if (dmg >= 12.0) hasHighBurst = 1f;
                }
                if (c.GainsBlock) blkCount++;
                if (c.TargetType == TargetType.AllEnemies) hasAoe = 1f;

                string cu = c.Id != null && c.Id.Entry != null ? c.Id.Entry.ToUpperInvariant() : "";
                if (cu.Contains("BASH") || cu.Contains("NEUTRALIZE") || cu.Contains("UPPERCUT")
                    || cu.Contains("TRIP") || cu.Contains("TERROR") || cu.Contains("SHOCKWAVE")
                    || cu.Contains("CLOTHESLINE") || cu.Contains("SUCKER_PUNCH") || cu.Contains("LEG_SWEEP")
                    || cu.Contains("CRUSH_UNDER") || cu.Contains("TAG_TEAM"))
                {
                    hasDebuff = 1f;
                }
                else if (c.DynamicVars != null)
                {
                    try
                    {
                        if (c.DynamicVars.ContainsKey("VulnerablePower") || c.DynamicVars.ContainsKey("WeakPower"))
                            hasDebuff = 1f;
                    }
                    catch { }
                }
            }
        }

        public static double EvaluateCandidateResidual(
            CombatState cs,
            Player actor,
            NativeTacticalRlEngine.BeamNode node,
            out double rawDelta)
        {
            rawDelta = 0.0;
            if (IsUnknownCharacterActor(actor)) return 0.0;
            MaybeReload();
            if (!_loaded || cs == null || actor == null || node == null) return 0.0;
            EnsureBuffers();

            var sim = node.Sim;
            int nq = 0;
            int alivePlayers = 0;

            // Query 0: acting player's terminal simulated state + 8-dim Character Embedding
            if (actor.Creature != null)
            {
                int hp = Math.Max(0, actor.Creature.CurrentHp - (sim != null ? sim.SimSelfHpLossFromCards : 0));
                int maxHp = Math.Max(1, actor.Creature.MaxHp);
                int blk = Math.Max(0, actor.Creature.Block) + (sim != null ? sim.SimActorBlock : 0);
                int energy = Math.Max(0, node.Energy);
                int hCnt, aCnt, bCnt;
                float hiBurst, hasDeb, hasAoe;
                AnalyzePlayerHand(actor, node.Used,
                    sim != null ? sim.SimDiscardedCards : null,
                    sim != null ? sim.SimExhaustedCards : null,
                    out hCnt, out aCnt, out bCnt, out hiBurst, out hasDeb, out hasAoe);

                int pStr = LearnedValueStore.GetPowerAmount(actor.Creature, "STRENGTH") + (sim != null ? sim.SimStrengthDelta : 0);
                int pDex = LearnedValueStore.GetPowerAmount(actor.Creature, "DEXTERITY") + (sim != null ? sim.SimDexterityDelta : 0);
                int pFoc = LearnedValueStore.GetPowerAmount(actor.Creature, "FOCUS") + (sim != null ? sim.SimFocusDelta : 0);
                bool pWeak = LearnedValueStore.HasPowerEntry(actor.Creature, "WEAK");

                _queriesBuf[0] = 1f;
                _queriesBuf[1] = hp > 0 ? 1f : 0f;
                _queriesBuf[2] = Clamp01((double)hp / maxHp);
                _queriesBuf[3] = Clamp01(blk / 40.0);
                _queriesBuf[4] = Clamp01(energy / 6.0);
                _queriesBuf[5] = 0f; // acting player has not ended turn
                _queriesBuf[6] = Clamp01(hCnt / 10.0);
                _queriesBuf[7] = Clamp01(aCnt / 5.0);
                _queriesBuf[8] = Clamp01(bCnt / 5.0);
                _queriesBuf[9] = hiBurst;
                _queriesBuf[10] = hasDeb;
                _queriesBuf[11] = hasAoe;
                _queriesBuf[12] = Clamp11(pStr / 10.0);
                _queriesBuf[13] = Clamp11(pDex / 10.0);
                _queriesBuf[14] = Clamp11(pFoc / 10.0);
                _queriesBuf[15] = pWeak ? 1f : 0f;
                WriteCharEmbedding(0, ResolveCharacterIndex(actor));
                nq = 1;
                if (hp > 0) alivePlayers++;
            }

            // Queries 1..3: surviving teammates read directly from CombatState.Players + 8-dim Character Embedding
            if (cs.Players != null)
            {
                for (int pi = 0; pi < cs.Players.Count; pi++)
                {
                    Player mate = cs.Players[pi];
                    if (mate == null || mate == actor || mate.Creature == null) continue;
                    bool alive = mate.Creature.IsAlive && mate.Creature.CurrentHp > 0;
                    if (!alive) continue;
                    alivePlayers++;
                    if (nq >= MaxQueries) continue;

                    int mOff = nq * QDim;
                    int hp = Math.Max(0, mate.Creature.CurrentHp);
                    int maxHp = Math.Max(1, mate.Creature.MaxHp);
                    int blk = Math.Max(0, mate.Creature.Block);
                    int energy = (mate.PlayerCombatState != null) ? Math.Max(0, mate.PlayerCombatState.Energy) : 0;
                    bool endedTurn = false;
                    try
                    {
                        if (CombatManager.Instance != null && CombatManager.Instance.IsPlayerReadyToEndTurn(mate))
                            endedTurn = true;
                    }
                    catch { }

                    int hCnt, aCnt, bCnt;
                    float hiBurst, hasDeb, hasAoe;
                    AnalyzePlayerHand(mate, null, null, null, out hCnt, out aCnt, out bCnt, out hiBurst, out hasDeb, out hasAoe);

                    int mStr = LearnedValueStore.GetPowerAmount(mate.Creature, "STRENGTH");
                    int mDex = LearnedValueStore.GetPowerAmount(mate.Creature, "DEXTERITY");
                    int mFoc = LearnedValueStore.GetPowerAmount(mate.Creature, "FOCUS");
                    bool mWeak = LearnedValueStore.HasPowerEntry(mate.Creature, "WEAK");

                    _queriesBuf[mOff + 0] = 0f;
                    _queriesBuf[mOff + 1] = 1f;
                    _queriesBuf[mOff + 2] = Clamp01((double)hp / maxHp);
                    _queriesBuf[mOff + 3] = Clamp01(blk / 40.0);
                    _queriesBuf[mOff + 4] = Clamp01(energy / 6.0);
                    _queriesBuf[mOff + 5] = endedTurn ? 1f : 0f;
                    _queriesBuf[mOff + 6] = Clamp01(hCnt / 10.0);
                    _queriesBuf[mOff + 7] = Clamp01(aCnt / 5.0);
                    _queriesBuf[mOff + 8] = Clamp01(bCnt / 5.0);
                    _queriesBuf[mOff + 9] = hiBurst;
                    _queriesBuf[mOff + 10] = hasDeb;
                    _queriesBuf[mOff + 11] = hasAoe;
                    _queriesBuf[mOff + 12] = Clamp11(mStr / 10.0);
                    _queriesBuf[mOff + 13] = Clamp11(mDex / 10.0);
                    _queriesBuf[mOff + 14] = Clamp11(mFoc / 10.0);
                    _queriesBuf[mOff + 15] = mWeak ? 1f : 0f;
                    WriteCharEmbedding(mOff, ResolveCharacterIndex(mate));
                    nq++;
                }
            }

            // Key/Value Tokens (max 5): post-sequence alive enemies + 8-dim Monster ID Embedding
            int nk = 0;
            double totalIncoming = 0.0;

            if (cs.Enemies != null)
            {
                for (int ei = 0; ei < cs.Enemies.Count; ei++)
                {
                    Creature e = cs.Enemies[ei];
                    if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                    int addedSimBlk = (sim != null && sim.SimEnemyAddedBlock.ContainsKey(e)) ? sim.SimEnemyAddedBlock[e] : 0;
                    int rawBlk = Math.Max(0, e.Block + addedSimBlk)
                        + (sim != null ? LearnedValueStore.GetSimSkittishBlock(e, sim) : 0)
                        + (sim != null ? LearnedValueStore.GetSimCrabRageBlock(e, sim) : 0);
                    int extraDmg = (sim != null && sim.SimExtraDamage.ContainsKey(e)) ? sim.SimExtraDamage[e] : 0;
                    int totalDoom = LearnedValueStore.GetCreatureTotalDoom(e, sim);
                    int totalPoison = LearnedValueStore.EstimatePoisonDamageNextTurn(e, sim);

                    int absorbedBlk = Math.Min(rawBlk, extraDmg);
                    int remBlk = Math.Max(0, rawBlk - absorbedBlk);
                    int hpDmg = Math.Max(0, extraDmg - absorbedBlk);
                    int remHp = Math.Max(0, e.CurrentHp - hpDmg);
                    bool isDotKill = (remHp > 0 && remHp <= (totalDoom + totalPoison));
                    if (remHp <= 0 || isDotKill) continue;

                    bool isStunned = sim != null && sim.SimEnemyStunned.Contains(e);
                    bool existingWeak = LearnedValueStore.HasPowerEntry(e, "WEAK");
                    bool simWeak = sim != null && sim.SimAddedWeak.Contains(e) && !existingWeak;
                    int simStrGain = (sim != null && sim.SimEnemyStrengthDelta.ContainsKey(e)) ? sim.SimEnemyStrengthDelta[e] : 0;
                    int simCrabStr = sim != null ? LearnedValueStore.GetSimCrabRageStrength(e, sim) : 0;
                    bool simShrunk = sim != null && sim.SimEnemyShrunk.Contains(e);

                    double enemyInc = 0.0;
                    int enemyHits = 0;
                    if (!isStunned && e.Monster != null && e.Monster.NextMove != null && e.Monster.NextMove.Intents != null)
                    {
                        try
                        {
                            foreach (var intent in e.Monster.NextMove.Intents)
                            {
                                var ai = intent as AttackIntent;
                                if (ai == null) continue;
                                int h = Math.Max(1, ai.Repeats);
                                enemyHits += h;
                                bool baseHasWeak = existingWeak && e.CombatState != null;
                                double baseInc = LearnedValueStore.ComputeEnemyAttackIntentDamageForActor(ai, actor, cs, e, false);
                                enemyInc += LearnedValueStore.ApplyCombatAttackIntentModifiers(
                                    baseInc, h, simCrabStr + simStrGain, simWeak, existingWeak, simShrunk, false, 0, baseHasWeak);
                            }
                        }
                        catch { }
                    }
                    totalIncoming += enemyInc;

                    if (nk < MaxKeys)
                    {
                        int kOff = nk * KDim;
                        int eMaxHp = Math.Max(1, e.MaxHp);
                        bool isVuln = LearnedValueStore.HasPowerEntry(e, "VULNERABLE") || (sim != null && sim.SimAddedVulnerable.Contains(e));
                        bool isWeak = existingWeak || (sim != null && sim.SimAddedWeak.Contains(e));
                        int eStr = LearnedValueStore.GetPowerAmount(e, "STRENGTH") + simStrGain + simCrabStr;
                        int eThorns = LearnedValueStore.GetThornsAmount(e) + LearnedValueStore.GetFlameBarrierAmount(e) + LearnedValueStore.GetSharpHideAmount(e);
                        int eArt = Math.Max(0, LearnedValueStore.GetArtifactStacks(e) - (sim != null ? sim.GetSimArtifactSpent(e) : 0));
                        bool dyingSoon = (remHp <= Math.Max(1, (int)(eMaxHp * 0.20))) || ((totalDoom + totalPoison) * 2 >= remHp);
                        bool isScaling = LearnedValueStore.GetPowerAmountExact(e, "RITUAL_POWER", "RitualPower") > 0
                            || LearnedValueStore.GetPowerAmountExact(e, "TERRITORIAL_POWER", "TerritorialPower") > 0
                            || LearnedValueStore.IsPriorityFocusPower(e);

                        _keysBuf[kOff + 0] = 1f;
                        _keysBuf[kOff + 1] = Clamp01((double)remHp / eMaxHp);
                        _keysBuf[kOff + 2] = Clamp01(remHp / 150.0);
                        _keysBuf[kOff + 3] = Clamp01(remBlk / 40.0);
                        _keysBuf[kOff + 4] = Clamp01(enemyInc / 50.0);
                        _keysBuf[kOff + 5] = Clamp01(enemyHits / 5.0);
                        _keysBuf[kOff + 6] = enemyInc > 0.0 ? 1f : 0f;
                        _keysBuf[kOff + 7] = isVuln ? 1f : 0f;
                        _keysBuf[kOff + 8] = isWeak ? 1f : 0f;
                        _keysBuf[kOff + 9] = Clamp11(eStr / 10.0);
                        _keysBuf[kOff + 10] = Clamp01(totalPoison / 30.0);
                        _keysBuf[kOff + 11] = Clamp01((double)totalDoom / Math.Max(1, remHp));
                        _keysBuf[kOff + 12] = Clamp01(eThorns / 10.0);
                        _keysBuf[kOff + 13] = Clamp01(eArt / 3.0);
                        _keysBuf[kOff + 14] = dyingSoon ? 1f : 0f;
                        _keysBuf[kOff + 15] = isScaling ? 1f : 0f;
                        WriteMonsterEmbedding(kOff, ResolveMonsterIndex(e));
                        nk++;
                    }
                }
            }

            // Global context (8 dims)
            int selfBlkTotal = (actor.Creature != null ? Math.Max(0, actor.Creature.Block) : 0) + (sim != null ? sim.SimActorBlock : 0);
            int thornsSelf = sim != null ? Math.Max(0, sim.SimThornsSelfDamage) : 0;
            double selfNetLoss = Math.Max(0.0, (totalIncoming + thornsSelf) - selfBlkTotal);
            int actNum = 1;
            float isEliteOrBoss = 0f;
            try
            {
                object rs = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
                if (rs != null)
                {
                    var pAct = rs.GetType().GetProperty("Act");
                    if (pAct != null) actNum = Math.Max(1, Convert.ToInt32(pAct.GetValue(rs, null)));
                    var pRoom = rs.GetType().GetProperty("CurrentRoom");
                    object room = pRoom != null ? pRoom.GetValue(rs, null) : null;
                    if (room != null)
                    {
                        var pRt = room.GetType().GetProperty("RoomType");
                        string rt = pRt != null && pRt.GetValue(room, null) != null ? pRt.GetValue(room, null).ToString() : "";
                        if (rt.IndexOf("Elite", StringComparison.OrdinalIgnoreCase) >= 0 || rt.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0)
                            isEliteOrBoss = 1f;
                    }
                }
            }
            catch { }

            int partySize = (cs != null && cs.Players != null && cs.Players.Count >= 2) ? cs.Players.Count : 2;
            CoopTeamSnapshot coopSnap;
            ExtractCoopTeamSnapshot(cs, actor, sim, nk == 0, out coopSnap);

            _ctxBuf[0] = Clamp01(nk / 5.0);
            _ctxBuf[1] = Clamp01(alivePlayers / 4.0);
            _ctxBuf[2] = Clamp01(totalIncoming / 80.0);
            _ctxBuf[3] = Clamp01(selfNetLoss / 40.0);
            _ctxBuf[4] = nk == 0 ? 1f : 0f;
            _ctxBuf[5] = Clamp01((cs != null ? cs.RoundNumber : 1) / 12.0);
            _ctxBuf[6] = Clamp01(actNum / 3.0);
            _ctxBuf[7] = isEliteOrBoss;
            _ctxBuf[8] = DeckDeepSetsEvaluator5_195.ComputePartySizeNorm(partySize);
            _ctxBuf[9] = Clamp01(coopSnap.UnendedAllies / 3.0);
            _ctxBuf[10] = Clamp01(coopSnap.AllyMaxNetIncoming / 40.0);
            _ctxBuf[11] = coopSnap.AllyLethalThreatAny ? 1f : 0f;
            _ctxBuf[12] = coopSnap.SharedDebuffBurstPotential;
            _ctxBuf[13] = coopSnap.TeamBlockSynergyActive ? 1f : 0f;
            _ctxBuf[14] = coopSnap.AllySpecialResourceNorm;

            rawDelta = ForwardRaw(_queriesBuf, nq, _keysBuf, nk, _ctxBuf, ResolveCharacterIndex(actor));
            return GetEffectiveAlpha() * rawDelta;
        }

        internal static bool ShouldBlockPureOverblockOverride(
            bool hasRetentionOrConversionSynergy,
            double top0NetLoss,
            double candNetLoss,
            bool top0FatalSelfHarm,
            bool candFatalSelfHarm,
            double top0TotalDamage,
            double candTotalDamage,
            int top0Kills,
            int candKills,
            double top0UtilityValue,
            double candUtilityValue,
            int top0TotalBlock,
            int candTotalBlock)
        {
            if (hasRetentionOrConversionSynergy) return false;
            if (top0FatalSelfHarm || candFatalSelfHarm) return false;
            if (top0NetLoss > 0.01 || candNetLoss > 0.01) return false;
            if (candTotalDamage > top0TotalDamage + 0.01) return false;
            if (candKills > top0Kills) return false;
            if (candUtilityValue > top0UtilityValue + 0.01) return false;
            bool top0StrictlyBetter = (top0TotalDamage > candTotalDamage + 0.01)
                || (top0Kills > candKills)
                || (top0UtilityValue > candUtilityValue + 0.01);
            return top0StrictlyBetter && candTotalBlock > top0TotalBlock;
        }

        internal static double ComputeNodeNonBlockUtilityValue(LearnedValueStore.SimCombatOverlay sim)
        {
            if (sim == null) return 0.0;
            return sim.SimAllySupportValue
                + sim.SimTeamBlockGained * 1.45
                + sim.SimCardDrawValue * 3.2
                + sim.SimAddedWeak.Count * 15.0
                + sim.SimAddedVulnerable.Count * 6.0
                + sim.SimEnemyPermStrengthLoss.Count * 12.0
                + sim.SimEnemyTempStrengthLoss.Count * 6.0
                + sim.SimPowerInvestmentValue
                + sim.SimNextTurnEnergy * 4.0
                + sim.SimNextTurnDraw * 3.0
                + sim.SimNextTurnBlock * 0.9
                + sim.SimShivsCreatedThisTurn * 4.0;
        }

        public sealed class RerankTraceEntry
        {
            public int BeforeRank;
            public double BaseScore;
            public double RawDelta;
            public double WeightedResidual;
            public double FinalScore;
        }

        public sealed class RerankTraceSummary
        {
            public readonly List<RerankTraceEntry> Entries = new List<RerankTraceEntry>();
            public int WinnerBeforeRank;
            public bool BlockedByDominanceGuard;
            public string FlipReason = "agreedTop0";
            public double Alpha;
        }

        /// <summary>
        /// Reranks Top-K candidates in place according to FinalScore = NnueScore + EffectiveAlpha * CrossAttnDelta.
        /// Returns winning BeamNode. Always fail-open to index 0 (highest NnueScore) if unloaded/zero-head.
        /// </summary>
        public static NativeTacticalRlEngine.BeamNode RerankTopK(
            CombatState cs,
            Player actor,
            List<NativeTacticalRlEngine.BeamNode> candidates,
            List<double> nnueScores)
        {
            RerankTraceSummary ignored;
            return RerankTopKCore(cs, actor, candidates, nnueScores, false, out ignored);
        }

        public static NativeTacticalRlEngine.BeamNode RerankTopKWithTrace(
            CombatState cs,
            Player actor,
            List<NativeTacticalRlEngine.BeamNode> candidates,
            List<double> nnueScores,
            out RerankTraceSummary trace)
        {
            return RerankTopKCore(cs, actor, candidates, nnueScores, true, out trace);
        }

        private static NativeTacticalRlEngine.BeamNode RerankTopKCore(
            CombatState cs,
            Player actor,
            List<NativeTacticalRlEngine.BeamNode> candidates,
            List<double> nnueScores,
            bool captureTrace,
            out RerankTraceSummary trace)
        {
            trace = null;
            if (candidates == null || candidates.Count == 0) return null;
            if (IsUnknownCharacterActor(actor))
            {
                if (captureTrace)
                {
                    trace = new RerankTraceSummary
                    {
                        Alpha = GetEffectiveAlpha(),
                        WinnerBeforeRank = 0,
                        FlipReason = "skippedUnknownChar"
                    };
                }
                return candidates[0];
            }
            MaybeReload();
            if (!_loaded || !FlowCoordinator.IsHighPerformanceCombatAiEffective()) return candidates[0];

            var sw = Stopwatch.StartNew();
            int n = candidates.Count;
            int bestIdx = 0;
            double bestFinal = double.MinValue;
            double top0Raw = 0.0;
            if (captureTrace)
            {
                trace = new RerankTraceSummary { Alpha = GetEffectiveAlpha() };
            }
            for (int i = 0; i < n; i++)
            {
                double baseScore = (nnueScores != null && i < nnueScores.Count) ? nnueScores[i] : 0.0;
                double delta;
                double res = EvaluateCandidateResidual(cs, actor, candidates[i], out delta);
                if (i == 0) top0Raw = res;
                double finalScore = baseScore + res;
                if (trace != null)
                {
                    trace.Entries.Add(new RerankTraceEntry
                    {
                        BeforeRank = i,
                        BaseScore = baseScore,
                        RawDelta = delta,
                        WeightedResidual = res,
                        FinalScore = finalScore
                    });
                }
                if (i == 0 || finalScore > bestFinal)
                {
                    bestFinal = finalScore;
                    bestIdx = i;
                }
            }
            bool blockedByGuard = false;
            int preGuardBestIdx = bestIdx;
            if (bestIdx != 0 && candidates[0] != null && candidates[bestIdx] != null
                && !NativeTacticalRlEngine.HasBlockRetentionOrConversionSynergy(actor, candidates[bestIdx].Sim))
            {
                double top0Inc, top0Net, top0Dmg, candInc, candNet, candDmg;
                bool top0Fatal, candFatal;
                int top0Kills, top0Blk, candKills, candBlk;
                NativeTacticalRlEngine.ComputeActorCombatOutcomeSummary(cs, actor, candidates[0].Sim,
                    out top0Inc, out top0Net, out top0Fatal, out top0Dmg, out top0Kills, out top0Blk);
                NativeTacticalRlEngine.ComputeActorCombatOutcomeSummary(cs, actor, candidates[bestIdx].Sim,
                    out candInc, out candNet, out candFatal, out candDmg, out candKills, out candBlk);
                double top0Util = ComputeNodeNonBlockUtilityValue(candidates[0].Sim);
                double candUtil = ComputeNodeNonBlockUtilityValue(candidates[bestIdx].Sim);
                if (ShouldBlockPureOverblockOverride(
                    false,
                    top0Net, candNet,
                    top0Fatal, candFatal,
                    top0Dmg, candDmg,
                    top0Kills, candKills,
                    top0Util, candUtil,
                    top0Blk, candBlk))
                {
                    blockedByGuard = true;
                    bestIdx = 0;
                    bestFinal = ((nnueScores != null && nnueScores.Count > 0) ? nnueScores[0] : 0.0) + top0Raw;
                }
            }
            if (trace != null)
            {
                trace.WinnerBeforeRank = bestIdx;
                trace.BlockedByDominanceGuard = blockedByGuard;
                if (blockedByGuard)
                {
                    trace.FlipReason = "blockedByDominanceGuard(cand=" + preGuardBestIdx + ")";
                }
                else if (bestIdx != 0)
                {
                    trace.FlipReason = "flipped(0->" + bestIdx + ")";
                }
                else
                {
                    // Check if Reranker preferred any non-top0 candidate (higher weighted residual) yet base gap was too large
                    int bestAltByRes = -1;
                    double bestResAdv = 0.0;
                    double baseGapForAlt = 0.0;
                    for (int i = 1; i < trace.Entries.Count; i++)
                    {
                        double adv = trace.Entries[i].WeightedResidual - trace.Entries[0].WeightedResidual;
                        if (adv > bestResAdv + 0.01)
                        {
                            bestResAdv = adv;
                            bestAltByRes = i;
                            baseGapForAlt = trace.Entries[0].BaseScore - trace.Entries[i].BaseScore;
                        }
                    }
                    if (bestAltByRes > 0)
                    {
                        trace.FlipReason = string.Format(CultureInfo.InvariantCulture,
                            "gapTooLarge(alt=#{0},caAdv=+{1:F2},baseGap={2:F2})",
                            bestAltByRes, bestResAdv, baseGapForAlt);
                    }
                    else
                    {
                        trace.FlipReason = "agreedTop0";
                    }
                }
            }
            sw.Stop();
            LastRerankCallCount++;
            LastRerankTotalMs = sw.Elapsed.TotalMilliseconds;
            LastRerankSumMs += LastRerankTotalMs;
            LastTop1Delta = bestIdx == 0 ? top0Raw : (bestFinal - ((nnueScores != null && nnueScores.Count > 0) ? nnueScores[0] : 0.0));
            if (bestIdx != 0) LastRerankChangedCount++;
            if (LastRerankCallCount == 1 || (LastRerankCallCount % 25) == 0)
            {
                try
                {
                    double rate = LastRerankCallCount > 0 ? (100.0 * LastRerankChangedCount / LastRerankCallCount) : 0.0;
                    double avgMs = LastRerankCallCount > 0 ? (LastRerankSumMs / LastRerankCallCount) : 0.0;
                    BattleTraceRecorder.SafePrint(string.Format(
                        CultureInfo.InvariantCulture,
                        "[AiTeammate][CombatCrossAttn][Stats] calls={0} changed={1} rate={2:F1}% last_ms={3:F3} avg_ms={4:F3} alpha={5:F1} last_delta={6:F3}",
                        LastRerankCallCount, LastRerankChangedCount, rate, LastRerankTotalMs, avgMs, GetEffectiveAlpha(), LastTop1Delta));
                }
                catch { }
            }
            return candidates[bestIdx];
        }

        static double ReadDouble(string json, string key, double def)
        {
            string pat = "\"" + key + "\"";
            int idx = json.IndexOf(pat, StringComparison.Ordinal);
            if (idx < 0) return def;
            int c = json.IndexOf(':', idx + pat.Length);
            if (c < 0) return def;
            int s = c + 1;
            while (s < json.Length && (json[s] == ' ' || json[s] == '\t' || json[s] == '\r' || json[s] == '\n')) s++;
            int e = s;
            while (e < json.Length && (char.IsDigit(json[e]) || json[e] == '-' || json[e] == '+' || json[e] == '.' || json[e] == 'e' || json[e] == 'E')) e++;
            if (e <= s) return def;
            double v;
            return double.TryParse(json.Substring(s, e - s), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        static bool ReadStringArray(string json, string key, out string[] dst)
        {
            dst = null;
            string pat = "\"" + key + "\"";
            int idx = json.IndexOf(pat, StringComparison.Ordinal);
            if (idx < 0) return false;
            int lb = json.IndexOf('[', idx + pat.Length);
            if (lb < 0) return false;
            int rb = json.IndexOf(']', lb + 1);
            if (rb < 0) return false;
            var items = new List<string>();
            int pos = lb + 1;
            while (pos < rb)
            {
                int q1 = json.IndexOf('"', pos);
                if (q1 < 0 || q1 >= rb) break;
                int q2 = q1 + 1;
                while (q2 < rb)
                {
                    if (json[q2] == '\\' && q2 + 1 < rb) { q2 += 2; continue; }
                    if (json[q2] == '"') break;
                    q2++;
                }
                if (q2 >= rb) return false;
                items.Add(json.Substring(q1 + 1, q2 - q1 - 1));
                pos = q2 + 1;
            }
            dst = items.ToArray();
            return true;
        }

        static bool ReadArray(string json, string key, int expectedLen, out float[] dst)
        {
            dst = null;
            string pat = "\"" + key + "\"";
            int idx = json.IndexOf(pat, StringComparison.Ordinal);
            if (idx < 0) return false;
            int lb = json.IndexOf('[', idx + pat.Length);
            if (lb < 0) return false;
            int rb = json.IndexOf(']', lb + 1);
            if (rb < 0) return false;
            string body = json.Substring(lb + 1, rb - lb - 1);
            string[] parts = body.Split(',');
            if (parts.Length != expectedLen) return false;
            dst = new float[expectedLen];
            for (int i = 0; i < expectedLen; i++)
            {
                float v;
                if (!float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)
                    || float.IsNaN(v) || float.IsInfinity(v))
                {
                    dst = null;
                    return false;
                }
                dst[i] = v;
            }
            return true;
        }
    }
}
