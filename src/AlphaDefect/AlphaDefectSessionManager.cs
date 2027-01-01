using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.ML.OnnxRuntime;
using MegaCrit.Sts2.Core.Entities.Players;

namespace AiTeammate.AlphaDefect
{
    /// <summary>
    /// Directive #5.248 / #5.249:
    /// - Reads AITEAMMATE_MACRO_BACKEND (alphadefect | neural | legacy, default: neural).
    /// - Enforces single-threaded ORT thread budget in headless / multi-worker runs
    ///   (IntraOp=1, InterOp=1) and Interactive Co-op budget (IntraOp=4, InterOp=1).
    /// - Maintains a bounded lazy per-character LRU cache of native FP32 ONNX sessions
    ///   (max 2 in headless / multi-worker, max 4 in live co-op) with deterministic Dispose on eviction.
    /// - Keeps all Microsoft.ML.OnnxRuntime type references behind [NoInlining] OrtSessionBridge so
    ///   OrtNativeBootstrap.EnsureManagedAssemblyResolverRegistered() runs before JIT loads ORT.
    /// </summary>
    public static class AlphaDefectSessionManager
    {
        public sealed class CharacterModelSpec
        {
            public string CharacterKey;
            public string ModelFileName;
            public string Fp32ModelFileName;
            public string VocabFileName;
            public string MetaFileName;
            public int ObsFormat;
            public int TokFeatsStride;
            public int CandFeatsStride;
        }

        public sealed class LoadedSession
        {
            public string CharacterKey;
            public string ModelPath;
            public string VocabPath;
            public string MetaPath;
            public int ObsFormat;
            public int TokFeatsStride;
            public int CandFeatsStride;
            public int IntraOpNumThreads;
            public int InterOpNumThreads;
            internal object RawSession;
            public AlphaDefectVocab Vocab;
            public bool RequiresContentFeats;
            public AlphaDefectContentExtractor.CachedMatrix ContentMatrix;
            internal int ActiveRefs;
            internal bool EvictedOrPendingDispose;
            internal volatile bool Disposed;
            public bool IsDisposed { get { return Disposed; } }
        }

        public sealed class SessionLease : IDisposable
        {
            private LoadedSession _session;
            private int _released;

            internal SessionLease(LoadedSession session)
            {
                _session = session;
            }

            public LoadedSession Session { get { return _session; } }
            public bool IsValid { get { return _session != null && !_session.Disposed; } }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0) return;
                LoadedSession s = _session;
                _session = null;
                if (s != null)
                {
                    AlphaDefectSessionManager.ReleaseSessionLease(s);
                }
            }
        }

        private sealed class CacheNode
        {
            public string Key;
            public LoadedSession Entry;
        }

        private static readonly Dictionary<string, CharacterModelSpec> _charSpecs = BuildCharacterSpecs();
        private static readonly object _sync = new object();
        private static readonly LinkedList<CacheNode> _lruList = new LinkedList<CacheNode>();
        private static readonly Dictionary<string, LinkedListNode<CacheNode>> _cache =
            new Dictionary<string, LinkedListNode<CacheNode>>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, AlphaDefectVocab> _trackedVocabs =
            new Dictionary<string, AlphaDefectVocab>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _loggedFailures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _loggedSuccesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static Dictionary<string, CharacterModelSpec> BuildCharacterSpecs()
        {
            Dictionary<string, CharacterModelSpec> d = new Dictionary<string, CharacterModelSpec>(StringComparer.OrdinalIgnoreCase);
            RegisterSpec(d, "DEFECT", "macro_defect_v19_fp16.onnx", "macro_defect_v19_fp32.onnx", "vocab_defect_v19.json", "macro_defect_v19_meta.json", 19);
            RegisterSpec(d, "REGENT", "macro_regent_v20_fp16.onnx", "macro_regent_v20_fp32.onnx", "vocab_regent_v20.json", "macro_regent_v20_meta.json", 20);
            RegisterSpec(d, "SILENT", "macro_silent_v23_fp16.onnx", "macro_silent_v23_fp32.onnx", "vocab_silent_v23.json", "macro_silent_v23_meta.json", 23);
            RegisterSpec(d, "FOOL", "macro_fool_v27_fp16.onnx", "macro_fool_v27_fp32.onnx", "vocab_fool_v27.json", "macro_fool_v27_meta.json", 27);
            RegisterSpec(d, "IRONCLAD", "macro_ironclad_v28_fp16.onnx", "macro_ironclad_v28_fp32.onnx", "vocab_ironclad_v28.json", "macro_ironclad_v28_meta.json", 28);
            RegisterSpec(d, "NECROBINDER", "macro_necrobinder_v28_fp16.onnx", "macro_necrobinder_v28_fp32.onnx", "vocab_necrobinder_v28.json", "macro_necrobinder_v28_meta.json", 28);
            return d;
        }

        private static void RegisterSpec(
            Dictionary<string, CharacterModelSpec> map,
            string key,
            string modelFile,
            string fp32ModelFile,
            string vocabFile,
            string metaFile,
            int obsFormat)
        {
            CharacterModelSpec s = new CharacterModelSpec();
            s.CharacterKey = key;
            s.ModelFileName = modelFile;
            s.Fp32ModelFileName = fp32ModelFile;
            s.VocabFileName = vocabFile;
            s.MetaFileName = metaFile;
            s.ObsFormat = obsFormat;
            s.TokFeatsStride = obsFormat >= 27 ? 22 : 20;
            s.CandFeatsStride = obsFormat >= 26 ? 14 : 12;
            map[key] = s;
        }

        private static int _evictionCount;
        private static int _capacityOverride = -1;
        private static int _pendingDisposeCount;
        private static Func<string, int, int, object> _testCreateSessionHook;
        private static Action<object> _testDisposeSessionHook;

        public const string BackendAlphaDefect = "alphadefect";
        public const string BackendNeural = "neural";
        public const string BackendLegacy = "legacy";

        public static int EvictionCount
        {
            get { lock (_sync) { return _evictionCount; } }
        }

        public static int CachedCount
        {
            get { lock (_sync) { return _cache.Count; } }
        }

        public static int PendingDisposeCount
        {
            get { lock (_sync) { return _pendingDisposeCount; } }
        }

        public static int GetActiveRefCountForTest(string cacheKey)
        {
            string normKey = string.IsNullOrEmpty(cacheKey) ? "" : cacheKey.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(normKey)) return 0;
            lock (_sync)
            {
                LinkedListNode<CacheNode> node;
                if (_cache.TryGetValue(normKey, out node) && node.Value != null && node.Value.Entry != null)
                {
                    return node.Value.Entry.ActiveRefs;
                }
                return 0;
            }
        }

        public static bool IsSyncLockHeldByCurrentThreadForTest()
        {
            return Monitor.IsEntered(_sync);
        }

        public static void SetTestSessionHooks(Func<string, int, int, object> createHook, Action<object> disposeHook)
        {
            lock (_sync)
            {
                _testCreateSessionHook = createHook;
                _testDisposeSessionHook = disposeHook;
            }
        }

        public static void ClearTestSessionHooks()
        {
            lock (_sync)
            {
                _testCreateSessionHook = null;
                _testDisposeSessionHook = null;
            }
        }

        public static string GetMacroBackendMode()
        {
            string raw = ReadEnv("AITEAMMATE_MACRO_BACKEND");
            if (string.IsNullOrEmpty(raw)) return BackendAlphaDefect;
            string norm = raw.Trim().ToLowerInvariant();
            if (norm == BackendAlphaDefect || norm == "ad" || norm == "onnx") return BackendAlphaDefect;
            if (norm == BackendLegacy) return BackendLegacy;
            return BackendNeural;
        }

        private static bool ReadCanaryFlag(string envName, bool defaultValue)
        {
            string raw = ReadEnv(envName);
            if (string.IsNullOrEmpty(raw)) return defaultValue;
            string norm = raw.Trim().ToLowerInvariant();
            if (norm == "0" || norm == "false" || norm == "no" || norm == "off") return false;
            return true;
        }

        public static bool IsShopCanaryEnabled()
        {
            if (AiTeammate.SpireNetBrainAdapter.IsEnabled) return true;
            return IsAlphaDefectBackendSelected() && ReadCanaryFlag("AITEAMMATE_AD_SHOP", true);
        }

        public static bool IsMapCanaryEnabled()
        {
            if (AiTeammate.SpireNetBrainAdapter.IsEnabled) return true;
            return IsAlphaDefectBackendSelected() && ReadCanaryFlag("AITEAMMATE_AD_MAP", false);
        }

        public static bool IsEventCanaryEnabled()
        {
            if (AiTeammate.SpireNetBrainAdapter.IsEnabled) return true;
            return IsAlphaDefectBackendSelected() && ReadCanaryFlag("AITEAMMATE_AD_EVENT", true);
        }

        public static bool IsAlphaDefectBackendSelected()
        {
            return GetMacroBackendMode() == BackendAlphaDefect;
        }

        public static bool IsSupportedCharacter(Player player)
        {
            if (player == null || player.Character == null || player.Character.Id == null) return false;
            if (AiTeammate.ModTextSemanticScorer.IsThirdPartyModEntity(player.Character)) return false;
            return IsSupportedCharacterKey(player.Character.Id.Entry);
        }

        public static bool TryGetCharacterSpec(string charEntry, out CharacterModelSpec spec)
        {
            spec = null;
            string k = NormalizeCharacterKey(charEntry);
            if (string.IsNullOrEmpty(k)) return false;
            return _charSpecs.TryGetValue(k, out spec);
        }

        public static bool IsSupportedCharacterKey(string charEntry)
        {
            CharacterModelSpec spec;
            return TryGetCharacterSpec(charEntry, out spec);
        }

        public static string NormalizeCharacterKey(string charEntry)
        {
            if (string.IsNullOrEmpty(charEntry)) return "";
            string u = charEntry.Trim().ToUpperInvariant();
            if (u.Contains("IRONCLAD")) return "IRONCLAD";
            if (u.Contains("SILENT")) return "SILENT";
            if (u.Contains("DEFECT")) return "DEFECT";
            if (u.Contains("REGENT")) return "REGENT";
            if (u.Contains("NECRO")) return "NECROBINDER";
            if (u.Contains("FOOL")) return "FOOL";
            return u;
        }

        public static bool IsHeadlessOrMultiWorkerEnvironment()
        {
            try
            {
                if (HeadlessClimbRuntime.IsHeadlessActive) return true;
            }
            catch { }
            try
            {
                if (!string.IsNullOrEmpty(WorkerIsolation5_231.GetWorkerId())) return true;
            }
            catch { }
            string fastClimb = ReadEnv("AITEAMMATE_FAST_CLIMB");
            if (fastClimb == "1" || string.Equals(fastClimb, "true", StringComparison.OrdinalIgnoreCase)) return true;
            string workersEnv = ReadEnv("AITEAMMATE_WORKERS");
            int workers;
            if (!string.IsNullOrEmpty(workersEnv) && int.TryParse(workersEnv.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out workers) && workers > 1)
            {
                return true;
            }
            return false;
        }

        public static void ResolveThreadCounts(bool isHeadlessOrMultiWorker, out int intraOpThreads, out int interOpThreads)
        {
            if (isHeadlessOrMultiWorker)
            {
                intraOpThreads = 1;
                interOpThreads = 1;
            }
            else
            {
                intraOpThreads = 4;
                interOpThreads = 1;
            }
        }

        public static int ResolveMaxCachedSessions()
        {
            if (_capacityOverride > 0) return _capacityOverride;
            return IsHeadlessOrMultiWorkerEnvironment() ? 2 : 4;
        }

        /// <summary>
        /// Configures LRU capacity for unit tests; pass <= 0 to restore default headless/coop sizing.
        /// </summary>
        public static void SetCapacityOverrideForTest(int maxSessions)
        {
            List<object> toDisposeNow = new List<object>();
            lock (_sync)
            {
                _capacityOverride = maxSessions;
                EnforceCapacityLocked(toDisposeNow);
            }
            DisposeRawSessionList(toDisposeNow);
        }

        public static void ClearCache()
        {
            List<object> toDisposeNow = new List<object>();
            lock (_sync)
            {
                LinkedListNode<CacheNode> cur = _lruList.First;
                while (cur != null)
                {
                    if (cur.Value != null && cur.Value.Entry != null)
                    {
                        LoadedSession entry = cur.Value.Entry;
                        bool wasAlreadyPending = entry.EvictedOrPendingDispose;
                        entry.EvictedOrPendingDispose = true;
                        if (!entry.Disposed)
                        {
                            if (entry.ActiveRefs <= 0)
                            {
                                entry.Disposed = true;
                                if (entry.RawSession != null)
                                {
                                    toDisposeNow.Add(entry.RawSession);
                                    entry.RawSession = null;
                                }
                            }
                            else if (!wasAlreadyPending)
                            {
                                _pendingDisposeCount++;
                            }
                        }
                    }
                    cur = cur.Next;
                }
                _lruList.Clear();
                _cache.Clear();
                _trackedVocabs.Clear();
                _evictionCount = 0;
            }
            DisposeRawSessionList(toDisposeNow);
        }

        /// <summary>
        /// Legacy synchronous helper kept for existing callers and tests.
        /// Async/concurrent inference paths MUST use AcquireLeaseForCharacter / AcquireLeaseByModelSpec.
        /// </summary>
        public static LoadedSession GetOrLoadForCharacter(string characterEntry)
        {
            string charKey = NormalizeCharacterKey(characterEntry);
            if (string.IsNullOrEmpty(charKey)) return null;
            return GetOrLoadByModelSpec(charKey, null, null, null);
        }

        public static SessionLease AcquireLeaseForCharacter(string characterEntry)
        {
            string charKey = NormalizeCharacterKey(characterEntry);
            if (string.IsNullOrEmpty(charKey)) return null;
            return AcquireLeaseByModelSpec(charKey, null, null, null);
        }

        public static SessionLease AcquireLeaseByModelSpec(
            string cacheKey,
            string modelPathOverride,
            string vocabPathOverride,
            bool? forceHeadlessOverride)
        {
            SessionLease lease;
            LoadOrAcquireCore(cacheKey, modelPathOverride, vocabPathOverride, forceHeadlessOverride, true, out lease);
            return lease;
        }

        internal static void ReleaseSessionLease(LoadedSession session)
        {
            if (session == null) return;
            object rawToDispose = null;
            lock (_sync)
            {
                if (session.ActiveRefs > 0)
                {
                    session.ActiveRefs--;
                }
                if (session.ActiveRefs <= 0 && session.EvictedOrPendingDispose && !session.Disposed)
                {
                    session.Disposed = true;
                    if (_pendingDisposeCount > 0)
                    {
                        _pendingDisposeCount--;
                    }
                    rawToDispose = session.RawSession;
                    session.RawSession = null;
                }
            }
            if (rawToDispose != null)
            {
                DisposeRawSession(rawToDispose);
            }
        }

        /// <summary>
        /// Loads (or retrieves from LRU cache) an InferenceSession for the specified cache key.
        /// Explicit modelPathOverride / vocabPathOverride / forceHeadlessOverride are exposed for
        /// deterministic unit testing of LRU eviction and thread-isolation policies.
        /// Async/concurrent inference paths MUST use AcquireLeaseByModelSpec instead.
        /// </summary>
        public static LoadedSession GetOrLoadByModelSpec(
            string cacheKey,
            string modelPathOverride,
            string vocabPathOverride,
            bool? forceHeadlessOverride)
        {
            SessionLease unusedLease;
            return LoadOrAcquireCore(cacheKey, modelPathOverride, vocabPathOverride, forceHeadlessOverride, false, out unusedLease);
        }

        private static LoadedSession LoadOrAcquireCore(
            string cacheKey,
            string modelPathOverride,
            string vocabPathOverride,
            bool? forceHeadlessOverride,
            bool acquireLease,
            out SessionLease lease)
        {
            lease = null;

            string normKey = string.IsNullOrEmpty(cacheKey) ? "" : cacheKey.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(normKey)) return null;

            Func<string, int, int, object> createHook;
            lock (_sync)
            {
                LinkedListNode<CacheNode> existing;
                if (_cache.TryGetValue(normKey, out existing))
                {
                    _lruList.Remove(existing);
                    _lruList.AddFirst(existing);
                    LoadedSession entry = existing.Value.Entry;
                    if (acquireLease)
                    {
                        entry.ActiveRefs++;
                        lease = new SessionLease(entry);
                    }
                    return entry;
                }

                // OOM circuit breaker (P2-10): fail fast when too many evicted sessions are still leased.
                if (_pendingDisposeCount >= ResolveMaxCachedSessions() + 2)
                {
                    return null;
                }

                createHook = _testCreateSessionHook;
            }

            if (createHook == null)
            {
                OrtNativeBootstrap.EnsureManagedAssemblyResolverRegistered();
                OrtNativeBootstrap.LogStartupBannerIfSelected();

                if (!OrtNativeBootstrap.EnsureInitialized())
                {
                    LogFailureOnce(normKey, "ORT native bootstrap failed: " + (OrtNativeBootstrap.LastError ?? "unknown"));
                    return null;
                }
            }

            string charKeyNorm = NormalizeCharacterKey(normKey);
            CharacterModelSpec charSpec;
            bool hasSpec = TryGetCharacterSpec(charKeyNorm, out charSpec);
            int obsFormat = hasSpec ? charSpec.ObsFormat : 28;
            int tokStride = hasSpec ? charSpec.TokFeatsStride : 22;
            int candStride = hasSpec ? charSpec.CandFeatsStride : 14;

            string modelPath;
            string vocabPath;
            string metaPath;
            if (createHook != null)
            {
                modelPath = !string.IsNullOrEmpty(modelPathOverride) ? modelPathOverride : ("mock://" + normKey);
                vocabPath = !string.IsNullOrEmpty(vocabPathOverride) ? vocabPathOverride : "";
                metaPath = "";
            }
            else
            {
                string defaultFp16File = hasSpec
                    ? charSpec.ModelFileName
                    : ("macro_" + (string.IsNullOrEmpty(charKeyNorm) ? normKey : charKeyNorm).ToLowerInvariant() + "_v28_fp16.onnx");
                string defaultFp32File = hasSpec
                    ? charSpec.Fp32ModelFileName
                    : ("macro_" + (string.IsNullOrEmpty(charKeyNorm) ? normKey : charKeyNorm).ToLowerInvariant() + "_v28_fp32.onnx");
                string defaultVocabFile = hasSpec
                    ? charSpec.VocabFileName
                    : ("vocab_" + (string.IsNullOrEmpty(charKeyNorm) ? normKey : charKeyNorm).ToLowerInvariant() + "_v28.json");
                string defaultMetaFile = hasSpec
                    ? charSpec.MetaFileName
                    : ("macro_" + (string.IsNullOrEmpty(charKeyNorm) ? normKey : charKeyNorm).ToLowerInvariant() + "_v28_meta.json");

                if (!string.IsNullOrEmpty(modelPathOverride))
                {
                    modelPath = modelPathOverride;
                }
                else
                {
                    string pref = ReadEnv("AITEAMMATE_AD_PRECISION");
                    bool preferFp32 = string.Equals(pref != null ? pref.Trim() : "", "fp32", StringComparison.OrdinalIgnoreCase);
                    modelPath = preferFp32
                        ? (ResolveAssetPath(defaultFp32File) ?? ResolveAssetPath(defaultFp16File))
                        : (ResolveAssetPath(defaultFp16File) ?? ResolveAssetPath(defaultFp32File));
                }
                vocabPath = !string.IsNullOrEmpty(vocabPathOverride)
                    ? vocabPathOverride
                    : ResolveAssetPath(defaultVocabFile);
                metaPath = ResolveAssetPath(defaultMetaFile);

                if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath))
                {
                    string modDir = ResolvePrimarySearchDir();
                    LogMissingWeightsOnce(modDir);
                    return null;
                }
                if (string.IsNullOrEmpty(vocabPath) || !File.Exists(vocabPath))
                {
                    LogFailureOnce(normKey, "Vocab JSON file not found for " + normKey + " (" + (vocabPath ?? "null") + ")");
                    return null;
                }
            }

            bool headlessMode = forceHeadlessOverride.HasValue
                ? forceHeadlessOverride.Value
                : IsHeadlessOrMultiWorkerEnvironment();
            int intraOp, interOp;
            ResolveThreadCounts(headlessMode, out intraOp, out interOp);

            LoadedSession created = null;
            object rawCreated = null;
            try
            {
                AlphaDefectVocab vocab = null;
                bool reqContentFeats = false;
                AlphaDefectContentExtractor.CachedMatrix contentMatrix = null;
                if (createHook != null)
                {
                    rawCreated = createHook(normKey, intraOp, interOp);
                    if (rawCreated == null)
                    {
                        LogFailureOnce(normKey, "Test createHook returned null for " + normKey);
                        return null;
                    }
                }
                else
                {
                    lock (_sync)
                    {
                        AlphaDefectVocab existingVocab;
                        if (hasSpec && _trackedVocabs.TryGetValue(normKey, out existingVocab) && existingVocab != null)
                        {
                            vocab = existingVocab;
                        }
                    }
                    if (vocab == null)
                    {
                        vocab = AlphaDefectVocab.LoadFromFile(vocabPath);
                    }
                    rawCreated = OrtSessionBridge.CreateSessionNoInline(modelPath, intraOp, interOp);
                    reqContentFeats = OrtSessionBridge.SessionRequiresContentFeatsNoInline(rawCreated);
                    contentMatrix = reqContentFeats
                        ? AlphaDefectContentExtractor.GetOrBuildContentMatrix(normKey, vocab, metaPath)
                        : null;
                }
                created = new LoadedSession();
                created.CharacterKey = normKey;
                created.ModelPath = modelPath;
                created.VocabPath = vocabPath;
                created.MetaPath = metaPath;
                created.ObsFormat = obsFormat;
                created.TokFeatsStride = tokStride;
                created.CandFeatsStride = candStride;
                created.IntraOpNumThreads = intraOp;
                created.InterOpNumThreads = interOp;
                created.RawSession = rawCreated;
                created.Vocab = vocab;
                created.RequiresContentFeats = reqContentFeats;
                created.ContentMatrix = contentMatrix;
                if (createHook == null && hasSpec && vocab != null)
                {
                    lock (_sync)
                    {
                        if (!_trackedVocabs.ContainsKey(normKey))
                        {
                            _trackedVocabs[normKey] = vocab;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                object failedRaw = (created != null && created.RawSession != null) ? created.RawSession : rawCreated;
                if (created != null) created.RawSession = null;
                if (failedRaw != null)
                {
                    DisposeRawSession(failedRaw);
                }
                LogFailureOnce(normKey, "Failed to create InferenceSession: " + ex.GetType().Name + ": " + ex.Message);
                return null;
            }

            List<object> toDisposeNow = null;
            LoadedSession published = null;
            lock (_sync)
            {
                LinkedListNode<CacheNode> raceNode;
                if (_cache.TryGetValue(normKey, out raceNode))
                {
                    if (created.RawSession != null)
                    {
                        toDisposeNow = new List<object>(1);
                        toDisposeNow.Add(created.RawSession);
                        created.RawSession = null;
                    }
                    created.Disposed = true;
                    _lruList.Remove(raceNode);
                    _lruList.AddFirst(raceNode);
                    published = raceNode.Value.Entry;
                    if (acquireLease)
                    {
                        published.ActiveRefs++;
                        lease = new SessionLease(published);
                    }
                }
                else
                {
                    if (acquireLease)
                    {
                        created.ActiveRefs = 1;
                        lease = new SessionLease(created);
                    }
                    CacheNode nodeData = new CacheNode();
                    nodeData.Key = normKey;
                    nodeData.Entry = created;
                    LinkedListNode<CacheNode> node = new LinkedListNode<CacheNode>(nodeData);
                    _lruList.AddFirst(node);
                    _cache[normKey] = node;
                    published = created;
                    toDisposeNow = new List<object>();
                    EnforceCapacityLocked(toDisposeNow);
                }
            }

            DisposeRawSessionList(toDisposeNow);

            if (createHook == null && object.ReferenceEquals(published, created))
            {
                LogSuccessOnce(normKey, string.Format(
                    CultureInfo.InvariantCulture,
                    "[AiTeammate][AlphaDefect] session_loaded char={0} model={1} fmt={2} intra_op={3} inter_op={4} headless={5} lru_cap={6}",
                    normKey, Path.GetFileName(modelPath), obsFormat, intraOp, interOp, headlessMode ? 1 : 0, ResolveMaxCachedSessions()));
            }

            return published;
        }

        public static List<KeyValuePair<string, AlphaDefectVocab>> GetAllTrackedVocabsByCharacter()
        {
            lock (_sync)
            {
                List<KeyValuePair<string, AlphaDefectVocab>> list = new List<KeyValuePair<string, AlphaDefectVocab>>(_trackedVocabs);
                list.Sort(delegate(KeyValuePair<string, AlphaDefectVocab> a, KeyValuePair<string, AlphaDefectVocab> b)
                {
                    return string.CompareOrdinal(a.Key, b.Key);
                });
                return list;
            }
        }

        public static List<string> GetCachedKeysInLruOrder()
        {
            lock (_sync)
            {
                List<string> keys = new List<string>(_lruList.Count);
                LinkedListNode<CacheNode> cur = _lruList.First;
                while (cur != null)
                {
                    if (cur.Value != null) keys.Add(cur.Value.Key);
                    cur = cur.Next;
                }
                return keys;
            }
        }

        private static void EnforceCapacityLocked(List<object> toDisposeNow)
        {
            int maxCap = ResolveMaxCachedSessions();
            while (_cache.Count > maxCap && _lruList.Last != null)
            {
                LinkedListNode<CacheNode> victim = _lruList.Last;
                _lruList.RemoveLast();
                if (victim.Value != null)
                {
                    _cache.Remove(victim.Value.Key);
                    LoadedSession entry = victim.Value.Entry;
                    if (entry != null)
                    {
                        bool wasAlreadyPending = entry.EvictedOrPendingDispose;
                        entry.EvictedOrPendingDispose = true;
                        if (!entry.Disposed)
                        {
                            if (entry.ActiveRefs <= 0)
                            {
                                entry.Disposed = true;
                                if (entry.RawSession != null)
                                {
                                    toDisposeNow.Add(entry.RawSession);
                                    entry.RawSession = null;
                                }
                            }
                            else if (!wasAlreadyPending)
                            {
                                _pendingDisposeCount++;
                            }
                        }
                    }
                }
                _evictionCount++;
            }
        }

        private static void DisposeRawSession(object rawSession)
        {
            if (rawSession == null) return;
            Action<object> hook;
            lock (_sync)
            {
                hook = _testDisposeSessionHook;
            }
            if (hook != null)
            {
                hook(rawSession);
            }
            else
            {
                OrtSessionBridge.DisposeSessionNoInline(rawSession);
            }
        }

        private static void DisposeRawSessionList(List<object> toDispose)
        {
            if (toDispose == null || toDispose.Count == 0) return;
            for (int i = 0; i < toDispose.Count; i++)
            {
                DisposeRawSession(toDispose[i]);
            }
        }

        public static string ResolveAssetPath(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return null;
            string envDir = ReadEnv("AITEAMMATE_ALPHADEFECT_MODEL_DIR");
            if (!string.IsNullOrEmpty(envDir))
            {
                try
                {
                    string explicitCand = Path.Combine(envDir.Trim(), fileName);
                    return File.Exists(explicitCand) ? explicitCand : null;
                }
                catch { return null; }
            }
            List<string> dirs = new List<string>();

            try
            {
                string asmLoc = typeof(AlphaDefectSessionManager).Assembly.Location;
                if (!string.IsNullOrEmpty(asmLoc))
                {
                    string asmDir = Path.GetDirectoryName(asmLoc);
                    if (!string.IsNullOrEmpty(asmDir))
                    {
                        dirs.Add(asmDir);
                        dirs.Add(Path.Combine(asmDir, "alphadefect"));
                    }
                }
            }
            catch { }

            try
            {
                string baseDir = AppContext.BaseDirectory;
                if (!string.IsNullOrEmpty(baseDir))
                {
                    dirs.Add(Path.Combine(baseDir, "mods", "AiTeammate"));
                    dirs.Add(Path.Combine(baseDir, "mods", "AiTeammate", "alphadefect"));
                    dirs.Add(baseDir);
                    dirs.Add(Path.Combine(baseDir, "alphadefect"));
                }
            }
            catch { }

            for (int i = 0; i < dirs.Count; i++)
            {
                string d = dirs[i];
                if (string.IsNullOrEmpty(d)) continue;
                try
                {
                    string candidate = Path.Combine(d, fileName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
            return null;
        }

        private static string ReadEnv(string name)
        {
            try { return Environment.GetEnvironmentVariable(name); }
            catch { return null; }
        }

        private static string ResolvePrimarySearchDir()
        {
            string envDir = ReadEnv("AITEAMMATE_ALPHADEFECT_MODEL_DIR");
            if (!string.IsNullOrEmpty(envDir)) return envDir;
            try
            {
                string asmLoc = typeof(AlphaDefectSessionManager).Assembly.Location;
                if (!string.IsNullOrEmpty(asmLoc))
                {
                    string asmDir = Path.GetDirectoryName(asmLoc);
                    if (!string.IsNullOrEmpty(asmDir)) return asmDir;
                }
            }
            catch { }
            return AppContext.BaseDirectory ?? "";
        }

        private static void LogMissingWeightsOnce(string modDir)
        {
            lock (_sync)
            {
                if (!_loggedFailures.Add("missing_onnx|" + (modDir ?? ""))) return;
            }
            string msg = "[AiTeammate][AlphaDefect] ONNX weights not found in " + (modDir ?? "<unknown>") + "; falling back cleanly to built-in neural macro backend";
            HeadlessClimbRuntime.Log(msg);
        }

        private static void LogFailureOnce(string key, string reason)
        {
            lock (_sync)
            {
                if (!_loggedFailures.Add(key + "|" + reason)) return;
            }
            HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] fallback_to_neural reason=" + reason);
        }

        private static void LogSuccessOnce(string key, string message)
        {
            lock (_sync)
            {
                if (!_loggedSuccesses.Add(key)) return;
            }
            HeadlessClimbRuntime.Log(message);
        }

        /// <summary>
        /// Nested JIT barrier: keeps SessionOptions and InferenceSession isolated from
        /// AlphaDefectSessionManager until OrtNativeBootstrap.EnsureManagedAssemblyResolverRegistered()
        /// has attached the Godot Mod ALC resolver.
        /// </summary>
        private static class OrtSessionBridge
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            public static object CreateSessionNoInline(string modelPath, int intraOp, int interOp)
            {
                SessionOptions opts = new SessionOptions();
                opts.IntraOpNumThreads = intraOp;
                opts.InterOpNumThreads = interOp;
                opts.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
                opts.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC;
                return new InferenceSession(modelPath, opts);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            public static bool SessionRequiresContentFeatsNoInline(object rawSession)
            {
                InferenceSession sess = rawSession as InferenceSession;
                if (sess == null || sess.InputMetadata == null) return false;
                return sess.InputMetadata.ContainsKey("content_feats");
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void DisposeSessionNoInline(object rawSession)
            {
                InferenceSession sess = rawSession as InferenceSession;
                if (sess != null)
                {
                    try { sess.Dispose(); }
                    catch { }
                }
            }
        }
    }
}
