// Directive #5.193 Task 1 - zero-dependency, allocation-free NNUE residual leaf evaluator.
//
// Network: 48 -> Linear(48->64) -> ClipReLU(0,1) -> Linear(64->32) -> ClipReLU(0,1)
//          -> Linear(32->1) -> tanh. 5,249 parameters, exported by scripts/rl_worker/train_nnue_value.py.
// Weights live at mods/AiTeammate/nnue_value_weights.json; a missing/corrupt/version-mismatched
// file disables the evaluator (returns 0.0) with ONE warning. No external ML runtime is used.

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Reflection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;

namespace AiTeammate
{
    public static class CombatNnueEvaluator5_193
    {
        public const int Version = 2;
        public const int Version3 = 3;
        public const int LegacyVersion1 = 1;
        public const int InputDim = 56;
        public const int InputDimV3 = 72;
        public const int LegacyInputDim = 48;
        public const int Hidden1 = 64;
        public const int Hidden2 = 32;
        public const int Hidden1V3 = 128;
        public const int Hidden2V3 = 64;
        public const int OutputDimV3 = 3;
        public const int WeightCount = 5249;
        public const int WeightCountV2 = 5761;
        public const int WeightCountV3 = (InputDimV3 * Hidden1V3) + Hidden1V3
            + (Hidden1V3 * Hidden1V3) + Hidden1V3
            + (Hidden1V3 * Hidden2V3) + Hidden2V3
            + (Hidden2V3 * OutputDimV3) + OutputDimV3;
        public const double MaxResidual = 15.0;
        public const float EnemyHpCapV3 = 5000f;
        public const string EnvResidualMult = "AITEAMMATE_NNUE_RESIDUAL_MULT";
        public const double MinResidualMult = 0.0;
        public const double MaxResidualMult = 5.0;

        public static readonly string[] FeatureNames = new string[]
        {
            "self_hp_ratio", "self_max_hp_norm", "self_block_norm", "self_energy_norm",
            "self_str", "self_dex", "self_focus", "self_osty_hp_norm",
            "self_osty_max_hp_norm", "self_orb_count_norm", "self_stars_norm", "self_hand_n",
            "self_draw_n", "self_discard_n", "self_exhaust_n", "self_deck_size_norm",
            "ally_alive", "ally_hp_ratio", "ally_block_norm", "team_hp_ratio",
            "team_min_hp_ratio", "party_size_norm",
            "enemies_alive_norm", "enemies_total_hp_norm", "enemy_min_hp_norm", "net_incoming_dmg_norm",
            "raw_incoming_dmg_norm", "is_lethal_incoming", "is_lethal_available", "enemy_max_str",
            "enemy_total_block_norm", "enemy_vuln_any", "enemy_weak_any", "enemy_poison_norm", "enemy_doom_ratio",
            "enemy_slippery_norm", "enemy_hive_norm", "enemy_burrowed_block_norm", "enemy_skittish_any",
            "enemy_illusion_any", "enemy_asleep_any", "enemy_hard_to_kill_any",
            "turn_norm", "act_norm", "room_is_elite", "room_is_boss", "potions_held_norm", "sim_cards_played_norm",
            "ally_max_net_incoming_norm", "ally_lethal_threat_any", "unended_allies_norm",
            "ally_mean_hp_ratio", "ally_mean_block_norm", "shared_debuff_synergy",
            "team_block_synergy_active", "ally_osty_and_special_norm"
        };

        static float[] _w1, _b1, _w2, _b2, _w3, _b3, _mean, _std;
        static float[] _v3W1, _v3B1, _v3Wr, _v3Br, _v3W2, _v3B2, _v3W3, _v3B3, _v3Mean, _v3Std, _v3HeadWeights;
        static double _alpha = 15.0, _scale = 1.0;
        static bool _loaded, _warned;
        static int _loadedVersion;
        static string _loadedPath = "";
        static string _lastLoggedEnvOverridePath = "";
        static string _lastWarnedMissingEnvPath = "";
        static double _lastLoggedResidualMult = 1.0;
        static long _lastProbeTick;
        static object _loadLock = new object();
        static long _lastWriteUtc;

        [ThreadStatic] static float[] _raw;
        [ThreadStatic] static float[] _norm;
        [ThreadStatic] static float[] _h1;
        [ThreadStatic] static float[] _h2;

        [ThreadStatic] static float[] _v3Raw;
        [ThreadStatic] static float[] _v3Norm;
        [ThreadStatic] static float[] _v3H1;
        [ThreadStatic] static float[] _v3H1Res;
        [ThreadStatic] static float[] _v3H2;

        static float[] W1 { get { if (_w1 == null) _w1 = new float[InputDim * Hidden1]; return _w1; } }
        static float[] B1 { get { if (_b1 == null) _b1 = new float[Hidden1]; return _b1; } }
        static float[] W2 { get { if (_w2 == null) _w2 = new float[Hidden2 * Hidden1]; return _w2; } }
        static float[] B2 { get { if (_b2 == null) _b2 = new float[Hidden2]; return _b2; } }
        static float[] W3 { get { if (_w3 == null) _w3 = new float[Hidden2]; return _w3; } }
        static float[] B3 { get { if (_b3 == null) _b3 = new float[1]; return _b3; } }

        static void EnsureBuffers()
        {
            if (_raw == null || _raw.Length < InputDim) _raw = new float[InputDim];
            if (_norm == null || _norm.Length < InputDim) _norm = new float[InputDim];
            if (_h1 == null) _h1 = new float[Hidden1];
            if (_h2 == null) _h2 = new float[Hidden2];
        }

        static void EnsureBuffersV3()
        {
            if (_v3Raw == null || _v3Raw.Length < InputDimV3) _v3Raw = new float[InputDimV3];
            if (_v3Norm == null || _v3Norm.Length < InputDimV3) _v3Norm = new float[InputDimV3];
            if (_v3H1 == null || _v3H1.Length < Hidden1V3) _v3H1 = new float[Hidden1V3];
            if (_v3H1Res == null || _v3H1Res.Length < Hidden1V3) _v3H1Res = new float[Hidden1V3];
            if (_v3H2 == null || _v3H2.Length < Hidden2V3) _v3H2 = new float[Hidden2V3];
        }

        static void Warn(string reason)
        {
            if (_warned) return;
            _warned = true;
            try { BattleTraceRecorder.SafePrint("[AiTeammate][NNUE] disabled fail-open reason=" + reason); }
            catch { }
        }

        /// <summary>Any rejected file disables the residual immediately; the handcrafted scorer stays intact.</summary>
        static void Disable(string reason)
        {
            _loaded = false;
            _loadedPath = "";
            Warn(reason);
        }

        public static bool IsLoaded { get { return _loaded; } }
        public static int LoadedVersion { get { return _loadedVersion; } }
        public static string LoadedPath { get { return _loadedPath; } }
        public static double LoadedAlpha { get { return _alpha; } }

        public static double ParseResidualMult(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return 1.0;
            double v;
            if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)
                || double.IsNaN(v) || double.IsInfinity(v))
            {
                return 1.0;
            }
            if (v < MinResidualMult) return MinResidualMult;
            if (v > MaxResidualMult) return MaxResidualMult;
            return v;
        }

        public static double GetResidualMult()
        {
            double m = 1.0;
            try
            {
                string raw = Environment.GetEnvironmentVariable(EnvResidualMult);
                m = ParseResidualMult(raw);
                if (Math.Abs(m - 1.0) > 1e-12 && Math.Abs(_lastLoggedResidualMult - m) > 1e-12)
                {
                    _lastLoggedResidualMult = m;
                    BattleTraceRecorder.SafePrint(string.Format(
                        CultureInfo.InvariantCulture,
                        "[AiTeammate][NNUE] override=env {0}={1:0.###}",
                        EnvResidualMult, m));
                }
            }
            catch { }
            return m;
        }

        public static void ResetOverrideLogForTest()
        {
            _lastLoggedResidualMult = 1.0;
        }

        /// <summary>Candidate paths: experimental env override -> legacy env -> assembly dllDir -> STS2_ROOT -> game root/mods/AiTeammate.</summary>
        public static string ResolveDefaultPath(string dllDirOverride, string baseDirOverride)
        {
            try
            {
                string expEnv = Environment.GetEnvironmentVariable("AITEAMMATE_NNUE_WEIGHTS_PATH");
                if (!string.IsNullOrEmpty(expEnv))
                {
                    if (File.Exists(expEnv))
                    {
                        if (!string.Equals(_lastLoggedEnvOverridePath, expEnv, StringComparison.OrdinalIgnoreCase))
                        {
                            _lastLoggedEnvOverridePath = expEnv;
                            BattleTraceRecorder.SafePrint("[AiTeammate][NNUE] override=env path=" + expEnv);
                        }
                        return expEnv;
                    }
                    if (!string.Equals(_lastWarnedMissingEnvPath, expEnv, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastWarnedMissingEnvPath = expEnv;
                        BattleTraceRecorder.SafePrint("[AiTeammate][NNUE] WARN env override=env file missing path=" + expEnv + "; falling back to default");
                    }
                }
                string env = Environment.GetEnvironmentVariable("AITEAMMATE_NNUE_PATH");
                if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
                string dllDir = dllDirOverride;
                if (string.IsNullOrEmpty(dllDir))
                {
                    try { dllDir = Path.GetDirectoryName(typeof(CombatNnueEvaluator5_193).Assembly.Location); }
                    catch { dllDir = ""; }
                }
                if (!string.IsNullOrEmpty(dllDir))
                {
                    string dllCandidate = Path.Combine(dllDir, "nnue_value_weights.json");
                    if (File.Exists(dllCandidate)) return dllCandidate;
                }
                string root = Environment.GetEnvironmentVariable("STS2_ROOT");
                if (!string.IsNullOrEmpty(root))
                {
                    string p = Path.Combine(root, "mods", "AiTeammate", "nnue_value_weights.json");
                    if (File.Exists(p)) return p;
                }
                string bd = !string.IsNullOrEmpty(baseDirOverride) ? baseDirOverride : AppDomain.CurrentDomain.BaseDirectory;
                string[] rel = new string[]
                {
                    Path.Combine("mods", "AiTeammate", "nnue_value_weights.json"),
                    Path.Combine("..", "mods", "AiTeammate", "nnue_value_weights.json"),
                    Path.Combine("..", "..", "mods", "AiTeammate", "nnue_value_weights.json"),
                    Path.Combine("..", "..", "..", "mods", "AiTeammate", "nnue_value_weights.json")
                };
                for (int i = 0; i < rel.Length; i++)
                {
                    string p = Path.GetFullPath(Path.Combine(bd, rel[i]));
                    if (File.Exists(p)) return p;
                }
            }
            catch { }
            return "";
        }

        public static string DefaultPath()
        {
            return ResolveDefaultPath(null, null);
        }

        /// <summary>Throttled hot-reload check; safe to call once per leaf evaluation.</summary>
        public static void MaybeReload()
        {
            long now = Environment.TickCount;
            if (now - _lastProbeTick < 2000 && _lastProbeTick != 0) return;
            _lastProbeTick = now;
            string p = DefaultPath();
            if (string.IsNullOrEmpty(p)) return;
            try
            {
                long w = File.GetLastWriteTimeUtc(p).Ticks;
                if (_loaded && w == _lastWriteUtc && string.Equals(p, _loadedPath, StringComparison.OrdinalIgnoreCase)) return;
                LoadFromPath(p, true);
            }
            catch { }
        }

        public static bool LoadFromPath(string path, bool force)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                if (force) Disable("missing-weights");
                return false;
            }
            lock (_loadLock)
            {
                try
                {
                    long write = File.GetLastWriteTimeUtc(path).Ticks;
                    if (!force && _loaded && write == _lastWriteUtc
                        && string.Equals(path, _loadedPath, StringComparison.OrdinalIgnoreCase)) return true;
                    string json = File.ReadAllText(path);
                    int version = ReadInt(json, "nnue_version", -1);
                    if (version == Version3)
                    {
                        float[] mn3 = ReadFloatArray(json, "mean", InputDimV3);
                        float[] sd3 = ReadFloatArray(json, "std", InputDimV3);
                        if (mn3 == null || sd3 == null) { Disable("v3-mean-std-mismatch"); return false; }
                        float[] w1_3 = ReadFloatArray(json, "w1", Hidden1V3 * InputDimV3);
                        float[] b1_3 = ReadFloatArray(json, "b1", Hidden1V3);
                        float[] wr_3 = ReadFloatArray(json, "wr", Hidden1V3 * Hidden1V3);
                        float[] br_3 = ReadFloatArray(json, "br", Hidden1V3);
                        float[] w2_3 = ReadFloatArray(json, "w2", Hidden2V3 * Hidden1V3);
                        float[] b2_3 = ReadFloatArray(json, "b2", Hidden2V3);
                        float[] w3_3 = ReadFloatArray(json, "w3", OutputDimV3 * Hidden2V3);
                        float[] b3_3 = ReadFloatArray(json, "b3", OutputDimV3);
                        if (w1_3 == null || b1_3 == null || wr_3 == null || br_3 == null
                            || w2_3 == null || b2_3 == null || w3_3 == null || b3_3 == null)
                        {
                            Disable("v3-weight-shape-mismatch");
                            return false;
                        }
                        float[] hw3;
                        if (FindKey(json, "head_weights") >= 0)
                        {
                            hw3 = ReadFloatArray(json, "head_weights", OutputDimV3);
                            if (hw3 == null) { Disable("v3-head-weights-mismatch"); return false; }
                        }
                        else
                        {
                            hw3 = new float[] { 1.0f, -1.2f, -0.35f };
                        }
                        for (int i = 0; i < InputDimV3; i++)
                        {
                            if (sd3[i] < 1e-5f) sd3[i] = 1e-4f;
                        }
                        double alpha3 = ReadDouble(json, "alpha", 15.0);
                        double scale3 = ReadDouble(json, "scale", 1.0);
                        if (double.IsNaN(alpha3) || double.IsInfinity(alpha3)
                            || double.IsNaN(scale3) || double.IsInfinity(scale3))
                        {
                            Disable("v3-alpha-scale-invalid");
                            return false;
                        }
                        _v3Mean = mn3; _v3Std = sd3;
                        _v3W1 = w1_3; _v3B1 = b1_3;
                        _v3Wr = wr_3; _v3Br = br_3;
                        _v3W2 = w2_3; _v3B2 = b2_3;
                        _v3W3 = w3_3; _v3B3 = b3_3;
                        _v3HeadWeights = hw3;
                        _alpha = alpha3;
                        _scale = scale3;
                        _loadedVersion = Version3;
                        _loaded = true;
                        _loadedPath = path;
                        _lastWriteUtc = write;
                        double resMult3 = GetResidualMult();
                        try
                        {
                            BattleTraceRecorder.SafePrint("[AiTeammate][NNUE] loaded " + path
                                + " version=" + version + " params=" + WeightCountV3
                                + (Math.Abs(resMult3 - 1.0) > 1e-12 ? string.Format(CultureInfo.InvariantCulture, " residual_mult={0:0.###}", resMult3) : ""));
                        }
                        catch (Exception logEx)
                        {
                            BattleTraceRecorder.SafePrintErr("[AiTeammate][NNUE] load log failed: " + logEx.Message);
                        }
                        return true;
                    }
                    if (version != Version && version != LegacyVersion1) { Disable("version-mismatch"); return false; }
                    int fileInputDim = (version >= Version) ? InputDim : LegacyInputDim;
                    float[] mnFile = ReadFloatArray(json, "mean", fileInputDim);
                    float[] sdFile = ReadFloatArray(json, "std", fileInputDim);
                    if (mnFile == null || sdFile == null) { Disable("mean-std-mismatch"); return false; }
                    float[] a1File = ReadFloatArray(json, "w1", fileInputDim * Hidden1);
                    float[] c1 = ReadFloatArray(json, "b1", Hidden1);
                    float[] a2 = ReadFloatArray(json, "w2", Hidden2 * Hidden1);
                    float[] c2 = ReadFloatArray(json, "b2", Hidden2);
                    float[] a3 = ReadFloatArray(json, "w3", Hidden2);
                    float[] c3 = ReadFloatArray(json, "b3", 1);
                    if (a1File == null || c1 == null || a2 == null || c2 == null || a3 == null || c3 == null)
                    { Disable("weight-shape-mismatch"); return false; }

                    float[] mn = new float[InputDim];
                    float[] sd = new float[InputDim];
                    float[] a1 = new float[InputDim * Hidden1];
                    for (int i = 0; i < InputDim; i++) sd[i] = 1.0f;
                    for (int i = 0; i < fileInputDim; i++)
                    {
                        mn[i] = mnFile[i];
                        sd[i] = (sdFile[i] > 0.0001f) ? sdFile[i] : 1.0f;
                    }
                    for (int o = 0; o < Hidden1; o++)
                    {
                        int srcOff = o * fileInputDim;
                        int dstOff = o * InputDim;
                        for (int i = 0; i < fileInputDim; i++) a1[dstOff + i] = a1File[srcOff + i];
                        for (int i = fileInputDim; i < InputDim; i++) a1[dstOff + i] = 0.0f;
                    }

                    _mean = mn; _std = sd;
                    _w1 = a1; _b1 = c1; _w2 = a2; _b2 = c2; _w3 = a3; _b3 = c3;
                    _alpha = ReadDouble(json, "alpha", 15.0);
                    _scale = ReadDouble(json, "scale", 1.0);
                    _loadedVersion = version;
                    _loaded = true;
                    _loadedPath = path;
                    _lastWriteUtc = write;
                    int pCount = (version >= Version) ? WeightCountV2 : WeightCount;
                    double resMult = GetResidualMult();
                    try { BattleTraceRecorder.SafePrint("[AiTeammate][NNUE] loaded " + path
                        + " version=" + version + " params=" + pCount
                        + (Math.Abs(resMult - 1.0) > 1e-12 ? string.Format(CultureInfo.InvariantCulture, " residual_mult={0:0.###}", resMult) : "")); }
                    catch { }
                    return true;
                }
                catch (Exception ex) { Disable("json-error:" + ex.GetType().Name); return false; }
            }
        }

        public static bool Reload()
        {
            string p = DefaultPath();
            if (string.IsNullOrEmpty(p)) { Disable("missing-weights"); return false; }
            // Non-forced: a repeated startup/settings reload with unchanged write time is a no-op.
            return LoadFromPath(p, false);
        }

        // ------------------------------------------------------------------------------------
        //  Minimal JSON reader - only flat numeric keys/arrays are needed; no external library.
        // ------------------------------------------------------------------------------------
        static int FindKey(string json, string key)
        {
            string needle = "\"" + key + "\"";
            int at = json.IndexOf(needle, StringComparison.Ordinal);
            return at < 0 ? -1 : at + needle.Length;
        }

        static int ReadInt(string json, string key, int fallback)
        {
            int at = FindKey(json, key);
            if (at < 0) return fallback;
            int c = json.IndexOf(':', at);
            if (c < 0) return fallback;
            int i = c + 1;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            int j = i;
            while (j < json.Length && (char.IsDigit(json[j]) || json[j] == '-' || json[j] == '+')) j++;
            int v;
            return int.TryParse(json.Substring(i, j - i), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        static double ReadDouble(string json, string key, double fallback)
        {
            int at = FindKey(json, key);
            if (at < 0) return fallback;
            int c = json.IndexOf(':', at);
            if (c < 0) return fallback;
            int i = c + 1;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            int j = i;
            while (j < json.Length && (char.IsDigit(json[j]) || json[j] == '-' || json[j] == '+' || json[j] == '.' || json[j] == 'e' || json[j] == 'E')) j++;
            double v;
            return double.TryParse(json.Substring(i, j - i), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        static float[] ReadFloatArray(string json, string key, int expected)
        {
            int at = FindKey(json, key);
            if (at < 0) return null;
            int open = json.IndexOf('[', at);
            if (open < 0) return null;
            int close = json.IndexOf(']', open + 1);
            if (close < 0) return null;
            string body = json.Substring(open + 1, close - open - 1);
            string[] parts = body.Split(',');
            if (parts.Length != expected) return null;
            float[] arr = new float[expected];
            for (int i = 0; i < expected; i++)
            {
                float v;
                if (!float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return null;
                if (float.IsNaN(v) || float.IsInfinity(v)) return null;
                arr[i] = v;
            }
            return arr;
        }

        // ------------------------------------------------------------------------------------
        //  Forward pass. `input` is ALREADY normalised; zero heap allocation in the hot path.
        // ------------------------------------------------------------------------------------
        public static bool ForwardNormalized(float[] input, out double value)
        {
            value = 0.0;
            int minReq = (_loadedVersion >= Version) ? InputDim : LegacyInputDim;
            if (!_loaded || input == null || input.Length < minReq) return false;
            EnsureBuffers();
            int activeLim = Math.Min(input.Length, InputDim);
            try
            {
                for (int o = 0; o < Hidden1; o++)
                {
                    float acc = B1[o];
                    int baseAt = o * InputDim;
                    for (int i = 0; i < activeLim; i++) acc += W1[baseAt + i] * input[i];
                    _h1[o] = acc < 0f ? 0f : (acc > 1f ? 1f : acc);
                }
                for (int o = 0; o < Hidden2; o++)
                {
                    float acc = B2[o];
                    int baseAt = o * Hidden1;
                    for (int i = 0; i < Hidden1; i++) acc += W2[baseAt + i] * _h1[i];
                    _h2[o] = acc < 0f ? 0f : (acc > 1f ? 1f : acc);
                }
                float last = B3[0];
                for (int i = 0; i < Hidden2; i++) last += W3[i] * _h2[i];
                double v = Math.Tanh((double)last);
                if (double.IsNaN(v) || double.IsInfinity(v)) { Warn("nan-inference"); return false; }
                value = v;
                return true;
            }
            catch (Exception ex) { Warn("inference-error:" + ex.GetType().Name); return false; }
        }

        public static bool ForwardRaw(float[] raw, out double value)
        {
            value = 0.0;
            if (_loadedVersion == Version3)
            {
                double pWin, hpLoss, remTurns;
                return ForwardRawV3(raw, out value, out pWin, out hpLoss, out remTurns);
            }
            int minReq = (_loadedVersion >= Version) ? InputDim : LegacyInputDim;
            if (!_loaded || raw == null || raw.Length < minReq) return false;
            EnsureBuffers();
            int activeLim = Math.Min(raw.Length, InputDim);
            for (int i = 0; i < InputDim; i++)
            {
                float rv = (i < activeLim) ? raw[i] : 0f;
                float x = (rv - _mean[i]) / _std[i];
                _norm[i] = x < -5f ? -5f : (x > 5f ? 5f : x);
                if (float.IsNaN(_norm[i])) { Warn("nan-feature"); return false; }
            }
            return ForwardNormalized(_norm, out value);
        }

        // ------------------------------------------------------------------------------------
        //  v3 72-dim residual MLP forward pass (72 -> 128 + res(128->128) -> 64 -> 3 heads).
        //  Zero heap allocation in the hot path via [ThreadStatic] buffers.
        // ------------------------------------------------------------------------------------
        public static bool ForwardRawV3(float[] raw72, out double combined, out double pWin, out double hpLossHat, out double remTurnsHat)
        {
            combined = 0.0;
            pWin = 0.5;
            hpLossHat = 0.0;
            remTurnsHat = 0.0;
            if (!_loaded || _loadedVersion != Version3 || raw72 == null || raw72.Length < InputDimV3) return false;
            if (_v3Mean == null || _v3Std == null || _v3W1 == null || _v3B1 == null
                || _v3Wr == null || _v3Br == null || _v3W2 == null || _v3B2 == null
                || _v3W3 == null || _v3B3 == null || _v3HeadWeights == null)
            {
                return false;
            }
            EnsureBuffersV3();
            try
            {
                for (int i = 0; i < InputDimV3; i++)
                {
                    float rv = raw72[i];
                    if (float.IsNaN(rv) || float.IsInfinity(rv)) { Warn("v3-nan-feature"); return false; }
                    float x = (rv - _v3Mean[i]) / _v3Std[i];
                    _v3Norm[i] = x < -5f ? -5f : (x > 5f ? 5f : x);
                }

                // Linear1 (72 -> 128) + ClipReLU(0, 1)
                for (int o = 0; o < Hidden1V3; o++)
                {
                    float acc = _v3B1[o];
                    int baseAt = o * InputDimV3;
                    for (int i = 0; i < InputDimV3; i++) acc += _v3W1[baseAt + i] * _v3Norm[i];
                    _v3H1[o] = acc < 0f ? 0f : (acc > 1f ? 1f : acc);
                }

                // ResLinear (128 -> 128): h1_res = ClipReLU(h1 + ResLinear(h1), 0, 1)
                for (int o = 0; o < Hidden1V3; o++)
                {
                    float acc = _v3Br[o];
                    int baseAt = o * Hidden1V3;
                    for (int i = 0; i < Hidden1V3; i++) acc += _v3Wr[baseAt + i] * _v3H1[i];
                    float sum = _v3H1[o] + acc;
                    _v3H1Res[o] = sum < 0f ? 0f : (sum > 1f ? 1f : sum);
                }

                // Linear2 (128 -> 64) + ClipReLU(0, 1)
                for (int o = 0; o < Hidden2V3; o++)
                {
                    float acc = _v3B2[o];
                    int baseAt = o * Hidden1V3;
                    for (int i = 0; i < Hidden1V3; i++) acc += _v3W2[baseAt + i] * _v3H1Res[i];
                    _v3H2[o] = acc < 0f ? 0f : (acc > 1f ? 1f : acc);
                }

                // Linear3 (64 -> 3)
                double winLogit = _v3B3[0];
                double hpLossRaw = _v3B3[1];
                double remTurnsRaw = _v3B3[2];
                for (int i = 0; i < Hidden2V3; i++)
                {
                    float h = _v3H2[i];
                    winLogit += _v3W3[i] * h;
                    hpLossRaw += _v3W3[Hidden2V3 + i] * h;
                    remTurnsRaw += _v3W3[(2 * Hidden2V3) + i] * h;
                }

                double clampedLogit = winLogit < -20.0 ? -20.0 : (winLogit > 20.0 ? 20.0 : winLogit);
                double pw = 1.0 / (1.0 + Math.Exp(-clampedLogit));
                double hl = hpLossRaw < 0.0 ? 0.0 : (hpLossRaw > 2.0 ? 2.0 : hpLossRaw);
                double rt = remTurnsRaw < 0.0 ? 0.0 : (remTurnsRaw > 2.0 ? 2.0 : remTurnsRaw);
                double lin = _v3HeadWeights[0] * (2.0 * pw - 1.0)
                    + _v3HeadWeights[1] * hl
                    + _v3HeadWeights[2] * rt;
                double comb = Math.Tanh(lin);
                if (double.IsNaN(comb) || double.IsInfinity(comb)) { Warn("v3-nan-inference"); return false; }

                pWin = pw;
                hpLossHat = hl;
                remTurnsHat = rt;
                combined = comb;
                return true;
            }
            catch (Exception ex)
            {
                Warn("v3-inference-error:" + ex.GetType().Name);
                return false;
            }
        }

        // ------------------------------------------------------------------------------------
        //  56-dim feature extraction (0..47 legacy v1, 48..55 v2 multiplayer coop).
        // ------------------------------------------------------------------------------------
        public static void ExtractFeatures(CombatState cs, Player actor, LearnedValueStore.SimCombatOverlay sim,
            int energy, double netIncoming, double rawIncoming, bool boardCleared, bool killAvailable, float[] dst)
        {
            if (dst == null || dst.Length < LegacyInputDim) return;
            int writeDim = Math.Min(dst.Length, InputDim);
            for (int i = 0; i < writeDim; i++) dst[i] = 0f;
            int party = 0, allyAlive = 0;
            float allyHp = 0f, allyMax = 1f, allyBlock = 0f;
            float selfHp = 0f, selfMax = 1f, selfBlock = 0f;
            int hand = 0, draw = 0, disc = 0, exh = 0, deck = 0, potions = 0;
            int turn = 1, played = 0;
            try
            {
                if (actor != null)
                {
                    if (actor.Creature != null)
                    {
                        selfMax = Math.Max(1f, actor.Creature.MaxHp);
                        selfHp = Math.Max(0f, actor.Creature.CurrentHp);
                        selfBlock = Math.Max(0f, actor.Creature.Block);
                    }
                    if (sim != null) selfBlock += Math.Max(0, sim.SimActorBlock);
                    if (actor.PlayerCombatState != null)
                    {
                        var pcs = actor.PlayerCombatState;
                        if (pcs.Hand != null && pcs.Hand.Cards != null) hand = pcs.Hand.Cards.Count;
                        if (pcs.DrawPile != null && pcs.DrawPile.Cards != null) draw = pcs.DrawPile.Cards.Count;
                        if (pcs.DiscardPile != null && pcs.DiscardPile.Cards != null) disc = pcs.DiscardPile.Cards.Count;
                        if (pcs.ExhaustPile != null && pcs.ExhaustPile.Cards != null) exh = pcs.ExhaustPile.Cards.Count;
                        turn = Math.Max(1, pcs.TurnNumber);
                        if (pcs.OrbQueue != null && pcs.OrbQueue.Orbs != null) dst[9] = pcs.OrbQueue.Orbs.Count;
                    }
                    if (actor.Deck != null && actor.Deck.Cards != null) deck = actor.Deck.Cards.Count;
                    if (actor.PotionSlots != null) potions = actor.PotionSlots.Count;
                    if (sim != null) played = Math.Max(0, sim.SimCardsPlayedThisTurn);
                }
            }
            catch { }
            if (cs != null && cs.Players != null)
            {
                party = cs.Players.Count;
                float teamHp = 0f, teamMax = 0f, minRatio = 1f;
                for (int i = 0; i < cs.Players.Count; i++)
                {
                    Player pl = cs.Players[i];
                    if (pl == null || pl.Creature == null) continue;
                    float mx = Math.Max(1f, pl.Creature.MaxHp);
                    float hp = Math.Max(0f, pl.Creature.CurrentHp);
                    teamHp += hp; teamMax += mx;
                    if (mx > 0) minRatio = Math.Min(minRatio, hp / mx);
                    if (object.ReferenceEquals(pl, actor)) continue;
                    if (pl.Creature.IsAlive && hp > 0f)
                    {
                        allyAlive = 1;
                        allyHp = hp; allyMax = mx;
                        allyBlock = Math.Max(0f, pl.Creature.Block);
                        if (sim != null)
                        {
                            int add = 0;
                            if (sim.HasSimAllyAddedBlock && sim.SimAllyAddedBlock.TryGetValue(pl.Creature, out add)) allyBlock += Math.Max(0, add);
                            allyBlock += Math.Max(0, sim.SimTeamBlockGained);
                        }
                    }
                }
                dst[19] = teamMax > 0f ? teamHp / teamMax : 0f;
                dst[20] = minRatio;
            }
            float enemiesAlive = 0f, enemyHp = 0f, enemyBlock = 0f, maxStr = 0f, poison = 0f, doom = 0f, minHp = 0f;
            int vuln = 0, weak = 0, slippery = 0, hive = 0, burrowBlock = 0, skittish = 0, illusion = 0, asleep = 0, hard = 0;
            try
            {
                if (cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;
                        enemiesAlive++;
                        enemyHp += Math.Max(0, e.CurrentHp);
                        if (minHp <= 0f || e.CurrentHp < minHp) minHp = Math.Max(0, e.CurrentHp);
                        int b = Math.Max(0, e.Block);
                        int add = 0, dealt = 0;
                        if (sim != null)
                        {
                            if (sim.SimEnemyAddedBlock.TryGetValue(e, out add)) b += add;
                            if (sim.SimExtraDamage.TryGetValue(e, out dealt)) b -= dealt;
                        }
                        enemyBlock += Math.Max(0, b);
                        int str = LearnedValueStore.GetPowerAmount(e, "STRENGTH") + LearnedValueStore.GetPowerAmount(e, "STR");
                        if (sim != null)
                        {
                            int sd = 0;
                            if (sim.SimEnemyStrengthDelta.TryGetValue(e, out sd)) str += sd;
                        }
                        if (str > maxStr) maxStr = str;
                        if (LearnedValueStore.HasPowerExact(e, "VULNERABLE", "VulnerablePower")) vuln = 1;
                        if (LearnedValueStore.HasPowerExact(e, "WEAK", "WeakPower")) weak = 1;
                        if (LearnedValueStore.HasPowerExact(e, "SKITTISH_POWER", "SkittishPower")) skittish = 1;
                        if (LearnedValueStore.HasPowerExact(e, "ILLUSION_POWER", "IllusionPower")) illusion = 1;
                        if (LearnedValueStore.HasPowerExact(e, "ASLEEP_POWER", "AsleepPower")) asleep = 1;
                        if (LearnedValueStore.HasPowerExact(e, "HARD_TO_KILL_POWER", "HardToKillPower")) hard = 1;
                        if (LearnedValueStore.HasPowerExact(e, "BURROWED_POWER", "BurrowedPower")) burrowBlock += Math.Max(0, b);
                        slippery = Math.Max(slippery, LearnedValueStore.GetSlipperyStacks(e, sim));
                        hive = Math.Max(hive, LearnedValueStore.GetPowerAmountExact(e, "PERSONAL_HIVE_POWER", "PersonalHivePower"));
                        poison += Math.Max(0, LearnedValueStore.EstimatePoisonDamageNextTurn(e, sim));
                        doom += Math.Max(0, LearnedValueStore.GetCreatureTotalDoom(e, sim));
                    }
                }
            }
            catch { }
            int act;
            float roomElite = 0f, roomBoss = 0f;
            var rcNnue = LearnedValueStore.GetActiveBeamRootCache(cs);
            if (rcNnue != null && rcNnue.HasNnueRoomInfo)
            {
                act = rcNnue.NnueAct;
                roomElite = rcNnue.NnueRoomElite;
                roomBoss = rcNnue.NnueRoomBoss;
            }
            else
            {
                act = ReadAct();
                ReadRoomFlags(ref roomElite, ref roomBoss);
            }

            dst[0] = selfMax > 0f ? selfHp / selfMax : 0f;
            dst[1] = selfMax / 100f;
            dst[2] = selfBlock / 60f;
            dst[3] = (float)Math.Max(0, energy) / 6f;
            try
            {
                if (actor != null && actor.Creature != null)
                {
                    dst[4] = LearnedValueStore.GetPowerAmount(actor.Creature, "STRENGTH") + (sim != null ? sim.SimStrengthDelta : 0);
                    dst[5] = LearnedValueStore.GetPowerAmount(actor.Creature, "DEXTERITY") + (sim != null ? sim.SimDexterityDelta : 0);
                    dst[6] = LearnedValueStore.GetPowerAmount(actor.Creature, "FOCUS") + (sim != null ? sim.SimFocusDelta : 0);
                }
            }
            catch { }
            dst[7] = LearnedValueStore.GetActorOstyHp(actor, sim) / 60f;
            dst[8] = LearnedValueStore.GetActorOstyMaxHp(actor, sim) / 60f;
            dst[9] = dst[9] / 6f;
            dst[10] = LearnedValueStore.GetActorAvailableStars(actor, sim) / 6f;
            dst[11] = hand / 10f;
            dst[12] = draw / 30f;
            dst[13] = disc / 30f;
            dst[14] = exh / 20f;
            dst[15] = deck / 30f;
            dst[16] = allyAlive;
            dst[17] = allyAlive > 0 ? allyHp / Math.Max(1f, allyMax) : 0f;
            dst[18] = allyBlock / 60f;
            dst[21] = party / 2f;
            dst[22] = enemiesAlive / 4f;
            dst[23] = enemyHp / 200f;
            dst[24] = minHp / 100f;
            dst[25] = (float)Math.Max(0.0, netIncoming) / 60f;
            dst[26] = (float)Math.Max(0.0, rawIncoming) / 60f;
            dst[27] = (!boardCleared && netIncoming >= selfHp && selfHp > 0f) ? 1f : 0f;
            dst[28] = killAvailable || boardCleared ? 1f : 0f;
            dst[29] = maxStr / 20f;
            dst[30] = enemyBlock / 80f;
            dst[31] = vuln;
            dst[32] = weak;
            dst[33] = poison / 40f;
            dst[34] = enemyHp > 0f ? doom / enemyHp : 0f;
            dst[35] = slippery / 10f;
            dst[36] = hive / 5f;
            dst[37] = burrowBlock / 80f;
            dst[38] = skittish;
            dst[39] = illusion;
            dst[40] = asleep;
            dst[41] = hard;
            dst[42] = turn / 15f;
            dst[43] = act / 3f;
            dst[44] = roomElite;
            dst[45] = roomBoss;
            dst[46] = potions / 5f;
            dst[47] = played / 12f;

            if (writeDim >= InputDim)
            {
                CombatCrossAttnReranker5_226.CoopTeamSnapshot coopSnap;
                CombatCrossAttnReranker5_226.ExtractCoopTeamSnapshot(cs, actor, sim, boardCleared, out coopSnap);
                dst[48] = (float)Math.Max(0.0, coopSnap.AllyMaxNetIncoming / 60.0);
                dst[49] = coopSnap.AllyLethalThreatAny ? 1f : 0f;
                dst[50] = (float)(coopSnap.UnendedAllies / 3.0);
                dst[51] = coopSnap.AllyMeanHpRatio;
                dst[52] = coopSnap.AllyMeanBlock / 60f;
                dst[53] = coopSnap.SharedDebuffBurstPotential;
                dst[54] = coopSnap.TeamBlockSynergyActive ? 1f : 0f;
                dst[55] = coopSnap.AllySpecialResourceNorm;
            }
        }

        // ------------------------------------------------------------------------------------
        //  72-dim feature extraction for v3 (0..55 identical to ExtractFeatures, 56..71 4P cross-turn).
        //  Zero reflection, zero heap allocation; 100% reconstructible from CoopValueSampleExporter6_0 JSONL.
        // ------------------------------------------------------------------------------------
        public static void ExtractFeaturesV3(CombatState cs, Player actor, LearnedValueStore.SimCombatOverlay sim,
            int energy, double netIncoming, double rawIncoming, bool boardCleared, bool killAvailable, float[] dst)
        {
            if (dst == null || dst.Length < InputDimV3) return;
            ExtractFeatures(cs, actor, sim, energy, netIncoming, rawIncoming, boardCleared, killAvailable, dst);
            for (int i = InputDim; i < InputDimV3; i++) dst[i] = 0f;

            int partySize = 0;
            int aliveCount = 0;
            int below50Count = 0;
            int below35Count = 0;
            int lethalCount = 0;
            float min1 = 2.0f;
            float min2 = 2.0f;
            float teamNetInc = 0f;
            float teamRawInc = 0f;
            float teamBlock = 0f;
            float teamScaling = 0f;
            int teamPotions = 0;
            bool actorAlive = false;
            float actorHpRatio = 2.0f;
            float actorFinalBlock = 0f;
            float actorFinalRawInc = boardCleared ? 0f : (float)Math.Max(0.0, rawIncoming);

            if (sim != null && sim.SimSelfHpLossFromCards > 0 && actor != null && actor.Creature != null)
            {
                float selfMaxHp = Math.Max(1f, (float)actor.Creature.MaxHp);
                float simSelfHp = Math.Max(0f, (float)(actor.Creature.CurrentHp - sim.SimSelfHpLossFromCards));
                float simSelfRatio = simSelfHp / selfMaxHp;
                if (simSelfRatio < 0f) simSelfRatio = 0f;
                if (simSelfRatio > 1f) simSelfRatio = 1f;
                dst[0] = simSelfRatio;
            }

            try
            {
                if (cs != null && cs.Players != null)
                {
                    partySize = cs.Players.Count;
                    for (int i = 0; i < partySize; i++)
                    {
                        Player pl = cs.Players[i];
                        if (pl == null || pl.Creature == null) continue;
                        int hp = Math.Max(0, pl.Creature.CurrentHp);
                        if (!pl.Creature.IsAlive || hp <= 0) continue;

                        bool isActor = object.ReferenceEquals(pl, actor);
                        if (isActor && sim != null && sim.SimSelfHpLossFromCards > 0)
                        {
                            hp = Math.Max(0, hp - sim.SimSelfHpLossFromCards);
                        }

                        int maxHp = Math.Max(1, pl.Creature.MaxHp);
                        float hpRatio = (float)hp / (float)maxHp;
                        if (hpRatio < 0f) hpRatio = 0f;
                        if (hpRatio > 1f) hpRatio = 1f;

                        aliveCount++;
                        if (hpRatio <= min1)
                        {
                            min2 = min1;
                            min1 = hpRatio;
                        }
                        else if (hpRatio < min2)
                        {
                            min2 = hpRatio;
                        }
                        if (hpRatio < 0.5f) below50Count++;
                        if (hpRatio < 0.35f) below35Count++;

                        float blk = Math.Max(0f, pl.Creature.Block);
                        if (isActor)
                        {
                            if (sim != null) blk += Math.Max(0, sim.SimActorBlock);
                            actorAlive = true;
                            actorHpRatio = hpRatio;
                            actorFinalBlock = blk;
                        }
                        else if (sim != null)
                        {
                            int addBlk = 0;
                            if (sim.HasSimAllyAddedBlock && sim.SimAllyAddedBlock.TryGetValue(pl.Creature, out addBlk))
                            {
                                blk += Math.Max(0, addBlk);
                            }
                            blk += Math.Max(0, sim.SimTeamBlockGained);
                        }
                        teamBlock += blk;

                        float pRaw = 0f;
                        float pNet = 0f;
                        if (!boardCleared)
                        {
                            if (isActor)
                            {
                                pRaw = (float)Math.Max(0.0, rawIncoming);
                                pNet = (float)Math.Max(0.0, netIncoming);
                            }
                            else
                            {
                                int rawI = 0;
                                int netI = 0;
                                CombatCrossAttnReranker5_226.EstimatePlayerIncomingAndNetDamage(cs, pl, sim, out rawI, out netI);
                                pRaw = Math.Max(0f, rawI);
                                pNet = Math.Max(0f, netI);
                            }
                        }
                        teamRawInc += pRaw;
                        teamNetInc += pNet;
                        if (!boardCleared && pNet >= hp) lethalCount++;

                        int pStr = LearnedValueStore.GetPowerAmount(pl.Creature, "STRENGTH");
                        int pDex = LearnedValueStore.GetPowerAmount(pl.Creature, "DEXTERITY");
                        int pFoc = LearnedValueStore.GetPowerAmount(pl.Creature, "FOCUS");
                        if (isActor && sim != null)
                        {
                            pStr += sim.SimStrengthDelta;
                            pDex += sim.SimDexterityDelta;
                            pFoc += sim.SimFocusDelta;
                        }
                        teamScaling += (pStr + pDex + pFoc);

                        if (pl.PotionSlots != null)
                        {
                            for (int pi = 0; pi < pl.PotionSlots.Count; pi++)
                            {
                                if (pl.PotionSlots[pi] != null) teamPotions++;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][NNUE] ExtractFeaturesV3 ally pass failed: " + ex.Message);
            }

            float simEnemiesAlive = 0f;
            float enemyTotalHp = 0f;
            float enemyTotalMaxHp = 0f;
            float simMinHp = 0f;
            int simVuln = 0;
            int simWeak = 0;
            int enemyReviveOrPhase = 0;
            float enemyTotalPoison = 0f;
            float enemyTotalDoom = 0f;
            int enemyAttackHits = 0;

            try
            {
                if (!boardCleared && cs != null && cs.Enemies != null)
                {
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature e = cs.Enemies[i];
                        if (e == null || !e.IsAlive || e.CurrentHp <= 0) continue;

                        bool hasRevive = CoopIntentBlackboard5_320.HasReviveOrMultiPhaseProtection(e);
                        int eHp = Math.Max(0, e.CurrentHp);
                        int eMaxHp = Math.Max(0, e.MaxHp);
                        if (sim != null)
                        {
                            int blk = Math.Max(0, e.Block);
                            int addBlk = 0;
                            if (sim.HasSimEnemyAddedBlock && sim.SimEnemyAddedBlock.TryGetValue(e, out addBlk))
                            {
                                blk += Math.Max(0, addBlk);
                            }
                            int dealt = 0;
                            if (sim.HasSimExtraDamage && sim.SimExtraDamage.TryGetValue(e, out dealt))
                            {
                                int penDmg = Math.Max(0, dealt - blk);
                                eHp -= penDmg;
                            }
                            if (!hasRevive && eHp <= 0) continue;
                            if (eHp < 0) eHp = 0;
                        }

                        float clampedHp = Math.Min(EnemyHpCapV3, (float)eHp);
                        float clampedMaxHp = Math.Min(EnemyHpCapV3, (float)eMaxHp);

                        simEnemiesAlive += 1f;
                        enemyTotalHp += clampedHp;
                        enemyTotalMaxHp += clampedMaxHp;
                        if (simMinHp <= 0f || clampedHp < simMinHp) simMinHp = clampedHp;

                        if (LearnedValueStore.HasPowerExact(e, "VULNERABLE", "VulnerablePower")
                            || (sim != null && sim.HasSimAddedVulnerable && sim.SimAddedVulnerable.Contains(e)))
                        {
                            simVuln = 1;
                        }
                        if (LearnedValueStore.HasPowerExact(e, "WEAK", "WeakPower")
                            || (sim != null && sim.HasSimAddedWeak && sim.SimAddedWeak.Contains(e)))
                        {
                            simWeak = 1;
                        }

                        if (hasRevive) enemyReviveOrPhase++;
                        enemyTotalPoison += Math.Max(0, LearnedValueStore.EstimatePoisonDamageNextTurn(e, sim));
                        enemyTotalDoom += Math.Max(0f, (float)Math.Round((double)LearnedValueStore.GetCreatureTotalDoom(e, sim)));

                        if (e.Monster != null && e.Monster.NextMove != null && e.Monster.NextMove.Intents != null)
                        {
                            for (int ii = 0; ii < e.Monster.NextMove.Intents.Count; ii++)
                            {
                                AttackIntent ai = e.Monster.NextMove.Intents[ii] as AttackIntent;
                                if (ai == null) continue;
                                enemyAttackHits += Math.Max(1, ai.Repeats);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][NNUE] ExtractFeaturesV3 enemy pass failed: " + ex.Message);
            }

            dst[22] = simEnemiesAlive / 4f;
            dst[23] = Math.Min(enemyTotalHp / 200f, EnemyHpCapV3 / 200f);
            dst[24] = Math.Min(simMinHp / 100f, EnemyHpCapV3 / 100f);
            dst[31] = simVuln;
            dst[32] = simWeak;

            float secondMin = 0f;
            if (aliveCount == 1) secondMin = min1;
            else if (aliveCount >= 2) secondMin = min2;

            float invAlive = aliveCount > 0 ? (1.0f / (float)aliveCount) : 0f;
            float enemyHpRatio = enemyTotalMaxHp > 0f ? (enemyTotalHp / enemyTotalMaxHp) : 0f;
            if (enemyHpRatio < 0f) enemyHpRatio = 0f;
            if (enemyHpRatio > 1f) enemyHpRatio = 1f;

            float dotRatio = (enemyTotalHp > 0f) ? ((enemyTotalPoison + enemyTotalDoom) / Math.Max(1f, enemyTotalHp)) : 0f;
            if (dotRatio < 0f) dotRatio = 0f;
            if (dotRatio > 2f) dotRatio = 2f;

            float teamBlkRatio = teamBlock / Math.Max(1f, teamRawInc);
            if (teamBlkRatio < 0f) teamBlkRatio = 0f;
            if (teamBlkRatio > 2f) teamBlkRatio = 2f;

            float actorBlkRatio = actorFinalBlock / Math.Max(1f, actorFinalRawInc);
            if (actorBlkRatio < 0f) actorBlkRatio = 0f;
            if (actorBlkRatio > 2f) actorBlkRatio = 2f;

            dst[56] = secondMin;
            dst[57] = below50Count * invAlive;
            dst[58] = below35Count * invAlive;
            dst[59] = teamNetInc / 100f;
            dst[60] = lethalCount * invAlive;
            dst[61] = enemyTotalMaxHp / 500f;
            dst[62] = enemyHpRatio;
            dst[63] = enemyReviveOrPhase / 4f;
            dst[64] = dotRatio;
            dst[65] = teamScaling / 20f;
            dst[66] = teamBlkRatio;
            dst[67] = (float)aliveCount / (float)Math.Max(1, partySize);
            dst[68] = (actorAlive && aliveCount > 0 && actorHpRatio <= min1 + 1e-6f) ? 1f : 0f;
            dst[69] = enemyAttackHits / 12f;
            dst[70] = teamPotions / 12f;
            dst[71] = actorBlkRatio;
        }

        private static readonly ConcurrentDictionary<Type, PropertyInfo> _actPropCache = new ConcurrentDictionary<Type, PropertyInfo>();
        private static readonly ConcurrentDictionary<Type, PropertyInfo> _currentRoomPropCache = new ConcurrentDictionary<Type, PropertyInfo>();
        private static readonly ConcurrentDictionary<Type, PropertyInfo> _roomTypePropCache = new ConcurrentDictionary<Type, PropertyInfo>();
        private static readonly ConcurrentDictionary<Type, PropertyInfo> _encounterPropCache = new ConcurrentDictionary<Type, PropertyInfo>();
        private static readonly ConcurrentDictionary<Type, PropertyInfo> _encRoomTypePropCache = new ConcurrentDictionary<Type, PropertyInfo>();
        private static readonly ConcurrentDictionary<Type, PropertyInfo> _encIdPropCache = new ConcurrentDictionary<Type, PropertyInfo>();

        static PropertyInfo GetCachedProp(ConcurrentDictionary<Type, PropertyInfo> cache, Type t, string propName)
        {
            if (t == null) return null;
            PropertyInfo prop;
            if (cache.TryGetValue(t, out prop)) return prop;
            prop = t.GetProperty(propName);
            cache[t] = prop;
            return prop;
        }

        internal static int ReadActFromRunState(object rs)
        {
            try
            {
                if (rs == null) return 0;
                PropertyInfo p = GetCachedProp(_actPropCache, rs.GetType(), "Act");
                if (p != null) return Convert.ToInt32(p.GetValue(rs, null));
            }
            catch { }
            return 0;
        }

        internal static void ReadRoomFlagsFromRunState(object rs, ref float elite, ref float boss)
        {
            try
            {
                if (rs == null) return;
                PropertyInfo rp = GetCachedProp(_currentRoomPropCache, rs.GetType(), "CurrentRoom");
                object room = rp != null ? rp.GetValue(rs, null) : null;
                if (room == null) return;
                PropertyInfo tp = GetCachedProp(_roomTypePropCache, room.GetType(), "RoomType");
                object roomTypeVal = tp != null ? tp.GetValue(room, null) : null;
                string s = roomTypeVal != null ? roomTypeVal.ToString() : "";
                if (s.IndexOf("Elite", StringComparison.OrdinalIgnoreCase) >= 0) elite = 1f;
                if (s.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0) boss = 1f;
                if (elite < 0.5f && boss < 0.5f)
                {
                    PropertyInfo ep = GetCachedProp(_encounterPropCache, room.GetType(), "Encounter");
                    object enc = ep != null ? ep.GetValue(room, null) : null;
                    if (enc != null)
                    {
                        Type encType = enc.GetType();
                        PropertyInfo etp = GetCachedProp(_encRoomTypePropCache, encType, "RoomType");
                        object etVal = etp != null ? etp.GetValue(enc, null) : null;
                        string ets = etVal != null ? etVal.ToString() : "";
                        PropertyInfo eip = GetCachedProp(_encIdPropCache, encType, "Id");
                        object eiVal = eip != null ? eip.GetValue(enc, null) : null;
                        string eis = eiVal != null ? eiVal.ToString() : "";
                        string comb = ets + " " + eis;
                        if (comb.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0) boss = 1f;
                        else if (comb.IndexOf("Elite", StringComparison.OrdinalIgnoreCase) >= 0) elite = 1f;
                    }
                }
            }
            catch { }
        }

        internal static int ReadAct()
        {
            try
            {
                object rs = MegaCrit.Sts2.Core.Runs.RunManager.Instance != null ? MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState() : null;
                return ReadActFromRunState(rs);
            }
            catch { }
            return 0;
        }

        internal static void ReadRoomFlags(ref float elite, ref float boss)
        {
            try
            {
                object rs = MegaCrit.Sts2.Core.Runs.RunManager.Instance != null ? MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState() : null;
                ReadRoomFlagsFromRunState(rs, ref elite, ref boss);
            }
            catch { }
        }

        /// <summary>
        /// Safe residual for a Beam leaf. Hard survival / hard-veto lines are never overwritten.
        /// </summary>
        public static double TerminalResidual(CombatState cs, Player actor, LearnedValueStore.SimCombatOverlay sim,
            int energy, double netIncoming, double rawIncoming, bool boardCleared, bool killAvailable, double currentScore)
        {
            if (CombatCrossAttnReranker5_226.IsUnknownCharacterActor(actor)) return 0.0;
            MaybeReload();
            if (!_loaded) return 0.0;
            if (currentScore <= -900.0) return 0.0;   // hard "never play" verdict
            try
            {
                if (!boardCleared && actor != null && actor.Creature != null && actor.Creature.CurrentHp > 0
                    && netIncoming >= actor.Creature.CurrentHp
                    && !LearnedValueStore.HasPowerExact(actor.Creature, "INTANGIBLE_POWER", "IntangiblePower")
                    && (sim == null || !sim.SimActorIntangible)
                    && LearnedValueStore.GetPowerAmountExact(actor.Creature, "BUFFER_POWER", "BufferPower") <= 0)
                    return 0.0;                       // never soften a lethal line
            }
            catch { return 0.0; }
            if (_loadedVersion == Version3)
            {
                if (cs == null || cs.Players == null || cs.Players.Count < 2) return 0.0;
                EnsureBuffersV3();
                ExtractFeaturesV3(cs, actor, sim, energy, netIncoming, rawIncoming, boardCleared, killAvailable, _v3Raw);
                double combV3, pWinV3, hpLossV3, remTurnsV3;
                if (!ForwardRawV3(_v3Raw, out combV3, out pWinV3, out hpLossV3, out remTurnsV3)) return 0.0;
                double rV3 = _alpha * _scale * combV3;
                if (double.IsNaN(rV3) || double.IsInfinity(rV3)) { Warn("v3-nan-residual"); return 0.0; }
                double baseResV3 = Math.Max(-MaxResidual, Math.Min(MaxResidual, rV3));
                double multV3 = GetResidualMult();
                return (multV3 == 1.0) ? baseResV3 : (baseResV3 * multV3);
            }
            EnsureBuffers();
            ExtractFeatures(cs, actor, sim, energy, netIncoming, rawIncoming, boardCleared, killAvailable, _raw);
            double v;
            if (!ForwardRaw(_raw, out v)) return 0.0;
            double r = _alpha * _scale * v;
            if (double.IsNaN(r) || double.IsInfinity(r)) { Warn("nan-residual"); return 0.0; }
            double baseRes = Math.Max(-MaxResidual, Math.Min(MaxResidual, r));
            double mult = GetResidualMult();
            return (mult == 1.0) ? baseRes : (baseRes * mult);
        }

        /// <summary>
        /// Diagnostic-only read-only breakdown for Decision X-Ray (never alters scoring or features).
        /// </summary>
        public static bool TryComputeXrayBreakdown(CombatState cs, Player actor, LearnedValueStore.SimCombatOverlay sim,
            int energy, double netIncoming, double rawIncoming, bool boardCleared, bool killAvailable, double currentScore,
            out double rawTanh, out double weightedResidual)
        {
            rawTanh = 0.0;
            weightedResidual = 0.0;
            if (CombatCrossAttnReranker5_226.IsUnknownCharacterActor(actor)) return false;
            MaybeReload();
            if (!_loaded) return false;
            if (_loadedVersion == Version3 && (cs == null || cs.Players == null || cs.Players.Count < 2)) return false;
            if (currentScore <= -900.0) return true;
            try
            {
                if (!boardCleared && actor != null && actor.Creature != null && actor.Creature.CurrentHp > 0
                    && netIncoming >= actor.Creature.CurrentHp
                    && !LearnedValueStore.HasPowerExact(actor.Creature, "INTANGIBLE_POWER", "IntangiblePower")
                    && (sim == null || !sim.SimActorIntangible)
                    && LearnedValueStore.GetPowerAmountExact(actor.Creature, "BUFFER_POWER", "BufferPower") <= 0)
                    return true;
            }
            catch { return false; }
            double v;
            if (_loadedVersion == Version3)
            {
                EnsureBuffersV3();
                ExtractFeaturesV3(cs, actor, sim, energy, netIncoming, rawIncoming, boardCleared, killAvailable, _v3Raw);
                double pWinV3, hpLossV3, remTurnsV3;
                if (!ForwardRawV3(_v3Raw, out v, out pWinV3, out hpLossV3, out remTurnsV3)) return false;
            }
            else
            {
                EnsureBuffers();
                ExtractFeatures(cs, actor, sim, energy, netIncoming, rawIncoming, boardCleared, killAvailable, _raw);
                if (!ForwardRaw(_raw, out v)) return false;
            }
            rawTanh = v;
            double r = _alpha * _scale * v;
            if (double.IsNaN(r) || double.IsInfinity(r)) return false;
            double baseRes = Math.Max(-MaxResidual, Math.Min(MaxResidual, r));
            double mult = GetResidualMult();
            weightedResidual = (mult == 1.0) ? baseRes : (baseRes * mult);
            return true;
        }
    }
}
