using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;

namespace AiTeammate
{
    /// <summary>
    /// v1.3.0 Phase 3B (#5.315): Pairwise Post-Sim Linear-Diff Candidate Reranker.
    ///
    /// Strictly gated on environment variable AITEAMMATE_PAIRWISE_WEIGHTS_PATH:
    /// - When unset or empty, this module is 100% inert (zero disk I/O, zero feature extraction).
    /// - Optional AITEAMMATE_PAIRWISE_ALPHA overrides the default alpha loaded from JSON.
    /// - Validates schema_ver == "postsim_v1", model_type == "linear_diff", and 39-dim mean/std/weights.
    /// - Strictly reproduces Python normalization & scoring:
    ///     for i = 0..38:
    ///       norm = (std[i] < 1e-4f) ? 0f : Clamp((cf[i] - mean[i]) / std[i], -5f, 5f)
    ///       rawScore += weights[i] * norm
    ///     deltaScore = alpha * rawScore
    /// - Enforces hard lethal / boardCleared safety guardrail:
    ///     if any candidate achieves true boardCleared == true, no boardCleared == false
    ///     candidate may be ranked above it.
    ///
    /// Strict C# 5 compatible (no ?., ??=, $"", nameof, out var, local functions,
    /// pattern matching, target-typed new(), or expression-bodied members).
    /// </summary>
    public static class PairwiseReranker5_315
    {
        public const string EnvWeightsPath = "AITEAMMATE_PAIRWISE_WEIGHTS_PATH";
        public const string EnvAlphaOverride = "AITEAMMATE_PAIRWISE_ALPHA";
        public const string ExpectedSchemaVersion = "postsim_v2";
        public const string ExpectedModelType = "linear_diff";
        public const int FeatureDim = PostSimCandidateFeatures5_313.CandFeatureDim; // 47
        public const float StdEps = 1e-4f;
        public const float ClipVal = 5.0f;

        static readonly object _loadLock = new object();
        static bool _loaded;
        static string _loadedPath = "";
        static long _lastWriteUtc;
        static string _lastWarnedKey = "";
        static string _lastLoggedAlphaKey = "";

        static float[] _mean;
        static float[] _std;
        static float[] _weights;
        static double _jsonAlpha = 10.0;

        // Runtime diagnostics (cumulative per process, logged once per run end in headless)
        public static long TotalDecisions;
        public static long TotalFlips;
        public static long TotalGuardBlocks;
        public static double TotalElapsedMs;

        [ThreadStatic] static float[] _candFeatBuf;

        public static bool IsLoaded
        {
            get { return _loaded; }
        }

        public static string LoadedPath
        {
            get { return _loadedPath; }
        }

        public static double JsonAlpha
        {
            get { return _jsonAlpha; }
        }

        static void EnsureBuffers()
        {
            if (_candFeatBuf == null || _candFeatBuf.Length < FeatureDim)
            {
                _candFeatBuf = new float[FeatureDim];
            }
        }

        static void WarnOnce(string key, string message)
        {
            if (string.Equals(_lastWarnedKey, key, StringComparison.Ordinal)) return;
            _lastWarnedKey = key;
            BattleTraceRecorder.SafePrintErr("[AiTeammate][PairwiseReranker] " + message);
        }

        /// <summary>
        /// Resets loaded weights, warning latches, and runtime counters (for unit tests).
        /// </summary>
        public static void ResetForTest()
        {
            lock (_loadLock)
            {
                _loaded = false;
                _loadedPath = "";
                _lastWriteUtc = 0;
                _lastWarnedKey = "";
                _lastLoggedAlphaKey = "";
                _mean = null;
                _std = null;
                _weights = null;
                _jsonAlpha = 10.0;
                TotalDecisions = 0;
                TotalFlips = 0;
                TotalGuardBlocks = 0;
                TotalElapsedMs = 0.0;
            }
        }

        /// <summary>
        /// Returns true iff AITEAMMATE_PAIRWISE_WEIGHTS_PATH is non-empty and weights are loaded.
        /// When the env var is unset or empty, returns false immediately with zero disk I/O.
        /// </summary>
        public static bool IsEnabled()
        {
            string envPath = null;
            try
            {
                envPath = Environment.GetEnvironmentVariable(EnvWeightsPath);
            }
            catch
            {
                envPath = null;
            }
            if (string.IsNullOrEmpty(envPath))
            {
                if (_loaded)
                {
                    lock (_loadLock)
                    {
                        _loaded = false;
                        _loadedPath = "";
                        _lastWriteUtc = 0;
                    }
                }
                return false;
            }
            string trimmed = envPath.Trim();
            if (trimmed.Length == 0)
            {
                if (_loaded)
                {
                    lock (_loadLock)
                    {
                        _loaded = false;
                        _loadedPath = "";
                        _lastWriteUtc = 0;
                    }
                }
                return false;
            }

            if (_loaded && string.Equals(_loadedPath, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return TryLoadFromPath(trimmed);
        }

        /// <summary>
        /// Explicitly loads weights from a file path. Safe fail-closed on any error.
        /// </summary>
        public static bool TryLoadFromPath(string path)
        {
            lock (_loadLock)
            {
                if (string.IsNullOrEmpty(path))
                {
                    _loaded = false;
                    _loadedPath = "";
                    _lastWriteUtc = 0;
                    return false;
                }
                string trimmed = path.Trim();
                if (trimmed.Length == 0)
                {
                    _loaded = false;
                    _loadedPath = "";
                    _lastWriteUtc = 0;
                    return false;
                }

                try
                {
                    if (!File.Exists(trimmed))
                    {
                        _loaded = false;
                        _loadedPath = "";
                        _lastWriteUtc = 0;
                        WarnOnce("missing:" + trimmed, "weights file not found, disabled: " + trimmed);
                        return false;
                    }

                    long writeUtc = 0;
                    try { writeUtc = File.GetLastWriteTimeUtc(trimmed).Ticks; }
                    catch { writeUtc = 0; }

                    if (_loaded && writeUtc == _lastWriteUtc
                        && string.Equals(_loadedPath, trimmed, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    string json = File.ReadAllText(trimmed);
                    if (!ParseWeightsJsonLocked(json, trimmed))
                    {
                        _loaded = false;
                        _loadedPath = "";
                        _lastWriteUtc = 0;
                        return false;
                    }

                    _lastWriteUtc = writeUtc;
                    _loadedPath = trimmed;
                    _loaded = true;
                    _lastWarnedKey = "";

                    BattleTraceRecorder.SafePrint(string.Format(
                        CultureInfo.InvariantCulture,
                        "[AiTeammate][PairwiseReranker] loaded path={0} schema={1} type={2} dim={3} json_alpha={4:F3} eff_alpha={5:F3}",
                        trimmed, ExpectedSchemaVersion, ExpectedModelType, FeatureDim, _jsonAlpha, GetEffectiveAlpha()));
                    return true;
                }
                catch (Exception ex)
                {
                    _loaded = false;
                    _loadedPath = "";
                    _lastWriteUtc = 0;
                    WarnOnce("ex:" + trimmed, "failed to load weights (" + trimmed + "): " + ex.Message);
                    return false;
                }
            }
        }

        /// <summary>
        /// Loads weights directly from a JSON string (for unit tests).
        /// </summary>
        public static bool LoadFromJsonStringForTest(string json)
        {
            lock (_loadLock)
            {
                bool ok = ParseWeightsJsonLocked(json, "<test-json>");
                if (ok)
                {
                    _loaded = true;
                    _loadedPath = "<test-json>";
                    _lastWriteUtc = 0;
                    _lastWarnedKey = "";
                }
                else
                {
                    _loaded = false;
                    _loadedPath = "";
                    _lastWriteUtc = 0;
                }
                return ok;
            }
        }

        /// <summary>
        /// Returns effective alpha: AITEAMMATE_PAIRWISE_ALPHA env override if valid finite >= 0,
        /// otherwise JSON alpha.
        /// </summary>
        public static double GetEffectiveAlpha()
        {
            double alpha = _jsonAlpha;
            try
            {
                string raw = Environment.GetEnvironmentVariable(EnvAlphaOverride);
                if (!string.IsNullOrEmpty(raw))
                {
                    double ov;
                    if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out ov)
                        && !double.IsNaN(ov) && !double.IsInfinity(ov) && ov >= 0.0)
                    {
                        alpha = ov;
                        string key = raw.Trim();
                        if (!string.Equals(_lastLoggedAlphaKey, key, StringComparison.Ordinal))
                        {
                            _lastLoggedAlphaKey = key;
                            BattleTraceRecorder.SafePrint(string.Format(
                                CultureInfo.InvariantCulture,
                                "[AiTeammate][PairwiseReranker] override=env {0}={1:F4}",
                                EnvAlphaOverride, alpha));
                        }
                    }
                }
            }
            catch { }
            return alpha;
        }

        /// <summary>
        /// Computes rawScore = sum_i weights[i] * norm_i and deltaScore = effAlpha * rawScore
        /// using a caller-cached alpha (eliminates redundant env lookups inside Top-K loops).
        /// </summary>
        public static double ComputeDeltaScore(float[] candFeatures, double effAlpha, out double rawScore)
        {
            rawScore = 0.0;
            if (!_loaded || candFeatures == null || candFeatures.Length < FeatureDim) return 0.0;
            float[] mean = _mean;
            float[] std = _std;
            float[] weights = _weights;
            if (mean == null || std == null || weights == null) return 0.0;

            double raw = 0.0;
            for (int i = 0; i < FeatureDim; i++)
            {
                float s = std[i];
                if (s < StdEps)
                {
                    continue;
                }
                float x = candFeatures[i];
                if (float.IsNaN(x) || float.IsInfinity(x))
                {
                    continue;
                }
                float norm = (x - mean[i]) / s;
                if (norm < -ClipVal) norm = -ClipVal;
                else if (norm > ClipVal) norm = ClipVal;
                raw += (double)weights[i] * (double)norm;
            }
            if (double.IsNaN(raw) || double.IsInfinity(raw)) raw = 0.0;
            rawScore = raw;
            double delta = effAlpha * raw;
            if (double.IsNaN(delta) || double.IsInfinity(delta)) return 0.0;
            return delta;
        }

        /// <summary>
        /// Computes rawScore = sum_i weights[i] * norm_i and deltaScore = alpha * rawScore
        /// strictly matching the Python reference formula.
        /// </summary>
        public static double ComputeDeltaScore(float[] candFeatures, out double rawScore)
        {
            return ComputeDeltaScore(candFeatures, GetEffectiveAlpha(), out rawScore);
        }

        /// <summary>
        /// Convenience overload returning only deltaScore.
        /// </summary>
        public static double ComputeDeltaScore(float[] candFeatures)
        {
            double raw;
            return ComputeDeltaScore(candFeatures, out raw);
        }

        /// <summary>
        /// Pure selection helper enforcing hard boardCleared lethal protection:
        /// if any candidate has boardCleared[i] == true, only boardCleared == true candidates
        /// may win (ranked by finalScore = baseScore + deltaScore).
        /// </summary>
        public static int SelectBestIndexWithGuard(
            double[] baseScores,
            double[] deltaScores,
            bool[] boardCleared,
            out bool guardTriggered)
        {
            guardTriggered = false;
            if (baseScores == null || baseScores.Length == 0) return 0;
            int n = baseScores.Length;
            bool anyCleared = false;
            if (boardCleared != null)
            {
                for (int i = 0; i < n && i < boardCleared.Length; i++)
                {
                    if (boardCleared[i])
                    {
                        anyCleared = true;
                        break;
                    }
                }
            }

            int unconstrainedBestIdx = 0;
            double unconstrainedBestScore = double.NegativeInfinity;
            int guardedBestIdx = -1;
            double guardedBestScore = double.NegativeInfinity;

            for (int i = 0; i < n; i++)
            {
                double delta = (deltaScores != null && i < deltaScores.Length) ? deltaScores[i] : 0.0;
                double finalScore = baseScores[i] + delta;
                if (i == 0 || finalScore > unconstrainedBestScore)
                {
                    unconstrainedBestScore = finalScore;
                    unconstrainedBestIdx = i;
                }
                if (anyCleared)
                {
                    bool cleared = (boardCleared != null && i < boardCleared.Length && boardCleared[i]);
                    if (cleared && (guardedBestIdx < 0 || finalScore > guardedBestScore))
                    {
                        guardedBestScore = finalScore;
                        guardedBestIdx = i;
                    }
                }
            }

            if (anyCleared && guardedBestIdx >= 0)
            {
                bool unconstrainedCleared = (boardCleared != null && unconstrainedBestIdx < boardCleared.Length && boardCleared[unconstrainedBestIdx]);
                if (!unconstrainedCleared)
                {
                    guardTriggered = true;
                }
                return guardedBestIdx;
            }
            return unconstrainedBestIdx;
        }

        /// <summary>
        /// Reranks Top-K BeamNode candidates using PostSimCandidateFeatures5_313 + Pairwise linear_diff.
        /// Never depends on BattleTraceRecorder.IsRecording. Fail-open to candidates[0] on error.
        /// </summary>
        public static NativeTacticalRlEngine.BeamNode RerankTopK(
            CombatState cs,
            Player actor,
            List<NativeTacticalRlEngine.BeamNode> candidates,
            List<double> baseScores)
        {
            CombatCrossAttnReranker5_226.RerankTraceSummary ignored;
            return RerankTopKCore(cs, actor, candidates, baseScores, false, out ignored);
        }

        /// <summary>
        /// Reranks Top-K BeamNode candidates and populates a RerankTraceSummary compatible with
        /// EmitBeamCandidatesToTrace and EmitDecisionXrayLog.
        /// </summary>
        public static NativeTacticalRlEngine.BeamNode RerankTopKWithTrace(
            CombatState cs,
            Player actor,
            List<NativeTacticalRlEngine.BeamNode> candidates,
            List<double> baseScores,
            out CombatCrossAttnReranker5_226.RerankTraceSummary trace)
        {
            return RerankTopKCore(cs, actor, candidates, baseScores, true, out trace);
        }

        static NativeTacticalRlEngine.BeamNode RerankTopKCore(
            CombatState cs,
            Player actor,
            List<NativeTacticalRlEngine.BeamNode> candidates,
            List<double> baseScores,
            bool captureTrace,
            out CombatCrossAttnReranker5_226.RerankTraceSummary trace)
        {
            trace = null;
            if (candidates == null || candidates.Count == 0) return null;
            if (!IsEnabled()) return candidates[0];

            var sw = Stopwatch.StartNew();
            try
            {
                EnsureBuffers();
                int n = candidates.Count;
                double[] baseArr = new double[n];
                double[] deltaArr = new double[n];
                bool[] clearedArr = new bool[n];
                var summaries = new PostSimCandidateFeatures5_313.PostSimCandidateSummary[n];
                double effAlpha = GetEffectiveAlpha();
                bool baselineAnyAllyLethal = PostSimCandidateFeatures5_313.ComputeBaselineAnyAllyLethal(cs, actor);
                int startEnergy = -1;
                if (candidates[0] != null)
                {
                    int spent0 = (candidates[0].Sim != null) ? Math.Max(0, candidates[0].Sim.SimEnergySpentThisTurn) : 0;
                    int estStart = Math.Max(0, candidates[0].Energy) + spent0;
                    if (estStart > 0) startEnergy = estStart;
                }

                if (captureTrace)
                {
                    trace = new CombatCrossAttnReranker5_226.RerankTraceSummary { Alpha = effAlpha };
                }

                for (int i = 0; i < n; i++)
                {
                    double bScore = (baseScores != null && i < baseScores.Count) ? baseScores[i] : 0.0;
                    baseArr[i] = bScore;
                    double rawScore = 0.0;
                    double delta = 0.0;
                    bool isCleared = false;

                    NativeTacticalRlEngine.BeamNode cand = candidates[i];
                    if (cand != null)
                    {
                        PostSimCandidateFeatures5_313.PostSimCandidateSummary psSummary;
                        PostSimCandidateFeatures5_313.ExtractCandidateFeatures(
                            cs, actor, cand, _candFeatBuf, out psSummary, startEnergy, baselineAnyAllyLethal);
                        summaries[i] = psSummary;
                        isCleared = psSummary.BoardCleared;
                        delta = ComputeDeltaScore(_candFeatBuf, effAlpha, out rawScore);
                    }
                    deltaArr[i] = delta;
                    clearedArr[i] = isCleared;

                    if (trace != null)
                    {
                        trace.Entries.Add(new CombatCrossAttnReranker5_226.RerankTraceEntry
                        {
                            BeforeRank = i,
                            BaseScore = bScore,
                            RawDelta = rawScore,
                            WeightedResidual = delta,
                            FinalScore = bScore + delta
                        });
                    }
                }

                bool guardTriggered;
                bool overblockGuardTriggered = false;
                int bestIdx = SelectBestIndexWithGuard(baseArr, deltaArr, clearedArr, out guardTriggered);
                if (bestIdx < 0 || bestIdx >= n) bestIdx = 0;

                if (bestIdx != 0 && candidates[0] != null && candidates[bestIdx] != null
                    && !NativeTacticalRlEngine.HasBlockRetentionOrConversionSynergy(actor, candidates[bestIdx].Sim))
                {
                    double top0Util = CombatCrossAttnReranker5_226.ComputeNodeNonBlockUtilityValue(candidates[0].Sim);
                    double candUtil = CombatCrossAttnReranker5_226.ComputeNodeNonBlockUtilityValue(candidates[bestIdx].Sim);
                    if (CombatCrossAttnReranker5_226.ShouldBlockPureOverblockOverride(
                        false,
                        summaries[0].SelfNetLoss, summaries[bestIdx].SelfNetLoss,
                        summaries[0].FatalSelfHarm, summaries[bestIdx].FatalSelfHarm,
                        summaries[0].EnemyDmgTotal, summaries[bestIdx].EnemyDmgTotal,
                        summaries[0].Kills, summaries[bestIdx].Kills,
                        top0Util, candUtil,
                        summaries[0].PostBlock, summaries[bestIdx].PostBlock))
                    {
                        overblockGuardTriggered = true;
                        guardTriggered = true;
                        bestIdx = 0;
                    }
                }

                sw.Stop();
                TotalDecisions++;
                if (bestIdx != 0) TotalFlips++;
                if (guardTriggered) TotalGuardBlocks++;
                TotalElapsedMs += sw.Elapsed.TotalMilliseconds;

                if (trace != null)
                {
                    trace.WinnerBeforeRank = bestIdx;
                    trace.BlockedByDominanceGuard = guardTriggered;
                    if (overblockGuardTriggered)
                    {
                        trace.FlipReason = "blockedPureOverblockGuard";
                    }
                    else if (guardTriggered)
                    {
                        trace.FlipReason = (bestIdx == 0) ? "blockedBoardClearedGuard" : "pairwiseFlipWithBoardClearedGuard";
                    }
                    else
                    {
                        trace.FlipReason = (bestIdx == 0) ? "pairwiseAgreedTop0" : "pairwiseFlipped";
                    }
                }

                return candidates[bestIdx];
            }
            catch (Exception ex)
            {
                sw.Stop();
                WarnOnce("rerank-ex", "RerankTopK exception, falling back to rank0: " + ex.Message);
                return candidates[0];
            }
        }

        /// <summary>
        /// Emits a single lightweight summary line at headless run end when pairwise reranker is active.
        /// Strictly silent when disabled (zero-invasion guarantee).
        /// </summary>
        public static void LogHeadlessRunSummaryIfEnabled()
        {
            if (!_loaded && TotalDecisions == 0) return;
            try
            {
                long dec = TotalDecisions;
                long flips = TotalFlips;
                long guards = TotalGuardBlocks;
                double flipRate = (dec > 0) ? (100.0 * (double)flips / (double)dec) : 0.0;
                double avgMs = (dec > 0) ? (TotalElapsedMs / (double)dec) : 0.0;
                BattleTraceRecorder.SafePrint(string.Format(
                    CultureInfo.InvariantCulture,
                    "[AiTeammate][PairwiseReranker][Summary] pairwise_enabled={0} decisions={1} flips={2} flip_rate={3:F2}% guard_blocks={4} avg_ms={5:F3} alpha={6:F3}",
                    _loaded ? 1 : 0, dec, flips, flipRate, guards, avgMs, GetEffectiveAlpha()));
            }
            catch { }
        }

        // ================================================================ Pure C# 5 JSON parsing

        static bool ParseWeightsJsonLocked(string json, string sourceName)
        {
            if (string.IsNullOrEmpty(json))
            {
                WarnOnce("empty:" + sourceName, "empty JSON in " + sourceName);
                return false;
            }

            string schemaVer;
            if (!TryReadJsonString(json, "schema_ver", out schemaVer)
                || !string.Equals(schemaVer, ExpectedSchemaVersion, StringComparison.Ordinal))
            {
                WarnOnce("schema:" + sourceName, "schema_ver mismatch in " + sourceName + " (expected " + ExpectedSchemaVersion + ")");
                return false;
            }

            string modelType;
            if (!TryReadJsonString(json, "model_type", out modelType)
                || !string.Equals(modelType, ExpectedModelType, StringComparison.Ordinal))
            {
                WarnOnce("model:" + sourceName, "model_type mismatch in " + sourceName + " (expected " + ExpectedModelType + ")");
                return false;
            }

            float[] mean;
            if (!TryReadFloatArray(json, "cand_mean", FeatureDim, out mean)
                && !TryReadFloatArray(json, "feat_mean", FeatureDim, out mean)
                && !TryReadFloatArray(json, "mean", FeatureDim, out mean))
            {
                WarnOnce("mean:" + sourceName, "missing or invalid " + FeatureDim + "-dim mean array in " + sourceName);
                return false;
            }

            float[] std;
            if (!TryReadFloatArray(json, "cand_std", FeatureDim, out std)
                && !TryReadFloatArray(json, "feat_std", FeatureDim, out std)
                && !TryReadFloatArray(json, "std", FeatureDim, out std))
            {
                WarnOnce("std:" + sourceName, "missing or invalid " + FeatureDim + "-dim std array in " + sourceName);
                return false;
            }

            float[] weights;
            if (!TryReadFloatArray(json, "weights", FeatureDim, out weights))
            {
                WarnOnce("weights:" + sourceName, "missing or invalid " + FeatureDim + "-dim weights array in " + sourceName);
                return false;
            }

            double alpha;
            if (!TryReadJsonDouble(json, "alpha", out alpha) || double.IsNaN(alpha) || double.IsInfinity(alpha) || alpha < 0.0)
            {
                WarnOnce("alpha:" + sourceName, "missing or invalid alpha in " + sourceName);
                return false;
            }

            _mean = mean;
            _std = std;
            _weights = weights;
            _jsonAlpha = alpha;
            return true;
        }

        static int FindJsonKeyValueStart(string json, string key)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key)) return -1;
            string token = "\"" + key + "\"";
            int searchPos = 0;
            while (searchPos < json.Length)
            {
                int idx = json.IndexOf(token, searchPos, StringComparison.Ordinal);
                if (idx < 0) return -1;
                int p = idx + token.Length;
                while (p < json.Length && char.IsWhiteSpace(json[p])) p++;
                if (p < json.Length && json[p] == ':')
                {
                    p++;
                    while (p < json.Length && char.IsWhiteSpace(json[p])) p++;
                    return p;
                }
                searchPos = idx + token.Length;
            }
            return -1;
        }

        static bool TryReadJsonString(string json, string key, out string value)
        {
            value = null;
            int p = FindJsonKeyValueStart(json, key);
            if (p < 0 || p >= json.Length || json[p] != '"') return false;
            p++;
            int start = p;
            while (p < json.Length)
            {
                char c = json[p];
                if (c == '\\')
                {
                    p += 2;
                    continue;
                }
                if (c == '"')
                {
                    value = json.Substring(start, p - start);
                    return true;
                }
                p++;
            }
            return false;
        }

        static bool TryReadJsonDouble(string json, string key, out double value)
        {
            value = 0.0;
            int p = FindJsonKeyValueStart(json, key);
            if (p < 0 || p >= json.Length) return false;
            int start = p;
            while (p < json.Length)
            {
                char c = json[p];
                if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E')
                {
                    p++;
                }
                else
                {
                    break;
                }
            }
            if (p <= start) return false;
            string numStr = json.Substring(start, p - start);
            return double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        static bool TryReadFloatArray(string json, string key, int expectedLen, out float[] result)
        {
            result = null;
            int p = FindJsonKeyValueStart(json, key);
            if (p < 0 || p >= json.Length || json[p] != '[') return false;
            p++;
            int end = json.IndexOf(']', p);
            if (end < 0) return false;

            var list = new List<float>(expectedLen);
            int cur = p;
            while (cur < end)
            {
                while (cur < end && (char.IsWhiteSpace(json[cur]) || json[cur] == ',')) cur++;
                if (cur >= end) break;
                int numStart = cur;
                while (cur < end)
                {
                    char c = json[cur];
                    if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E')
                    {
                        cur++;
                    }
                    else
                    {
                        break;
                    }
                }
                if (cur <= numStart) return false;
                float val;
                string tok = json.Substring(numStart, cur - numStart);
                if (!float.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out val)
                    || float.IsNaN(val) || float.IsInfinity(val))
                {
                    return false;
                }
                list.Add(val);
            }

            if (list.Count != expectedLen) return false;
            result = list.ToArray();
            return true;
        }
    }
}
