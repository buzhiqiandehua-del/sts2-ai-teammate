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

namespace AiTeammate
{
    public static class CombatNnueEvaluator5_193
    {
        public const int Version = 2;
        public const int LegacyVersion1 = 1;
        public const int InputDim = 56;
        public const int LegacyInputDim = 48;
        public const int Hidden1 = 64;
        public const int Hidden2 = 32;
        public const int WeightCount = 5249;
        public const int WeightCountV2 = 5761;
        public const double MaxResidual = 15.0;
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
            EnsureBuffers();
            ExtractFeatures(cs, actor, sim, energy, netIncoming, rawIncoming, boardCleared, killAvailable, _raw);
            double v;
            if (!ForwardRaw(_raw, out v)) return false;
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
