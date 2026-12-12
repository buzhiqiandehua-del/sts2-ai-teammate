using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using StsPlayer = MegaCrit.Sts2.Core.Entities.Players.Player;

namespace AiTeammate
{
    /// <summary>
    /// Directive #5.268 (v1.1.1):
    /// Standalone 100% soft-reflection bridge for HextechRunes (《海克斯大乱斗》) co-op compatibility.
    /// Zero compile-time reference to HextechRunes.dll; zero overhead and zero logs when HextechRunes is absent.
    /// Automatically fulfills remote AI bot Hextech rune/act/forge/relic-option/random-grant sync choices
    /// in LocalDuoHost mode without touching singleplayer, observer mode, headless mode, or real remote co-op.
    /// </summary>
    public static class HextechCompatBridge
    {
        private const string HextechAssemblyName = "HextechRunes";
        private const string CoordinatorTypeName = "HextechRunes.HextechRuneSelectionCoordinator";
        private const string PendingSelectionTypeName = "HextechRunes.HextechRuneSelectionCoordinator+PendingRuneSelection";
        private const string CodecTypeName = "HextechRunes.HextechChoiceCodec";
        private const string WeightedOptionsTypeName = "HextechRunes.HextechWeightedRuneOptions";
        private const string ModifierTypeName = "HextechRunes.HextechMayhemModifier";
        private const string SyncedRelicChoiceTypeName = "HextechRunes.HextechSyncedRelicChoice";
        private const string RuneGrantHelperTypeName = "HextechRunes.HextechRuneGrantHelper";
        private const int MaxPerBotQueueEntries = 16;

        private sealed class HextechReflectionCache
        {
            public Assembly Assembly;
            public MethodInfo CreateRuneSelection;
            public MethodInfo CreateActSelectionApplied;
            public MethodInfo CreateRelicChoice;
            public MethodInfo CreateRandomRuneGrant;
            public MethodInfo ComputeOperationToken;
            public MethodInfo SelectRandomRuneIds;

            public PropertyInfo PendingPlayerProp;
            public PropertyInfo PendingOptionsProp;
            public PropertyInfo PendingChoiceIdProp;
            public PropertyInfo PendingIsLocalProp;

            public PropertyInfo ChoiceKindCodecKindProp;
            public PropertyInfo ChoiceKindOperationKindProp;
            public PropertyInfo ChoiceKindContextPrefixProp;

            public Type WeightedOptionsType;
            public MethodInfo ModifierGetCharacterWeight;
            public PropertyInfo ScreenCurrentRelicsProp;
        }

        private struct ChoiceKey : IEquatable<ChoiceKey>
        {
            public readonly ulong PlayerNetId;
            public readonly uint ChoiceId;

            public ChoiceKey(ulong playerNetId, uint choiceId)
            {
                PlayerNetId = playerNetId;
                ChoiceId = choiceId;
            }

            public bool Equals(ChoiceKey other)
            {
                return PlayerNetId == other.PlayerNetId && ChoiceId == other.ChoiceId;
            }

            public override bool Equals(object obj)
            {
                return obj is ChoiceKey && Equals((ChoiceKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return (PlayerNetId.GetHashCode() * 397) ^ (int)ChoiceId;
                }
            }
        }

        private sealed class CapturedRuneChoice
        {
            public int ActIndex;
            public int ChoiceOrdinal;
            public List<RelicModel> Options;
            public object RawOptions;
            public object Modifier;
            public int RoomGen;
        }

        private sealed class CapturedActApplied
        {
            public int ActIndex;
            public int ChoiceOrdinal;
            public int RoomGen;
        }

        private sealed class CapturedSyncedRelicChoice
        {
            public object CodecKind;
            public string OperationKind;
            public string ContextPrefix;
            public string RawContext;
            public string ExpectedProtocolContext;
            public List<RelicModel> Options;
            public int RoomGen;
        }

        private sealed class CapturedRandomRuneGrant
        {
            public StsPlayer Player;
            public object CandidateTypes;
            public int Count;
            public object BlockedIds;
            public string OperationContext;
            public string ExpectedProtocolContext;
            public int RoomGen;
        }

        private static readonly object _hookLock = new object();
        private static readonly HashSet<Assembly> _patchedAssemblies = new HashSet<Assembly>();
        private static Harmony _harmonyInstance;
        private static HextechReflectionCache _activeCache;
        private static bool _assemblyLoadHookRegistered = false;

        private static readonly object _stateLock = new object();
        private static readonly Dictionary<ChoiceKey, CapturedRuneChoice> _runeChoices =
            new Dictionary<ChoiceKey, CapturedRuneChoice>();
        private static readonly Dictionary<ChoiceKey, CapturedActApplied> _actAppliedChoices =
            new Dictionary<ChoiceKey, CapturedActApplied>();
        private static readonly Dictionary<ulong, List<CapturedSyncedRelicChoice>> _syncedRelicChoices =
            new Dictionary<ulong, List<CapturedSyncedRelicChoice>>();
        private static readonly Dictionary<ulong, List<CapturedRandomRuneGrant>> _randomRuneGrants =
            new Dictionary<ulong, List<CapturedRandomRuneGrant>>();

        /// <summary>
        /// Pure mode-gating helper exposed for deterministic unit verification.
        /// True only for LocalDuoHost bots (NetId &gt;= 2) outside observer/vanilla-SP/headless modes.
        /// </summary>
        public static bool CanAutoRespondByState(
            bool hasManagedAiHost,
            bool isObserverOnly,
            bool isVanillaSingleplayerSilent,
            bool isHeadlessActive,
            ulong playerNetId)
        {
            return CanAutoRespondForManagedBotByState(
                hasManagedAiHost,
                isObserverOnly,
                isVanillaSingleplayerSilent,
                isHeadlessActive,
                playerNetId,
                playerNetId >= 2UL);
        }

        public static bool CanAutoRespondForManagedBotByState(
            bool hasManagedAiHost,
            bool isObserverOnly,
            bool isVanillaSingleplayerSilent,
            bool isHeadlessActive,
            ulong playerNetId,
            bool isManagedBotId)
        {
            return hasManagedAiHost
                && !isObserverOnly
                && !isVanillaSingleplayerSilent
                && !isHeadlessActive
                && isManagedBotId
                && playerNetId != 0UL;
        }

        public static bool CanAutoRespondForBot(StsPlayer player)
        {
            if (player == null) return false;
            return CanAutoRespondForManagedBotByState(
                HybridRoomRoster.HasAnyManagedAiBot(),
                ObserverMode.IsObserverOnlyActive(),
                ObserverMode.IsVanillaSingleplayerSilent(),
                HeadlessClimbRuntime.IsHeadlessActive,
                player.NetId,
                LocalSquadManager5_209.IsAiBotNetId(player.NetId));
        }

        /// <summary>
        /// Registers an AppDomain.AssemblyLoad listener at mod startup so that even when HextechRunes'
        /// thin loader dynamically loads lib/&lt;ver&gt;/HextechRunes.dll right before LoadRunPatch,
        /// Harmony hooks are installed immediately (zero race with load-run recovery).
        /// </summary>
        public static void RegisterAssemblyLoadHook()
        {
            if (HeadlessClimbRuntime.IsHeadlessActive) return;
            lock (_hookLock)
            {
                if (!_assemblyLoadHookRegistered)
                {
                    _assemblyLoadHookRegistered = true;
                    try
                    {
                        AppDomain.CurrentDomain.AssemblyLoad += OnDomainAssemblyLoaded;
                    }
                    catch (Exception ex)
                    {
                        BattleTraceRecorder.SafePrint("[AiTeammate][HextechCompat] AssemblyLoad subscribe warning: " + ex.Message);
                    }
                }
            }
            EnsureHooksInstalledIfLoaded();
        }

        private static void OnDomainAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            try
            {
                if (args == null || args.LoadedAssembly == null) return;
                string name = null;
                try { name = args.LoadedAssembly.GetName().Name; } catch { return; }
                if (!string.Equals(name, HextechAssemblyName, StringComparison.OrdinalIgnoreCase)) return;
                EnsureHooksInstalledIfLoaded();
            }
            catch { }
        }

        /// <summary>
        /// Lazily scans loaded assemblies for HextechRunes and installs Harmony hooks strictly once per Assembly instance.
        /// Hooks themselves strictly gate on CanAutoRespondForBot(player), so installing early at startup/load-run
        /// has zero effect on vanilla singleplayer or real remote multiplayer.
        /// </summary>
        public static bool EnsureHooksInstalledIfLoaded()
        {
            if (HeadlessClimbRuntime.IsHeadlessActive)
            {
                return false;
            }

            try
            {
                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                if (loaded == null || loaded.Length == 0) return false;

                bool hookedAny = false;
                for (int i = 0; i < loaded.Length; i++)
                {
                    Assembly asm = loaded[i];
                    if (asm == null) continue;
                    string asmName = null;
                    try { asmName = asm.GetName().Name; }
                    catch { continue; }

                    if (!string.Equals(asmName, HextechAssemblyName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Thin loader HextechRunes.dll may be loaded before lib/<ver>/HextechRunes.dll.
                    // Only hook assemblies that actually contain HextechRuneSelectionCoordinator.
                    Type coordType = null;
                    try { coordType = asm.GetType(CoordinatorTypeName, false); }
                    catch { coordType = null; }
                    if (coordType == null) continue;

                    lock (_hookLock)
                    {
                        if (_patchedAssemblies.Contains(asm))
                        {
                            continue;
                        }

                        if (TryInstallHooksForAssembly(asm, coordType))
                        {
                            _patchedAssemblies.Add(asm);
                            hookedAny = true;
                        }
                    }
                }
                return hookedAny;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][HextechCompat] EnsureHooksInstalledIfLoaded exception: " + ex.Message);
                return false;
            }
        }

        public static int PatchedAssemblyCount
        {
            get
            {
                lock (_hookLock)
                {
                    return _patchedAssemblies.Count;
                }
            }
        }

        private static bool TryInstallHooksForAssembly(Assembly asm, Type coordType)
        {
            try
            {
                int resolvedTargets;
                int resolvedCodecMembers;
                MethodInfo[] targets;
                HextechReflectionCache cache = ResolveReflectionForAssembly(
                    asm, coordType, out resolvedTargets, out resolvedCodecMembers, out targets);
                if (cache == null || targets == null || resolvedTargets == 0)
                {
                    BattleTraceRecorder.SafePrint("[AiTeammate][HextechCompat] Skipped assembly missing coordinator/codec types.");
                    return false;
                }

                if (_harmonyInstance == null)
                {
                    _harmonyInstance = new Harmony("com.aiteammate.hextechcompat");
                }

                BindingFlags anyFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
                Type syncedChoiceType = asm.GetType(SyncedRelicChoiceTypeName, false);
                Type grantHelperType = asm.GetType(RuneGrantHelperTypeName, false);

                int patchedCount = 0;
                patchedCount += PatchPrefixIfFound(coordType, "SelectRuneMultiplayer", "SelectRuneMultiplayerPrefix", anyFlags);
                patchedCount += PatchPrefixIfFound(coordType, "WaitForRemoteActSelectionApplied", "WaitForRemoteActSelectionAppliedPrefix", anyFlags);
                patchedCount += PatchPrefixIfFound(syncedChoiceType, "SelectAsync", "SyncedRelicSelectAsyncPrefix", anyFlags);
                patchedCount += PatchPrefixIfFound(grantHelperType, "TryObtainRandomRunesMultiplayer", "TryObtainRandomRunesMultiplayerPrefix", anyFlags);
                patchedCount += PatchPrefixIfFound(coordType, "WaitForRemoteHextechChoice", "WaitForRemoteHextechChoicePrefix", anyFlags);

                try
                {
                    MethodInfo createResultMethod = coordType.GetMethod("CreateRuneChoiceResult", anyFlags);
                    MethodInfo createResultPostfix = typeof(HextechCompatBridge).GetMethod("CreateRuneChoiceResultPostfix", BindingFlags.Public | BindingFlags.Static);
                    if (createResultMethod != null && createResultPostfix != null)
                    {
                        _harmonyInstance.Patch(createResultMethod, null, new HarmonyMethod(createResultPostfix));
                    }
                }
                catch { }

                _activeCache = cache;
                if (patchedCount > 0)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        CultureInfo.InvariantCulture,
                        "[AiTeammate][HextechCompat] Hooks installed cleanly for {0} (methodsPatched={1}, codecMembers={2}).",
                        asm.FullName, patchedCount, resolvedCodecMembers));
                    return true;
                }

                BattleTraceRecorder.SafePrint(string.Format(
                    CultureInfo.InvariantCulture,
                    "[AiTeammate][HextechCompat] Zero Harmony hooks active for {0} (resolvedTargets={1}).",
                    asm.FullName, resolvedTargets));
                return false;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][HextechCompat] TryInstallHooksForAssembly failed: " + ex.Message);
                return false;
            }
        }

        public static bool TryResolveReflectionForAssembly(Assembly asm, out int resolvedTargets, out int resolvedCodecMembers)
        {
            resolvedTargets = 0;
            resolvedCodecMembers = 0;
            if (asm == null) return false;
            Type coordType = null;
            try { coordType = asm.GetType(CoordinatorTypeName, false); }
            catch { coordType = null; }
            if (coordType == null) return false;

            MethodInfo[] targets;
            HextechReflectionCache cache = ResolveReflectionForAssembly(
                asm, coordType, out resolvedTargets, out resolvedCodecMembers, out targets);
            return cache != null && resolvedTargets == 5 && resolvedCodecMembers == 13;
        }

        private static HextechReflectionCache ResolveReflectionForAssembly(
            Assembly asm,
            Type coordType,
            out int resolvedTargets,
            out int resolvedCodecMembers,
            out MethodInfo[] targetMethods)
        {
            resolvedTargets = 0;
            resolvedCodecMembers = 0;
            targetMethods = null;
            if (asm == null || coordType == null) return null;

            Type codecType = asm.GetType(CodecTypeName, false);
            Type pendingType = asm.GetType(PendingSelectionTypeName, false);
            Type syncedChoiceType = asm.GetType(SyncedRelicChoiceTypeName, false);
            Type grantHelperType = asm.GetType(RuneGrantHelperTypeName, false);
            if (codecType == null || pendingType == null) return null;

            BindingFlags anyFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            HextechReflectionCache cache = new HextechReflectionCache();
            cache.Assembly = asm;
            cache.CreateRuneSelection = codecType.GetMethod("CreateRuneSelection", anyFlags);
            cache.CreateActSelectionApplied = codecType.GetMethod("CreateActSelectionApplied", anyFlags);
            cache.CreateRelicChoice = codecType.GetMethod("CreateRelicChoice", anyFlags);
            cache.CreateRandomRuneGrant = codecType.GetMethod("CreateRandomRuneGrant", anyFlags);
            cache.ComputeOperationToken = codecType.GetMethod("ComputeOperationToken", anyFlags);
            cache.SelectRandomRuneIds = grantHelperType != null ? grantHelperType.GetMethod("SelectRandomRuneIds", anyFlags) : null;

            cache.PendingPlayerProp = pendingType.GetProperty("Player", anyFlags);
            cache.PendingOptionsProp = pendingType.GetProperty("Options", anyFlags);
            cache.PendingChoiceIdProp = pendingType.GetProperty("ChoiceId", anyFlags);
            cache.PendingIsLocalProp = pendingType.GetProperty("IsLocal", anyFlags);

            if (syncedChoiceType != null)
            {
                Type choiceKindType = syncedChoiceType.GetNestedType("ChoiceKind", BindingFlags.Public | BindingFlags.NonPublic);
                if (choiceKindType != null)
                {
                    cache.ChoiceKindCodecKindProp = choiceKindType.GetProperty("CodecKind", anyFlags);
                    cache.ChoiceKindOperationKindProp = choiceKindType.GetProperty("OperationKind", anyFlags);
                    cache.ChoiceKindContextPrefixProp = choiceKindType.GetProperty("ContextPrefix", anyFlags);
                }
            }

            cache.WeightedOptionsType = asm.GetType(WeightedOptionsTypeName, false);
            Type modType = asm.GetType(ModifierTypeName, false);
            if (modType != null)
            {
                cache.ModifierGetCharacterWeight = modType.GetMethod("GetCharacterRuneWeight", anyFlags);
            }
            Type screenType = asm.GetType("HextechRunes.HextechRuneSelectionScreen", false);
            if (screenType != null)
            {
                cache.ScreenCurrentRelicsProp = screenType.GetProperty("CurrentRelics", anyFlags);
            }

            object[] members = new object[]
            {
                cache.CreateRuneSelection, cache.CreateActSelectionApplied, cache.CreateRelicChoice,
                cache.CreateRandomRuneGrant, cache.ComputeOperationToken, cache.SelectRandomRuneIds,
                cache.PendingPlayerProp, cache.PendingOptionsProp, cache.PendingChoiceIdProp, cache.PendingIsLocalProp,
                cache.ChoiceKindCodecKindProp, cache.ChoiceKindOperationKindProp, cache.ChoiceKindContextPrefixProp
            };
            for (int i = 0; i < members.Length; i++)
            {
                if (members[i] != null) resolvedCodecMembers++;
            }

            targetMethods = new MethodInfo[]
            {
                coordType.GetMethod("SelectRuneMultiplayer", anyFlags),
                coordType.GetMethod("WaitForRemoteActSelectionApplied", anyFlags),
                syncedChoiceType != null ? syncedChoiceType.GetMethod("SelectAsync", anyFlags) : null,
                grantHelperType != null ? grantHelperType.GetMethod("TryObtainRandomRunesMultiplayer", anyFlags) : null,
                coordType.GetMethod("WaitForRemoteHextechChoice", anyFlags)
            };
            for (int i = 0; i < targetMethods.Length; i++)
            {
                if (targetMethods[i] != null) resolvedTargets++;
            }
            return cache;
        }

        private static int PatchPrefixIfFound(Type targetType, string targetMethodName, string prefixMethodName, BindingFlags flags)
        {
            if (targetType == null) return 0;
            try
            {
                MethodInfo targetMethod = targetType.GetMethod(targetMethodName, flags);
                MethodInfo prefixMethod = typeof(HextechCompatBridge).GetMethod(prefixMethodName, BindingFlags.Public | BindingFlags.Static);
                if (targetMethod == null || prefixMethod == null)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        CultureInfo.InvariantCulture,
                        "[AiTeammate][HextechCompat] Method missing for hook {0}.{1}",
                        targetType.FullName, targetMethodName));
                    return 0;
                }
                _harmonyInstance.Patch(targetMethod, new HarmonyMethod(prefixMethod), null);
                return 1;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint(string.Format(
                    CultureInfo.InvariantCulture,
                    "[AiTeammate][HextechCompat] Failed patching {0}.{1}: {2}",
                    targetType.FullName, targetMethodName, ex.Message));
                return 0;
            }
        }

        // --- Stage 1..4 Harmony Prefixes (soft-typed object signatures, zero HextechRunes reference) ---

        public static void SelectRuneMultiplayerPrefix(object modifier, object selection, int actIndex, int choiceOrdinal)
        {
            try
            {
                if (selection == null) return;
                HextechReflectionCache cache = _activeCache;
                if (cache == null) return;

                bool isLocal = cache.PendingIsLocalProp != null && Convert.ToBoolean(cache.PendingIsLocalProp.GetValue(selection, null));
                if (isLocal) return;

                StsPlayer player = cache.PendingPlayerProp != null ? cache.PendingPlayerProp.GetValue(selection, null) as StsPlayer : null;
                if (!CanAutoRespondForBot(player)) return;

                uint choiceId = cache.PendingChoiceIdProp != null ? Convert.ToUInt32(cache.PendingChoiceIdProp.GetValue(selection, null), CultureInfo.InvariantCulture) : 0U;
                object rawOptions = cache.PendingOptionsProp != null ? cache.PendingOptionsProp.GetValue(selection, null) : null;
                List<RelicModel> options = ExtractRelicOptions(rawOptions);

                RecordRuneChoice(player.NetId, choiceId, actIndex, choiceOrdinal, options, rawOptions, modifier, ReloadGenerationWatchdog5_262.RunGen);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][HextechCompat] SelectRuneMultiplayerPrefix error: " + ex.Message);
            }
        }

        public static void WaitForRemoteActSelectionAppliedPrefix(StsPlayer player, uint choiceId, int actIndex, int choiceOrdinal)
        {
            try
            {
                if (!CanAutoRespondForBot(player)) return;
                RecordActSelectionApplied(player.NetId, choiceId, actIndex, choiceOrdinal, ReloadGenerationWatchdog5_262.RunGen);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][HextechCompat] WaitForRemoteActSelectionAppliedPrefix error: " + ex.Message);
            }
        }

        public static void SyncedRelicSelectAsyncPrefix(object kind, StsPlayer player, object options, string context, bool syncMultiplayerChoice)
        {
            try
            {
                if (!syncMultiplayerChoice || !CanAutoRespondForBot(player) || kind == null) return;
                HextechReflectionCache cache = _activeCache;
                if (cache == null) return;

                object codecKind = cache.ChoiceKindCodecKindProp != null ? cache.ChoiceKindCodecKindProp.GetValue(kind, null) : null;
                string opKind = cache.ChoiceKindOperationKindProp != null ? cache.ChoiceKindOperationKindProp.GetValue(kind, null) as string : null;
                string ctxPrefix = cache.ChoiceKindContextPrefixProp != null ? cache.ChoiceKindContextPrefixProp.GetValue(kind, null) as string : null;
                if (codecKind == null || string.IsNullOrEmpty(opKind) || string.IsNullOrEmpty(ctxPrefix)) return;

                List<RelicModel> relicList = ExtractRelicOptions(options);
                RecordSyncedRelicChoice(player.NetId, codecKind, opKind, ctxPrefix, context ?? "", relicList, ReloadGenerationWatchdog5_262.RunGen);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][HextechCompat] SyncedRelicSelectAsyncPrefix error: " + ex.Message);
            }
        }

        public static void TryObtainRandomRunesMultiplayerPrefix(StsPlayer player, object candidateTypes, int count, object blockedIds, string operationContext)
        {
            try
            {
                if (!CanAutoRespondForBot(player)) return;
                RecordRandomRuneGrant(player, candidateTypes, count, blockedIds, operationContext ?? "", ReloadGenerationWatchdog5_262.RunGen);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][HextechCompat] TryObtainRandomRunesMultiplayerPrefix error: " + ex.Message);
            }
        }

        // --- Unified Stage 5 Prefix: WaitForRemoteHextechChoice ---

        public static bool WaitForRemoteHextechChoicePrefix(
            RunState runState,
            StsPlayer player,
            uint choiceId,
            Func<PlayerChoiceResult, bool> isExpected,
            string context)
        {
            try
            {
                if (!CanAutoRespondForBot(player)) return true;

                int capturedRunGen = ReloadGenerationWatchdog5_262.RunGen;
                string safeContext = context ?? "";
                HextechReflectionCache cache = _activeCache;
                if (cache == null) return true;

                PlayerChoiceResult result = BuildChoiceResultForContext(
                    cache, runState, player, choiceId, safeContext, capturedRunGen);
                if (result == null) return true;

                if (isExpected != null)
                {
                    bool ok = false;
                    try { ok = isExpected(result); }
                    catch (Exception exCheck)
                    {
                        BattleTraceRecorder.SafePrint(string.Format(
                            CultureInfo.InvariantCulture,
                            "[AiTeammate][HextechCompat] isExpected threw for P{0} choiceId={1} context={2}: {3}",
                            player.NetId, choiceId, safeContext, exCheck.Message));
                        return true;
                    }
                    if (!ok)
                    {
                        BattleTraceRecorder.SafePrint(string.Format(
                            CultureInfo.InvariantCulture,
                            "[AiTeammate][HextechCompat] Skipped reply rejected by isExpected: P{0} choiceId={1} context={2} type={3}",
                            player.NetId, choiceId, safeContext, result.ChoiceType));
                        return true;
                    }
                }

                if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen))
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        CultureInfo.InvariantCulture,
                        "[AiTeammate][HextechCompat] Dropped stale reply before dispatch (run changed): P{0} choiceId={1} context={2}",
                        player.NetId, choiceId, safeContext));
                    return true;
                }

                NetPlayerChoiceResult netRes = result.ToNetData();
                bool scheduled = LocalDuoHost.SendBotPlayerChoiceFromBridge(player.NetId, choiceId, netRes, capturedRunGen);
                BattleTraceRecorder.SafePrint(string.Format(
                    CultureInfo.InvariantCulture,
                    "[AiTeammate][HextechCompat] Auto-replied P{0} choiceId={1} context=\"{2}\" scheduled={3}",
                    player.NetId, choiceId, safeContext, scheduled));
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][HextechCompat] WaitForRemoteHextechChoicePrefix error: " + ex.Message);
            }
            return true;
        }

        private static PlayerChoiceResult BuildChoiceResultForContext(
            HextechReflectionCache cache,
            RunState runState,
            StsPlayer player,
            uint choiceId,
            string context,
            int roomGen)
        {
            if (context.StartsWith("rune-choice ", StringComparison.Ordinal))
            {
                CapturedRuneChoice runeCap = TakeRuneChoice(player.NetId, choiceId, roomGen);
                if (runeCap == null || runeCap.Options == null || runeCap.Options.Count == 0 || cache.CreateRuneSelection == null)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        CultureInfo.InvariantCulture,
                        "[AiTeammate][HextechCompat] Missing rune-choice context for P{0} choiceId={1} context=\"{2}\"",
                        player.NetId, choiceId, context));
                    return null;
                }

                int selectedIdx = PickBestHextechRelicIndex(player, runState ?? player.RunState, runeCap.Options, "rune-choice");
                if (selectedIdx < 0 || selectedIdx >= runeCap.Options.Count) selectedIdx = 0;

                List<ModelId> seenIds = new List<ModelId>(runeCap.Options.Count);
                for (int i = 0; i < runeCap.Options.Count; i++)
                {
                    RelicModel rm = runeCap.Options[i];
                    if (rm != null && rm.Id != null)
                    {
                        seenIds.Add(rm.Id);
                    }
                }

                object finalOptionsArg = EnsureWeightedRuneOptions(cache, player, runeCap);
                return cache.CreateRuneSelection.Invoke(null, new object[]
                {
                    runeCap.ActIndex,
                    runeCap.ChoiceOrdinal,
                    selectedIdx,
                    new int[0],
                    finalOptionsArg,
                    seenIds
                }) as PlayerChoiceResult;
            }

            if (context.StartsWith("act-selection-applied ", StringComparison.Ordinal))
            {
                CapturedActApplied actCap = TakeActSelectionApplied(player.NetId, choiceId, roomGen);
                if (actCap == null || cache.CreateActSelectionApplied == null)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        CultureInfo.InvariantCulture,
                        "[AiTeammate][HextechCompat] Missing act-selection-applied context for P{0} choiceId={1} context=\"{2}\"",
                        player.NetId, choiceId, context));
                    return null;
                }

                return cache.CreateActSelectionApplied.Invoke(null, new object[]
                {
                    actCap.ActIndex,
                    actCap.ChoiceOrdinal
                }) as PlayerChoiceResult;
            }

            if (context.StartsWith("random-rune-grant ", StringComparison.Ordinal))
            {
                CapturedRandomRuneGrant grantCap = TakeMatchingRandomRuneGrant(player.NetId, context, roomGen);
                if (grantCap == null || cache.SelectRandomRuneIds == null || cache.ComputeOperationToken == null || cache.CreateRandomRuneGrant == null)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        CultureInfo.InvariantCulture,
                        "[AiTeammate][HextechCompat] Missing random-rune-grant context for P{0} choiceId={1} context=\"{2}\"",
                        player.NetId, choiceId, context));
                    return null;
                }

                object runeIds = cache.SelectRandomRuneIds.Invoke(null, new object[]
                {
                    player,
                    grantCap.CandidateTypes,
                    grantCap.Count,
                    grantCap.BlockedIds
                });
                int token = Convert.ToInt32(cache.ComputeOperationToken.Invoke(null, new object[]
                {
                    "random-rune-grant",
                    choiceId,
                    player.NetId,
                    grantCap.OperationContext
                }), CultureInfo.InvariantCulture);
                return cache.CreateRandomRuneGrant.Invoke(null, new object[] { token, runeIds }) as PlayerChoiceResult;
            }

            CapturedSyncedRelicChoice relicCap = TakeMatchingSyncedRelicChoice(player.NetId, context, roomGen);
            if (relicCap != null)
            {
                if (relicCap.Options == null || relicCap.Options.Count == 0 || cache.ComputeOperationToken == null || cache.CreateRelicChoice == null)
                {
                    return null;
                }

                int selectedIdx = PickBestHextechRelicIndex(player, runState ?? player.RunState, relicCap.Options, relicCap.ContextPrefix);
                if (selectedIdx < 0 || selectedIdx >= relicCap.Options.Count) selectedIdx = 0;

                int token = Convert.ToInt32(cache.ComputeOperationToken.Invoke(null, new object[]
                {
                    relicCap.OperationKind,
                    choiceId,
                    player.NetId,
                    relicCap.RawContext
                }), CultureInfo.InvariantCulture);
                return cache.CreateRelicChoice.Invoke(null, new object[]
                {
                    relicCap.CodecKind,
                    token,
                    selectedIdx,
                    relicCap.Options
                }) as PlayerChoiceResult;
            }

            return null;
        }

        // --- Human P1 Hextech Observation Postfix (#5.269) ---

        public static void CreateRuneChoiceResultPostfix(object screen, RelicModel selectedRelic)
        {
            try
            {
                if (!ModAdaptiveLedger.Enabled || HeadlessClimbRuntime.IsHeadlessActive || ObserverMode.IsVanillaSingleplayerSilent())
                {
                    return;
                }
                if (screen == null || selectedRelic == null || !ModTextSemanticScorer.IsThirdPartyModEntity(selectedRelic))
                {
                    return;
                }

                HextechReflectionCache cache = _activeCache;
                object rawRelics = (cache != null && cache.ScreenCurrentRelicsProp != null)
                    ? cache.ScreenCurrentRelicsProp.GetValue(screen, null)
                    : null;
                List<RelicModel> relics = ExtractRelicOptions(rawRelics);
                List<AbstractModel> offered = new List<AbstractModel>(relics.Count);
                for (int i = 0; i < relics.Count; i++)
                {
                    if (relics[i] != null && ModTextSemanticScorer.IsThirdPartyModEntity(relics[i]))
                    {
                        offered.Add(relics[i]);
                    }
                }
                if (offered.Count > 0)
                {
                    ModAdaptiveLedger.RecordHumanPairwiseModelChoice("hextech_rune", selectedRelic, offered);
                }
            }
            catch { }
        }

        // --- Relic Option Scoring (reuse ModAdaptiveLedger / RelicSemanticRegistry with deterministic index 0 fallback) ---

        public static int PickBestHextechRelicIndex(StsPlayer player, IRunState runState, IReadOnlyList<RelicModel> options, string context)
        {
            if (options == null || options.Count == 0) return -1;
            if (options.Count == 1) return options[0] != null ? 0 : -1;

            int fallbackIdx = FirstNonNullIndex(options);
            if (fallbackIdx < 0) return -1;

            try
            {
                if (ModAdaptiveLedger.Enabled)
                {
                    bool anyThirdParty = false;
                    double[] modScores = new double[options.Count];
                    for (int i = 0; i < options.Count; i++)
                    {
                        RelicModel rm = options[i];
                        if (rm == null)
                        {
                            modScores[i] = double.MinValue;
                            continue;
                        }
                        if (ModTextSemanticScorer.IsThirdPartyModEntity(rm))
                        {
                            anyThirdParty = true;
                            modScores[i] = ModAdaptiveLedger.ScoreModRelicOrRune(rm);
                        }
                        else
                        {
                            modScores[i] = 0.0;
                        }
                    }
                    if (anyThirdParty)
                    {
                        int bestMod = PickBestIndexFromScores(modScores, options);
                        return bestMod >= 0 ? bestMod : fallbackIdx;
                    }
                }

                if (player == null || runState == null)
                {
                    return fallbackIdx;
                }

                double[] staticBases;
                double[] centeredNn;
                double[] rawDs;
                double[] rawCa;
                double[] scores = RelicSemanticRegistry.ScoreRelicScreenCandidates(
                    options, player, runState, context ?? "hextech", false,
                    out staticBases, out centeredNn, out rawDs, out rawCa);
                int best = PickBestIndexFromScores(scores, options);
                return best >= 0 ? best : fallbackIdx;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrint("[AiTeammate][HextechCompat] PickBestHextechRelicIndex fallback to 0: " + ex.Message);
                return fallbackIdx;
            }
        }

        /// <summary>
        /// Pure score-argmax helper usable offline by unit tests.
        /// Ignores NaN / Infinity / MinValue entries and returns first valid slot if none beat MinValue.
        /// </summary>
        public static int PickBestIndexFromScores(double[] scores, IReadOnlyList<RelicModel> options)
        {
            if (options == null || options.Count == 0) return -1;
            int fallback = FirstNonNullIndex(options);
            if (scores == null || scores.Length == 0) return fallback;

            int count = Math.Min(scores.Length, options.Count);
            int bestIdx = -1;
            double bestScore = double.NegativeInfinity;
            for (int i = 0; i < count; i++)
            {
                if (options[i] == null) continue;
                double s = scores[i];
                if (double.IsNaN(s) || double.IsInfinity(s) || s <= double.MinValue / 2.0) continue;
                if (s > bestScore)
                {
                    bestScore = s;
                    bestIdx = i;
                }
            }
            return bestIdx >= 0 ? bestIdx : fallback;
        }

        private static int FirstNonNullIndex(IReadOnlyList<RelicModel> options)
        {
            if (options == null) return -1;
            for (int i = 0; i < options.Count; i++)
            {
                if (options[i] != null) return i;
            }
            return -1;
        }

        private static List<RelicModel> ExtractRelicOptions(object rawOptions)
        {
            List<RelicModel> list = new List<RelicModel>();
            IEnumerable enumerable = rawOptions as IEnumerable;
            if (enumerable == null) return list;
            foreach (object item in enumerable)
            {
                RelicModel rm = item as RelicModel;
                if (rm != null)
                {
                    list.Add(rm);
                }
            }
            return list;
        }

        // --- Thread-safe capture stores + RoomGen expiry & SL reload purge ---

        public static void RecordRuneChoice(ulong playerNetId, uint choiceId, int actIndex, int choiceOrdinal, List<RelicModel> options, int roomGen)
        {
            RecordRuneChoice(playerNetId, choiceId, actIndex, choiceOrdinal, options, null, null, roomGen);
        }

        private static void RecordRuneChoice(ulong playerNetId, uint choiceId, int actIndex, int choiceOrdinal, List<RelicModel> options, object rawOptions, object modifier, int roomGen)
        {
            lock (_stateLock)
            {
                _runeChoices[new ChoiceKey(playerNetId, choiceId)] = new CapturedRuneChoice
                {
                    ActIndex = actIndex,
                    ChoiceOrdinal = choiceOrdinal,
                    Options = options ?? new List<RelicModel>(),
                    RawOptions = rawOptions,
                    Modifier = modifier,
                    RoomGen = roomGen
                };
            }
        }

        private static object EnsureWeightedRuneOptions(HextechReflectionCache cache, StsPlayer player, CapturedRuneChoice runeCap)
        {
            if (runeCap == null) return null;
            if (cache != null && cache.WeightedOptionsType != null)
            {
                if (runeCap.RawOptions != null && cache.WeightedOptionsType.IsInstanceOfType(runeCap.RawOptions))
                {
                    return runeCap.RawOptions;
                }
                try
                {
                    int weightPercent = 100;
                    if (runeCap.Modifier != null && cache.ModifierGetCharacterWeight != null && player != null)
                    {
                        weightPercent = Convert.ToInt32(
                            cache.ModifierGetCharacterWeight.Invoke(runeCap.Modifier, new object[] { player.NetId }),
                            CultureInfo.InvariantCulture);
                    }
                    object wrapped = Activator.CreateInstance(cache.WeightedOptionsType, new object[] { runeCap.Options, weightPercent });
                    if (wrapped != null) return wrapped;
                }
                catch (Exception ex)
                {
                    BattleTraceRecorder.SafePrint("[AiTeammate][HextechCompat] EnsureWeightedRuneOptions fallback: " + ex.Message);
                }
            }
            return runeCap.RawOptions ?? (object)runeCap.Options;
        }

        public static bool TryPeekRuneChoiceMeta(ulong playerNetId, uint choiceId, int currentRoomGen, out int actIndex, out int choiceOrdinal, out int optionCount)
        {
            actIndex = -1;
            choiceOrdinal = -1;
            optionCount = 0;
            lock (_stateLock)
            {
                CapturedRuneChoice cap;
                if (!_runeChoices.TryGetValue(new ChoiceKey(playerNetId, choiceId), out cap) || cap == null) return false;
                if (cap.RoomGen != currentRoomGen) return false;
                actIndex = cap.ActIndex;
                choiceOrdinal = cap.ChoiceOrdinal;
                optionCount = cap.Options != null ? cap.Options.Count : 0;
                return true;
            }
        }

        private static CapturedRuneChoice TakeRuneChoice(ulong playerNetId, uint choiceId, int currentRoomGen)
        {
            lock (_stateLock)
            {
                ChoiceKey key = new ChoiceKey(playerNetId, choiceId);
                CapturedRuneChoice cap;
                if (!_runeChoices.TryGetValue(key, out cap)) return null;
                _runeChoices.Remove(key);
                if (cap == null || cap.RoomGen != currentRoomGen) return null;
                return cap;
            }
        }

        public static void RecordActSelectionApplied(ulong playerNetId, uint choiceId, int actIndex, int choiceOrdinal, int roomGen)
        {
            lock (_stateLock)
            {
                _actAppliedChoices[new ChoiceKey(playerNetId, choiceId)] = new CapturedActApplied
                {
                    ActIndex = actIndex,
                    ChoiceOrdinal = choiceOrdinal,
                    RoomGen = roomGen
                };
            }
        }

        private static CapturedActApplied TakeActSelectionApplied(ulong playerNetId, uint choiceId, int currentRoomGen)
        {
            lock (_stateLock)
            {
                ChoiceKey key = new ChoiceKey(playerNetId, choiceId);
                CapturedActApplied cap;
                if (!_actAppliedChoices.TryGetValue(key, out cap)) return null;
                _actAppliedChoices.Remove(key);
                if (cap == null || cap.RoomGen != currentRoomGen) return null;
                return cap;
            }
        }

        private static void RecordSyncedRelicChoice(
            ulong playerNetId,
            object codecKind,
            string opKind,
            string ctxPrefix,
            string rawContext,
            List<RelicModel> options,
            int roomGen)
        {
            lock (_stateLock)
            {
                List<CapturedSyncedRelicChoice> list;
                if (!_syncedRelicChoices.TryGetValue(playerNetId, out list))
                {
                    list = new List<CapturedSyncedRelicChoice>();
                    _syncedRelicChoices[playerNetId] = list;
                }
                PruneStaleQueue(_syncedRelicChoices[playerNetId], roomGen, delegate(CapturedSyncedRelicChoice c) { return c.RoomGen; });
                if (list.Count >= MaxPerBotQueueEntries)
                {
                    list.RemoveAt(0);
                }
                list.Add(new CapturedSyncedRelicChoice
                {
                    CodecKind = codecKind,
                    OperationKind = opKind,
                    ContextPrefix = ctxPrefix,
                    RawContext = rawContext ?? "",
                    ExpectedProtocolContext = string.Concat(ctxPrefix, " ", rawContext ?? ""),
                    Options = options ?? new List<RelicModel>(),
                    RoomGen = roomGen
                });
            }
        }

        private static CapturedSyncedRelicChoice TakeMatchingSyncedRelicChoice(ulong playerNetId, string protocolContext, int currentRoomGen)
        {
            lock (_stateLock)
            {
                List<CapturedSyncedRelicChoice> list;
                if (!_syncedRelicChoices.TryGetValue(playerNetId, out list) || list == null || list.Count == 0)
                {
                    return null;
                }
                PruneStaleQueue(list, currentRoomGen, delegate(CapturedSyncedRelicChoice c) { return c.RoomGen; });
                for (int i = 0; i < list.Count; i++)
                {
                    CapturedSyncedRelicChoice candidate = list[i];
                    if (candidate != null && string.Equals(candidate.ExpectedProtocolContext, protocolContext, StringComparison.Ordinal))
                    {
                        list.RemoveAt(i);
                        return candidate;
                    }
                }
                return null;
            }
        }

        private static void RecordRandomRuneGrant(StsPlayer player, object candidateTypes, int count, object blockedIds, string opContext, int roomGen)
        {
            if (player == null) return;
            lock (_stateLock)
            {
                List<CapturedRandomRuneGrant> list;
                if (!_randomRuneGrants.TryGetValue(player.NetId, out list))
                {
                    list = new List<CapturedRandomRuneGrant>();
                    _randomRuneGrants[player.NetId] = list;
                }
                PruneStaleQueue(list, roomGen, delegate(CapturedRandomRuneGrant g) { return g.RoomGen; });
                if (list.Count >= MaxPerBotQueueEntries)
                {
                    list.RemoveAt(0);
                }
                list.Add(new CapturedRandomRuneGrant
                {
                    Player = player,
                    CandidateTypes = candidateTypes,
                    Count = count,
                    BlockedIds = blockedIds,
                    OperationContext = opContext ?? "",
                    ExpectedProtocolContext = string.Concat("random-rune-grant ", opContext ?? ""),
                    RoomGen = roomGen
                });
            }
        }

        private static CapturedRandomRuneGrant TakeMatchingRandomRuneGrant(ulong playerNetId, string protocolContext, int currentRoomGen)
        {
            lock (_stateLock)
            {
                List<CapturedRandomRuneGrant> list;
                if (!_randomRuneGrants.TryGetValue(playerNetId, out list) || list == null || list.Count == 0)
                {
                    return null;
                }
                PruneStaleQueue(list, currentRoomGen, delegate(CapturedRandomRuneGrant g) { return g.RoomGen; });
                for (int i = 0; i < list.Count; i++)
                {
                    CapturedRandomRuneGrant candidate = list[i];
                    if (candidate != null && string.Equals(candidate.ExpectedProtocolContext, protocolContext, StringComparison.Ordinal))
                    {
                        list.RemoveAt(i);
                        return candidate;
                    }
                }
                return null;
            }
        }

        private static void PruneStaleQueue<T>(List<T> list, int currentRoomGen, Func<T, int> roomGenSelector)
        {
            if (list == null || list.Count == 0) return;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                T item = list[i];
                if (item == null || roomGenSelector(item) != currentRoomGen)
                {
                    list.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// Clears all captured Hextech choice contexts on fast-SL reload, run change, or room transition cleanup.
        /// Invoked by ReloadGenerationWatchdog5_262.PurgeAllTransientStates.
        /// </summary>
        public static void ClearTransientStateForReload(string reason)
        {
            int clearedCount = 0;
            lock (_stateLock)
            {
                clearedCount += _runeChoices.Count;
                clearedCount += _actAppliedChoices.Count;
                foreach (KeyValuePair<ulong, List<CapturedSyncedRelicChoice>> kv in _syncedRelicChoices)
                {
                    if (kv.Value != null) clearedCount += kv.Value.Count;
                }
                foreach (KeyValuePair<ulong, List<CapturedRandomRuneGrant>> kv in _randomRuneGrants)
                {
                    if (kv.Value != null) clearedCount += kv.Value.Count;
                }
                _runeChoices.Clear();
                _actAppliedChoices.Clear();
                _syncedRelicChoices.Clear();
                _randomRuneGrants.Clear();
            }
            if (clearedCount > 0)
            {
                BattleTraceRecorder.SafePrint(string.Format(
                    CultureInfo.InvariantCulture,
                    "[AiTeammate][HextechCompat] Cleared {0} transient capture(s) reason={1}",
                    clearedCount, reason ?? "reload"));
            }
        }

        public static int GetTotalCapturedCountForTests()
        {
            lock (_stateLock)
            {
                int total = _runeChoices.Count + _actAppliedChoices.Count;
                foreach (KeyValuePair<ulong, List<CapturedSyncedRelicChoice>> kv in _syncedRelicChoices)
                {
                    if (kv.Value != null) total += kv.Value.Count;
                }
                foreach (KeyValuePair<ulong, List<CapturedRandomRuneGrant>> kv in _randomRuneGrants)
                {
                    if (kv.Value != null) total += kv.Value.Count;
                }
                return total;
            }
        }
    }
}
