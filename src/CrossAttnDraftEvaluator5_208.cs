using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.208 Task 1: Zero-dependency 2-head Scaled Dot-Product Cross-Attention
    /// draft/build evaluator: Query = candidate card/relic, Keys/Values = self_deck +
    /// ally_deck + team_relics (22-dim unified entity tokens).
    /// Uses [ThreadStatic] scratch buffers (zero heap allocations on hot path) and
    /// fails open to DeckDeepSetsEvaluator5_195 / MacroDeepSets5_198 when unloaded.
    /// </summary>
    public static class CrossAttnDraftEvaluator5_208
    {
        public const int Version = 2;
        public const int LegacyVersion1 = 1;
        public const int CardDim = 18;
        public const int RelicDim = 12;
        public const int TokenDim = 22;
        public const int AttnDim = 24;
        public const int Heads = 2;
        public const int HeadDim = 12;
        public const int MaxEntities = 96;
        public const int CtxDim = 11;
        public const int LegacyCtxDim = 10;
        public const int RhoInDim = AttnDim * 3 + CtxDim; // 24 + 24 + 24 + 11 = 83
        public const int LegacyRhoInDim = AttnDim * 3 + LegacyCtxDim; // 82
        public const int RhoH1 = 64;
        public const int RhoH2 = 32;

        public const double DraftResidualCap = 18.0;
        public const double NeutralDraftResidualCap = 20.0;
        public const double NeutralDraftAlpha = 24.0;
        public const double UpgradeResidualCap = 12.0;
        public const double RemovalResidualCap = 12.0;
        public const double RelicResidualCap = 15.0;
        public const double NeutralRelicResidualCap = 20.0;

        static float[] _wq, _bq, _wk, _bk, _wv, _bv;
        static float[] _wRho1, _bRho1, _wRho2, _bRho2, _wRho3, _bRho3;
        static double _alpha = 18.0, _scale = 1.0;
        static bool _loaded, _warned;
        static string _loadedPath = "";
        static long _lastProbeTick;
        static long _lastWriteUtc;
        static readonly object _loadLock = new object();

        public static double LastCaDelta = 0.0;
        public static double LastCaUpgradeDelta = 0.0;
        public static double LastCaRemovalDelta = 0.0;
        public static double LastCaRelicDelta = 0.0;

        [ThreadStatic] static float[] _cardIn;
        [ThreadStatic] static float[] _relicIn;
        [ThreadStatic] static float[] _query22;
        [ThreadStatic] static float[] _entities22;
        [ThreadStatic] static float[] _q24;
        [ThreadStatic] static float[] _kBuf;
        [ThreadStatic] static float[] _vBuf;
        [ThreadStatic] static float[] _scores;
        [ThreadStatic] static float[] _attnOut;
        [ThreadStatic] static float[] _meanOut;
        [ThreadStatic] static float[] _ctxBuf;
        [ThreadStatic] static float[] _rhoIn;
        [ThreadStatic] static float[] _rhoH1;
        [ThreadStatic] static float[] _rhoH2;

        static void EnsureBuffers()
        {
            if (_cardIn == null) _cardIn = new float[CardDim];
            if (_relicIn == null) _relicIn = new float[RelicDim];
            if (_query22 == null) _query22 = new float[TokenDim];
            if (_entities22 == null) _entities22 = new float[MaxEntities * TokenDim];
            if (_q24 == null) _q24 = new float[AttnDim];
            if (_kBuf == null) _kBuf = new float[MaxEntities * AttnDim];
            if (_vBuf == null) _vBuf = new float[MaxEntities * AttnDim];
            if (_scores == null) _scores = new float[MaxEntities];
            if (_attnOut == null) _attnOut = new float[AttnDim];
            if (_meanOut == null) _meanOut = new float[AttnDim];
            if (_ctxBuf == null) _ctxBuf = new float[CtxDim];
            if (_rhoIn == null) _rhoIn = new float[RhoInDim];
            if (_rhoH1 == null) _rhoH1 = new float[RhoH1];
            if (_rhoH2 == null) _rhoH2 = new float[RhoH2];
        }

        public static bool IsLoaded { get { return _loaded; } }
        public static string LoadedPath { get { return _loadedPath; } }
        public static double Alpha { get { return _alpha; } }
        public static double Scale { get { return _scale; } }

        public static string DefaultPath()
        {
            try
            {
                string env = Environment.GetEnvironmentVariable("AITEAMMATE_CROSS_ATTN_WEIGHTS");
                if (!string.IsNullOrEmpty(env)) return env;
            }
            catch { }
            try
            {
                string dllDir = Path.GetDirectoryName(typeof(CrossAttnDraftEvaluator5_208).Assembly.Location);
                if (!string.IsNullOrEmpty(dllDir))
                {
                    string p = Path.Combine(dllDir, "cross_attn_draft_weights.json");
                    if (File.Exists(p)) return p;
                }
            }
            catch { }
            string baseDir = AppContext.BaseDirectory ?? "";
            string modSub = Path.Combine(baseDir, "mods", "AiTeammate", "cross_attn_draft_weights.json");
            if (File.Exists(modSub)) return modSub;
            try
            {
                string dllDir2 = Path.GetDirectoryName(typeof(CrossAttnDraftEvaluator5_208).Assembly.Location);
                if (!string.IsNullOrEmpty(dllDir2)) return Path.Combine(dllDir2, "cross_attn_draft_weights.json");
            }
            catch { }
            return modSub;
        }

        static void WarnOnce(string reason)
        {
            if (_warned) return;
            _warned = true;
            try { BattleTraceRecorder.SafePrint("[AiTeammate][CrossAttn] disabled fail-open reason=" + reason); } catch { }
        }

        public static void UnloadForTest()
        {
            lock (_loadLock)
            {
                _loaded = false;
                _loadedPath = "";
                _lastWriteUtc = 0;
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

                return ParseWeightsJson(json, p);
            }
        }

        static int _loadedVersion = Version;
        public static int LoadedVersion { get { return _loadedVersion; } }

        public static bool LoadFromJsonStringForTest(string json)
        {
            lock (_loadLock)
            {
                return ParseWeightsJson(json, "<test>");
            }
        }

        static bool ParseWeightsJson(string json, string p)
        {
            if (string.IsNullOrEmpty(json)) { WarnOnce("empty-json"); return false; }
            int ver = (int)ReadDouble(json, "cross_attn_version", -1);
            if (ver != Version && ver != LegacyVersion1) { WarnOnce("version-mismatch"); return false; }

            float[] wq, bq, wk, bk, wv, bv, wr1, br1, wr2, br2, wr3, br3;
            if (!ReadArray(json, "w_q", AttnDim * TokenDim, out wq)
                || !ReadArray(json, "b_q", AttnDim, out bq)
                || !ReadArray(json, "w_k", AttnDim * TokenDim, out wk)
                || !ReadArray(json, "b_k", AttnDim, out bk)
                || !ReadArray(json, "w_v", AttnDim * TokenDim, out wv)
                || !ReadArray(json, "b_v", AttnDim, out bv)
                || !ReadArray(json, "b_rho1", RhoH1, out br1)
                || !ReadArray(json, "w_rho2", RhoH2 * RhoH1, out wr2)
                || !ReadArray(json, "b_rho2", RhoH2, out br2)
                || !ReadArray(json, "w_rho3", RhoH2, out wr3)
                || !ReadArray(json, "b_rho3", 1, out br3))
            {
                WarnOnce("bad-arrays");
                return false;
            }

            if (ver >= Version)
            {
                if (!ReadArray(json, "w_rho1", RhoH1 * RhoInDim, out wr1))
                {
                    WarnOnce("bad-w_rho1-v2");
                    return false;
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
                for (int o = 0; o < RhoH1; o++)
                {
                    int srcOff = o * LegacyRhoInDim;
                    int dstOff = o * RhoInDim;
                    for (int i = 0; i < LegacyRhoInDim; i++) wr1[dstOff + i] = wr1Old[srcOff + i];
                    wr1[dstOff + LegacyRhoInDim] = 0f;
                }
            }

            _wq = wq; _bq = bq;
            _wk = wk; _bk = bk;
            _wv = wv; _bv = bv;
            _wRho1 = wr1; _bRho1 = br1;
            _wRho2 = wr2; _bRho2 = br2;
            _wRho3 = wr3; _bRho3 = br3;
            _loadedVersion = ver;
            _alpha = ReadDouble(json, "alpha", 18.0);
            _scale = ReadDouble(json, "scale", 1.0);
            if (double.IsNaN(_alpha) || double.IsInfinity(_alpha)) _alpha = 18.0;
            if (double.IsNaN(_scale) || double.IsInfinity(_scale)) _scale = 1.0;

            _loaded = true;
            _warned = false;
            _loadedPath = p;
            try { if (File.Exists(p)) _lastWriteUtc = File.GetLastWriteTimeUtc(p).Ticks; } catch { }
            try { BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][CrossAttn] loaded {0} v{1} alpha={2:F1}", p, ver, _alpha)); } catch { }
            return true;
        }

        public static void MaybeReload()
        {
            long now = Environment.TickCount;
            if (unchecked(now - _lastProbeTick) < 2000) return;
            _lastProbeTick = now;
            string p = string.IsNullOrEmpty(_loadedPath) ? DefaultPath() : _loadedPath;
            if (string.IsNullOrEmpty(p) || !File.Exists(p)) return;
            try
            {
                long ticks = File.GetLastWriteTimeUtc(p).Ticks;
                if (!_loaded || ticks != _lastWriteUtc) Reload(p);
            }
            catch { }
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
            var arr = new float[expectedLen];
            for (int i = 0; i < expectedLen; i++)
            {
                float v;
                if (!float.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return false;
                if (float.IsNaN(v) || float.IsInfinity(v)) return false;
                arr[i] = v;
            }
            dst = arr;
            return true;
        }

        static void LinearProject22To24(float[] w, float[] b, float[] src22, int srcOffset, float[] dst24, int dstOffset)
        {
            for (int o = 0; o < AttnDim; o++)
            {
                float acc = b[o];
                int row = o * TokenDim;
                for (int i = 0; i < TokenDim; i++) acc += w[row + i] * src22[srcOffset + i];
                dst24[dstOffset + o] = acc;
            }
        }

        public static void EncodeCardToken(float[] card18, bool isSelf, bool isAlly, bool isQuery, float[] dst22, int offset)
        {
            for (int i = 0; i < CardDim; i++) dst22[offset + i] = (card18 != null && i < card18.Length) ? card18[i] : 0f;
            dst22[offset + 18] = isSelf ? 1f : 0f;
            dst22[offset + 19] = isAlly ? 1f : 0f;
            dst22[offset + 20] = 0f;
            dst22[offset + 21] = isQuery ? 1f : 0f;
        }

        public static void EncodeRelicToken(float[] relic12, bool isQuery, float[] dst22, int offset)
        {
            for (int i = 0; i < RelicDim; i++) dst22[offset + i] = (relic12 != null && i < relic12.Length) ? relic12[i] : 0f;
            for (int i = RelicDim; i < CardDim; i++) dst22[offset + i] = 0f;
            dst22[offset + 18] = 0f;
            dst22[offset + 19] = 0f;
            dst22[offset + 20] = 1f;
            dst22[offset + 21] = isQuery ? 1f : 0f;
        }

        public static bool ForwardRaw(float[] query22, float[] entitiesFlat22, int entityCount, float[] ctx10, out double value)
        {
            value = 0.0;
            if (!_loaded || query22 == null || query22.Length < TokenDim || ctx10 == null || ctx10.Length < LegacyCtxDim)
                return false;
            EnsureBuffers();
            try
            {
                int n = entityCount < 0 ? 0 : (entityCount > MaxEntities ? MaxEntities : entityCount);
                LinearProject22To24(_wq, _bq, query22, 0, _q24, 0);

                for (int d = 0; d < AttnDim; d++) _meanOut[d] = 0f;
                for (int i = 0; i < n; i++)
                {
                    int tokOff = i * TokenDim;
                    int vecOff = i * AttnDim;
                    LinearProject22To24(_wk, _bk, entitiesFlat22, tokOff, _kBuf, vecOff);
                    LinearProject22To24(_wv, _bv, entitiesFlat22, tokOff, _vBuf, vecOff);
                    for (int d = 0; d < AttnDim; d++) _meanOut[d] += _vBuf[vecOff + d];
                }
                if (n > 0)
                {
                    float invN = 1f / n;
                    for (int d = 0; d < AttnDim; d++) _meanOut[d] *= invN;
                }

                float invSqrtD = 1f / (float)Math.Sqrt(HeadDim);
                for (int h = 0; h < Heads; h++)
                {
                    int hOff = h * HeadDim;
                    if (n == 0)
                    {
                        for (int d = 0; d < HeadDim; d++) _attnOut[hOff + d] = 0f;
                        continue;
                    }
                    float maxS = float.NegativeInfinity;
                    for (int i = 0; i < n; i++)
                    {
                        int vecOff = i * AttnDim + hOff;
                        float dot = 0f;
                        for (int d = 0; d < HeadDim; d++) dot += _q24[hOff + d] * _kBuf[vecOff + d];
                        float s = dot * invSqrtD;
                        _scores[i] = s;
                        if (s > maxS) maxS = s;
                    }
                    float sumExp = 0f;
                    for (int i = 0; i < n; i++)
                    {
                        float e = (float)Math.Exp(_scores[i] - maxS);
                        _scores[i] = e;
                        sumExp += e;
                    }
                    float invSum = sumExp > 1e-12f ? (1f / sumExp) : (1f / n);
                    for (int d = 0; d < HeadDim; d++) _attnOut[hOff + d] = 0f;
                    for (int i = 0; i < n; i++)
                    {
                        float w = _scores[i] * invSum;
                        int vecOff = i * AttnDim + hOff;
                        for (int d = 0; d < HeadDim; d++) _attnOut[hOff + d] += w * _vBuf[vecOff + d];
                    }
                }

                int k = 0;
                for (int d = 0; d < AttnDim; d++) _rhoIn[k++] = _attnOut[d];
                for (int d = 0; d < AttnDim; d++) _rhoIn[k++] = _meanOut[d];
                for (int d = 0; d < AttnDim; d++) _rhoIn[k++] = _q24[d];
                for (int d = 0; d < CtxDim; d++) _rhoIn[k++] = (ctx10 != null && d < ctx10.Length) ? ctx10[d] : 0f;

                for (int o = 0; o < RhoH1; o++)
                {
                    float acc = _bRho1[o];
                    int row = o * RhoInDim;
                    for (int i = 0; i < RhoInDim; i++) acc += _wRho1[row + i] * _rhoIn[i];
                    _rhoH1[o] = DeckDeepSetsEvaluator5_195.Clamp01(acc);
                }
                for (int o = 0; o < RhoH2; o++)
                {
                    float acc = _bRho2[o];
                    int row = o * RhoH1;
                    for (int i = 0; i < RhoH1; i++) acc += _wRho2[row + i] * _rhoH1[i];
                    _rhoH2[o] = DeckDeepSetsEvaluator5_195.Clamp01(acc);
                }
                float outAcc = _bRho3[0];
                for (int i = 0; i < RhoH2; i++) outAcc += _wRho3[i] * _rhoH2[i];
                double tanhVal = Math.Tanh(outAcc);
                if (double.IsNaN(tanhVal) || double.IsInfinity(tanhVal)) return false;
                value = tanhVal;
                return true;
            }
            catch
            {
                return false;
            }
        }

        static int BuildContextAndEntities(Player actor, RunState runState, CardModel excludeSelfCard)
        {
            EnsureBuffers();
            int entCount = 0;
            int selfCount = 0;
            if (actor != null && actor.Deck != null && actor.Deck.Cards != null)
            {
                for (int i = 0; i < actor.Deck.Cards.Count && entCount < MaxEntities; i++)
                {
                    var c = actor.Deck.Cards[i];
                    if (c == null) continue;
                    if (excludeSelfCard != null && c == excludeSelfCard) continue;
                    double ema = 0.0;
                    try { if (c.Id != null) ema = LearnedValueStore.GetCardBonus(c.Id.Entry); } catch { }
                    DeckDeepSetsEvaluator5_195.ExtractCardFeatures(c, ema, _cardIn);
                    EncodeCardToken(_cardIn, true, false, false, _entities22, entCount * TokenDim);
                    entCount++;
                    selfCount++;
                }
            }

            Player ally = null;
            int allyCount = 0;
            if (runState != null && runState.Players != null)
            {
                for (int pi = 0; pi < runState.Players.Count; pi++)
                {
                    var pl = runState.Players[pi];
                    if (pl != null && pl != actor) { ally = pl; break; }
                }
                if (ally != null && ally.Deck != null && ally.Deck.Cards != null)
                {
                    for (int i = 0; i < ally.Deck.Cards.Count && entCount < MaxEntities; i++)
                    {
                        var c = ally.Deck.Cards[i];
                        if (c == null) continue;
                        double ema = 0.0;
                        try { if (c.Id != null) ema = LearnedValueStore.GetCardBonus(c.Id.Entry); } catch { }
                        DeckDeepSetsEvaluator5_195.ExtractCardFeatures(c, ema, _cardIn);
                        EncodeCardToken(_cardIn, false, true, false, _entities22, entCount * TokenDim);
                        entCount++;
                        allyCount++;
                    }
                }
                for (int pi = 0; pi < runState.Players.Count && entCount < MaxEntities; pi++)
                {
                    var pl = runState.Players[pi];
                    if (pl == null || pl.Relics == null) continue;
                    for (int ri = 0; ri < pl.Relics.Count && entCount < MaxEntities; ri++)
                    {
                        var rel = pl.Relics[ri];
                        if (rel == null || rel.Id == null) continue;
                        DeckDeepSetsEvaluator5_195.ExtractRelicFeaturesFromId(rel.Id.Entry ?? rel.Id.ToString(), _relicIn);
                        EncodeRelicToken(_relicIn, false, _entities22, entCount * TokenDim);
                        entCount++;
                    }
                }
            }
            else if (actor != null && actor.Relics != null)
            {
                for (int ri = 0; ri < actor.Relics.Count && entCount < MaxEntities; ri++)
                {
                    var rel = actor.Relics[ri];
                    if (rel == null || rel.Id == null) continue;
                    DeckDeepSetsEvaluator5_195.ExtractRelicFeaturesFromId(rel.Id.Entry ?? rel.Id.ToString(), _relicIn);
                    EncodeRelicToken(_relicIn, false, _entities22, entCount * TokenDim);
                    entCount++;
                }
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
            DeckDeepSetsEvaluator5_195.ExtractContextFeatures(act, floor, selfCount, allyCount, selfHpR, allyHpR,
                bossId.ToUpperInvariant().Contains("VANTOM"),
                mapKind.ToUpperInvariant().Contains("OVERGROWTH"),
                mapKind.ToUpperInvariant().Contains("UNDERDOCKS"),
                charId, partySize, _ctxBuf);

            return entCount;
        }

        static double ClampResidual(double raw, double cap)
        {
            if (double.IsNaN(raw) || double.IsInfinity(raw)) return 0.0;
            if (raw > cap) return cap;
            if (raw < -cap) return -cap;
            return raw;
        }

        public static double ScoreCardMarginalResidual(CardModel candidate, Player actor, RunState runState)
        {
            if (CombatCrossAttnReranker5_226.IsUnknownCharacterActor(actor))
            {
                LastCaDelta = 0.0;
                return 0.0;
            }
            MaybeReload();
            if (!_loaded || candidate == null || actor == null) return 0.0;
            try
            {
                int n = BuildContextAndEntities(actor, runState, null);
                double ema = 0.0;
                try { if (candidate.Id != null) ema = LearnedValueStore.GetCardBonus(candidate.Id.Entry); } catch { }
                DeckDeepSetsEvaluator5_195.ExtractCardFeatures(candidate, ema, _cardIn);
                EncodeCardToken(_cardIn, true, false, true, _query22, 0);
                double val;
                if (!ForwardRaw(_query22, _entities22, n, _ctxBuf, out val)) return 0.0;
                bool legacy = DeckDeepSetsEvaluator5_195.IsLegacyDraftMode();
                double effAlpha = !legacy ? Math.Max(_alpha, NeutralDraftAlpha) : _alpha;
                double cap = !legacy ? NeutralDraftResidualCap : DraftResidualCap;
                double scaled = !legacy ? (effAlpha * _scale * val) : (effAlpha * _scale * val * 0.5);
                double r = ClampResidual(scaled, cap);
                LastCaDelta = r;
                return r;
            }
            catch { return 0.0; }
        }

        public static double ScoreUpgradeMarginalResidual(CardModel candidate, Player actor, RunState runState)
        {
            if (CombatCrossAttnReranker5_226.IsUnknownCharacterActor(actor))
            {
                LastCaUpgradeDelta = 0.0;
                return 0.0;
            }
            MaybeReload();
            if (!_loaded || candidate == null || actor == null) return 0.0;
            try
            {
                int n = BuildContextAndEntities(actor, runState, candidate);
                double ema = 0.0;
                try { if (candidate.Id != null) ema = LearnedValueStore.GetCardBonus(candidate.Id.Entry); } catch { }
                DeckDeepSetsEvaluator5_195.ExtractCardFeatures(candidate, ema, _cardIn);
                EncodeCardToken(_cardIn, true, false, true, _query22, 0);
                double vBase;
                if (!ForwardRaw(_query22, _entities22, n, _ctxBuf, out vBase)) return 0.0;

                _cardIn[5] = 1f;
                _cardIn[8] = DeckDeepSetsEvaluator5_195.Clamp01(_cardIn[8] * 1.35f);
                _cardIn[9] = DeckDeepSetsEvaluator5_195.Clamp01(_cardIn[9] * 1.35f);
                EncodeCardToken(_cardIn, true, false, true, _query22, 0);
                double vUpg;
                if (!ForwardRaw(_query22, _entities22, n, _ctxBuf, out vUpg)) return 0.0;

                double r = ClampResidual(_alpha * _scale * (vUpg - vBase), UpgradeResidualCap);
                LastCaUpgradeDelta = r;
                return r;
            }
            catch { return 0.0; }
        }

        public static double ScoreRemovalMarginalResidual(CardModel candidate, Player actor, RunState runState)
        {
            if (CombatCrossAttnReranker5_226.IsUnknownCharacterActor(actor))
            {
                LastCaRemovalDelta = 0.0;
                return 0.0;
            }
            MaybeReload();
            if (!_loaded || candidate == null || actor == null) return 0.0;
            try
            {
                int n = BuildContextAndEntities(actor, runState, candidate);
                double ema = 0.0;
                try { if (candidate.Id != null) ema = LearnedValueStore.GetCardBonus(candidate.Id.Entry); } catch { }
                DeckDeepSetsEvaluator5_195.ExtractCardFeatures(candidate, ema, _cardIn);
                EncodeCardToken(_cardIn, true, false, true, _query22, 0);
                double val;
                if (!ForwardRaw(_query22, _entities22, n, _ctxBuf, out val)) return 0.0;

                double r = ClampResidual(-_alpha * _scale * val * 0.4, RemovalResidualCap);
                LastCaRemovalDelta = r;
                return r;
            }
            catch { return 0.0; }
        }

        public static double ScoreRelicMarginalResidual(RelicModel candidate, Player actor, RunState runState)
        {
            if (candidate == null || candidate.Id == null) return 0.0;
            return ScoreRelicIdMarginalResidual(candidate.Id.Entry ?? candidate.Id.ToString(), actor, runState);
        }

        public static double ScoreRelicIdMarginalResidual(string relicId, Player actor, RunState runState)
        {
            if (CombatCrossAttnReranker5_226.IsUnknownCharacterActor(actor))
            {
                LastCaRelicDelta = 0.0;
                return 0.0;
            }
            MaybeReload();
            if (!_loaded || string.IsNullOrEmpty(relicId) || actor == null) return 0.0;
            try
            {
                int n = BuildContextAndEntities(actor, runState, null);
                DeckDeepSetsEvaluator5_195.ExtractRelicFeaturesFromId(relicId, _relicIn);
                EncodeRelicToken(_relicIn, true, _query22, 0);
                double val;
                if (!ForwardRaw(_query22, _entities22, n, _ctxBuf, out val)) return 0.0;

                bool legacy = DeckDeepSetsEvaluator5_195.IsLegacyDraftMode();
                double effAlpha = !legacy ? Math.Max(_alpha, NeutralDraftAlpha) : _alpha;
                double cap = !legacy ? NeutralRelicResidualCap : RelicResidualCap;
                double scaled = !legacy ? (effAlpha * _scale * val) : (effAlpha * _scale * val * 0.5);
                double r = ClampResidual(scaled, cap);
                LastCaRelicDelta = r;
                return r;
            }
            catch { return 0.0; }
        }
    }
}
