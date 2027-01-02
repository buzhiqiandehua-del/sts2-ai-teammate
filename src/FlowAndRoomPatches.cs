using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using AiTeammate.AlphaDefect;
using AiTeammate.AlphaDefect;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AiTeammate
{
	public static class FlowActions
	{
		public static object Invoke(object target, string method, params object[] args)
		{
			if (target == null)
			{
				return null;
			}
			MethodInfo methodInfo = AccessTools.Method(target.GetType(), method);
			if (methodInfo != null)
			{
				return methodInfo.Invoke(target, args);
			}
			return null;
		}
	}

	public static class FlowCoordinator
	{
		public enum P2EventMachineState
		{
			Idle,
			PendingInitial,
			Submitted,
			WaitingSubPage,
			PendingNextChoice,
			Completed,
			FailedOpen
		}

		public enum CombatReviewMode
		{
			Off,
			FirstRoundOnly,
			EveryRound
		}

		public class P2ShopPlanItem
		{
			public string Kind;

			public object Entry;

			public string Id;

			public string Name;

			public int Price;

			public double BaseScore;

			public double NetScore;

			public CardModel TargetRemovalCard;

			public bool IsHighQualityCard;
		}

		private sealed class ReferenceEqualityComparer : IEqualityComparer<object>
		{
			public static readonly ReferenceEqualityComparer Instance = new ReferenceEqualityComparer();

			public new bool Equals(object x, object y)
			{
				return object.ReferenceEquals(x, y);
			}

			public int GetHashCode(object obj)
			{
				return (obj != null) ? RuntimeHelpers.GetHashCode(obj) : 0;
			}
		}

		private const int MaxP2EventChoices = 8;

		private const double P2EventSubmitTimeoutSeconds = 2.0;

		private const double P2EventSubChoiceTimeoutSeconds = 15.0;

		private const double P2EventEmptyOptionsTimeoutSeconds = 5.0;

		private const double P1CardSelectionPendingSeconds = 12.0;

		private static bool _rawAutoRouteFollowEnabled = true;

		private static bool _rawAutoCardRewardEnabled = true;

		private static bool _rawAutoEventEnabled = true;

		private static bool _rawAutoRestSiteEnabled = true;

		private static bool _rawAutoNeowEnabled = true;

		private static bool _rawShopCardRemovalEnabled = true;

		private static bool _rawAutoShopEnabled = true;

		public static volatile bool IsExecutingP2AutoRemoval = false;

		public static Player CurrentAutoRemovalPlayer = null;

		public static volatile bool IsExecutingP2AutoShop = false;

		/// <summary>
		/// M2.12: true for the WHOLE ExecuteAllBotsShopVisitAsync multi-bot loop (P2 -> P3 -> P4),
		/// so the shop-exit / map-vote gate has no hand-over vacuum window between bots.
		/// </summary>
		public static volatile bool IsExecutingShopBatch = false;

		/// <summary>M2.12: hard cap for deferring a map vote / bot follow while the shop gate is active.</summary>
		private const double ShopVisitGateHardCapSeconds = 8.0;

		private static readonly object ShopExitBarrierSync = new object();

		private static readonly HashSet<string> ShopExitMarkedKeys = new HashSet<string>();

		private static string ShopExitBarrierRunGen = null;

		private static MethodInfo _merchantMarkPlayerLeavingMethod = null;

		private static bool _merchantMarkPlayerLeavingResolved = false;

		public static string LastShopRemovalTargetCardId = null;
		public static readonly HashSet<string> RecordedRemovalFingerprints = new HashSet<string>();

		private static readonly HashSet<string> ExecutedShopRemovals = new HashSet<string>();

		private static readonly HashSet<string> HandledShopVisits = new HashSet<string>();

		private static string LastShopEntryRoomId = null;

		private static string LastShopRunGeneration = null;

		public static string CurrentEventId = null;

		public static int CurrentEventPage = 0;

		public static bool LastChildCardChoiceCompleted = false;

		public static P2EventMachineState P2EventState = P2EventMachineState.Idle;

		public static bool P2EventManualTakeover = false;

		public static bool EventStrategistMissing = false;

		private static object P2EventRef = null;

		private static string P2EventId = null;

		private static string P2EventFingerprint = null;

		private static string P2EventLastSubmittedFingerprint = null;

		private static string P2EventLastOptionsFingerprint = null;

		private static int P2EventLastOptionCount = 0;

		private static int P2EventPageOrdinal = 0;

		private static int P2EventSubmitCount = 0;

		private static DateTime P2EventSubmitTime = DateTime.MinValue;

		private static DateTime P2EventSubChoiceTime = DateTime.MinValue;

		private static DateTime P2EventEmptySince = DateTime.MinValue;

		private static Task P2EventPendingTask = null;

		private static object P2EventChosenOption = null;

		private static int P2EventChosenIndex = -1;

		private static bool P2EventSubmitInProgress = false;

		private static readonly HashSet<string> P2EventSubmittedFingerprints = new HashSet<string>();

		private static readonly HashSet<string> P2EventConfirmedFingerprints = new HashSet<string>();

		private static readonly HashSet<string> P2EventAbortedFingerprints = new HashSet<string>();

		private static readonly HashSet<string> P2EventDedupLogged = new HashSet<string>();

		private static readonly Dictionary<string, HashSet<int>> P2EventUsedIndicesByOptions = new Dictionary<string, HashSet<int>>();

		private static readonly Dictionary<string, string> P2EventSignalLogKeys = new Dictionary<string, string>();

		private static int P2EventMachineActIndex = -1;

		public static DateTime LastFruitJuiceAutoDrinkUtc = DateTime.MinValue;

		private static readonly MethodInfo RewardOnSelectMethod = AccessTools.Method(typeof(Reward), "OnSelect");

		public static bool FloatingEndTurnEnabled = false;

		public static bool ShowCombatSolverUi = false;

		public static bool ShowLocalMultiControlUi = false;

		public static bool ShowSearchTreeUi = false;

		public static bool HighPerformanceCombatAi = true;

		public static bool HighPerformanceCombatAiExplicitlySet = false;

		public static bool MobilePerfMigrated = false;

		public static bool IsMobilePlatform()
		{
			return BattleTraceRecorder.IsMobilePlatform();
		}

		public static bool DecisionXrayLog = false;

		public static bool IsDecisionXrayLogEffective()
		{
			try
			{
				string env = System.Environment.GetEnvironmentVariable("AITEAMMATE_DECISION_XRAY");
				if (!string.IsNullOrEmpty(env))
				{
					string t = env.Trim();
					if (t == "0" || t.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
					if (t == "1" || t.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
				}
			}
			catch { }
			return DecisionXrayLog;
		}

		public static bool WaitForHumanFirst
		{
			get { return HumanFirstTurnGate.WaitForHumanFirstEnabled; }
			set { HumanFirstTurnGate.WaitForHumanFirstEnabled = value; }
		}

		public static bool SequentialBotTurn
		{
			get { return HumanFirstTurnGate.WaitForHumanFirstEnabled; }
			set { HumanFirstTurnGate.WaitForHumanFirstEnabled = value; }
		}

		public static bool MobileSequentialTurnMigrated = false;

		public static bool IsSequentialBotTurnEffective()
		{
			if (HeadlessClimbRuntime.IsHeadlessActive)
			{
				return false;
			}
			return SequentialBotTurn;
		}

		public static bool AutoAdvanceUnknownModModal
		{
			get { return ModCompatModalAndVoteGuard.AutoAdvanceUnknownModModal; }
			set { ModCompatModalAndVoteGuard.AutoAdvanceUnknownModModal = value; }
		}

		public static volatile bool UnknownModEventSafeFallback = true;

		public static volatile bool DeferTreasureRelicToHumans = true;

		public static bool IsDeferTreasureRelicToHumansEffective()
		{
			return IsDeferTreasureRelicToHumansEffectivePure(
				HeadlessClimbRuntime.IsHeadlessActive || LocalDuoHost.IsAutoClimbP1Active,
				HybridRoomRoster.HasHybridRealMultiplayerBots(),
				DeferTreasureRelicToHumans);
		}

		public static bool IsDeferTreasureRelicToHumansEffectivePure(
			bool isHeadlessOrAutoClimb,
			bool hasHybridRealMultiplayerBots,
			bool userDeferSetting)
		{
			if (isHeadlessOrAutoClimb) return false;
			if (hasHybridRealMultiplayerBots) return true;
			return userDeferSetting;
		}

		private static readonly long HighPerfEnvCacheTtlTicks = Math.Max(1L, (long)(System.Diagnostics.Stopwatch.Frequency * 1.0));
		private static long _highPerfEnvCacheTicks = 0L;
		private static volatile int _highPerfEnvCachedState = -1; // -1 unset, 0 none, 1 force false, 2 force true
		public static int HighPerfEnvReadCount = 0;

		public static void InvalidateHighPerfEnvCache()
		{
			_highPerfEnvCachedState = -1;
			_highPerfEnvCacheTicks = 0L;
		}

		public static bool IsHighPerformanceCombatAiEffective()
		{
			long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
			int state = _highPerfEnvCachedState;
			if (state < 0 || nowTicks < _highPerfEnvCacheTicks || (nowTicks - _highPerfEnvCacheTicks) >= HighPerfEnvCacheTtlTicks)
			{
				state = 0;
				try
				{
					System.Threading.Interlocked.Increment(ref HighPerfEnvReadCount);
					string env = System.Environment.GetEnvironmentVariable("AITEAMMATE_HIGH_PERF_AI");
					if (!string.IsNullOrEmpty(env))
					{
						string t = env.Trim();
						if (t == "0" || t.Equals("false", StringComparison.OrdinalIgnoreCase)) state = 1;
						else if (t == "1" || t.Equals("true", StringComparison.OrdinalIgnoreCase)) state = 2;
					}
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Env] AITEAMMATE_HIGH_PERF_AI read failed: " + ex.Message);
					state = 0;
				}
				_highPerfEnvCachedState = state;
				_highPerfEnvCacheTicks = nowTicks;
			}
			if (state == 1) return false;
			if (state == 2) return true;
			if (!HeadlessClimbRuntime.IsHeadlessActive && IsMobilePlatform() && !HighPerformanceCombatAiExplicitlySet)
			{
				return false;
			}
			return HighPerformanceCombatAi;
		}

		public static CombatReviewMode CurrentReviewMode = CombatReviewMode.Off;

		public static bool IsCombatReviewFrozen = false;

		private static string _approvedReviewCombatKey = "";

		private static string _approvedFullCombatKey = "";

		private static string _approvedRoundKey = "";

		private static string _previewComputedCombatKey = "";

		private static string _activeReviewCombatKey = "";

		private static int _activeReviewRoundNumber = 0;

		private static string _lastObservedReviewCombatKey = "";

		public static ulong ActiveCardRewardPlayerId = 0uL;

		public static bool ActiveCardRewardCircuitOpen = false;

		public static IReadOnlyList<CardCreationResult> PendingP2RewardOptions = null;

		public static bool HasPurchasedShopRemovalThisRoom = false;

		public static bool IsSubPageManualInteracting = false;

		private static readonly object RewardGateSync = new object();

		private static bool RewardGateActive = false;

		private static bool RewardGateScreenCompleted = false;

		private static bool RewardGateBackendCompleted = false;

		private static bool RewardGateSetCompleted = false;

		private static bool RewardGateCompletedSignal = false;

		private static string RewardGateKey = null;

		private static NRewardsScreen RewardGateScreen = null;

		private static object RewardGateSet = null;

		private static readonly Dictionary<string, int> RewardGateExpected = new Dictionary<string, int>();

		private static readonly Dictionary<string, int> RewardGateConfirmed = new Dictionary<string, int>();

		private static readonly Dictionary<object, byte> RewardGateRewardObjects = new Dictionary<object, byte>();

		private static readonly Dictionary<object, string> RewardGateStableIds = new Dictionary<object, string>();

		private static readonly Dictionary<object, TaskCompletionSource<bool>> RewardSelectionWaiters = new Dictionary<object, TaskCompletionSource<bool>>();

		private static readonly Dictionary<object, byte> ConfirmedRewardObjects = new Dictionary<object, byte>();

		private static readonly Dictionary<object, string> RewardTaskStates = new Dictionary<object, string>();

		private static readonly Dictionary<string, byte> RouteRequests = new Dictionary<string, byte>();

		private static readonly Dictionary<string, byte> MoveRequests = new Dictionary<string, byte>();

		private static string RouteStateGeneration = null;

		private static bool RewardGateExitReplay = false;

		private static TaskCompletionSource<bool> RewardGateReadyWaiter = null;

		private static TaskCompletionSource<AbstractRoom> RewardGateExitWaiter = null;

		private static readonly Dictionary<object, byte> MoveReplayActions = new Dictionary<object, byte>();

		private static readonly Dictionary<string, byte> DeferredMapVotes = new Dictionary<string, byte>();

		private static bool RewardBatchActive = false;

		private static string RewardTransactionGeneration = null;

		private static readonly Dictionary<NRewardsScreen, TaskCompletionSource<bool>> RewardScreenWaiters = new Dictionary<NRewardsScreen, TaskCompletionSource<bool>>();

		private static readonly Dictionary<NRewardsScreen, NRewardsScreen.CompletedEventHandler> RewardScreenHandlers = new Dictionary<NRewardsScreen, NRewardsScreen.CompletedEventHandler>();

		private static readonly HashSet<object> DeferredMapMoveProducers = new HashSet<object>();

		private static DateTime _p1CardSelectionAt = DateTime.MinValue;

		private static readonly HashSet<object> _p1CardRewardRetried = new HashSet<object>();

		public static DateTime LastPostCombatRecoveryUtc = DateTime.MinValue;

		private static DateTime PostCombatStallSinceUtc = DateTime.MinValue;

		private static DateTime LastPostCombatCheckUtc = DateTime.MinValue;

		private static bool PostCombatStage1Done = false;

		private static bool PostCombatStage2Done = false;

		public static bool SpireStrategistAvailable = false;

		public static Assembly SpireStrategistAssembly = null;

		private static bool _spireStrategistNotFoundCached = false;

		public static int SpireStrategistProbeCount = 0;

		public static bool HiddenReaderFailed = false;

		public static Dictionary<string, int> OfferedCardSetCounts = new Dictionary<string, int>();

		public static Dictionary<string, double> CardScores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

		public static Dictionary<string, List<string>> CardTags = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

		public static Player TestPlayer1Override = null;

		private static string _cachedP2ShopKey = null;

		private static MerchantInventory _cachedP2ShopInventory = null;

		private static int _lastNativeShopRemoved = 0;

		private static int _lastNativeShopRelics = 0;

		private static int _lastNativeShopCards = 0;

		private static int _lastNativeShopPotions = 0;

		private static readonly Dictionary<string, MerchantInventory> _cachedBotShopInventories = new Dictionary<string, MerchantInventory>();

		public static string LastResolvedRestSiteKey = null;

		public static readonly HashSet<string> ResolvedRestSiteKeys = new HashSet<string>();

		private static string _restProbeKey = null;

		private static string _restSkipKey = null;

		private static string _restResultKey = null;

		public static Dictionary<string, DateTime> ResolvedEventStamps = new Dictionary<string, DateTime>();

		private static readonly string[] SubPageKeywords = new string[19]
		{
			"enchant", "select", "choose", "upgrade", "transform", "purge", "remove", "card", "deck", "grid",
			"读下封底", "附魔", "选择", "移除", "转化", "删除", "卡牌", "牌组", "牌"
		};

		private static bool ObserverBlocks
		{
			get
			{
				return ObserverMode.IsObserverOnlyActive();
			}
		}

		public static bool AutoRouteFollowEnabled
		{
			get
			{
				return _rawAutoRouteFollowEnabled && !ObserverBlocks;
			}
			set
			{
				_rawAutoRouteFollowEnabled = value;
			}
		}

		public static bool AutoCardRewardEnabled
		{
			get
			{
				return _rawAutoCardRewardEnabled && !ObserverBlocks;
			}
			set
			{
				_rawAutoCardRewardEnabled = value;
			}
		}

		public static bool AutoEventEnabled
		{
			get
			{
				return _rawAutoEventEnabled && !ObserverBlocks;
			}
			set
			{
				_rawAutoEventEnabled = value;
			}
		}

		public static bool AutoRestSiteEnabled
		{
			get
			{
				return _rawAutoRestSiteEnabled && !ObserverBlocks;
			}
			set
			{
				_rawAutoRestSiteEnabled = value;
			}
		}

		public static bool AutoNeowEnabled
		{
			get
			{
				return _rawAutoNeowEnabled && !ObserverBlocks;
			}
			set
			{
				_rawAutoNeowEnabled = value;
			}
		}

		public static bool ShopCardRemovalEnabled
		{
			get
			{
				return _rawShopCardRemovalEnabled && !ObserverBlocks && DreadModifierPolicy.ShouldAllowMerchantCardRemoval(DreadLiveBridge.CurrentRules());
			}
			set
			{
				_rawShopCardRemovalEnabled = value;
			}
		}

		public static bool AutoShopEnabled
		{
			get
			{
				return _rawAutoShopEnabled && !ObserverBlocks;
			}
			set
			{
				_rawAutoShopEnabled = value;
			}
		}

		public static bool CombatReviewPauseEnabled
		{
			get
			{
				return CurrentReviewMode != CombatReviewMode.Off;
			}
			set
			{
				CurrentReviewMode = (value ? CombatReviewMode.FirstRoundOnly : CombatReviewMode.Off);
			}
		}

		public static NRewardsScreen CurrentRewardGateScreen
		{
			get
			{
				return RewardGateScreen;
			}
		}

		public static bool ShouldResetP2EventMachineOnActChange(int machineActIndex, int currentActIndex)
		{
			return machineActIndex != currentActIndex;
		}

		private static void ResetP2EventMachineIfActChanged()
		{
			try
			{
				if (RunManager.Instance == null)
				{
					return;
				}
				RunState runState = RunManager.Instance.DebugOnlyGetState();
				if (runState == null)
				{
					return;
				}
				int currentActIndex = runState.CurrentActIndex;
				if (ShouldResetP2EventMachineOnActChange(P2EventMachineActIndex, currentActIndex))
				{
					bool flag = P2EventRef != null || P2EventState != 0 || P2EventManualTakeover || P2EventSubmittedFingerprints.Count > 0 || P2EventAbortedFingerprints.Count > 0;
					P2EventMachineActIndex = currentActIndex;
					if (flag)
					{
						GD.Print("[AiTeammate][Event] p2-event-state-reset reason=act-change act=" + currentActIndex);
						ResetP2EventMachine();
					}
				}
			}
			catch
			{
			}
		}

		private static void ResetP2EventMachine()
		{
			P2EventState = P2EventMachineState.Idle;
			P2EventRef = null;
			P2EventId = null;
			P2EventFingerprint = null;
			P2EventLastSubmittedFingerprint = null;
			P2EventLastOptionsFingerprint = null;
			P2EventLastOptionCount = 0;
			P2EventPageOrdinal = 0;
			P2EventSubmitCount = 0;
			P2EventSubmitTime = DateTime.MinValue;
			P2EventSubChoiceTime = DateTime.MinValue;
			P2EventEmptySince = DateTime.MinValue;
			P2EventPendingTask = null;
			P2EventChosenOption = null;
			P2EventChosenIndex = -1;
			P2EventSubmitInProgress = false;
			P2EventManualTakeover = false;
			P2EventSubmittedFingerprints.Clear();
			P2EventConfirmedFingerprints.Clear();
			P2EventAbortedFingerprints.Clear();
			P2EventDedupLogged.Clear();
			P2EventUsedIndicesByOptions.Clear();
			P2EventSignalLogKeys.Clear();
			CurrentEventPage = 0;
		}

		private static void StartP2EventMachine(object ev, string eventId, string generation)
		{
			ResetP2EventMachine();
			P2EventRef = ev;
			P2EventId = eventId;
			CurrentEventId = eventId;
			CurrentEventPage = 0;
		}

		public static bool ShouldLogEventController(string signal, string detail)
		{
			string text = P2EventState.ToString() + "|" + P2EventPageOrdinal + "|" + (detail ?? "");
			string key = signal ?? "signal";
			string value;
			if (P2EventSignalLogKeys.TryGetValue(key, out value) && string.Equals(value, text, StringComparison.Ordinal))
			{
				return false;
			}
			P2EventSignalLogKeys[key] = text;
			return true;
		}

		private static void SetP2EventState(P2EventMachineState next, string fingerprint)
		{
			if (!string.IsNullOrEmpty(fingerprint))
			{
				P2EventFingerprint = fingerprint;
			}
			if (P2EventState != next)
			{
				P2EventState = next;
				GD.Print(string.Format("[AiTeammate][Event] event-state owner=P2 state={0} fingerprint={1}", next.ToString(), string.IsNullOrEmpty(fingerprint) ? "none" : fingerprint));
			}
		}

		public static void ResetInFlightEventState()
		{
			CurrentEventPage = 0;
			CurrentEventId = null;
			LastChildCardChoiceCompleted = false;
			ResetP2EventMachine();
		}

		public static string ComputeOptionsFingerprint(IList options)
		{
			if (options == null || options.Count == 0)
			{
				return "empty";
			}
			List<string> list = new List<string>();
			for (int i = 0; i < options.Count; i++)
			{
				object obj = options[i];
				if (obj != null)
				{
					string text = GetOptionTitle(obj) ?? "";
					bool optionIsLocked = GetOptionIsLocked(obj);
					list.Add(i + ":" + text + ":" + (optionIsLocked ? "1" : "0"));
				}
			}
			return string.Join(";", list.ToArray());
		}

		public static void OnRefreshShopRoom(ulong playerId)
		{
			OnMerchantRoomEnteredOrSettled("RefreshShopRoomForPlayer");
		}

		public static void OnMerchantRoomEnteredOrSettled(string trigger)
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive() || (!AutoShopEnabled && !ShopCardRemovalEnabled) || IsExecutingP2AutoShop)
				{
					return;
				}
				object obj = ((RunManager.Instance != null) ? RunManager.Instance.DebugOnlyGetState() : null);
				List<Player> managedBotPlayers = LocalSquadManager5_209.GetManagedBotPlayers(obj as RunState);
				if (managedBotPlayers.Count == 0)
				{
					Player player = GetPlayer2();
					if (player != null)
					{
						managedBotPlayers.Add(player);
					}
				}
				if (managedBotPlayers.Count == 0)
				{
					return;
				}
				MerchantRoom merchantRoom = null;
				if (obj != null)
				{
					PropertyInfo propertyInfo = AccessTools.Property(obj.GetType(), "CurrentRoom");
					merchantRoom = ((propertyInfo != null) ? (propertyInfo.GetValue(obj, null) as MerchantRoom) : null);
				}
				if (merchantRoom == null && NMerchantRoom.Instance != null)
				{
					PropertyInfo propertyInfo2 = AccessTools.Property(typeof(NMerchantRoom), "Room");
					if (propertyInfo2 != null)
					{
						try
						{
							merchantRoom = propertyInfo2.GetValue(NMerchantRoom.Instance, null) as MerchantRoom;
						}
						catch
						{
						}
					}
				}
				if (merchantRoom == null)
				{
					return;
				}
				string text = ResolveMerchantVisitId(obj as IRunState, merchantRoom);
				string text2 = CurrentRunGeneration();
				if (!string.Equals(LastShopRunGeneration, text2, StringComparison.Ordinal))
				{
					LastShopRunGeneration = text2;
					ExecutedShopRemovals.Clear();
					HandledShopVisits.Clear();
					LastShopEntryRoomId = null;
					_cachedP2ShopKey = null;
					_cachedP2ShopInventory = null;
					_cachedBotShopInventories.Clear();
				}
				string item = text2 + "|room=" + text + "|entered";
				if (!HandledShopVisits.Contains(item))
				{
					HandledShopVisits.Add(item);
					ResetShopExitBarrier("merchant-room-enter");
					ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
					ulong num = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
					string arg = ((player1NetId != 0 && num == player1NetId) ? "P1" : ((num == TurnCoordinator.GetPlayer2NetId()) ? "P2" : num.ToString()));
					GD.Print(string.Format("[AiTeammate][Shop] shop-foreground-assert expected=P1 actual={0}", arg));
					if (player1NetId != 0 && num != player1NetId)
					{
						TurnFlowPatches.SwitchControlToPlayer(player1NetId, "wakuu-p1-restore:shop-room-enter", false);
					}
					ExecuteAllBotsShopVisitAsync(managedBotPlayers, merchantRoom, text);
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Shop] OnMerchantRoomEnteredOrSettled exception: " + ex);
			}
		}

		private static async void ExecuteAllBotsShopVisitAsync(List<Player> bots, MerchantRoom room, string roomId)
		{
			// M2.12: the batch gate covers the WHOLE P2 -> P3 -> P4 serial loop, so the shop-exit
			// gate never opens in the hand-over window between two bots.
			IsExecutingShopBatch = true;
			try
			{
				if (bots == null || bots.Count == 0 || room == null)
				{
					return;
				}
				int capturedRunGen = ReloadGenerationWatchdog5_262.RunGen;
				int capturedRoomGen = ReloadGenerationWatchdog5_262.RoomGen;
				// Defer off the synchronous RunManager.EnterRoom / NMerchantRoom._Ready stack so Godot's
				// fade-in transition settles cleanly before AI bots build inventories or run ONNX shop inference.
				if (!HeadlessClimbRuntime.IsHeadlessActive)
				{
					await Task.Delay(150);
				}
				else
				{
					await Task.Yield();
				}
				if (ShouldAbortShopVisit(capturedRunGen, capturedRoomGen, "batch-delay"))
				{
					return;
				}
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return;
				}
				for (int bi = 0; bi < bots.Count; bi++)
				{
					if (ShouldAbortShopVisit(capturedRunGen, capturedRoomGen, "batch-loop"))
					{
						return;
					}
					Player bot = bots[bi];
					if (bot != null && (bot.Creature == null || !bot.Creature.IsDead))
					{
						MerchantInventory botInv = null;
						try
						{
							botInv = GetOrCreateP2MerchantInventory(room, bot, roomId);
						}
						catch (Exception exInv)
						{
							GD.PrintErr(string.Format("[AiTeammate][Shop] GetOrCreateP2MerchantInventory exception owner=P{0}: {1}", bot.NetId, exInv));
							continue;
						}
						if (botInv == null)
						{
							GD.Print(string.Format("[AiTeammate][Shop] shop-skip owner=P{0} reason=null-bot-inventory", bot.NetId));
							continue;
						}
						GD.Print(string.Format("[AiTeammate][Shop] shop-entry owner=P{0} trigger=merchant-room-enter room={1}", bot.NetId, roomId));
						await ExecuteP2ShopVisitAsync(bot, botInv, roomId, capturedRunGen, capturedRoomGen);
						if (ShouldAbortShopVisit(capturedRunGen, capturedRoomGen, "batch-after-visit"))
						{
							return;
						}
					}
				}
			}
			catch (Exception exAllShop)
			{
				GD.PrintErr("[AiTeammate][Shop] ExecuteAllBotsShopVisitAsync exception: " + exAllShop);
			}
			finally
			{
				IsExecutingShopBatch = false;
			}
		}

		/// <summary>
		/// M2.12: a player may click the map while an AI shop coroutine is still running. Once the room
		/// generation advanced (or the room is no longer a MerchantRoom) the coroutine MUST stop: never
		/// touch a destroyed shop node / inventory.
		/// </summary>
		private static bool ShouldAbortShopVisit(int capturedRunGen, int capturedRoomGen, string phase)
		{
			try
			{
				if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen))
				{
					GD.Print("[AiTeammate][Shop] shop-visit-abort phase=" + (phase ?? "unknown") + " reason=run-gen-changed");
					return true;
				}
				if (!ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
				{
					GD.Print("[AiTeammate][Shop] shop-visit-abort phase=" + (phase ?? "unknown") + " reason=room-gen-changed");
					return true;
				}
				if (!IsCurrentRoomMerchant())
				{
					GD.Print("[AiTeammate][Shop] shop-visit-abort phase=" + (phase ?? "unknown") + " reason=room-left");
					return true;
				}
			}
			catch
			{
				return true;
			}
			return false;
		}

		private static async Task ExecuteP2ShopVisitAsync(Player p2, MerchantInventory p2Inventory, string roomId, int capturedRunGen, int capturedRoomGen)
		{
			if (p2 == null || p2Inventory == null)
			{
				return;
			}
			IsExecutingP2AutoShop = true;
			int initialGold = 0;
			int removedCount = 0;
			int relicsBought = 0;
			int cardsBought = 0;
			int potionsBought = 0;
			List<string> rejectedCandidates = new List<string>();
			try
			{
				if (ShouldAbortShopVisit(capturedRunGen, capturedRoomGen, "visit-start"))
				{
					return;
				}
				initialGold = p2.Gold;
				List<MerchantCardEntry> availableCards = new List<MerchantCardEntry>();
				if (p2Inventory.CardEntries != null)
				{
					foreach (MerchantCardEntry cardEntry in p2Inventory.CardEntries)
					{
						if (cardEntry != null)
						{
							availableCards.Add(cardEntry);
						}
					}
				}
				else
				{
					if (p2Inventory.CharacterCardEntries != null)
					{
						foreach (MerchantCardEntry characterCardEntry in p2Inventory.CharacterCardEntries)
						{
							if (characterCardEntry != null)
							{
								availableCards.Add(characterCardEntry);
							}
						}
					}
					if (p2Inventory.ColorlessCardEntries != null)
					{
						foreach (MerchantCardEntry colorlessCardEntry in p2Inventory.ColorlessCardEntries)
						{
							if (colorlessCardEntry != null)
							{
								availableCards.Add(colorlessCardEntry);
							}
						}
					}
				}
				int relicCount = ((p2Inventory.RelicEntries != null) ? p2Inventory.RelicEntries.Count : 0);
				int cardCount = availableCards.Count;
				int potionCount = ((p2Inventory.PotionEntries != null) ? p2Inventory.PotionEntries.Count : 0);
				int removalCost = ((p2Inventory.CardRemovalEntry != null) ? p2Inventory.CardRemovalEntry.Cost : (-1));
				bool removalAvailable = p2Inventory.CardRemovalEntry != null && p2Inventory.CardRemovalEntry.IsStocked && !p2Inventory.CardRemovalEntry.Used;
				GD.Print(string.Format("[AiTeammate][Shop] shop-inventory-scan owner=P{0} relics={1} cards={2} potions={3} removal_cost={4} removal_available={5}", p2.NetId, relicCount, cardCount, potionCount, removalCost, removalAvailable));
				if (p2Inventory.RelicEntries != null)
				{
					foreach (MerchantRelicEntry relicEntry in p2Inventory.RelicEntries)
					{
						if (relicEntry != null)
						{
							string arg = ((relicEntry.Model != null && relicEntry.Model.Id != null) ? relicEntry.Model.Id.ToString() : "unknown");
							GD.Print(string.Format("[AiTeammate][Shop] shop-stock-item kind=relic id={0} cost={1} stocked={2}", arg, relicEntry.Cost, relicEntry.IsStocked));
						}
					}
				}
				foreach (MerchantCardEntry item in availableCards)
				{
					if (item != null)
					{
						string text = ((item.CreationResult != null && item.CreationResult.Card != null && item.CreationResult.Card.Id != null) ? item.CreationResult.Card.Id.ToString() : "unknown");
						GD.Print(string.Format("[AiTeammate][Shop] shop-stock-item kind=card id={0} cost={1} stocked={2} sale={3}", text, item.Cost, item.IsStocked, item.IsOnSale));
					}
				}
				if (p2Inventory.PotionEntries != null)
				{
					foreach (MerchantPotionEntry potionEntry in p2Inventory.PotionEntries)
					{
						if (potionEntry != null)
						{
							string arg2 = ((potionEntry.Model != null && potionEntry.Model.Id != null) ? potionEntry.Model.Id.ToString() : "unknown");
							GD.Print(string.Format("[AiTeammate][Shop] shop-stock-item kind=potion id={0} cost={1} stocked={2}", arg2, potionEntry.Cost, potionEntry.IsStocked));
						}
					}
				}
				if (p2Inventory.CardRemovalEntry != null)
				{
					GD.Print(string.Format("[AiTeammate][Shop] shop-stock-item kind=removal id=card-removal cost={0} stocked={1}", p2Inventory.CardRemovalEntry.Cost, p2Inventory.CardRemovalEntry.IsStocked && !p2Inventory.CardRemovalEntry.Used));
				}
				_lastNativeShopRemoved = 0;
				_lastNativeShopRelics = 0;
				_lastNativeShopCards = 0;
				_lastNativeShopPotions = 0;
				try
				{
					await TryAutoShopP2Async(p2, p2Inventory);
					removedCount += _lastNativeShopRemoved;
					relicsBought += _lastNativeShopRelics;
					cardsBought += _lastNativeShopCards;
					potionsBought += _lastNativeShopPotions;
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Shop] TryAutoShopP2Async execution exception: " + ex);
				}
				if (!AutoShopEnabled || p2Inventory.PotionEntries == null)
				{
					return;
				}
				if (ShouldAbortShopVisit(capturedRunGen, capturedRoomGen, "after-autoshop"))
				{
					return;
				}
				for (int potPass = 0; potPass < 2; potPass++)
				{
					if (ShouldAbortShopVisit(capturedRunGen, capturedRoomGen, "potion-pass"))
					{
						return;
					}
					if (!HasOpenPotionSlot(p2))
					{
						if (potPass != 0)
						{
							break;
						}
						{
							foreach (MerchantPotionEntry potionEntry2 in p2Inventory.PotionEntries)
							{
								if (potionEntry2 != null && potionEntry2.Model != null)
								{
									string arg2 = potionEntry2.Model.Id.ToString();
									rejectedCandidates.Add(string.Format("potion:{0} (no-open-potion-slot)", arg2));
									GD.Print(string.Format("[AiTeammate][Shop] shop-item-skipped kind=potion id={0} cost={1} reason=no-open-potion-slot", arg2, potionEntry2.Cost));
								}
							}
							break;
						}
					}
					MerchantPotionEntry bestPotEntry = null;
					double bestPotScore = -1.0;
					foreach (MerchantPotionEntry potionEntry3 in p2Inventory.PotionEntries)
					{
						if (potionEntry3 == null || potionEntry3.Model == null)
						{
							if (potPass == 0)
							{
								rejectedCandidates.Add("potion:unknown (invalid-entry)");
								GD.Print("[AiTeammate][Shop] shop-item-skipped kind=potion id=unknown cost=-1 reason=invalid-entry");
							}
							continue;
						}
						string arg2 = potionEntry3.Model.Id.ToString();
						int cost2 = potionEntry3.Cost;
						if (!potionEntry3.IsStocked)
						{
							if (potPass == 0)
							{
								rejectedCandidates.Add(string.Format("potion:{0} (already-purchased)", arg2));
								GD.Print(string.Format("[AiTeammate][Shop] shop-item-skipped kind=potion id={0} cost={1} reason=already-purchased", arg2, cost2));
							}
							continue;
						}
						if (p2.Gold < cost2)
						{
							if (potPass == 0)
							{
								rejectedCandidates.Add(string.Format("potion:{0} (insufficient-gold:cost={1},gold={2})", arg2, cost2, p2.Gold));
								GD.Print(string.Format("[AiTeammate][Shop] shop-item-skipped kind=potion id={0} cost={1} reason=insufficient-gold", arg2, cost2));
							}
							continue;
						}
						if (arg2.ToUpperInvariant().Contains("FOUL_POTION"))
						{
							if (potPass == 0)
							{
								rejectedCandidates.Add(string.Format("potion:{0} (unsafe-background-purchase)", arg2));
								GD.Print(string.Format("[AiTeammate][Shop] shop-item-skipped kind=potion id={0} cost={1} reason=unsafe-background-purchase", arg2, cost2));
							}
							continue;
						}
						double num = EvaluateShopPotionScore(potionEntry3.Model);
						if (num < 50.0)
						{
							if (potPass == 0)
							{
								rejectedCandidates.Add(string.Format(CultureInfo.InvariantCulture, "potion:{0} (below-score-threshold:score={1:F1})", arg2, num));
								GD.Print(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][Shop] shop-item-skipped kind=potion id={0} cost={1} reason=below-score-threshold", arg2, cost2));
							}
						}
						else if (num > bestPotScore)
						{
							bestPotScore = num;
							bestPotEntry = potionEntry3;
						}
					}
					if (bestPotEntry == null)
					{
						break;
					}
					ModelId targetPotionId = bestPotEntry.Model.Id;
					string pid = targetPotionId.ToString();
					int cost = bestPotEntry.Cost;
					GD.Print(string.Format("[AiTeammate][Shop] shop-offer kind=potion id={0} cost={1} gold_before={2}", pid, cost, p2.Gold));
					bool ok = false;
					try
					{
						ok = await InvokePurchaseAsync(bestPotEntry, p2Inventory, true);
					}
					catch (Exception ex2)
					{
						BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] potion purchase exception: " + ex2);
					}
					if (ShouldAbortShopVisit(capturedRunGen, capturedRoomGen, "after-potion-purchase"))
					{
						return;
					}
					if (ok)
					{
						potionsBought++;
						GD.Print(string.Format("[AiTeammate][Shop] shop-resolved kind=potion id={0} cost={1} gold_after={2}", pid, cost, p2.Gold));
						try
						{
							MacroTraceRecorder.RecordDecision("P2", "shop_purchase", new string[1] { "potion:" + pid }, "potion:" + pid, "fallback");
						}
						catch
						{
						}
						bool flag = false;
						if (p2.Potions != null && targetPotionId != null)
						{
							foreach (PotionModel potion in p2.Potions)
							{
								if (potion != null && potion.Id != null && potion.Id.Equals(targetPotionId))
								{
									flag = true;
									break;
								}
							}
						}
						GD.Print(string.Format("[AiTeammate][Shop] inventory-confirmed kind=potion id={0} confirmed={1}", pid, flag));
						continue;
					}
					GD.Print(string.Format("[AiTeammate][Shop] shop-failed kind=potion id={0} reason=purchase-returned-false", pid));
					break;
				}
			}
			catch (Exception ex2)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] ExecuteP2ShopVisitAsync exception: " + ex2);
			}
			finally
			{
				// M2.12: the dirty-flag reset is the FIRST statement of finally and is unconditional:
				// an exception in any later cleanup step must never leave IsExecutingP2AutoShop /
				// IsExecutingP2AutoRemoval permanently true (that would gate every later room forever).
				IsExecutingP2AutoRemoval = false;
				IsExecutingP2AutoShop = false;
				CurrentAutoRemovalPlayer = null;
				try
				{
					DeduplicatePlayerRelicReferences(GetRunState(), "ExecuteP2ShopVisitAsync");
				}
				catch
				{
				}
				try
				{
					ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
					ulong num2 = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
					string arg3 = ((player1NetId != 0 && num2 == player1NetId) ? "P1" : ((num2 == TurnCoordinator.GetPlayer2NetId()) ? "P2" : num2.ToString()));
					GD.Print(string.Format("[AiTeammate][Shop] shop-foreground-assert expected=P1 actual={0}", arg3));
					if (player1NetId != 0 && num2 != player1NetId)
					{
						TurnFlowPatches.SwitchControlToPlayer(player1NetId, "wakuu-p1-restore:shop-room-exit", false);
					}
				}
				catch (Exception exFg)
				{
					GD.PrintErr("[AiTeammate][Shop] shop-foreground-restore exception: " + exFg.Message);
				}
				if (removedCount == 0 && relicsBought == 0 && cardsBought == 0 && potionsBought == 0)
				{
					string text2 = string.Join("; ", rejectedCandidates.ToArray());
					if (text2.Length > 200)
					{
						text2 = text2.Substring(0, 200) + "...";
					}
					GD.Print(string.Format("[AiTeammate][Shop] shop-visit-no-qualified-offer owner=P2 rejected_count={0} reasons={1}", rejectedCandidates.Count, text2));
				}
				GD.Print(string.Format("[AiTeammate][Shop] shop-visit-summary owner=P{0} room={1} gold_before={2} gold_after={3} removed={4} relics={5} cards={6} potions={7}", (p2 != null) ? p2.NetId : 0uL, roomId, initialGold, p2 != null ? p2.Gold : 0, removedCount, relicsBought, cardsBought, potionsBought));
			}
		}

		/// <summary>
		/// M2.14 (Directive M2.12 T4.3): every relic whose &lt;AfterObtained&gt; state machine in the
		/// v0.115.0 sts2.dll awaits a player-facing command (CardSelectCmd / RelicSelectCmd /
		/// RewardsSet / BlockingPlayerChoiceContext) MUST NOT be bought "in the background" for a
		/// managed AI bot: nobody can confirm the modal, so the awaiter would hang the shop and the
		/// room exit. Enumerated by IL scan of all 76 &lt;AfterObtained&gt; state machines.
		/// </summary>
		private static readonly string[] UnsafeBackgroundShopRelicIds = new string[34]
		{
			"ORRERY",
			"CAULDRON",
			"DOLLYS_MIRROR",
			"BOTTLED_",
			"CALLING_BELL",
			"CURSED_PEARL",
			"MASSIVE_SCROLL",
			"PANDORAS_BOX",
			"ASTROLABE",
			"EMPTY_CAGE",
			"BIIIG_HUG",
			"CLAWS",
			"ELECTRIC_SHRYMP",
			"GNARLED_HAMMER",
			"HEFTY_TABLET",
			"KIFUDA",
			"LEAD_PAPERWEIGHT",
			"NEOWS_BONES",
			"NEW_LEAF",
			"PAELS_GROWTH",
			"PAELS_TOOTH",
			"POMANDER",
			"PRECARIOUS_SHEARS",
			"PRECISE_SCISSORS",
			"PRESERVED_FOG",
			"PUNCH_DAGGER",
			"ROYAL_STAMP",
			"SCROLL_BOXES",
			"SEA_GLASS",
			"TRI_BOOMERANG",
			"YUMMY_COOKIE",
			"LOST_COFFER",
			"SMALL_CAPSULE",
			"TOY_BOX"
		};

		public static bool IsShopRelicIdUnsafeForBackgroundPurchase(string relicId)
		{
			if (string.IsNullOrEmpty(relicId))
			{
				return true;
			}
			string text = relicId.ToUpperInvariant();
			for (int i = 0; i < UnsafeBackgroundShopRelicIds.Length; i++)
			{
				if (text.Contains(UnsafeBackgroundShopRelicIds[i]))
				{
					return true;
				}
			}
			return false;
		}

		public static bool IsShopRelicSafeForBackgroundPurchase(RelicModel relic)
		{
			if (relic == null || relic.Id == null)
			{
				return false;
			}
			return !IsShopRelicIdUnsafeForBackgroundPurchase(relic.Id.ToString());
		}

		public static double EvaluateShopRelicScore(Player p2, RelicModel relic)
		{
			if (relic == null)
			{
				return -1.0;
			}
			string text = relic.Id.ToString().ToUpperInvariant();
			double num = 0.0;
			try
			{
				Assembly assembly = FindLiveSpireStrategistAssembly();
				if (assembly != null && p2 != null)
				{
					IRunState runState = GetRunState();
					if (runState != null)
					{
						Type type = assembly.GetType("SpireStrategist.Mod.SnapshotReader");
						Type type2 = assembly.GetType("SpireStrategist.Core.RelicValue");
						if (type != null && type2 != null)
						{
							MethodInfo methodInfo = null;
							MethodInfo[] methods = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
							foreach (MethodInfo methodInfo2 in methods)
							{
								if (methodInfo2.Name == "Read" && methodInfo2.GetParameters().Length == 2)
								{
									methodInfo = methodInfo2;
									break;
								}
							}
							MethodInfo methodInfo3 = null;
							methods = type2.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
							foreach (MethodInfo methodInfo2 in methods)
							{
								if (methodInfo2.Name == "Evaluate" && methodInfo2.GetParameters().Length >= 2)
								{
									methodInfo3 = methodInfo2;
									break;
								}
							}
							if (methodInfo != null && methodInfo3 != null)
							{
								object obj = methodInfo.Invoke(null, new object[2] { runState, p2 });
								if (obj != null)
								{
									object[] parameters = ((methodInfo3.GetParameters().Length == 2) ? new object[2]
									{
										relic.Id.ToString(),
										obj
									} : new object[3]
									{
										relic.Id.ToString(),
										obj,
										false
									});
									object obj2 = methodInfo3.Invoke(null, parameters);
									if (obj2 != null)
									{
										PropertyInfo propertyInfo = AccessTools.Property(obj2.GetType(), "Value");
										if (propertyInfo != null)
										{
											num = Convert.ToDouble(propertyInfo.GetValue(obj2, null));
										}
									}
								}
							}
						}
					}
				}
			}
			catch
			{
			}
			if (num <= 0.0)
			{
				IRunState runState2 = GetRunState();
				double num2 = RelicSemanticRegistry.ScoreRelicForDraft(relic, p2, runState2, "shop");
				num = 8.0 + num2 * 0.62;
				RelicProfile relicProfile = RelicSemanticRegistry.Get((relic.Id != null) ? relic.Id.Entry : text);
				if (relicProfile != null && relicProfile.Category == RelicCategory.TrapOrFake)
				{
					num = Math.Min(num, 9.0);
				}
				if (RelicSemanticRegistry.IsHarmfulForActor(relic, p2, runState2))
				{
					num = 0.0;
				}
			}
			else if (RelicSemanticRegistry.IsVetoedForCoopActor(relic, p2, GetRunState(), "shop"))
			{
				num = 0.0;
			}
			return num;
		}

		public static double EvaluateShopCardEntryScore(Player p2, MerchantCardEntry entry)
		{
			if (entry == null || !entry.IsStocked || entry.CreationResult == null || entry.CreationResult.Card == null)
			{
				return -9999.0;
			}
			CardModel card = entry.CreationResult.Card;
			if (!TurnCoordinator.CheckIsPlayable(card) || card.Type == CardType.Curse || card.Type == CardType.Status || card.Type == CardType.Quest)
			{
				return -9999.0;
			}
			if (card.TargetType == TargetType.AnyPlayer || card.TargetType == TargetType.AnyAlly)
			{
				return -9999.0;
			}
			string text = card.Id.ToString();
			double basePrior = ((CardScores.ContainsKey(text) || (text.StartsWith("CARD.") && CardScores.ContainsKey(text.Substring(5)))) ? GetCardScore(text) : (40.0 + CalculateCardDefaultScore(p2, card) * 0.5));
			double num = basePrior;
			try
			{
				if (p2 != null)
				{
					double dynVal = GetDynamicCardValue(card, p2);
					num = basePrior * 0.30 + dynVal * 0.70;
				}
				else
				{
					num += LearnedValueStore.GetCardBonus(text) * 8.0;
				}
			}
			catch
			{
			}
			if (entry.IsOnSale)
			{
				num += 8.0;
			}
			int num2 = 0;
			if (p2 != null && p2.Deck != null && p2.Deck.Cards != null)
			{
				foreach (CardModel card2 in p2.Deck.Cards)
				{
					if (card2 != null && string.Equals(card2.Id.ToString(), text, StringComparison.OrdinalIgnoreCase))
					{
						num2++;
					}
				}
			}
			if (num2 >= 2)
			{
				num -= 20.0;
			}
			else if (num2 == 1)
			{
				num -= 5.0;
			}
			if (p2 != null && p2.Deck != null && p2.Deck.Cards != null && p2.Deck.Cards.Count >= 28)
			{
				num -= 12.0;
			}
			try
			{
				double num3 = SpecialCardSemanticRegistry.ScoreDraftValue(SpecialCardSemanticRegistry.Get(card));
				if (num3 != 0.0)
				{
					num += num3;
				}
			}
			catch
			{
			}
			return num;
		}

		public static double EvaluateShopPotionScore(PotionModel potion)
		{
			if (potion == null)
			{
				return -1.0;
			}
			string text = potion.Id.ToString().ToUpperInvariant();
			double num = 50.0;
			if (potion.Rarity == PotionRarity.Rare)
			{
				num = 80.0;
			}
			else if (potion.Rarity == PotionRarity.Uncommon)
			{
				num = 65.0;
			}
			else if (potion.Rarity == PotionRarity.Common)
			{
				num = 50.0;
			}
			string[] array = new string[15]
			{
				"FAIRY", "GHOST", "STRENGTH", "DEXTERITY", "CULTIST", "HEART_OF_IRON", "FRUIT", "BLOOD", "REGEN", "FIRE",
				"EXPLOSIVE", "ENERGY", "SWIFT", "GAMBLERS", "LIQUID_MEMORIES"
			};
			for (int i = 0; i < array.Length; i++)
			{
				if (text.Contains(array[i]))
				{
					num += 10.0;
					break;
				}
			}
			string text2 = LearnedValueStore.NormalizePotionKey(text);
			PotionEntry byId = PotionFullRegistry.GetById(text2);
			if (byId != null)
			{
				num = (double)byId.KeepTier * 0.95 + (byId.SaveForBossOrElite ? 8.0 : 0.0);
				PotionContext potionContext = new PotionContext();
				potionContext.PotionId = text2;
				potionContext.Phase = PotionPhase.Shop;
				potionContext.IsMerchantRoom = true;
				potionContext.Hp = 60;
				potionContext.MaxHp = 80;
				PotionDecision potionDecision = PotionTactics.Evaluate(potionContext);
				if (!potionDecision.Veto)
				{
					num += Math.Max(-40.0, Math.Min(60.0, potionDecision.Score - 50.0));
				}
			}
			else
			{
				num += LearnedValueStore.GetPotionBonus(text) * 4.0;
			}
			return num;
		}

		public static double EvaluateShopPotionScore(PotionModel potion, int actIndex, bool isBeforeBoss, int partySize, double selfHpRatio)
		{
			if (potion == null)
			{
				return -1.0;
			}
			string text = potion.Id.ToString().ToUpperInvariant();
			double num = 50.0;
			if (potion.Rarity == PotionRarity.Rare)
			{
				num = 80.0;
			}
			else if (potion.Rarity == PotionRarity.Uncommon)
			{
				num = 65.0;
			}
			else if (potion.Rarity == PotionRarity.Common)
			{
				num = 50.0;
			}
			string[] array = new string[15]
			{
				"FAIRY", "GHOST", "STRENGTH", "DEXTERITY", "CULTIST", "HEART_OF_IRON", "FRUIT", "BLOOD", "REGEN", "FIRE",
				"EXPLOSIVE", "ENERGY", "SWIFT", "GAMBLERS", "LIQUID_MEMORIES"
			};
			for (int i = 0; i < array.Length; i++)
			{
				if (text.Contains(array[i]))
				{
					num += 10.0;
					break;
				}
			}
			string text2 = LearnedValueStore.NormalizePotionKey(text);
			PotionEntry byId = PotionFullRegistry.GetById(text2);
			if (byId != null)
			{
				num = (double)byId.KeepTier * 0.95 + (byId.SaveForBossOrElite ? 8.0 : 0.0);
				PotionContext potionContext = new PotionContext();
				potionContext.PotionId = text2;
				potionContext.Phase = PotionPhase.Shop;
				potionContext.IsMerchantRoom = true;
				potionContext.Hp = (selfHpRatio > 0.0 && selfHpRatio <= 1.0) ? Math.Max(1, (int)Math.Round(selfHpRatio * 80.0)) : 60;
				potionContext.MaxHp = 80;
				PotionDecision potionDecision = PotionTactics.Evaluate(potionContext);
				if (!potionDecision.Veto)
				{
					// PotionTactics.EvaluateShop returns KeepTier * 0.5 in [0..50] (except FOUL_POTION / FRUIT_JUICE).
					// Convert to a calibrated positive bonus instead of subtracting 50.0 (which was always negative).
					double shopBonus = Math.Max(0.0, Math.Min(35.0, potionDecision.Score * 0.50));
					num += shopBonus;
				}
			}
			else
			{
				num += LearnedValueStore.GetPotionBonus(text) * 4.0;
			}
			if (partySize >= 2 && actIndex >= 1)
			{
				bool isKeyCoopBossPot = text2 == "HEART_OF_IRON" || text2 == "STRENGTH_POTION"
					|| text2 == "DEXTERITY_POTION" || text2 == "FOCUS_POTION"
					|| text2 == "GHOST_IN_A_JAR" || text2 == "FAIRY_IN_A_BOTTLE"
					|| text2 == "BLOCK_POTION" || text2 == "BLOOD_POTION"
					|| text2 == "REGEN_POTION" || text2 == "VULNERABLE_POTION"
					|| text2 == "SHACKLING_POTION" || text2 == "ENERGY_POTION";
				if (isKeyCoopBossPot)
				{
					num += isBeforeBoss ? 14.0 : 8.0;
				}
			}
			if (selfHpRatio > 0.0 && selfHpRatio < 0.65)
			{
				if (text2 == "BLOOD_POTION" || text2 == "REGEN_POTION" || text2 == "BLOCK_POTION"
					|| text2 == "HEART_OF_IRON" || text2 == "GHOST_IN_A_JAR")
				{
					num += 10.0;
				}
			}
			return num;
		}

		public static void EnsureP1PotionUiBound(string source)
		{
			if (ObserverMode.IsObserverOnlyActive())
			{
				return;
			}
			try
			{
				ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
				if (player1NetId == 0)
				{
					return;
				}
				Player player = GetPlayer1();
				if (player == null)
				{
					return;
				}
				NRun instance = NRun.Instance;
				if (instance == null || !GodotObject.IsInstanceValid(instance))
				{
					return;
				}
				NGlobalUi globalUi = instance.GlobalUi;
				if (globalUi == null || !GodotObject.IsInstanceValid(globalUi))
				{
					return;
				}
				NTopBar topBar = globalUi.TopBar;
				if (topBar == null || !GodotObject.IsInstanceValid(topBar))
				{
					return;
				}
				NPotionContainer potionContainer = topBar.PotionContainer;
				if (potionContainer == null || !GodotObject.IsInstanceValid(potionContainer))
				{
					return;
				}
				FieldInfo fieldInfo = AccessTools.Field(typeof(NPotionContainer), "_player");
				Player player2 = ((fieldInfo != null) ? (fieldInfo.GetValue(potionContainer) as Player) : null);
				ulong num = ((player2 != null) ? player2.NetId : 0);
				string text = ((player.PotionSlots != null) ? string.Join(",", from p in player.PotionSlots
					where p != null
					select (p.Id != null) ? p.Id.ToString() : "unknown") : "");
				if (num != player1NetId)
				{
					try
					{
						potionContainer.Initialize(RunManager.Instance.DebugOnlyGetState());
					}
					catch
					{
					}
					GD.Print(string.Format("[AiTeammate][Flow] potion-ui-restored visibleOwner=P1 ids=[{0}] source={1}", text, source));
				}
				GD.Print(string.Format("[AiTeammate][Flow] potion-ui-bind visibleOwner=P1 source={0} ids=[{1}]", source, text));
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] EnsureP1PotionUiBound error: " + ex.Message);
			}
		}

		public static void TryAutoDrinkFreeSlotPotions(Player p, string source)
		{
			if (p == null || p.PotionSlots == null || (DateTime.UtcNow - LastFruitJuiceAutoDrinkUtc).TotalSeconds < 3.0)
			{
				return;
			}
			int hp = 60;
			int maxHp = 80;
			int num = 0;
			try
			{
				if (p.Creature != null)
				{
					hp = p.Creature.CurrentHp;
					maxHp = Math.Max(1, p.Creature.MaxHp);
				}
			}
			catch
			{
			}
			for (int i = 0; i < p.PotionSlots.Count; i++)
			{
				if (p.PotionSlots[i] == null)
				{
					num++;
				}
			}
			for (int i = 0; i < p.PotionSlots.Count; i++)
			{
				PotionModel potionModel = p.PotionSlots[i];
				if (potionModel == null || potionModel.Id == null)
				{
					continue;
				}
				string text = LearnedValueStore.NormalizePotionKey(potionModel.Id.ToString());
				PotionContext potionContext = new PotionContext();
				potionContext.PotionId = text;
				potionContext.Phase = PotionPhase.OutOfCombat;
				potionContext.Hp = hp;
				potionContext.MaxHp = maxHp;
				potionContext.EmptyPotionSlots = num;
				PotionDecision potionDecision = PotionTactics.Evaluate(potionContext);
				if (!potionDecision.ShouldDrink)
				{
					continue;
				}
				try
				{
					UsePotionAction action = new UsePotionAction(potionModel, p.Creature, true);
					if (RunManager.Instance != null)
					{
						RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(action);
						LastFruitJuiceAutoDrinkUtc = DateTime.UtcNow;
						GD.Print(string.Format("[AiTeammate][Flow] potion-autodrink owner=P2 id={0} source={1} reason={2}", text, source, potionDecision.Reason));
					}
					break;
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] potion-autodrink failed: " + ex.Message);
					break;
				}
			}
		}

		public static async Task<bool> InvokeRewardOnSelect(Reward reward)
		{
			try
			{
				if (reward == null || RewardOnSelectMethod == null)
				{
					return false;
				}
				Task<bool> task = RewardOnSelectMethod.Invoke(reward, null) as Task<bool>;
				if (task == null)
				{
					return false;
				}
				return await task;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] InvokeRewardOnSelect error: " + ex.Message);
				return false;
			}
		}

		public static async Task<bool> TryExecuteP2PotionReplacement(PotionReward p2PotReward, NRewardButton button)
		{
			try
			{
				if (p2PotReward == null)
				{
					return false;
				}
				Player p2 = p2PotReward.Player;
				if (p2 == null)
				{
					return false;
				}
				if (!TurnCoordinator.IsManagedBotNetId(p2.NetId))
				{
					GD.PrintErr(string.Format("[AiTeammate][Flow] potion-reward-owner-mismatch-blocked rewardOwner={0}", p2.NetId));
					return false;
				}
				EnsureP1PotionUiBound("p2-potion-replacement-start");
				int slotCount = p2.MaxPotionCount;
				if (p2.PotionSlots != null)
				{
					slotCount = p2.PotionSlots.Count;
				}
				int occupiedCount = 0;
				if (p2.PotionSlots != null)
				{
					for (int i = 0; i < p2.PotionSlots.Count; i++)
					{
						if (p2.PotionSlots[i] != null)
						{
							occupiedCount++;
						}
					}
				}
				else if (p2.Potions != null)
				{
					foreach (PotionModel potion in p2.Potions)
					{
						if (potion != null)
						{
							occupiedCount++;
						}
					}
				}
				int openSlot = Math.Max(0, slotCount - occupiedCount);
				string occupiedIds = ((p2.PotionSlots != null) ? string.Join(",", from p in p2.PotionSlots
					where p != null
					select (p.Id != null) ? p.Id.ToString() : "unknown") : "");
				string newPotId = ((p2PotReward.Potion != null && p2PotReward.Potion.Id != null) ? p2PotReward.Potion.Id.ToString() : "unknown");
				GD.Print(string.Format("[AiTeammate][Flow] potion-reward-route owner=P2 rewardPotion={0} visiblePotionOwner=P1 p2PotionIds=[{1}] p2Open={2}", newPotId, occupiedIds, openSlot));
				GD.Print(string.Format("[AiTeammate][Flow] potion-reward-inventory-check rewardOwner=P2 ids=[{0}] open={1} slot-count={2} newPotion={3}", occupiedIds, openSlot, slotCount, newPotId));
				FormatP2PotionRewardButton(button);
				if (openSlot > 0 && p2.HasOpenPotionSlots)
				{
					bool proc = await RewardBackendFlow.SelectP2PotionRewardBackend(p2PotReward, button, "open-slot");
					bool inInv = p2.PotionSlots != null && p2.PotionSlots.Any((PotionModel p) => p != null && (p == p2PotReward.Potion || (p.Id != null && p2PotReward.Potion != null && p.Id.Equals(p2PotReward.Potion.Id))));
					if (proc && inInv)
					{
						GD.Print(string.Format("[AiTeammate][Flow] potion-reward-applied owner=P2 inventoryConfirmed=true potion={0}", newPotId));
						TryAutoDrinkFreeSlotPotions(p2, "potion-reward");
						MarkRewardBackendConfirmed(p2PotReward, "P2");
						if (button != null && GodotObject.IsInstanceValid(button))
						{
							button.EmitSignal(NRewardButton.SignalName.RewardClaimed, button);
						}
						EnsureP1PotionUiBound("p2-potion-procure-open-slot");
						return true;
					}
					GD.PrintErr(string.Format("[AiTeammate][Flow] potion-reward-failed reason=procure-failed owner=P2 potion={0}", newPotId));
					RewardBackendFlow.SkipP2PotionRewardBackend(p2PotReward, button, "p2-potion-backend-timeout-or-skip");
					if (button != null && GodotObject.IsInstanceValid(button))
					{
						button.EmitSignal(NRewardButton.SignalName.RewardSkipped, button);
					}
					MarkRewardBackendConfirmed(p2PotReward, "P2-skip");
					GD.Print(string.Format("[AiTeammate][Flow] potion-reward-skipped reason=replacement-unavailable owner=P2 potion={0}", newPotId));
					EnsureP1PotionUiBound("p2-potion-procure-failed");
					return false;
				}
				double newScore = EvaluateShopPotionScore(p2PotReward.Potion);
				int worstSlot = -1;
				double worstScore = double.MaxValue;
				PotionModel worstPotion = null;
				if (p2.PotionSlots != null)
				{
					for (int i = 0; i < p2.PotionSlots.Count; i++)
					{
						PotionModel current = p2.PotionSlots[i];
						if (current != null)
						{
							double num = EvaluateShopPotionScore(current);
							if (num < worstScore)
							{
								worstScore = num;
								worstSlot = i;
								worstPotion = current;
							}
						}
					}
				}
				if (worstSlot >= 0 && worstPotion != null && newScore > worstScore)
				{
					string oldPotId = ((worstPotion.Id != null) ? worstPotion.Id.ToString() : "unknown");
					GD.Print(string.Format("[AiTeammate][Flow] potion-replacement-eval owner=P2 newPotion={0}(score={1:F1}) replacing={2}(score={3:F1}) slot={4}", newPotId, newScore, oldPotId, worstScore, worstSlot));
					if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(p2))
					{
						int hybridSlot = -1;
						try { hybridSlot = p2.GetPotionSlotIndex(worstPotion); } catch { }
						if (hybridSlot >= 0)
						{
							var discardAct = new MegaCrit.Sts2.Core.GameActions.DiscardPotionGameAction(p2, (uint)hybridSlot, TurnCoordinator.IsInCombat());
							HybridVirtualPeerPump.EnqueueBotActionToHost(p2.NetId, discardAct, "HybridDiscardPotion");
							BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] hybrid-discard-potion queued bot=P{0} slot={1} potion={2}", p2.NetId, hybridSlot, oldPotId));
						}
						else
						{
							BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] hybrid-discard-potion skipped (invalid slot) bot=P{0} potion={1}", p2.NetId, oldPotId));
							return false;
						}
					}
					else
					{
						await PotionCmd.Discard(worstPotion);
					}
					bool slotFreed = false;
					for (int w = 0; w < 10; w++)
					{
						if (p2.PotionSlots == null || worstSlot >= p2.PotionSlots.Count || p2.PotionSlots[worstSlot] == null || !p2.PotionSlots.Any((PotionModel p) => p == worstPotion))
						{
							slotFreed = true;
							break;
						}
						await Task.Delay(50);
					}
					if (!slotFreed)
					{
						GD.PrintErr("[AiTeammate][Flow] potion-replacement-failed reason=slot-not-freed owner=P2");
						RewardBackendFlow.SkipP2PotionRewardBackend(p2PotReward, button, "p2-potion-backend-timeout-or-skip");
						if (button != null && GodotObject.IsInstanceValid(button))
						{
							button.EmitSignal(NRewardButton.SignalName.RewardSkipped, button);
						}
						MarkRewardBackendConfirmed(p2PotReward, "P2-skip");
						GD.Print(string.Format("[AiTeammate][Flow] potion-reward-skipped reason=replacement-unavailable owner=P2 potion={0}", newPotId));
						EnsureP1PotionUiBound("p2-potion-slot-not-freed");
						return false;
					}
					bool selectSuccess = await RewardBackendFlow.SelectP2PotionRewardBackend(p2PotReward, button, "replacement");
					bool confirmedInInventory = false;
					for (int c = 0; c < 10; c++)
					{
						if (p2.PotionSlots != null && p2.PotionSlots.Any((PotionModel p) => p != null && (p == p2PotReward.Potion || (p.Id != null && p2PotReward.Potion != null && p.Id.Equals(p2PotReward.Potion.Id)))))
						{
							confirmedInInventory = true;
							break;
						}
						await Task.Delay(50);
					}
					if (selectSuccess && confirmedInInventory)
					{
						GD.Print(string.Format("[AiTeammate][Flow] potion-replacement-confirmed owner=P2 old-potion={0} new-potion={1} slot={2}", oldPotId, newPotId, worstSlot));
						GD.Print("[AiTeammate][Flow] potion-replacement-confirmed owner=P2");
						GD.Print(string.Format("[AiTeammate][Flow] potion-reward-applied owner=P2 inventoryConfirmed=true potion={0}", newPotId));
						TryAutoDrinkFreeSlotPotions(p2, "potion-reward");
						MarkRewardBackendConfirmed(p2PotReward, "P2");
						if (button != null && GodotObject.IsInstanceValid(button))
						{
							button.EmitSignal(NRewardButton.SignalName.RewardClaimed, button);
						}
						EnsureP1PotionUiBound("p2-potion-replacement-success");
						return true;
					}
					GD.PrintErr(string.Format("[AiTeammate][Flow] potion-replacement-failed reason=procure-after-discard-failed owner=P2 potion={0}", newPotId));
					RewardBackendFlow.SkipP2PotionRewardBackend(p2PotReward, button, "p2-potion-backend-timeout-or-skip");
					if (button != null && GodotObject.IsInstanceValid(button))
					{
						button.EmitSignal(NRewardButton.SignalName.RewardSkipped, button);
					}
					MarkRewardBackendConfirmed(p2PotReward, "P2-skip");
					GD.Print(string.Format("[AiTeammate][Flow] potion-reward-skipped reason=replacement-unavailable owner=P2 potion={0}", newPotId));
					EnsureP1PotionUiBound("p2-potion-procure-after-discard-failed");
					return false;
				}
				GD.Print("[AiTeammate][Flow] potion-replacement-declined owner=P2");
				GD.Print(string.Format("[AiTeammate][Flow] potion-reward-skipped reason=ai-declined-replacement owner=P2 potion={0}", newPotId));
				GD.Print("[AiTeammate][Flow] potion-reward-skipped reason=ai-declined-replacement owner=P2");
				GD.Print(string.Format("[AiTeammate][Flow] potion-reward-skipped reason=replacement-unavailable owner=P2 potion={0}", newPotId));
				FormatP2PotionRewardButton(button, "declined");
				GD.Print(string.Format("[AiTeammate][Flow] p2-potion-reward-ui-skipped potion={0} reason=ai-declined-replacement", newPotId));
				if (button != null && GodotObject.IsInstanceValid(button))
				{
					button.Disable();
				}
				await Task.Delay(600);
				try
				{
					RewardBackendFlow.SkipP2PotionRewardBackend(p2PotReward, button, "p2-potion-backend-timeout-or-skip");
				}
				catch
				{
				}
				if (button != null && GodotObject.IsInstanceValid(button))
				{
					button.EmitSignal(NRewardButton.SignalName.RewardSkipped, button);
					try
					{
						Node parent = button.GetParent();
						while (parent != null && !(parent is NRewardsScreen))
						{
							parent = parent.GetParent();
						}
						NRewardsScreen nRewardsScreen = parent as NRewardsScreen;
						if (nRewardsScreen != null)
						{
							MethodInfo methodInfo = AccessTools.Method(typeof(NRewardsScreen), "RewardSkippedFrom");
							if (methodInfo != null)
							{
								methodInfo.Invoke(nRewardsScreen, new object[1] { button });
							}
						}
					}
					catch
					{
					}
				}
				MarkRewardBackendConfirmed(p2PotReward, "P2-skip");
				object setState = RewardBackendFlow.FindSetStateForReward(p2PotReward);
				if (setState != null)
				{
					try
					{
						RewardsSet rewardsSet = AccessTools.Field(setState.GetType(), "set").GetValue(setState) as RewardsSet;
						if (rewardsSet != null)
						{
							bool flag = true;
							if (rewardsSet.Rewards != null)
							{
								foreach (Reward reward in rewardsSet.Rewards)
								{
									if (reward != null && reward != p2PotReward && !RewardBackendFlow.ResolvedRewards.Contains(reward) && !RewardBackendFlow.Decided.Contains(reward))
									{
										flag = false;
										break;
									}
								}
							}
							if (flag)
							{
								RewardBackendFlow.SkipP2RewardsSetBackend(rewardsSet, null, "p2-potion-declined");
							}
						}
					}
					catch
					{
					}
				}
				TryCompleteEventRewardGate("p2-potion-declined");
				EnsureP1PotionUiBound("p2-potion-skip-unavailable");
				return false;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] TryExecuteP2PotionReplacement error: " + ex);
				try
				{
					RewardBackendFlow.SkipP2PotionRewardBackend(p2PotReward, button, "p2-potion-backend-timeout-or-skip");
					if (button != null && GodotObject.IsInstanceValid(button))
					{
						button.EmitSignal(NRewardButton.SignalName.RewardSkipped, button);
					}
					MarkRewardBackendConfirmed(p2PotReward, "P2-skip");
					string arg = ((p2PotReward.Potion != null && p2PotReward.Potion.Id != null) ? p2PotReward.Potion.Id.ToString() : "unknown");
					GD.Print(string.Format("[AiTeammate][Flow] potion-reward-skipped reason=replacement-unavailable owner=P2 potion={0}", arg));
				}
				catch
				{
				}
				EnsureP1PotionUiBound("p2-potion-replacement-exception");
				return false;
			}
		}

		public static void FormatP2PotionRewardButton(NRewardButton button, string statusOverride = null)
		{
			if (button == null || !GodotObject.IsInstanceValid(button))
			{
				return;
			}
			try
			{
				Reward reward = button.Reward;
				if (reward == null)
				{
					return;
				}
				PotionReward potionReward = reward as PotionReward;
				if (potionReward == null)
				{
					return;
				}
				ulong player2NetId = TurnCoordinator.GetPlayer2NetId();
				ulong num = ((potionReward.Player != null) ? potionReward.Player.NetId : 0);
				if (num == 0 || player2NetId == 0 || num != player2NetId)
				{
					return;
				}
				FieldInfo fieldInfo = AccessTools.Field(typeof(NRewardButton), "_label");
				if (fieldInfo == null)
				{
					return;
				}
				RichTextLabel richTextLabel = fieldInfo.GetValue(button) as RichTextLabel;
				if (richTextLabel == null || !GodotObject.IsInstanceValid(richTextLabel))
				{
					return;
				}
				string text = null;
				if (potionReward.Potion != null && potionReward.Potion.Title != null)
				{
					try
					{
						text = potionReward.Potion.Title.GetFormattedText();
					}
					catch
					{
					}
				}
				if (string.IsNullOrEmpty(text) && potionReward.Description != null)
				{
					try
					{
						text = potionReward.Description.GetFormattedText();
					}
					catch
					{
					}
				}
				if (string.IsNullOrEmpty(text))
				{
					text = ((potionReward.Potion != null && potionReward.Potion.Id != null) ? potionReward.Potion.Id.ToString() : "药水");
				}
				try
				{
					richTextLabel.BbcodeEnabled = true;
				}
				catch
				{
				}
				Player player = potionReward.Player;
				bool flag = !HasOpenPotionSlot(player);
				if (statusOverride == "declined")
				{
					richTextLabel.Text = string.Format("[P2 的奖励] {0}\n[color=gray](P2 未替换，奖励已跳过)[/color]", text);
					GD.Print(string.Format("[AiTeammate][Flow] p2-potion-reward-ui-rendered potion={0} status=declined-skipped", text));
				}
				else if (flag)
				{
					richTextLabel.Text = string.Format("[P2 的奖励] {0}\n[color=yellow](P2 药水栏已满)[/color]", text);
					button.TooltipText = "P2 的奖励 (P2 药水栏已满)";
					GD.Print(string.Format("[AiTeammate][Flow] p2-potion-reward-ui-rendered potion={0} full=true", text));
				}
				else
				{
					richTextLabel.Text = string.Format("[P2 的奖励] {0}", text);
					button.TooltipText = "P2 的奖励";
					GD.Print(string.Format("[AiTeammate][Flow] p2-potion-reward-ui-rendered potion={0} full=false", text));
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] FormatP2PotionRewardButton error: " + ex);
			}
		}

		public static bool HasOpenPotionSlot(Player p2)
		{
			if (p2 == null)
			{
				return false;
			}
			try
			{
				PropertyInfo property = p2.GetType().GetProperty("HasOpenPotionSlots", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (property != null && property.PropertyType == typeof(bool))
				{
					return (bool)property.GetValue(p2, null);
				}
			}
			catch
			{
			}
			try
			{
				IEnumerable enumerable = TurnCoordinator.GetMemberValue(p2, "PotionSlots") as IEnumerable;
				if (enumerable != null)
				{
					foreach (object item in enumerable)
					{
						if (item == null)
						{
							return true;
						}
						object obj2 = TurnCoordinator.GetMemberValue(item, "Potion") ?? TurnCoordinator.GetMemberValue(item, "Model");
						if (obj2 == null)
						{
							return true;
						}
					}
					return false;
				}
			}
			catch
			{
			}
			try
			{
				ICollection collection = TurnCoordinator.GetMemberValue(p2, "Potions") as ICollection;
				object memberValue = TurnCoordinator.GetMemberValue(p2, "MaxPotionCount");
				if (collection != null && memberValue != null)
				{
					return collection.Count < Convert.ToInt32(memberValue);
				}
			}
			catch
			{
			}
			return false;
		}

		public static bool IsCardRemovable(CardModel card)
		{
			if (card == null)
			{
				return false;
			}
			if (card.Type == CardType.Quest)
			{
				return false;
			}
			string text = card.Id.ToString().ToUpperInvariant();
			if (text.Contains("ASCENDERS_BANE") || text.Contains("NECRONOMICURSE") || text.Contains("CURSE_OF_THE_BELL"))
			{
				return false;
			}
			try
			{
				IEnumerable enumerable = TurnCoordinator.GetMemberValue(card, "Keywords") as IEnumerable;
				if (enumerable != null)
				{
					foreach (object item in enumerable)
					{
						if (item != null && item.ToString().IndexOf("Eternal", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							return false;
						}
					}
				}
			}
			catch
			{
			}
			try
			{
				PropertyInfo property = card.GetType().GetProperty("IsRemovable", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (property != null && property.PropertyType == typeof(bool) && !(bool)property.GetValue(card, null))
				{
					return false;
				}
				PropertyInfo property2 = card.GetType().GetProperty("CanBeRemovedFromDeck", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (property2 != null && property2.PropertyType == typeof(bool) && !(bool)property2.GetValue(card, null))
				{
					return false;
				}
				MethodInfo method = card.GetType().GetMethod("CanBeRemovedFromDeck", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
				if (method != null && method.ReturnType == typeof(bool) && !(bool)method.Invoke(card, null))
				{
					return false;
				}
			}
			catch
			{
			}
			return true;
		}

		public static double GetCardRemovalPriorityScore(CardModel card, IReadOnlyList<CardModel> pool = null)
		{
			RunState rs = GetRunState() as RunState;
			return DeckSynergyEvaluator.ScoreCardForRemoval(card, GetPlayer2(), rs, pool);
		}

		public static string BuildCombatReviewKey(CombatState cs)
		{
			if (cs == null)
			{
				return "";
			}
			string text = "cs:" + RuntimeHelpers.GetHashCode(cs);
			try
			{
				if (CombatManager.Instance != null && CombatManager.Instance.CurrentCombatId.HasValue)
				{
					text = "cid:" + CombatManager.Instance.CurrentCombatId.Value.ToString();
				}
			}
			catch
			{
			}
			int num = 0;
			try
			{
				RunManager instance = RunManager.Instance;
				RunState runState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				if (runState != null)
				{
					num = runState.TotalFloor;
				}
			}
			catch
			{
			}
			return text + "|f:" + num;
		}

		public static void RecomputeCombatReviewPreview(CombatState cs)
		{
			if (cs == null || cs.Players == null)
			{
				return;
			}
			try
			{
				for (int i = 0; i < cs.Players.Count; i++)
				{
					Player player = cs.Players[i];
					if (player != null)
					{
						NativeTacticalRlEngine.PreviewLiveSnapshot(cs, player);
					}
				}
			}
			catch
			{
			}
		}

		private static bool HasAnyAlivePlayerWithCards(CombatState cs)
		{
			if (cs == null || cs.Players == null)
			{
				return false;
			}
			for (int i = 0; i < cs.Players.Count; i++)
			{
				Player player = cs.Players[i];
				if (player != null && player.Creature != null && player.Creature.IsAlive && player.Creature.CurrentHp > 0 && player.PlayerCombatState != null && player.PlayerCombatState.Hand != null && player.PlayerCombatState.Hand.Cards != null && player.PlayerCombatState.Hand.Cards.Count > 0)
				{
					return true;
				}
			}
			return false;
		}

		public static bool CheckCombatReviewPause(CombatState cs)
		{
			if (CurrentReviewMode == CombatReviewMode.Off)
			{
				IsCombatReviewFrozen = false;
				return false;
			}
			if (cs == null)
			{
				return IsCombatReviewFrozen;
			}
			if (CurrentReviewMode == CombatReviewMode.FirstRoundOnly && cs.RoundNumber != 1)
			{
				IsCombatReviewFrozen = false;
				return false;
			}
			string text = BuildCombatReviewKey(cs);
			if (!string.IsNullOrEmpty(text) && !string.Equals(_lastObservedReviewCombatKey, text, StringComparison.Ordinal))
			{
				_lastObservedReviewCombatKey = text;
				_approvedReviewCombatKey = "";
				_approvedFullCombatKey = "";
				_approvedRoundKey = "";
				_previewComputedCombatKey = "";
			}
			_activeReviewCombatKey = text;
			_activeReviewRoundNumber = cs.RoundNumber;
			if (!string.IsNullOrEmpty(text) && string.Equals(_approvedFullCombatKey, text, StringComparison.Ordinal))
			{
				IsCombatReviewFrozen = false;
				return false;
			}
			if (CurrentReviewMode == CombatReviewMode.FirstRoundOnly)
			{
				if (!string.IsNullOrEmpty(text) && string.Equals(_approvedReviewCombatKey, text, StringComparison.Ordinal))
				{
					IsCombatReviewFrozen = false;
					return false;
				}
				IsCombatReviewFrozen = true;
				if (!string.Equals(_previewComputedCombatKey, text, StringComparison.Ordinal) && HasAnyAlivePlayerWithCards(cs))
				{
					_previewComputedCombatKey = text;
					RecomputeCombatReviewPreview(cs);
				}
				return true;
			}
			string text2 = text + "|r:" + cs.RoundNumber;
			if (!string.IsNullOrEmpty(text) && string.Equals(_approvedRoundKey, text2, StringComparison.Ordinal))
			{
				IsCombatReviewFrozen = false;
				return false;
			}
			IsCombatReviewFrozen = true;
			if (!string.Equals(_previewComputedCombatKey, text2, StringComparison.Ordinal) && HasAnyAlivePlayerWithCards(cs))
			{
				_previewComputedCombatKey = text2;
				RecomputeCombatReviewPreview(cs);
			}
			return true;
		}

		public static void ApproveCurrentCombatReview(CombatState cs, string source)
		{
			CombatState combatState = cs;
			if (combatState == null)
			{
				try
				{
					CombatManager instance = CombatManager.Instance;
					if (instance != null)
					{
						combatState = instance.DebugOnlyGetState();
					}
				}
				catch
				{
				}
			}
			string text = ((combatState != null) ? BuildCombatReviewKey(combatState) : _activeReviewCombatKey);
			int num = ((combatState != null) ? combatState.RoundNumber : _activeReviewRoundNumber);
			_approvedReviewCombatKey = text ?? "";
			_lastObservedReviewCombatKey = _approvedReviewCombatKey;
			if (CurrentReviewMode == CombatReviewMode.EveryRound)
			{
				_approvedRoundKey = _approvedReviewCombatKey + "|r:" + num;
			}
			else
			{
				_approvedFullCombatKey = _approvedReviewCombatKey;
			}
			IsCombatReviewFrozen = false;
			TurnCoordinator.ResetWatchdogTimersOnReviewApprove();
			AiTeammateUiToggleOverlay.MarkSearchTreeDirty();
			try
			{
				string text2 = ((Assembly.GetEntryAssembly() != null) ? Assembly.GetEntryAssembly().GetName().Name : "");
				if (text2.IndexOf("test_", StringComparison.OrdinalIgnoreCase) < 0)
				{
					GD.Print(string.Format("[AiTeammate][ReviewPause] Approved combat review mode={0} key={1} round={2} source={3}", CurrentReviewMode, _approvedReviewCombatKey, num, source ?? "unknown"));
				}
			}
			catch
			{
			}
		}

		public static void ApproveEntireCombatReview(CombatState cs, string source)
		{
			CombatState combatState = cs;
			if (combatState == null)
			{
				try
				{
					CombatManager instance = CombatManager.Instance;
					if (instance != null)
					{
						combatState = instance.DebugOnlyGetState();
					}
				}
				catch
				{
				}
			}
			string text = ((combatState != null) ? BuildCombatReviewKey(combatState) : _activeReviewCombatKey);
			_approvedReviewCombatKey = text ?? "";
			_approvedFullCombatKey = _approvedReviewCombatKey;
			_lastObservedReviewCombatKey = _approvedReviewCombatKey;
			IsCombatReviewFrozen = false;
			TurnCoordinator.ResetWatchdogTimersOnReviewApprove();
			AiTeammateUiToggleOverlay.MarkSearchTreeDirty();
			try
			{
				string text2 = ((Assembly.GetEntryAssembly() != null) ? Assembly.GetEntryAssembly().GetName().Name : "");
				if (text2.IndexOf("test_", StringComparison.OrdinalIgnoreCase) < 0)
				{
					GD.Print(string.Format("[AiTeammate][ReviewPause] Approved entire combat key={0} source={1}", _approvedFullCombatKey, source ?? "unknown"));
				}
			}
			catch
			{
			}
		}

		public static void ResetCombatReviewState()
		{
			_approvedReviewCombatKey = "";
			_approvedFullCombatKey = "";
			_approvedRoundKey = "";
			_previewComputedCombatKey = "";
			_activeReviewCombatKey = "";
			_activeReviewRoundNumber = 0;
			_lastObservedReviewCombatKey = "";
			IsCombatReviewFrozen = false;
		}

		public static void ApplyCombatSolverUiVisibility(string source)
		{
		}

		public static void ApplyLocalMultiControlUiVisibility(string source)
		{
		}

		public static void SaveSettings(string source)
		{
			if (HeadlessAutoFlags5_191.ForcedThisProcess)
			{
				GD.Print("[AiTeammate][Headless] SaveSettings suppressed (in-memory auto-flags, disk settings preserved) source=" + (source ?? "unknown"));
				return;
			}
			try
			{
				string path = ModEntry.ResolvedSettingsPath;
				if (string.IsNullOrEmpty(path))
				{
					string asmLoc = null;
					try { asmLoc = typeof(FlowCoordinator).Assembly.Location; } catch { }
					string curDir = null;
					try { curDir = Directory.GetCurrentDirectory(); } catch { }
					string[] candidates = ModEntry.ResolveSettingsPathCandidates(asmLoc, AppDomain.CurrentDomain.BaseDirectory, curDir);
					for (int i = 0; i < candidates.Length; i++)
					{
						if (File.Exists(candidates[i]))
						{
							path = candidates[i];
							break;
						}
					}
					if (string.IsNullOrEmpty(path) && candidates.Length > 0)
					{
						path = candidates[0];
					}
				}
				string contents = string.Format("{{\n  \"brain\": \"{34}\",\n  \"coordinationEnabled\": {0},\n  \"waitEnabled\": {1},\n  \"holdEnabled\": {2},\n  \"midturnEnabled\": {3},\n  \"autoRouteFollowEnabled\": {4},\n  \"autoCardRewardEnabled\": {5},\n  \"autoEventEnabled\": {6},\n  \"autoRestSiteEnabled\": {7},\n  \"autoNeowEnabled\": {8},\n  \"autoShopEnabled\": {9},\n  \"shopCardRemovalEnabled\": {10},\n  \"floatingEndTurnEnabled\": {11},\n  \"fixedP1CombatControl\": {12},\n  \"showCombatSolverUi\": {13},\n  \"showLocalMultiControlUi\": {14},\n  \"simWorkerEnabled\": {15},\n  \"simWorkerPort\": {16},\n  \"useNativeCombatEngine\": {17},\n  \"showSearchTreeUi\": {18},\n  \"combatReviewPauseEnabled\": {19},\n  \"combatReviewMode\": {20},\n  \"highPerformanceCombatAi\": {21},\n  \"waitForHumanFirst\": {22},\n  \"sequentialBotTurn\": {23},\n  \"autoAdvanceUnknownModModal\": {24},\n  \"enableModAdaptiveLearning\": {25},\n  \"decisionXrayLog\": {26},\n  \"mobilePerfMigrated\": {27},\n  \"mobileSequentialTurnMigrated\": {28},\n  \"observerOnlyMode\": {29},\n  \"autoObserverInRemoteMultiplayer\": {30},\n  \"unknownModEventSafeFallback\": {31},\n  \"deferTreasureRelicToHumans\": {32},\n  \"botCustomNames\": {33}\n}}", TurnCoordinator.RawCoordinationEnabled ? "true" : "false", TurnCoordinator.RawWaitEnabled ? "true" : "false", TurnCoordinator.RawHoldEnabled ? "true" : "false", TurnCoordinator.RawMidturnEnabled ? "true" : "false", AutoRouteFollowEnabled ? "true" : "false", AutoCardRewardEnabled ? "true" : "false", AutoEventEnabled ? "true" : "false", AutoRestSiteEnabled ? "true" : "false", AutoNeowEnabled ? "true" : "false", AutoShopEnabled ? "true" : "false", ShopCardRemovalEnabled ? "true" : "false", FloatingEndTurnEnabled ? "true" : "false", TurnCoordinator.FixedP1CombatControl ? "true" : "false", ShowCombatSolverUi ? "true" : "false", ShowLocalMultiControlUi ? "true" : "false", SimWorkerServer.Enabled ? "true" : "false", SimWorkerServer.Port, TurnCoordinator.UseNativeCombatEngine ? "true" : "false", ShowSearchTreeUi ? "true" : "false", CombatReviewPauseEnabled ? "true" : "false", (int)CurrentReviewMode, HighPerformanceCombatAi ? "true" : "false", WaitForHumanFirst ? "true" : "false", SequentialBotTurn ? "true" : "false", AutoAdvanceUnknownModModal ? "true" : "false", ModAdaptiveLedger.Enabled ? "true" : "false", DecisionXrayLog ? "true" : "false", MobilePerfMigrated ? "true" : "false", MobileSequentialTurnMigrated ? "true" : "false", ObserverMode.ObserverOnlyModeRaw ? "true" : "false", ObserverMode.AutoObserverInRemoteMultiplayer ? "true" : "false", UnknownModEventSafeFallback ? "true" : "false", DeferTreasureRelicToHumans ? "true" : "false", BotCustomNameStore.SerializeCustomNamesJsonArray(), SpireNetBrainAdapter.ConfiguredBrain ?? "spirenet");
				File.WriteAllText(path, contents);
				BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][UI] ui-visibility-changed solverUi={0} lmcUi={1} source={2}", ShowCombatSolverUi, ShowLocalMultiControlUi, source ?? "unknown"));
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][UI] SaveSettings failed: " + ex.Message);
			}
		}

		public static void BeginRewardBatch()
		{
			lock (RewardGateSync)
			{
				ResetAbandonedRewardTransaction();
				if (RewardBatchActive || (RewardGateActive && !RewardGateBackendCompleted))
				{
					throw new InvalidOperationException("Previous reward transaction incomplete");
				}
				RewardTransactionGeneration = CurrentRunGeneration();
				RewardBatchActive = true;
				RewardGateActive = false;
				RewardGateBackendCompleted = false;
				RewardGateReadyWaiter = new TaskCompletionSource<bool>();
				RewardGateExitWaiter = null;
				RewardScreenWaiters.Clear();
				GD.Print("[AiTeammate][Flow] reward-set-begin scope=per-owner-batch");
			}
		}

		public static void TrackRewardScreen(NRewardsScreen screen)
		{
			if (RewardScreenWaiters.ContainsKey(screen))
			{
				return;
			}
			TaskCompletionSource<bool> screenCompletion = new TaskCompletionSource<bool>();
			RewardScreenWaiters[screen] = screenCompletion;
			NRewardsScreen.CompletedEventHandler value = delegate
			{
				if (RewardScreenWaiters.ContainsKey(screen))
				{
					RewardBackendFlow.LogScreen("Completed", screen, true);
					MarkRewardScreenCompleted(screen, "native-Completed");
					MarkRewardCompletedSignal(screen);
					if (screen.IsComplete && IsRewardSetCompleteInBackend(AccessTools.Field(typeof(NRewardsScreen), "_rewardsSet").GetValue(screen)))
					{
						screenCompletion.TrySetResult(true);
					}
					else
					{
						GD.PrintErr("[AiTeammate][Flow] reward-completed-rejected backend=false");
					}
				}
			};
			RewardScreenHandlers[screen] = value;
			screen.Completed += value;
		}

		public static void CancelRewardBatch(string reason)
		{
			lock (RewardGateSync)
			{
				RewardBatchActive = false;
				RewardGateActive = false;
				RewardGateBackendCompleted = false;
				RewardGateScreen = null;
				RewardGateSet = null;
				RewardGateExitReplay = false;
				if (RewardGateReadyWaiter != null)
				{
					RewardGateReadyWaiter.TrySetCanceled();
				}
				if (RewardGateExitWaiter != null)
				{
					RewardGateExitWaiter.TrySetCanceled();
				}
				foreach (KeyValuePair<NRewardsScreen, NRewardsScreen.CompletedEventHandler> rewardScreenHandler in RewardScreenHandlers)
				{
					if (GodotObject.IsInstanceValid(rewardScreenHandler.Key))
					{
						rewardScreenHandler.Key.Completed -= rewardScreenHandler.Value;
					}
				}
				RewardScreenHandlers.Clear();
				foreach (TaskCompletionSource<bool> value in RewardScreenWaiters.Values)
				{
					value.TrySetCanceled();
				}
				foreach (TaskCompletionSource<bool> value2 in RewardSelectionWaiters.Values)
				{
					value2.TrySetCanceled();
				}
				RewardScreenWaiters.Clear();
				RewardSelectionWaiters.Clear();
				RewardGateExpected.Clear();
				RewardGateConfirmed.Clear();
				RewardGateStableIds.Clear();
				RewardGateRewardObjects.Clear();
				ConfirmedRewardObjects.Clear();
				DeferredMapVotes.Clear();
				DeferredMapMoveProducers.Clear();
				GD.Print("[AiTeammate][Flow] reward-waiters-cancelled reason=" + reason);
			}
		}

		public static Task WaitForRewardScreen(NRewardsScreen screen)
		{
			return RewardScreenWaiters[screen].Task;
		}

		public static void ForceResetAbandonedRewardTransactionForReload()
		{
			RewardTransactionGeneration = null;
			RewardBatchActive = false;
			RewardGateActive = false;
			RewardGateBackendCompleted = false;
			RewardGateScreen = null;
			RewardGateSet = null;
			RewardGateExitReplay = false;
			try
			{
				if (RewardGateReadyWaiter != null)
				{
					RewardGateReadyWaiter.TrySetResult(false);
					RewardGateReadyWaiter = null;
				}
			}
			catch { }
		}

		public static void ResetAbandonedRewardTransaction()
		{
			if (RewardTransactionGeneration == null || RewardTransactionGeneration == CurrentRunGeneration())
			{
				return;
			}
			RewardBatchActive = false;
			RewardGateActive = false;
			RewardGateBackendCompleted = false;
			RewardGateScreen = null;
			RewardGateSet = null;
			RewardGateExitReplay = false;
			if (RewardGateReadyWaiter != null)
			{
				RewardGateReadyWaiter.TrySetCanceled();
			}
			if (RewardGateExitWaiter != null)
			{
				RewardGateExitWaiter.TrySetCanceled();
			}
			foreach (TaskCompletionSource<bool> value in RewardScreenWaiters.Values)
			{
				value.TrySetCanceled();
			}
			GD.Print("[AiTeammate][Flow] reward-set-abandoned reason=run-generation-changed");
			RewardTransactionGeneration = CurrentRunGeneration();
		}

		public static void CompleteRewardBatch()
		{
			lock (RewardGateSync)
			{
				RewardGateBackendCompleted = true;
				RewardBatchActive = false;
				GD.Print("[AiTeammate][Flow] reward-set-complete scope=per-owner-batch");
				GD.Print("[AiTeammate][Flow] room-exit-gate-release source=per-owner-backend-complete");
				RewardGateReadyWaiter.TrySetResult(true);
				Callable.From(ReplayBlockedRoomExit).CallDeferred();
			}
		}

		public static async void DeferMapMoveProducer(object synchronizer)
		{
			if (!DeferredMapMoveProducers.Add(synchronizer))
			{
				return;
			}
			string generation = CurrentRunGeneration();
			GD.Print("[AiTeammate][Flow] room-exit-gate-wait source=MapSelectionSynchronizer.MoveToMapCoord");
			try
			{
				await WaitForRewardGate();
				Callable.From(delegate
				{
					try
					{
						if (generation == CurrentRunGeneration())
						{
							AccessTools.Method(synchronizer.GetType(), "MoveToMapCoord").Invoke(synchronizer, null);
						}
					}
					catch (Exception ex2)
					{
						GD.PrintErr("[AiTeammate][Flow] route-follow-rejected reason=producer-replay exception=" + ex2);
					}
					finally
					{
						DeferredMapMoveProducers.Remove(synchronizer);
					}
				}).CallDeferred();
			}
			catch (Exception ex)
			{
				DeferredMapMoveProducers.Remove(synchronizer);
				GD.PrintErr("[AiTeammate][Flow] route-follow-rejected exception=" + ex);
			}
		}

		public static void BeginRewardGate(NRewardsScreen screen)
		{
			lock (RewardGateSync)
			{
				if (RewardGateActive && !RewardGateBackendCompleted && RewardGateScreen != null && !object.ReferenceEquals(RewardGateScreen, screen))
				{
					object rewardGateSet = RewardGateSet;
					if (rewardGateSet == null || !IsRewardSetCompleteInBackend(rewardGateSet))
					{
						GD.PrintErr("[AiTeammate][Flow] reward-set-begin-rejected reason=previous-gate-incomplete key=" + (RewardGateKey ?? "unknown"));
						return;
					}
					GD.Print("[AiTeammate][Flow] reward-gate-reconciled previous-native-state=Completed key=" + (RewardGateKey ?? "unknown"));
					RewardGateBackendCompleted = true;
					RewardGateSetCompleted = true;
					RewardGateScreenCompleted = true;
					RewardGateCompletedSignal = true;
					RewardGateActive = false;
					RewardGateScreen = null;
					RewardGateSet = null;
				}
				RewardGateActive = true;
				RewardTransactionGeneration = CurrentRunGeneration();
				RewardGateScreenCompleted = false;
				RewardGateBackendCompleted = false;
				RewardGateSetCompleted = false;
				RewardGateCompletedSignal = false;
				RewardGateConfirmed.Clear();
				RewardGateRewardObjects.Clear();
				RewardGateExpected.Clear();
				RewardGateStableIds.Clear();
				RewardSelectionWaiters.Clear();
				ConfirmedRewardObjects.Clear();
				RewardTaskStates.Clear();
				if (!RewardBatchActive)
				{
					RewardGateReadyWaiter = new TaskCompletionSource<bool>();
				}
				if (!RewardBatchActive)
				{
					RewardGateExitWaiter = null;
				}
				RewardGateExitReplay = false;
				RewardGateScreen = screen;
				RewardGateSet = null;
				string text = "unknown";
				try
				{
					FieldInfo fieldInfo = AccessTools.Field(typeof(NRewardsScreen), "_rewardsSet");
					RewardGateSet = ((fieldInfo != null) ? fieldInfo.GetValue(screen) : null);
					RewardsSet rewardsSet = RewardGateSet as RewardsSet;
					if (rewardsSet != null)
					{
						foreach (Reward reward in rewardsSet.Rewards)
						{
							if (reward != null)
							{
								RewardGateRewardObjects[reward] = 0;
								string text2 = "reward=" + RuntimeHelpers.GetHashCode(reward);
								RewardGateStableIds[reward] = text2;
								int value;
								RewardGateExpected.TryGetValue(text2, out value);
								RewardGateExpected[text2] = value + 1;
								RewardTaskStates[reward] = "pending";
								string rewardOwnerString = GetRewardOwnerString(reward, "unknown");
								GD.Print("[AiTeammate][Flow] reward-task-state owner=" + rewardOwnerString + " fingerprint=" + text2 + " state=pending reason=reward-set-begin");
							}
						}
					}
					text = "set=" + ((RewardGateSet != null) ? RuntimeHelpers.GetHashCode(RewardGateSet).ToString() : "unknown") + " rewards=" + RewardGateExpected.Count;
				}
				catch
				{
				}
				RewardGateKey = text;
				GD.Print("[AiTeammate][Flow] reward-set-begin key=" + text);
			}
		}

		public static string GetRewardOwnerString(object reward, string fallback)
		{
			try
			{
				Player player = GetMember(reward, "Player") as Player;
				if (player != null)
				{
					return LocalSquadManager5_209.IsAiBot(player) ? ("P" + player.NetId) : "P1";
				}
			}
			catch
			{
			}
			return fallback ?? "unknown";
		}

		public static void MarkRewardBackendConfirmed(object reward, string source)
		{
			lock (RewardGateSync)
			{
				if (!RewardGateActive)
				{
					return;
				}
				string value;
				if (reward == null || !RewardGateRewardObjects.ContainsKey(reward))
				{
					GD.PrintErr("[AiTeammate][Flow] reward-selection-backend-confirmation-ignored reason=reward-not-in-active-set source=" + (source ?? "unknown"));
				}
				else if (ConfirmedRewardObjects.ContainsKey(reward))
				{
					GD.Print("[AiTeammate][Flow] reward-selection-backend-confirmed-deduped source=" + (source ?? "unknown") + " fingerprint=" + RewardFingerprint(reward));
				}
				else if (RewardGateStableIds.TryGetValue(reward, out value))
				{
					int value2;
					RewardGateExpected.TryGetValue(value, out value2);
					int value3;
					RewardGateConfirmed.TryGetValue(value, out value3);
					if (value3 < value2)
					{
						RewardGateConfirmed[value] = value3 + 1;
					}
					if (reward != null)
					{
						ConfirmedRewardObjects[reward] = 0;
						RewardTaskStates[reward] = "claimed";
					}
					string rewardOwnerString = GetRewardOwnerString(reward, source);
					GD.Print("[AiTeammate][Flow] reward-task-state owner=" + rewardOwnerString + " fingerprint=" + value + " state=claimed reason=" + (source ?? "backend-confirmed"));
					GD.Print("[AiTeammate][Flow] reward-selection-backend-confirmed owner=" + rewardOwnerString + " fingerprint=" + value);
					TaskCompletionSource<bool> value4;
					if (reward != null && RewardSelectionWaiters.TryGetValue(reward, out value4))
					{
						RewardSelectionWaiters.Remove(reward);
						value4.TrySetResult(true);
					}
					TryCompleteRewardGateLocked("backend-task");
					TryCompleteEventRewardGate("backend-confirmed");
				}
			}
		}

		public static void MarkRewardBackendSkipped(object reward, string source)
		{
			lock (RewardGateSync)
			{
				if (!RewardGateActive)
				{
					return;
				}
				string value;
				if (reward == null || !RewardGateRewardObjects.ContainsKey(reward))
				{
					GD.PrintErr("[AiTeammate][Flow] reward-selection-backend-skip-ignored reason=reward-not-in-active-set source=" + (source ?? "unknown"));
				}
				else if (ConfirmedRewardObjects.ContainsKey(reward))
				{
					GD.Print("[AiTeammate][Flow] reward-selection-backend-skip-deduped source=" + (source ?? "unknown") + " fingerprint=" + RewardFingerprint(reward));
				}
				else if (RewardGateStableIds.TryGetValue(reward, out value))
				{
					int value2;
					RewardGateExpected.TryGetValue(value, out value2);
					int value3;
					RewardGateConfirmed.TryGetValue(value, out value3);
					if (value3 < value2)
					{
						RewardGateConfirmed[value] = value3 + 1;
					}
					if (reward != null)
					{
						ConfirmedRewardObjects[reward] = 0;
						RewardTaskStates[reward] = "skipped";
					}
					string rewardOwnerString = GetRewardOwnerString(reward, source);
					GD.Print("[AiTeammate][Flow] reward-task-state owner=" + rewardOwnerString + " fingerprint=" + value + " state=skipped reason=" + (source ?? "backend-skipped"));
					GD.Print("[AiTeammate][Flow] reward-selection-skipped owner=" + rewardOwnerString + " fingerprint=" + value + " reason=" + (source ?? "backend-skipped"));
					TaskCompletionSource<bool> value4;
					if (reward != null && RewardSelectionWaiters.TryGetValue(reward, out value4))
					{
						RewardSelectionWaiters.Remove(reward);
						value4.TrySetResult(true);
					}
					TryCompleteRewardGateLocked("backend-skip");
					TryCompleteEventRewardGate("backend-skipped");
				}
			}
		}

		public static void MarkRewardBackendFailed(object reward, string reason)
		{
			lock (RewardGateSync)
			{
				if (reward != null)
				{
					RewardTaskStates[reward] = "failed";
					string text = RewardFingerprint(reward);
					string rewardOwnerString = GetRewardOwnerString(reward, "unknown");
					GD.Print("[AiTeammate][Flow] reward-task-state owner=" + rewardOwnerString + " fingerprint=" + text + " state=failed reason=" + (reason ?? "failed"));
				}
			}
		}

		public static void MarkRewardSetCompletedNative(object set, string reason, bool isSkipped)
		{
			lock (RewardGateSync)
			{
				if (!RewardGateActive)
				{
					return;
				}
				RewardsSet rewardsSet = (set ?? RewardGateSet) as RewardsSet;
				if (rewardsSet != null && rewardsSet.Rewards != null)
				{
					foreach (Reward reward in rewardsSet.Rewards)
					{
						if (reward != null && !ConfirmedRewardObjects.ContainsKey(reward))
						{
							if (isSkipped)
							{
								MarkRewardBackendSkipped(reward, reason ?? "set-skipped");
							}
							else if (reward.SuccessfullySelected)
							{
								MarkRewardBackendConfirmed(reward, reason ?? "set-claimed");
							}
							else
							{
								MarkRewardBackendSkipped(reward, reason ?? "set-completed-unclaimed");
							}
						}
					}
				}
				RewardGateSetCompleted = true;
				TryCompleteRewardGateLocked(reason ?? "set-complete");
				TryCompleteEventRewardGate(reason ?? "set-complete");
			}
		}

		public static void NoteP1CardSelectionStarted()
		{
			_p1CardSelectionAt = DateTime.UtcNow;
		}

		public static void ClearP1CardSelectionPending()
		{
			_p1CardSelectionAt = DateTime.MinValue;
		}

		public static bool IsP1CardSelectionPending()
		{
			return _p1CardSelectionAt != DateTime.MinValue && (DateTime.UtcNow - _p1CardSelectionAt).TotalSeconds < 12.0;
		}

		public static void ObserveRewardSelectionStart(Reward reward)
		{
			if (reward == null)
			{
				return;
			}
			string text = "unknown";
			try
			{
				Player player = GetMember(reward, "Player") as Player;
				if (player != null)
				{
					text = (LocalSquadManager5_209.IsAiBot(player) ? ("P" + player.NetId) : "P1");
				}
			}
			catch
			{
			}
			if (text == "P1" && reward is CardReward)
			{
				NoteP1CardSelectionStarted();
			}
			GD.Print("[AiTeammate][Flow] reward-selection-start owner=" + text + " type=" + reward.GetType().Name + " fingerprint=" + RewardFingerprint(reward));
		}

		private static void ScheduleP1CardRewardRetry(CardReward reward)
		{
			if (reward == null)
			{
				return;
			}
			lock (RewardGateSync)
			{
				if (!_p1CardRewardRetried.Add(reward))
				{
					return;
				}
			}
			GD.Print("[AiTeammate][Flow] p1-card-reward-retry-scheduled fingerprint=" + RewardFingerprint(reward));
			Callable.From(delegate
			{
				try
				{
					ClearP1CardSelectionPending();
					if (!reward.SuccessfullySelected)
					{
						MethodInfo methodInfo = AccessTools.Method(reward.GetType(), "OnSelect");
						if (!(methodInfo == null))
						{
							GD.Print("[AiTeammate][Flow] p1-card-reward-retry-invoke fingerprint=" + RewardFingerprint(reward));
							methodInfo.Invoke(reward, null);
						}
					}
				}
				catch (Exception ex)
				{
					Exception ex2 = ex;
					while (ex2.InnerException != null)
					{
						ex2 = ex2.InnerException;
					}
					GD.PrintErr("[AiTeammate][Flow] p1-card-reward-retry-failed " + ex2.GetType().Name + ": " + ex2.Message);
				}
			}).CallDeferred();
		}

		public static void ObserveRewardSelectionTask(Reward reward, Task task)
		{
			if (reward == null || task == null)
			{
				return;
			}
			lock (RewardGateSync)
			{
				if (!RewardSelectionWaiters.ContainsKey(reward))
				{
					RewardSelectionWaiters[reward] = new TaskCompletionSource<bool>();
				}
			}
			ObserveRewardSelectionStart(reward);
			ObserveRewardSelectionTaskAsync(reward, task);
		}

		private static async void ObserveRewardSelectionTaskAsync(Reward reward, Task task)
		{
			string owner = "unknown";
			object rewardGateSync = default(object);
			TaskCompletionSource<bool> value;
			try
			{
				await task;
				Player player = GetMember(reward, "Player") as Player;
				if (player != null)
				{
					owner = (LocalSquadManager5_209.IsAiBot(player) ? ("P" + player.NetId) : "P1");
				}
				if (owner == "P1" && !reward.SuccessfullySelected)
				{
					bool lockTaken = false;
					try
					{
						Monitor.Enter(rewardGateSync = RewardGateSync, ref lockTaken);
						if (RewardSelectionWaiters.TryGetValue(reward, out value))
						{
							RewardSelectionWaiters.Remove(reward);
							if (value != null)
							{
								value.TrySetResult(false);
							}
						}
					}
					finally
					{
						if (lockTaken)
						{
							Monitor.Exit(rewardGateSync);
						}
					}
					GD.Print("[AiTeammate][Flow] p1-unmanaged-reward-unclaimed-reset fingerprint=" + RewardFingerprint(reward));
				}
				else
				{
					Callable.From(delegate
					{
						MarkRewardBackendConfirmed(reward, owner);
					}).CallDeferred();
					if (owner == "P1")
					{
						ClearP1CardSelectionPending();
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] reward-selection-failed fingerprint=" + RewardFingerprint(reward) + " exception=" + ex);
				if (owner == "P1")
				{
					ClearP1CardSelectionPending();
				}
				if (owner == "P1" && reward is CardReward && ex is TaskCanceledException)
				{
					ScheduleP1CardRewardRetry((CardReward)reward);
				}
				MarkRewardBackendFailed(reward, "task-exception: " + ex.Message);
				bool lockTaken2 = false;
				try
				{
					Monitor.Enter(rewardGateSync = RewardGateSync, ref lockTaken2);
					if (RewardSelectionWaiters.TryGetValue(reward, out value))
					{
						RewardSelectionWaiters.Remove(reward);
						value.TrySetResult(false);
					}
				}
				finally
				{
					if (lockTaken2)
					{
						Monitor.Exit(rewardGateSync);
					}
				}
			}
		}

		private static bool IsRewardSetCompleteInBackend(object set)
		{
			try
			{
				if (set == null || RunManager.Instance == null)
				{
					return false;
				}
				object rewardsSetSynchronizer = RunManager.Instance.RewardsSetSynchronizer;
				if (rewardsSetSynchronizer == null)
				{
					return false;
				}
				MethodInfo[] methods = rewardsSetSynchronizer.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				foreach (MethodInfo methodInfo in methods)
				{
					if (!(methodInfo.Name != "IsRewardsSetCompleted") && !(methodInfo.ReturnType != typeof(bool)))
					{
						ParameterInfo[] parameters = methodInfo.GetParameters();
						if (parameters.Length == 1 && parameters[0].ParameterType.IsInstanceOfType(set))
						{
							return (bool)methodInfo.Invoke(rewardsSetSynchronizer, new object[1] { set });
						}
					}
				}
				return false;
			}
			catch
			{
				return false;
			}
		}

		public static void MarkRewardSynchronizerCompleted(object set)
		{
			lock (RewardGateSync)
			{
				if (RewardGateActive && RewardGateSet != null && object.ReferenceEquals(set, RewardGateSet))
				{
					RewardGateSetCompleted = true;
					TryCompleteRewardGateLocked("synchronizer");
				}
			}
		}

		public static void RecheckRewardGate(string source)
		{
			lock (RewardGateSync)
			{
				TryCompleteRewardGateLocked(source ?? "synchronizer-change");
				TryCompleteEventRewardGate(source ?? "synchronizer-change");
			}
		}

		public static void ResetPostCombatStallTracking(string reason)
		{
			if (PostCombatStallSinceUtc != DateTime.MinValue)
			{
				BattleTraceRecorder.SafePrint("[AiTeammate][Coord] post-combat-stall-cleared reason=" + (reason ?? "unknown") + " stuck=" + (DateTime.UtcNow - PostCombatStallSinceUtc).TotalSeconds.ToString("F1") + "s");
			}
			PostCombatStallSinceUtc = DateTime.MinValue;
			PostCombatStage1Done = false;
			PostCombatStage2Done = false;
		}

		private static bool ReadStaleCombatRoom(out string roomName)
		{
			roomName = "none";
			try
			{
				RunState runState = ((RunManager.Instance != null) ? RunManager.Instance.DebugOnlyGetState() : null);
				if (runState == null || runState.CurrentRoom == null)
				{
					return false;
				}
				roomName = runState.CurrentRoom.GetType().Name;
				return roomName.IndexOf("Combat", StringComparison.OrdinalIgnoreCase) >= 0;
			}
			catch
			{
				return false;
			}
		}

		private static bool ReadMapScreenVisible()
		{
			try
			{
				NMapScreen instance = NMapScreen.Instance;
				if (instance == null || !GodotObject.IsInstanceValid(instance))
				{
					return false;
				}
				try
				{
					return instance.Visible;
				}
				catch
				{
					return true;
				}
			}
			catch
			{
				return false;
			}
		}

		public static void TryPostCombatRecovery(string reason)
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				if (TurnCoordinator.IsCombatActuallyLive())
				{
					ResetPostCombatStallTracking("combat-live-again");
					return;
				}
				DateTime utcNow = DateTime.UtcNow;
				if (LastPostCombatRecoveryUtc != DateTime.MinValue && !PostCombatStallPolicy5_190.CooldownElapsed((utcNow - LastPostCombatRecoveryUtc).TotalSeconds))
				{
					return;
				}
				LastPostCombatRecoveryUtc = utcNow;
				try
				{
					ResolveOrClearP2ChoiceOverlays("post-combat-recovery:" + reason);
				}
				catch
				{
				}
				string roomName;
				bool flag = ReadStaleCombatRoom(out roomName);
				bool flag2 = ReadMapScreenVisible();
				BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] post-combat-recovery reason={0} room={1} map={2} stage1={3} stage2={4}", reason ?? "unknown", roomName, flag2, PostCombatStage1Done, PostCombatStage2Done));
				if (!flag)
				{
					return;
				}
				try
				{
					NRewardsScreen rewardGateScreen = RewardGateScreen;
					if (rewardGateScreen != null)
					{
						ForceCompleteRewardScreenFromProceed(rewardGateScreen, "post-combat-recovery:" + reason);
					}
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrint("[AiTeammate][Coord] post-combat-recovery gate-release failed: " + ex.Message);
				}
				try
				{
					Callable.From(ReplayBlockedRoomExit).CallDeferred();
				}
				catch
				{
				}
				PostCombatStage1Done = true;
			}
			catch (Exception ex2)
			{
				GD.PrintErr("[AiTeammate][Coord] TryPostCombatRecovery exception: " + ex2.Message);
			}
		}

		public static void CheckPostCombatStallRecovery(DateTime now)
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive() || (now - LastPostCombatCheckUtc).TotalMilliseconds < 500.0)
				{
					return;
				}
				LastPostCombatCheckUtc = now;
				if (TurnCoordinator.IsCombatActuallyLive())
				{
					ResetPostCombatStallTracking("live");
					return;
				}
				string roomName;
				if (!ReadStaleCombatRoom(out roomName))
				{
					ResetPostCombatStallTracking("room-advanced");
					return;
				}
				if (PostCombatStallSinceUtc == DateTime.MinValue)
				{
					PostCombatStallSinceUtc = now;
					BattleTraceRecorder.SafePrint("[AiTeammate][Coord] post-combat-stall-begin room=" + roomName + " inCombatFlag=" + TurnCoordinator.IsInCombat() + " map=" + ReadMapScreenVisible());
					return;
				}
				double totalSeconds = (now - PostCombatStallSinceUtc).TotalSeconds;
				bool isAutoClimbP1Active = LocalDuoHost.IsAutoClimbP1Active;
				if (!isAutoClimbP1Active)
				{
					return;
				}
				bool flag = ReadMapScreenVisible();
				if (!PostCombatStage1Done && (PostCombatStallPolicy5_190.ShouldRecoverStaleRoom(true, flag, false, totalSeconds, isAutoClimbP1Active) || PostCombatStallPolicy5_190.ShouldReleaseRewardGate(true, false, RewardGateActive, totalSeconds)))
				{
					BattleTraceRecorder.SafePrint("[AiTeammate][Coord] post-combat-stall-stage1 stuck=" + totalSeconds.ToString("F1") + "s room=" + roomName);
					TryPostCombatRecovery("watchdog-stage1");
				}
				else
				{
					if (!PostCombatStage1Done || PostCombatStage2Done || !(totalSeconds >= 20.0) || !flag || RewardGateActive)
					{
						return;
					}
					PostCombatStage2Done = true;
					BattleTraceRecorder.SafePrint("[AiTeammate][Coord] post-combat-stall-stage2 stuck=" + totalSeconds.ToString("F1") + "s room=" + roomName);
					try
					{
						RunManager instance = RunManager.Instance;
						MethodInfo methodInfo = ((instance != null) ? AccessTools.Method(instance.GetType(), "ExitCurrentRoom") : null);
						if (methodInfo != null)
						{
							object obj = methodInfo.Invoke(instance, null);
							GD.Print("[AiTeammate][Coord] post-combat-stall-stage2 exit-current-room invoked");
						}
						return;
					}
					catch (Exception ex)
					{
						BattleTraceRecorder.SafePrint("[AiTeammate][Coord] post-combat-stall-stage2 exit failed: " + ex.Message);
						return;
					}
				}
			}
			catch (Exception ex2)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckPostCombatStallRecovery exception: " + ex2.Message);
			}
		}

		public static void ForceCompleteRewardScreenFromProceed(NRewardsScreen screen, string reason)
		{
			lock (RewardGateSync)
			{
				if (screen != null)
				{
					try
					{
						FieldInfo fieldInfo = AccessTools.Field(typeof(NRewardsScreen), "_rewardsSet");
						RewardsSet rewardsSet = ((fieldInfo != null) ? fieldInfo.GetValue(screen) : null) as RewardsSet;
						if (rewardsSet != null && rewardsSet.Rewards != null)
						{
							foreach (Reward reward in rewardsSet.Rewards)
							{
								if (reward != null)
								{
									MarkRewardBackendConfirmed(reward, reason ?? "P1-proceed");
								}
							}
						}
					}
					catch
					{
					}
				}
				if (RewardGateActive && (RewardGateScreen == null || object.ReferenceEquals(screen, RewardGateScreen)))
				{
					RewardGateScreenCompleted = true;
					RewardGateCompletedSignal = true;
					RewardGateSetCompleted = true;
					RewardGateBackendCompleted = true;
					GD.Print("[AiTeammate][Flow] reward-screen-completed reason=" + (reason ?? "P1-proceed"));
					TryCompleteRewardGateLocked(reason ?? "P1-proceed");
				}
				TaskCompletionSource<bool> value;
				if (screen != null && RewardScreenWaiters.TryGetValue(screen, out value) && value != null && !value.Task.IsCompleted)
				{
					value.TrySetResult(true);
				}
			}
		}

		private static void TryCompleteRewardGateLocked(string reason)
		{
			if (!RewardGateActive || !RewardGateScreenCompleted || !RewardGateCompletedSignal)
			{
				return;
			}
			foreach (KeyValuePair<string, int> item in RewardGateExpected)
			{
				int value;
				if (!RewardGateConfirmed.TryGetValue(item.Key, out value) || value < item.Value)
				{
					return;
				}
			}
			RewardGateSetCompleted = IsRewardSetCompleteInBackend(RewardGateSet);
			if (!RewardGateSetCompleted || RewardGateBackendCompleted)
			{
				return;
			}
			RewardGateBackendCompleted = true;
			GD.Print("[AiTeammate][Flow] " + (RewardBatchActive ? "reward-owner-set-confirmed" : "reward-set-complete") + " key=" + (RewardGateKey ?? "unknown") + " reason=" + reason);
			if (!RewardBatchActive)
			{
				if (RewardGateReadyWaiter != null)
				{
					RewardGateReadyWaiter.TrySetResult(true);
				}
				Callable.From(ReplayBlockedRoomExit).CallDeferred();
			}
		}

		public static bool AreAllRewardButtonsResolved(NRewardsScreen screen)
		{
			try
			{
				FieldInfo fieldInfo = AccessTools.Field(typeof(NRewardsScreen), "_rewardButtons");
				IList list = ((fieldInfo != null) ? (fieldInfo.GetValue(screen) as IList) : null);
				if (list == null)
				{
					return false;
				}
				if (list.Count == 0)
				{
					return true;
				}
				for (int i = 0; i < list.Count; i++)
				{
					object obj = list[i];
					if (obj == null)
					{
						continue;
					}
					bool flag = false;
					string[] array = new string[6] { "IsResolved", "Resolved", "IsClaimed", "Claimed", "IsSkipped", "Skipped" };
					foreach (string name in array)
					{
						PropertyInfo propertyInfo = AccessTools.Property(obj.GetType(), name);
						if (propertyInfo != null && propertyInfo.PropertyType == typeof(bool) && (bool)propertyInfo.GetValue(obj, null))
						{
							flag = true;
							break;
						}
					}
					if (!flag)
					{
						return false;
					}
				}
				return true;
			}
			catch
			{
				return false;
			}
		}

		public static void MarkRewardScreenCompleted(NRewardsScreen screen, string reason)
		{
			lock (RewardGateSync)
			{
				if (RewardGateActive && object.ReferenceEquals(screen, RewardGateScreen) && AreAllRewardButtonsResolved(screen))
				{
					bool flag = false;
					try
					{
						flag = screen.IsComplete;
					}
					catch
					{
					}
					if (flag)
					{
						RewardGateScreenCompleted = true;
						GD.Print("[AiTeammate][Flow] reward-screen-completed reason=" + (reason ?? "unknown"));
						TryCompleteRewardGateLocked(reason ?? "screen");
					}
				}
			}
		}

		public static void MarkRewardCompletedSignal(NRewardsScreen screen)
		{
			lock (RewardGateSync)
			{
				if (RewardGateActive && object.ReferenceEquals(screen, RewardGateScreen))
				{
					RewardGateCompletedSignal = true;
					TryCompleteRewardGateLocked("completed-signal");
				}
			}
		}

		private static bool IsScreenInOverlayStack(NRewardsScreen screen)
		{
			if (screen == null || NOverlayStack.Instance == null)
			{
				return false;
			}
			try
			{
				FieldInfo fieldInfo = AccessTools.Field(typeof(NOverlayStack), "_overlays");
				IList list = ((fieldInfo != null) ? (fieldInfo.GetValue(NOverlayStack.Instance) as IList) : null);
				if (list != null)
				{
					foreach (object item in list)
					{
						if (object.ReferenceEquals(item, screen))
						{
							return true;
						}
					}
				}
			}
			catch
			{
			}
			return false;
		}

		private static bool ReconcileCompletedRewardGate(string trigger, object set, RewardsSet actualSet)
		{
			if (set == null || !IsRewardSetCompleteInBackend(set) || TurnCoordinator.P2PendingChoiceCount > 0)
			{
				return false;
			}
			bool flag = true;
			if (actualSet != null && actualSet.Rewards != null)
			{
				foreach (Reward reward in actualSet.Rewards)
				{
					if (reward != null && !ConfirmedRewardObjects.ContainsKey(reward) && !RewardBackendFlow.ResolvedRewards.Contains(reward))
					{
						flag = false;
						break;
					}
				}
			}
			if (!flag)
			{
				return false;
			}
			NRewardsScreen rewardGateScreen = RewardGateScreen;
			bool flag2 = IsScreenInOverlayStack(rewardGateScreen);
			string text = ((actualSet != null && actualSet.Player != null && actualSet.Player.NetId == TurnCoordinator.GetPlayer2NetId()) ? "P2" : "P1");
			GD.Print("[AiTeammate][Flow] reward-gate-reconcile-scan screen=" + ((rewardGateScreen == null) ? "null" : RuntimeHelpers.GetHashCode(rewardGateScreen).ToString()) + " owner=" + text + " isComplete=" + (rewardGateScreen != null && rewardGateScreen.IsComplete) + " overlayPresent=" + flag2 + " nativeState=Completed/Skipped");
			if (text == "P2" && rewardGateScreen != null)
			{
				bool flag3 = false;
				try
				{
					flag3 = rewardGateScreen.IsComplete;
				}
				catch
				{
				}
				if (!flag3)
				{
					ForceCompleteRewardScreenFromProceed(rewardGateScreen, "reconcile-p2-complete");
				}
				if (IsScreenInOverlayStack(rewardGateScreen))
				{
					NOverlayStack instance = NOverlayStack.Instance;
					if (instance != null)
					{
						instance.Remove(rewardGateScreen);
						GD.Print("[AiTeammate][Flow] reward-gate-reconcile-overlay-removed owner=P2 reason=" + (trigger ?? "native-complete"));
					}
				}
			}
			if (rewardGateScreen != null && GodotObject.IsInstanceValid(rewardGateScreen) && IsScreenInOverlayStack(rewardGateScreen) && !RewardBackendFlow.IsManagedScreen(rewardGateScreen) && RewardBackendFlow.CountRemainingButtons(rewardGateScreen) == 0 && !RewardBackendFlow.HasActiveCardSelectionOverlay() && TurnCoordinator.P2PendingChoiceCount == 0)
			{
				ForceCompleteRewardScreenFromProceed(rewardGateScreen, "unmanaged-empty-reconcile");
				NOverlayStack instance2 = NOverlayStack.Instance;
				if (instance2 != null)
				{
					instance2.Remove(rewardGateScreen);
				}
				GD.Print("[AiTeammate][Flow] reward-gate-reconcile-unmanaged-closed reason=unmanaged-empty-reconcile owner=" + text);
			}
			string text2 = RewardGateKey ?? "unknown";
			RewardGateScreenCompleted = true;
			RewardGateCompletedSignal = true;
			RewardGateSetCompleted = true;
			RewardGateBackendCompleted = true;
			if (RewardGateReadyWaiter != null && !RewardGateReadyWaiter.Task.IsCompleted)
			{
				RewardGateReadyWaiter.TrySetResult(true);
			}
			GD.Print("[AiTeammate][Flow] reward-gate-reconcile-complete key=" + text2 + " reason=" + (trigger ?? "native-complete"));
			RewardGateActive = false;
			RewardGateScreen = null;
			RewardGateSet = null;
			Callable.From(ReplayBlockedRoomExit).CallDeferred();
			return true;
		}

		public static void TryCompleteEventRewardGate(string trigger)
		{
			lock (RewardGateSync)
			{
				if (!RewardGateActive || RewardGateBackendCompleted)
				{
					return;
				}
				bool flag = false;
				if (RewardGateScreen != null)
				{
					flag = RewardBackendFlow.IsManagedScreen(RewardGateScreen);
				}
				else if (RewardBatchActive)
				{
					flag = true;
				}
				if (flag)
				{
					return;
				}
				bool flag2 = false;
				object obj = RewardGateSet;
				if (obj == null && RewardGateScreen != null)
				{
					try
					{
						FieldInfo fieldInfo = AccessTools.Field(typeof(NRewardsScreen), "_rewardsSet");
						obj = ((fieldInfo != null) ? fieldInfo.GetValue(RewardGateScreen) : null);
					}
					catch
					{
					}
				}
				RewardsSet rewardsSet = obj as RewardsSet;
				flag2 = obj == null || IsRewardSetCompleteInBackend(obj);
				bool flag3 = true;
				bool flag4 = true;
				try
				{
					if (NOverlayStack.Instance != null)
					{
						FieldInfo fieldInfo2 = AccessTools.Field(typeof(NOverlayStack), "_overlays");
						IList list = ((fieldInfo2 != null) ? (fieldInfo2.GetValue(NOverlayStack.Instance) as IList) : null);
						if (list != null)
						{
							for (int i = 0; i < list.Count; i++)
							{
								object obj3 = list[i];
								if (obj3 is NCardRewardSelectionScreen)
								{
									flag3 = false;
								}
								if (obj3 is NRewardsScreen)
								{
									NRewardsScreen nRewardsScreen = (NRewardsScreen)obj3;
									if (!nRewardsScreen.IsComplete)
									{
										flag4 = false;
									}
								}
							}
						}
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] check overlay stack exception: " + ex);
				}
				if (!flag3)
				{
					GD.Print(string.Format("[AiTeammate][Flow] event-reward-gate-waiting trigger={0} missing=card-selection-screen-open", trigger ?? "unknown"));
					return;
				}
				if (!flag4)
				{
					GD.Print(string.Format("[AiTeammate][Flow] event-reward-gate-waiting trigger={0} missing=rewards-screen-incomplete", trigger ?? "unknown"));
					if (!ReconcileCompletedRewardGate(trigger, obj, rewardsSet))
					{
					}
					return;
				}
				if (!flag2)
				{
					GD.Print(string.Format("[AiTeammate][Flow] event-reward-gate-waiting trigger={0} missing=rewards-set-incomplete", trigger ?? "unknown"));
					return;
				}
				if (flag2 && flag4 && flag3 && rewardsSet != null && rewardsSet.Rewards != null)
				{
					foreach (Reward reward in rewardsSet.Rewards)
					{
						if (reward != null && !ConfirmedRewardObjects.ContainsKey(reward))
						{
							MarkRewardBackendSkipped(reward, "screen-closed-set-completed");
						}
					}
				}
				bool flag5 = true;
				foreach (KeyValuePair<string, int> item in RewardGateExpected)
				{
					int value;
					if (!RewardGateConfirmed.TryGetValue(item.Key, out value) || value < item.Value)
					{
						flag5 = false;
						break;
					}
				}
				if (flag5)
				{
					foreach (TaskCompletionSource<bool> value2 in RewardSelectionWaiters.Values)
					{
						if (value2 != null && !value2.Task.IsCompleted)
						{
							flag5 = false;
							break;
						}
					}
				}
				if (!flag5)
				{
					GD.Print(string.Format("[AiTeammate][Flow] event-reward-gate-waiting trigger={0} missing=reward-tasks-unconfirmed", trigger ?? "unknown"));
					return;
				}
				if (TurnCoordinator.P2PendingChoiceCount > 0)
				{
					GD.Print(string.Format("[AiTeammate][Flow] event-reward-gate-waiting trigger={0} missing=p2-pending-choices({1})", trigger ?? "unknown", TurnCoordinator.P2PendingChoiceCount));
					return;
				}
				RewardGateScreenCompleted = true;
				RewardGateCompletedSignal = true;
				RewardGateSetCompleted = true;
				RewardGateBackendCompleted = true;
				string arg = RewardGateKey ?? "event-reward";
				GD.Print(string.Format("[AiTeammate][Flow] event-reward-gate-complete owner=P1 key={0}", arg));
				GD.Print(string.Format("[AiTeammate][Flow] reward-set-complete owner=P1 key={0} reason=event-card-overlay-removed", arg));
				GD.Print("[AiTeammate][Flow] room-exit-gate-release source=event-card-reward");
				if (RewardGateReadyWaiter != null && !RewardGateReadyWaiter.Task.IsCompleted)
				{
					RewardGateReadyWaiter.TrySetResult(true);
				}
				Callable.From(ReplayBlockedRoomExit).CallDeferred();
			}
		}

		public static bool IsRewardGateReleased(string source)
		{
			lock (RewardGateSync)
			{
				TryCompleteRewardGateLocked(source ?? "gate-check");
				if (!RewardBatchActive && (!RewardGateActive || RewardGateBackendCompleted))
				{
					return true;
				}
				GD.Print("[AiTeammate][Flow] room-exit-gate-wait source=" + (source ?? "unknown") + " expected=" + RewardGateExpected.Count + " screen=" + RewardGateScreenCompleted + " signal=" + RewardGateCompletedSignal + " sync=" + RewardGateSetCompleted);
				return false;
			}
		}

		public static void ReleaseRewardGate(string source)
		{
			lock (RewardGateSync)
			{
				if (!RewardBatchActive && RewardGateActive && RewardGateBackendCompleted)
				{
					RewardGateActive = false;
					RewardGateScreen = null;
					RewardGateSet = null;
					GD.Print("[AiTeammate][Flow] room-exit-gate-release source=" + (source ?? "unknown"));
				}
			}
		}

		public static Task WaitForRewardGate()
		{
			lock (RewardGateSync)
			{
				if (!RewardBatchActive && (!RewardGateActive || RewardGateBackendCompleted))
				{
					return Task.CompletedTask;
				}
				if (RewardGateReadyWaiter == null)
				{
					RewardGateReadyWaiter = new TaskCompletionSource<bool>();
				}
				return RewardGateReadyWaiter.Task;
			}
		}

		public static bool BeforeExitCurrentRoom(ref Task<AbstractRoom> result)
		{
			lock (RewardGateSync)
			{
				if (RewardGateExitReplay)
				{
					RewardGateExitReplay = false;
					RewardGateActive = false;
					RewardGateScreen = null;
					RewardGateSet = null;
					GD.Print("[AiTeammate][Flow] room-exit-gate-release source=exit-replay");
					return true;
				}
				if (!RewardBatchActive && (!RewardGateActive || RewardGateBackendCompleted))
				{
					if (RewardGateActive && RewardGateBackendCompleted)
					{
						RewardGateActive = false;
						RewardGateScreen = null;
						RewardGateSet = null;
						GD.Print("[AiTeammate][Flow] room-exit-gate-release source=backend-complete");
					}
					return true;
				}
				if (RewardGateExitWaiter == null)
				{
					RewardGateExitWaiter = new TaskCompletionSource<AbstractRoom>();
				}
				result = RewardGateExitWaiter.Task;
				GD.Print("[AiTeammate][Flow] room-exit-gate-wait source=RunManager.ExitCurrentRoom key=" + (RewardGateKey ?? "unknown"));
				return false;
			}
		}

		public static Task<AbstractRoom> BlockRoomExitOnGateError(Exception exception)
		{
			return Task.FromException<AbstractRoom>(exception ?? new InvalidOperationException("Reward room-exit gate failed"));
		}

		private static async void ReplayBlockedRoomExit()
		{
			TaskCompletionSource<AbstractRoom> waiter;
			lock (RewardGateSync)
			{
				waiter = RewardGateExitWaiter;
				if (waiter == null || waiter.Task.IsCompleted || RewardGateExitReplay)
				{
					return;
				}
				RewardGateExitReplay = true;
			}
			try
			{
				RunManager manager = RunManager.Instance;
				if (manager == null)
				{
					throw new InvalidOperationException("RunManager unavailable after reward completion");
				}
				MethodInfo exitMethod = AccessTools.Method(manager.GetType(), "ExitCurrentRoom");
				if (exitMethod == null)
				{
					throw new MissingMethodException(manager.GetType().FullName, "ExitCurrentRoom");
				}
				Task replayTask = exitMethod.Invoke(manager, null) as Task;
				if (replayTask == null)
				{
					throw new InvalidOperationException("ExitCurrentRoom did not return Task");
				}
				await replayTask;
				AbstractRoom room = null;
				PropertyInfo replayResult = replayTask.GetType().GetProperty("Result", BindingFlags.Instance | BindingFlags.Public);
				if (replayResult != null)
				{
					room = replayResult.GetValue(replayTask, null) as AbstractRoom;
				}
				waiter.TrySetResult(room);
				ReleaseRewardGate("exit-replay");
			}
			catch (Exception ex)
			{
				lock (RewardGateSync)
				{
					RewardGateExitReplay = false;
				}
				waiter.TrySetException(ex);
				GD.PrintErr("[AiTeammate][Flow] room-exit-gate-replay-failed exception=" + ex);
			}
		}

		public static async Task ReplayMoveAfterRewardGate(object action, MethodInfo executeMethod, string key)
		{
			string requestedGeneration = CurrentRunGeneration();
			await WaitForRewardGate();
			if (requestedGeneration != CurrentRunGeneration())
			{
				GD.Print("[AiTeammate][Flow] route-follow-replay-dropped key=" + key + " reason=stale-generation");
				return;
			}
			bool reserved = false;
			lock (RewardGateSync)
			{
				if (MoveRequests.ContainsKey(key))
				{
					GD.Print("[AiTeammate][Flow] route-follow-deduped action=MoveToMapCoordAction key=" + key);
					return;
				}
				MoveRequests[key] = 0;
				MoveReplayActions[action] = 0;
				reserved = true;
				string text = DestinationKey(action) ?? "unknown";
				GD.Print("[AiTeammate][Flow] route-follow-replay owner=P1 destination=" + text + " key=" + key);
				GD.Print("[AiTeammate][Flow] route-follow-request action=MoveToMapCoordAction key=" + key);
			}
			try
			{
				Task task = executeMethod.Invoke(action, null) as Task;
				if (task != null)
				{
					await task;
				}
			}
			finally
			{
				lock (RewardGateSync)
				{
					MoveReplayActions.Remove(action);
					if (!reserved)
					{
						MoveRequests.Remove(key);
					}
				}
			}
		}

		public static bool IsMoveReplay(object action)
		{
			lock (RewardGateSync)
			{
				return MoveReplayActions.ContainsKey(action);
			}
		}

		public static string CurrentRunGeneration()
		{
			try
			{
				object obj = ((RunManager.Instance != null) ? RunManager.Instance.DebugOnlyGetState() : null);
				return (obj != null) ? string.Concat(RuntimeHelpers.GetHashCode(obj).ToString(), ":act=", GetMember(obj, "CurrentActIndex"), ":reward-epoch=", RewardBackendFlow.RouteEpoch) : "no-run";
			}
			catch
			{
				return "unknown-run";
			}
		}

		public static void ResetRewardRouteState()
		{
			lock (RewardGateSync)
			{
				ResetAbandonedRewardTransaction();
				string text = CurrentRunGeneration();
				if (!string.Equals(RouteStateGeneration, text, StringComparison.Ordinal))
				{
					RouteRequests.Clear();
					MoveRequests.Clear();
					MoveReplayActions.Clear();
					DeferredMapVotes.Clear();
					RouteStateGeneration = text;
				}
				if (!RewardBatchActive && RewardGateBackendCompleted)
				{
					RewardGateActive = false;
					RewardGateScreen = null;
					RewardGateSet = null;
				}
			}
		}

		public static bool TryReserveRoute(string generation, string destination)
		{
			lock (RewardGateSync)
			{
				if (!string.Equals(RouteStateGeneration, generation, StringComparison.Ordinal))
				{
					RouteRequests.Clear();
					MoveRequests.Clear();
					MoveReplayActions.Clear();
					DeferredMapVotes.Clear();
					RouteStateGeneration = generation;
				}
				if (RewardBatchActive || (RewardGateActive && !RewardGateBackendCompleted))
				{
					GD.Print("[AiTeammate][Flow] route-follow-rejected reason=reward-set-incomplete destination=" + (destination ?? "unknown"));
					return false;
				}
				string text = (generation ?? "unknown") + "|" + (destination ?? "unknown");
				if (RouteRequests.ContainsKey(text))
				{
					GD.Print("[AiTeammate][Flow] route-follow-deduped key=" + text);
					return false;
				}
				RouteRequests[text] = 0;
				GD.Print("[AiTeammate][Flow] route-follow-request key=" + text);
				return true;
			}
		}

		private static void SafeFlowLog(string msg)
		{
			try
			{
				Assembly entryAssembly = Assembly.GetEntryAssembly();
				string text = ((entryAssembly != null) ? entryAssembly.GetName().Name : "");
				if (text.IndexOf("test_", StringComparison.OrdinalIgnoreCase) < 0)
				{
					GD.Print(msg);
				}
			}
			catch
			{
			}
		}

		public static bool TryReserveMove(string generation, string destination)
		{
			return TryReserveMove(generation, destination, 0uL);
		}

		public static bool TryReserveMove(string generation, string destination, ulong ownerId)
		{
			lock (RewardGateSync)
			{
				if (!string.Equals(RouteStateGeneration, generation, StringComparison.Ordinal))
				{
					RouteRequests.Clear();
					MoveRequests.Clear();
					MoveReplayActions.Clear();
					DeferredMapVotes.Clear();
					RouteStateGeneration = generation;
				}
				ulong num = 0uL;
				try
				{
					num = TurnCoordinator.GetPlayer2NetId();
				}
				catch
				{
				}
				bool flag = ownerId != 0 && ((num != 0 && ownerId == num) || (num == 0 && ownerId > 1));
				if (!flag && (RewardBatchActive || (RewardGateActive && !RewardGateBackendCompleted)))
				{
					SafeFlowLog("[AiTeammate][Flow] route-follow-rejected action=MoveToMapCoordAction reason=reward-set-incomplete owner=" + ownerId + " destination=" + (destination ?? "unknown"));
					return false;
				}
				string text = (generation ?? "unknown") + "|" + ownerId + "|" + (destination ?? "unknown");
				if (MoveRequests.ContainsKey(text))
				{
					if (flag)
					{
						SafeFlowLog("[AiTeammate][Flow] MoveToMapCoordAction pass-through-repeat owner=P2 key=" + text);
						return true;
					}
					SafeFlowLog("[AiTeammate][Flow] route-follow-deduped action=MoveToMapCoordAction key=" + text);
					return false;
				}
				MoveRequests[text] = 0;
				SafeFlowLog("[AiTeammate][Flow] MoveToMapCoordAction owner=" + ownerId + " key=" + text);
				return true;
			}
		}

		public static bool BeforeMoveToMapCoordAction(object action, ref Task result)
		{
			if (action == null)
			{
				return true;
			}
			if (IsMoveReplay(action))
			{
				GD.Print("[AiTeammate][Flow] MoveToMapCoordAction source=gate-replay");
				return true;
			}
			TryCompleteEventRewardGate("before-move-action");
			ulong num = 0uL;
			try
			{
				GameAction gameAction = action as GameAction;
				if (gameAction != null)
				{
					num = gameAction.OwnerId;
				}
			}
			catch
			{
			}
			ulong player2NetId = TurnCoordinator.GetPlayer2NetId();
			bool flag = num != 0 && player2NetId != 0 && num == player2NetId;
			string text = DestinationKey(action);
			if (string.IsNullOrEmpty(text))
			{
				text = action.ToString();
			}
			string text2 = CurrentRunGeneration();
			string key = text2 + "|" + num + "|" + text;
			if (flag)
			{
				GD.Print(string.Format("[AiTeammate][Flow] MoveToMapCoordAction pass-through owner=P2 ({0}) dest={1} gate={2}", num, text, IsRewardGateActive()));
				TryReserveMove(text2, text, num);
				return true;
			}
			if (ShouldBypassLocalRewardGateInSyncAction(HybridRoomRoster.HasHybridRealMultiplayerBots()))
			{
				EnsureHybridRoomExitSyncedOnMove("BeforeMoveToMapCoord");
				return true;
			}
			// M2.12 T3.3: NEVER swallow the map move here. If a residual shop coroutine / pending bot
			// choice is still alive in a local loopback room, converge it in place, mark the bots as
			// having left the merchant, and let the vanilla room transition run.
			if (LocalDuoHost.IsLocalDuoHostActive && IsCurrentRoomMerchant() && IsShopVisitGateActive())
			{
				BattleTraceRecorder.SafePrint("[AiTeammate][Flow] shop-gate-move-forced-release destination=" + text);
				try
				{
					ResolveAllPendingManagedBotChoices("loopback-shop-move-release");
					MarkAllManagedBotsLeaving("BeforeMoveToMapCoord");
				}
				catch (Exception exShopRelease)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] shop-gate-move-release exception: " + exShopRelease.Message);
				}
				return true;
			}
			if (LocalDuoHost.IsLocalDuoHostActive && IsCurrentRoomRestSite())
			{
				try
				{
					EnsureAllManagedBotsRestSiteCompletedOnExit("BeforeMoveToMapCoord");
				}
				catch (Exception exRestRelease)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] loopback-rest-move-release exception: " + exRestRelease.Message);
				}
			}
			if (IsRewardGateActive())
			{
				GD.Print(string.Format("[AiTeammate][Flow] route-follow-rejected action=MoveToMapCoordAction reason=reward-set-incomplete owner={0} batch={1} gate={2} backendDone={3} destination={4}", num, RewardBatchActive, RewardGateActive, RewardGateBackendCompleted, text));
				MethodInfo methodInfo = AccessTools.Method(action.GetType(), "ExecuteAction");
				if (methodInfo == null)
				{
					GD.PrintErr("[AiTeammate][Flow] MoveToMapCoordAction blocked reason=execute-method-unavailable destination=" + text);
					result = Task.CompletedTask;
					return false;
				}
				result = ReplayMoveAfterRewardGate(action, methodInfo, key);
				return false;
			}
			if (!TryReserveMove(text2, text, num))
			{
				result = Task.CompletedTask;
				return false;
			}
			return true;
		}

		public static bool ShouldBypassLocalRewardGateInSyncAction(bool isHybridRoom)
		{
			return isHybridRoom;
		}

		private static int _shopVoteReplayDepth = 0;

		public static bool IsInShopVoteReplayScope()
		{
			return System.Threading.Volatile.Read(ref _shopVoteReplayDepth) > 0;
		}

		public static void EnterShopVoteReplayScope()
		{
			System.Threading.Interlocked.Increment(ref _shopVoteReplayDepth);
		}

		public static void ExitShopVoteReplayScope()
		{
			int val = System.Threading.Interlocked.Decrement(ref _shopVoteReplayDepth);
			if (val < 0)
			{
				System.Threading.Volatile.Write(ref _shopVoteReplayDepth, 0);
			}
		}

		public static void ReleaseShopDeferredVoteKey(string shopKey)
		{
			if (string.IsNullOrEmpty(shopKey))
			{
				return;
			}
			lock (RewardGateSync)
			{
				DeferredMapVotes.Remove(shopKey);
			}
		}

		public static bool ShouldBotBackfillMapVote(string botCurrentCoordKey, string targetCoordKey)
		{
			return string.IsNullOrEmpty(botCurrentCoordKey) || !string.Equals(botCurrentCoordKey, targetCoordKey, StringComparison.OrdinalIgnoreCase);
		}

		public static bool BeforeMapVote(object synchronizer, Player player, MapLocation source, object destination)
		{
			// M2.3 red line: in a hybrid room the already-broadcast vote must NEVER be swallowed
			// unilaterally. Everything below this line is local-loopback only.
			if (ShouldBypassLocalRewardGateInSyncAction(HybridRoomRoster.HasHybridRealMultiplayerBots()))
			{
				return true;
			}
			TryCompleteEventRewardGate("before-map-vote");
			// Issue #2 fix: while ReplayMapVoteAfterShopGate is actively replaying PlayerVotedForMapCoord,
			// never self-dedupe or re-defer the replay call (even if a timeout unwind is still finishing).
			if (IsInShopVoteReplayScope())
			{
				return true;
			}
			// M2.12 T3.3: local loopback + shop still running -> defer the HUMAN vote (never swallow it)
			// through the existing DeferredMapVotes replay machinery, with an 8s hard cap.
			if (LocalDuoHost.IsLocalDuoHostActive && IsCurrentRoomMerchant() && IsShopVisitGateActive())
			{
				string shopDestination = DestinationKey(destination) ?? "unknown";
				string shopKey = CurrentRunGeneration() + "|" + ((player != null) ? player.NetId.ToString() : "unknown") + "|shop-pending-vote";
				lock (RewardGateSync)
				{
					if (DeferredMapVotes.ContainsKey(shopKey))
					{
						GD.Print("[AiTeammate][Flow] shop-vote-deduped action=PlayerVotedForMapCoord key=" + shopKey);
						return false;
					}
					DeferredMapVotes[shopKey] = 0;
				}
				GD.Print("[AiTeammate][Flow] shop-vote-deferred reason=shop-gate-active source=" + source + " destination=" + shopDestination);
				ReplayMapVoteAfterShopGate(synchronizer, player, source, destination, shopKey);
				return false;
			}
			if (!IsRewardGateActive())
			{
				return true;
			}
			string text = DestinationKey(destination) ?? "unknown";
			string text2 = CurrentRunGeneration() + "|" + ((player != null) ? player.NetId.ToString() : "unknown") + "|pending-vote";
			lock (RewardGateSync)
			{
				if (DeferredMapVotes.ContainsKey(text2))
				{
					GD.Print("[AiTeammate][Flow] route-follow-deduped action=PlayerVotedForMapCoord key=" + text2);
					return false;
				}
				DeferredMapVotes[text2] = 0;
			}
			GD.Print(string.Concat("[AiTeammate][Flow] route-follow-request state=pending action=PlayerVotedForMapCoord reason=reward-set-incomplete source=", source, " destination=", text));
			ReplayMapVoteAfterRewardGate(synchronizer, player, source, destination, text2);
			return false;
		}

		/// <summary>
		/// M2.12 T3.3: replays the deferred loopback map vote once the shop gate closes, or after the
		/// 8 second hard cap (which force-resolves every managed bot choice first, so nothing can hang).
		/// </summary>
		private static async void ReplayMapVoteAfterShopGate(object synchronizer, Player player, MapLocation source, object destination, string key)
		{
			string generation = CurrentRunGeneration();
			DateTime startedUtc = DateTime.UtcNow;
			bool timedOut = false;
			try
			{
				while (true)
				{
					if (!IsCurrentRoomMerchant() || !IsShopVisitGateActive())
					{
						break;
					}
					if ((DateTime.UtcNow - startedUtc).TotalSeconds >= ShopVisitGateHardCapSeconds)
					{
						timedOut = true;
						break;
					}
					await Task.Delay(100);
				}
			}
			catch (Exception exWait)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] shop-vote-wait-failed key=" + key + " exception=" + exWait.Message);
			}
			if (timedOut)
			{
				try
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] shop-vote-gate-timeout -> forced-resolve then release key=" + key);
					ResolveAllPendingManagedBotChoices("loopback-shop-vote-timeout");
					TurnCoordinator.ResetP2PendingChoiceCount("loopback-shop-vote-timeout");
					MarkAllManagedBotsLeaving("loopback-shop-vote-timeout");
				}
				catch (Exception exForce)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] shop-vote-gate-timeout force-resolve exception: " + exForce.Message);
				}
			}
			Callable.From(delegate
			{
				// Issue #2 fix: release the pending-vote dedupe key BEFORE invoking PlayerVotedForMapCoord,
				// otherwise BeforeMapVote runs synchronously inside Invoke and self-dedupes the replay.
				ReleaseShopDeferredVoteKey(key);
				try
				{
					if (generation != CurrentRunGeneration())
					{
						GD.Print("[AiTeammate][Flow] shop-vote-replay-dropped reason=stale-generation key=" + key);
					}
					else if (synchronizer != null && player != null)
					{
						MethodInfo methodInfo = AccessTools.Method(synchronizer.GetType(), "PlayerVotedForMapCoord");
						if (methodInfo != null)
						{
							EnterShopVoteReplayScope();
							try
							{
								GD.Print("[AiTeammate][Flow] shop-vote-replay owner=P" + player.NetId + " destination=" + DestinationKey(destination) + " timeout=" + (timedOut ? "1" : "0") + " key=" + key);
								methodInfo.Invoke(synchronizer, new object[3] { player, source, destination });
							}
							finally
							{
								ExitShopVoteReplayScope();
							}
						}
					}
				}
				catch (Exception ex2)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] shop-vote-replay-failed key=" + key + " exception=" + ex2);
				}
				finally
				{
					ReleaseShopDeferredVoteKey(key);
				}
			}).CallDeferred();
		}

		private static async void ReplayMapVoteAfterRewardGate(object synchronizer, Player player, MapLocation source, object destination, string key)
		{
			string generation = CurrentRunGeneration();
			try
			{
				await WaitForRewardGate();
			}
			catch (OperationCanceledException)
			{
				lock (RewardGateSync)
				{
					DeferredMapVotes.Remove(key);
					return;
				}
			}
			Callable.From(delegate
			{
				try
				{
					if (generation != CurrentRunGeneration())
					{
						GD.Print("[AiTeammate][Flow] route-follow-rejected reason=stale-generation key=" + key);
					}
					else if (synchronizer != null && player != null)
					{
						MethodInfo methodInfo = AccessTools.Method(synchronizer.GetType(), "PlayerVotedForMapCoord");
						if (methodInfo != null)
						{
							BattleTraceRecorder.SafePrint("[AiTeammate][Flow] route-follow-replay owner=P1 destination=" + DestinationKey(destination) + " key=" + key);
							methodInfo.Invoke(synchronizer, new object[3] { player, source, destination });
							if (!HybridRoomRoster.HasHybridRealMultiplayerBots())
							{
								List<Player> bots = LocalSquadManager5_209.GetManagedBotPlayers(GetRunState());
								if (bots.Count == 0)
								{
									Player p2Fallback = GetPlayer2();
									if (p2Fallback != null) bots.Add(p2Fallback);
								}
								for (int bi = 0; bi < bots.Count; bi++)
								{
									Player bot = bots[bi];
									if (bot == null || (bot.Creature != null && !bot.Creature.IsAlive)) continue;
									methodInfo.Invoke(synchronizer, new object[3] { bot, source, destination });
									BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-route-follow owner=P{0} destination={1} source=replay", bot.NetId, DestinationKey(destination)));
								}
							}
						}
					}
				}
				catch (Exception ex2)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] route-vote-replay-failed key=" + key + " exception=" + ex2);
				}
				finally
				{
					lock (RewardGateSync)
					{
						DeferredMapVotes.Remove(key);
					}
				}
			}).CallDeferred();
		}

		/// <summary>
		/// M2.12 T3.2: hybrid rooms keep BeforeMapVote / BeforeMoveToMapCoord as pure pass-through.
		/// Only the BOT's own follow vote is delayed (max 8s) while the shop gate is active; on timeout
		/// every managed bot choice is force-resolved and the follow is released immediately.
		/// </summary>
		public static bool BeginHybridBotMapFollowBatch(MapSelectionSynchronizer mapSync, List<Player> bots, MapLocation source, MapVote targetVote, string tag)
		{
			if (bots == null || bots.Count == 0)
			{
				return false;
			}
			if (IsCurrentRoomMerchant() && IsShopVisitGateActive())
			{
				GD.Print(string.Format("[AiTeammate][Hybrid] shop-gate bot-map-follow deferred count={0} tag={1}", bots.Count, tag ?? "HybridMapFollow"));
				DeferHybridBotMapFollowAfterShopGate(mapSync, bots, source, targetVote, tag, CurrentRunGeneration());
				return true;
			}
			EnqueueHybridBotMapFollow(mapSync, bots, source, targetVote, tag);
			return true;
		}

		private static void EnqueueHybridBotMapFollow(MapSelectionSynchronizer mapSync, List<Player> bots, MapLocation source, MapVote targetVote, string tag)
		{
			for (int i = 0; i < bots.Count; i++)
			{
				Player bot = bots[i];
				if (bot == null)
				{
					continue;
				}
				MapVote? botVote = (mapSync != null) ? mapSync.GetVote(bot) : null;
				if (botVote.HasValue && botVote.Value.coord.Equals(targetVote.coord))
				{
					continue;
				}
				VoteForMapCoordAction voteAct = new VoteForMapCoordAction(bot, source, targetVote);
				HybridVirtualPeerPump.EnqueueBotActionToHost(bot.NetId, voteAct, tag ?? "HybridMapFollow");
				GD.Print(string.Format("[AiTeammate][Hybrid] Bot P{0} routed VoteForMapCoordAction coord={1}", bot.NetId, targetVote.coord));
			}
		}

		private static async void DeferHybridBotMapFollowAfterShopGate(MapSelectionSynchronizer mapSync, List<Player> bots, MapLocation source, MapVote targetVote, string tag, string generation)
		{
			DateTime startedUtc = DateTime.UtcNow;
			bool timedOut = false;
			try
			{
				while (IsCurrentRoomMerchant() && IsShopVisitGateActive())
				{
					if ((DateTime.UtcNow - startedUtc).TotalSeconds >= ShopVisitGateHardCapSeconds)
					{
						timedOut = true;
						break;
					}
					await Task.Delay(120);
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Hybrid] shop-gate bot-map-follow wait failed: " + ex.Message);
			}
			if (timedOut)
			{
				try
				{
					GD.PrintErr("[AiTeammate][Flow] hybrid-shop-follow-timeout -> forced-resolve");
					ResolveAllPendingManagedBotChoices("hybrid-shop-follow-timeout");
					MarkAllManagedBotsLeaving("hybrid-shop-follow-timeout");
				}
				catch (Exception exForce)
				{
					GD.PrintErr("[AiTeammate][Flow] hybrid-shop-follow-timeout force-resolve exception: " + exForce.Message);
				}
			}
			Callable.From(delegate
			{
				try
				{
					if (!string.Equals(generation, CurrentRunGeneration(), StringComparison.Ordinal))
					{
						GD.Print("[AiTeammate][Hybrid] shop-gate bot-map-follow dropped reason=stale-generation");
						return;
					}
					EnqueueHybridBotMapFollow(mapSync, bots, source, targetVote, tag);
				}
				catch (Exception ex2)
				{
					GD.PrintErr("[AiTeammate][Hybrid] shop-gate bot-map-follow replay failed: " + ex2.Message);
				}
			}).CallDeferred();
		}

		public static string DestinationKey(object value)
		{
			if (value == null)
			{
				return null;
			}
			try
			{
				PropertyInfo property = value.GetType().GetProperty("HasValue");
				if (property != null && property.PropertyType == typeof(bool) && !(bool)property.GetValue(value, null))
				{
					return null;
				}
				PropertyInfo property2 = value.GetType().GetProperty("Value");
				if (property2 != null)
				{
					object value2 = property2.GetValue(value, null);
					if (value2 != null)
					{
						value = value2;
					}
				}
				object obj = GetMember(value, "Coord") ?? GetMember(value, "coord") ?? GetMember(value, "Destination") ?? GetMember(value, "destination") ?? GetMember(value, "_destination");
				return (obj != null) ? obj.ToString() : value.ToString();
			}
			catch
			{
				return value.ToString();
			}
		}

		public static bool IsRewardGateActive()
		{
			lock (RewardGateSync)
			{
				return RewardBatchActive || (RewardGateActive && !RewardGateBackendCompleted);
			}
		}

		/// <summary>
		/// M2.12: the shop-visit gate is deliberately SEPARATE from IsRewardGateActive() so reward
		/// batching semantics stay untouched. True while any managed AI bot is still inside the shop
		/// coroutine or still owns a pending choice.
		/// </summary>
		public static bool IsShopVisitGateActive()
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return false;
				}
				return IsShopVisitGateActiveFor(false, false, IsExecutingShopBatch, IsExecutingP2AutoShop, IsExecutingP2AutoRemoval, HasAnyPendingManagedBotChoice());
			}
			catch
			{
				return false;
			}
		}

		/// <summary>
		/// PURE shop-visit gate evaluator (offline-testable, no Godot / RunManager access).
		/// Deliberately independent of IsRewardGateActive() so reward batching is never polluted.
		/// </summary>
		public static bool IsShopVisitGateActiveFor(bool observerActive, bool vanillaSingleplayerSilent, bool shopBatch, bool p2AutoShop, bool p2AutoRemoval, bool pendingManagedBotChoice)
		{
			if (observerActive || vanillaSingleplayerSilent)
			{
				return false;
			}
			return shopBatch || p2AutoShop || p2AutoRemoval || pendingManagedBotChoice;
		}

		public static bool HasAnyPendingManagedBotChoice()
		{
			try
			{
				IRunState runState = GetRunState();
				List<Player> bots = LocalSquadManager5_209.GetManagedBotPlayers(runState);
				if (bots.Count == 0)
				{
					return false;
				}
				if (TurnCoordinator.P2PendingChoiceCount > 0)
				{
					return true;
				}
				for (int i = 0; i < bots.Count; i++)
				{
					if (bots[i] != null && HasPendingP2Choice(bots[i]))
					{
						return true;
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] HasAnyPendingManagedBotChoice exception: " + ex.Message);
			}
			return false;
		}

		public static bool IsCurrentRoomMerchant()
		{
			try
			{
				IRunState runState = GetRunState();
				return runState != null && runState.CurrentRoom is MerchantRoom;
			}
			catch
			{
				return false;
			}
		}

		public static bool IsCurrentRoomRestSite()
		{
			try
			{
				IRunState runState = GetRunState();
				return runState != null && runState.CurrentRoom is RestSiteRoom;
			}
			catch
			{
				return false;
			}
		}

		public static string FormatShopVisitRoomId(int totalFloor, int roomCount, string roomId, int instanceHash)
		{
			string idPart = string.IsNullOrEmpty(roomId) ? "none" : roomId;
			return string.Format("f{0}:r{1}:id{2}:h{3}", totalFloor, roomCount, idPart, instanceHash);
		}

		public static string ResolveMerchantVisitId(IRunState runState, MerchantRoom merchantRoom)
		{
			int totalFloor = 0;
			int roomCount = 0;
			if (runState != null)
			{
				try { totalFloor = runState.TotalFloor; } catch { totalFloor = 0; }
				try { roomCount = runState.CurrentRoomCount; } catch { roomCount = 0; }
			}
			string roomId = "none";
			int instanceHash = 0;
			if (merchantRoom != null)
			{
				try
				{
					if (merchantRoom.Id.HasValue)
					{
						roomId = merchantRoom.Id.Value.ToString();
					}
				}
				catch
				{
				}
				instanceHash = RuntimeHelpers.GetHashCode(merchantRoom);
			}
			return FormatShopVisitRoomId(totalFloor, roomCount, roomId, instanceHash);
		}

		public static string ResolveMerchantVisitIdFromObjects(object runStateObj, object merchantRoomObj)
		{
			IRunState typedState = runStateObj as IRunState;
			MerchantRoom typedRoom = merchantRoomObj as MerchantRoom;
			if (typedRoom != null)
			{
				return ResolveMerchantVisitId(typedState, typedRoom);
			}
			int totalFloor = 0;
			int roomCount = 0;
			if (typedState != null)
			{
				try { totalFloor = typedState.TotalFloor; } catch { totalFloor = 0; }
				try { roomCount = typedState.CurrentRoomCount; } catch { roomCount = 0; }
			}
			else if (runStateObj != null)
			{
				try
				{
					object tf = GetMember(runStateObj, "TotalFloor");
					if (tf != null) totalFloor = Convert.ToInt32(tf);
				}
				catch { }
				try
				{
					object rc = GetMember(runStateObj, "CurrentRoomCount");
					if (rc != null) roomCount = Convert.ToInt32(rc);
				}
				catch { }
			}
			string roomId = "none";
			if (merchantRoomObj != null)
			{
				try
				{
					PropertyInfo propId = merchantRoomObj.GetType().GetProperty("Id");
					if (propId != null)
					{
						object val = propId.GetValue(merchantRoomObj, null);
						if (val != null) roomId = val.ToString();
					}
				}
				catch { }
			}
			int instanceHash = (merchantRoomObj != null) ? RuntimeHelpers.GetHashCode(merchantRoomObj) : 0;
			return FormatShopVisitRoomId(totalFloor, roomCount, roomId, instanceHash);
		}

		public static string FormatFallbackShopBarrierRoomId(int totalFloor, int roomCount, string locationText)
		{
			string locPart = string.IsNullOrEmpty(locationText) ? "loc-none" : locationText;
			return "no-shop-room:f" + totalFloor.ToString() + ":r" + roomCount.ToString() + ":" + locPart;
		}

		public static string FormatRestVisitRoomId(int totalFloor, int roomCount, string roomId, int instanceHash)
		{
			string idPart = string.IsNullOrEmpty(roomId) ? "none" : roomId;
			return string.Format("f{0}:r{1}:id{2}:h{3}", totalFloor, roomCount, idPart, instanceHash);
		}

		public static string ResolveRestVisitId(IRunState runState, RestSiteRoom restRoom)
		{
			int totalFloor = 0;
			int roomCount = 0;
			if (runState != null)
			{
				try { totalFloor = runState.TotalFloor; } catch { totalFloor = 0; }
				try { roomCount = runState.CurrentRoomCount; } catch { roomCount = 0; }
			}
			string roomId = "none";
			int instanceHash = 0;
			if (restRoom != null)
			{
				try
				{
					if (restRoom.Id.HasValue)
					{
						roomId = restRoom.Id.Value.ToString();
					}
				}
				catch
				{
				}
				instanceHash = RuntimeHelpers.GetHashCode(restRoom);
			}
			return FormatRestVisitRoomId(totalFloor, roomCount, roomId, instanceHash);
		}

		public static string FormatFallbackRestBarrierRoomId(int totalFloor, int roomCount, string locationText)
		{
			string locPart = string.IsNullOrEmpty(locationText) ? "loc-none" : locationText;
			return "no-rest-room:f" + totalFloor.ToString() + ":r" + roomCount.ToString() + ":" + locPart;
		}

		private static FieldInfo _cachedMerchantPlayersLeavingField = null;
		private static bool _cachedMerchantPlayersLeavingResolved = false;

		public static bool IsManagedBotMerchantExitIncomplete(MerchantSynchronizer synchronizer, ulong botNetId)
		{
			try
			{
				if (synchronizer == null || botNetId == 0UL)
				{
					return false;
				}
				if (!_cachedMerchantPlayersLeavingResolved)
				{
					_cachedMerchantPlayersLeavingField = AccessTools.Field(typeof(MerchantSynchronizer), "_playersLeaving");
					_cachedMerchantPlayersLeavingResolved = true;
				}
				if (_cachedMerchantPlayersLeavingField == null)
				{
					return true;
				}
				IDictionary dict = _cachedMerchantPlayersLeavingField.GetValue(synchronizer) as IDictionary;
				if (dict == null)
				{
					return true;
				}
				if (!dict.Contains(botNetId))
				{
					return true;
				}
				object entry = dict[botNetId];
				TaskCompletionSource tcs = entry as TaskCompletionSource;
				if (tcs != null)
				{
					return !tcs.Task.IsCompleted;
				}
				if (entry != null)
				{
					PropertyInfo taskProp = entry.GetType().GetProperty("Task");
					Task t = (taskProp != null) ? (taskProp.GetValue(entry, null) as Task) : null;
					if (t != null)
					{
						return !t.IsCompleted;
					}
				}
				return false;
			}
			catch
			{
				return true;
			}
		}

		public static bool ShouldSyncHybridRoomExitOnMove(bool isHybridRoom, bool isMerchantRoom, bool isRestRoom, bool hasPendingBotExit)
		{
			return isHybridRoom && (isMerchantRoom || isRestRoom) && hasPendingBotExit;
		}

		/// <summary>
		/// v1.2.7: Hybrid room exit self-healing before MoveToMapCoordAction passes through.
		/// Covers both MerchantRoom and RestSiteRoom so no managed bot can leave an incomplete
		/// synchronizer TCS that causes a black screen on room transition. Strictly synchronous
		/// and fully wrapped in try/catch; never blocks or throws into map movement.
		/// </summary>
		public static void EnsureHybridRoomExitSyncedOnMove(string reason)
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return;
				}
				bool isHybrid = HybridRoomRoster.HasHybridRealMultiplayerBots();
				if (!isHybrid)
				{
					return;
				}
				IRunState runState = GetRunState();
				if (runState == null)
				{
					return;
				}
				bool isMerchant = runState.CurrentRoom is MerchantRoom;
				bool isRest = runState.CurrentRoom is RestSiteRoom;
				if (!isMerchant && !isRest)
				{
					return;
				}
				List<Player> bots = LocalSquadManager5_209.GetManagedBotPlayers(runState);
				if (bots == null || bots.Count == 0)
				{
					return;
				}
				string tag = string.IsNullOrEmpty(reason) ? "BeforeMoveToMapCoord" : reason;
				if (isMerchant)
				{
					MerchantSynchronizer merchSync = (RunManager.Instance != null) ? RunManager.Instance.MerchantSynchronizer : null;
					bool hasPendingMerchant = false;
					if (merchSync != null)
					{
						string generation = CurrentRunGeneration();
						string roomId = GetShopRoomIdForBarrier(runState);
						string baseKey = generation + "|" + roomId + "|shop-exit";
						for (int i = 0; i < bots.Count; i++)
						{
							Player bot = bots[i];
							if (bot == null || bot.NetId == 0UL) continue;
							bool keyMarked = false;
							lock (ShopExitBarrierSync)
							{
								keyMarked = string.Equals(ShopExitBarrierRunGen, generation, StringComparison.Ordinal)
									&& ShopExitMarkedKeys.Contains(baseKey + "|P" + bot.NetId);
							}
							if (!keyMarked || IsManagedBotMerchantExitIncomplete(merchSync, bot.NetId))
							{
								hasPendingMerchant = true;
								break;
							}
						}
					}
					if (ShouldSyncHybridRoomExitOnMove(isHybrid, true, false, hasPendingMerchant))
					{
						BattleTraceRecorder.SafePrint("[AiTeammate][Shop] hybrid-move-exit-self-heal triggering MarkAllManagedBotsLeaving reason=" + tag);
						try { ResolveAllPendingManagedBotChoices("hybrid-move-shop-exit"); } catch { }
						MarkAllManagedBotsLeaving(tag);
					}
				}
				if (isRest)
				{
					object restSync = FindRestSiteSynchronizer();
					List<Player> incompleteBots = new List<Player>();
					if (restSync != null)
					{
						for (int i = 0; i < bots.Count; i++)
						{
							Player bot = bots[i];
							if (bot == null || bot.NetId == 0UL) continue;
							if (IsManagedBotRestSiteIncomplete(restSync, bot))
							{
								incompleteBots.Add(bot);
							}
						}
					}
					if (ShouldSyncHybridRoomExitOnMove(isHybrid, false, true, incompleteBots.Count > 0))
					{
						BattleTraceRecorder.SafePrint(string.Format(
							"[AiTeammate][Rest] hybrid-move-exit-self-heal pendingBots={0} reason={1}",
							incompleteBots.Count, tag));
						try { ResolveAllPendingManagedBotChoices("hybrid-move-rest-exit"); } catch { }
						NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
						RunLocation loc = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
						for (int i = 0; i < incompleteBots.Count; i++)
						{
							Player bot = incompleteBots[i];
							try
							{
								HybridMultiplayerHostBridge.TryReplyRestSiteSkippedForVirtualBot(hostSvc, bot.NetId, loc);
							}
							catch (Exception exBotRest)
							{
								BattleTraceRecorder.SafePrintErr(string.Format(
									"[AiTeammate][Rest] hybrid-move-exit-self-heal failed owner=P{0}: {1}",
									bot.NetId, exBotRest.Message));
							}
						}
						try { HybridVirtualPeerPump.FlushHighPriorityBarrierMessagesNow(16, "rest-exit-move-self-heal"); } catch { }
					}
				}
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] EnsureHybridRoomExitSyncedOnMove exception: " + ex.Message);
			}
		}

		/// <summary>
		/// M2.12 / v1.2.7: stable per-visit id for the shop-exit barrier dedupe key (runGen|roomId|shop-exit).
		/// </summary>
		public static string GetShopRoomIdForBarrier(IRunState runState)
		{
			try
			{
				AbstractRoom room = (runState != null) ? runState.CurrentRoom : null;
				MerchantRoom merchantRoom = room as MerchantRoom;
				if (merchantRoom == null)
				{
					if (runState != null)
					{
						return FormatFallbackShopBarrierRoomId(runState.TotalFloor, runState.CurrentRoomCount, runState.RunLocation.ToString());
					}
					return "no-shop-room:no-state";
				}
				return ResolveMerchantVisitId(runState, merchantRoom);
			}
			catch
			{
				return "unknown-room";
			}
		}

		/// <summary>
		/// M2.12: re-arm the shop-exit barrier when a NEW merchant visit starts (run switch / re-entry).
		/// </summary>
		public static void ResetShopExitBarrier(string reason)
		{
			try
			{
				lock (ShopExitBarrierSync)
				{
					ShopExitMarkedKeys.Clear();
					ShopExitBarrierRunGen = CurrentRunGeneration();
				}
				GD.Print("[AiTeammate][Shop] shop-exit-barrier-armed reason=" + (reason ?? "unknown"));
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] ResetShopExitBarrier exception: " + ex.Message);
			}
		}

		/// <summary>
		/// M2.12 core: completes MerchantSynchronizer._playersLeaving for EVERY managed AI bot so that
		/// MerchantRoom.BeforeExit -> WaitForAllPlayersLeaving() can never hang (black screen).
		/// Local loopback: direct MarkPlayerLeaving (pure local TCS, zero side effects).
		/// Hybrid room: ExitingMerchantRoomMessage into the virtual-peer pump (host re-broadcasts it to
		/// remote real clients because ShouldBroadcast == true), plus a host-side MarkPlayerLeaving
		/// fallback so the host can never deadlock if the pump rejects the packet.
		/// Strictly synchronous: no await, no lock held across calls.
		/// </summary>
		public static void MarkAllManagedBotsLeaving(string reason)
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return;
				}
				RunManager manager = RunManager.Instance;
				if (manager == null)
				{
					return;
				}
				MerchantSynchronizer synchronizer = manager.MerchantSynchronizer;
				if (synchronizer == null)
				{
					return;
				}
				IRunState runState = GetRunState();
				if (runState == null)
				{
					return;
				}
				List<Player> bots = LocalSquadManager5_209.GetManagedBotPlayers(runState);
				if (bots.Count == 0)
				{
					return;
				}
				bool loopback = LocalDuoHost.IsLocalDuoHostActive;
				bool hybrid = HybridRoomRoster.HasHybridRealMultiplayerBots();
				if (!loopback && !hybrid)
				{
					return;
				}
				if (hybrid)
				{
					HybridVirtualPeerPump.FlushPendingNormalChoicesBeforeBarrier(16, "shop-exit-barrier");
				}
				string generation = CurrentRunGeneration();
				string roomId = GetShopRoomIdForBarrier(runState);
				string baseKey = generation + "|" + roomId + "|shop-exit";
				for (int i = 0; i < bots.Count; i++)
				{
					Player bot = bots[i];
					if (bot == null || bot.NetId == 0UL)
					{
						continue;
					}
					if (loopback)
					{
						MarkMerchantPlayerLeaving(synchronizer, bot.NetId);
						GD.Print(string.Format("[AiTeammate][Shop] shop-exit-marked owner=P{0} channel=loopback reason={1}", bot.NetId, reason ?? "unknown"));
						continue;
					}
					if (!ClaimShopExitBarrierKey(baseKey + "|P" + bot.NetId))
					{
						continue;
					}
					bool pumped = false;
					try
					{
						MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.ExitingMerchantRoomMessage message = new MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.ExitingMerchantRoomMessage();
						message.Location = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
						// NEVER EnqueueLocationSettledBotMessage here: during BeforeExit IsChangingRooms is
						// already true, so a location-settled deferral would never flush before the await.
						pumped = HybridVirtualPeerPump.EnqueueBotMessageToHost(null, bot.NetId, message, "shop-exit");
					}
					catch (Exception exPump)
					{
						BattleTraceRecorder.SafePrintErr(string.Format("[AiTeammate][Shop] shop-exit-pump-failed owner=P{0}: {1}", bot.NetId, exPump.Message));
					}
					// Host-side insurance either way: the remote clients learn via the broadcast above,
					// and the local host must never be the one that keeps waiting if the pump drops it.
					MarkMerchantPlayerLeaving(synchronizer, bot.NetId);
					GD.Print(string.Format("[AiTeammate][Shop] shop-exit-marked owner=P{0} channel={1} reason={2}", bot.NetId, pumped ? "hybrid-pump" : "hybrid-local", reason ?? "unknown"));
				}
				if (hybrid)
				{
					HybridVirtualPeerPump.FlushHighPriorityBarrierMessagesNow(16, "shop-exit-barrier");
				}
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] MarkAllManagedBotsLeaving exception: " + ex);
			}
		}

		/// <summary>
		/// M2.12: per-(run, room, bot) idempotency for the shop-exit barrier. Public so offline
		/// harnesses can prove that a 4-player squad marks all P2/P3/P4 exactly once per visit.
		/// </summary>
		public static bool ClaimShopExitBarrierKey(string key)
		{
			lock (ShopExitBarrierSync)
			{
				string generation = CurrentRunGeneration();
				if (!string.Equals(ShopExitBarrierRunGen, generation, StringComparison.Ordinal))
				{
					ShopExitBarrierRunGen = generation;
					ShopExitMarkedKeys.Clear();
				}
				if (ShopExitMarkedKeys.Contains(key))
				{
					return false;
				}
				ShopExitMarkedKeys.Add(key);
				return true;
			}
		}

		// =====================================================================================
		// M2.13 D1 / D5 - rest-site + event exit barriers (all房型 black-screen收口).
		//
		// sts2.dll v0.115.0 IL (verified with scratch/probe_m213_il.cs):
		//   RestSiteRoom.<Exit>d__8.MoveNext
		//     RunManager.RestSiteSynchronizer.BeforeLocalRestSiteExited()
		//     NRestSiteRoom.BeforeExitingRoom()
		//     await RestSiteSynchronizer.AfterAllRestSitesCompleted()   <-- waits EVERY player TCS
		//     (PlayerRestSite.completionTaskSource is a System.Threading.Tasks.TaskCompletionSource;
		//      completeness must be read as completionTaskSource.Task.IsCompleted)
		//   EventRoom.<Exit>d__19.MoveNext
		//     await RunManager.EventSynchronizer.AwaitPendingOptionTasks()   <-- FIRST await
		//     <AwaitPendingOptionTasks>d__46: await Task.WhenAll(_pendingOptionTasks);
		//                                    _pendingOptionTasks.Clear();   (nothing else)
		// A single bot whose option task never resolves therefore locks the whole room transition.
		// =====================================================================================

		private static readonly object RestExitBarrierSync = new object();
		private static readonly HashSet<string> RestExitMarkedKeys = new HashSet<string>();
		private static string RestExitBarrierRunGen = null;
		private static FieldInfo _cachedRestSitesField = null;
		private static FieldInfo _cachedRestPlayerCollField = null;
		private static FieldInfo _cachedCompletionSourceField = null;
		private static FieldInfo _cachedPendingEventTasksField = null;

		/// <summary>M2.13 D5: hard cap before the event-room exit fuse force-clears pending tasks.</summary>
		public const int EventExitFuseMilliseconds = 8000;

		/// <summary>M2.13 D5: post-force-resolve grace so the just-resolved choices can settle.</summary>
		public const int EventForceResolveGraceMilliseconds = 250;

		/// <summary>
		/// M2.13 D1: completes every managed bot's rest-site TCS before RestSiteRoom.Exit runs
		/// BeforeLocalRestSiteExited / AfterAllRestSitesCompleted. Loopback rooms are released
		/// through the loopback host (a real RestSiteSkippedMessage, exactly like a human "skip"),
		/// hybrid rooms keep M2.1's RestSiteBeforeLocalExitedPostfix (already every virtual bot).
		/// Strictly synchronous; never throws into the room transition.
		/// </summary>
		public static void EnsureAllManagedBotsRestSiteCompletedOnExit(string reason)
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return;
				}
				bool loopback = LocalDuoHost.IsLocalDuoHostActive;
				bool hybrid = HybridRoomRoster.HasHybridRealMultiplayerBots();
				if (!loopback && !hybrid)
				{
					return;
				}
				IRunState runState = GetRunState();
				if (runState == null)
				{
					return;
				}
				List<Player> bots = LocalSquadManager5_209.GetManagedBotPlayers(runState);
				if (bots.Count == 0)
				{
					return;
				}
				// Converge any residual player choice FIRST so the protocol finishes normally.
				ResolveAllPendingManagedBotChoices("RestSiteRoom.Exit");
				object synchronizer = FindRestSiteSynchronizer();
				if (synchronizer == null)
				{
					return;
				}
				string generation = CurrentRunGeneration();
				string roomId = GetRestRoomIdForBarrier(runState);
				for (int i = 0; i < bots.Count; i++)
				{
					Player bot = bots[i];
					if (bot == null || bot.NetId == 0UL)
					{
						continue;
					}
					if (!IsManagedBotRestSiteIncomplete(synchronizer, bot))
					{
						continue;
					}
					if (!loopback)
					{
						// Hybrid: the M2.1 postfix on BeforeLocalRestSiteExited already replies
						// RestSiteSkippedMessage for EVERY registered virtual bot -> observe only.
						BattleTraceRecorder.SafePrint(string.Format(
							"[AiTeammate][Rest] rest-exit-barrier-pending owner=P{0} channel=hybrid reason={1}",
							bot.NetId, reason ?? "unknown"));
						continue;
					}
					if (!ClaimRestExitBarrierKey(generation + "|" + roomId + "|bot=" + bot.NetId))
					{
						continue;
					}
					bool enqueued = TrySendLoopbackRestSiteSkipped(bot);
					BattleTraceRecorder.SafePrint(string.Format(
						"[AiTeammate][Rest] rest-exit-barrier-skip owner=P{0} channel=loopback enqueued={1} reason={2}",
						bot.NetId, enqueued, reason ?? "unknown"));
				}
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] rest-exit-barrier-failed exception=" + ex);
			}
		}

		/// <summary>M2.13 D5: converge every managed bot event/card choice before EventRoom.Exit.</summary>
		public static void EnsureAllManagedBotsEventChoicesResolvedOnExit(string reason)
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return;
				}
				if (!LocalDuoHost.IsLocalDuoHostActive && !HybridRoomRoster.HasHybridRealMultiplayerBots())
				{
					return;
				}
				IRunState runState = GetRunState();
				if (runState == null)
				{
					return;
				}
				if (LocalSquadManager5_209.GetManagedBotPlayers(runState).Count == 0)
				{
					return;
				}
				ResolveAllPendingManagedBotChoices("EventRoom.Exit");
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Event] event-exit-resolve-failed exception=" + ex);
			}
		}

		/// <summary>M2.13 / v1.2.7: stable per-visit id for the rest-exit dedupe key (runGen|roomId|bot).</summary>
		public static string GetRestRoomIdForBarrier(IRunState runState)
		{
			try
			{
				AbstractRoom room = (runState != null) ? runState.CurrentRoom : null;
				RestSiteRoom restRoom = room as RestSiteRoom;
				if (restRoom == null)
				{
					if (runState != null)
					{
						return FormatFallbackRestBarrierRoomId(runState.TotalFloor, runState.CurrentRoomCount, runState.RunLocation.ToString());
					}
					return "no-rest-room";
				}
				return ResolveRestVisitId(runState, restRoom);
			}
			catch
			{
				return "unknown-room";
			}
		}

		/// <summary>
		/// M2.13: per-(run, room, bot) idempotency for the rest-exit barrier. Public so the offline
		/// harness can prove a 4-player squad releases P2/P3/P4 exactly once per visit.
		/// </summary>
		public static bool ClaimRestExitBarrierKey(string key)
		{
			lock (RestExitBarrierSync)
			{
				string generation = CurrentRunGeneration();
				if (!string.Equals(RestExitBarrierRunGen, generation, StringComparison.Ordinal))
				{
					RestExitBarrierRunGen = generation;
					RestExitMarkedKeys.Clear();
				}
				if (RestExitMarkedKeys.Contains(key))
				{
					return false;
				}
				RestExitMarkedKeys.Add(key);
				return true;
			}
		}

		/// <summary>
		/// M2.13 D1: `completionTaskSource.Task.IsCompleted` for one PlayerRestSite. Accepts the raw
		/// TaskCompletionSource box so the decision is unit-testable without a live run. Unknown /
		/// unreadable sources fail CLOSED (treated as incomplete = must be released).
		/// </summary>
		public static bool IsRestSiteCompletionSourceIncomplete(object completionTaskSource)
		{
			if (completionTaskSource == null)
			{
				return true;
			}
			try
			{
				PropertyInfo taskProp = completionTaskSource.GetType().GetProperty(
					"Task", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (taskProp == null)
				{
					return true;
				}
				Task task = taskProp.GetValue(completionTaskSource, null) as Task;
				if (task == null)
				{
					return true;
				}
				return !task.IsCompleted;
			}
			catch
			{
				return true;
			}
		}

		/// <summary>M2.13 D1: does this managed bot still owe the rest site a completion?</summary>
		public static bool IsManagedBotRestSiteIncomplete(object synchronizer, Player bot)
		{
			try
			{
				if (synchronizer == null || bot == null)
				{
					return false;
				}
				object playerRestSite = FindPlayerRestSiteForBot(synchronizer, bot);
				if (playerRestSite == null)
				{
					return false;
				}
				return IsRestSiteCompletionSourceIncomplete(ReadPlayerRestSiteCompletionSource(playerRestSite));
			}
			catch
			{
				return false;
			}
		}

		private static object FindPlayerRestSiteForBot(object synchronizer, Player bot)
		{
			try
			{
				Type synchronizerType = synchronizer.GetType();
				if (_cachedRestSitesField == null)
				{
					_cachedRestSitesField = AccessTools.Field(synchronizerType, "_restSites");
				}
				if (_cachedRestPlayerCollField == null)
				{
					_cachedRestPlayerCollField = AccessTools.Field(synchronizerType, "_playerCollection");
				}
				if (_cachedRestSitesField == null || _cachedRestPlayerCollField == null)
				{
					return null;
				}
				IList restSites = _cachedRestSitesField.GetValue(synchronizer) as IList;
				IPlayerCollection coll = _cachedRestPlayerCollField.GetValue(synchronizer) as IPlayerCollection;
				if (restSites == null || coll == null)
				{
					return null;
				}
				int slot = coll.GetPlayerSlotIndex(bot);
				if (slot < 0 || slot >= restSites.Count)
				{
					return null;
				}
				return restSites[slot];
			}
			catch
			{
				return null;
			}
		}

		private static object ReadPlayerRestSiteCompletionSource(object playerRestSite)
		{
			try
			{
				if (playerRestSite == null)
				{
					return null;
				}
				if (_cachedCompletionSourceField == null)
				{
					_cachedCompletionSourceField = AccessTools.Field(playerRestSite.GetType(), "completionTaskSource");
				}
				return (_cachedCompletionSourceField != null) ? _cachedCompletionSourceField.GetValue(playerRestSite) : null;
			}
			catch
			{
				return null;
			}
		}

		/// <summary>M2.13 D1: loopback release through the loopback host (flushed synchronously).</summary>
		private static bool TrySendLoopbackRestSiteSkipped(Player bot)
		{
			try
			{
				if (bot == null)
				{
					return false;
				}
				RunLocation location = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
				MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.RestSiteSkippedMessage skip =
					new MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.RestSiteSkippedMessage();
				skip.Location = location;
				return LocalDuoHost.EnqueueAndFlushLoopbackBotMessage(bot.NetId, skip);
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] rest-exit-barrier-skip-failed owner=P"
					+ (bot != null ? bot.NetId : 0UL) + " ex=" + ex);
				return false;
			}
		}

		/// <summary>
		/// M2.13 D5: the `_pendingOptionTasks` list of the event synchronizer (object-typed so an
		/// offline harness can drive the fuse with a stand-in that owns the same field name).
		/// </summary>
		public static IList ReadPendingEventOptionTasks(object synchronizer)
		{
			try
			{
				if (synchronizer == null)
				{
					return null;
				}
				if (_cachedPendingEventTasksField == null || _cachedPendingEventTasksField.DeclaringType != synchronizer.GetType())
				{
					_cachedPendingEventTasksField = AccessTools.Field(synchronizer.GetType(), "_pendingOptionTasks");
				}
				if (_cachedPendingEventTasksField == null)
				{
					return null;
				}
				return _cachedPendingEventTasksField.GetValue(synchronizer) as IList;
			}
			catch
			{
				return null;
			}
		}

		/// <summary>M2.13 D5: how many of these tasks are still running?</summary>
		public static int CountIncompleteTasks(IList tasks)
		{
			int count = 0;
			if (tasks == null)
			{
				return 0;
			}
			for (int i = 0; i < tasks.Count; i++)
			{
				Task task = tasks[i] as Task;
				if (task != null && !task.IsCompleted)
				{
					count++;
				}
			}
			return count;
		}

		private static void ClearPendingEventOptionTasks(object synchronizer)
		{
			try
			{
				IList pending = ReadPendingEventOptionTasks(synchronizer);
				if (pending != null)
				{
					pending.Clear();
				}
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Event] event-pending-clear-failed exception=" + ex);
			}
		}

		/// <summary>
		/// M2.13 D5 fuse. Faithful to &lt;AwaitPendingOptionTasks&gt;d__46: await the snapshot, then
		/// clear the real list. A hung bot option task can never lock EventRoom.Exit forever:
		/// after `timeoutMs` every managed bot choice is force-resolved and the list is cleared.
		/// </summary>
		public static async Task AwaitPendingEventTasksWithFuseAsync(object synchronizer, IList pendingTasks, int timeoutMs)
		{
			List<Task> snapshot = new List<Task>();
			try
			{
				if (pendingTasks != null)
				{
					for (int i = 0; i < pendingTasks.Count; i++)
					{
						Task task = pendingTasks[i] as Task;
						if (task != null)
						{
							snapshot.Add(task);
						}
					}
				}
			}
			catch (Exception exSnapshot)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Event] event-pending-snapshot-failed exception=" + exSnapshot);
			}

			try
			{
				if (snapshot.Count > 0)
				{
					int waitMs = timeoutMs > 0 ? timeoutMs : EventExitFuseMilliseconds;
					Task all = Task.WhenAll(snapshot);
					Task delay = Task.Delay(waitMs);
					Task finished = await Task.WhenAny(all, delay);
					if (!object.ReferenceEquals(finished, all))
					{
						int remaining = CountIncompleteTasks(snapshot);
						ResolveAllPendingManagedBotChoices("event-exit-fuse-timeout");
						BattleTraceRecorder.SafePrint(string.Format(
							"[AiTeammate][Event] event-pending-task-force-cleared count={0}", remaining));
						await Task.WhenAny(all, Task.Delay(EventForceResolveGraceMilliseconds));
						ObserveEventTaskFaults(all);
					}
					else
					{
						ObserveEventTaskFaults(all);
					}
				}
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Event] event-pending-fuse-failed exception=" + ex);
			}
			finally
			{
				ClearPendingEventOptionTasks(synchronizer);
			}
		}

		private static void ObserveEventTaskFaults(Task all)
		{
			try
			{
				if (all == null)
				{
					return;
				}
				all.ContinueWith(delegate(Task completed)
				{
					try
					{
						if (completed == null || completed.Exception == null)
						{
							return;
						}
						BattleTraceRecorder.SafePrintErr("[AiTeammate][Event] event-pending-task-faulted: "
							+ completed.Exception.GetBaseException().Message);
					}
					catch
					{
					}
				}, TaskContinuationOptions.OnlyOnFaulted);
			}
			catch
			{
			}
		}

		private static void MarkMerchantPlayerLeaving(MerchantSynchronizer synchronizer, ulong netId)
		{
			if (synchronizer == null || netId == 0UL)
			{
				return;
			}
			try
			{
				if (!_merchantMarkPlayerLeavingResolved)
				{
					_merchantMarkPlayerLeavingMethod = AccessTools.Method(typeof(MerchantSynchronizer), "MarkPlayerLeaving", new Type[1] { typeof(ulong) });
					_merchantMarkPlayerLeavingResolved = true;
				}
				if (_merchantMarkPlayerLeavingMethod == null)
				{
					return;
				}
				_merchantMarkPlayerLeavingMethod.Invoke(synchronizer, new object[1] { netId });
			}
			catch (Exception ex)
			{
				GD.PrintErr(string.Format("[AiTeammate][Shop] merchant-mark-leaving-failed owner=P{0}: {1}", netId, ex.Message));
			}
		}

		/// <summary>
		/// M2.12: converge every residual shop/choice state before the room really exits.
		/// </summary>
		public static void ForceStopResidualShopPendingChoices(string reason)
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return;
				}
				if (IsCurrentRoomMerchant())
				{
					HybridMultiplayerHostBridge.ReleaseResidualShopRewardsForBots(reason ?? "shop-exit");
				}
				if (!IsShopVisitGateActive())
				{
					return;
				}
				GD.Print("[AiTeammate][Shop] shop-exit-residual-stop begin reason=" + (reason ?? "unknown"));
				ResolveAllPendingManagedBotChoices("shop-exit-stop:" + (reason ?? "unknown"));
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] ForceStopResidualShopPendingChoices exception: " + ex.Message);
			}
		}

		public static void BeginRewardSelectionFromButton(object button, Task task)
		{
			try
			{
				object obj = ((button != null) ? GetMember(button, "Reward") : null);
				if (obj != null && task != null && !RewardBackendFlow.Owns(obj as Reward))
				{
					ObserveRewardSelectionTask(obj as Reward, task);
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] reward-selection-observer-failed exception=" + ex);
			}
		}

		public static Task<bool> WaitForRewardSelection(object reward)
		{
			lock (RewardGateSync)
			{
				if (reward == null)
				{
					return Task.FromResult(false);
				}
				if (ConfirmedRewardObjects.ContainsKey(reward))
				{
					return Task.FromResult(true);
				}
				TaskCompletionSource<bool> value;
				if (!RewardSelectionWaiters.TryGetValue(reward, out value))
				{
					value = new TaskCompletionSource<bool>();
					RewardSelectionWaiters[reward] = value;
				}
				return value.Task;
			}
		}

		public static object FindRestSiteSynchronizer()
		{
			try
			{
				RunManager instance = RunManager.Instance;
				if (instance == null)
				{
					return null;
				}
				Type type = AccessTools.TypeByName("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer");
				if (type == null)
				{
					return null;
				}
				PropertyInfo[] properties = instance.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				foreach (PropertyInfo propertyInfo in properties)
				{
					if (type.IsAssignableFrom(propertyInfo.PropertyType))
					{
						try
						{
							return propertyInfo.GetValue(instance, null);
						}
						catch
						{
						}
					}
				}
				FieldInfo[] fields = instance.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				foreach (FieldInfo fieldInfo in fields)
				{
					if (type.IsAssignableFrom(fieldInfo.FieldType))
					{
						try
						{
							return fieldInfo.GetValue(instance);
						}
						catch
						{
						}
					}
				}
			}
			catch
			{
			}
			return null;
		}

		public static bool HasPendingP2Choice(Player p2)
		{
			try
			{
				if (p2 == null)
				{
					return false;
				}
				if (TurnCoordinator.P2PendingChoiceCount > 0)
				{
					return true;
				}
				object obj = FindRestSiteSynchronizer();
				if (obj != null)
				{
					MethodInfo methodInfo = AccessTools.Method(obj.GetType(), "GetOptionsForPlayer", new Type[1] { typeof(Player) });
					ICollection collection = ((methodInfo != null) ? (methodInfo.Invoke(obj, new object[1] { p2 }) as ICollection) : null);
					if (collection != null && collection.Count > 0)
					{
						return true;
					}
				}
			}
			catch
			{
			}
			return false;
		}

		/// <summary>
		/// M2.12 name: the resolver already iterates EVERY managed bot (P2/P3/P4) via
		/// LocalSquadManager5_209.GetManagedBotPlayers, it was only ever *named* P2.
		/// </summary>
		public static bool ResolveAllPendingManagedBotChoices(string reason)
		{
			return ResolveAllPendingP2Choices(reason);
		}

		public static bool ResolveAllPendingP2Choices(string reason)
		{
			bool flag = false;
			try
			{
				List<Player> managedBotPlayers = LocalSquadManager5_209.GetManagedBotPlayers(GetRunState());
				if (managedBotPlayers.Count == 0)
				{
					Player player = GetPlayer2();
					if (player != null)
					{
						managedBotPlayers.Add(player);
					}
				}
				if (RunManager.Instance != null && RunManager.Instance.EventSynchronizer != null)
				{
					flag = ResolveAllBotsPendingEvent(RunManager.Instance.EventSynchronizer) || flag;
				}
				flag = ResolvePendingP2RestSiteOnSettle(reason) || flag;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] ResolveAllPendingP2Choices exception: " + ex);
			}
			return flag || TurnCoordinator.P2PendingChoiceCount == 0;
		}

		public static bool ResolvePendingP2RestSiteOnSettle(string reason)
		{
			try
			{
				if (!AutoRestSiteEnabled || ObserverMode.IsObserverOnlyActive())
				{
					return false;
				}
				object obj = FindRestSiteSynchronizer();
				if (obj == null)
				{
					return false;
				}
				List<Player> managedBotPlayers = LocalSquadManager5_209.GetManagedBotPlayers(GetRunState());
				if (managedBotPlayers.Count == 0)
				{
					Player player = GetPlayer2();
					if (player != null)
					{
						managedBotPlayers.Add(player);
					}
				}
				bool result = false;
				for (int i = 0; i < managedBotPlayers.Count; i++)
				{
					Player player2 = managedBotPlayers[i];
					if (player2 != null && (player2.Creature == null || !player2.Creature.IsDead) && ResolveP2RestSite(obj, player2))
					{
						result = true;
						GD.Print("[AiTeammate][Flow] rest-settle-probe resolved bot=P" + player2.NetId + " reason=" + (reason ?? "unknown"));
					}
				}
				return result;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] rest-settle-probe exception: " + ex);
				return false;
			}
		}

		public static void ResetSpireStrategistProbeCacheForTest()
		{
			_spireStrategistNotFoundCached = false;
			SpireStrategistProbeCount = 0;
			SpireStrategistAssembly = null;
			SpireStrategistAvailable = false;
		}

		public static Assembly FindLiveSpireStrategistAssembly()
		{
			SpireStrategistAvailable = false;
			SpireStrategistAssembly = null;
			return null;
		}

		public static bool HasCardTag(string cardId, string tag)
		{
			if (string.IsNullOrEmpty(cardId) || string.IsNullOrEmpty(tag))
			{
				return false;
			}
			List<string> value;
			if (CardTags.TryGetValue(cardId, out value) && value.Contains(tag))
			{
				return true;
			}
			if (cardId.StartsWith("CARD.") && CardTags.TryGetValue(cardId.Substring(5), out value) && value.Contains(tag))
			{
				return true;
			}
			if (!cardId.StartsWith("CARD.") && CardTags.TryGetValue("CARD." + cardId, out value) && value.Contains(tag))
			{
				return true;
			}
			return false;
		}

		public static List<string> GetCardTags(string cardId)
		{
			if (string.IsNullOrEmpty(cardId))
			{
				return new List<string>();
			}
			List<string> value;
			if (CardTags.TryGetValue(cardId, out value))
			{
				return value;
			}
			if (cardId.StartsWith("CARD.") && CardTags.TryGetValue(cardId.Substring(5), out value))
			{
				return value;
			}
			if (!cardId.StartsWith("CARD.") && CardTags.TryGetValue("CARD." + cardId, out value))
			{
				return value;
			}
			return new List<string>();
		}

		public static void LoadCardScores()
		{
			try
			{
				string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
				string dllDir = "";
				try { dllDir = Path.GetDirectoryName(typeof(FlowCoordinator).Assembly.Location) ?? ""; }
				catch { dllDir = ""; }
				string[] array = new string[5]
				{
					string.IsNullOrEmpty(dllDir) ? "" : Path.Combine(dllDir, "card_scores.json"),
					Path.Combine(baseDirectory ?? "", "mods", "AiTeammate", "card_scores.json"),
					Path.Combine(Directory.GetCurrentDirectory(), "mods", "AiTeammate", "card_scores.json"),
					Path.Combine("mods", "AiTeammate", "card_scores.json"),
					Path.Combine("scratch", "card_scores.json")
				};
				string text = null;
				for (int i = 0; i < array.Length; i++)
				{
					if (!string.IsNullOrEmpty(array[i]) && File.Exists(array[i]))
					{
						text = array[i];
						break;
					}
				}
				if (text == null)
				{
					return;
				}
				string text2 = File.ReadAllText(text);
				int startIndex = 0;
				while ((startIndex = text2.IndexOf("\"id\":", startIndex)) >= 0)
				{
					int num = text2.IndexOf('"', startIndex + 5);
					if (num < 0)
					{
						break;
					}
					int num2 = text2.IndexOf('"', num + 1);
					if (num2 < 0)
					{
						break;
					}
					string key = text2.Substring(num + 1, num2 - num - 1);
					int num3 = text2.IndexOf("\"score\":", num2);
					if (num3 < 0 || num3 - num2 > 500)
					{
						startIndex = num2;
						continue;
					}
					int j;
					for (j = num3 + 8; j < text2.Length && (text2[j] == ' ' || text2[j] == '\t'); j++)
					{
					}
					int k;
					for (k = j; k < text2.Length && (char.IsDigit(text2[k]) || text2[k] == '.' || text2[k] == '-'); k++)
					{
					}
					string s = text2.Substring(j, k - j);
					double result;
					if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out result))
					{
						CardScores[key] = result;
					}
					int num4 = text2.IndexOf("\"tags\":", num2);
					if (num4 >= 0 && num4 < num2 + 500)
					{
						int num5 = text2.IndexOf('[', num4);
						int num6 = text2.IndexOf(']', num5);
						if (num5 >= 0 && num6 > num5)
						{
							string text3 = text2.Substring(num5 + 1, num6 - num5 - 1);
							string[] array2 = text3.Split(new char[5] { ',', ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);
							List<string> list = new List<string>();
							for (int l = 0; l < array2.Length; l++)
							{
								string text4 = array2[l].Trim().Trim('"', '\'');
								if (!string.IsNullOrEmpty(text4))
								{
									list.Add(text4);
								}
							}
							CardTags[key] = list;
						}
					}
					startIndex = k;
				}
				GD.Print(string.Format("[AiTeammate][Flow] Loaded {0} card scores from {1}", CardScores.Count, text));
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] LoadCardScores exception: " + ex.Message);
			}
		}

		public static double GetCardPriorRaw(string cardId, double defaultPrior)
		{
			if (string.IsNullOrEmpty(cardId))
			{
				return defaultPrior;
			}
			double value = defaultPrior;
			if (CardScores.TryGetValue(cardId, out value))
			{
				return value;
			}
			if (cardId.StartsWith("CARD.") && CardScores.TryGetValue(cardId.Substring(5), out value))
			{
				return value;
			}
			if (!cardId.StartsWith("CARD.") && CardScores.TryGetValue("CARD." + cardId, out value))
			{
				return value;
			}
			return defaultPrior;
		}

		public static double GetCardScore(string cardId)
		{
			if (string.IsNullOrEmpty(cardId))
			{
				return 50.0;
			}
			double cardPriorRaw = GetCardPriorRaw(cardId, 60.0);
			return cardPriorRaw + LearnedValueStore.GetCardBonus(cardId);
		}

		/// <summary>
		/// Directive #5.236 Task 2: Dynamic card value fusing card_scores.json baseline
		/// with RL EMA (LearnedValueStore.GetCardBonus) + DeepSets / Cross-Attn deck synergy.
		/// </summary>
		public static double GetDynamicCardValue(CardModel card, Player actor)
		{
			if (card == null || card.Id == null)
			{
				return 50.0;
			}
			string text = card.Id.ToString();
			double baseline = GetCardScore(text);
			if (actor == null)
			{
				return baseline;
			}
			try
			{
				MegaCrit.Sts2.Core.Runs.RunState runState = GetRunState() as MegaCrit.Sts2.Core.Runs.RunState;
				double draft = DeckSynergyEvaluator.ScoreCardDraft(card, actor, runState);
				if (!DeckDeepSetsEvaluator5_195.IsLegacyDraftMode())
				{
					return baseline * 0.30 + draft * 0.70;
				}
				double dsDelta = DeckDeepSetsEvaluator5_195.ScoreMarginalResidual(card, actor, runState);
				return baseline * 0.30 + (draft + dsDelta * 0.5) * 0.70;
			}
			catch
			{
				return baseline;
			}
		}

		/// <summary>
		/// Directive #5.236 Task 2: Dynamic removal/transform priority score (higher = stronger candidate to remove).
		/// Prioritizes Curses/Statuses and redundant basic STRIKE_*/DEFEND_* paired with MacroDeepSets5_198.
		/// </summary>
		public static double GetDynamicRemovalScore(CardModel card, Player actor, IEnumerable<CardModel> pool = null)
		{
			if (card == null)
			{
				return double.MinValue;
			}
			string idStr = (card.Id != null) ? card.Id.ToString() : "";
			IEnumerable<CardModel> deckPool = pool ?? ((actor != null && actor.Deck != null) ? (IEnumerable<CardModel>)actor.Deck.Cards : null);
			string className = DeckDietPolicy5_192.ClassNameOf(actor);
			double urgency = DeckDietPolicy5_192.RemovalUrgency(card, deckPool, className);
			bool isBasic = DeckDietPolicy5_192.IsBasicStrike(idStr) || DeckDietPolicy5_192.IsBasicDefend(idStr);
			double dsRem = 0.0;
			try
			{
				if (actor != null)
				{
					dsRem = MacroDeepSets5_198.ScoreRemovalMarginalResidual(card, actor, GetRunState() as MegaCrit.Sts2.Core.Runs.RunState);
				}
			}
			catch
			{
			}
			double keepVal = GetDynamicCardValue(card, actor);
			double basicPriority = (urgency > 0.0) ? (220.0 + urgency * 0.25) : (isBasic ? 110.0 : 0.0);
			return basicPriority + dsRem * 1.5 - keepVal;
		}

		public static IRunState GetRunState()
		{
			try
			{
				RunManager instance = RunManager.Instance;
				if (instance != null)
				{
					return instance.DebugOnlyGetState();
				}
			}
			catch
			{
			}
			return null;
		}

		public static Player GetPlayer1()
		{
			if (TestPlayer1Override != null)
			{
				return TestPlayer1Override;
			}
			try
			{
				IRunState runState = GetRunState();
				if (runState != null && runState.Players != null && runState.Players.Count > 0)
				{
					return runState.Players[0];
				}
			}
			catch
			{
			}
			return null;
		}

		public static Player GetPlayer2()
		{
			try
			{
				IRunState runState = GetRunState();
				if (runState != null && runState.Players != null && runState.Players.Count > 1)
				{
					// M2 Hybrid Room safety: NEVER mistake a remote human in Players[1] for a managed AI bot.
					if (HybridRoomRoster.HasHybridRealMultiplayerBots())
					{
						for (int i = 0; i < runState.Players.Count; i++)
						{
							Player cand = runState.Players[i];
							if (cand != null && HybridRoomRoster.IsHybridRealMultiplayerBot(cand.NetId))
							{
								return cand;
							}
						}
						return null;
					}
					return runState.Players[1];
				}
			}
			catch
			{
			}
			return null;
		}

		public static bool IsPlayer2Owner(ulong netId)
		{
			if (ObserverMode.IsObserverOnlyActive())
			{
				return false;
			}
			if (HybridRoomRoster.HasAnyManagedAiBot())
			{
				return HybridRoomRoster.IsHostManagedBot(netId);
			}
			Player player = GetPlayer2();
			if (player != null && player.NetId == netId)
			{
				return true;
			}
			return false;
		}

		public static double CalculateCardDefaultScore(Player player, CardModel card)
		{
			if (card == null)
			{
				return -999.0;
			}
			double num = 0.0;
			string text = card.Rarity.ToString().ToLowerInvariant();
			if (text.Contains("rare"))
			{
				num += 65.0;
			}
			else if (text.Contains("uncommon"))
			{
				num += 45.0;
			}
			else if (text.Contains("common"))
			{
				num += 25.0;
			}
			else if (text.Contains("basic"))
			{
				num += 10.0;
			}
			else
			{
				if (text.Contains("curse") || text.Contains("status"))
				{
					return -50.0;
				}
				num += 20.0;
			}
			string text2 = card.Type.ToString().ToLowerInvariant();
			if (text2.Contains("power"))
			{
				num += 15.0;
			}
			else if (text2.Contains("attack"))
			{
				int num2 = 0;
				if (player != null && player.Deck != null && player.Deck.Cards != null)
				{
					foreach (CardModel card2 in player.Deck.Cards)
					{
						if (card2.Type.ToString().ToLowerInvariant().Contains("attack"))
						{
							num2++;
						}
					}
				}
				IRunState runState = GetRunState();
				num = ((runState != null && runState.CurrentActIndex != 0 && num2 >= 6) ? (num + 5.0) : (num + 10.0));
			}
			else if (text2.Contains("skill"))
			{
				num += 5.0;
			}
			int num3 = ((card.EnergyCost == null) ? 1 : card.EnergyCost.Canonical);
			if (num3 <= 1)
			{
				num += 5.0;
			}
			else if (num3 >= 3)
			{
				num -= 5.0;
			}
			if (player != null && player.Deck != null && player.Deck.Cards != null)
			{
				int count = player.Deck.Cards.Count;
				if (count >= 25)
				{
					num -= 10.0;
				}
				int num4 = 0;
				string text3 = card.Id.ToString();
				foreach (CardModel card3 in player.Deck.Cards)
				{
					if (card3.Id.ToString() == text3)
					{
						num4++;
					}
				}
				if (num4 >= 2)
				{
					num -= 15.0;
				}
			}
			return num;
		}

		public static RelicModel EvaluateRelicSelection(Player p2, IReadOnlyList<RelicModel> relics, out string pickId, out string source)
		{
			int chosenIndex;
			string coreError;
			string scoresStr;
			return EvaluateRelicSelection(p2, relics, out pickId, out source, out chosenIndex, out coreError, out scoresStr);
		}

		public static RelicModel EvaluateRelicSelection(Player p2, IReadOnlyList<RelicModel> relics, out string pickId, out string source, out int chosenIndex, out string coreError, out string scoresStr)
		{
			return EvaluateRelicSelection(p2, relics, null, out pickId, out source, out chosenIndex, out coreError, out scoresStr);
		}

		public static RelicModel EvaluateRelicSelection(Player p2, IReadOnlyList<RelicModel> relics, ICollection<int> takenIndices, out string pickId, out string source, out int chosenIndex, out string coreError, out string scoresStr)
		{
			pickId = "none";
			source = "fallback";
			chosenIndex = 0;
			coreError = null;
			scoresStr = "none";
			if (relics == null || relics.Count == 0)
			{
				return null;
			}
			DateTime utcNow = DateTime.UtcNow;
			RelicModel relicModel = null;
			if (AlphaDefectMacroEngine.IsActiveForPlayer(p2))
			{
				try
				{
					RunState adRsRel = GetRunState() as RunState;
					MacroDecisionResult adRel = AlphaDefectMacroEngine.EvaluateRelicChoice(p2, adRsRel, relics, takenIndices, false);
					if (adRel.Success && adRel.ChosenIndex >= 0 && adRel.ChosenIndex < relics.Count && relics[adRel.ChosenIndex] != null)
					{
						relicModel = relics[adRel.ChosenIndex];
						chosenIndex = adRel.ChosenIndex;
						pickId = relicModel.Id != null ? relicModel.Id.ToString() : "unknown";
						source = "alphadefect_onnx";
						List<string> scoreParts = new List<string>();
						List<string> traceCands = new List<string>();
						for (int ri = 0; ri < relics.Count; ri++)
						{
							if (relics[ri] != null && relics[ri].Id != null)
							{
								traceCands.Add("relic:" + relics[ri].Id.Entry);
								double lg = (adRel.AllLogits != null && ri < adRel.AllLogits.Length) ? adRel.AllLogits[ri] : 0.0;
								scoreParts.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1:F3}", relics[ri].Id.Entry, lg));
							}
						}
						if (scoreParts.Count > 0) scoresStr = string.Join(",", scoreParts.ToArray());
						Player p1Check = GetPlayer1();
						if (p2 != null && (p1Check == null || !object.ReferenceEquals(p2, p1Check)))
						{
							string textEntry = relicModel.Id != null ? relicModel.Id.Entry : pickId;
							string adAttr = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adRel, p2);
							MacroTraceRecorder.RecordDecision("P" + p2.NetId, "relic_choice", traceCands, "relic:" + textEntry, "alphadefect_onnx", adAttr);
							BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][AlphaDefect] relic-choice owner=P{0} pick={1} logit={2:F4} val={3:F4} oov={4}", p2.NetId, textEntry, adRel.ChosenLogit, adRel.StateValue, adRel.FrameOovCount));
						}
						return relicModel;
					}
				}
				catch (Exception exAdRel)
				{
					string msg = "[AiTeammate][AlphaDefect] relic evaluate fallback: " + exAdRel.GetType().Name + ": " + exAdRel.Message;
					HeadlessClimbRuntime.Log(msg);
					GD.PrintErr(msg);
				}
			}
			try
			{
				Assembly assembly = FindLiveSpireStrategistAssembly();
				if (assembly != null && p2 != null)
				{
					IRunState runState = GetRunState();
					if (runState != null)
					{
						Type type = assembly.GetType("SpireStrategist.Mod.SnapshotReader");
						Type type2 = assembly.GetType("SpireStrategist.Core.RelicValue");
						if (type != null && type2 != null)
						{
							MethodInfo methodInfo = null;
							MethodInfo[] methods = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
							foreach (MethodInfo methodInfo2 in methods)
							{
								if (methodInfo2.Name == "Read" && methodInfo2.GetParameters().Length == 2)
								{
									methodInfo = methodInfo2;
									break;
								}
							}
							MethodInfo methodInfo3 = null;
							methods = type2.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
							foreach (MethodInfo methodInfo2 in methods)
							{
								if (methodInfo2.Name == "Evaluate" && methodInfo2.GetParameters().Length >= 2)
								{
									methodInfo3 = methodInfo2;
									break;
								}
							}
							if (methodInfo != null && methodInfo3 != null)
							{
								object obj = methodInfo.Invoke(null, new object[2] { runState, p2 });
								if (obj != null)
								{
									double[] coreScores = new double[relics.Count];
									List<string> list = new List<string>();
									for (int j = 0; j < relics.Count; j++)
									{
										coreScores[j] = double.MinValue;
										RelicModel relicModel2 = relics[j];
										if (relicModel2 != null)
										{
											string text = relicModel2.Id.ToString();
											object[] parameters = ((methodInfo3.GetParameters().Length != 2) ? new object[3] { text, obj, false } : new object[2] { text, obj });
											object obj2 = methodInfo3.Invoke(null, parameters);
											double num3 = 0.0;
											if (obj2 != null)
											{
												PropertyInfo propertyInfo = AccessTools.Property(obj2.GetType(), "Value");
												num3 = ((propertyInfo != null) ? Convert.ToDouble(propertyInfo.GetValue(obj2, null)) : 0.0);
											}
											coreScores[j] = num3;
											list.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1:F1}", text, num3));
										}
									}
									if (list.Count > 0)
									{
										scoresStr = string.Join(",", list.ToArray());
									}
									int bestIdx = FlowPatches.TreasureVoteRetryPolicy5_237.PickPreferredRelicIndexExcludingTaken(coreScores, takenIndices);
									if (bestIdx >= 0 && bestIdx < relics.Count && relics[bestIdx] != null)
									{
										relicModel = relics[bestIdx];
										chosenIndex = bestIdx;
										pickId = relicModel.Id.ToString();
										source = "core";
										return relicModel;
									}
								}
								else
								{
									coreError = "snapshot-null";
								}
							}
							else
							{
								coreError = "methods-missing";
							}
						}
						else
						{
							coreError = "types-missing";
						}
					}
					else
					{
						coreError = "run-null";
					}
				}
				else
				{
					coreError = "assembly-missing";
				}
			}
			catch (Exception ex)
			{
				coreError = ex.Message;
				GD.PrintErr("[AiTeammate][Flow] SpireStrategist relic evaluate error: " + ex.Message);
			}
			source = "fallback";
			IRunState runState2 = GetRunState();
			double[] staticBases = null, centeredNn = null, rawDs = null, rawCa = null;
			double[] fallbackScores = null;
			int num5 = -1;
			try
			{
				fallbackScores = RelicSemanticRegistry.ScoreRelicScreenCandidates(
					relics, p2, runState2, "treasure", false,
					out staticBases, out centeredNn, out rawDs, out rawCa);
				num5 = FlowPatches.TreasureVoteRetryPolicy5_237.PickPreferredRelicIndexExcludingTaken(fallbackScores, takenIndices);
			}
			catch (Exception fbEx)
			{
				GD.PrintErr("[AiTeammate][Flow] EvaluateRelicSelection fallback error: " + fbEx.Message);
				num5 = FlowPatches.TreasureVoteRetryPolicy5_237.SelectFirstUnclaimedRelicIndex(relics != null ? relics.Count : 0, takenIndices);
				fallbackScores = null;
			}
			double num4 = (fallbackScores != null && num5 >= 0 && num5 < fallbackScores.Length) ? fallbackScores[num5] : 0.0;
			relicModel = (relics != null && num5 >= 0 && num5 < relics.Count) ? relics[num5] : null;
			chosenIndex = ((relicModel != null && num5 >= 0) ? num5 : 0);
			pickId = ((relicModel != null && relicModel.Id != null) ? relicModel.Id.ToString() : ((relics != null && relics.Count > 0 && relics[0] != null && relics[0].Id != null) ? relics[0].Id.ToString() : "fallback-0"));
			try
			{
				if (staticBases != null && centeredNn != null && rawDs != null && rawCa != null && num5 >= 0 && num5 < staticBases.Length)
				{
					RelicSemanticRegistry.SetLastRelicAttribution(
						staticBases[num5], centeredNn[num5], rawDs[num5], rawCa[num5], num4);
				}
				List<string> list2 = new List<string>();
				for (int j = 0; j < relics.Count; j++)
				{
					if (relics[j] != null && relics[j].Id != null)
					{
						list2.Add("relic:" + relics[j].Id.Entry);
					}
				}
				string text2 = ((relicModel != null && relicModel.Id != null) ? relicModel.Id.Entry : pickId);
				int deckSizeRel = (p2 != null && p2.Deck != null && p2.Deck.Cards != null) ? p2.Deck.Cards.Count : 0;
				string attrExtra = MacroTraceRecorder.BuildAttributionFieldsJson(
					RelicSemanticRegistry.LastStaticRelicScore,
					RelicSemanticRegistry.LastNnRelicScore,
					RelicSemanticRegistry.LastDsRelicDelta,
					RelicSemanticRegistry.LastCaRelicDelta,
					deckSizeRel);
				MacroTraceRecorder.RecordDecision("P2", "relic_choice", list2, "relic:" + text2, source, attrExtra);
				BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][Draft] relic-choice pick={0} score={1:F1} nn_centered={2:F2} ds_delta={3:F2} ca_delta={4:F2} source={5}", text2, num4, RelicSemanticRegistry.LastNnRelicScore, RelicSemanticRegistry.LastDsRelicDelta, RelicSemanticRegistry.LastCaRelicDelta, source));
			}
			catch
			{
			}
			return (relicModel != null) ? relicModel : ((relics.Count > 0) ? relics[0] : null);
		}

		public static object CreatePolicyInstance(Type policyType)
		{
			if (policyType == null)
			{
				return null;
			}
			try
			{
				ConstructorInfo[] constructors = policyType.GetConstructors();
				if (constructors.Length > 0)
				{
					ConstructorInfo constructorInfo = constructors[0];
					ParameterInfo[] parameters = constructorInfo.GetParameters();
					object[] array = new object[parameters.Length];
					for (int i = 0; i < parameters.Length; i++)
					{
						Type parameterType = parameters[i].ParameterType;
						if (parameterType == typeof(bool))
						{
							array[i] = false;
							continue;
						}
						if (parameterType.IsValueType || parameterType.GetConstructor(Type.EmptyTypes) != null)
						{
							try
							{
								object obj = Activator.CreateInstance(parameterType);
								MethodInfo method = parameterType.GetMethod("Validate", Type.EmptyTypes);
								if (method != null)
								{
									method.Invoke(obj, null);
								}
								array[i] = obj;
							}
							catch
							{
								goto IL_00f4;
							}
							continue;
						}
						goto IL_00f4;
						IL_00f4:
						array[i] = null;
					}
					return constructorInfo.Invoke(array);
				}
			}
			catch
			{
			}
			return null;
		}

		public static object TryGetStrategistPolicy(Assembly liveAsm = null)
		{
			try
			{
				if (liveAsm == null)
				{
					liveAsm = FindLiveSpireStrategistAssembly();
				}
				if (liveAsm == null)
				{
					return null;
				}
				Type type = liveAsm.GetType("SpireStrategist.Mod.AdvisorService");
				if (type == null)
				{
					return null;
				}
				PropertyInfo propertyInfo = AccessTools.Property(type, "Current");
				object obj = ((propertyInfo != null) ? propertyInfo.GetValue(null, null) : null);
				if (obj == null)
				{
					return null;
				}
				FieldInfo fieldInfo = AccessTools.Field(obj.GetType(), "policy");
				object obj2 = ((fieldInfo != null) ? fieldInfo.GetValue(obj) : null);
				if (obj2 != null)
				{
					return obj2;
				}
			}
			catch
			{
			}
			return null;
		}

		public static void EvaluateCardReward(Player p2, IReadOnlyList<CardCreationResult> options, out string chosenId, out CardModel chosenCard, out string source)
		{
			int chosenIndex;
			string coreError;
			string scoresStr;
			EvaluateCardReward(p2, options, out chosenId, out chosenCard, out source, out chosenIndex, out coreError, out scoresStr);
		}

		public sealed class CardRewardEvalSnapshot
		{
			public string ChosenId;
			public CardModel ChosenCard;
			public string Source;
			public int ChosenIndex;
			public string Error;
			public string Scores;
		}

		private static void ApplyAlphaDefectCardRewardResult(
			Player p2,
			IReadOnlyList<CardCreationResult> options,
			MacroDecisionResult adCard,
			out string chosenId,
			out CardModel chosenCard,
			out string source,
			out int chosenIndex,
			out string scoresStr)
		{
			List<string> scoreParts = new List<string>();
			for (int i = 0; i < options.Count; i++)
			{
				if (options[i].Card != null)
				{
					double lg = (adCard.AllLogits != null && i < adCard.AllLogits.Length) ? adCard.AllLogits[i] : 0.0;
					scoreParts.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1:F3}", options[i].Card.Id.Entry, lg));
				}
			}
			if (adCard.AllLogits != null && adCard.AllLogits.Length > options.Count)
			{
				scoreParts.Add(string.Format(CultureInfo.InvariantCulture, "SKIP:{0:F3}", adCard.AllLogits[options.Count]));
			}
			scoresStr = string.Join(",", scoreParts.ToArray());
			source = "alphadefect_onnx";
			if (adCard.IsSkip)
			{
				chosenCard = null;
				chosenId = "SKIP";
				chosenIndex = -1;
				BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][AlphaDefect] card-reward-skip owner=P{0} logit={1:F4} val={2:F4} oov={3}", p2.NetId, adCard.ChosenLogit, adCard.StateValue, adCard.FrameOovCount));
			}
			else
			{
				chosenIndex = (adCard.ChosenIndex >= 0 && adCard.ChosenIndex < options.Count) ? adCard.ChosenIndex : 0;
				chosenCard = options[chosenIndex].Card;
				chosenId = chosenCard != null ? chosenCard.Id.ToString() : ("fallback-" + chosenIndex);
				BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][AlphaDefect] card-reward-pick owner=P{0} pick={1} logit={2:F4} val={3:F4} oov={4}", p2.NetId, chosenId, adCard.ChosenLogit, adCard.StateValue, adCard.FrameOovCount));
			}
		}

		public static async Task<CardRewardEvalSnapshot> EvaluateCardRewardAsync(
			Player p2,
			IReadOnlyList<CardCreationResult> options,
			int capturedRunGen,
			int capturedRoomGen)
		{
			CardRewardEvalSnapshot snap = new CardRewardEvalSnapshot();
			snap.ChosenId = "none";
			snap.ChosenCard = null;
			snap.Source = "fallback";
			snap.ChosenIndex = 0;
			snap.Error = null;
			snap.Scores = "none";
			if (options == null || options.Count == 0)
			{
				return snap;
			}

			if (AlphaDefectMacroEngine.ShouldOffloadOnnxAsync() && AlphaDefectMacroEngine.IsActiveForPlayer(p2))
			{
				List<string> fpList = new List<string>();
				for (int i = 0; i < options.Count; i++)
				{
					if (options[i].Card != null)
					{
						fpList.Add(options[i].Card.Id.ToString());
					}
				}
				string fingerprint = string.Join(",", fpList.ToArray());
				if (AutopilotFuse.IsOpen("card-reward", fingerprint) || ActiveCardRewardCircuitOpen)
				{
					snap.Source = "circuit-open";
					return snap;
				}

				RunState runState = GetRunState() as RunState;
				try
				{
					MacroDecisionResult adCard = await AlphaDefectMacroEngine.EvaluateCardRewardOptionsAsync(
						p2, runState, options, true, capturedRunGen, capturedRoomGen);
					if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen)
						|| !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
					{
						snap.Source = "stale-generation";
						snap.Error = "stale-generation";
						return snap;
					}
					if (adCard != null && adCard.Success)
					{
						ApplyAlphaDefectCardRewardResult(
							p2, options, adCard,
							out snap.ChosenId, out snap.ChosenCard, out snap.Source, out snap.ChosenIndex, out snap.Scores);
						return snap;
					}
					BattleTraceRecorder.SafePrint("[AiTeammate][AlphaDefect] card-reward async evaluate returned unsuccessful; falling back to sync heuristic");
				}
				catch (Exception exAdCardAsync)
				{
					string msg = "[AiTeammate][AlphaDefect] card-reward async evaluate fallback: " + exAdCardAsync.GetType().Name + ": " + exAdCardAsync.Message;
					HeadlessClimbRuntime.Log(msg);
					BattleTraceRecorder.SafePrintErr(msg);
				}
			}

			EvaluateCardReward(
				p2, options,
				out snap.ChosenId, out snap.ChosenCard, out snap.Source, out snap.ChosenIndex, out snap.Error, out snap.Scores);
			return snap;
		}

		public static void EvaluateCardReward(Player p2, IReadOnlyList<CardCreationResult> options, out string chosenId, out CardModel chosenCard, out string source, out int chosenIndex)
		{
			string coreError;
			string scoresStr;
			EvaluateCardReward(p2, options, out chosenId, out chosenCard, out source, out chosenIndex, out coreError, out scoresStr);
		}

		public static void EvaluateCardReward(Player p2, IReadOnlyList<CardCreationResult> options, out string chosenId, out CardModel chosenCard, out string source, out int chosenIndex, out string coreError)
		{
			string scoresStr;
			EvaluateCardReward(p2, options, out chosenId, out chosenCard, out source, out chosenIndex, out coreError, out scoresStr);
		}

		public static void EvaluateCardReward(Player p2, IReadOnlyList<CardCreationResult> options, out string chosenId, out CardModel chosenCard, out string source, out int chosenIndex, out string coreError, out string scoresStr)
		{
			chosenId = "none";
			chosenCard = null;
			source = "fallback";
			chosenIndex = 0;
			coreError = null;
			scoresStr = "none";
			if (options == null || options.Count == 0)
			{
				return;
			}
			chosenCard = options[0].Card;
			chosenId = ((chosenCard != null) ? chosenCard.Id.ToString() : "fallback-0");
			List<string> list = new List<string>();
			for (int i = 0; i < options.Count; i++)
			{
				if (options[i].Card != null)
				{
					list.Add(options[i].Card.Id.ToString());
				}
			}
			string fingerprint = string.Join(",", list.ToArray());
			RunState runState = GetRunState() as RunState;
			double num = double.MinValue;
			int bestIdx5245 = 0;
			double skipThreshold = 0.0;
			bool flag = false;
			CardModel[] candCards5245 = new CardModel[options.Count];
			for (int j = 0; j < options.Count; j++) candCards5245[j] = options[j].Card;
			double[] cardStatics = null, cardCenteredNn = null, cardDs = null, cardCa = null, cardTotals = null;
			try
			{
				cardTotals = DeckSynergyEvaluator.ScoreCardScreenCandidates(
					candCards5245, p2, runState, true,
					out cardStatics, out cardCenteredNn, out cardDs, out cardCa);
				if (ModAdaptiveLedger.Enabled && cardTotals != null)
				{
					bool hasThirdPartyModCard = false;
					for (int j = 0; j < candCards5245.Length; j++)
					{
						if (ModTextSemanticScorer.IsThirdPartyModEntity(candCards5245[j]))
						{
							hasThirdPartyModCard = true;
							break;
						}
					}
					if (hasThirdPartyModCard)
					{
						for (int j = 0; j < candCards5245.Length && j < cardTotals.Length; j++)
						{
							if (ModTextSemanticScorer.IsThirdPartyModEntity(candCards5245[j]))
							{
								cardTotals[j] += ModAdaptiveLedger.ScoreModCard(candCards5245[j]);
							}
						}
					}
				}
				for (int j = 0; j < options.Count; j++)
				{
					if (candCards5245[j] != null && cardTotals[j] > num)
					{
						num = cardTotals[j];
						bestIdx5245 = j;
					}
				}
				if (candCards5245[bestIdx5245] != null && cardStatics != null && bestIdx5245 < cardStatics.Length)
				{
					DeckSynergyEvaluator.SetLastDraftAttribution(
						cardStatics[bestIdx5245], cardCenteredNn[bestIdx5245], cardDs[bestIdx5245], cardCa[bestIdx5245], num);
				}
				flag = DeckSynergyEvaluator.ShouldSkipCardReward(p2, runState, num, out skipThreshold);
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrint("[AiTeammate][Flow] p2-card-skip-score-error: " + ex.Message);
				flag = false;
			}
			bool flag2 = false;
			if (AutopilotFuse.IsOpen("card-reward", fingerprint) || ActiveCardRewardCircuitOpen)
			{
				source = "circuit-open";
				return;
			}
			if (AlphaDefectMacroEngine.IsActiveForPlayer(p2))
			{
				try
				{
					MacroDecisionResult adCard = AlphaDefectMacroEngine.EvaluateCardRewardOptions(p2, runState, options, true);
					if (adCard.Success)
					{
						ApplyAlphaDefectCardRewardResult(
							p2, options, adCard,
							out chosenId, out chosenCard, out source, out chosenIndex, out scoresStr);
						return;
					}
					else
					{
						BattleTraceRecorder.SafePrint("[AiTeammate][AlphaDefect] card-reward evaluate returned unsuccessful; falling back to heuristic without duplicate retry");
					}
				}
				catch (Exception exAdCard)
				{
					string msg = "[AiTeammate][AlphaDefect] card-reward evaluate fallback (single attempt): " + exAdCard.GetType().Name + ": " + exAdCard.Message;
					HeadlessClimbRuntime.Log(msg);
					BattleTraceRecorder.SafePrintErr(msg);
				}
			}
			DateTime utcNow = DateTime.UtcNow;
			coreError = "strategist-retired";
			int num3 = ((p2 != null && p2.Deck != null && p2.Deck.Cards != null) ? p2.Deck.Cards.Count : (-1));
			double coreBypass4794;
			DeckSynergyEvaluator.ScaleSkipThresholdForDraftMode(0.0, !DeckDeepSetsEvaluator5_195.IsLegacyDraftMode(), out coreBypass4794);
			if (!(num >= coreBypass4794) && (flag || flag2))
			{
				chosenCard = null;
				chosenId = "SKIP";
				chosenIndex = -1;
				source = "skip";
				BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][Flow] p2-card-choice-skip owner=P2 deckSize={0} bestScore={1:F1} skipThreshold={2:F1} localSkip={3} coreSkip={4}", num3, num, skipThreshold, flag, flag2));
			}
			else
			{
				if (!(source != "core"))
				{
					return;
				}
				int num4 = bestIdx5245;
				chosenIndex = ((num4 >= 0 && num4 < options.Count) ? num4 : 0);
				chosenCard = options[chosenIndex].Card;
				if (chosenCard != null && cardStatics != null && chosenIndex < cardStatics.Length)
				{
					DeckSynergyEvaluator.SetLastDraftAttribution(
						cardStatics[chosenIndex], cardCenteredNn[chosenIndex], cardDs[chosenIndex], cardCa[chosenIndex],
						(cardTotals != null && chosenIndex < cardTotals.Length) ? cardTotals[chosenIndex] : num);
				}
				chosenId = ((chosenCard != null) ? chosenCard.Id.ToString() : ("fallback-" + chosenIndex));
				if (source != "core-error")
				{
					source = "fallback";
				}
			}
		}

		public static void EvaluateRestSite(Player p2, NRestSiteRoom room, out string pickAction, out string source)
		{
			pickAction = "heal";
			source = "fallback";
			if (p2 != null && room != null)
			{
				source = "fallback";
				int num = ((p2.Creature == null) ? 1 : Math.Max(1, p2.Creature.MaxHp));
				int num2 = ((p2.Creature != null) ? p2.Creature.CurrentHp : 0);
				double num3 = (double)num2 / (double)num;
				if (num3 < 0.6)
				{
					pickAction = "heal";
				}
				else
				{
					pickAction = "smith";
				}
			}
		}

		public static void EvaluateEventOption(Player p2, List<NEventOptionButton> buttons, out NEventOptionButton chosenButton, out string pickId, out string source)
		{
			chosenButton = null;
			pickId = "leave";
			source = "fallback";
			if (buttons == null || buttons.Count == 0)
			{
				return;
			}
			DateTime utcNow = DateTime.UtcNow;
			bool flag = false;
			if (p2 != null)
			{
				object obj = null;
				try
				{
					RunManager instance = RunManager.Instance;
					if (instance != null && instance.EventSynchronizer != null)
					{
						PropertyInfo propertyInfo = AccessTools.Property(instance.EventSynchronizer.GetType(), "Events");
						IEnumerable enumerable = ((propertyInfo != null) ? (propertyInfo.GetValue(instance.EventSynchronizer, null) as IEnumerable) : null);
						if (enumerable != null)
						{
							foreach (object item in enumerable)
							{
								if (item != null)
								{
									PropertyInfo propertyInfo2 = AccessTools.Property(item.GetType(), "Owner");
									Player player = ((propertyInfo2 != null) ? (propertyInfo2.GetValue(item, null) as Player) : null);
									if (player != null && (player == p2 || player.NetId == p2.NetId || player.NetId == TurnCoordinator.GetPlayer2NetId()))
									{
										obj = item;
										break;
									}
								}
							}
							if (obj == null)
							{
								foreach (object item2 in enumerable)
								{
									if (item2 != null)
									{
										obj = item2;
										break;
									}
								}
							}
						}
					}
					if (obj == null)
					{
						IRunState runState = GetRunState();
						if (runState != null)
						{
							PropertyInfo propertyInfo3 = AccessTools.Property(runState.GetType(), "CurrentRoom");
							object obj2 = ((propertyInfo3 != null) ? propertyInfo3.GetValue(runState, null) : null);
							if (obj2 != null)
							{
								PropertyInfo propertyInfo4 = AccessTools.Property(obj2.GetType(), "Event");
								if (propertyInfo4 != null)
								{
									obj = propertyInfo4.GetValue(obj2, null);
								}
							}
						}
					}
				}
				catch
				{
				}
				bool isAncient = obj != null && (obj.GetType().Name.Contains("Ancient") || obj is AncientEventModel);
				List<object> list = new List<object>();
				for (int i = 0; i < buttons.Count; i++)
				{
					list.Add((buttons[i] != null) ? buttons[i].Option : null);
				}
				if (AlphaDefectMacroEngine.IsActiveForPlayer(p2) && (isAncient || AlphaDefectSessionManager.IsEventCanaryEnabled()))
				{
					try
					{
						EventModel adEvModel = obj as EventModel;
						List<EventOption> adOpts = new List<EventOption>(buttons.Count);
						List<int> adValid = new List<int>();
						for (int bi = 0; bi < buttons.Count; bi++)
						{
							EventOption eo = buttons[bi] != null ? buttons[bi].Option : null;
							adOpts.Add(eo);
							if (eo != null && !eo.IsLocked) adValid.Add(bi);
						}
						MacroDecisionResult adAnc = isAncient
							? AlphaDefectMacroEngine.EvaluateAncientEventRelic(p2, GetRunState() as RunState, adEvModel, adOpts, adValid)
							: AlphaDefectMacroEngine.EvaluateEvent(p2, GetRunState() as RunState, adEvModel, adOpts);
						if (adAnc.Success && adAnc.ChosenIndex >= 0 && adAnc.ChosenIndex < buttons.Count && buttons[adAnc.ChosenIndex] != null
							&& (adOpts[adAnc.ChosenIndex] == null || adOpts[adAnc.ChosenIndex].WillKillPlayer == null || !adOpts[adAnc.ChosenIndex].WillKillPlayer(p2)))
						{
							chosenButton = buttons[adAnc.ChosenIndex];
							pickId = adAnc.ChosenLabel ?? ("opt-" + adAnc.ChosenIndex);
							source = "alphadefect_onnx";
							EventOption chosenEo = adOpts[adAnc.ChosenIndex];
							if (isAncient && chosenEo != null && chosenEo.Relic != null && chosenEo.Relic.Id != null)
							{
								List<string> relCands = new List<string>();
								for (int ri = 0; ri < adOpts.Count; ri++)
								{
									if (adOpts[ri] != null && adOpts[ri].Relic != null && adOpts[ri].Relic.Id != null)
									{
										relCands.Add("relic:" + adOpts[ri].Relic.Id.Entry);
									}
								}
								MacroTraceRecorder.RecordDecision("P" + p2.NetId, "relic_choice", relCands, "relic:" + chosenEo.Relic.Id.Entry, "alphadefect_onnx", AlphaDefectMacroEngine.BuildAttributionFieldsJson(adAnc, p2));
							}
							else if (!isAncient)
							{
								List<string> evCands = new List<string>();
								for (int ei = 0; ei < adOpts.Count; ei++)
								{
									if (adOpts[ei] != null) evCands.Add(adOpts[ei].TextKey ?? ("opt_" + ei));
								}
								MacroTraceRecorder.RecordDecision("P" + p2.NetId, "event_choice", evCands, pickId, "alphadefect_onnx", AlphaDefectMacroEngine.BuildAttributionFieldsJson(adAnc, p2));
							}
							return;
						}
						else if (!adAnc.Success && !string.IsNullOrEmpty(adAnc.FallbackReason))
						{
							HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p2-event fallback reason=" + adAnc.FallbackReason);
						}
					}
					catch (Exception exAdAnc)
					{
						string msg = "[AiTeammate][AlphaDefect] event evaluate fallback: " + exAdAnc.GetType().Name + ": " + exAdAnc.Message;
						HeadlessClimbRuntime.Log(msg);
						GD.PrintErr(msg);
					}
				}
				if (AlphaDefectMacroEngine.IsActiveForPlayer(p2) && (isAncient || AlphaDefectSessionManager.IsEventCanaryEnabled()))
				{
					try
					{
						EventModel adEvModel = obj as EventModel;
						List<EventOption> adOpts = new List<EventOption>(buttons.Count);
						List<int> adValid = new List<int>();
						for (int bi = 0; bi < buttons.Count; bi++)
						{
							EventOption eo = buttons[bi] != null ? buttons[bi].Option : null;
							adOpts.Add(eo);
							if (eo != null && !eo.IsLocked) adValid.Add(bi);
						}
						MacroDecisionResult adAnc = isAncient
							? AlphaDefectMacroEngine.EvaluateAncientEventRelic(p2, GetRunState() as RunState, adEvModel, adOpts, adValid)
							: AlphaDefectMacroEngine.EvaluateEvent(p2, GetRunState() as RunState, adEvModel, adOpts);
						if (adAnc.Success && adAnc.ChosenIndex >= 0 && adAnc.ChosenIndex < buttons.Count && buttons[adAnc.ChosenIndex] != null
							&& (adOpts[adAnc.ChosenIndex] == null || adOpts[adAnc.ChosenIndex].WillKillPlayer == null || !adOpts[adAnc.ChosenIndex].WillKillPlayer(p2)))
						{
							chosenButton = buttons[adAnc.ChosenIndex];
							pickId = adAnc.ChosenLabel ?? ("opt-" + adAnc.ChosenIndex);
							source = "alphadefect_onnx";
							EventOption chosenEo = adOpts[adAnc.ChosenIndex];
							if (isAncient && chosenEo != null && chosenEo.Relic != null && chosenEo.Relic.Id != null)
							{
								List<string> relCands = new List<string>();
								for (int ri = 0; ri < adOpts.Count; ri++)
								{
									if (adOpts[ri] != null && adOpts[ri].Relic != null && adOpts[ri].Relic.Id != null)
									{
										relCands.Add("relic:" + adOpts[ri].Relic.Id.Entry);
									}
								}
								MacroTraceRecorder.RecordDecision("P" + p2.NetId, "relic_choice", relCands, "relic:" + chosenEo.Relic.Id.Entry, "alphadefect_onnx", AlphaDefectMacroEngine.BuildAttributionFieldsJson(adAnc, p2));
							}
							else if (!isAncient)
							{
								List<string> evCands = new List<string>();
								for (int ei = 0; ei < adOpts.Count; ei++)
								{
									if (adOpts[ei] != null) evCands.Add(adOpts[ei].TextKey ?? ("opt_" + ei));
								}
								MacroTraceRecorder.RecordDecision("P" + p2.NetId, "event_choice", evCands, pickId, "alphadefect_onnx", AlphaDefectMacroEngine.BuildAttributionFieldsJson(adAnc, p2));
							}
							return;
						}
						else if (!adAnc.Success && !string.IsNullOrEmpty(adAnc.FallbackReason))
						{
							HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p2-event fallback reason=" + adAnc.FallbackReason);
						}
					}
					catch (Exception exAdAnc)
					{
						string msg = "[AiTeammate][AlphaDefect] event evaluate fallback: " + exAdAnc.GetType().Name + ": " + exAdAnc.Message;
						HeadlessClimbRuntime.Log(msg);
						GD.PrintErr(msg);
					}
				}
				int chosenIdx;
				string pickId2;
				string source2;
				string reason;
				if (TryEvaluateEventViaStrategist(p2, obj, list, isAncient, out chosenIdx, out pickId2, out source2, out reason) && chosenIdx >= 0 && chosenIdx < buttons.Count && buttons[chosenIdx] != null)
				{
					chosenButton = buttons[chosenIdx];
					pickId = pickId2;
					source = source2;
					flag = true;
				}
			}
			if (flag)
			{
				return;
			}
			source = "fallback";
			List<NEventOptionButton> list2 = new List<NEventOptionButton>();
			for (int i = 0; i < buttons.Count; i++)
			{
				NEventOptionButton nEventOptionButton = buttons[i];
				if (nEventOptionButton != null && nEventOptionButton.Option != null && !nEventOptionButton.Option.IsLocked && (nEventOptionButton.Option.WillKillPlayer == null || !nEventOptionButton.Option.WillKillPlayer(p2)))
				{
					list2.Add(nEventOptionButton);
				}
			}
			if (list2.Count == 0)
			{
				return;
			}
			string[] array = new string[8] { "lose", "damage", "hp", "curse", "生命", "伤害", "失去", "诅咒" };
			NEventOptionButton nEventOptionButton2 = null;
			NEventOptionButton nEventOptionButton3 = null;
			for (int i = 0; i < list2.Count; i++)
			{
				NEventOptionButton nEventOptionButton = list2[i];
				string text = ((nEventOptionButton.Option.Title != null) ? nEventOptionButton.Option.Title.ToString() : "").ToLowerInvariant();
				string text2 = ((nEventOptionButton.Option.Description != null) ? nEventOptionButton.Option.Description.ToString() : "").ToLowerInvariant();
				string text3 = ((nEventOptionButton.Option.TextKey != null) ? nEventOptionButton.Option.TextKey : "").ToLowerInvariant();
				bool flag2 = false;
				for (int j = 0; j < array.Length; j++)
				{
					if (text2.Contains(array[j]))
					{
						flag2 = true;
						break;
					}
				}
				if ((nEventOptionButton.Option.IsProceed || text3.Contains("leave") || text3.Contains("skip") || text.Contains("离开")) && nEventOptionButton3 == null)
				{
					nEventOptionButton3 = nEventOptionButton;
				}
				if (!flag2 && nEventOptionButton2 == null)
				{
					nEventOptionButton2 = nEventOptionButton;
				}
			}
			chosenButton = ((nEventOptionButton2 != null) ? nEventOptionButton2 : ((nEventOptionButton3 != null) ? nEventOptionButton3 : list2[list2.Count - 1]));
			pickId = ((chosenButton.Option.TextKey != null) ? chosenButton.Option.TextKey : ((chosenButton.Option.Title != null) ? chosenButton.Option.Title.ToString() : "option"));
		}

		private static double ShopGoldCost(int price, int gold)
		{
			return (double)price / 40.0 * ((gold < 150) ? 1.5 : 1.0);
		}

		private static int CountDeckCopies(object snapshot, object cardSnap)
		{
			if (snapshot == null || cardSnap == null)
			{
				return 0;
			}
			try
			{
				PropertyInfo property = snapshot.GetType().GetProperty("Deck");
				Array array = ((property != null) ? (property.GetValue(snapshot, null) as Array) : null);
				if (array == null)
				{
					return 0;
				}
				PropertyInfo property2 = cardSnap.GetType().GetProperty("ClassName");
				string text = ((property2 != null) ? (property2.GetValue(cardSnap, null) as string) : null);
				if (string.IsNullOrEmpty(text))
				{
					return 0;
				}
				int num = 0;
				foreach (object item in array)
				{
					if (item != null)
					{
						PropertyInfo property3 = item.GetType().GetProperty("ClassName");
						string a = ((property3 != null) ? (property3.GetValue(item, null) as string) : null);
						if (string.Equals(a, text, StringComparison.Ordinal))
						{
							num++;
						}
					}
				}
				return num;
			}
			catch
			{
				return 0;
			}
		}

		private static double GetCardEngineValue(Type cardCatType, object cardSnap)
		{
			if (cardCatType == null || cardSnap == null)
			{
				return 0.0;
			}
			try
			{
				MethodInfo method = cardCatType.GetMethod("Find", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
				if (method == null)
				{
					return 0.0;
				}
				object obj = method.Invoke(null, new object[1] { cardSnap });
				if (obj == null)
				{
					return 0.0;
				}
				PropertyInfo property = obj.GetType().GetProperty("Draw");
				PropertyInfo property2 = obj.GetType().GetProperty("Energy");
				double num = ((property != null) ? Convert.ToDouble(property.GetValue(obj, null)) : 0.0);
				double num2 = ((property2 != null) ? Convert.ToDouble(property2.GetValue(obj, null)) : 0.0);
				return num + num2;
			}
			catch
			{
				return 0.0;
			}
		}

		private static double EvaluateShopCardScore(Assembly liveAsm, Type policyType, Type decisionOptType, object snapshot, CardModel cm, object cSnap)
		{
			try
			{
				object obj = TryGetStrategistPolicy(liveAsm);
				if (obj == null)
				{
					obj = CreatePolicyInstance(policyType);
				}
				if (obj == null)
				{
					return -12.0;
				}
				MethodInfo methodInfo = null;
				MethodInfo[] methods = policyType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				foreach (MethodInfo methodInfo2 in methods)
				{
					if (methodInfo2.Name == "Evaluate" && methodInfo2.GetParameters().Length == 2)
					{
						methodInfo = methodInfo2;
						break;
					}
				}
				if (methodInfo == null)
				{
					return -12.0;
				}
				Type type = typeof(List<>).MakeGenericType(decisionOptType);
				IList list = Activator.CreateInstance(type) as IList;
				string text = cm.Id.ToString();
				object value = Activator.CreateInstance(decisionOptType, "card", text, "card", true, cSnap, 0.0, 1, null);
				object value2 = Activator.CreateInstance(decisionOptType, "skip", "skip", "skip", true, null, 0.0, 1, null);
				list.Add(value);
				list.Add(value2);
				object obj2 = methodInfo.Invoke(obj, new object[2] { snapshot, list });
				if (obj2 == null)
				{
					return -12.0;
				}
				PropertyInfo property = obj2.GetType().GetProperty("Options");
				IEnumerable enumerable = ((property != null) ? (property.GetValue(obj2, null) as IEnumerable) : null);
				if (enumerable != null)
				{
					foreach (object item in enumerable)
					{
						if (item != null)
						{
							PropertyInfo property2 = item.GetType().GetProperty("Score");
							object obj3 = ((property2 != null) ? property2.GetValue(item, null) : null);
							if (obj3 is double)
							{
								return (double)obj3;
							}
							if (obj3 is float)
							{
								return (float)obj3;
							}
						}
					}
				}
				return -12.0;
			}
			catch
			{
				return -12.0;
			}
		}

		public static List<P2ShopPlanItem> ComputeP2ShopPlan(Player p2, object inv)
		{
			if (p2 == null || inv == null)
			{
				return null;
			}
			Assembly assembly = FindLiveSpireStrategistAssembly();
			if (assembly == null)
			{
				throw new Exception("no-assembly");
			}
			Type type = assembly.GetType("SpireStrategist.Mod.SnapshotReader");
			Type type2 = assembly.GetType("SpireStrategist.Core.Policy");
			Type type3 = assembly.GetType("SpireStrategist.Core.DecisionOption");
			Type type4 = assembly.GetType("SpireStrategist.Core.StrategicValue");
			Type type5 = assembly.GetType("SpireStrategist.Core.RelicValue");
			Type type6 = assembly.GetType("SpireStrategist.Core.CardCatalog");
			if (type == null || type2 == null || type3 == null || type4 == null || type5 == null)
			{
				throw new Exception("types-missing");
			}
			MethodInfo methodInfo = null;
			MethodInfo methodInfo2 = null;
			MethodInfo[] methods = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			foreach (MethodInfo methodInfo3 in methods)
			{
				if (methodInfo3.Name == "Read" && methodInfo3.GetParameters().Length == 2)
				{
					methodInfo = methodInfo3;
				}
				else if (methodInfo3.Name == "ReadCard" && methodInfo3.GetParameters().Length == 1)
				{
					methodInfo2 = methodInfo3;
				}
			}
			if (methodInfo == null || methodInfo2 == null)
			{
				throw new Exception("read-methods-missing");
			}
			IRunState runState = GetRunState();
			if (runState == null)
			{
				throw new Exception("no-runstate");
			}
			object obj = methodInfo.Invoke(null, new object[2] { runState, p2 });
			if (obj == null)
			{
				throw new Exception("no-snapshot");
			}
			FieldInfo fieldInfo = AccessTools.Field(obj.GetType(), "<PlayerCount>k__BackingField");
			if (fieldInfo != null)
			{
				fieldInfo.SetValue(obj, 1);
			}
			ConstructorInfo constructorInfo = type4.GetConstructor(new Type[1] { obj.GetType() });
			if (constructorInfo == null)
			{
				ConstructorInfo[] constructors = type4.GetConstructors();
				foreach (ConstructorInfo constructorInfo2 in constructors)
				{
					if (constructorInfo2.GetParameters().Length == 1)
					{
						constructorInfo = constructorInfo2;
						break;
					}
				}
			}
			MethodInfo method = type4.GetMethod("Remove", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			object obj2 = ((constructorInfo != null && method != null) ? constructorInfo.Invoke(new object[1] { obj }) : null);
			MethodInfo methodInfo4 = null;
			methods = type5.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			foreach (MethodInfo methodInfo3 in methods)
			{
				if (methodInfo3.Name == "Evaluate" && methodInfo3.GetParameters().Length >= 2)
				{
					methodInfo4 = methodInfo3;
					break;
				}
			}
			List<P2ShopPlanItem> list = new List<P2ShopPlanItem>();
			if (ShopCardRemovalEnabled && obj2 != null)
			{
				object member = GetMember(inv, "CardRemovalEntry");
				if (member != null && ReadBool(member, "IsStocked", true) && !ReadBool(member, "Used", false))
				{
					int num = ReadInt(member, "Cost", int.MaxValue);
					if (num <= p2.Gold && p2.Deck != null && p2.Deck.Cards != null)
					{
						CardModel cardModel = null;
						double num2 = double.MinValue;
						int count = p2.Deck.Cards.Count;
						int basicCount = DeckDietPolicy5_192.CountBasicCards(p2.Deck.Cards);
						string className = DeckDietPolicy5_192.ClassNameOf(p2);
						foreach (CardModel card in p2.Deck.Cards)
						{
							if (card == null || !IsCardRemovable(card))
							{
								continue;
							}
							object obj3 = methodInfo2.Invoke(null, new object[1] { card });
							if (obj3 != null)
							{
								double num3 = Convert.ToDouble(method.Invoke(obj2, new object[1] { obj3 }));
								double num4 = DeckDietPolicy5_192.RemovalUrgency(card, p2.Deck.Cards, className);
								double num5 = ((num4 > 0.0) ? MacroDeepSets5_198.ScoreRemovalMarginalResidual(card, p2, GetRunState() as RunState) : 0.0);
								num3 += num4 * 0.05 + num5 * 0.15;
								if (!double.IsNaN(num3) && num3 > num2)
								{
									num2 = num3;
									cardModel = card;
								}
							}
						}
						if (cardModel != null && num2 > double.MinValue)
						{
							double num6 = DeckDietPolicy5_192.RemovalUrgency(cardModel, p2.Deck.Cards, className);
							double num7 = ((num6 > 0.0) ? MacroDeepSets5_198.ScoreRemovalMarginalResidual(cardModel, p2, GetRunState() as RunState) : 0.0);
							num2 += DeckDietPolicy5_192.PlanRemovalBoost(count, num6, basicCount) + num7;
							BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][Draft] shop-removal-priority deck-size={0} basics={1} target={2} urgency={3:F1} ds_delta={4:F2}", count, basicCount, (cardModel.Id != null) ? cardModel.Id.ToString() : "unknown", num6, num7));
							double netScore = num2 - ShopGoldCost(num, p2.Gold);
							list.Add(new P2ShopPlanItem
							{
								Kind = "remove",
								Entry = member,
								Id = "card-removal",
								Name = cardModel.Id.ToString(),
								Price = num,
								BaseScore = num2,
								NetScore = netScore,
								TargetRemovalCard = cardModel,
								IsHighQualityCard = (num6 > 0.0)
							});
						}
					}
				}
			}
			if (AutoShopEnabled && methodInfo4 != null)
			{
				IEnumerable enumerable = GetMember(inv, "RelicEntries") as IEnumerable;
				if (enumerable != null)
				{
					foreach (object item in enumerable)
					{
						if (item == null || !ReadBool(item, "IsStocked", true))
						{
							continue;
						}
						int num = ReadInt(item, "Cost", int.MaxValue);
						if (num > p2.Gold)
						{
							continue;
						}
						object member2 = GetMember(item, "Model");
						if (member2 == null || !IsShopRelicSafeForBackgroundPurchase(member2 as RelicModel))
						{
							continue;
						}
						object member3 = GetMember(member2, "Id");
						string text = ((member3 != null) ? member3.ToString() : "unknown");
						object[] parameters = ((methodInfo4.GetParameters().Length == 2) ? new object[2] { text, obj } : new object[3] { text, obj, false });
						object obj4 = methodInfo4.Invoke(null, parameters);
						double num8 = 0.0;
						if (obj4 != null)
						{
							PropertyInfo propertyInfo = AccessTools.Property(obj4.GetType(), "Value");
							if (propertyInfo != null)
							{
								num8 = Convert.ToDouble(propertyInfo.GetValue(obj4, null));
							}
						}
						double netScore = num8 - ShopGoldCost(num, p2.Gold);
						list.Add(new P2ShopPlanItem
						{
							Kind = "relic",
							Entry = item,
							Id = text,
							Name = text,
							Price = num,
							BaseScore = num8,
							NetScore = netScore,
							TargetRemovalCard = null,
							IsHighQualityCard = false
						});
					}
				}
			}
			if (AutoShopEnabled)
			{
				List<object> list2 = new List<object>();
				IEnumerable enumerable2 = GetMember(inv, "CardEntries") as IEnumerable;
				if (enumerable2 != null)
				{
					foreach (object item2 in enumerable2)
					{
						if (item2 != null)
						{
							list2.Add(item2);
						}
					}
				}
				else
				{
					IEnumerable enumerable3 = GetMember(inv, "CharacterCardEntries") as IEnumerable;
					if (enumerable3 != null)
					{
						foreach (object item3 in enumerable3)
						{
							if (item3 != null)
							{
								list2.Add(item3);
							}
						}
					}
					IEnumerable enumerable4 = GetMember(inv, "ColorlessCardEntries") as IEnumerable;
					if (enumerable4 != null)
					{
						foreach (object item4 in enumerable4)
						{
							if (item4 != null)
							{
								list2.Add(item4);
							}
						}
					}
				}
				foreach (object item5 in list2)
				{
					if (item5 == null || !ReadBool(item5, "IsStocked", true))
					{
						continue;
					}
					int num = ReadInt(item5, "Cost", int.MaxValue);
					if (num > p2.Gold)
					{
						continue;
					}
					object member4 = GetMember(item5, "CreationResult");
					CardModel cardModel2 = ((member4 != null) ? (GetMember(member4, "Card") as CardModel) : null);
					if (cardModel2 != null)
					{
						object obj3 = methodInfo2.Invoke(null, new object[1] { cardModel2 });
						if (obj3 != null)
						{
							string text2 = cardModel2.Id.ToString();
							double num9 = EvaluateShopCardScore(assembly, type2, type3, obj, cardModel2, obj3);
							try
							{
								double dsShop = DeckDeepSetsEvaluator5_195.ScoreMarginalResidual(cardModel2, p2, GetRunState() as RunState);
								double rlShop = LearnedValueStore.GetCardBonus(text2);
								num9 += dsShop * 0.25 + rlShop * 0.5;
							}
							catch
							{
							}
							int num10 = CountDeckCopies(obj, obj3);
							double cardEngineValue = GetCardEngineValue(type6, obj3);
							double num11 = (double)num10 * ((cardEngineValue >= 1.5) ? 1.0 : 3.0);
							double netScore = num9 - ShopGoldCost(num, p2.Gold) - 1.5 - num11;
							bool isHighQualityCard = num9 >= 7.0 && num10 == 0;
							list.Add(new P2ShopPlanItem
							{
								Kind = "card",
								Entry = item5,
								Id = text2,
								Name = text2,
								Price = num,
								BaseScore = num9,
								NetScore = netScore,
								TargetRemovalCard = null,
								IsHighQualityCard = isHighQualityCard
							});
						}
					}
				}
			}
			return list;
		}

		public static bool HasRelicById(Player player, string relicId)
		{
			if (player == null || string.IsNullOrEmpty(relicId))
			{
				return false;
			}
			try
			{
				IReadOnlyList<RelicModel> relics = player.Relics;
				if (relics == null)
				{
					return false;
				}
				foreach (RelicModel item in relics)
				{
					if (item != null && item.Id != null && string.Equals(item.Id.ToString(), relicId, StringComparison.OrdinalIgnoreCase))
					{
						return true;
					}
				}
			}
			catch
			{
			}
			return false;
		}

		public static int DeduplicatePlayerRelicReferences(IRunState runState, string source)
		{
			if (runState == null)
			{
				return 0;
			}
			return DeduplicateRelicsInPlayerCollection(runState.Players, source);
		}

		public static int DeduplicateRelicsInPlayerCollection(IEnumerable players, string source)
		{
			if (players == null)
			{
				return 0;
			}
			int num = 0;
			try
			{
				foreach (object player in players)
				{
					if (player == null)
					{
						continue;
					}
					IList list = null;
					FieldInfo field = player.GetType().GetField("_relics", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					if (field != null)
					{
						list = field.GetValue(player) as IList;
					}
					if (list == null)
					{
						PropertyInfo property = player.GetType().GetProperty("Relics", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
						if (property != null)
						{
							list = property.GetValue(player, null) as IList;
						}
					}
					if (list == null || list.Count <= 1 || list.IsReadOnly)
					{
						continue;
					}
					HashSet<object> hashSet = new HashSet<object>(ReferenceEqualityComparer.Instance);
					Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.Ordinal);
					for (int i = 0; i < list.Count; i++)
					{
						object obj = list[i];
						if (obj == null || hashSet.Add(obj))
						{
							continue;
						}
						string key = "unknown";
						try
						{
							PropertyInfo property2 = obj.GetType().GetProperty("Id", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
							object obj2 = ((property2 != null) ? property2.GetValue(obj, null) : null);
							if (obj2 != null)
							{
								key = obj2.ToString();
							}
						}
						catch
						{
						}
						list.RemoveAt(i);
						i--;
						num++;
						int value;
						dictionary.TryGetValue(key, out value);
						dictionary[key] = value + 1;
					}
					if (dictionary.Count <= 0)
					{
						continue;
					}
					string text = "0";
					try
					{
						if (player is Player)
						{
							text = ((Player)player).NetId.ToString();
						}
						else
						{
							object member = GetMember(player, "NetId");
							if (member != null)
							{
								text = member.ToString();
							}
						}
					}
					catch
					{
					}
					foreach (KeyValuePair<string, int> item in dictionary)
					{
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Guard] deduped-duplicate-relic-instance player={0} relic={1} removed={2} source={3}", text, item.Key, item.Value, source ?? "unknown"));
					}
				}
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Guard] DeduplicateRelicsInPlayerCollection error: " + ex.Message);
			}
			return num;
		}

		private static P2ShopPlanItem SelectNextShopPlanItem(
			Player p1, Player p2, Func<int> getGold, List<P2ShopPlanItem> planItems,
			Func<Player, string, bool> hasRelicFunc, string generation, string roomId, int boughtCards)
		{
			while (true)
			{
				int num2 = ((getGold != null) ? getGold() : ((p2 != null) ? p2.Gold : 0));
				int num3 = Math.Min(150, Math.Max(0, num2) * 35 / 100);
				P2ShopPlanItem best = null;
				double bestScore = 0.0;
				foreach (P2ShopPlanItem planItem in planItems)
				{
					if (planItem != null && ReadBool(planItem.Entry, "IsStocked", true) && (!(planItem.Kind == "remove") || !ReadBool(planItem.Entry, "Used", false)) && (!(planItem.Kind == "remove") || !ExecutedShopRemovals.Contains(generation + "|" + roomId)) && planItem.Price <= num2 && (!(planItem.Kind == "card") || boughtCards < 2))
					{
						double num5 = ShopGoldCost(planItem.Price, num2);
						double num6 = ((planItem.Kind == "remove") ? (planItem.BaseScore - num5) : ((!(planItem.Kind == "relic")) ? (planItem.BaseScore - num5 - 1.5) : (planItem.BaseScore - num5)));
						if (!(num6 <= 0.0) && (num2 - planItem.Price >= num3 || ((planItem.Kind == "card" || planItem.Kind == "remove") && planItem.IsHighQualityCard)) && num6 > bestScore)
						{
							bestScore = num6;
							best = planItem;
							best.NetScore = num6;
						}
					}
				}
				if (best == null) return null;
				if (best.Kind == "relic" && (hasRelicFunc(p1, best.Id) || hasRelicFunc(p2, best.Id)))
				{
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Shop] shop-relic-skipped-duplicate id={0} reason=already-owned-by-team", best.Id ?? "unknown"));
					planItems.Remove(best);
					continue;
				}
				return best;
			}
		}

		public static void ExecuteShopPlanLoop(Player p1, Player p2, Func<int> getGold, object inv, List<P2ShopPlanItem> planItems, Func<object, object, bool, bool> purchaseFunc, Func<Player, string, bool> hasRelicFunc, string generation, string roomId, out int boughtCount, out int spentGold)
		{
			boughtCount = 0;
			spentGold = 0;
			int num = 0;
			if (planItems == null) return;
			if (purchaseFunc == null) purchaseFunc = InvokePurchase;
			if (hasRelicFunc == null) hasRelicFunc = HasRelicById;

			while (true)
			{
				P2ShopPlanItem p2ShopPlanItem = SelectNextShopPlanItem(p1, p2, getGold, planItems, hasRelicFunc, generation, roomId, num);
				if (p2ShopPlanItem == null) break;

				bool flag2 = false;
				if (p2ShopPlanItem.Kind == "remove")
				{
					IsExecutingP2AutoRemoval = true;
					CurrentAutoRemovalPlayer = p2;
					LastShopRemovalTargetCardId = ((p2ShopPlanItem.TargetRemovalCard != null) ? p2ShopPlanItem.TargetRemovalCard.Id.ToString() : null);
					try { flag2 = purchaseFunc(p2ShopPlanItem.Entry, inv, true); }
					finally { IsExecutingP2AutoRemoval = false; CurrentAutoRemovalPlayer = null; }
				}
				else
				{
					flag2 = purchaseFunc(p2ShopPlanItem.Entry, inv, true);
				}
				planItems.Remove(p2ShopPlanItem);
				if (flag2)
				{
					boughtCount++;
					spentGold += p2ShopPlanItem.Price;
					if (p2ShopPlanItem.Kind == "card") num++;
					if (p2ShopPlanItem.Kind == "remove") ExecutedShopRemovals.Add(generation + "|" + roomId);
					BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][Flow] shop-resolved kind={0} item={1} price={2} net={3:F1} reason=core source=spire-strategist", p2ShopPlanItem.Kind, p2ShopPlanItem.Name, p2ShopPlanItem.Price, p2ShopPlanItem.NetScore));
					try
					{
						string text = p2ShopPlanItem.Kind + ":" + p2ShopPlanItem.Name;
						MacroTraceRecorder.RecordDecision("P2", "shop_purchase", new string[1] { text }, text, "spire-strategist");
					}
					catch { }
				}
			}
		}

		private static async Task<int[]> ExecuteShopPlanLoopAsync(Player p1, Player p2, Func<int> getGold, object inv, List<P2ShopPlanItem> planItems, Func<Player, string, bool> hasRelicFunc, string generation, string roomId, int capturedRunGen, int capturedRoomGen)
		{
			int boughtCount = 0;
			int spentGold = 0;
			int boughtCards = 0;
			if (planItems == null) return new int[] { 0, 0 };
			if (hasRelicFunc == null) hasRelicFunc = HasRelicById;

			while (ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen) && ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
			{
				P2ShopPlanItem item = SelectNextShopPlanItem(p1, p2, getGold, planItems, hasRelicFunc, generation, roomId, boughtCards);
				if (item == null) break;

				bool ok = false;
				if (item.Kind == "remove")
				{
					IsExecutingP2AutoRemoval = true;
					CurrentAutoRemovalPlayer = p2;
					LastShopRemovalTargetCardId = ((item.TargetRemovalCard != null) ? item.TargetRemovalCard.Id.ToString() : null);
					try { ok = await InvokePurchaseAsync(item.Entry, inv, true); }
					finally { IsExecutingP2AutoRemoval = false; CurrentAutoRemovalPlayer = null; }
				}
				else
				{
					ok = await InvokePurchaseAsync(item.Entry, inv, true);
				}
				if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen) || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
				{
					BattleTraceRecorder.SafePrint("[AiTeammate][Shop] Aborting async plan loop after RunGen/RoomGen change.");
					break;
				}
				planItems.Remove(item);
				if (ok)
				{
					boughtCount++;
					spentGold += item.Price;
					if (item.Kind == "card") boughtCards++;
					if (item.Kind == "remove") ExecutedShopRemovals.Add(generation + "|" + roomId);
					BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][Flow] shop-resolved kind={0} item={1} price={2} net={3:F1} reason=core source=spire-strategist", item.Kind, item.Name, item.Price, item.NetScore));
					try
					{
						string text = item.Kind + ":" + item.Name;
						MacroTraceRecorder.RecordDecision("P2", "shop_purchase", new string[1] { text }, text, "spire-strategist");
					}
					catch { }
				}
			}
			return new int[] { boughtCount, spentGold };
		}

		public static MerchantInventory GetOrCreateP2MerchantInventory(object room, Player p2, string roomId)
		{
			if (room == null || p2 == null)
			{
				return null;
			}
			if (room is MerchantRoom)
			{
				// In real multiplayer / synced merchant rooms, reuse MerchantSynchronizer's synced inventory
				// so MerchantEntry.Id matches every remote client before falling back to local generation.
				try
				{
					if (RunManager.Instance != null && RunManager.Instance.MerchantSynchronizer != null)
					{
						MerchantInventory syncedInv = RunManager.Instance.MerchantSynchronizer.GetInventoryFor(p2);
						if (syncedInv != null)
						{
							return syncedInv;
						}
					}
				}
				catch
				{
				}
				string text = CurrentRunGeneration() + "|room=" + (roomId ?? "0") + "|p" + p2.NetId;
				MerchantInventory value;
				if (_cachedBotShopInventories.TryGetValue(text, out value) && value != null)
				{
					return value;
				}
				if (_cachedP2ShopInventory != null && string.Equals(_cachedP2ShopKey, text, StringComparison.Ordinal))
				{
					return _cachedP2ShopInventory;
				}
				try
				{
					MerchantInventory merchantInventory = MerchantInventory.CreateForNormalMerchant(p2);
					if (merchantInventory != null)
					{
						_cachedBotShopInventories[text] = merchantInventory;
						_cachedP2ShopKey = text;
						_cachedP2ShopInventory = merchantInventory;
						GD.Print(string.Format("[AiTeammate][Shop] shop-inventory-created owner=P{0} room={1} method=CreateForNormalMerchant", p2.NetId, roomId ?? "0"));
						return merchantInventory;
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Shop] CreateForNormalMerchant failed: " + ex.Message);
				}
			}
			return null;
		}

		private static async Task<bool> ExecuteP2NativeShopLoopAsync(Player p2, object invObj, string roomId, int capturedRunGen, int capturedRoomGen)
		{
			MerchantInventory merchantInventory = invObj as MerchantInventory;
			if (p2 == null || merchantInventory == null)
			{
				return false;
			}
			RunState runState = ((RunManager.Instance != null) ? RunManager.Instance.DebugOnlyGetState() : null);
			int floor = ((runState != null) ? runState.TotalFloor : 0);
			int num = 0;
			int num2 = 0;

			if (SpireNetBrainAdapter.IsEnabled)
			{
				int snBought = 0;
				int snSpent = 0;
				bool snDecided = false;
				string snReason = "spirenet-done";
				try
				{
					HashSet<object> attemptedEntries = new HashSet<object>();
					bool removalAttempted = false;
					int seat = SpireNetBrainAdapter.SeatOf(runState, p2);
					for (int snStep = 0; snStep < 8; snStep++)
					{
						if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen) || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
						{
							snDecided = true;
							snReason = "spirenet-gen-changed";
							break;
						}
						SpireHost.Driver.LegalAction chosen;
						List<SpireHost.Driver.LegalAction> ranked;
						if (!SpireNetBrainAdapter.TryDecideShop(RunManager.Instance, seat, p2, merchantInventory, out chosen, out ranked)
							|| ranked == null || ranked.Count == 0)
						{
							if (snStep == 0 && !snDecided)
							{
								BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Shop] SpireNet shop unavailable owner=P{0}; allowing fallback", p2.NetId));
							}
							break;
						}
						snDecided = true;
						bool pickedAction = false;
						bool choseLeave = false;
						for (int ri = 0; ri < ranked.Count; ri++)
						{
							var act = ranked[ri];
							if (act.Verb == SpireHost.Driver.Verb.Proceed)
							{
								choseLeave = true;
								break;
							}
							if (act.Verb != SpireHost.Driver.Verb.ChooseOption || act.Source.Kind != SpireHost.Driver.RefKind.ShopEntry)
							{
								continue;
							}
							MerchantEntry entry = act.Source.ShopEntry;
							if (entry == null || !entry.IsStocked || !entry.EnoughGold) continue;
							if (attemptedEntries.Contains(entry) || (entry is MerchantCardRemovalEntry && removalAttempted)) continue;
							MerchantRelicEntry relicEntry = entry as MerchantRelicEntry;
							if (relicEntry != null && (!IsShopRelicSafeForBackgroundPurchase(relicEntry.Model) || RelicSemanticRegistry.IsVetoedForCoopActor(relicEntry.Model, p2, runState, "shop")))
							{
								BattleTraceRecorder.SafePrint(string.Format(
									"[AiTeammate][Shop] Blocked unsafe/vetoed background shop relic in SpireNet loop owner=P{0} relic={1}",
									p2.NetId, (relicEntry.Model != null && relicEntry.Model.Id != null) ? relicEntry.Model.Id.ToString() : "null"));
								attemptedEntries.Add(entry);
								continue;
							}
							attemptedEntries.Add(entry);
							if (entry is MerchantCardRemovalEntry) removalAttempted = true;
							int goldBeforeBuy = p2.Gold;
							string itemLabel = "shop_item";
							if (entry is MerchantCardRemovalEntry) itemLabel = "remove_card";
							else if (relicEntry != null && relicEntry.Model != null && relicEntry.Model.Id != null) itemLabel = "relic:" + relicEntry.Model.Id.Entry;
							else if (entry is MerchantCardEntry cardEntry && cardEntry.CreationResult != null && cardEntry.CreationResult.Card != null && cardEntry.CreationResult.Card.Id != null) itemLabel = "card:" + cardEntry.CreationResult.Card.Id.Entry;
							else if (entry is MerchantPotionEntry potionEntry && potionEntry.Model != null && potionEntry.Model.Id != null) itemLabel = "potion:" + potionEntry.Model.Id.Entry;
							if (await InvokePurchaseAsync(entry, merchantInventory))
							{
								if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen) || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
								{
									snReason = "spirenet-gen-changed";
									pickedAction = false;
									break;
								}
								int deltaGold = Math.Max(0, goldBeforeBuy - p2.Gold);
								snBought++;
								snSpent += deltaGold;
								if (entry is MerchantCardRemovalEntry) _lastNativeShopRemoved++;
								else if (relicEntry != null) _lastNativeShopRelics++;
								else if (entry is MerchantCardEntry) _lastNativeShopCards++;
								else if (entry is MerchantPotionEntry) _lastNativeShopPotions++;
								MacroTraceRecorder.RecordDecision("P" + p2.NetId, "shop_purchase", new string[] { itemLabel }, itemLabel, "spirenet:shop", "");
								GD.Print(string.Format("[AiTeammate][Flow] shop-resolved owner=P{0} kind={1} source=spirenet:shop gold-after={2}", p2.NetId, itemLabel, p2.Gold));
								pickedAction = true;
								break;
							}
						}
						if (choseLeave)
						{
							MacroTraceRecorder.RecordDecision("P" + p2.NetId, "shop_purchase", new string[] { "LEAVE" }, "LEAVE", "spirenet:shop", "");
							snReason = snBought > 0 ? "spirenet-done" : "spirenet-leave";
							break;
						}
						if (!pickedAction)
						{
							snReason = snBought > 0 ? "spirenet-done" : "spirenet-leave";
							break;
						}
					}
				}
				catch (Exception exSnP2Shop)
				{
					HeadlessClimbRuntime.Log("[AiTeammate][SpireNet] p2-shop error: " + exSnP2Shop.GetType().Name + ": " + exSnP2Shop.Message);
				}
				if (snDecided)
				{
					GD.Print(string.Format(
						"[AiTeammate][Flow] shop-purchase-summary owner=P{0} source=spirenet:shop bought={1} spent={2} gold-after={3} reason={4}",
						p2.NetId, snBought, snSpent, p2.Gold, snReason));
					return true;
				}
			}

			if (AlphaDefectSessionManager.IsShopCanaryEnabled() && AlphaDefectMacroEngine.IsActiveForPlayer(p2))
			{
				try
				{
					bool adCompletedLoop = false;
					HashSet<object> attemptedEntries = new HashSet<object>();
					bool removalAttempted = false;
					for (int adStep = 0; adStep < 8; adStep++)
					{
						if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen) || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
						{
							return num > 0;
						}
						List<AlphaDefectMacroObs.ShopOfferItem> adOffers = AlphaDefectMacroEngine.CollectShopOffersFromInventory(merchantInventory, p2);
						MacroDecisionResult adShop;
						if (AlphaDefectMacroEngine.ShouldOffloadOnnxAsync())
						{
							adShop = await AlphaDefectMacroEngine.EvaluateShopAsync(p2, runState, adOffers, capturedRunGen, capturedRoomGen);
							if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen) || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
							{
								BattleTraceRecorder.SafePrint("[AiTeammate][Shop] Aborting AlphaDefect async shop eval after RunGen/RoomGen change.");
								return num > 0;
							}
						}
						else
						{
							adShop = AlphaDefectMacroEngine.EvaluateShop(p2, runState, adOffers);
						}
						if (!adShop.Success)
						{
							HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p2-shop fallback reason=" + adShop.FallbackReason);
							break;
						}
						string adAttr = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adShop, p2);
						List<string> adCandLabels = AlphaDefectMacroEngine.BuildShopCandidateLabels(adOffers, p2);
						if (adShop.IsSkip || adShop.ChosenIndex < 0 || adShop.ChosenIndex >= adOffers.Count)
						{
							MacroTraceRecorder.RecordDecision("P" + p2.NetId, "shop_purchase", adCandLabels, "LEAVE", "alphadefect_onnx", adAttr);
							adCompletedLoop = true;
							break;
						}
						AlphaDefectMacroObs.ShopOfferItem picked = adOffers[adShop.ChosenIndex];
						if (picked == null || picked.EntryObject == null)
						{
							adCompletedLoop = true;
							break;
						}
						if (picked.Cost > p2.Gold)
						{
							BattleTraceRecorder.SafePrint(string.Format(
								"[AiTeammate][Shop] Skipping AlphaDefect shop pick due to insufficient gold after eval item={0} cost={1} gold={2}",
								picked.Label ?? "unknown", picked.Cost, p2.Gold));
							adCompletedLoop = true;
							break;
						}
						if (attemptedEntries.Contains(picked.EntryObject) || (picked.EntryObject is MerchantCardRemovalEntry && removalAttempted))
						{
							BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Shop] Skipping duplicate AlphaDefect shop entry={0} removalAttempted={1}", picked.Label, removalAttempted));
							adCompletedLoop = true;
							break;
						}
						MerchantRelicEntry pickedRelicEntry = picked.EntryObject as MerchantRelicEntry;
						if (pickedRelicEntry != null && (!IsShopRelicSafeForBackgroundPurchase(pickedRelicEntry.Model) || RelicSemanticRegistry.IsVetoedForCoopActor(pickedRelicEntry.Model, p2, runState, "shop")))
						{
							BattleTraceRecorder.SafePrint(string.Format(
								"[AiTeammate][Shop] Blocked unsafe/vetoed background shop relic in AlphaDefect loop relic={0}",
								(pickedRelicEntry.Model != null && pickedRelicEntry.Model.Id != null) ? pickedRelicEntry.Model.Id.ToString() : "null"));
							adCompletedLoop = true;
							break;
						}
						attemptedEntries.Add(picked.EntryObject);
						if (picked.EntryObject is MerchantCardRemovalEntry)
						{
							removalAttempted = true;
						}
						if (!(await InvokePurchaseAsync(picked.EntryObject, merchantInventory)))
						{
							adCompletedLoop = true;
							break;
						}
						if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen) || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
						{
							BattleTraceRecorder.SafePrint("[AiTeammate][Shop] Aborting AlphaDefect shop loop after RunGen/RoomGen change.");
							return num > 0;
						}
						num++;
						num2 += picked.Cost;
						MacroTraceRecorder.RecordDecision("P" + p2.NetId, "shop_purchase", adCandLabels, picked.Label, "alphadefect_onnx", adAttr);
						GD.Print(string.Format("[AiTeammate][Flow] shop-resolved owner=P{0} kind={1} source=alphadefect_onnx gold-after={2}", p2.NetId, picked.Label, p2.Gold));
					}
					if (adCompletedLoop)
					{
						return num > 0;
					}
				}
				catch (Exception exAdP2Shop)
				{
					HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p2-shop evaluate fallback: " + exAdP2Shop.GetType().Name + ": " + exAdP2Shop.Message);
				}
			}
			for (int i = 0; i < 8; i++)
			{
				if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen) || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
				{
					break;
				}
				int gold = p2.Gold;
				int num3 = 0;
				bool flag = false;
				CardModel cardModel = null;
				double num4 = 0.0;
				string className = DeckDietPolicy5_192.ClassNameOf(p2);
				int num5 = ((p2.Deck != null && p2.Deck.Cards != null) ? p2.Deck.Cards.Count : 0);
				int basicCount = ((p2.Deck != null && p2.Deck.Cards != null) ? DeckDietPolicy5_192.CountBasicCards(p2.Deck.Cards) : 0);
				if (p2.Deck != null && p2.Deck.Cards != null)
				{
					foreach (CardModel card in p2.Deck.Cards)
					{
						if (card == null)
						{
							continue;
						}
						if (card.Type == CardType.Curse)
						{
							flag = true;
							num3 += 4;
							continue;
						}
						string text = ((card.Id != null) ? card.Id.Entry : "");
						if (DeckDietPolicy5_192.IsBasicStrike(text) || DeckDietPolicy5_192.IsBasicDefend(text))
						{
							num3++;
						}
						double num6 = DeckDietPolicy5_192.RemovalUrgency(card, p2.Deck.Cards, className);
						if (num6 > 0.0)
						{
							num6 += MacroDeepSets5_198.ScoreRemovalMarginalResidual(card, p2, runState) * 0.15;
						}
						if (num6 > num4)
						{
							num4 = num6;
							cardModel = card;
						}
					}
				}
				object obj = null;
				string text2 = "none";
				double num7 = -1.0;
				int num8 = 0;
				string text3 = "none";
				double num9 = -1.0;
				MerchantCardRemovalEntry cardRemovalEntry = merchantInventory.CardRemovalEntry;
				if (ShopCardRemovalEnabled && cardRemovalEntry != null && !cardRemovalEntry.Used && cardRemovalEntry.IsStocked && cardRemovalEntry.Cost <= gold)
				{
					num8++;
					double num10 = ((cardModel != null && num4 > 0.0) ? MacroDeepSets5_198.ScoreRemovalMarginalResidual(cardModel, p2, runState) : 0.0);
					double num11 = DeckDietPolicy5_192.NativeRemovalScore(num5, num4, basicCount) + LearnedValueStore.GetShopRemovalBonus(num5) * 2.0 + num10;
					if (num11 > num9)
					{
						num9 = num11;
						text3 = "remove_card";
					}
					if (cardModel != null && num4 > 0.0 && num11 >= 58.0 && num11 > num7)
					{
						num7 = num11;
						obj = cardRemovalEntry;
						text2 = "remove_card";
					}
				}
				List<MerchantCardEntry> p2ShopCardEntries = new List<MerchantCardEntry>();
				List<CardModel> p2ShopCardModels = new List<CardModel>();
				IReadOnlyList<MerchantCardEntry>[] array = new IReadOnlyList<MerchantCardEntry>[2] { merchantInventory.CharacterCardEntries, merchantInventory.ColorlessCardEntries };
				foreach (IReadOnlyList<MerchantCardEntry> readOnlyList in array)
				{
					if (readOnlyList == null)
					{
						continue;
					}
					for (int k = 0; k < readOnlyList.Count; k++)
					{
						MerchantCardEntry merchantCardEntry = readOnlyList[k];
						if (merchantCardEntry == null || !merchantCardEntry.IsStocked || merchantCardEntry.Cost > gold)
						{
							continue;
						}
						CardModel cardModel2 = ((merchantCardEntry.CreationResult != null) ? merchantCardEntry.CreationResult.Card : null);
						if (cardModel2 != null && !(cardModel2.Id == null))
						{
							p2ShopCardEntries.Add(merchantCardEntry);
							p2ShopCardModels.Add(cardModel2);
						}
					}
				}
				double[] p2CardStatics, p2CardCentered, p2CardDs, p2CardCa;
				double[] p2CardTotals = DeckSynergyEvaluator.ScoreCardScreenCandidates(
					p2ShopCardModels, p2, runState, true,
					out p2CardStatics, out p2CardCentered, out p2CardDs, out p2CardCa);
				if (ModAdaptiveLedger.Enabled && p2CardTotals != null)
				{
					for (int ci = 0; ci < p2ShopCardModels.Count && ci < p2CardTotals.Length; ci++)
					{
						if (ModTextSemanticScorer.IsThirdPartyModEntity(p2ShopCardModels[ci]))
						{
							p2CardTotals[ci] += ModAdaptiveLedger.ScoreModCard(p2ShopCardModels[ci]);
						}
					}
				}
				string chosenShopAttrExtra = null;
				double p2ShopCardMin = DeckSynergyEvaluator.ShopCardMinThreshold();
				for (int ci = 0; ci < p2ShopCardEntries.Count; ci++)
				{
					MerchantCardEntry merchantCardEntry = p2ShopCardEntries[ci];
					CardModel cardModel2 = p2ShopCardModels[ci];
					num8++;
					string text4 = "card:" + cardModel2.Id.Entry;
					double num12 = p2CardTotals[ci];
					if (num12 > num9)
					{
						num9 = num12;
						text3 = text4;
					}
					if (num12 >= p2ShopCardMin && num12 > num7)
					{
						num7 = num12;
						obj = merchantCardEntry;
						text2 = text4;
						int p2DeckSzC = (p2.Deck != null && p2.Deck.Cards != null) ? p2.Deck.Cards.Count : 0;
						chosenShopAttrExtra = MacroTraceRecorder.BuildAttributionFieldsJson(
							p2CardStatics[ci], p2CardCentered[ci], p2CardDs[ci], p2CardCa[ci], p2DeckSzC);
					}
				}
				if (merchantInventory.RelicEntries != null)
				{
					List<MerchantRelicEntry> p2ShopRelEntries = new List<MerchantRelicEntry>();
					List<RelicModel> p2ShopRelModels = new List<RelicModel>();
					for (int l = 0; l < merchantInventory.RelicEntries.Count; l++)
					{
						MerchantRelicEntry merchantRelicEntry = merchantInventory.RelicEntries[l];
						if (merchantRelicEntry == null || !merchantRelicEntry.IsStocked || merchantRelicEntry.Cost > gold)
						{
							continue;
						}
						RelicModel model = merchantRelicEntry.Model;
						if (model == null || model.Id == null)
						{
							continue;
						}
						if (!IsShopRelicSafeForBackgroundPurchase(model))
						{
							GD.Print("[AiTeammate][Flow] shop-native-rl skip unsafe-shop-relic id=" + model.Id);
							continue;
						}
						if (RelicSemanticRegistry.IsVetoedForCoopActor(model, p2, GetRunState(), "shop"))
						{
							BattleTraceRecorder.SafePrint("[AiTeammate][Flow] shop-native-rl skip coop-vetoed-relic id=" + model.Id);
							continue;
						}
						string entry = model.Id.Entry;
						if (!HasRelicById(p2, entry))
						{
							p2ShopRelEntries.Add(merchantRelicEntry);
							p2ShopRelModels.Add(model);
						}
					}
					double[] p2RelStatics, p2RelCentered, p2RelDs, p2RelCa;
					double[] p2RelDrafts = RelicSemanticRegistry.ScoreRelicScreenCandidates(
						p2ShopRelModels, p2, GetRunState(), "shop", true,
						out p2RelStatics, out p2RelCentered, out p2RelDs, out p2RelCa);
					for (int ri = 0; ri < p2ShopRelEntries.Count; ri++)
					{
						MerchantRelicEntry merchantRelicEntry = p2ShopRelEntries[ri];
						RelicModel model = p2ShopRelModels[ri];
						num8++;
						string text4 = "relic:" + model.Id.Entry;
						double num12 = 40.0 + p2RelDrafts[ri] * 0.45;
						if (num12 > num9)
						{
							num9 = num12;
							text3 = text4;
						}
						if (num12 >= 60.0 && num12 > num7)
						{
							num7 = num12;
							obj = merchantRelicEntry;
							text2 = text4;
							int p2DeckSzR = (p2.Deck != null && p2.Deck.Cards != null) ? p2.Deck.Cards.Count : 0;
							chosenShopAttrExtra = MacroTraceRecorder.BuildAttributionFieldsJson(
								p2RelStatics[ri], p2RelCentered[ri], p2RelDs[ri], p2RelCa[ri], p2DeckSzR);
						}
					}
				}
				if (p2.HasOpenPotionSlots && merchantInventory.PotionEntries != null)
				{
					for (int m = 0; m < merchantInventory.PotionEntries.Count; m++)
					{
						MerchantPotionEntry merchantPotionEntry = merchantInventory.PotionEntries[m];
						if (merchantPotionEntry == null || !merchantPotionEntry.IsStocked || merchantPotionEntry.Cost > gold)
						{
							continue;
						}
						PotionModel model2 = merchantPotionEntry.Model;
						if (model2 == null || model2.Id == null)
						{
							continue;
						}
						string entry2 = model2.Id.Entry;
						if (entry2.IndexOf("FOUL_POTION", StringComparison.OrdinalIgnoreCase) < 0)
						{
							num8++;
							string text4 = "potion:" + entry2;
							double num12 = EvaluateShopPotionScore(model2);
							if (num12 > num9)
							{
								num9 = num12;
								text3 = text4;
							}
							if (num12 >= 56.0 && num12 > num7)
							{
								num7 = num12;
								obj = merchantPotionEntry;
								text2 = text4;
							}
						}
					}
				}
				GD.Print(string.Format("[AiTeammate][Shop] shop-inventory-scan owner=P{0} room={1} gold={2} candidates={3} best={4}({5:F1})", (p2 != null) ? p2.NetId : 0uL, roomId ?? "0", gold, num8, text3, num9));
				if (obj == null)
				{
					break;
				}
				int gold2 = p2.Gold;
				if (text2 == "remove_card")
				{
					LastShopRemovalTargetCardId = ((cardModel != null && cardModel.Id != null) ? cardModel.Id.ToString() : null);
					BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][Draft] shop-removal-priority deck-size={0} target={1} urgency={2:F1} ds_delta={3:F2} source=native", num5, LastShopRemovalTargetCardId ?? "unknown", num4, MacroDeepSets5_198.LastRemovalDelta));
				}
				if (!(await InvokePurchaseAsync(obj, merchantInventory)))
				{
					break;
				}
				if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen) || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
				{
					BattleTraceRecorder.SafePrint("[AiTeammate][Shop] Aborting native RL shop loop after RunGen/RoomGen change.");
					break;
				}
				num++;
				num2 += Math.Max(0, gold2 - p2.Gold);
				if (text2 == "remove_card")
				{
					_lastNativeShopRemoved++;
				}
				else if (text2.StartsWith("relic:", StringComparison.Ordinal))
				{
					_lastNativeShopRelics++;
				}
				else if (text2.StartsWith("card:", StringComparison.Ordinal))
				{
					_lastNativeShopCards++;
				}
				else if (text2.StartsWith("potion:", StringComparison.Ordinal))
				{
					_lastNativeShopPotions++;
				}
				string shopAttrExtra = chosenShopAttrExtra;
				MacroTraceRecorder.RecordDecision("P2", "shop_purchase", new string[1] { text2 }, text2, "macro_rl", shopAttrExtra);
				LearnedValueStore.RecordRunMacroDecision("shop", text2, floor);
				GD.Print(string.Format("[AiTeammate][Shop] shop-resolved owner=P2 item={0} score={1:F1} gold-after={2} source=native_rl", text2, num7, p2.Gold));
			}
			return num > 0;
		}

		public static async Task<bool> TryAutoShopP2Async(Player p2, object explicitInventory = null)
		{
			try
			{
				if (p2 == null || (!AutoShopEnabled && !ShopCardRemovalEnabled) || p2.Gold < 25)
				{
					return false;
				}
				int capturedRunGen = ReloadGenerationWatchdog5_262.RunGen;
				int capturedRoomGen = ReloadGenerationWatchdog5_262.RoomGen;
				object obj = ((RunManager.Instance != null) ? RunManager.Instance.DebugOnlyGetState() : null);
				object obj2 = null;
				if (obj != null)
				{
					PropertyInfo property = obj.GetType().GetProperty("CurrentRoom", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					obj2 = ((property != null) ? property.GetValue(obj, null) : null);
				}
				if (explicitInventory == null && (obj2 == null || obj2.GetType().Name.IndexOf("MerchantRoom", StringComparison.OrdinalIgnoreCase) < 0))
				{
					return false;
				}
				string text = ResolveMerchantVisitIdFromObjects(obj, obj2 != null ? obj2 : (object)p2);
				object obj4 = explicitInventory;
				if (obj4 == null && obj2 != null)
				{
					obj4 = GetOrCreateP2MerchantInventory(obj2, p2, text);
				}
				if (obj4 == null && obj2 != null)
				{
					PropertyInfo property3 = obj2.GetType().GetProperty("Inventories", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					IEnumerable enumerable = ((property3 != null) ? (property3.GetValue(obj2, null) as IEnumerable) : null);
					if (enumerable != null)
					{
						foreach (object item2 in enumerable)
						{
							object member = GetMember(item2, "Player");
							if (member is Player && ((Player)member).NetId == p2.NetId)
							{
								obj4 = item2;
								break;
							}
						}
					}
				}
				if (obj4 == null)
				{
					return false;
				}
				string text2 = CurrentRunGeneration();
				string item = text2 + "|room=" + text + "|p" + p2.NetId + "|tryautoshop";
				if (HandledShopVisits.Contains(item))
				{
					return false;
				}
				HandledShopVisits.Add(item);
				int gold = p2.Gold;
				GD.Print(string.Format("[AiTeammate][Flow] shop-offer owner=P{0} gold-before={1}", p2.NetId, gold));
				int num = Math.Min(150, Math.Max(0, gold) * 35 / 100);
				List<P2ShopPlanItem> list = null;
				string text3 = null;
				if (TurnCoordinator.IsPureNativeMode())
				{
					text3 = "pure-native-mode";
				}
				else
				{
					try
					{
						list = ComputeP2ShopPlan(p2, obj4);
					}
					catch (Exception ex)
					{
						text3 = ex.Message;
					}
				}
				if (list == null)
				{
					GD.Print(string.Format("[AiTeammate][Flow] shop-native-rl reason={0}", text3 ?? "no-plan"));
					if (await ExecuteP2NativeShopLoopAsync(p2, obj4, text, capturedRunGen, capturedRoomGen))
					{
						return true;
					}
				}
				Player player;
				if (list != null)
				{
					player = GetPlayer1();
					int[] planRes = await ExecuteShopPlanLoopAsync(player, p2, null, obj4, list, HasRelicById, text2, text, capturedRunGen, capturedRoomGen);
					int boughtCount = planRes[0];
					int spentGold = planRes[1];
					if (boughtCount > 0)
					{
						GD.Print(string.Format("[AiTeammate][Flow] shop-purchase-summary bought={0} spent={1} gold-after={2} reason=core", boughtCount, spentGold, p2.Gold));
						return true;
					}
					GD.Print(string.Format("[AiTeammate][Flow] shop-purchase-summary bought=0 reason=core-no-positive-net reserve={0}", num));
					return false;
				}
				GD.Print(string.Format("[AiTeammate][Flow] shop-core-fallback reason={0}", text3 ?? "no-plan"));
				bool result = false;
				int num2 = 0;
				int num3 = 0;
				player = GetPlayer1();
				foreach (object item3 in EnumerateEntries(obj4))
				{
					if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen) || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen)) return result;
					string name = item3.GetType().Name;
					int num4 = ReadInt(item3, "Cost", int.MaxValue);
					if (name.IndexOf("Removal", StringComparison.OrdinalIgnoreCase) >= 0 && ReadBool(item3, "IsStocked", true) && !ReadBool(item3, "Used", false) && p2.Gold - num4 >= 25 && (await InvokePurchaseAsync(item3, obj4)))
					{
						result = true;
						num2++;
						num3 += num4;
						GD.Print("[AiTeammate][Flow] shop-resolved kind=shop-removal gold-after=" + p2.Gold);
						break;
					}
				}
				foreach (object item4 in EnumerateEntries(obj4))
				{
					if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen) || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen)) return result;
					string name = item4.GetType().Name;
					int num4 = ReadInt(item4, "Cost", int.MaxValue);
					if (name.IndexOf("Relic", StringComparison.OrdinalIgnoreCase) >= 0 && ReadBool(item4, "IsStocked", true) && p2.Gold - num4 >= 25)
					{
						object member2 = GetMember(item4, "Model");
						if (member2 == null || !IsShopRelicSafeForBackgroundPurchase(member2 as RelicModel))
						{
							GD.Print("[AiTeammate][Flow] shop-core-fallback skip unsafe-shop-relic");
							continue;
						}
						object obj5 = ((member2 != null) ? GetMember(member2, "Id") : null);
						string text4 = ((obj5 != null) ? obj5.ToString() : null);
						if ((string.IsNullOrEmpty(text4) || (!HasRelicById(player, text4) && !HasRelicById(p2, text4))) && (await InvokePurchaseAsync(item4, obj4)))
						{
							result = true;
							num2++;
							num3 += num4;
							GD.Print("[AiTeammate][Flow] shop-resolved kind=relic gold-after=" + p2.Gold);
							break;
						}
					}
				}
				foreach (object item5 in EnumerateEntries(obj4))
				{
					if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen) || !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen)) return result;
					string name = item5.GetType().Name;
					int num4 = ReadInt(item5, "Cost", int.MaxValue);
					if (name.IndexOf("CardEntry", StringComparison.OrdinalIgnoreCase) >= 0 && ReadBool(item5, "IsStocked", true) && p2.Gold - num4 >= 25 && (await InvokePurchaseAsync(item5, obj4)))
					{
						result = true;
						num2++;
						num3 += num4;
						GD.Print("[AiTeammate][Flow] shop-resolved kind=card gold-after=" + p2.Gold);
						break;
					}
				}
				GD.Print(string.Format("[AiTeammate][Flow] shop-purchase-summary bought={0} spent={1} gold-after={2} reason=fallback", num2, num3, p2.Gold));
				return result;
			}
			catch (Exception ex2)
			{
				GD.PrintErr("[AiTeammate][Flow] shop fail-open: " + ex2);
				return false;
			}
		}

		public static object GetMember(object o, string n)
		{
			if (o == null)
			{
				return null;
			}
			PropertyInfo property = o.GetType().GetProperty(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (property != null)
			{
				try
				{
					return property.GetValue(o, null);
				}
				catch
				{
				}
			}
			FieldInfo field = o.GetType().GetField(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (field != null)
			{
				try
				{
					return field.GetValue(o);
				}
				catch
				{
				}
			}
			return null;
		}

		public static int ReadInt(object o, string n, int d)
		{
			try
			{
				return Convert.ToInt32(GetMember(o, n));
			}
			catch
			{
				return d;
			}
		}

		public static bool ReadBool(object o, string n, bool d)
		{
			try
			{
				return Convert.ToBoolean(GetMember(o, n));
			}
			catch
			{
				return d;
			}
		}

		public static IEnumerable<object> EnumerateEntries(object inv)
		{
			if (inv == null)
			{
				yield break;
			}
			PropertyInfo remProp = inv.GetType().GetProperty("CardRemovalEntry", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			if (remProp != null)
			{
				object rem = null;
				try
				{
					rem = remProp.GetValue(inv, null);
				}
				catch
				{
				}
				if (rem != null)
				{
					yield return rem;
				}
			}
			try
			{
				PropertyInfo[] properties = inv.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				foreach (PropertyInfo p in properties)
				{
					if (!typeof(IEnumerable).IsAssignableFrom(p.PropertyType) || p.PropertyType == typeof(string))
					{
						continue;
					}
					IEnumerable e = null;
					try
					{
						e = p.GetValue(inv, null) as IEnumerable;
					}
					catch
					{
					}
					if (e == null)
					{
						continue;
					}
					foreach (object x in e)
					{
						if (x != null && x.GetType().Name.IndexOf("Merchant", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							yield return x;
						}
					}
				}
			}
			finally
			{
			}
		}

		private static MethodInfo FindPurchaseMethod(Type entryType, string methodName)
		{
			if (entryType == null || string.IsNullOrEmpty(methodName))
			{
				return null;
			}
			MethodInfo result = null;
			int num = -1;
			MethodInfo[] methods = entryType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			foreach (MethodInfo methodInfo in methods)
			{
				if (string.Equals(methodInfo.Name, methodName, StringComparison.Ordinal))
				{
					int num2 = methodInfo.GetParameters().Length;
					if (num2 > num)
					{
						num = num2;
						result = methodInfo;
					}
				}
			}
			return result;
		}

		public static async Task<bool> TryPurchaseEntryAsync(MerchantEntry entry, MerchantInventory inventory, bool ignoreCost, bool cancelable = false)
		{
			if (entry == null || inventory == null)
			{
				return false;
			}
			try
			{
				MerchantCardRemovalEntry removal = entry as MerchantCardRemovalEntry;
				if (removal != null && !cancelable)
				{
					try
					{
						removal.SetPurchaseUncancelable();
					}
					catch
					{
					}
				}
				MethodInfo i = FindPurchaseMethod(entry.GetType(), "OnTryPurchaseUnsynchronized") ?? FindPurchaseMethod(entry.GetType(), "OnTryPurchaseWrapper") ?? FindPurchaseMethod(entry.GetType(), "OnTryPurchaseInternal") ?? FindPurchaseMethod(entry.GetType(), "OnTryPurchase");
				if (i != null)
				{
					ParameterInfo[] ps = i.GetParameters();
					object[] args = new object[ps.Length];
					int boolIdx = 0;
					for (int j = 0; j < ps.Length; j++)
					{
						if (ps[j].ParameterType == typeof(bool))
						{
							args[j] = ((boolIdx == 0) ? ignoreCost : cancelable);
							boolIdx++;
						}
						else if (ps[j].ParameterType.IsAssignableFrom(inventory.GetType()))
						{
							args[j] = inventory;
						}
						else
						{
							args[j] = null;
						}
					}
					object res = i.Invoke(entry, args);
					Task<bool> tb = res as Task<bool>;
					if (tb != null)
					{
						if (tb.IsCompleted) return await tb;
						Task winB = await Task.WhenAny(tb, Task.Delay(5000));
						if (winB != tb)
						{
							ObserveUnawaitedTask(tb);
							ForceResolveShopPurchaseTimeout(inventory, "TryPurchaseEntryAsync-Task<bool>");
							return false;
						}
						return await tb;
					}
					Task t = res as Task;
					if (t != null)
					{
						if (t.IsCompleted) { await t; return true; }
						Task winV = await Task.WhenAny(t, Task.Delay(5000));
						if (winV != t)
						{
							ObserveUnawaitedTask(t);
							ForceResolveShopPurchaseTimeout(inventory, "TryPurchaseEntryAsync-Task");
							return false;
						}
						await t;
						return true;
					}
					if (res is bool)
					{
						return (bool)res;
					}
					return false;
				}
				Task<bool> directTask = entry.OnTryPurchaseUnsynchronized(inventory, ignoreCost);
				if (directTask == null) return false;
				if (directTask.IsCompleted) return await directTask;
				Task winD = await Task.WhenAny(directTask, Task.Delay(5000));
				if (winD != directTask)
				{
					ObserveUnawaitedTask(directTask);
					ForceResolveShopPurchaseTimeout(inventory, "OnTryPurchaseUnsynchronized");
					return false;
				}
				return await directTask;
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] TryPurchaseEntryAsync exception: " + ex);
				return false;
			}
		}

		private static object InvokePurchaseRaw(object e, object inv, bool wrapper, out bool methodFound)
		{
			methodFound = false;
			if (e == null) return null;
			Type type = e.GetType();
			MethodInfo methodInfo = FindPurchaseMethod(type, "OnTryPurchaseUnsynchronized");
			if (methodInfo == null) methodInfo = FindPurchaseMethod(type, "OnTryPurchaseWrapper");
			if (methodInfo == null) methodInfo = FindPurchaseMethod(type, "OnTryPurchaseInternal");
			if (methodInfo == null) methodInfo = FindPurchaseMethod(type, "OnTryPurchase");
			if (methodInfo == null) return null;

			methodFound = true;
			ParameterInfo[] parameters = methodInfo.GetParameters();
			object[] array = new object[parameters.Length];
			for (int i = 0; i < parameters.Length; i++)
			{
				if (parameters[i].ParameterType == typeof(bool))
				{
					array[i] = false;
				}
				else if (inv != null && parameters[i].ParameterType.IsAssignableFrom(inv.GetType()))
				{
					array[i] = inv;
				}
				else
				{
					array[i] = null;
				}
			}
			return methodInfo.Invoke(e, array);
		}

		private static void ObserveUnawaitedTask(Task t)
		{
			if (t == null) return;
			try
			{
				t.ContinueWith(delegate(Task completed)
				{
					try
					{
						// M2.12: previously a dead assignment -> the abandoned purchase task's exception was
						// swallowed silently. Print it for real so a stuck CardSelectCmd is diagnosable.
						if (completed != null && completed.IsFaulted && completed.Exception != null)
						{
							// Runs on the completing thread (ExecuteSynchronously), so never touch Godot
							// directly here: SafePrintErr falls back to Console when the engine is not ready.
							BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] abandoned-task-faulted: " + completed.Exception.ToString());
						}
					}
					catch { }
				}, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] abandoned-task-observe-failed: " + ex.Message);
			}
		}

		/// <summary>
		/// M2.12 T2.1: a 5s purchase timeout must never "abandon and forget". Converge every managed
		/// bot's pending choice and, if MerchantInventory._purchaseInFlight is still latched by the
		/// abandoned task, release it so later purchases in this shop are not dead-locked forever.
		/// Reached from an await resume point, so it never touches Godot on the calling thread: all
		/// live-state work is marshalled to the main thread with CallDeferred.
		/// </summary>
		private static void ForceResolveShopPurchaseTimeout(object inventory, string source)
		{
			try
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] shop-purchase-timeout -> forced-resolve source=" + (source ?? "unknown"));
				if (!LocalDuoHost.IsGodotNativeLoaded())
				{
					// Offline harness / probe process: there is no live shop state to converge.
					return;
				}
				object inventoryRef = inventory;
				Callable.From(delegate
				{
					try
					{
						ResolveAllPendingManagedBotChoices("shop-purchase-timeout");
						ReleaseMerchantPurchaseInFlight(inventoryRef);
					}
					catch (Exception ex)
					{
						BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] shop-purchase-timeout forced-resolve exception: " + ex.Message);
					}
				}).CallDeferred();
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] shop-purchase-timeout schedule failed: " + ex.Message);
			}
		}

		public static bool ReleaseMerchantPurchaseInFlight(object inventory)
		{
			MerchantInventory merchantInventory = inventory as MerchantInventory;
			if (merchantInventory == null)
			{
				return false;
			}
			try
			{
				FieldInfo field = AccessTools.Field(typeof(MerchantInventory), "_purchaseInFlight");
				if (field == null)
				{
					return false;
				}
				object raw = field.GetValue(merchantInventory);
				bool inFlight = raw is bool && (bool)raw;
				if (!inFlight)
				{
					return false;
				}
				MethodInfo endPurchase = AccessTools.Method(typeof(MerchantInventory), "EndPurchase", new Type[0]);
				if (endPurchase != null)
				{
					endPurchase.Invoke(merchantInventory, null);
				}
				else
				{
					field.SetValue(merchantInventory, false);
				}
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] shop-purchase-inflight-released (abandoned task left it latched)");
				return true;
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] shop-purchase-inflight-release exception: " + ex.Message);
				return false;
			}
		}

		public static async Task<bool> InvokePurchaseAsync(object e, object inv, bool wrapper = true)
		{
			try
			{
				// M2 Hybrid Room: route bot shop purchases via MerchantEntryPurchasedMessage -> OnPacketReceived
				// so remote real clients synchronize stock, gold, and any follow-up card removal choices.
				MerchantEntry me = e as MerchantEntry;
				if (me != null && me.Player != null && HybridRoomRoster.IsHybridRealMultiplayerBot(me.Player.NetId) && me.Id.HasValue)
				{
					NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
					if (hostSvc != null && hostSvc.IsConnected)
					{
						if (!me.IsStocked || !me.EnoughGold) return false;
						var msg = new MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.MerchantEntryPurchasedMessage();
						msg.Location = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
						msg.id = me.Id.Value;
						if (HybridVirtualPeerPump.EnqueueBotMessageToHost(hostSvc, me.Player.NetId, msg, "ShopPurchase"))
						{
							for (int w = 0; w < 120; w++)
							{
								await Task.Delay(25);
								MerchantCardRemovalEntry remEntry = me as MerchantCardRemovalEntry;
								if (!me.IsStocked || (remEntry != null && remEntry.Used)) return true;
							}
							MerchantCardRemovalEntry remEntryFinal = me as MerchantCardRemovalEntry;
							return !me.IsStocked || (remEntryFinal != null && remEntryFinal.Used);
						}
					}
				}
				bool found;
				object obj = InvokePurchaseRaw(e, inv, wrapper, out found);
				if (!found) return false;

				Task<bool> taskBool = obj as Task<bool>;
				if (taskBool != null)
				{
					if (taskBool.IsCompleted) return await taskBool;
					Task winner = await Task.WhenAny(taskBool, Task.Delay(5000));
					if (winner != taskBool)
					{
						ObserveUnawaitedTask(taskBool);
						ForceResolveShopPurchaseTimeout(inv, "InvokePurchaseAsync-Task<bool>");
						return false;
					}
					return await taskBool;
				}

				Task taskVoid = obj as Task;
				if (taskVoid != null)
				{
					if (taskVoid.IsCompleted) { await taskVoid; return true; }
					Task winnerVoid = await Task.WhenAny(taskVoid, Task.Delay(5000));
					if (winnerVoid != taskVoid)
					{
						ObserveUnawaitedTask(taskVoid);
						ForceResolveShopPurchaseTimeout(inv, "InvokePurchaseAsync-Task");
						return false;
					}
					await taskVoid;
					return true;
				}

				if (obj is bool) return (bool)obj;
				return true;
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] InvokePurchaseAsync fail-open: " + ex.Message);
				return false;
			}
		}

		public static bool InvokePurchase(object e, object inv, bool wrapper = true)
		{
			try
			{
				MerchantEntry hybridMe = e as MerchantEntry;
				if (hybridMe != null && hybridMe.Player != null && HybridRoomRoster.IsHybridRealMultiplayerBot(hybridMe.Player.NetId))
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] Blocked sync InvokePurchase for hybrid bot (must use InvokePurchaseAsync)");
					return false;
				}
				bool found;
				object obj = InvokePurchaseRaw(e, inv, wrapper, out found);
				if (!found) return false;

				Task<bool> task = obj as Task<bool>;
				if (task != null)
				{
					if (task.IsCompleted)
					{
						if (task.IsFaulted || task.IsCanceled)
						{
							ObserveUnawaitedTask(task);
							return false;
						}
						return task.Result;
					}
					ObserveUnawaitedTask(task);
					BattleTraceRecorder.SafePrint("[AiTeammate][Shop] sync-invoke-noncompleted-task kind=Task<bool>");
					return true;
				}
				Task task2 = obj as Task;
				if (task2 != null)
				{
					if (task2.IsCompleted)
					{
						if (task2.IsFaulted || task2.IsCanceled)
						{
							ObserveUnawaitedTask(task2);
							return false;
						}
						return true;
					}
					ObserveUnawaitedTask(task2);
					BattleTraceRecorder.SafePrint("[AiTeammate][Shop] sync-invoke-noncompleted-task kind=Task");
					return true;
				}
				if (obj is bool) return (bool)obj;
				return true;
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] shop purchase fail-open: " + ex.Message);
				return false;
			}
		}

		public static bool EvaluateShopRemoval(Player p2, out CardModel cardToRemove, out string source)
		{
			cardToRemove = null;
			source = "fallback";
			if (p2 == null || p2.Deck == null || p2.Deck.Cards == null)
			{
				return false;
			}
			if (!ShopCardRemovalEnabled)
			{
				return false;
			}
			if (p2.Gold < 150 || p2.Deck.Cards.Count < 20 || HasPurchasedShopRemovalThisRoom)
			{
				return false;
			}
			foreach (CardModel card in p2.Deck.Cards)
			{
				string text = card.Id.ToString().ToLowerInvariant();
				if (text.Contains("strike"))
				{
					cardToRemove = card;
					break;
				}
			}
			if (cardToRemove != null)
			{
				source = "fallback";
				return true;
			}
			return false;
		}

		public static async void TryAutoClaimP2Rewards(NRewardsScreen screen)
		{
			try
			{
				if (screen == null || !screen.IsInsideTree())
				{
					return;
				}
				if (!TurnCoordinator.CheckAndRecoverRunIdentity("TryAutoClaimP2Rewards"))
				{
					GD.Print("[AiTeammate][Flow] p2-reward-claim-blocked reason=identity-drift-recovering-to-p1");
					return;
				}
				Player p2 = GetPlayer2();
				if (p2 == null)
				{
					return;
				}
				FieldInfo btnField = AccessTools.Field(typeof(NRewardsScreen), "_rewardButtons");
				IList buttons = ((btnField != null) ? (btnField.GetValue(screen) as IList) : null);
				if (buttons == null || buttons.Count == 0)
				{
					return;
				}
				List<object> p2Buttons = new List<object>();
				List<string> p2Fingerprints = new List<string>();
				for (int j = 0; j < buttons.Count; j++)
				{
					object obj = buttons[j];
					if (obj == null)
					{
						continue;
					}
					PropertyInfo propertyInfo = AccessTools.Property(obj.GetType(), "Reward");
					object obj2 = ((propertyInfo != null) ? propertyInfo.GetValue(obj, null) : null);
					if (obj2 == null)
					{
						continue;
					}
					CardReward cardReward = obj2 as CardReward;
					if (cardReward != null)
					{
						RewardBackendFlow.EnqueuePendingCardReward(cardReward);
						if (!AutoCardRewardEnabled)
						{
							continue;
						}
					}
					PropertyInfo propertyInfo2 = AccessTools.Property(obj2.GetType(), "Player");
					Player player = ((propertyInfo2 != null) ? (propertyInfo2.GetValue(obj2, null) as Player) : null);
					if (player != null && player.NetId == p2.NetId)
					{
						p2Buttons.Add(obj);
						NRewardButton nRewardButton = obj as NRewardButton;
						if (nRewardButton != null && obj2 is PotionReward)
						{
							FormatP2PotionRewardButton(nRewardButton);
						}
						p2Fingerprints.Add(RewardFingerprint(obj2) + " instance=" + RuntimeHelpers.GetHashCode(obj2));
					}
				}
				if (p2Buttons.Count <= 0)
				{
					return;
				}
				int potionButtonCount = 0;
				for (int j = 0; j < p2Buttons.Count; j++)
				{
					if (GetMember(p2Buttons[j], "Reward") is PotionReward)
					{
						potionButtonCount++;
					}
				}
				if (potionButtonCount > 0 && potionButtonCount < p2Buttons.Count)
				{
					List<object> list = new List<object>(p2Buttons.Count);
					List<string> list2 = new List<string>(p2Fingerprints.Count);
					for (int j = 0; j < p2Buttons.Count; j++)
					{
						if (!(GetMember(p2Buttons[j], "Reward") is PotionReward))
						{
							list.Add(p2Buttons[j]);
							list2.Add(p2Fingerprints[j]);
						}
					}
					for (int j = 0; j < p2Buttons.Count; j++)
					{
						if (GetMember(p2Buttons[j], "Reward") is PotionReward)
						{
							list.Add(p2Buttons[j]);
							list2.Add(p2Fingerprints[j]);
						}
					}
					p2Buttons = list;
					p2Fingerprints = list2;
					GD.Print(string.Format("[AiTeammate][Flow] reward-claim-order potions-last reordered=True total={0} potions={1}", p2Buttons.Count, potionButtonCount));
				}
				GD.Print(string.Format("[AiTeammate][Flow] Auto-claiming {0} P2 rewards serially (native backend)...", p2Buttons.Count));
				for (int i = 0; i < p2Buttons.Count; i++)
				{
					object b = p2Buttons[i];
					if (!AutopilotFuse.TryBeginOffer("reward-claim", p2Fingerprints[i]))
					{
						GD.Print("[AiTeammate][Flow] TryAutoClaimP2Rewards blocked by fuse: " + p2Fingerprints[i]);
						continue;
					}
					object reward = GetMember(b, "Reward");
					MethodInfo onRelease = AccessTools.Method(b.GetType(), "OnRelease");
					if (onRelease == null)
					{
						GD.PrintErr("[AiTeammate][Flow] reward-claim-paused reason=OnRelease-unavailable fingerprint=" + p2Fingerprints[i]);
						continue;
					}
					PotionReward p2PotReward = reward as PotionReward;
					if (p2PotReward != null)
					{
						ulong p2NetId = TurnCoordinator.GetPlayer2NetId();
						ulong rewardOwner = ((p2PotReward.Player != null) ? p2PotReward.Player.NetId : 0);
						if (p2PotReward.Player == null || rewardOwner != p2NetId)
						{
							GD.PrintErr(string.Format("[AiTeammate][Flow] potion-reward-owner-mismatch-blocked rewardOwner={0} expected={1}", rewardOwner, p2NetId));
							continue;
						}
						EnsureP1PotionUiBound("before-p2-potion-claim");
						int slotCount = p2.MaxPotionCount;
						int occupiedCount = 0;
						if (p2.PotionSlots != null)
						{
							slotCount = p2.PotionSlots.Count;
							for (int k = 0; k < p2.PotionSlots.Count; k++)
							{
								if (p2.PotionSlots[k] != null)
								{
									occupiedCount++;
								}
							}
						}
						else if (p2.Potions != null)
						{
							foreach (PotionModel potion in p2.Potions)
							{
								if (potion != null)
								{
									occupiedCount++;
								}
							}
						}
						int openSlot = Math.Max(0, slotCount - occupiedCount);
						string occupiedIds = ((p2.PotionSlots != null) ? string.Join(",", from p in p2.PotionSlots
							where p != null
							select (p.Id != null) ? p.Id.ToString() : "unknown") : "");
						string potId = ((p2PotReward.Potion != null && p2PotReward.Potion.Id != null) ? p2PotReward.Potion.Id.ToString() : "unknown");
						GD.Print(string.Format("[AiTeammate][Flow] potion-slots owner=P2 slot-count={0} occupied-count={1} open-slot={2}", slotCount, occupiedCount, openSlot));
						GD.Print(string.Format("[AiTeammate][Flow] potion-reward-offer owner=P2 potion={0} open-slot={1}", potId, openSlot));
						GD.Print(string.Format("[AiTeammate][Flow] potion-reward-inventory-check rewardOwner=P2 ids=[{0}] open={1} slot-count={2} newPotion={3}", occupiedIds, openSlot, slotCount, potId));
						GD.Print(string.Format("[AiTeammate][Flow] potion-reward-route owner=P2 rewardPotion={0} visiblePotionOwner=P1 p2PotionIds=[{1}] p2Open={2}", potId, occupiedIds, openSlot));
						await TryExecuteP2PotionReplacement(p2PotReward, b as NRewardButton);
						EnsureP1PotionUiBound("after-p2-potion-replacement");
						AutopilotFuse.MarkResolved("reward-claim", p2Fingerprints[i]);
						lock (RewardGateSync)
						{
							if (reward != null)
							{
								RewardSelectionWaiters.Remove(reward);
							}
						}
						continue;
					}
					CardReward p2CardReward = reward as CardReward;
					if (p2CardReward != null)
					{
						if (!AutoCardRewardEnabled)
						{
							GD.Print("[AiTeammate][Flow] p2-card-reward-auto-disabled native-manual=true");
							continue;
						}
						string rSrc = RewardBackendFlow.DetermineRewardSource(p2CardReward);
						bool claimedCard = await RewardBackendFlow.ClaimP2CardRewardBackend(p2CardReward, b as NRewardButton, rSrc);
						AutopilotFuse.MarkResolved("reward-claim", p2Fingerprints[i]);
						lock (RewardGateSync)
						{
							if (reward != null)
							{
								RewardSelectionWaiters.Remove(reward);
							}
						}
						if (!claimedCard)
						{
							GD.PrintErr("[AiTeammate][Flow] reward-claim-paused reason=card-backend-claim-failed fingerprint=" + p2Fingerprints[i]);
							break;
						}
						continue;
					}
					try
					{
						Task<bool> completed = WaitForRewardSelection(reward);
						GD.Print("[AiTeammate][Flow] reward-selection-start owner=P2 type=" + ((reward != null) ? reward.GetType().Name : "unknown") + " fingerprint=" + p2Fingerprints[i]);
						onRelease.Invoke(b, null);
						if (!(await completed))
						{
							if (p2PotReward != null)
							{
								string arg = ((p2PotReward.Potion != null && p2PotReward.Potion.Id != null) ? p2PotReward.Potion.Id.ToString() : "unknown");
								GD.PrintErr(string.Format("[AiTeammate][Flow] potion-reward-failed reason=procure-rejected owner=P2 potion={0}", arg));
							}
							GD.PrintErr("[AiTeammate][Flow] reward-claim-paused reason=backend-not-confirmed fingerprint=" + p2Fingerprints[i]);
							break;
						}
						if (p2PotReward != null)
						{
							bool flag = p2.PotionSlots != null && p2.PotionSlots.Any((PotionModel p) => p != null && (p == p2PotReward.Potion || (p.Id != null && p2PotReward.Potion != null && p.Id.Equals(p2PotReward.Potion.Id))));
							string arg = ((p2PotReward.Potion != null && p2PotReward.Potion.Id != null) ? p2PotReward.Potion.Id.ToString() : "unknown");
							if (flag)
							{
								GD.Print(string.Format("[AiTeammate][Flow] potion-reward-applied owner=P2 inventoryConfirmed=true potion={0}", arg));
								TryAutoDrinkFreeSlotPotions(p2, "potion-reward-claim");
								GD.Print(string.Format("[AiTeammate][Flow] p2-potion-claim-terminal owner=P2 potion={0} state=claimed inventoryConfirmed=true", arg));
							}
							EnsureP1PotionUiBound("after-p2-potion-claim");
						}
						AutopilotFuse.MarkResolved("reward-claim", p2Fingerprints[i]);
					}
					catch (Exception ex)
					{
						GD.PrintErr("[AiTeammate][Flow] reward button invoke/wait failed: " + ex);
						break;
					}
				}
			}
			catch (Exception ex2)
			{
				GD.PrintErr("[AiTeammate][Flow] TryAutoClaimP2Rewards exception: " + ex2);
			}
			finally
			{
				try
				{
					if (TurnCoordinator.IsInEventRoom() || !TurnCoordinator.IsInCombat())
					{
						ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
						ulong num = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
						if (player1NetId != 0 && num != player1NetId)
						{
							TurnFlowPatches.SwitchControlToPlayer(player1NetId, "wakuu-p1-restore:event-rewards-claimed", false);
							GD.Print("[AiTeammate][Flow] Restored control to P1 after claiming P2 rewards (source=event-rewards-claimed)");
						}
					}
				}
				catch
				{
				}
			}
		}

		public static string RewardFingerprint(object reward)
		{
			try
			{
				string name = reward.GetType().Name;
				CardReward cardReward = reward as CardReward;
				if (cardReward != null && cardReward.Cards != null)
				{
					List<string> list = new List<string>();
					foreach (CardModel card in cardReward.Cards)
					{
						if (card != null)
						{
							list.Add(card.Id.ToString());
						}
					}
					return name + ":" + string.Join(",", list.ToArray());
				}
				string[] array = new string[6] { "Amount", "Gold", "GoldAmount", "Potion", "PotionId", "Relic" };
				for (int i = 0; i < array.Length; i++)
				{
					PropertyInfo propertyInfo = AccessTools.Property(reward.GetType(), array[i]);
					if (propertyInfo != null)
					{
						object value = propertyInfo.GetValue(reward, null);
						if (value != null)
						{
							return name + ":" + value;
						}
					}
				}
				return name;
			}
			catch
			{
				return (reward != null) ? reward.GetType().Name : "unknown";
			}
		}

		private static Node FindSceneNodeRecursive(Node root, Type targetType)
		{
			if (root == null)
			{
				return null;
			}
			if (targetType.IsInstanceOfType(root))
			{
				return root;
			}
			int childCount = root.GetChildCount();
			for (int i = 0; i < childCount; i++)
			{
				Node child = root.GetChild(i);
				Node node = FindSceneNodeRecursive(child, targetType);
				if (node != null)
				{
					return node;
				}
			}
			return null;
		}

		public static Node FindSceneNodeOfType(Type targetType)
		{
			try
			{
				SceneTree sceneTree = Engine.GetMainLoop() as SceneTree;
				if (sceneTree == null || sceneTree.Root == null)
				{
					return null;
				}
				return FindSceneNodeRecursive(sceneTree.Root, targetType);
			}
			catch
			{
			}
			return null;
		}

		public static void ResolveOrClearP2ChoiceOverlays(string source)
		{
			try
			{
				Player player = GetPlayer2();
				if (player == null)
				{
					return;
				}
				int num = 0;
				Node node = FindSceneNodeOfType(typeof(NRewardsScreen));
				NRewardsScreen nRewardsScreen = node as NRewardsScreen;
				if (nRewardsScreen != null && nRewardsScreen.IsInsideTree())
				{
					FieldInfo fieldInfo = AccessTools.Field(typeof(NRewardsScreen), "_rewardButtons");
					IList list = ((fieldInfo != null) ? (fieldInfo.GetValue(nRewardsScreen) as IList) : null);
					if (list != null)
					{
						MethodInfo methodInfo = AccessTools.Method(typeof(NRewardsScreen), "RewardSkippedFrom");
						for (int i = 0; i < list.Count; i++)
						{
							object obj = list[i];
							if (obj == null)
							{
								continue;
							}
							PropertyInfo propertyInfo = AccessTools.Property(obj.GetType(), "Reward");
							object obj2 = ((propertyInfo != null) ? propertyInfo.GetValue(obj, null) : null);
							if (obj2 == null)
							{
								continue;
							}
							PropertyInfo propertyInfo2 = AccessTools.Property(obj2.GetType(), "Player");
							Player player2 = ((propertyInfo2 != null) ? (propertyInfo2.GetValue(obj2, null) as Player) : null);
							if (player2 == null || player2.NetId != player.NetId)
							{
								continue;
							}
							Control control = obj as Control;
							if (methodInfo != null && control != null)
							{
								try
								{
									methodInfo.Invoke(nRewardsScreen, new object[1] { control });
									num++;
									GD.Print("[AiTeammate][Flow] in-combat-choice-fallback-skip source=" + source + " action=reward-skip");
								}
								catch (Exception ex)
								{
									GD.PrintErr("[AiTeammate][Flow] reward-skip invoke failed: " + ex.Message);
								}
							}
						}
					}
				}
				if (ActiveCardRewardPlayerId != 0)
				{
					ActiveCardRewardPlayerId = 0uL;
					num++;
				}
				if (PendingP2RewardOptions != null)
				{
					PendingP2RewardOptions = null;
					num++;
				}
				ActiveCardRewardCircuitOpen = false;
				if (num > 0)
				{
					GD.Print(string.Format("[AiTeammate][Flow] p2-choice-overlay-cleared source={0} actions={1}", source, num));
				}
			}
			catch (Exception ex2)
			{
				GD.PrintErr("[AiTeammate][Flow] ResolveOrClearP2ChoiceOverlays exception: " + ex2);
			}
		}

		public static string GetRestOptionSemantic(object opt)
		{
			if (opt == null)
			{
				return "unknown";
			}
			return GetRestOptionSemanticByName(opt.GetType().Name, SafeOptionId(opt));
		}

		public static string GetRestOptionSemanticByName(string typeName, string optionId)
		{
			string text = "unknown";
			if (!string.IsNullOrEmpty(typeName))
			{
				text = RestSiteDecisionEvaluator.NormalizeKind(typeName);
				if (text == "unknown")
				{
					if (typeName.IndexOf("TokeRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "toke";
					}
					else if (typeName.IndexOf("RecallRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "recall";
					}
					else if (typeName.IndexOf("DigRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "dig";
					}
					else if (typeName.IndexOf("LiftRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "lift";
					}
					else if (typeName.IndexOf("CookRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "cook";
					}
					else if (typeName.IndexOf("HatchRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "hatch";
					}
					else if (typeName.IndexOf("EvolveRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "evolve";
					}
					else if (typeName.IndexOf("KindleRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "kindle";
					}
					else if (typeName.IndexOf("CloneRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "clone";
					}
					else if (typeName.IndexOf("RestoreRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "restore";
					}
					else if (typeName.IndexOf("MendRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "mend";
					}
					else if (typeName.IndexOf("SmithRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "smith";
					}
					else if (typeName.IndexOf("HealRestSiteOption", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						text = "heal";
					}
				}
			}
			if (text != "unknown")
			{
				return text;
			}
			if (!string.IsNullOrEmpty(optionId))
			{
				string text2 = RestSiteDecisionEvaluator.NormalizeKindFromOptionId(optionId);
				if (text2 != "unknown")
				{
					return text2;
				}
			}
			return "unknown";
		}

		private static string SafeOptionId(object opt)
		{
			try
			{
				if (opt == null)
				{
					return null;
				}
				PropertyInfo propertyInfo = AccessTools.Property(opt.GetType(), "OptionId");
				if (propertyInfo == null)
				{
					return null;
				}
				object value = propertyInfo.GetValue(opt, null);
				return (value == null) ? null : value.ToString();
			}
			catch
			{
				return null;
			}
		}

		private static bool SafeStrategistAvailable()
		{
			try
			{
				return FindLiveSpireStrategistAssembly() != null;
			}
			catch
			{
				return false;
			}
		}

		private static void RestProbe(string siteKey, bool available, int nativeOptions, string semantic)
		{
			try
			{
				if (!(_restProbeKey == siteKey))
				{
					_restProbeKey = siteKey;
					GD.Print("[AiTeammate][Flow] rest-strategist-probe siteKey=" + siteKey + " available=" + available + " nativeOptions=" + nativeOptions + " semantic=" + semantic);
				}
			}
			catch
			{
			}
		}

		private static void RestProbeSkipped(string siteKey, string reason)
		{
			try
			{
				if (!(_restSkipKey == siteKey))
				{
					_restSkipKey = siteKey;
					GD.Print("[AiTeammate][Flow] rest-strategist-skipped siteKey=" + siteKey + " reason=" + reason);
				}
			}
			catch
			{
			}
		}

		private static void RestProbeResult(string siteKey, string decision, string reason)
		{
			try
			{
				if (!(_restResultKey == siteKey))
				{
					_restResultKey = siteKey;
					GD.Print("[AiTeammate][Flow] rest-strategist-result siteKey=" + siteKey + " decision=" + decision + " reason=" + reason);
				}
			}
			catch
			{
			}
		}

		private static object FindRestSiteForOption(object synchronizer, object option)
		{
			try
			{
				if (synchronizer == null || option == null)
				{
					return null;
				}
				FieldInfo fieldInfo = AccessTools.Field(synchronizer.GetType(), "_restSites");
				IList list = ((fieldInfo != null) ? (fieldInfo.GetValue(synchronizer) as IList) : null);
				if (list == null)
				{
					return null;
				}
				foreach (object item in list)
				{
					if (item != null)
					{
						FieldInfo fieldInfo2 = AccessTools.Field(item.GetType(), "options");
						IList list2 = ((fieldInfo2 != null) ? (fieldInfo2.GetValue(item) as IList) : null);
						if (list2 != null && list2.Contains(option))
						{
							return item;
						}
					}
				}
			}
			catch
			{
			}
			return null;
		}

		private static object ReadRestSiteCompletionSource(object restSite)
		{
			try
			{
				if (restSite == null)
				{
					return null;
				}
				FieldInfo fieldInfo = AccessTools.Field(restSite.GetType(), "completionTaskSource");
				return (fieldInfo != null) ? fieldInfo.GetValue(restSite) : null;
			}
			catch
			{
				return null;
			}
		}

		private static bool RestSiteCompletionDone(object completionSource)
		{
			try
			{
				Task task = completionSource as Task;
				return task != null && task.IsCompleted;
			}
			catch
			{
				return false;
			}
		}

		private static void ForceCompleteRestSite(object restSite, string reason)
		{
			try
			{
				object obj = ReadRestSiteCompletionSource(restSite);
				if (obj == null || RestSiteCompletionDone(obj))
				{
					return;
				}
				MethodInfo method = obj.GetType().GetMethod("TrySetResult", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
				if (method != null)
				{
					method.Invoke(obj, null);
				}
				else
				{
					MethodInfo method2 = obj.GetType().GetMethod("SetResult", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
					if (method2 != null)
					{
						method2.Invoke(obj, null);
					}
				}
				GD.PrintErr("[AiTeammate][Flow] rest-completion-rescued reason=" + reason + " (forced PlayerRestSite.completionTaskSource; P1 map transition unblocked)");
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] rest-completion-rescue-failed reason=" + reason + " ex=" + ex.Message);
			}
		}

		private static async Task ObserveRestSiteChoiceAsync(Task task, object restSite, string siteKey, bool aiDriven)
		{
			if (task == null)
			{
				return;
			}
			try
			{
				await task;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] rest-choice-task-faulted siteKey=" + siteKey + " ex=" + ex);
				if (RestSiteCompletionSafety.ShouldForceComplete(RestSiteCompletionDone(ReadRestSiteCompletionSource(restSite)), aiDriven, true, false))
				{
					ForceCompleteRestSite(restSite, "choose-option-fault");
				}
			}
		}

		private static async Task RescueRestSiteChoiceAsync(Task task, object restSite, string siteKey, bool aiDriven, int timeoutMs)
		{
			if (task == null || task.IsCompleted)
			{
				return;
			}
			try
			{
				if (!object.ReferenceEquals(await Task.WhenAny(task, Task.Delay(timeoutMs)), task))
				{
					GD.PrintErr("[AiTeammate][Flow] rest-choice-task-timeout siteKey=" + siteKey + " ms=" + timeoutMs);
					if (RestSiteCompletionSafety.ShouldForceComplete(RestSiteCompletionDone(ReadRestSiteCompletionSource(restSite)), aiDriven, false, true))
					{
						ForceCompleteRestSite(restSite, "choose-option-timeout");
					}
				}
			}
			catch
			{
			}
		}

		/// <summary>
		/// #5.297 Task 2 (pure, unit-tested): a semantic mismatch is only worth a retry when the
		/// option we selected is missing/disabled or carries no usable semantic. Otherwise the
		/// validator adopts the option's own canonical semantic and submits in the same iteration.
		/// </summary>
		public static bool ShouldAdoptRestSemanticOnMismatch(bool optionPresent, bool optionEnabled, string actualSemantic)
		{
			if (!optionPresent || !optionEnabled)
			{
				return false;
			}
			if (string.IsNullOrEmpty(actualSemantic))
			{
				return false;
			}
			return !string.Equals(actualSemantic, "unknown", StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>
		/// #5.297 Task 3 (pure, unit-tested): graded last-resort order for a bot campfire pick that
		/// already exhausted its normal attempts. Smith first (#5.274 anti white-sleep), then Heal,
		/// then an explicit room skip - a bot must never be parked on "manual selection".
		/// </summary>
		public static string SelectRestChoiceEmergencyPlan(bool smithAvailable, bool healAvailable)
		{
			if (smithAvailable)
			{
				return "smith";
			}
			if (healAvailable)
			{
				return "heal";
			}
			return "skip";
		}

		/// <summary>#5.297: IsEnabled probe that treats a missing property as "enabled" (vanilla contract).</summary>
		public static bool RestOptionEnabledCompat(object option)
		{
			if (option == null)
			{
				return false;
			}
			try
			{
				PropertyInfo propertyInfo = AccessTools.Property(option.GetType(), "IsEnabled");
				if (propertyInfo == null)
				{
					return true;
				}
				object value = propertyInfo.GetValue(option, null);
				if (value is bool)
				{
					return (bool)value;
				}
				return true;
			}
			catch
			{
				return false;
			}
		}

		private static int FindEnabledRestOptionIndexByKind(IList options, string kind)
		{
			if (options == null || string.IsNullOrEmpty(kind))
			{
				return -1;
			}
			for (int i = 0; i < options.Count; i++)
			{
				object option = options[i];
				if (option == null || !RestOptionEnabledCompat(option))
				{
					continue;
				}
				if (string.Equals(GetRestOptionSemantic(option), kind, StringComparison.OrdinalIgnoreCase))
				{
					return i;
				}
			}
			return -1;
		}

		/// <summary>
		/// #5.297 Task 3: submit a single campfire option for a bot outside the normal retry loop.
		/// Hybrid real-multiplayer rooms go through HybridVirtualPeerPump; local loopback rooms go
		/// through the same pump bound to the loopback NetHostGameService.
		/// </summary>
		private static bool TryForceSubmitRestOption(object synchronizer, Player p2, IList options, int optionIndex, string semantic, string siteKey, string choiceId)
		{
			if (p2 == null || options == null)
			{
				return false;
			}
			if (optionIndex < 0 || optionIndex >= options.Count)
			{
				return false;
			}
			object option = options[optionIndex];
			if (option == null || !RestOptionEnabledCompat(option))
			{
				return false;
			}
			string optionType = option.GetType().Name;
			try
			{
				if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(p2))
				{
					NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
					if (hostSvc != null && hostSvc.IsConnected)
					{
						var optMsg = new MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.OptionIndexChosenMessage();
						optMsg.type = MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.OptionIndexType.RestSite;
						optMsg.optionIndex = (uint)optionIndex;
						optMsg.location = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
						bool enqueued = HybridVirtualPeerPump.EnqueueLocationSettledBotMessage(hostSvc, p2.NetId, optMsg, delegate(RunLocation settledLoc)
						{
							optMsg.location = settledLoc;
							return optMsg;
						}, "RestSiteOptionChosenEmergency");
						if (enqueued)
						{
							LastResolvedRestSiteKey = siteKey;
							ResolvedRestSiteKeys.Add(siteKey);
							GD.Print(string.Format("[AiTeammate][Flow] rest-bot-emergency-pick player=P{0} semantic={1} idx={2} option_type={3} lane=hybrid choice_id={4}", p2.NetId, semantic, optionIndex, optionType, choiceId));
							return true;
						}
					}
				}
				MethodInfo methodInfo = AccessTools.Method(synchronizer.GetType(), "ChooseOption", new Type[2]
				{
					typeof(Player),
					typeof(int)
				});
				if (methodInfo == null)
				{
					return false;
				}
				ulong? netId = LocalContext.NetId;
				try
				{
					if (!ObserverMode.IsObserverOnlyActive())
					{
						LocalContext.NetId = p2.NetId;
					}
					object result = methodInfo.Invoke(synchronizer, new object[2] { p2, optionIndex });
					Task task = result as Task;
					bool aiDriven = !ObserverMode.IsObserverOnlyActive();
					object restSite = FindRestSiteForOption(synchronizer, option);
					if (task != null)
					{
						TaskHelper.RunSafely(task);
						TaskHelper.RunSafely(ObserveRestSiteChoiceAsync(task, restSite, siteKey, aiDriven));
						TaskHelper.RunSafely(RescueRestSiteChoiceAsync(task, restSite, siteKey, aiDriven, 15000));
					}
					LastResolvedRestSiteKey = siteKey;
					ResolvedRestSiteKeys.Add(siteKey);
					GD.Print(string.Format("[AiTeammate][Flow] rest-bot-emergency-pick player=P{0} semantic={1} idx={2} option_type={3} lane=local choice_id={4}", p2.NetId, semantic, optionIndex, optionType, choiceId));
					return true;
				}
				finally
				{
					if (!ObserverMode.IsObserverOnlyActive())
					{
						LocalContext.NetId = netId;
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] rest-bot-emergency-pick-failed player=P" + p2.NetId + " ex=" + ex);
				return false;
			}
		}

		/// <summary>#5.297 Task 3 fallback 3: release the bot campfire through RestSiteSkippedMessage.</summary>
		private static bool TryRestBotEmergencySkip(Player p2)
		{
			if (p2 == null)
			{
				return false;
			}
			try
			{
				RunLocation loc = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
				var skipMsg = new MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.RestSiteSkippedMessage();
				skipMsg.Location = loc;
				bool enqueued;
				if (LocalDuoHost.IsLocalDuoHostActive)
				{
					// #5.297 lane B: loopback rooms never flush the hybrid virtual-peer pump
					// (HasHybridRealMultiplayerBots is false while IsLocalDuoHostActive), so the
					// skip must egress through the loopback host and be drained immediately.
					enqueued = LocalDuoHost.EnqueueAndFlushLoopbackBotMessage(p2.NetId, skipMsg);
				}
				else
				{
					enqueued = HybridVirtualPeerPump.EnqueueLocationSettledBotMessage(null, p2.NetId, skipMsg, delegate(RunLocation settledLoc)
					{
						var refreshed = new MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.RestSiteSkippedMessage();
						refreshed.Location = settledLoc;
						return refreshed;
					}, "restsite-skip-emergency");
					if (!enqueued)
					{
						enqueued = HybridVirtualPeerPump.EnqueueBotMessageToHost(null, p2.NetId, skipMsg, "restsite-skip-emergency");
					}
				}
				if (enqueued)
				{
					GD.Print(string.Format("[AiTeammate][Flow] rest-bot-emergency-skip player=P{0}", p2.NetId));
				}
				return enqueued;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] rest-bot-emergency-skip-failed player=P" + p2.NetId + " ex=" + ex);
				return false;
			}
		}

		/// <summary>
		/// #5.297 Task 3: returns true when the bot campfire was released by a safe fallback
		/// (enabled smith -> enabled heal -> RestSiteSkippedMessage). Never leaves the run awaiting
		/// a manual click that no human can perform.
		/// When the caller already resolved a policy-filtered candidate pool (smith=num7, heal=num6)
		/// those indices are authoritative; otherwise the pool is rescanned by semantic + IsEnabled.
		/// </summary>
		private static bool TryResolveRestBotEmergency(object synchronizer, Player p2, IList options, string siteKey, string choiceId, int preferredSmith, int preferredHeal, bool poolPolicyFiltered)
		{
			if (p2 == null || options == null || !LocalSquadManager5_209.IsAiBot(p2))
			{
				return false;
			}
			int smithIdx = -1;
			int healIdx = -1;
			if (poolPolicyFiltered)
			{
				if (preferredSmith >= 0 && preferredSmith < options.Count && RestOptionEnabledCompat(options[preferredSmith]))
				{
					smithIdx = preferredSmith;
				}
				if (preferredHeal >= 0 && preferredHeal < options.Count && RestOptionEnabledCompat(options[preferredHeal]))
				{
					healIdx = preferredHeal;
				}
			}
			else
			{
				smithIdx = FindEnabledRestOptionIndexByKind(options, "smith");
				healIdx = FindEnabledRestOptionIndexByKind(options, "heal");
			}
			string plan = SelectRestChoiceEmergencyPlan(smithIdx >= 0, healIdx >= 0);
			GD.PrintErr(string.Format("[AiTeammate][Flow] rest-bot-failover player=P{0} plan={1} smith_idx={2} heal_idx={3} choice_id={4}", p2.NetId, plan, smithIdx, healIdx, choiceId));
			if (smithIdx >= 0 && TryForceSubmitRestOption(synchronizer, p2, options, smithIdx, "smith", siteKey, choiceId))
			{
				return true;
			}
			if (healIdx >= 0 && TryForceSubmitRestOption(synchronizer, p2, options, healIdx, "heal", siteKey, choiceId))
			{
				return true;
			}
			// #5.297: mark the site resolved BEFORE dispatching the skip. The local-loopback lane
			// drains synchronously, so RestSiteSynchronizer may re-enter this resolver within the
			// same frame; marking first makes the re-entry a no-op instead of a duplicate skip.
			string previousLastKey = LastResolvedRestSiteKey;
			LastResolvedRestSiteKey = siteKey;
			ResolvedRestSiteKeys.Add(siteKey);
			if (!TryRestBotEmergencySkip(p2))
			{
				ResolvedRestSiteKeys.Remove(siteKey);
				LastResolvedRestSiteKey = previousLastKey;
				return false;
			}
			return true;
		}

		public static bool ResolveP2RestSite(object synchronizer, Player p2)
		{
			try
			{
				if (synchronizer == null || p2 == null)
				{
					return false;
				}
				if (ObserverMode.IsObserverOnlyActive())
				{
					return false;
				}
				IRunState runState = GetRunState();
				int num = ((runState != null) ? runState.TotalFloor : 0);
				string text = CurrentRunGeneration();
				string restVisitId = GetRestRoomIdForBarrier(runState);
				string text2 = text + "|rest=" + restVisitId + "|p" + p2.NetId;
				if (ResolvedRestSiteKeys.Contains(text2))
				{
					RestProbeSkipped(text2, "already-resolved");
					return true;
				}
				if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(p2)
					&& HybridVirtualPeerPump.HasLocationSettledPacketWithTag(p2.NetId, "RestSiteOptionChosen"))
				{
					RestProbeSkipped(text2, "already-queued-location-settled");
					return true;
				}
				MethodInfo methodInfo = AccessTools.Method(synchronizer.GetType(), "GetOptionsForPlayer", new Type[1] { typeof(Player) });
				try
				{
					FieldInfo fieldInfo = AccessTools.Field(synchronizer.GetType(), "_restSites");
					IList list = ((fieldInfo != null) ? (fieldInfo.GetValue(synchronizer) as IList) : null);
					if (list == null || list.Count == 0)
					{
						return false;
					}
					int num2 = -1;
					PropertyInfo propertyInfo = AccessTools.Property(typeof(Player), "Index") ?? AccessTools.Property(typeof(Player), "PlayerIndex");
					if (propertyInfo != null)
					{
						object value = propertyInfo.GetValue(p2, null);
						if (value is int)
						{
							num2 = (int)value;
						}
					}
					if (num2 >= 0 && num2 >= list.Count)
					{
						return false;
					}
				}
				catch
				{
				}
				IList list2 = null;
				try
				{
					list2 = ((methodInfo != null) ? (methodInfo.Invoke(synchronizer, new object[1] { p2 }) as IList) : null);
				}
				catch (TargetInvocationException ex)
				{
					if (ex.InnerException is ArgumentOutOfRangeException || ex.InnerException is IndexOutOfRangeException)
					{
						return false;
					}
					return false;
				}
				catch (Exception)
				{
					return false;
				}
				if (list2 == null || list2.Count == 0)
				{
					return false;
				}
				int num3 = ((p2.Creature == null) ? 1 : Math.Max(1, p2.Creature.MaxHp));
				int num4 = ((p2.Creature != null) ? p2.Creature.CurrentHp : 0);
				double num5 = (double)num4 / (double)num3;
				bool flag = num5 <= 0.42;
				bool flag2 = false;
				if (p2.Deck != null && p2.Deck.Cards != null)
				{
					for (int i = 0; i < p2.Deck.Cards.Count; i++)
					{
						CardModel cardModel = p2.Deck.Cards[i];
						if (cardModel != null && cardModel.IsUpgradable)
						{
							flag2 = true;
							break;
						}
					}
				}
				string text3 = (flag ? "heal" : (flag2 ? "smith" : "heal"));
				if (!flag && !flag2)
				{
					GD.Print("[AiTeammate][Flow] rest-fallback: no upgradable cards in deck, changing smith to heal");
				}
				string fingerprint = string.Format("rest:{0}:{1}:{2}:{3}", num, p2.NetId, num4, text3);
				if (!AutopilotFuse.TryBeginOffer("rest", fingerprint))
				{
					GD.Print("[AiTeammate][Flow] rest circuit-open: fail-open to manual selection");
					// #5.297 Task 3: the fuse is session-permanent, so every later campfire for this
					// bot would otherwise reach the same dead end. Bots get the graded fallback here too.
					if (TryResolveRestBotEmergency(synchronizer, p2, list2, text2, string.Format("rest-circuit-open:{0}:{1}", num, p2.NetId), -1, -1, false))
					{
						return true;
					}
					return false;
				}
				GD.Print(string.Format("[AiTeammate][Flow] p2-choice-offer kind=rest owner=P{0} hp={1}/{2} ratio={3:F2} action={4} options={5}", p2.NetId, num4, num3, num5, text3, list2.Count));
				int num6 = -1;
				int num7 = -1;
				int num8 = -1;
				int num9 = -1;
				bool healIsExactVanilla = false;
				bool smithIsExactVanilla = false;
				bool mendIsExactVanilla = false;
				bool digIsExactVanilla = false;
				List<RestSiteOptionCandidate> list3 = new List<RestSiteOptionCandidate>();
				Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
				for (int i = 0; i < list2.Count; i++)
				{
					object obj2 = list2[i];
					if (obj2 == null)
					{
						continue;
					}
					PropertyInfo propertyInfo2 = AccessTools.Property(obj2.GetType(), "IsEnabled");
					bool flag3 = !(propertyInfo2 != null) || (bool)propertyInfo2.GetValue(obj2, null);
					if (flag3)
					{
						string restOptionSemantic = GetRestOptionSemantic(obj2);
						string optTypeName = obj2.GetType().Name;
						bool isExactVanillaHeal = string.Equals(optTypeName, "HealRestSiteOption", StringComparison.Ordinal);
						bool isExactVanillaSmith = string.Equals(optTypeName, "SmithRestSiteOption", StringComparison.Ordinal);
						bool isExactVanillaMend = string.Equals(optTypeName, "MendRestSiteOption", StringComparison.Ordinal);
						bool isExactVanillaDig = string.Equals(optTypeName, "DigRestSiteOption", StringComparison.Ordinal);
						if (!dictionary.ContainsKey(restOptionSemantic))
						{
							dictionary[restOptionSemantic] = i;
						}
						RestSiteOptionCandidate restSiteOptionCandidate = new RestSiteOptionCandidate(i, restOptionSemantic, flag3);
						restSiteOptionCandidate.RawKind = restOptionSemantic;
						restSiteOptionCandidate.OptionId = SafeOptionId(obj2);
						list3.Add(restSiteOptionCandidate);
						switch (restOptionSemantic)
						{
						case "heal":
							if (num6 < 0 || (isExactVanillaHeal && !healIsExactVanilla))
							{
								num6 = i;
								healIsExactVanilla = isExactVanillaHeal;
							}
							break;
						case "smith":
							if (num7 < 0 || (isExactVanillaSmith && !smithIsExactVanilla))
							{
								num7 = i;
								smithIsExactVanilla = isExactVanillaSmith;
							}
							break;
						case "mend":
							if (num8 < 0 || (isExactVanillaMend && !mendIsExactVanilla))
							{
								num8 = i;
								mendIsExactVanilla = isExactVanillaMend;
							}
							break;
						case "dig":
							if (num9 < 0 || (isExactVanillaDig && !digIsExactVanilla))
							{
								num9 = i;
								digIsExactVanilla = isExactVanillaDig;
							}
							break;
						}
					}
				}
				try
				{
					RunRuleContext rules = DreadLiveBridge.CurrentRules();
					int maxHp = ((p2 != null && p2.Creature != null) ? p2.Creature.MaxHp : 0);
					int hp = ((p2 != null && p2.Creature != null) ? p2.Creature.CurrentHp : 0);
					if (!DreadModifierPolicy.RestSiteSmithAllowed(rules))
					{
						list3.RemoveAll((RestSiteOptionCandidate c) => c != null && c.Kind == "smith");
						num7 = -1;
					}
					if (!DreadModifierPolicy.RestSiteHealAllowed(rules, hp, maxHp))
					{
						list3.RemoveAll((RestSiteOptionCandidate c) => c != null && (c.Kind == "heal" || c.Kind == "mend"));
						num6 = -1;
						num8 = -1;
					}
				}
				catch
				{
				}
				int num10 = -1;
				string text4 = "heal";
				string text5 = null;
				string text6 = null;
				Player player = null;
				double teammateHpRatio = 1.0;
				try
				{
					if (runState != null && runState.Players != null)
					{
						for (int j = 0; j < runState.Players.Count; j++)
						{
							Player player2 = runState.Players[j];
							if (player2 != null && !object.ReferenceEquals(player2, p2) && player2.Creature != null && player2.Creature.IsAlive)
							{
								double r = player2.Creature.MaxHp > 0 ? (double)player2.Creature.CurrentHp / (double)player2.Creature.MaxHp : 1.0;
								if (player == null || r < teammateHpRatio)
								{
									player = player2;
									teammateHpRatio = r;
								}
							}
						}
					}
				}
				catch
				{
				}
				int num11 = 0;
				if (p2.Deck != null && p2.Deck.Cards != null)
				{
					for (int i = 0; i < p2.Deck.Cards.Count; i++)
					{
						CardModel cardModel2 = p2.Deck.Cards[i];
						if (cardModel2 != null && cardModel2.IsUpgradable && !cardModel2.IsUpgraded)
						{
							num11++;
						}
					}
				}
				double bestUpgradeValue = RestSiteDecisionEvaluator.EstimateBestUpgradeValue(p2);
				string chosenKind = null;
				if (AlphaDefectMacroEngine.IsActiveForPlayer(p2))
				{
					try
					{
						HashSet<string> allowedSemantics = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
						for (int li = 0; li < list3.Count; li++)
						{
							if (list3[li] != null && !string.IsNullOrEmpty(list3[li].Kind)) allowedSemantics.Add(list3[li].Kind);
						}
						List<MegaCrit.Sts2.Core.Entities.RestSite.RestSiteOption> adRestOpts = new List<MegaCrit.Sts2.Core.Entities.RestSite.RestSiteOption>(list2.Count);
						for (int ri = 0; ri < list2.Count; ri++)
						{
							MegaCrit.Sts2.Core.Entities.RestSite.RestSiteOption ro = list2[ri] as MegaCrit.Sts2.Core.Entities.RestSite.RestSiteOption;
							string sem = GetRestOptionSemantic(list2[ri]);
							if (ro != null
								&& allowedSemantics.Contains(sem)
								&& !string.Equals(sem, "unknown", StringComparison.OrdinalIgnoreCase)
								&& !AlphaDefectMacroEngine.IsUnadaptedRestOption(ro))
							{
								adRestOpts.Add(ro);
							}
							else
							{
								adRestOpts.Add(null);
							}
						}
						int restFloor = runState != null ? runState.TotalFloor : 0;
						string adRestKind;
						MacroDecisionResult adRest = AlphaDefectMacroEngine.EvaluateRestSite(
							p2, runState as RunState, adRestOpts, null, restFloor, false, out adRestKind);
						if (adRest.Success && adRest.ChosenIndex >= 0 && adRest.ChosenIndex < list2.Count)
						{
							num10 = adRest.ChosenIndex;
							// Directive #5.297 Task 1: ONE canonical semantic source for the campfire pick.
							// AlphaDefect.ClassifyRestOptionKind returns the raw OptionId for third-party
							// options (e.g. "soulfysh_hatch") while the validation path normalises by type
							// name ("hatch"); comparing the two dialects produced a deterministic
							// semantic-mismatch -> TripCircuit -> permanent black screen on the next room.
							// The submitted semantic is now always derived from the option object itself.
							text4 = GetRestOptionSemantic(list2[num10]);
							if (!string.IsNullOrEmpty(adRestKind) && !string.Equals(adRestKind, text4, StringComparison.OrdinalIgnoreCase))
							{
								GD.Print(string.Format("[AiTeammate][Flow] rest-ad-semantic-normalized player=P{0} raw={1} canonical={2} idx={3}", p2.NetId, adRestKind, text4, num10));
							}
							text5 = "alphadefect_onnx:" + text4;
							text6 = "alphadefect_onnx";
						}
					}
					catch (Exception exAdRest)
					{
						string msg = "[AiTeammate][AlphaDefect] p2-rest evaluate fallback: " + exAdRest.GetType().Name + ": " + exAdRest.Message;
						HeadlessClimbRuntime.Log(msg);
						GD.PrintErr(msg);
					}
				}
				if (num10 < 0)
				{
					int num12 = RestSiteDecisionEvaluator.SelectBestIndex(list3, p2, player, runState, num5, teammateHpRatio, num11, bestUpgradeValue, out chosenKind, RestSiteDecisionEvaluator.IsBossAhead(runState), num4);
					if (num12 >= 0)
					{
						num10 = num12;
						text4 = chosenKind;
						text5 = "rest-evaluator:" + chosenKind;
						text6 = "rest-evaluator";
					}
				}
				Assembly assembly = (text6 != "alphadefect_onnx") ? FindLiveSpireStrategistAssembly() : null;
				string text7 = null;
				string text8 = null;
				string text9 = null;
				string semantic = ((num6 >= 0 && num7 >= 0) ? "both" : ((num6 >= 0) ? "heal" : ((num7 >= 0) ? "smith" : "none")));
				RestProbe(text2, assembly != null, list2.Count, semantic);
				if (assembly == null)
				{
					text9 = "not-available";
				}
				if (assembly != null)
				{
					try
					{
						Type type = assembly.GetType("SpireStrategist.Mod.SnapshotReader");
						Type type2 = assembly.GetType("SpireStrategist.Core.Policy");
						Type type3 = assembly.GetType("SpireStrategist.Core.DecisionOption");
						MethodInfo methodInfo2 = ((type != null) ? type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.Name == "Read" && m.GetParameters().Length == 2) : null);
						object obj5 = null;
						MethodInfo methodInfo3 = null;
						if (type2 != null)
						{
							obj5 = TryGetStrategistPolicy(assembly) ?? CreatePolicyInstance(type2);
							methodInfo3 = type2.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.Name == "Evaluate" && m.GetParameters().Length == 2);
						}
						if (methodInfo2 != null && methodInfo3 != null && type3 != null && obj5 != null)
						{
							object obj6 = methodInfo2.Invoke(null, new object[2] { runState, p2 });
							if (obj6 == null)
							{
								text9 = "snapshot-null";
							}
							if (obj6 != null)
							{
								FieldInfo field = obj6.GetType().GetField("<PlayerCount>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
								if (field != null)
								{
									field.SetValue(obj6, 1);
								}
								Type type4 = typeof(List<>).MakeGenericType(type3);
								IList list4 = (IList)Activator.CreateInstance(type4);
								ConstructorInfo constructorInfo = type3.GetConstructors()[0];
								int num13 = (int)Math.Round((double)num3 * 0.3);
								object value2 = constructorInfo.Invoke(new object[8]
								{
									"heal",
									"Heal",
									"heal",
									num6 >= 0,
									null,
									(double)num13,
									1,
									null
								});
								object value3 = constructorInfo.Invoke(new object[8]
								{
									"smith",
									"Smith",
									"smith",
									num7 >= 0 && flag2,
									null,
									0.0,
									1,
									null
								});
								list4.Add(value2);
								list4.Add(value3);
								object obj7 = methodInfo3.Invoke(obj5, new object[2] { obj6, list4 });
								if (obj7 == null)
								{
									text9 = "eval-null";
								}
								if (obj7 != null)
								{
									PropertyInfo property = obj7.GetType().GetProperty("RecommendedKey");
									PropertyInfo propertyInfo3 = obj7.GetType().GetProperty("RecommendationReason") ?? obj7.GetType().GetProperty("Summary");
									text7 = ((property != null) ? (property.GetValue(obj7, null) as string) : null);
									text8 = ((propertyInfo3 != null) ? (propertyInfo3.GetValue(obj7, null) as string) : null);
								}
							}
						}
						else
						{
							text9 = ((type == null || type2 == null || type3 == null) ? "types-missing" : ((obj5 == null) ? "policy-instance-null" : "signature-missing"));
						}
					}
					catch (Exception ex3)
					{
						text9 = "exception-" + ex3.GetType().Name;
						GD.PrintErr("[AiTeammate][Flow] rest-strategist-failed exception=" + ex3);
					}
				}
				if (text9 != null)
				{
					RestProbeSkipped(text2, text9);
				}
				else
				{
					RestProbeResult(text2, string.IsNullOrEmpty(text7) ? "null" : text7.ToLowerInvariant(), text8 ?? "no-recommendation");
				}
				if (!string.IsNullOrEmpty(text7))
				{
					string text10 = text7.ToLowerInvariant();
					// #5.240 / #5.267: High-HP (>=75%) P2 with upgradable cards must not allow SpireStrategist to
					// force Heal over Smith, and SpireStrategist must not erase a teammate-saving Mend choice.
					bool healBlockedHighHp = text10 == "heal" && num5 >= 0.75 && num7 >= 0 && flag2;
					bool mendLocked = string.Equals(chosenKind, "mend", StringComparison.OrdinalIgnoreCase) && num8 >= 0;
					bool flag4 = !healBlockedHighHp && !mendLocked && ((text10 == "smith" && num7 >= 0) || (text10 == "heal" && num6 >= 0));
					bool flag5 = string.IsNullOrEmpty(chosenKind) || chosenKind == "smith" || chosenKind == "heal" || chosenKind == "mend";
					if (flag4 && flag5)
					{
						text6 = "spire-strategist";
						text4 = text10;
						text5 = text8 ?? ("policy-" + text4);
						if (text4 == "smith" && num7 >= 0)
						{
							num10 = num7;
						}
						else if (text4 == "heal" && num6 >= 0)
						{
							num10 = num6;
						}
					}
					else if (flag4)
					{
						text5 = (text5 ?? "rest-evaluator") + "+strategist-overruled:" + text10;
					}
				}
				if (flag && num5 <= 0.45 && num6 >= 0 && text4 != "heal")
				{
					num10 = num6;
					text4 = "heal";
					text6 = (string.IsNullOrEmpty(text6) ? "p2-survival" : (text6 + "+p2-survival"));
					text5 = "p2-low-hp-safety-override";
				}
				if (num10 < 0)
				{
					text6 = "fallback";
					text5 = "fallback-hp-threshold";
					if (flag)
					{
						if (num6 >= 0)
						{
							num10 = num6;
							text4 = "heal";
						}
						else if (num7 >= 0 && flag2)
						{
							num10 = num7;
							text4 = "smith";
						}
					}
					else if (num7 >= 0 && flag2)
					{
						num10 = num7;
						text4 = "smith";
					}
					else if (num6 >= 0)
					{
						num10 = num6;
						text4 = "heal";
						text5 = "rest-fallback";
					}
				}
				if (num10 < 0)
				{
					if (num6 >= 0)
					{
						num10 = num6;
						text4 = "heal";
						text6 = "safe-fallback";
					}
					else if (num7 >= 0)
					{
						num10 = num7;
						text4 = "smith";
						text6 = "safe-fallback";
					}
					else if (num9 >= 0)
					{
						num10 = num9;
						text4 = "dig";
						text6 = "safe-fallback";
					}
					else if (num8 >= 0 && player != null)
					{
						num10 = num8;
						text4 = "mend";
						text6 = "safe-fallback";
						text5 = "rest-mend-only-fallback";
					}
				}
				int num14 = 2;
				bool flag6 = false;
				string text11 = string.Format("rest:{0}:{1}:{2}", num, p2.NetId, DateTime.UtcNow.Ticks);
				for (int k = 0; k < num14; k++)
				{
					if (num10 < 0 || num10 >= list2.Count)
					{
						GD.PrintErr(string.Format("[AiTeammate][Flow] p2-rest-choice-invalid player={0} semantic_choice={1} local_index={2} option_type=null option_count={3} choice_id={4} reason=index-out-of-bounds", p2.NetId, text4, num10, list2.Count, text11));
						if (k != 0)
						{
							break;
						}
						if (text4 == "smith" && num6 >= 0)
						{
							num10 = num6;
							text4 = "heal";
							text5 = "fallback-to-heal";
							continue;
						}
						if (text4 == "heal" && num7 >= 0 && flag2)
						{
							num10 = num7;
							text4 = "smith";
							text5 = "fallback-to-smith";
							continue;
						}
						break;
					}
					object obj8 = list2[num10];
					string restOptionSemantic2 = GetRestOptionSemantic(obj8);
					string text12 = ((obj8 != null) ? obj8.GetType().Name : "null");
					if (restOptionSemantic2 != text4)
					{
						GD.PrintErr(string.Format("[AiTeammate][Flow] p2-rest-choice-validation-failed player={0} semantic_choice={1} local_index={2} option_type={3} option_count={4} choice_id={5} reason=semantic-mismatch(actual={6})", p2.NetId, text4, num10, text12, list2.Count, text11, restOptionSemantic2));
						// Directive #5.297 Task 2: never burn the (2-attempt) budget by jumping back to a
						// block that can rewrite text4. If the option we are about to submit is present and
						// usable and carries a real semantic, adopt that semantic in THIS iteration and
						// submit; the smith<->heal retry below stays as the invalid/unavailable fallback.
						bool adoptActualSemantic = ShouldAdoptRestSemanticOnMismatch(obj8 != null, RestOptionEnabledCompat(obj8), restOptionSemantic2);
						if (adoptActualSemantic)
						{
							GD.Print(string.Format("[AiTeammate][Flow] rest-choice-semantic-adopted player={0} declared={1} adopted={2} local_index={3} option_type={4} choice_id={5}", p2.NetId, text4, restOptionSemantic2, num10, text12, text11));
							text5 = (text5 == null) ? "rest+semantic-adopt" : (text5 + "+semantic-adopt");
							text4 = restOptionSemantic2;
						}
						else
						{
							if (k != 0)
							{
								break;
							}
							if (text4 == "smith" && num6 >= 0)
							{
								num10 = num6;
								text4 = "heal";
								text5 = "fallback-to-heal";
								continue;
							}
							if (text4 == "heal" && num7 >= 0 && flag2)
							{
								num10 = num7;
								text4 = "smith";
								text5 = "fallback-to-smith";
								continue;
							}
							break;
						}
					}
					if (obj8 == null)
					{
						GD.PrintErr(string.Format("[AiTeammate][Flow] p2-rest-choice-validation-failed player={0} semantic_choice={1} local_index={2} option_type={3} option_count={4} choice_id={5} reason=option-null", p2.NetId, text4, num10, text12, list2.Count, text11));
						break;
					}
					PropertyInfo propertyInfo4 = AccessTools.Property(obj8.GetType(), "Owner");
					if (propertyInfo4 != null)
					{
						Player player3 = propertyInfo4.GetValue(obj8, null) as Player;
						if (player3 != null && player3.NetId != p2.NetId)
						{
							GD.PrintErr(string.Format("[AiTeammate][Flow] p2-rest-choice-validation-failed player={0} semantic_choice={1} local_index={2} option_type={3} option_count={4} choice_id={5} reason=owner-mismatch(optOwner={6})", p2.NetId, text4, num10, text12, list2.Count, text11, player3.NetId));
							break;
						}
					}
					if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(p2))
					{
						NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
						if (hostSvc != null && hostSvc.IsConnected)
						{
							var optMsg = new MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.OptionIndexChosenMessage();
							optMsg.type = MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.OptionIndexType.RestSite;
							optMsg.optionIndex = (uint)num10;
							optMsg.location = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
							string capturedFingerprint = fingerprint;
							string capturedSiteKey = text2;
							bool routed = HybridVirtualPeerPump.EnqueueLocationSettledBotMessage(hostSvc, p2.NetId, optMsg, delegate(RunLocation settledLoc)
							{
								optMsg.location = settledLoc;
								return optMsg;
							}, "RestSiteOptionChosen", null, null, null, null, null, null, text4, delegate()
							{
								AutopilotFuse.MarkResolved("rest", capturedFingerprint);
								LastResolvedRestSiteKey = capturedSiteKey;
								ResolvedRestSiteKeys.Add(capturedSiteKey);
							});
							if (routed)
							{
								flag6 = true;
								GD.Print(string.Format("[AiTeammate][Hybrid] Bot P{0} routed RestSite OptionIndexChosenMessage idx={1} sem={2}", p2.NetId, num10, text4));
								break;
							}
						}
					}
					MethodInfo methodInfo4 = AccessTools.Method(synchronizer.GetType(), "ChooseOption", new Type[2]
					{
						typeof(Player),
						typeof(int)
					});
					if (methodInfo4 == null)
					{
						GD.PrintErr("[AiTeammate][Flow] ChooseOption method not found on synchronizer");
						break;
					}
					ulong? netId = LocalContext.NetId;
					try
					{
						if (!ObserverMode.IsObserverOnlyActive())
						{
							LocalContext.NetId = p2.NetId;
						}
						object obj9 = methodInfo4.Invoke(synchronizer, new object[2] { p2, num10 });
						Task task = obj9 as Task;
						bool aiDriven = !ObserverMode.IsObserverOnlyActive();
						object restSite = FindRestSiteForOption(synchronizer, obj8);
						if (task != null)
						{
							TaskHelper.RunSafely(task);
							TaskHelper.RunSafely(ObserveRestSiteChoiceAsync(task, restSite, text2, aiDriven));
							TaskHelper.RunSafely(RescueRestSiteChoiceAsync(task, restSite, text2, aiDriven, 15000));
						}
						flag6 = true;
						GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=rest pick={0} chosenKind={0} reason={1} source={2} idx={3} player={4} semantic_choice={0} local_index={3} option_type={5} option_count={6} choice_id={7}", text4, text5, text6, num10, p2.NetId, text12, list2.Count, text11));
						try
						{
							List<string> list5 = new List<string>();
							for (int l = 0; l < list2.Count; l++)
							{
								list5.Add(GetRestOptionSemantic(list2[l]));
							}
							string restAttrExtra = (text6 == "alphadefect_onnx") ? AlphaDefectMacroEngine.GetLastAttributionJson(p2) : null;
							MacroTraceRecorder.RecordDecision("P" + p2.NetId, "rest_site", list5, text4 ?? "unknown", text6 ?? "fallback", restAttrExtra);
						}
						catch
						{
						}
						AutopilotFuse.MarkResolved("rest", fingerprint);
						LastResolvedRestSiteKey = text2;
						ResolvedRestSiteKeys.Add(text2);
					}
					catch (Exception ex4)
					{
						TargetInvocationException ex5 = ex4 as TargetInvocationException;
						Exception ex6 = ((ex5 != null && ex5.InnerException != null) ? ex5.InnerException : ex4);
						GD.PrintErr(string.Format("[AiTeammate][Flow] p2-rest-choice-exception player={0} semantic_choice={1} local_index={2} option_type={3} option_count={4} choice_id={5} exception={6}", p2.NetId, text4, num10, text12, list2.Count, text11, ex6));
						if (k == 0)
						{
							if (text4 == "smith" && num6 >= 0)
							{
								num10 = num6;
								text4 = "heal";
								text5 = "exception-recovery-to-heal";
								continue;
							}
							if (text4 == "heal" && num7 >= 0 && flag2)
							{
								num10 = num7;
								text4 = "smith";
								text5 = "exception-recovery-to-smith";
								continue;
							}
						}
					}
					finally
					{
						if (!ObserverMode.IsObserverOnlyActive())
						{
							LocalContext.NetId = netId;
						}
					}
					break;
				}
				if (!flag6)
				{
					GD.PrintErr(string.Format("[AiTeammate][Flow] rest-choice-failed player={0} semantic_choice={1} choice_id={2} attempts_budget_exhausted=true", p2.NetId, text4, text11));
					// Directive #5.297 Task 3: an AI bot has nobody to click "manual selection". Tripping
					// the fuse here leaves MoveToMapCoordAction awaiting forever (permanent black screen),
					// so grade the safe fallbacks first and only trip when every graduation failed.
					if (TryResolveRestBotEmergency(synchronizer, p2, list2, text2, text11, num7, num6, true))
					{
						text6 = "bot-emergency-fallback";
						flag6 = true;
						AutopilotFuse.MarkResolved("rest", fingerprint);
					}
				}
				if (!flag6)
				{
					GD.PrintErr(string.Format("[AiTeammate][Flow] rest-choice-failed-fuse-tripped player={0} semantic_choice={1} choice_id={2} attempts_budget_exhausted=true", p2.NetId, text4, text11));
					AutopilotFuse.TripCircuit("rest", fingerprint);
					return false;
				}
				ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
				ulong num15 = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
				string arg = ((num15 == player1NetId || (player1NetId != 0 && num15 == 0)) ? "P1" : num15.ToString());
				GD.Print(string.Format("[AiTeammate][Flow] rest-foreground-assert expected=P1 actual={0}", arg));
				return true;
			}
			catch (Exception ex4)
			{
				GD.PrintErr("[AiTeammate][Flow] ResolveP2RestSite exception: " + ex4);
			}
			return false;
		}

		public static bool IsSupportedSubPageOption(object opt)
		{
			if (opt == null)
			{
				return false;
			}
			try
			{
				string optionTitle = GetOptionTitle(opt);
				string optionDescription = GetOptionDescription(opt);
				string optionTextKey = GetOptionTextKey(opt);
				string text = ((optionTitle ?? "") + " " + (optionDescription ?? "") + " " + (optionTextKey ?? "")).ToLowerInvariant();
				if (text.Contains("remove") || text.Contains("purge") || text.Contains("移除") || text.Contains("删除"))
				{
					return true;
				}
				if (text.Contains("choose") || text.Contains("select") || text.Contains("obtain a card") || text.Contains("选择") || text.Contains("获得一张牌"))
				{
					return true;
				}
				if (text.Contains("upgrade") || text.Contains("升级"))
				{
					return true;
				}
				if (text.Contains("transform") || text.Contains("转化"))
				{
					return true;
				}
				if (text.Contains("enchant") || text.Contains("附魔") || text.Contains("read_the_back") || text.Contains("read_passage") || text.Contains("读下封底") || text.Contains("读一段"))
				{
					return true;
				}
			}
			catch
			{
			}
			return false;
		}

		public static bool TryEvaluateEventViaStrategist(Player p2, object p2Event, IList curOpts, bool isAncient, out int chosenIdx, out string pickId, out string source, out string reason)
		{
			chosenIdx = -1;
			pickId = "0";
			source = "core";
			reason = "event-policy";
			return false;
		}

		public static object CreateEventChoice(Type eventChoiceType, string key, string name, bool enabled)
		{
			return CreateEventChoice(eventChoiceType, key, name, enabled, 0.0, 0.0, 0.0, 0.0, 0, 0, 0, 0, 0.0, 0.0);
		}

		public static object CreateEventChoice(Type eventChoiceType, string key, string name, bool enabled, double hpLoss, double heal, double maxHp, double gold, int remove, int upgrade, int transform, int potions, double benefit, double burden)
		{
			if (eventChoiceType == null)
			{
				return null;
			}
			try
			{
				object[] args = new object[20]
				{
					key ?? "",
					name ?? "",
					enabled,
					true,
					false,
					hpLoss,
					heal,
					maxHp,
					gold,
					remove,
					upgrade,
					0,
					transform,
					potions,
					benefit,
					burden,
					"",
					new string[0],
					0.0,
					""
				};
				return Activator.CreateInstance(eventChoiceType, args);
			}
			catch
			{
				try
				{
					Type type = Type.GetType("System.Runtime.Serialization.FormatterServices, System.Runtime.Serialization.Formatters") ?? Type.GetType("System.Runtime.Serialization.FormatterServices");
					MethodInfo methodInfo = ((type != null) ? type.GetMethod("GetUninitializedObject", new Type[1] { typeof(Type) }) : null);
					object obj = ((methodInfo != null) ? methodInfo.Invoke(null, new object[1] { eventChoiceType }) : null);
					if (obj != null)
					{
						FieldInfo fieldInfo = AccessTools.Field(eventChoiceType, "<Key>k__BackingField");
						if (fieldInfo != null)
						{
							fieldInfo.SetValue(obj, key ?? "");
						}
						FieldInfo fieldInfo2 = AccessTools.Field(eventChoiceType, "<Name>k__BackingField");
						if (fieldInfo2 != null)
						{
							fieldInfo2.SetValue(obj, name ?? "");
						}
						FieldInfo fieldInfo3 = AccessTools.Field(eventChoiceType, "<Enabled>k__BackingField");
						if (fieldInfo3 != null)
						{
							fieldInfo3.SetValue(obj, enabled);
						}
						FieldInfo fieldInfo4 = AccessTools.Field(eventChoiceType, "<Supported>k__BackingField");
						if (fieldInfo4 != null)
						{
							fieldInfo4.SetValue(obj, true);
						}
						FieldInfo fieldInfo5 = AccessTools.Field(eventChoiceType, "<HpLoss>k__BackingField");
						if (fieldInfo5 != null)
						{
							fieldInfo5.SetValue(obj, hpLoss);
						}
						FieldInfo fieldInfo6 = AccessTools.Field(eventChoiceType, "<Heal>k__BackingField");
						if (fieldInfo6 != null)
						{
							fieldInfo6.SetValue(obj, heal);
						}
						FieldInfo fieldInfo7 = AccessTools.Field(eventChoiceType, "<MaxHp>k__BackingField");
						if (fieldInfo7 != null)
						{
							fieldInfo7.SetValue(obj, maxHp);
						}
						FieldInfo fieldInfo8 = AccessTools.Field(eventChoiceType, "<Gold>k__BackingField");
						if (fieldInfo8 != null)
						{
							fieldInfo8.SetValue(obj, gold);
						}
						FieldInfo fieldInfo9 = AccessTools.Field(eventChoiceType, "<Remove>k__BackingField");
						if (fieldInfo9 != null)
						{
							fieldInfo9.SetValue(obj, remove);
						}
						FieldInfo fieldInfo10 = AccessTools.Field(eventChoiceType, "<Upgrade>k__BackingField");
						if (fieldInfo10 != null)
						{
							fieldInfo10.SetValue(obj, upgrade);
						}
						FieldInfo fieldInfo11 = AccessTools.Field(eventChoiceType, "<Transform>k__BackingField");
						if (fieldInfo11 != null)
						{
							fieldInfo11.SetValue(obj, transform);
						}
						FieldInfo fieldInfo12 = AccessTools.Field(eventChoiceType, "<Potions>k__BackingField");
						if (fieldInfo12 != null)
						{
							fieldInfo12.SetValue(obj, potions);
						}
						FieldInfo fieldInfo13 = AccessTools.Field(eventChoiceType, "<Benefit>k__BackingField");
						if (fieldInfo13 != null)
						{
							fieldInfo13.SetValue(obj, benefit);
						}
						FieldInfo fieldInfo14 = AccessTools.Field(eventChoiceType, "<Burden>k__BackingField");
						if (fieldInfo14 != null)
						{
							fieldInfo14.SetValue(obj, burden);
						}
						FieldInfo fieldInfo15 = AccessTools.Field(eventChoiceType, "<Notes>k__BackingField");
						if (fieldInfo15 != null)
						{
							fieldInfo15.SetValue(obj, new string[0]);
						}
						return obj;
					}
				}
				catch
				{
				}
			}
			return null;
		}

		public static void ParseOptionEffects(object opt, out double hpLoss, out double heal, out double maxHp, out double gold, out int remove, out int upgrade, out int transform, out int potions, out double benefit, out double burden)
		{
			hpLoss = 0.0;
			heal = 0.0;
			maxHp = 0.0;
			gold = 0.0;
			remove = 0;
			upgrade = 0;
			transform = 0;
			potions = 0;
			benefit = 0.0;
			burden = 0.0;
			if (opt == null)
			{
				return;
			}
			try
			{
				string optionTitle = GetOptionTitle(opt);
				string optionDescription = GetOptionDescription(opt);
				string optionTextKey = GetOptionTextKey(opt);
				string text = ((optionTitle ?? "") + " " + (optionDescription ?? "") + " " + (optionTextKey ?? "")).ToLowerInvariant();
				bool flag = text.Contains("remove") || text.Contains("purge") || text.Contains("移除") || text.Contains("删除") || text.Contains("fromdeckforremoval") || text.Contains("scissors") || text.Contains("shears") || text.Contains("剪刀");
				bool flag2 = text.Contains("choose") || text.Contains("select") || text.Contains("obtain a card") || text.Contains("选择") || text.Contains("获得一张牌") || text.Contains("fromsimplegrid") || text.Contains("scroll") || text.Contains("画卷") || text.Contains("稀有") || text.Contains("rare");
				bool flag3 = text.Contains("upgrade") || text.Contains("升级") || text.Contains("fromdeckforupgrade");
				bool flag4 = text.Contains("transform") || text.Contains("转化");
				bool flag5 = text.Contains("gold") || text.Contains("金币") || text.Contains("金");
				bool flag6 = text.Contains("max hp") || text.Contains("heal") || text.Contains("最大生命") || text.Contains("生命");
				bool flag7 = text.Contains("potion") || text.Contains("药水");
				bool flag8 = text.Contains("enchant") || text.Contains("附魔") || text.Contains("tress") || text.Contains("丝发");
				if (flag5)
				{
					Match match = Regex.Match(text, "\\+?(\\d+)\\s*(?:gold|金币|金)");
					double result;
					if (match.Success && double.TryParse(match.Groups[1].Value, out result))
					{
						gold = result;
					}
					else if (text.Contains("lose all gold") || text.Contains("失去所有金币") || text.Contains("失去金币"))
					{
						gold = -100.0;
						burden += 25.0;
					}
					else
					{
						gold = 100.0;
					}
				}
				if (flag6)
				{
					Match match = Regex.Match(text, "\\+?(\\d+)\\s*(?:max hp|最大生命)");
					double result2;
					if (match.Success && double.TryParse(match.Groups[1].Value, out result2))
					{
						maxHp = result2;
					}
					else if (text.Contains("heal") || text.Contains("恢复") || text.Contains("治疗"))
					{
						heal = 20.0;
					}
					else
					{
						maxHp = 7.0;
					}
				}
				if (text.Contains("lose") || text.Contains("damage") || text.Contains("失去") || text.Contains("伤害"))
				{
					Match match = Regex.Match(text, "(?:lose|失去|damage|伤害)\\s*(\\d+)");
					double result3;
					if (match.Success && double.TryParse(match.Groups[1].Value, out result3))
					{
						hpLoss = result3;
						burden += result3;
					}
					else
					{
						hpLoss = 10.0;
						burden += 10.0;
					}
				}
				PropertyInfo propertyInfo = AccessTools.Property(opt.GetType(), "Relic");
				bool flag9 = (propertyInfo != null && propertyInfo.GetValue(opt, null) != null) || text.Contains("relic") || text.Contains("遗物");
				if (flag2)
				{
					benefit += 55.0;
				}
				else if (flag)
				{
					remove = 1;
					benefit += 48.0;
				}
				else if (flag3)
				{
					upgrade = 1;
					benefit += 36.0;
				}
				else if (flag9)
				{
					double num = 40.0;
					try
					{
						object obj = ((propertyInfo != null) ? propertyInfo.GetValue(opt, null) : null);
						RelicModel relicModel = obj as RelicModel;
						if (relicModel != null)
						{
							double num2 = RelicSemanticRegistry.ScoreRelicForDraft(relicModel, GetPlayer2(), GetRunState(), "ancient");
							num = 20.0 + num2 * 0.38;
							if (RelicSemanticRegistry.IsHarmfulForActor(relicModel, GetPlayer2(), GetRunState()) || RelicSemanticRegistry.IsVetoedForCoopActor(relicModel, GetPlayer2(), GetRunState(), "ancient"))
							{
								num = Math.Min(num, 6.0);
							}
						}
					}
					catch
					{
					}
					benefit += num;
				}
				else if (flag5 && gold > 0.0)
				{
					benefit += 32.0;
				}
				else if (maxHp > 0.0)
				{
					benefit += 28.0;
				}
				else if (flag4)
				{
					transform = 1;
					benefit += 22.0;
				}
				else if (flag7)
				{
					potions = 1;
					benefit += 16.0;
				}
				else
				{
					benefit += 20.0;
				}
				if (flag8)
				{
					benefit += 10.0;
				}
				if (text.Contains("curse") || text.Contains("诅咒"))
				{
					burden += 35.0;
				}
			}
			catch
			{
			}
		}

		public static int EvaluateAncientOptionHeuristic(Player p2, IList curOpts, out string pickId, out string sourceRule)
		{
			pickId = "0";
			sourceRule = "neow-heuristic";
			if (curOpts == null || curOpts.Count == 0)
			{
				return 0;
			}
			int result = 0;
			double num = double.MinValue;
			string text = "neow-default";
			for (int i = 0; i < curOpts.Count; i++)
			{
				object obj = curOpts[i];
				if (obj != null && !GetOptionIsLocked(obj))
				{
					string optionTitle = GetOptionTitle(obj);
					string optionDescription = GetOptionDescription(obj);
					string optionTextKey = GetOptionTextKey(obj);
					string text2 = ((optionTitle ?? "") + " " + (optionDescription ?? "") + " " + (optionTextKey ?? "")).ToLowerInvariant();
					double num2 = 10.0;
					string text3 = "neow-choice";
					bool flag = text2.Contains("remove") || text2.Contains("purge") || text2.Contains("移除") || text2.Contains("删除") || text2.Contains("fromdeckforremoval");
					bool flag2 = text2.Contains("choose") || text2.Contains("select") || text2.Contains("obtain a card") || text2.Contains("选择") || text2.Contains("获得一张牌") || text2.Contains("fromsimplegrid");
					bool flag3 = text2.Contains("upgrade") || text2.Contains("升级") || text2.Contains("fromdeckforupgrade");
					bool flag4 = text2.Contains("transform") || text2.Contains("转化");
					bool flag5 = text2.Contains("relic") || text2.Contains("遗物");
					bool flag6 = text2.Contains("gold") || text2.Contains("金币");
					bool flag7 = text2.Contains("max hp") || text2.Contains("heal") || text2.Contains("最大生命") || text2.Contains("生命");
					bool flag8 = text2.Contains("curse") || text2.Contains("诅咒");
					bool flag9 = text2.Contains("lose") || text2.Contains("damage") || text2.Contains("失去") || text2.Contains("伤害");
					if (flag5)
					{
						num2 += 35.0;
						text3 = "heuristic-relic";
					}
					else if (flag)
					{
						num2 += 28.0;
						text3 = "heuristic-removal";
					}
					else if (flag3)
					{
						num2 += 22.0;
						text3 = "heuristic-upgrade";
					}
					else if (flag6)
					{
						num2 += 25.0;
						text3 = "heuristic-gold";
					}
					else if (flag7)
					{
						num2 += 20.0;
						text3 = "heuristic-hp";
					}
					else if (flag2)
					{
						num2 += 18.0;
						text3 = "heuristic-card-choice";
					}
					else if (flag4)
					{
						num2 += 15.0;
						text3 = "heuristic-transform";
					}
					if (flag8)
					{
						num2 -= 30.0;
					}
					if (flag9)
					{
						num2 -= 25.0;
					}
					if (text2.Contains("massive_scroll") || text2.Contains("巨大卷轴"))
					{
						num2 -= 5000.0;
					}
					if (num2 > num)
					{
						num = num2;
						result = i;
						text = text3;
					}
				}
			}
			pickId = result.ToString();
			sourceRule = text;
			return result;
		}

		public static bool CheckOptionForSubPageKeywords(object opt)
		{
			if (opt == null)
			{
				return false;
			}
			try
			{
				string optionTitle = GetOptionTitle(opt);
				string optionDescription = GetOptionDescription(opt);
				string optionTextKey = GetOptionTextKey(opt);
				string text = ((optionTitle ?? "") + " " + (optionDescription ?? "") + " " + (optionTextKey ?? "")).ToLowerInvariant();
				for (int i = 0; i < SubPageKeywords.Length; i++)
				{
					if (text.Contains(SubPageKeywords[i]))
					{
						return true;
					}
				}
				PropertyInfo propertyInfo = AccessTools.Property(opt.GetType(), "OnChosen");
				if (propertyInfo != null)
				{
					object value = propertyInfo.GetValue(opt, null);
					if (value is Delegate)
					{
						Delegate @delegate = (Delegate)value;
						string text2 = ((@delegate.Method != null) ? @delegate.Method.Name.ToLowerInvariant() : "");
						string text3 = ((@delegate.Target != null) ? @delegate.Target.GetType().Name.ToLowerInvariant() : "");
						string text4 = text2 + " " + text3;
						for (int i = 0; i < SubPageKeywords.Length; i++)
						{
							if (text4.Contains(SubPageKeywords[i]))
							{
								return true;
							}
						}
					}
				}
			}
			catch
			{
			}
			return false;
		}

		public static string GetOptionTitle(object opt)
		{
			if (opt == null)
			{
				return "";
			}
			try
			{
				PropertyInfo propertyInfo = AccessTools.Property(opt.GetType(), "Title");
				object obj = ((propertyInfo != null) ? propertyInfo.GetValue(opt, null) : null);
				return (obj != null) ? obj.ToString() : "";
			}
			catch
			{
				return "";
			}
		}

		public static string GetOptionDescription(object opt)
		{
			if (opt == null)
			{
				return "";
			}
			try
			{
				PropertyInfo propertyInfo = AccessTools.Property(opt.GetType(), "Description");
				object obj = ((propertyInfo != null) ? propertyInfo.GetValue(opt, null) : null);
				return (obj != null) ? obj.ToString() : "";
			}
			catch
			{
				return "";
			}
		}

		public static string GetOptionTextKey(object opt)
		{
			if (opt == null)
			{
				return "";
			}
			try
			{
				PropertyInfo propertyInfo = AccessTools.Property(opt.GetType(), "TextKey");
				object obj = ((propertyInfo != null) ? propertyInfo.GetValue(opt, null) : null);
				return (obj != null) ? obj.ToString() : "";
			}
			catch
			{
				return "";
			}
		}

		public static bool GetOptionIsLocked(object opt)
		{
			if (opt == null)
			{
				return false;
			}
			try
			{
				PropertyInfo propertyInfo = AccessTools.Property(opt.GetType(), "IsLocked");
				return propertyInfo != null && (bool)propertyInfo.GetValue(opt, null);
			}
			catch
			{
				return false;
			}
		}

		public static bool AreOptionsChanged(IList oldOpts, IList newOpts)
		{
			if (oldOpts == null && newOpts == null)
			{
				return false;
			}
			if (oldOpts == null || newOpts == null)
			{
				return true;
			}
			if (oldOpts.Count != newOpts.Count)
			{
				return true;
			}
			for (int i = 0; i < oldOpts.Count; i++)
			{
				string optionTitle = GetOptionTitle(oldOpts[i]);
				string optionTitle2 = GetOptionTitle(newOpts[i]);
				if (optionTitle != optionTitle2)
				{
					return true;
				}
			}
			return false;
		}

		public static void TripSubPageAndHandover(Player p2, string kind, string fingerprint, string subPageKind)
		{
			if (TurnCoordinator.IsInEventRoom())
			{
				GD.Print(string.Format("[AiTeammate][Event] trip-subpage-suppressed in event room (kind={0}, subPage={1}) -> keeping P1 foreground", kind, subPageKind));
				return;
			}
			AutopilotFuse.TripCircuit(kind, fingerprint);
			GD.Print(string.Format("[AiTeammate][Flow] event non-terminal sub-page detected (kind={0}). Circuit tripped open -> yielding control to manual user UI.", subPageKind));
			ModEntry.SuppressControlSwitchUi = false;
			IsSubPageManualInteracting = true;
			if (p2 != null)
			{
				TurnFlowPatches.SwitchControlToPlayer(p2.NetId, "wakuu-subpage-manual", false);
			}
		}

		public static int EvaluateEventOptionFallback(Player p2, IList curOpts, out string pickId)
		{
			return EvaluateEventOptionFallback(p2, null, curOpts, out pickId);
		}

		public static int EvaluateEventOptionFallback(Player p2, object p2Event, IList curOpts, out string pickId)
		{
			pickId = "0";
			if (curOpts == null || curOpts.Count == 0)
			{
				return 0;
			}
			RunState rs = ((RunManager.Instance != null) ? RunManager.Instance.DebugOnlyGetState() : null);
			EventModel eventModel = p2Event as EventModel;
			string text = ((eventModel != null) ? eventModel.GetType().Name : "");
			int num = -1;
			int firstUnlockedIdx = -1;
			double num2 = double.MinValue;
			string text2 = "";
			for (int i = 0; i < curOpts.Count; i++)
			{
				object obj = curOpts[i];
				if (obj != null && !GetOptionIsLocked(obj))
				{
					if (firstUnlockedIdx < 0)
					{
						firstUnlockedIdx = i;
					}
					EventDecisionContext eventDecisionContext = EventRuntimeExtractor.FromLive(p2, rs, eventModel, obj as EventOption);
					if (string.IsNullOrEmpty(eventDecisionContext.TextKey))
					{
						eventDecisionContext.TextKey = GetOptionTextKey(obj);
					}
					if (string.IsNullOrEmpty(eventDecisionContext.OptionTitle) && string.IsNullOrEmpty(eventDecisionContext.OptionDescription))
					{
						eventDecisionContext.OptionTitle = GetOptionTitle(obj);
						eventDecisionContext.OptionDescription = GetOptionDescription(obj);
					}
					double num3 = EventDecisionEvaluator.ScoreOption(text, eventDecisionContext.TextKey, eventDecisionContext);
					if (!(num3 <= -9000.0) && num3 > num2)
					{
						num2 = num3;
						num = i;
						EventOptionOutcome eventOptionOutcome = EventDecisionEvaluator.OutcomeFor(text, eventDecisionContext.TextKey, eventDecisionContext);
						text2 = eventOptionOutcome.Summary;
						pickId = GetP2OptionPickId(obj, i);
					}
				}
			}
			if (num < 0)
			{
				num = (firstUnlockedIdx >= 0) ? firstUnlockedIdx : 0;
				pickId = GetP2OptionPickId(curOpts[num], num);
			}
			try
			{
				string msg = string.Format(CultureInfo.InvariantCulture, "[AiTeammate][Event] P2 event={0} chosen={1} key={2} net={3:F1} detail={4}", string.IsNullOrEmpty(text) ? "unknown" : text, num, pickId, num2, text2);
				LocalDuoHost.LogInfo(msg);
			}
			catch
			{
			}
			return num;
		}

		private static LocalDuoHost.EventOptionContext BuildEventContext(Player p2)
		{
			LocalDuoHost.EventOptionContext eventOptionContext = new LocalDuoHost.EventOptionContext();
			try
			{
				int num = int.MaxValue;
				int num2 = 1;
				if (p2 != null && p2.Creature != null)
				{
					eventOptionContext.CurrentHp = p2.Creature.CurrentHp;
					eventOptionContext.MaxHp = Math.Max(1, p2.Creature.MaxHp);
				}
				RunState runState = ((RunManager.Instance != null) ? RunManager.Instance.DebugOnlyGetState() : null);
				if (runState != null && runState.Players != null)
				{
					for (int i = 0; i < runState.Players.Count; i++)
					{
						Player player = runState.Players[i];
						if (player != null && player.Creature != null)
						{
							int num3 = Math.Max(1, player.Creature.MaxHp);
							int currentHp = player.Creature.CurrentHp;
							if (currentHp < num)
							{
								num = currentHp;
								num2 = num3;
							}
						}
					}
				}
				if (num != int.MaxValue && num2 > 0)
				{
					eventOptionContext.MinTeamHpRatio = (double)num / (double)num2;
				}
				else
				{
					eventOptionContext.MinTeamHpRatio = ((eventOptionContext.MaxHp > 0) ? ((double)eventOptionContext.CurrentHp / (double)eventOptionContext.MaxHp) : 1.0);
				}
				eventOptionContext.HpRatio = ((eventOptionContext.MaxHp > 0) ? ((double)eventOptionContext.CurrentHp / (double)eventOptionContext.MaxHp) : 1.0);
				if (p2 != null)
				{
					eventOptionContext.Gold = p2.Gold;
					if (p2.Deck != null && p2.Deck.Cards != null)
					{
						for (int j = 0; j < p2.Deck.Cards.Count; j++)
						{
							CardModel cardModel = p2.Deck.Cards[j];
							if (cardModel == null || cardModel.Id == null)
							{
								continue;
							}
							string text = ((cardModel.Id.Entry != null) ? cardModel.Id.Entry.ToUpperInvariant() : "");
							if (cardModel.Type == CardType.Curse)
							{
								eventOptionContext.CurseCount++;
							}
							if (text.Contains("STRIKE") || text.Contains("DEFEND"))
							{
								eventOptionContext.BasicCardCount++;
							}
							if (cardModel.Type != CardType.Attack && cardModel.Type != CardType.Power)
							{
								continue;
							}
							try
							{
								if (cardModel.IsUpgradable && !cardModel.IsUpgraded)
								{
									eventOptionContext.UnupgradedKeyCount++;
								}
							}
							catch
							{
							}
						}
					}
				}
			}
			catch
			{
			}
			return eventOptionContext;
		}

		private static string GetEventIdentity(object p2Event)
		{
			try
			{
				PropertyInfo propertyInfo = AccessTools.Property(p2Event.GetType(), "TextKey");
				if (propertyInfo != null)
				{
					object value = propertyInfo.GetValue(p2Event, null);
					if (value != null)
					{
						return value.ToString();
					}
				}
			}
			catch
			{
			}
			return p2Event.GetType().FullName;
		}

		public static bool ResolveAllBotsPendingEvent(object synchronizer)
		{
			if (ObserverMode.IsObserverOnlyActive() || synchronizer == null)
			{
				return false;
			}
			List<Player> managedBotPlayers = LocalSquadManager5_209.GetManagedBotPlayers(GetRunState());
			if (managedBotPlayers.Count == 0)
			{
				Player player = GetPlayer2();
				if (player == null)
				{
					return false;
				}
				return ResolveP2PendingEvent(synchronizer, player);
			}
			for (int i = 0; i < managedBotPlayers.Count; i++)
			{
				Player player2 = managedBotPlayers[i];
				if (player2 != null)
				{
					object obj = FindP2EventForResolver(synchronizer, player2);
					if (obj != null && !GetEventBoolProperty(obj, "IsFinished"))
					{
						return ResolveP2PendingEvent(synchronizer, player2);
					}
				}
			}
			return false;
		}

		public static bool ResolveP2PendingEvent(object synchronizer, Player p2)
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return false;
				}
				if (synchronizer == null || p2 == null)
				{
					return false;
				}
				if (P2EventSubmitInProgress)
				{
					return false;
				}
				if (!TurnCoordinator.CheckAndRecoverRunIdentity("ResolveP2PendingEvent"))
				{
					if (ShouldLogEventController("p2-event-resolve-blocked", "identity-drift"))
					{
						GD.Print("[AiTeammate][Flow] p2-event-resolve-blocked reason=identity-drift-recovering-to-p1");
					}
					return false;
				}
				if (TurnCoordinator.IsEnteringRoom)
				{
					return false;
				}
				PropertyInfo propertyInfo = AccessTools.Property(synchronizer.GetType(), "IsShared");
				bool flag = false;
				try
				{
					flag = propertyInfo != null && (bool)propertyInfo.GetValue(synchronizer, null);
				}
				catch (Exception)
				{
					return false;
				}
				if (flag)
				{
					if (ShouldLogEventController("shared-event-auto-proxied", "shared"))
					{
						GD.Print("[AiTeammate][Flow] shared-event-auto-proxied");
					}
					return true;
				}
				string generation = CurrentRunGeneration();
				ResetP2EventMachineIfActChanged();
				object obj = FindP2EventForResolver(synchronizer, p2);
				if (obj == null)
				{
					if (P2EventRef == null && P2EventState == P2EventMachineState.Idle)
					{
						return false;
					}
					bool flag2 = P2EventState == P2EventMachineState.Submitted || P2EventState == P2EventMachineState.WaitingSubPage;
					bool flag3 = P2EventPendingTask == null || P2EventPendingTask.IsCompleted;
					bool flag4 = P2EventChosenOption != null && GetOptionWasChosen(P2EventChosenOption);
					if (flag2 && !flag3 && !flag4)
					{
						AbortP2Event(p2, "event-object-lost");
						ResetP2EventMachine();
						return true;
					}
					if (P2EventState == P2EventMachineState.PendingInitial && P2EventSubmitCount == 0)
					{
						ResetP2EventMachine();
						return false;
					}
					string fingerprint = P2EventFingerprint ?? P2EventLastSubmittedFingerprint ?? "event-object-gone";
					CompleteP2Event(p2, fingerprint, "event-object-gone");
					ResetP2EventMachine();
					return false;
				}
				string eventIdentity = GetEventIdentity(obj);
				if (P2EventRef == null || !object.ReferenceEquals(P2EventRef, obj) || !string.Equals(P2EventId, eventIdentity, StringComparison.Ordinal))
				{
					if (P2EventState == P2EventMachineState.Submitted || P2EventState == P2EventMachineState.WaitingSubPage || P2EventState == P2EventMachineState.PendingNextChoice)
					{
						GD.Print("[AiTeammate][Event] event-choice-abort owner=P2 reason=event-replaced");
						ReleaseP2EventGates(p2, "event-replaced");
					}
					StartP2EventMachine(obj, eventIdentity, generation);
				}
				P2EventRef = obj;
				CurrentEventId = eventIdentity;
				bool eventBoolProperty = GetEventBoolProperty(obj, "IsFinished");
				IList eventOptions = GetEventOptions(obj);
				int num = ((eventOptions != null) ? eventOptions.Count : 0);
				string text = ComputeOptionsFingerprint(eventOptions);
				int p2EventPageOrdinal = P2EventPageOrdinal;
				string text2 = BuildP2EventFingerprint(p2, generation, eventIdentity, p2EventPageOrdinal, eventOptions);
				if (eventBoolProperty)
				{
					CompleteP2Event(p2, text2, "native-IsFinished");
					return true;
				}
				if (P2EventState == P2EventMachineState.Completed)
				{
					return false;
				}
				if (IsSubPageManualInteracting && P2EventState != P2EventMachineState.WaitingSubPage)
				{
					return false;
				}
				if (P2EventState == P2EventMachineState.FailedOpen)
				{
					return false;
				}
				if (P2EventState == P2EventMachineState.WaitingSubPage)
				{
					bool flag5 = IsP2EventSubChoiceInFlight(p2);
					bool flag6 = P2EventPendingTask != null && !P2EventPendingTask.IsCompleted;
					if (flag5 || flag6)
					{
						double num2 = ((P2EventSubChoiceTime == DateTime.MinValue) ? 0.0 : (DateTime.UtcNow - P2EventSubChoiceTime).TotalSeconds);
						if (num2 > 15.0)
						{
							AbortP2Event(p2, "subchoice-timeout");
							return true;
						}
						return true;
					}
					if (GetEventBoolProperty(obj, "IsFinished"))
					{
						CompleteP2Event(p2, BuildP2EventFingerprint(p2, generation, eventIdentity, p2EventPageOrdinal, eventOptions), "native-IsFinished-after-subchoice");
						return true;
					}
					bool flag7 = !string.Equals(text, P2EventLastOptionsFingerprint, StringComparison.Ordinal);
					bool flag8 = num != P2EventLastOptionCount;
					P2EventPageOrdinal++;
					CurrentEventPage = P2EventPageOrdinal;
					RecordP2EventUsedIndex(ComputeOptionsTextKeys(eventOptions), P2EventChosenIndex);
					GD.Print(string.Format("[AiTeammate][Event] event-choice-observed owner=P2 page={0} optionCount={1} optionsChanged={2} isFinished={3} nativeWasChosen={4} subChoice={5}", p2EventPageOrdinal, num, flag7 || flag8, false, P2EventChosenOption != null && GetOptionWasChosen(P2EventChosenOption), flag5));
					LogP2EventChoiceResolved(p2, "subchoice-completed");
					P2EventEmptySince = DateTime.MinValue;
					P2EventSubmitTime = DateTime.UtcNow;
					string fingerprint2 = BuildP2EventFingerprint(p2, generation, eventIdentity, P2EventPageOrdinal, eventOptions);
					SetP2EventState(P2EventMachineState.PendingNextChoice, fingerprint2);
					return true;
				}
				if (P2EventState == P2EventMachineState.Submitted)
				{
					bool flag9 = P2EventPendingTask != null;
					bool flag3 = flag9 && P2EventPendingTask.IsCompleted;
					bool flag10 = P2EventChosenOption != null && GetOptionWasChosen(P2EventChosenOption);
					bool flag11 = IsP2EventSubChoiceInFlight(p2);
					bool flag12 = !string.Equals(text, P2EventLastOptionsFingerprint, StringComparison.Ordinal);
					bool flag13 = num != P2EventLastOptionCount;
					bool flag14 = flag12 || flag13;
					if (flag11)
					{
						P2EventSubChoiceTime = DateTime.UtcNow;
						SetP2EventState(P2EventMachineState.WaitingSubPage, P2EventLastSubmittedFingerprint ?? text2);
						return true;
					}
					double num3 = ((P2EventSubmitTime == DateTime.MinValue) ? 0.0 : (DateTime.UtcNow - P2EventSubmitTime).TotalSeconds);
					if (!flag9)
					{
						if (num3 <= 2.0 && !flag14)
						{
							return true;
						}
						if (!flag10 && !flag14)
						{
							AbortP2Event(p2, "native-not-confirmed-2s");
							return true;
						}
					}
					else if (!flag3)
					{
						if (num3 > 2.0)
						{
							AbortP2Event(p2, flag10 ? "backend-timeout-2s" : "native-not-confirmed-2s");
							return true;
						}
						return true;
					}
					if (GetEventBoolProperty(obj, "IsFinished"))
					{
						CompleteP2Event(p2, BuildP2EventFingerprint(p2, generation, eventIdentity, p2EventPageOrdinal, eventOptions), "native-IsFinished-after-task");
						return true;
					}
					P2EventConfirmedFingerprints.Add(P2EventLastSubmittedFingerprint ?? text2);
					P2EventPageOrdinal++;
					CurrentEventPage = P2EventPageOrdinal;
					GD.Print(string.Format("[AiTeammate][Event] event-choice-observed owner=P2 page={0} optionCount={1} optionsChanged={2} isFinished={3} nativeWasChosen={4} subChoice={5}", p2EventPageOrdinal, num, flag12 || flag13, false, flag10, flag11));
					LogP2EventChoiceResolved(p2, flag10 ? "native-was-chosen" : "task-completed");
					if (P2EventSubmitCount >= 8)
					{
						AbortP2Event(p2, "max-choices");
						return true;
					}
					P2EventEmptySince = DateTime.MinValue;
					P2EventSubmitTime = DateTime.UtcNow;
					string fingerprint2 = BuildP2EventFingerprint(p2, generation, eventIdentity, P2EventPageOrdinal, eventOptions);
					SetP2EventState(P2EventMachineState.PendingNextChoice, fingerprint2);
					return true;
				}
				if (P2EventState == P2EventMachineState.Idle)
				{
					SetP2EventState(P2EventMachineState.PendingInitial, text2);
				}
				if (eventOptions == null || eventOptions.Count == 0)
				{
					// v1.5.0-S3: Do not race against Act 2+ NAncientEventLayout dialogue advancing (0.5~1.5s);
					// hold/reset empty-options timer while ancient cutscene is actively playing.
					if (LocalDuoHost.IsAncientDialogueActivelyPlaying(2.5))
					{
						P2EventEmptySince = DateTime.MinValue;
						return true;
					}
					if (P2EventEmptySince == DateTime.MinValue)
					{
						P2EventEmptySince = DateTime.UtcNow;
					}
					double totalSeconds = (DateTime.UtcNow - P2EventEmptySince).TotalSeconds;
					if (totalSeconds >= P2EventEmptyOptionsTimeoutSeconds)
					{
						AbortP2Event(p2, "empty-options-timeout");
						return true;
					}
					return true;
				}
				string text3 = (P2EventFingerprint = BuildP2EventFingerprint(p2, generation, eventIdentity, P2EventPageOrdinal, eventOptions));
				if (P2EventAbortedFingerprints.Contains(text3))
				{
					return true;
				}
				if (P2EventConfirmedFingerprints.Contains(text3) || P2EventSubmittedFingerprints.Contains(text3))
				{
					if (P2EventDedupLogged.Add(text3))
					{
						GD.Print(string.Format("[AiTeammate][Event] event-choice-duplicate-suppressed key={0}", text3));
					}
					return true;
				}
				if (P2EventSubmitCount >= 8)
				{
					AbortP2Event(p2, "max-choices");
					return true;
				}
				bool flag15 = obj is AncientEventModel || obj.GetType().Name.Contains("Ancient");
				string text4 = (flag15 ? "neow" : "event");
				string pickId;
				string source;
				string reason;
				int num4 = PickP2EventOption(p2, obj, eventOptions, flag15, out pickId, out source, out reason);
				if (num4 < 0 || num4 >= eventOptions.Count)
				{
					AbortP2Event(p2, "no-viable-option");
					return true;
				}
				if (string.Equals(reason, "repeatable-options-exhausted", StringComparison.Ordinal))
				{
					AbortP2Event(p2, "repeatable-options-exhausted");
					return true;
				}
				if (GetEventBoolProperty(obj, "IsFinished"))
				{
					if (ShouldLogEventController("event-submit-already-finished", eventIdentity))
					{
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Event] event-submit-already-finished-suppressed owner=P{0} ev={1}", p2.NetId, eventIdentity));
					}
					CompleteP2Event(p2, text3, "native-IsFinished-before-submit");
					return true;
				}
				MethodInfo methodInfo = AccessTools.Method(synchronizer.GetType(), "ChooseOptionForEvent", new Type[2]
				{
					typeof(Player),
					typeof(int)
				});
				if (methodInfo == null)
				{
					AbortP2Event(p2, "native-api-missing");
					return true;
				}
				P2EventLastSubmittedFingerprint = text3;
				P2EventLastOptionsFingerprint = text;
				P2EventLastOptionCount = num;
				P2EventChosenIndex = num4;
				P2EventChosenOption = eventOptions[num4];
				P2EventSubmitCount++;
				P2EventSubmitTime = DateTime.UtcNow;
				P2EventSubChoiceTime = DateTime.MinValue;
				P2EventEmptySince = DateTime.MinValue;
				P2EventPendingTask = null;
				P2EventSubmitInProgress = true;
				P2EventSubmittedFingerprints.Add(text3);
				RecordP2EventUsedIndex(ComputeOptionsTextKeys(eventOptions), num4);
				LastChildCardChoiceCompleted = false;
				SetP2EventState(P2EventMachineState.Submitted, text3);
				GD.Print(string.Format("[AiTeammate][Event] event-p2-choice-begin owner=P2 page={0}", P2EventPageOrdinal));
				GD.Print(string.Format("[AiTeammate][Flow] p2-choice-offer kind={0} owner=P2 page={1} options={2} pick={3}", text4, P2EventPageOrdinal, eventOptions.Count, pickId));
				GD.Print(string.Format("[AiTeammate][Event] event-choice-submit owner=P2 key={0} pick={1} source={2} reason={3}", text3, num4, source, reason));
				try
				{
					List<string> list = new List<string>();
					for (int i = 0; i < eventOptions.Count; i++)
					{
						list.Add("EV:" + eventIdentity + ":" + i);
					}
					LocalDuoHost.EventOptionContext eventOptionContext = BuildEventContext(p2);
					string text5 = LocalDuoHost.EventHpBucket(eventOptionContext.HpRatio);
					string text6 = "UNKNOWN";
					if (num4 >= 0 && num4 < eventOptions.Count)
					{
						object opt = eventOptions[num4];
						string key = GetOptionTextKey(opt) ?? "";
						string text7 = (GetOptionTitle(opt) ?? "") + " " + (GetOptionDescription(opt) ?? "");
						text6 = LocalDuoHost.EventSemanticTag(LocalDuoHost.ClassifyEventSemantic(key, text7));
					}
					string extraFieldsJson = string.Format(CultureInfo.InvariantCulture, "\"ev_id\":\"{0}\",\"ev_idx\":{1},\"ev_sem\":\"{2}\",\"hp_bucket\":\"{3}\",\"ev_gold\":{4},\"ev_curses\":{5}", eventIdentity, num4, text6, text5, eventOptionContext.Gold, eventOptionContext.CurseCount);
					MacroTraceRecorder.RecordDecision("P2", "event_choice", list, "EV:" + eventIdentity + ":" + num4, source ?? "fallback", extraFieldsJson);
				}
				catch
				{
				}
				GD.Print(string.Format("[AiTeammate][Event] event-choice-wait-backend key={0}", text3));
				if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(p2))
				{
					NetHostGameService hostSvc = HybridRoomRoster.GetActiveHostService();
					if (hostSvc != null && hostSvc.IsConnected)
					{
						var evMsg = new MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.OptionIndexChosenMessage();
						evMsg.type = MegaCrit.Sts2.Core.Multiplayer.Messages.Game.Sync.OptionIndexType.Event;
						evMsg.optionIndex = (uint)num4;
						evMsg.location = HybridVirtualPeerPump.GetSafeCurrentRunLocation();
						HybridVirtualPeerPump.EnqueueLocationSettledBotMessage(hostSvc, p2.NetId, evMsg, delegate(RunLocation settledLoc)
						{
							evMsg.location = settledLoc;
							return evMsg;
						}, "EventOptionChosen");
						P2EventSubmitInProgress = false;
						GD.Print(string.Format("[AiTeammate][Hybrid] Bot P{0} routed Event OptionIndexChosenMessage idx={1}", p2.NetId, num4));
						return true;
					}
				}
				int p2PendingOptionTaskCount = GetP2PendingOptionTaskCount(synchronizer);
				try
				{
					methodInfo.Invoke(synchronizer, new object[2] { p2, num4 });
				}
				catch (Exception ex2)
				{
					P2EventSubmitInProgress = false;
					string text8 = ex2.ToString();
					if (text8.IndexOf("Event is not in progress", StringComparison.OrdinalIgnoreCase) >= 0 || text8.IndexOf("already finished", StringComparison.OrdinalIgnoreCase) >= 0)
					{
						GD.Print("[AiTeammate][Event] event-not-in-progress caught: leaving state machine to re-read native finish state");
						return true;
					}
					GD.PrintErr("[AiTeammate][Event] chooseOptMethod exception: " + ex2);
					AbortP2Event(p2, "native-exception");
					return true;
				}
				finally
				{
					P2EventSubmitInProgress = false;
				}
				P2EventPendingTask = CaptureP2PendingOptionTask(synchronizer, p2PendingOptionTaskCount);
				return true;
			}
			catch (Exception ex2)
			{
				GD.PrintErr("[AiTeammate][Flow] ResolveP2PendingEvent exception: " + ex2);
				try
				{
					AbortP2Event(p2, "native-exception");
				}
				catch
				{
				}
				return true;
			}
			finally
			{
				P2EventSubmitInProgress = false;
			}
		}

		private static object FindP2EventForResolver(object synchronizer, Player p2)
		{
			try
			{
				MethodInfo methodInfo = AccessTools.Method(synchronizer.GetType(), "GetEventForPlayer", new Type[1] { typeof(Player) });
				if (methodInfo != null)
				{
					object obj = methodInfo.Invoke(synchronizer, new object[1] { p2 });
					if (obj != null)
					{
						return obj;
					}
				}
			}
			catch
			{
			}
			try
			{
				PropertyInfo propertyInfo = AccessTools.Property(synchronizer.GetType(), "Events");
				IEnumerable enumerable = ((propertyInfo != null) ? (propertyInfo.GetValue(synchronizer, null) as IEnumerable) : null);
				if (enumerable != null)
				{
					foreach (object item in enumerable)
					{
						if (item != null)
						{
							PropertyInfo propertyInfo2 = AccessTools.Property(item.GetType(), "Owner");
							Player player = ((propertyInfo2 != null) ? (propertyInfo2.GetValue(item, null) as Player) : null);
							if (player != null && (player == p2 || player.NetId == p2.NetId || player.NetId == TurnCoordinator.GetPlayer2NetId()))
							{
								return item;
							}
						}
					}
				}
			}
			catch
			{
			}
			return null;
		}

		private static bool GetEventBoolProperty(object ev, string name)
		{
			try
			{
				PropertyInfo propertyInfo = AccessTools.Property(ev.GetType(), name);
				if (propertyInfo == null)
				{
					propertyInfo = ev.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				}
				if (propertyInfo != null)
				{
					object value = propertyInfo.GetValue(ev, null);
					if (value is bool)
					{
						return (bool)value;
					}
				}
			}
			catch
			{
			}
			return false;
		}

		private static IList GetEventOptions(object ev)
		{
			try
			{
				PropertyInfo propertyInfo = AccessTools.Property(ev.GetType(), "CurrentOptions");
				if (propertyInfo == null)
				{
					propertyInfo = ev.GetType().GetProperty("CurrentOptions", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				}
				if (propertyInfo != null)
				{
					return propertyInfo.GetValue(ev, null) as IList;
				}
			}
			catch
			{
			}
			return null;
		}

		private static bool GetOptionWasChosen(object opt)
		{
			if (opt == null)
			{
				return false;
			}
			try
			{
				PropertyInfo propertyInfo = AccessTools.Property(opt.GetType(), "WasChosen");
				if (propertyInfo == null)
				{
					propertyInfo = opt.GetType().GetProperty("WasChosen", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				}
				if (propertyInfo != null)
				{
					object value = propertyInfo.GetValue(opt, null);
					if (value is bool)
					{
						return (bool)value;
					}
				}
			}
			catch
			{
			}
			return false;
		}

		private static IList GetP2PendingOptionTasks(object synchronizer)
		{
			try
			{
				FieldInfo fieldInfo = AccessTools.Field(synchronizer.GetType(), "_pendingOptionTasks");
				return (fieldInfo != null) ? (fieldInfo.GetValue(synchronizer) as IList) : null;
			}
			catch
			{
				return null;
			}
		}

		private static int GetP2PendingOptionTaskCount(object synchronizer)
		{
			IList p2PendingOptionTasks = GetP2PendingOptionTasks(synchronizer);
			return (p2PendingOptionTasks != null) ? p2PendingOptionTasks.Count : 0;
		}

		private static Task CaptureP2PendingOptionTask(object synchronizer, int countBefore)
		{
			IList p2PendingOptionTasks = GetP2PendingOptionTasks(synchronizer);
			if (p2PendingOptionTasks == null || p2PendingOptionTasks.Count <= countBefore)
			{
				return null;
			}
			return p2PendingOptionTasks[p2PendingOptionTasks.Count - 1] as Task;
		}

		private static bool IsP2EventSubChoiceInFlight(Player p2)
		{
			if (TurnCoordinator.P2PendingChoiceCount > 0)
			{
				return true;
			}
			if (RewardGateActive)
			{
				return true;
			}
			return false;
		}

		private static string ComputeOptionsTextKeys(IList options)
		{
			if (options == null || options.Count == 0)
			{
				return "empty";
			}
			List<string> list = new List<string>();
			for (int i = 0; i < options.Count; i++)
			{
				object obj = options[i];
				string text = ((obj != null) ? GetOptionTextKey(obj) : "");
				if (string.IsNullOrEmpty(text))
				{
					text = "idx" + i;
				}
				list.Add(i + ":" + text);
			}
			return string.Join(";", list.ToArray());
		}

		private static string BuildP2EventFingerprint(Player p2, string generation, string eventId, int page, IList opts)
		{
			return string.Format("{0}|owner=P2:{1}|event={2}|page={3}|options={4}|keys={5}", generation ?? "no-generation", (p2 != null) ? p2.NetId : 0, eventId ?? "unknown", page, ComputeOptionsFingerprint(opts), ComputeOptionsTextKeys(opts));
		}

		private static void RecordP2EventUsedIndex(string optionSetKey, int index)
		{
			if (index >= 0)
			{
				string key = optionSetKey ?? "empty";
				HashSet<int> value;
				if (!P2EventUsedIndicesByOptions.TryGetValue(key, out value))
				{
					value = new HashSet<int>();
					P2EventUsedIndicesByOptions[key] = value;
				}
				value.Add(index);
			}
		}

		private static string GetP2OptionPickId(object opt, int idx)
		{
			string optionTitle = GetOptionTitle(opt);
			if (!string.IsNullOrEmpty(optionTitle))
			{
				return optionTitle;
			}
			string optionTextKey = GetOptionTextKey(opt);
			if (!string.IsNullOrEmpty(optionTextKey))
			{
				return optionTextKey;
			}
			return idx.ToString();
		}

		private static bool IsExitLikeOption(object opt)
		{
			string text = ((GetOptionTitle(opt) ?? "") + " " + (GetOptionTextKey(opt) ?? "") + " " + (GetOptionDescription(opt) ?? "")).ToLowerInvariant();
			return text.Contains("exit") || text.Contains("leave") || text.Contains("proceed") || text.Contains("continue") || text.Contains("离开") || text.Contains("退出") || text.Contains("继续") || text.Contains("离去");
		}

		private static int FindUnusedP2EventOption(IList opts, HashSet<int> used)
		{
			int num = -1;
			for (int i = 0; i < opts.Count; i++)
			{
				if (used != null && used.Contains(i))
				{
					continue;
				}
				object obj = opts[i];
				if (obj != null && !GetOptionIsLocked(obj))
				{
					if (IsExitLikeOption(obj))
					{
						return i;
					}
					if (num < 0)
					{
						num = i;
					}
				}
			}
			return num;
		}

		private static int PickP2EventOption(Player p2, object p2Event, IList curOpts, bool isAncient, out string pickId, out string source, out string reason)
		{
			pickId = "0";
			source = "fallback";
			reason = "fallback";
			if (curOpts == null || curOpts.Count == 0)
			{
				return -1;
			}
			if (ObserverMode.IsObserverOnlyActive())
			{
				source = "observer";
				reason = "observer-only-readonly";
				return -1;
			}
			if (curOpts.Count == 1)
			{
				object obj = curOpts[0];
				bool flag = false;
				try
				{
					PropertyInfo propertyInfo = AccessTools.Property(obj.GetType(), "IsProceed");
					flag = propertyInfo != null && (bool)propertyInfo.GetValue(obj, null);
				}
				catch
				{
				}
				pickId = GetP2OptionPickId(obj, 0);
				source = "dialogue";
				reason = (flag ? "proceed" : "single-option");
				return 0;
			}
			int chosenIdx = -1;
			bool flag2 = false;
			bool bypassToSafeModFallback = p2Event is EventModel
				&& !isAncient
				&& ModTextSemanticScorer.IsThirdPartyModEntity((EventModel)p2Event)
				&& UnknownModEventSafeFallback;
			if (!bypassToSafeModFallback && AlphaDefectMacroEngine.IsActiveForPlayer(p2) && (isAncient || AlphaDefectSessionManager.IsEventCanaryEnabled()))
			{
				try
				{
					EventModel adEvModel = p2Event as EventModel;
					List<EventOption> adOpts = new List<EventOption>(curOpts.Count);
					List<int> adValid = new List<int>();
					for (int bi = 0; bi < curOpts.Count; bi++)
					{
						EventOption eo = curOpts[bi] as EventOption;
						adOpts.Add(eo);
						if (eo != null && !eo.IsLocked) adValid.Add(bi);
					}
					MacroDecisionResult adRes = isAncient
						? AlphaDefectMacroEngine.EvaluateAncientEventRelic(p2, GetRunState() as RunState, adEvModel, adOpts, adValid)
						: AlphaDefectMacroEngine.EvaluateEvent(p2, GetRunState() as RunState, adEvModel, adOpts);
					if (adRes.Success && adRes.ChosenIndex >= 0 && adRes.ChosenIndex < curOpts.Count
						&& (adOpts[adRes.ChosenIndex] == null || adOpts[adRes.ChosenIndex].WillKillPlayer == null || !adOpts[adRes.ChosenIndex].WillKillPlayer(p2)))
					{
						chosenIdx = adRes.ChosenIndex;
						pickId = adRes.ChosenLabel ?? GetP2OptionPickId(curOpts[chosenIdx], chosenIdx);
						source = "alphadefect_onnx";
						reason = "alphadefect_onnx";
						flag2 = true;
						List<string> evCands = new List<string>(adOpts.Count);
						for (int ei = 0; ei < adOpts.Count; ei++)
						{
							evCands.Add(adOpts[ei] != null && !string.IsNullOrEmpty(adOpts[ei].TextKey) ? adOpts[ei].TextKey : ("opt_" + ei));
						}
						MacroTraceRecorder.RecordDecision("P" + p2.NetId, "event_choice", evCands, pickId, "alphadefect_onnx",
							AlphaDefectMacroEngine.BuildAttributionFieldsJson(adRes, p2));
					}
					else if (!adRes.Success && !string.IsNullOrEmpty(adRes.FallbackReason))
					{
						HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p2-model-event fallback reason=" + adRes.FallbackReason);
					}
				}
				catch (Exception exAdModEv)
				{
					HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p2-model-event fallback: " + exAdModEv.GetType().Name + ": " + exAdModEv.Message);
				}
			}
			if (!bypassToSafeModFallback && !flag2 && !EventStrategistMissing)
			{
				flag2 = TryEvaluateEventViaStrategist(p2, p2Event, curOpts, isAncient, out chosenIdx, out pickId, out source, out reason);
			}
			if (!flag2)
			{
				string pickId2;
				int num = EvaluateEventOptionFallback(p2, p2Event, curOpts, out pickId2);
				if (num >= 0 && num < curOpts.Count)
				{
					chosenIdx = num;
					pickId = pickId2;
					source = "event-semantics";
					reason = "unified-evaluator";
					flag2 = true;
				}
			}
			if (isAncient && !flag2)
			{
				string sourceRule;
				int num2 = EvaluateAncientOptionHeuristic(p2, curOpts, out pickId, out sourceRule);
				if (num2 >= 0 && num2 < curOpts.Count)
				{
					chosenIdx = num2;
					source = sourceRule;
					reason = "neow-heuristic";
					flag2 = true;
				}
			}
			if (chosenIdx < 0 || chosenIdx >= curOpts.Count)
			{
				chosenIdx = EvaluateEventOptionFallback(p2, p2Event, curOpts, out pickId);
				source = "event-semantics";
				reason = "unified-evaluator";
			}
			if (chosenIdx < 0 || chosenIdx >= curOpts.Count)
			{
				chosenIdx = 0;
				pickId = GetP2OptionPickId(curOpts[0], 0);
				reason = "bounded-fallback";
				source = "fallback";
			}
			string key = ComputeOptionsTextKeys(curOpts);
			HashSet<int> value;
			if (P2EventUsedIndicesByOptions.TryGetValue(key, out value) && value != null && value.Contains(chosenIdx) && curOpts.Count > 1)
			{
				int num3 = FindUnusedP2EventOption(curOpts, value);
				if (num3 < 0)
				{
					reason = "repeatable-options-exhausted";
					return -1;
				}
				chosenIdx = num3;
				pickId = GetP2OptionPickId(curOpts[num3], num3);
				source = "state-machine";
				reason = "avoid-repeat";
			}
			return chosenIdx;
		}

		private static void LogP2EventChoiceResolved(Player p2, string reason)
		{
			string text = "event";
			GD.Print(string.Format("[AiTeammate][Event] event-choice-backend-confirmed key={0}", P2EventLastSubmittedFingerprint ?? P2EventFingerprint ?? "none"));
			GD.Print(string.Format("[AiTeammate][Event] event-p2-choice-resolved owner=P2 page={0}", P2EventPageOrdinal));
			GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind={0} pick={1} reason={2} source={3}", text, (P2EventChosenOption != null) ? GetP2OptionPickId(P2EventChosenOption, P2EventChosenIndex) : "0", reason ?? "resolved", "native"));
		}

		private static void CompleteP2Event(Player p2, string fingerprint, string reason)
		{
			if (P2EventState == P2EventMachineState.Completed)
			{
				return;
			}
			SetP2EventState(P2EventMachineState.Completed, fingerprint);
			GD.Print(string.Format("[AiTeammate][Event] event-finished owner=P2 finalPage={0} reason={1}", P2EventPageOrdinal, reason ?? "unknown"));
			P2EventPendingTask = null;
			P2EventChosenOption = null;
			P2EventChosenIndex = -1;
			P2EventManualTakeover = false;
			IsSubPageManualInteracting = false;
			try
			{
				TryCompleteEventRewardGate("event-completed");
			}
			catch
			{
			}
			try
			{
				ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
				if (player1NetId != 0)
				{
					TurnFlowPatches.SwitchControlToPlayer(player1NetId, "wakuu-p1-restore:event-completed", false);
				}
			}
			catch
			{
			}
		}

		private static void AbortP2Event(Player p2, string reason)
		{
			if (P2EventState != P2EventMachineState.FailedOpen)
			{
				string text = P2EventFingerprint ?? P2EventLastSubmittedFingerprint ?? "none";
				SetP2EventState(P2EventMachineState.FailedOpen, text);
				GD.Print(string.Format("[AiTeammate][Event] event-choice-abort owner=P2 reason={0}", reason ?? "unknown"));
				P2EventAbortedFingerprints.Add(text);
				P2EventPendingTask = null;
				P2EventChosenOption = null;
				P2EventChosenIndex = -1;
				IsSubPageManualInteracting = false;
				ReleaseP2EventGates(p2, reason);
			}
		}

		private static void ReleaseP2EventGates(Player p2, string reason)
		{
			try
			{
				ModEntry.SuppressControlSwitchUi = false;
			}
			catch
			{
			}
			P2EventManualTakeover = true;
			try
			{
				TryCompleteEventRewardGate("event-choice-abort");
			}
			catch
			{
			}
			try
			{
				if (RewardGateActive && RewardGateBackendCompleted)
				{
					ReleaseRewardGate("event-choice-abort");
				}
			}
			catch
			{
			}
			try
			{
				ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
				if (player1NetId != 0)
				{
					TurnFlowPatches.SwitchControlToPlayer(player1NetId, "wakuu-p1-restore:event-choice-abort", false);
				}
			}
			catch
			{
			}
			GD.Print(string.Format("[AiTeammate][Event] event-gate-release owner=P2 reason={0}", reason ?? "unknown"));
		}
	}

	public static class AutopilotFuse
	{
		private static Dictionary<string, int> OfferCounts = new Dictionary<string, int>();

		private static Dictionary<string, bool> OpenCircuits = new Dictionary<string, bool>();

		private static Dictionary<string, DateTime> ResolvedTimestamps = new Dictionary<string, DateTime>();

		public static Action<string> Sink;

		public static List<string> LogLines = new List<string>();

		public static bool IsOpen(string kind, string fingerprint)
		{
			return OpenCircuits.ContainsKey(kind + ":" + fingerprint);
		}

		public static bool TryBeginOffer(string kind, string fingerprint)
		{
			return TryBeginOffer(kind, fingerprint, false);
		}

		public static bool TryBeginOffer(string kind, string fingerprint, bool allowFastRepeatAfterResolved)
		{
			string text = kind + ":" + fingerprint;
			if (OpenCircuits.ContainsKey(text))
			{
				Log("[AiTeammate][Fuse] autopilot-circuit-blocked target=" + text + " (session-permanent)");
				return false;
			}
			DateTime value;
			if (!allowFastRepeatAfterResolved && ResolvedTimestamps.TryGetValue(text, out value))
			{
				double totalSeconds = (DateTime.UtcNow - value).TotalSeconds;
				if (totalSeconds < 2.0)
				{
					OpenCircuits[text] = true;
					Log("[AiTeammate][Fuse] autopilot-circuit-open target=" + text + " offers=2 (session-permanent)");
					return false;
				}
			}
			int value2 = 0;
			OfferCounts.TryGetValue(text, out value2);
			value2++;
			OfferCounts[text] = value2;
			if (value2 >= 2)
			{
				OpenCircuits[text] = true;
				Log("[AiTeammate][Fuse] autopilot-circuit-open target=" + text + " offers=" + value2 + " (session-permanent)");
				return false;
			}
			return true;
		}

		public static void MarkResolved(string kind, string fingerprint)
		{
			string key = kind + ":" + fingerprint;
			if (!OpenCircuits.ContainsKey(key))
			{
				OfferCounts.Remove(key);
				ResolvedTimestamps[key] = DateTime.UtcNow;
			}
		}

		public static void TripCircuit(string kind, string fingerprint)
		{
			string text = kind + ":" + fingerprint;
			OpenCircuits[text] = true;
			Log("[AiTeammate][Fuse] autopilot-circuit-open target=" + text + " offers=2 (session-permanent)");
		}

		private static void Log(string line)
		{
			try
			{
				Action<string> sink = Sink;
				if (sink != null)
				{
					sink(line);
				}
				else
				{
					LogLines.Add(line);
				}
			}
			catch
			{
			}
		}

		public static void ResetForTests()
		{
			OfferCounts.Clear();
			OpenCircuits.Clear();
			ResolvedTimestamps.Clear();
			LogLines.Clear();
		}

		public static void ResetAll()
		{
			OfferCounts.Clear();
			OpenCircuits.Clear();
			ResolvedTimestamps.Clear();
		}
	}

	public static class FlowPatches
	{
		public static class RunStartLifecyclePatches
		{
			public static void RunManagerLaunchPrefix()
			{
				if (!ObserverMode.IsObserverOnlyActive() && !ObserverMode.IsVanillaSingleplayerSilent())
				{
					TurnCoordinator.ResetRunStartIdentityState();
				}
			}

			public static void RunManagerLaunchPostfix()
			{
				if (!ObserverMode.IsObserverOnlyActive() && !ObserverMode.IsVanillaSingleplayerSilent())
				{
					TurnCoordinator.ResetRunStartIdentityToP1("run-manager-launch");
					try { ReloadGenerationWatchdog5_262.TickObserveLive(); } catch { }
					try { HextechCompatBridge.EnsureHooksInstalledIfLoaded(); } catch { }
				}
			}
		}

		public struct EndTurnNetIdGuardState
		{
			public bool Swapped;
			public ulong? PrevNetId;
		}

		public static class EndTurnButtonPlayerEventGuardPatch
		{
			private static ulong ResolveHostNetId()
			{
				try
				{
					if (RunManager.Instance != null && RunManager.Instance.NetService != null)
					{
						return RunManager.Instance.NetService.NetId;
					}
				}
				catch { }
				return 0UL;
			}

			public static bool Prefix(Player player, out EndTurnNetIdGuardState __state)
			{
				__state = default(EndTurnNetIdGuardState);
				if (ObserverMode.IsObserverOnlyActive()) return true;
				if (player == null || !TurnCoordinator.IsManagedBotNetId(player.NetId)) return true;

				ulong hostNetId = ResolveHostNetId();
				if (hostNetId == 0UL || TurnCoordinator.IsManagedBotNetId(hostNetId)) return true;

				if (!LocalContext.NetId.HasValue || LocalContext.NetId.Value != hostNetId)
				{
					__state.PrevNetId = LocalContext.NetId;
					__state.Swapped = true;
					LocalContext.NetId = hostNetId;
				}
				return true;
			}

			public static bool ScopePrefix(out EndTurnNetIdGuardState __state)
			{
				__state = default(EndTurnNetIdGuardState);
				if (ObserverMode.IsObserverOnlyActive()) return true;
				if (!LocalContext.NetId.HasValue || !TurnCoordinator.IsManagedBotNetId(LocalContext.NetId.Value)) return true;

				ulong hostNetId = ResolveHostNetId();
				if (hostNetId == 0UL || TurnCoordinator.IsManagedBotNetId(hostNetId)) return true;

				__state.PrevNetId = LocalContext.NetId;
				__state.Swapped = true;
				LocalContext.NetId = hostNetId;
				return true;
			}

			public static Exception Finalizer(Exception __exception, EndTurnNetIdGuardState __state)
			{
				if (__state.Swapped)
				{
					LocalContext.NetId = __state.PrevNetId;
				}
				return __exception;
			}
		}

		public static class EndTurnButtonSetStateGuardPatch
		{
			public static bool Prefix(NEndTurnButton __instance, ref object newState)
			{
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return true;
				}
				try
				{
					int num = -1;
					try
					{
						if (newState != null)
						{
							num = Convert.ToInt32(newState);
						}
					}
					catch
					{
					}
					string text = ((newState != null) ? newState.ToString() : "unknown");
					CombatManager instance = CombatManager.Instance;
					CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
					bool flag = combatState != null && combatState.CurrentSide == CombatSide.Player;
					if (!TurnCoordinator.IsPlayPhase() && (!flag || num != 0) && num != 2)
					{
						GD.Print(string.Format("[AiTeammate][Coord] endturn-nonplayphase-setstate-blocked requested={0}", text));
						TurnCoordinator.LogEndTurnButtonStateAudit(text, "non-playphase", "SetState", __instance);
						return false;
					}
					Player player = FlowCoordinator.GetPlayer1();
					bool flag2 = !TurnCoordinator.IsPlayer1Dead() && player != null && instance != null && !instance.IsPlayerReadyToEndTurn(player);
					FieldInfo fieldInfo = AccessTools.Field(__instance.GetType(), "_state");
					PropertyInfo propertyInfo = AccessTools.Property(__instance.GetType(), "State");
					object obj2 = ((fieldInfo != null) ? fieldInfo.GetValue(__instance) : ((propertyInfo != null) ? propertyInfo.GetValue(__instance, null) : null));
					int num2 = ((obj2 != null) ? Convert.ToInt32(obj2) : (-1));
					if (flag2 && (TurnCoordinator.IsDeploying || TurnCoordinator.P2ActionSenderScopeDepth > 0) && num == 1)
					{
						Type type = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Combat.NEndTurnButton+State");
						if (type != null)
						{
							newState = Enum.ToObject(type, 0);
							num = 0;
							text = "Enabled";
							GD.Print("[AiTeammate][Coord] endturn-p2-deploy-elevated-to-enabled");
						}
					}
					if (num2 == 2 && num != 2)
					{
						TurnCoordinator.LastEndTurnAnimInUtc = DateTime.UtcNow;
						if (num == 1)
						{
							MethodInfo methodInfo = AccessTools.Method(__instance.GetType(), "AnimIn");
							if (methodInfo != null)
							{
								methodInfo.Invoke(__instance, null);
								GD.Print("[AiTeammate][Coord] endturn-animin-invoked-for-disabled from=Hidden");
							}
						}
					}
					if (num != 0)
					{
						TurnCoordinator.LogEndTurnButtonStateAudit(text, "auto", "SetState", __instance);
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Coord] EndTurnButtonSetStateGuardPatch error: " + ex);
				}
				return true;
			}
		}

		public static class EndTurnButtonRefreshEnabledPostfixPatch
		{
			private static FieldInfo _cachedStateField;
			private static PropertyInfo _cachedStateProp;
			private static bool _reflectionInit = false;

			private static void EnsureReflectionCached(Type btnType)
			{
				if (_reflectionInit || btnType == null) return;
				_reflectionInit = true;
				_cachedStateField = AccessTools.Field(btnType, "_state");
				_cachedStateProp = AccessTools.Property(btnType, "State");
			}

			public static void Postfix(NEndTurnButton __instance)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					if (__instance == null)
					{
						return;
					}
					EnsureReflectionCached(__instance.GetType());
					object obj = ((_cachedStateField != null) ? _cachedStateField.GetValue(__instance) : ((_cachedStateProp != null) ? _cachedStateProp.GetValue(__instance, null) : null));
					int num = -1;
					try
					{
						if (obj != null)
						{
							num = Convert.ToInt32(obj);
						}
					}
					catch
					{
					}
					string state = ((obj != null) ? obj.ToString() : "unknown");
					if (num != 0 || !__instance.Visible)
					{
						TurnCoordinator.LogEndTurnButtonStateAudit(state, "auto", "RefreshEnabled", __instance);
					}
					TurnCoordinator.HealEndTurnButtonIfMisplaced(__instance, "RefreshEnabled");
				}
				catch
				{
				}
			}
		}

		public static class MapSelectionVotePatch
		{
			public static bool Prefix(object __instance, Player player, ref MapLocation source, object destination)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				try
				{
					if (!source.coord.HasValue)
					{
						FieldInfo fieldInfo = AccessTools.Field(__instance.GetType(), "_acceptingVotesFromSource");
						if (fieldInfo != null)
						{
							MapLocation mapLocation = (MapLocation)fieldInfo.GetValue(__instance);
							if (mapLocation.coord.HasValue)
							{
								source = mapLocation;
							}
						}
						IRunState runState = FlowCoordinator.GetRunState();
						if (!source.coord.HasValue && runState != null && runState.CurrentMapCoord.HasValue)
						{
							GD.PrintErr("[AiTeammate][Flow] route-follow-rejected reason=source-not-aligned-with-active-location");
							return false;
						}
					}
					if (!FlowCoordinator.ShouldBypassLocalRewardGateInSyncAction(HybridRoomRoster.HasHybridRealMultiplayerBots()) && FlowCoordinator.IsRewardGateActive())
					{
						return FlowCoordinator.BeforeMapVote(__instance, player, source, destination);
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] MapSelectionVotePatch prefix exception: " + ex);
				}
				return true;
			}

			public static bool TryResolveHybridMapFollowTarget(
				IList<Player> livingHumans,
				Func<Player, MapVote?> getVote,
				ulong voterNetId,
				MapVote? voterVote,
				ulong hostNetId,
				out MapVote targetVote,
				out ulong waitingHumanId)
			{
				targetVote = default(MapVote);
				waitingHumanId = 0UL;
				if (!voterVote.HasValue)
				{
					waitingHumanId = voterNetId;
					return false;
				}

				Player hostPlayer = null;
				if (livingHumans != null)
				{
					for (int i = 0; i < livingHumans.Count; i++)
					{
						Player h = livingHumans[i];
						if (h == null) continue;
						if (h.Creature != null && h.Creature.IsDead) continue;
						if (hostNetId != 0UL && h.NetId == hostNetId) hostPlayer = h;
						if (h.NetId == voterNetId) continue;
						MapVote? hv = (getVote != null) ? getVote(h) : null;
						if (!hv.HasValue)
						{
							waitingHumanId = h.NetId;
							return false;
						}
					}
				}

				// Defence #2: if voter is Host, use voterVote.Value directly to avoid reading stale GetVote(host).
				if (hostNetId != 0UL && hostNetId == voterNetId)
				{
					targetVote = voterVote.Value;
					return true;
				}
				if (hostPlayer != null && getVote != null)
				{
					MapVote? hostVote = getVote(hostPlayer);
					if (hostVote.HasValue)
					{
						targetVote = hostVote.Value;
						return true;
					}
				}
				targetVote = voterVote.Value;
				return true;
			}

			public static void Postfix(object __instance, Player player, MapLocation source, object destination, bool __runOriginal)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					if (!__runOriginal || !FlowCoordinator.AutoRouteFollowEnabled)
					{
						return;
					}
					if (!source.coord.HasValue && FlowCoordinator.GetRunState() != null && FlowCoordinator.GetRunState().CurrentMapCoord.HasValue)
					{
						GD.PrintErr("[AiTeammate][Flow] route-follow-rejected reason=source-coord-null");
					}
					else
					{
						if (!FlowCoordinator.BeforeMapVote(__instance, player, source, destination))
						{
							return;
						}
						Player player2 = FlowCoordinator.GetPlayer1();
						if (player == null || destination == null)
						{
							return;
						}
						// Multi-human hybrid gate: ignore bot's own echo vote; only trigger when a HUMAN votes,
						// and wait until ALL living human teammates have cast their map vote before bots follow!
						if (LocalSquadManager5_209.IsAiBot(player))
						{
							return;
						}
						IRunState mapRs = FlowCoordinator.GetRunState();
						bool isHybrid = HybridRoomRoster.HasHybridRealMultiplayerBots();
						if (isHybrid)
						{
							MapSelectionSynchronizer mapSync = __instance as MapSelectionSynchronizer;
							MapVote? voterVote = null;
							if (destination is MapVote)
							{
								voterVote = (MapVote)destination;
							}
							else if (destination is MegaCrit.Sts2.Core.Map.MapCoord)
							{
								int genCount = mapSync != null ? mapSync.MapGenerationCount : 0;
								MapVote mv = new MapVote();
								mv.mapGenerationCount = genCount;
								mv.coord = (MegaCrit.Sts2.Core.Map.MapCoord)destination;
								voterVote = mv;
							}

							List<Player> livingHumans = LocalSquadManager5_209.GetHumanPlayers(mapRs);
							ulong hostNetId = player2 != null ? player2.NetId : TurnCoordinator.GetPlayer1NetId();
							MapVote targetVote;
							ulong waitingHumanId;
							if (!TryResolveHybridMapFollowTarget(
								livingHumans,
								delegate(Player hp) { return (mapSync != null && hp != null) ? mapSync.GetVote(hp) : null; },
								player.NetId,
								voterVote,
								hostNetId,
								out targetVote,
								out waitingHumanId))
							{
								if (waitingHumanId != 0UL && waitingHumanId != player.NetId)
								{
									GD.Print(string.Format("[AiTeammate][Hybrid] map-vote waiting other human P{0} before bots follow.", waitingHumanId));
								}
								return;
							}

							GD.Print(string.Format("[AiTeammate][Hybrid] map-vote all-humans-voted(count={0}) -> bots following coord={1}",
								livingHumans.Count, targetVote.coord));
							var allBots = LocalSquadManager5_209.GetManagedBotPlayers(mapRs);
							// M2.12 T3.2: only the BOT's own follow vote is deferred while the shop gate is
							// active. BeforeMapVote / BeforeMoveToMapCoord are already pass-through here.
							FlowCoordinator.BeginHybridBotMapFollowBatch(mapSync, allBots, source, targetVote, "HybridMapFollow");
							return;
						}
						else if (player2 == null || player.NetId != player2.NetId)
						{
							return;
						}
						Player player3 = FlowCoordinator.GetPlayer2();
						List<Player> managedBotPlayers = LocalSquadManager5_209.GetManagedBotPlayers(mapRs);
						if (managedBotPlayers.Count == 0 && player3 == null)
						{
							return;
						}
						string text = "(0,0)";
						try
						{
							PropertyInfo property = destination.GetType().GetProperty("coord");
							if (property == null)
							{
								property = destination.GetType().GetProperty("Coord");
							}
							if (property != null)
							{
								object value = property.GetValue(destination, null);
								if (value != null)
								{
									text = value.ToString();
								}
							}
							else
							{
								FieldInfo field = destination.GetType().GetField("coord");
								if (field == null)
								{
									field = destination.GetType().GetField("Coord");
								}
								if (field != null)
								{
									object value = field.GetValue(destination);
									if (value != null)
									{
										text = value.ToString();
									}
								}
							}
						}
						catch
						{
						}
						string text2 = FlowCoordinator.DestinationKey(destination);
						if (!string.IsNullOrEmpty(text2))
						{
							text = text2;
						}
						bool flag = false;
						List<Player> botsToSync = new List<Player>();
						for (int bi = 0; bi < managedBotPlayers.Count; bi++)
						{
							Player mb = managedBotPlayers[bi];
							if (mb != null && (mb.Creature == null || !mb.Creature.IsDead))
							{
								botsToSync.Add(mb);
							}
						}
						if (botsToSync.Count == 0 && player3 != null && (player3.Creature == null || !player3.Creature.IsDead))
						{
							botsToSync.Add(player3);
						}
						List<Player> botsNeedingVote = new List<Player>();
						try
						{
							MethodInfo mGetVote = AccessTools.Method(__instance.GetType(), "GetVote", new Type[1] { typeof(Player) });
							for (int bi = 0; bi < botsToSync.Count; bi++)
							{
								Player botCand = botsToSync[bi];
								string botCoordKey = null;
								if (mGetVote != null)
								{
									object voteObj = mGetVote.Invoke(__instance, new object[1] { botCand });
									if (voteObj != null)
									{
										botCoordKey = FlowCoordinator.DestinationKey(voteObj);
										if (player3 != null && botCand.NetId == player3.NetId)
										{
											flag = true;
										}
									}
								}
								if (FlowCoordinator.ShouldBotBackfillMapVote(botCoordKey, text))
								{
									botsNeedingVote.Add(botCand);
								}
							}
						}
						catch
						{
							if (botsNeedingVote.Count == 0 && !flag)
							{
								botsNeedingVote.AddRange(botsToSync);
							}
						}
						if (botsNeedingVote.Count == 0)
						{
							if (flag)
							{
								GD.Print(string.Format("[AiTeammate][Flow] p2-route-follow coord={0} source=DRA", text));
							}
						}
						else
						{
							// Issue #2 fix: if any living managed bot still lacks a vote for target coord `text`
							// (e.g. after a replay or missed follow), never let a stale RouteRequests/fuse entry
							// permanently block follow-voting when re-clicking even the same MapCoord.
							bool reservedFirst = FlowCoordinator.TryReserveRoute(FlowCoordinator.CurrentRunGeneration(), text);
							if (!reservedFirst)
							{
								GD.Print(string.Format("[AiTeammate][Flow] bot-route-backfill coord={0} missingBots={1}", text, botsNeedingVote.Count));
							}
							if (AutopilotFuse.TryBeginOffer("route-follow", "coord=" + text, true))
							{
								try
								{
									MethodInfo methodInfo2 = AccessTools.Method(__instance.GetType(), "PlayerVotedForMapCoord");
									if (methodInfo2 != null)
									{
										ParameterInfo[] parameters = methodInfo2.GetParameters();
										for (int i = 0; i < botsNeedingVote.Count; i++)
										{
											Player botVoteTarget = botsNeedingVote[i];
											if (botVoteTarget == null)
											{
												continue;
											}
											try
											{
												if (parameters.Length == 3)
												{
													methodInfo2.Invoke(__instance, new object[3] { botVoteTarget, source, destination });
												}
												else if (parameters.Length == 2)
												{
													methodInfo2.Invoke(__instance, new object[2] { botVoteTarget, destination });
												}
												if (player3 != null && botVoteTarget.NetId == player3.NetId)
												{
													GD.Print(string.Format("[AiTeammate][Flow] p2-route-follow coord={0} source=AiTeammateBridge", text));
												}
												else
												{
													GD.Print(string.Format("[AiTeammate][Flow] bot-route-follow netId={0} coord={1}", botVoteTarget.NetId, text));
												}
											}
											catch
											{
											}
										}
										AutopilotFuse.MarkResolved("route-follow", "coord=" + text);
									}
									return;
								}
								catch (Exception ex)
								{
									BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] Bridge P2 route vote failed: " + ex.Message);
									return;
								}
							}
							BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] route-follow blocked by fuse: coord=" + text);
						}
					}
				}
				catch (Exception ex2)
				{
					GD.PrintErr("[AiTeammate][Flow] MapSelectionVotePatch exception: " + ex2);
				}
			}
		}

		public static class CardRewardOnSelectPatch
		{
			public static void Prefix(CardReward __instance)
			{
				if (!ObserverMode.IsObserverOnlyActive())
				{
					try
					{
						RewardBackendFlow.EnqueuePendingCardReward(__instance);
						RewardBackendFlow.NotifyCardRewardSelectBegin(__instance);
					}
					catch
					{
					}
					if (__instance != null && __instance.Player.NetId == TurnCoordinator.GetPlayer2NetId())
					{
						GD.Print("[AiTeammate][Flow] p2-choice-offer kind=card-reward owner=P2 native=true fingerprint=" + FlowCoordinator.RewardFingerprint(__instance));
					}
				}
			}

			public static void Postfix(CardReward __instance, Task __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				if (__result != null)
				{
					__result.ContinueWith(delegate
					{
						try
						{
							RewardBackendFlow.NotifyCardRewardSelectEnd(__instance);
						}
						catch
						{
						}
					});
					return;
				}
				try
				{
					RewardBackendFlow.NotifyCardRewardSelectEnd(__instance);
				}
				catch
				{
				}
			}
		}

		public static class RewardsScreenReadyPatch
		{
			public static void Postfix(NRewardsScreen __instance)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					if (__instance == null)
					{
						return;
					}
					TurnCoordinator.EnforceLocalPlayer1Identity("NRewardsScreen._Ready");
					if (!RewardBackendFlow.IsManagedScreen(__instance))
					{
						FlowCoordinator.BeginRewardGate(__instance);
						FlowCoordinator.TrackRewardScreen(__instance);
						Callable.From(delegate
						{
							FlowCoordinator.TryAutoClaimP2Rewards(__instance);
						}).CallDeferred();
					}
				}
				catch
				{
				}
			}
		}

		public static class RewardRuntimeGatePatches
		{
			public static void CombatManagerEndCombatPrefix()
			{
				try
				{
					if (ObserverMode.IsObserverOnlyActive())
					{
						CombatState state = ((CombatManager.Instance != null) ? CombatManager.Instance.DebugOnlyGetState() : null);
						BattleTraceRecorder.EndBattle("win", state);
					}
				}
				catch
				{
				}
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					TurnCoordinator.EnforceLocalPlayer1Identity("CombatManager.EndCombatInternal");
				}
				catch
				{
				}
			}

			public static void RewardsSetBeginPrefix()
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					TurnCoordinator.EnforceLocalPlayer1Identity("RewardsSetSynchronizer.BeginRewardsSet");
				}
				catch
				{
				}
			}

			public static void RewardsScreenShowScreenPrefix()
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					TurnCoordinator.EnforceLocalPlayer1Identity("NRewardsScreen.ShowScreen");
				}
				catch
				{
				}
			}

			public static void RewardButtonGetRewardPostfix(object __instance, Task __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					FlowCoordinator.BeginRewardSelectionFromButton(__instance, __result);
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] reward-button-task-observer-failed exception=" + ex);
				}
			}

			public static void RewardButtonReloadPostfix(NRewardButton __instance)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					FlowCoordinator.FormatP2PotionRewardButton(__instance);
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] reward-button-reload-observer-failed exception=" + ex);
				}
			}

			public static void RewardsCompletedSignalPostfix(NRewardsScreen __instance)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					FlowCoordinator.MarkRewardCompletedSignal(__instance);
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] reward-completed-signal-observer-failed exception=" + ex);
				}
			}

			public static void RewardsScreenUpdatePostfix(NRewardsScreen __instance)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					FlowCoordinator.MarkRewardScreenCompleted(__instance, "NRewardsScreen.UpdateScreenState");
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] reward-screen-state-observer-failed exception=" + ex);
				}
			}

			public static void RewardsSetCompletePostfix(object __instance, object setState, object completeState)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					RewardsSet set = null;
					if (setState != null)
					{
						FieldInfo fieldInfo = AccessTools.Field(setState.GetType(), "set");
						if (fieldInfo != null)
						{
							set = fieldInfo.GetValue(setState) as RewardsSet;
						}
					}
					string text = ((completeState != null) ? completeState.ToString() : "unknown");
					bool flag = text.IndexOf("Skipped", StringComparison.OrdinalIgnoreCase) >= 0;
					GD.Print("[AiTeammate][Flow] reward-set-native-complete state=" + text + " isSkipped=" + flag);
					FlowCoordinator.MarkRewardSetCompletedNative(set, "RewardsSetSynchronizer.CompleteRewardsSet:" + text, flag);
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] reward-set-observer-failed exception=" + ex);
					FlowCoordinator.RecheckRewardGate("RewardsSetSynchronizer.CompleteRewardsSet:fallback");
				}
			}

			public static void RewardSkippedFromPostfix(NRewardsScreen __instance, Control button)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					if (button != null)
					{
						PropertyInfo propertyInfo = AccessTools.Property(button.GetType(), "Reward");
						object obj = ((propertyInfo != null) ? propertyInfo.GetValue(button, null) : null);
						if (obj != null)
						{
							GD.Print("[AiTeammate][Flow] reward-button-skipped-native type=" + obj.GetType().Name);
							FlowCoordinator.MarkRewardBackendSkipped(obj, "button-skipped");
						}
					}
					FlowCoordinator.RecheckRewardGate("NRewardsScreen.RewardSkippedFrom");
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] reward-skipped-from-observer-failed exception=" + ex);
				}
			}

			public static void AfterOverlayClosedPostfix(NRewardsScreen __instance)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					FlowCoordinator.RecheckRewardGate("NRewardsScreen.AfterOverlayClosed");
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] reward-after-overlay-closed-observer-failed exception=" + ex);
				}
			}

			public static bool ExitCurrentRoomPrefix(ref Task<AbstractRoom> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				try
				{
					bool exitAllowed = FlowCoordinator.BeforeExitCurrentRoom(ref __result);
					if (exitAllowed)
					{
						// M2.12 Task 1.3: idempotent second insurance pillar for the shop exit. Only runs
						// once the reward gate really lets the exit through, so a blocked exit never
						// pre-marks the bots as having left a shop the player is still standing in.
						if (FlowCoordinator.IsCurrentRoomMerchant())
						{
							FlowCoordinator.MarkAllManagedBotsLeaving("ExitCurrentRoom");
						}
					}
					return exitAllowed;
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] room-exit-gate-blocked exception=" + ex);
					__result = FlowCoordinator.BlockRoomExitOnGateError(ex);
					return false;
				}
			}

			public static bool MoveToMapCoordActionPrefix(object __instance, ref Task __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				try
				{
					return FlowCoordinator.BeforeMoveToMapCoordAction(__instance, ref __result);
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] route-follow-rejected action=MoveToMapCoordAction reason=gate-exception exception=" + ex);
					__result = Task.CompletedTask;
					return false;
				}
			}
		}

		public static class RelicSelectFromScreenPatch
		{
			public static bool Prefix(Player player, IReadOnlyList<RelicModel> relics, ref Task<RelicModel> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				if (player == null || !LocalSquadManager5_209.IsAiBot(player))
				{
					return true;
				}
				try
				{
					ulong num = ((player != null) ? player.NetId : 0);
					GD.Print(string.Format("[AiTeammate][Flow] probe: FromChooseARelicScreen enter player={0} count={1}", num, (relics != null) ? relics.Count : 0));
					Player player2 = FlowCoordinator.GetPlayer2();
					ulong player2NetId = TurnCoordinator.GetPlayer2NetId();
					bool flag = false;
					if (player2 != null && player != null && (player == player2 || player.NetId == player2.NetId))
					{
						flag = true;
					}
					else if (player != null && player2NetId != 0 && player.NetId == player2NetId)
					{
						flag = true;
					}
					else if (player != null && player.NetId == 76561199137958002L)
					{
						flag = true;
					}
					else if (num != 0 && player2 != null && num == player2.NetId)
					{
						flag = true;
					}
					else if (num != 0 && player2NetId != 0 && num == player2NetId)
					{
						flag = true;
					}
					if (!flag && player != null && LocalSquadManager5_209.IsAiBot(player))
					{
						flag = true;
					}
					if (!flag && num != 0 && LocalSquadManager5_209.IsAiBotNetId(num))
					{
						flag = true;
					}
					if (flag)
					{
						Player player3 = ((player != null && LocalSquadManager5_209.IsAiBot(player)) ? player : (player2 ?? player));
						int num2 = ((relics != null) ? relics.Count : 0);
						List<string> list = new List<string>();
						if (relics != null)
						{
							for (int i = 0; i < relics.Count; i++)
							{
								if (relics[i] != null)
								{
									list.Add(relics[i].Id.ToString());
								}
							}
						}
						string text = string.Join(",", list.ToArray());
						string fingerprint = text + ":p" + ((player3 != null) ? player3.NetId : 2);
						if (!AutopilotFuse.TryBeginOffer("relic", fingerprint))
						{
							GD.Print("[AiTeammate][Flow] relic circuit-open: fail-open to manual selection");
							return true;
						}
						GD.Print(string.Format("[AiTeammate][Flow] p2-choice-offer kind=relic path=A owner=P{0} count={1} relics={2}", (player3 != null) ? player3.NetId : 2, num2, text));
						if (AlphaDefectMacroEngine.ShouldOffloadOnnxAsync()
							&& AlphaDefectMacroEngine.IsActiveForPlayer(player3)
							&& !HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(player3))
						{
							int capturedRunGen = ReloadGenerationWatchdog5_262.RunGen;
							int capturedRoomGen = ReloadGenerationWatchdog5_262.RoomGen;
							__result = EvaluateAndPickRelicAsync(player3, relics, capturedRunGen, capturedRoomGen, fingerprint);
							return false;
						}
						string pickId;
						string source;
						int chosenIndex;
						string coreError;
						string scoresStr;
						RelicModel result = FlowCoordinator.EvaluateRelicSelection(player3, relics, out pickId, out source, out chosenIndex, out coreError, out scoresStr);
						AutopilotFuse.MarkResolved("relic", fingerprint);
						if (source == "core" || source == "alphadefect_onnx")
						{
							GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=relic path=A pick={0} reason={1} scores={2} relic={3}", chosenIndex, source, scoresStr ?? "none", pickId));
						}
						else
						{
							string arg = "core-error:" + (coreError ?? "unknown") + " fallback=relic-score-highest";
							GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=relic path=A pick={0} reason={1} scores=none relic={2}", chosenIndex, arg, pickId));
						}
						int wireRelicIndex = (result != null && chosenIndex >= 0) ? chosenIndex : -1;
						if (HybridCardSelectBridge.TryPassThrough(
							player3,
							delegate { return PlayerChoiceResult.FromIndex((int?)wireRelicIndex).ToNetData(); },
							"FromChooseARelicScreen",
							pickId ?? "none"))
						{
							return true;
						}
						__result = Task.FromResult(result);
						return false;
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] RelicSelectFromScreenPatch exception: " + ex);
				}
				return true;
			}

			private static async Task<RelicModel> EvaluateAndPickRelicAsync(
				Player player3,
				IReadOnlyList<RelicModel> relics,
				int capturedRunGen,
				int capturedRoomGen,
				string fingerprint)
			{
				try
				{
					RunState adRsRel = FlowCoordinator.GetRunState() as RunState;
					MacroDecisionResult adRel = await AlphaDefectMacroEngine.EvaluateRelicChoiceAsync(
						player3, adRsRel, relics, null, false, capturedRunGen, capturedRoomGen);
					if (!ReloadGenerationWatchdog5_262.IsRunGenCurrent(capturedRunGen)
						|| !ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen))
					{
						AutopilotFuse.MarkResolved("relic", fingerprint);
						BattleTraceRecorder.SafePrint("[AiTeammate][Flow] relic path=A async eval dropped due to stale RunGen/RoomGen");
						return null;
					}
					if (adRel != null && adRel.Success && relics != null && adRel.ChosenIndex >= 0 && adRel.ChosenIndex < relics.Count && relics[adRel.ChosenIndex] != null)
					{
						RelicModel chosen = relics[adRel.ChosenIndex];
						int chosenIndex = adRel.ChosenIndex;
						string pickId = chosen.Id != null ? chosen.Id.ToString() : "unknown";
						string scoresStr = "none";
						List<string> scoreParts = new List<string>();
						List<string> traceCands = new List<string>();
						for (int ri = 0; ri < relics.Count; ri++)
						{
							if (relics[ri] != null && relics[ri].Id != null)
							{
								traceCands.Add("relic:" + relics[ri].Id.Entry);
								double lg = (adRel.AllLogits != null && ri < adRel.AllLogits.Length) ? adRel.AllLogits[ri] : 0.0;
								scoreParts.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1:F3}", relics[ri].Id.Entry, lg));
							}
						}
						if (scoreParts.Count > 0) scoresStr = string.Join(",", scoreParts.ToArray());
						Player p1Check = FlowCoordinator.GetPlayer1();
						if (player3 != null && (p1Check == null || !object.ReferenceEquals(player3, p1Check)))
						{
							string textEntry = chosen.Id != null ? chosen.Id.Entry : pickId;
							string adAttr = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adRel, player3);
							MacroTraceRecorder.RecordDecision("P" + player3.NetId, "relic_choice", traceCands, "relic:" + textEntry, "alphadefect_onnx", adAttr);
							BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][AlphaDefect] relic-choice owner=P{0} pick={1} logit={2:F4} val={3:F4} oov={4}", player3.NetId, textEntry, adRel.ChosenLogit, adRel.StateValue, adRel.FrameOovCount));
						}
						AutopilotFuse.MarkResolved("relic", fingerprint);
						GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=relic path=A pick={0} reason=alphadefect_onnx scores={1} relic={2}", chosenIndex, scoresStr, pickId));
						return chosen;
					}
				}
				catch (Exception exAsyncRel)
				{
					string msg = "[AiTeammate][AlphaDefect] relic path=A async evaluate fallback: " + exAsyncRel.GetType().Name + ": " + exAsyncRel.Message;
					HeadlessClimbRuntime.Log(msg);
					BattleTraceRecorder.SafePrintErr(msg);
				}

				string fbPickId;
				string fbSource;
				int fbChosenIndex;
				string fbCoreError;
				string fbScoresStr;
				RelicModel fbResult = FlowCoordinator.EvaluateRelicSelection(player3, relics, out fbPickId, out fbSource, out fbChosenIndex, out fbCoreError, out fbScoresStr);
				AutopilotFuse.MarkResolved("relic", fingerprint);
				if (fbSource == "core" || fbSource == "alphadefect_onnx")
				{
					GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=relic path=A pick={0} reason={1} scores={2} relic={3}", fbChosenIndex, fbSource, fbScoresStr ?? "none", fbPickId));
				}
				else
				{
					string arg = "core-error:" + (fbCoreError ?? "unknown") + " fallback=relic-score-highest";
					GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=relic path=A pick={0} reason={1} scores=none relic={2}", fbChosenIndex, arg, fbPickId));
				}
				return fbResult;
			}
		}

	/// <summary>
	/// Directive #5.237 Task 1: Pure, Godot-free treasure-room vote retry cooldown & P1-taken-index avoidance policy.
	/// </summary>
	public static class TreasureVoteRetryPolicy5_237
	{
		public const double VoteRetryCooldownSeconds = 1.5;
		public const double RenderedPollIntervalSeconds = 0.5;
		public const int DirectPickEscalationAttemptThreshold = 3;

		private static readonly object _sync = new object();
		private static int _lastFloor = -1;
		private static int _lastRound = -1;
		private static readonly HashSet<ulong> _confirmedBots = new HashSet<ulong>();
		private static readonly Dictionary<ulong, double> _lastAttemptSec = new Dictionary<ulong, double>();
		private static readonly Dictionary<ulong, int> _attemptCount = new Dictionary<ulong, int>();

		public static bool ShouldEscalateToDirectPick(int attemptNumber)
		{
			return attemptNumber >= DirectPickEscalationAttemptThreshold;
		}

		public static int GetAttemptCountForDiag(ulong botNetId)
		{
			lock (_sync)
			{
				int cnt = 0;
				_attemptCount.TryGetValue(botNetId, out cnt);
				return cnt;
			}
		}

		public static int SelectFirstUnclaimedRelicIndex(int relicCount, ICollection<int> takenIndices)
		{
			if (relicCount <= 0) return 0;
			if (takenIndices != null)
			{
				for (int i = 0; i < relicCount; i++)
				{
					if (!takenIndices.Contains(i)) return i;
				}
			}
			return 0;
		}

		public static void Reset()
		{
			lock (_sync)
			{
				_lastFloor = -1;
				_lastRound = -1;
				_confirmedBots.Clear();
				_lastAttemptSec.Clear();
				_attemptCount.Clear();
			}
		}

		public static bool ShouldPollRenderedTreasureRoom(
			bool isHostConnected,
			bool isObserverOnly,
			bool isTreasureRoom,
			bool isCollectionOpenOrVisible,
			bool anyBotUnvoted,
			double nowSec,
			double lastPollSec)
		{
			if (!isHostConnected || isObserverOnly || !isTreasureRoom || !isCollectionOpenOrVisible || !anyBotUnvoted)
			{
				return false;
			}
			return (nowSec - lastPollSec) >= RenderedPollIntervalSeconds;
		}

		public static bool ShouldAttemptVote(ulong botNetId, int floor, bool voteReceived, double nowSec, out int attemptNumber)
		{
			return ShouldAttemptVote(botNetId, floor, 0, voteReceived, nowSec, out attemptNumber);
		}

		public static bool ShouldAttemptVote(ulong botNetId, int floor, int roundIndex, bool voteReceived, double nowSec, out int attemptNumber)
		{
			attemptNumber = 0;
			lock (_sync)
			{
				if (_lastFloor != floor || _lastRound != roundIndex)
				{
					_lastFloor = floor;
					_lastRound = roundIndex;
					_confirmedBots.Clear();
					_lastAttemptSec.Clear();
					_attemptCount.Clear();
				}
				if (voteReceived)
				{
					_confirmedBots.Add(botNetId);
					return false;
				}
				// Even if cached as confirmed earlier, if live voteReceived dropped to false we allow recovery retry
				_confirmedBots.Remove(botNetId);
				int prevCount = 0;
				_attemptCount.TryGetValue(botNetId, out prevCount);
				double lastSec;
				if (prevCount > 0 && _lastAttemptSec.TryGetValue(botNetId, out lastSec) && (nowSec - lastSec) < VoteRetryCooldownSeconds)
				{
					return false;
				}
				attemptNumber = prevCount + 1;
				_attemptCount[botNetId] = attemptNumber;
				_lastAttemptSec[botNetId] = nowSec;
				return true;
			}
		}

		public static int PickPreferredRelicIndexExcludingTaken(IList<double> scores, ICollection<int> takenIndices)
		{
			if (scores == null || scores.Count == 0)
			{
				return 0;
			}
			int bestUnclaimed = -1;
			double bestUnclaimedScore = double.MinValue;
			int bestAny = 0;
			double bestAnyScore = double.MinValue;
			for (int i = 0; i < scores.Count; i++)
			{
				double sc = scores[i];
				if (sc > bestAnyScore)
				{
					bestAnyScore = sc;
					bestAny = i;
				}
				if (takenIndices == null || !takenIndices.Contains(i))
				{
					if (sc > bestUnclaimedScore)
					{
						bestUnclaimedScore = sc;
						bestUnclaimed = i;
					}
				}
			}
			if (bestUnclaimed >= 0)
			{
				return bestUnclaimed;
			}
			return bestAny;
		}
	}

		public static class TreasureRoomRelicProbePatch
		{
			private static int _lastHandledTreasureFloor = -1;

			private static readonly HashSet<ulong> _pickedBotsThisRoom = new HashSet<ulong>();

			private static readonly Dictionary<string, Task<MacroDecisionResult>> _pendingTreasureRelicEval =
				new Dictionary<string, Task<MacroDecisionResult>>(StringComparer.Ordinal);

			private static int _lastTreasureEvalRunGen = -1;

			private static int _lastTreasureEvalRoomGen = -1;

			public static void Reset()
			{
				_lastHandledTreasureFloor = -1;
				_pickedBotsThisRoom.Clear();
				_pendingTreasureRelicEval.Clear();
				_lastTreasureEvalRunGen = -1;
				_lastTreasureEvalRoomGen = -1;
			}

			public static void CheckAndPickP2TreasureRelic(object __instance, Player triggerPlayer)
			{
				try
				{
					if (__instance == null || ObserverMode.IsObserverOnlyActive())
					{
						return;
					}
					IRunState runState = FlowCoordinator.GetRunState();
					int num = ((runState != null) ? runState.TotalFloor : 0);
					if (_lastHandledTreasureFloor != num)
					{
						_lastHandledTreasureFloor = num;
						_pickedBotsThisRoom.Clear();
					}
					List<Player> managedBotPlayers = LocalSquadManager5_209.GetManagedBotPlayers(runState as RunState);
					if (runState != null && runState.Players != null && HybridRoomRoster.HasAnyManagedAiBot())
					{
						for (int pi = 0; pi < runState.Players.Count; pi++)
						{
							Player cand = runState.Players[pi];
							if (cand == null || !TurnCoordinator.IsManagedBotNetId(cand.NetId))
							{
								continue;
							}
							bool seen = false;
							for (int bi = 0; bi < managedBotPlayers.Count; bi++)
							{
								if (managedBotPlayers[bi] != null && managedBotPlayers[bi].NetId == cand.NetId)
								{
									seen = true;
									break;
								}
							}
							if (!seen)
							{
								managedBotPlayers.Add(cand);
							}
						}
					}
					if (managedBotPlayers.Count == 0)
					{
						Player player = FlowCoordinator.GetPlayer2();
						if (player != null)
						{
							managedBotPlayers.Add(player);
						}
					}
					if (managedBotPlayers.Count == 0)
					{
						return;
					}
					try
					{
						NTreasureRoom nTreasureRoom = LocalDuoHost.FindLiveNodeByType<NTreasureRoom>();
						if (nTreasureRoom != null && GodotObject.IsInstanceValid(nTreasureRoom))
						{
							FieldInfo fieldInfo = AccessTools.Field(typeof(NTreasureRoom), "_isRelicCollectionOpen");
							bool flag = fieldInfo != null && (bool)fieldInfo.GetValue(nTreasureRoom);
							FieldInfo fieldInfo2 = AccessTools.Field(typeof(NTreasureRoom), "_relicCollection");
							Control control = ((fieldInfo2 != null) ? (fieldInfo2.GetValue(nTreasureRoom) as Control) : null);
							bool flag2 = control != null && GodotObject.IsInstanceValid(control) && control.Visible;
							if (!flag && !flag2)
							{
								GD.Print("[AiTeammate][Flow] treasure-path-b-deferred reason=chest-not-open");
								return;
							}
						}
					}
					catch
					{
					}
					PropertyInfo propertyInfo = AccessTools.Property(__instance.GetType(), "CurrentRelics");
					IReadOnlyList<RelicModel> readOnlyList = ((propertyInfo != null) ? (propertyInfo.GetValue(__instance, null) as IReadOnlyList<RelicModel>) : null);
					if (readOnlyList == null || readOnlyList.Count == 0)
					{
						return;
					}
					MethodInfo methodInfo = AccessTools.Method(__instance.GetType(), "GetPlayerVote", new Type[1] { typeof(Player) });
					// Multi-human / local defer Treasure gate: wait for ALL living human players to pick their relic first!
					if (FlowCoordinator.IsDeferTreasureRelicToHumansEffective() && methodInfo != null && runState != null)
					{
						List<Player> humans = LocalSquadManager5_209.GetHumanPlayers(runState);
						for (int hi = 0; hi < humans.Count; hi++)
						{
							Player h = humans[hi];
							if (h == null || (h.Creature != null && h.Creature.IsDead)) continue;
							bool hVoted = false;
							try
							{
								object hv = methodInfo.Invoke(__instance, new object[1] { h });
								if (hv != null)
								{
									FieldInfo fRecH = AccessTools.Field(hv.GetType(), "voteReceived");
									hVoted = fRecH != null && (bool)fRecH.GetValue(hv);
								}
							}
							catch (Exception exHumanVote)
							{
								BattleTraceRecorder.SafePrintErr("[AiTeammate][Treasure] human GetPlayerVote failed for P" + h.NetId + ": " + exHumanVote.Message);
							}
							if (!hVoted)
							{
								LocalDuoHost.RecordTreasureVoteDiag("wait-humans", null);
								return;
							}
						}
					}
					HashSet<int> takenIndices = new HashSet<int>();
					if (methodInfo != null && runState != null && runState.Players != null)
					{
						for (int pi = 0; pi < runState.Players.Count; pi++)
						{
							Player rp = runState.Players[pi];
							if (rp == null)
							{
								continue;
							}
							try
							{
								object voteObj = methodInfo.Invoke(__instance, new object[1] { rp });
								if (voteObj != null)
								{
									FieldInfo fRec = AccessTools.Field(voteObj.GetType(), "voteReceived");
									FieldInfo fIdx = AccessTools.Field(voteObj.GetType(), "index");
									bool isRec = fRec != null && (bool)fRec.GetValue(voteObj);
									if (isRec && fIdx != null)
									{
										object rawIdx = fIdx.GetValue(voteObj);
										if (rawIdx is int)
										{
											takenIndices.Add((int)rawIdx);
										}
									}
								}
							}
							catch
							{
							}
						}
					}
					List<string> list = new List<string>();
					for (int i = 0; i < readOnlyList.Count; i++)
					{
						if (readOnlyList[i] != null)
						{
							list.Add(readOnlyList[i].Id.ToString());
						}
					}
					string text = string.Join(",", list.ToArray());
					int roundIndex = 0;
					try
					{
						FieldInfo fCurRound = AccessTools.Field(__instance.GetType(), "_currentRound");
						if (fCurRound != null)
						{
							object rVal = fCurRound.GetValue(__instance);
							if (rVal is int) roundIndex = (int)rVal;
						}
					}
					catch { }
					int roomGen = ReloadGenerationWatchdog5_262.RoomGen;
					int capturedRunGen = ReloadGenerationWatchdog5_262.RunGen;
					if (_lastTreasureEvalRunGen != capturedRunGen || _lastTreasureEvalRoomGen != roomGen)
					{
						_pendingTreasureRelicEval.Clear();
						_lastTreasureEvalRunGen = capturedRunGen;
						_lastTreasureEvalRoomGen = roomGen;
					}
					double nowSec = Time.GetTicksMsec() / 1000.0;
					bool emittedVoteThisTick = false;
					for (int j = 0; j < managedBotPlayers.Count; j++)
					{
						Player player2 = managedBotPlayers[j];
						if (player2 == null)
						{
							continue;
						}
						try
						{
							bool voteReceived = false;
							if (methodInfo != null)
							{
								object obj2 = methodInfo.Invoke(__instance, new object[1] { player2 });
								if (obj2 != null)
								{
									FieldInfo fieldInfo3 = AccessTools.Field(obj2.GetType(), "voteReceived");
									if (fieldInfo3 != null && (bool)fieldInfo3.GetValue(obj2))
									{
										voteReceived = true;
									}
								}
							}
							if (voteReceived)
							{
								_pickedBotsThisRoom.Add(player2.NetId);
								continue;
							}
							_pickedBotsThisRoom.Remove(player2.NetId);
							if (emittedVoteThisTick)
							{
								continue;
							}
							MacroDecisionResult completedAsyncAdRel = null;
							bool usedAsyncAdPath = false;
							if (AlphaDefectMacroEngine.ShouldOffloadOnnxAsync() && AlphaDefectMacroEngine.IsActiveForPlayer(player2))
							{
								usedAsyncAdPath = true;
								string evalKey = "f" + num + ":rd" + roundIndex + ":g" + roomGen + ":p" + player2.NetId;
								Task<MacroDecisionResult> pendingTask;
								if (!_pendingTreasureRelicEval.TryGetValue(evalKey, out pendingTask) || pendingTask == null)
								{
									RunState adRsRel = runState as RunState;
									_pendingTreasureRelicEval[evalKey] = AlphaDefectMacroEngine.EvaluateRelicChoiceAsync(
										player2,
										adRsRel,
										readOnlyList,
										new HashSet<int>(takenIndices),
										false,
										capturedRunGen,
										roomGen);
									continue;
								}
								if (!pendingTask.IsCompleted)
								{
									continue;
								}
								_pendingTreasureRelicEval.Remove(evalKey);
								if (pendingTask.IsFaulted)
								{
									Exception taskEx = pendingTask.Exception != null ? (Exception)pendingTask.Exception.GetBaseException() : new InvalidOperationException("treasure async eval faulted");
									string errMsg = "[AiTeammate][AlphaDefect] treasure path=B async eval faulted: " + taskEx.GetType().Name + ": " + taskEx.Message;
									HeadlessClimbRuntime.Log(errMsg);
									BattleTraceRecorder.SafePrintErr(errMsg);
								}
								else if (!pendingTask.IsCanceled)
								{
									completedAsyncAdRel = pendingTask.Result;
								}
							}
							int attemptNumber;
							if (!TreasureVoteRetryPolicy5_237.ShouldAttemptVote(player2.NetId, num, roundIndex, false, nowSec, out attemptNumber))
							{
								continue;
							}
							string fingerprint = text + ":f" + num + ":rd" + roundIndex + ":g" + roomGen + ":p" + player2.NetId + ":r" + attemptNumber;
							if (attemptNumber <= 1 && !AutopilotFuse.TryBeginOffer("relic", fingerprint))
							{
								GD.Print("[AiTeammate][Flow] treasure relic circuit-open for P" + player2.NetId + ": skipping auto-pick");
								LocalDuoHost.RecordTreasureVoteDiag("circuit-open", null);
								continue;
							}
							GD.Print(string.Format("[AiTeammate][Flow] probe: TreasureRoomRelicSynchronizer votes={0} player={1} round={2} attempt={3} taken={4}", readOnlyList.Count, player2.NetId, roundIndex, attemptNumber, takenIndices.Count));
							GD.Print(string.Format("[AiTeammate][Flow] p2-choice-offer kind=relic path=B owner=P{0} count={1} relics={2}", player2.NetId, readOnlyList.Count, text));
							string pickId = "none";
							string source = "fallback";
							int chosenIndex = 0;
							string coreError = null;
							string scoresStr = "none";
							bool resolvedFromAsyncAd = false;
							if (usedAsyncAdPath && completedAsyncAdRel != null && completedAsyncAdRel.Success && completedAsyncAdRel.AllLogits != null)
							{
								int resolvedIdx = AlphaDefectMacroEngine.SelectBestAvailableRelicIndex(
									completedAsyncAdRel.AllLogits, readOnlyList.Count, takenIndices);
								if (resolvedIdx >= 0 && resolvedIdx < readOnlyList.Count && readOnlyList[resolvedIdx] != null)
								{
									RelicModel asyncRelic = readOnlyList[resolvedIdx];
									chosenIndex = resolvedIdx;
									pickId = asyncRelic.Id != null ? asyncRelic.Id.ToString() : "unknown";
									source = "alphadefect_onnx";
									List<string> scoreParts = new List<string>();
									List<string> traceCands = new List<string>();
									for (int ri = 0; ri < readOnlyList.Count; ri++)
									{
										if (readOnlyList[ri] != null && readOnlyList[ri].Id != null)
										{
											traceCands.Add("relic:" + readOnlyList[ri].Id.Entry);
											double lg = (ri < completedAsyncAdRel.AllLogits.Length) ? completedAsyncAdRel.AllLogits[ri] : 0.0;
											scoreParts.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1:F3}", readOnlyList[ri].Id.Entry, lg));
										}
									}
									if (scoreParts.Count > 0) scoresStr = string.Join(",", scoreParts.ToArray());
									Player p1Check = FlowCoordinator.GetPlayer1();
									if (p1Check == null || !object.ReferenceEquals(player2, p1Check))
									{
										string textEntry = asyncRelic.Id != null ? asyncRelic.Id.Entry : pickId;
										string adAttr = AlphaDefectMacroEngine.BuildAttributionFieldsJson(completedAsyncAdRel, player2);
										MacroTraceRecorder.RecordDecision("P" + player2.NetId, "relic_choice", traceCands, "relic:" + textEntry, "alphadefect_onnx", adAttr);
										BattleTraceRecorder.SafePrint(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][AlphaDefect] relic-choice owner=P{0} pick={1} logit={2:F4} val={3:F4} oov={4}", player2.NetId, textEntry, completedAsyncAdRel.AllLogits[resolvedIdx], completedAsyncAdRel.StateValue, completedAsyncAdRel.FrameOovCount));
									}
									resolvedFromAsyncAd = true;
								}
							}
							if (!resolvedFromAsyncAd)
							{
								FlowCoordinator.EvaluateRelicSelection(player2, readOnlyList, takenIndices, out pickId, out source, out chosenIndex, out coreError, out scoresStr);
							}
							int num2 = chosenIndex;
							takenIndices.Add(num2);
							if (attemptNumber <= 1)
							{
								AutopilotFuse.MarkResolved("relic", fingerprint);
							}
							if (source == "core" || source == "alphadefect_onnx")
							{
								GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=relic path=B owner=P{0} pick={1} idx={2} reason={3} scores={4} relic={5}", player2.NetId, pickId, num2, source, scoresStr ?? "none", pickId));
							}
							else
							{
								string text2 = "core-error:" + (coreError ?? "unknown") + " fallback=relic-score-highest";
								GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=relic path=B owner=P{0} pick={1} idx={2} reason={3} scores=none relic={4}", player2.NetId, pickId, num2, text2, pickId));
							}
							string arg = LocalDuoHost.EnqueueP2RelicVote(player2, num2, __instance, attemptNumber);
							LocalDuoHost.RecordTreasureVoteDiag(arg, null);
							GD.Print(string.Format("[AiTeammate][Flow] p2-relic-vote-enqueued path=B owner=P{0} mode={1} idx={2} round={3} attempt={4}", player2.NetId, arg, num2, roundIndex, attemptNumber));
							emittedVoteThisTick = true;
						}
						catch (Exception botEx)
						{
							LocalDuoHost.RecordTreasureVoteDiag("bot-exception", botEx.GetType().Name + ": " + botEx.Message);
							GD.PrintErr("[AiTeammate][Flow] treasure relic per-bot P" + player2.NetId + " exception: " + botEx);
						}
					}
				}
				catch (Exception ex)
				{
					LocalDuoHost.RecordTreasureVoteDiag("outer-exception", ex.GetType().Name + ": " + ex.Message);
					GD.PrintErr("[AiTeammate][Flow] CheckAndPickP2TreasureRelic exception: " + ex);
				}
			}

			public static bool ForcePickAllUnvotedTreasureRelics(object treasSync, out int votedCount, out string summary)
			{
				votedCount = 0;
				summary = "none";
				if (treasSync == null || ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					summary = "blocked-or-null";
					return false;
				}
				try
				{
					IRunState runState = FlowCoordinator.GetRunState();
					PropertyInfo pRelics = AccessTools.Property(treasSync.GetType(), "CurrentRelics");
					IReadOnlyList<RelicModel> relics = (pRelics != null) ? (pRelics.GetValue(treasSync, null) as IReadOnlyList<RelicModel>) : null;
					if (relics == null || relics.Count == 0)
					{
						summary = "no-relics";
						return false;
					}
					List<Player> bots = LocalSquadManager5_209.GetManagedBotPlayers(runState as RunState);
					if (runState != null && runState.Players != null && HybridRoomRoster.HasAnyManagedAiBot())
					{
						for (int pi = 0; pi < runState.Players.Count; pi++)
						{
							Player cand = runState.Players[pi];
							if (cand == null || !TurnCoordinator.IsManagedBotNetId(cand.NetId)) continue;
							bool seen = false;
							for (int bi = 0; bi < bots.Count; bi++)
							{
								if (bots[bi] != null && bots[bi].NetId == cand.NetId) { seen = true; break; }
							}
							if (!seen) bots.Add(cand);
						}
					}
					if (bots.Count == 0)
					{
						summary = "no-bots";
						return false;
					}
					MethodInfo mGetVote = AccessTools.Method(treasSync.GetType(), "GetPlayerVote", new Type[1] { typeof(Player) });
					HashSet<int> takenIndices = new HashSet<int>();
					if (mGetVote != null && runState != null && runState.Players != null)
					{
						for (int pi = 0; pi < runState.Players.Count; pi++)
						{
							Player rp = runState.Players[pi];
							if (rp == null) continue;
							try
							{
								object vObj = mGetVote.Invoke(treasSync, new object[1] { rp });
								if (vObj != null)
								{
									FieldInfo fRec = AccessTools.Field(vObj.GetType(), "voteReceived");
									FieldInfo fIdx = AccessTools.Field(vObj.GetType(), "index");
									if (fRec != null && (bool)fRec.GetValue(vObj) && fIdx != null)
									{
										object rawIdx = fIdx.GetValue(vObj);
										if (rawIdx is int) takenIndices.Add((int)rawIdx);
									}
								}
							}
							catch { }
						}
					}
					List<string> parts = new List<string>();
					for (int bi = 0; bi < bots.Count; bi++)
					{
						Player bot = bots[bi];
						if (bot == null) continue;
						bool alreadyVoted = false;
						if (mGetVote != null)
						{
							try
							{
								object vObj = mGetVote.Invoke(treasSync, new object[1] { bot });
								if (vObj != null)
								{
									FieldInfo fRec = AccessTools.Field(vObj.GetType(), "voteReceived");
									if (fRec != null && (bool)fRec.GetValue(vObj)) alreadyVoted = true;
								}
							}
							catch { }
						}
						if (alreadyVoted) continue;
						string pickId, source, coreError, scoresStr;
						int chosenIndex;
						FlowCoordinator.EvaluateRelicSelection(bot, relics, takenIndices, out pickId, out source, out chosenIndex, out coreError, out scoresStr);
						takenIndices.Add(chosenIndex);
						string mode = LocalDuoHost.EnqueueP2RelicVote(bot, chosenIndex, treasSync, TreasureVoteRetryPolicy5_237.DirectPickEscalationAttemptThreshold);
						LocalDuoHost.RecordTreasureVoteDiag(mode, null);
						parts.Add(string.Format("P{0}->idx={1}({2})", bot.NetId, chosenIndex, mode));
						votedCount++;
					}
					summary = parts.Count > 0 ? string.Join(",", parts.ToArray()) : "all-already-voted";
					return votedCount > 0;
				}
				catch (Exception ex)
				{
					summary = ex.GetType().Name + ":" + ex.Message;
					LocalDuoHost.RecordTreasureVoteDiag("manual-rescue-error", summary);
					GD.PrintErr("[AiTeammate][TreasureDiag] ForcePickAllUnvotedTreasureRelics error: " + ex);
					return false;
				}
			}

			public static void Prefix(object __instance, Player player, object index)
			{
				CheckAndPickP2TreasureRelic(__instance, player);
			}

			public static void Postfix(object __instance, Player player)
			{
				CheckAndPickP2TreasureRelic(__instance, player);
			}
		}

		public static class TreasureRoomRelicBeginPatch
		{
			public static void Postfix(object __instance)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					TreasureRoomRelicProbePatch.CheckAndPickP2TreasureRelic(__instance, null);
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] TreasureRoomRelicBeginPatch Postfix exception: " + ex);
				}
			}
		}

		public static class InCombatCardSelectPatch
		{
			public static int PickSafeChooseACardFallbackIndex(IReadOnlyList<CardModel> cards)
			{
				if (cards == null || cards.Count == 0)
				{
					return -1;
				}
				for (int i = 0; i < cards.Count; i++)
				{
					CardModel c = cards[i];
					if (c != null && !LocalDuoHost.IsCurseOrStatusOrUnplayableCard(c))
					{
						return i;
					}
				}
				return 0;
			}

			public static bool FromChooseACardScreenPrefix(object context, IReadOnlyList<CardModel> cards, Player player, bool canSkip, ref Task<CardModel> __result)
			{
				try
				{
					if (!LocalSquadManager5_209.IsAiBot(player))
					{
						ChoiceSuppressionPatches.LastP1ChoicePassThroughTime = DateTime.UtcNow;
						return true;
					}
					if (cards != null)
					{
						foreach (CardModel card in cards)
						{
							if (card == null)
							{
								continue;
							}
							if (card.Owner == null)
							{
								card.Owner = player;
							}
							else if (card.Owner.NetId != player.NetId)
							{
								if (!TurnCoordinator.IsInEventRoom())
								{
									BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] circuit-open: cross-owner-block candidate pool owner mismatch");
									AutopilotFuse.TripCircuit("choice-candidate-pool", "cross-owner-block");
									return true;
								}
								card.Owner = player;
							}
						}
					}
					List<string> list = new List<string>();
					if (cards != null)
					{
						for (int i = 0; i < cards.Count; i++)
						{
							if (cards[i] != null)
							{
								list.Add(cards[i].Id.ToString());
							}
						}
					}
					string arg = string.Join(",", list.ToArray());
					GD.Print(string.Format("[AiTeammate][Flow] p2-choice-offer kind=in-combat-card-choice owner=P2 cards={0}", arg));
					DateTime utcNow = DateTime.UtcNow;
					CardModel cardModel = null;
					string arg2 = "none";
					string arg3 = "core";
					string arg4 = "core";
					try
					{
						if (cards != null && cards.Count > 0)
						{
							CombatManager instance = CombatManager.Instance;
							CombatState combatState = ((instance != null && instance.IsInProgress) ? instance.DebugOnlyGetState() : null);
							int remEnergy = ((player != null && player.PlayerCombatState != null) ? player.PlayerCombatState.Energy : 0);
							cardModel = cards[0];
							double num = ((combatState != null) ? LearnedValueStore.ScoreInCombatCardChoice(combatState, player, cardModel, "add_to_hand", remEnergy) : FlowCoordinator.GetCardScore(cardModel.Id.ToString()));
							for (int i = 1; i < cards.Count; i++)
							{
								if ((DateTime.UtcNow - utcNow).TotalSeconds >= 3.0)
								{
									break;
								}
								double num2 = ((combatState != null) ? LearnedValueStore.ScoreInCombatCardChoice(combatState, player, cards[i], "add_to_hand", remEnergy) : FlowCoordinator.GetCardScore(cards[i].Id.ToString()));
								if (num2 > num)
								{
									num = num2;
									cardModel = cards[i];
								}
							}
							arg2 = ((cardModel != null) ? cardModel.Id.ToString() : "none");
						}
					}
					catch (Exception ex)
					{
						arg4 = "core-error:" + ex.Message;
						arg3 = "fallback";
					}
					if ((DateTime.UtcNow - utcNow).TotalSeconds >= 3.0 || cardModel == null)
					{
						BattleTraceRecorder.SafePrint("[AiTeammate][Flow] in-combat-choice-fallback-skip");
						int fallbackIdx = (canSkip || cards == null || cards.Count == 0) ? -1 : PickSafeChooseACardFallbackIndex(cards);
						if (HybridCardSelectBridge.TryPassThrough(
							player,
							delegate { return PlayerChoiceResult.FromIndex((int?)fallbackIdx).ToNetData(); },
							"FromChooseACardScreen",
							fallbackIdx >= 0 ? ("fallback-" + fallbackIdx) : "skip"))
						{
							return true;
						}
						if (canSkip)
						{
							__result = Task.FromResult<CardModel>(null);
						}
						else
						{
							__result = Task.FromResult((cards != null && fallbackIdx >= 0 && fallbackIdx < cards.Count) ? cards[fallbackIdx] : ((cards != null && cards.Count > 0) ? cards[0] : null));
						}
						return false;
					}
					GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=in-combat-card-choice pick={0} reason={1} source={2}", arg2, arg4, arg3));
					int chosenCardIdx = -1;
					if (cards != null && cardModel != null)
					{
						for (int ci = 0; ci < cards.Count; ci++)
						{
							if (object.ReferenceEquals(cards[ci], cardModel))
							{
								chosenCardIdx = ci;
								break;
							}
						}
					}
					if (HybridCardSelectBridge.TryPassThrough(
						player,
						delegate { return PlayerChoiceResult.FromIndex((int?)chosenCardIdx).ToNetData(); },
						"FromChooseACardScreen",
						arg2))
					{
						return true;
					}
					__result = Task.FromResult(cardModel);
					return false;
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] in-combat-choice-fallback-skip exception: " + ex.Message);
					GD.Print("[AiTeammate][Flow] in-combat-choice-fallback-skip");
					int exIdx = (cards != null && cards.Count > 0) ? 0 : -1;
					if (HybridCardSelectBridge.TryPassThrough(
						player,
						delegate { return PlayerChoiceResult.FromIndex((int?)exIdx).ToNetData(); },
						"FromChooseACardScreen",
						"exception-fallback"))
					{
						return true;
					}
					__result = Task.FromResult((cards != null && cards.Count > 0) ? cards[0] : null);
					return false;
				}
			}

			public static bool FromSimpleGridPrefix(object context, IReadOnlyList<CardModel> cardsIn, Player player, object prefs, ref Task<IEnumerable<CardModel>> __result)
			{
				return InCombatGridDecide("in-combat-card-grid", cardsIn, player, prefs, ref __result);
			}

			public static bool FromSimpleGridForRewardsPrefix(object context, List<CardCreationResult> cards, Player player, object prefs, ref Task<IEnumerable<CardModel>> __result)
			{
				List<CardModel> list = new List<CardModel>();
				if (cards != null)
				{
					for (int i = 0; i < cards.Count; i++)
					{
						if (cards[i] != null && cards[i].Card != null)
						{
							list.Add(cards[i].Card);
						}
					}
				}
				return InCombatGridDecide("in-combat-choice", list, player, prefs, ref __result);
			}

			private static bool InCombatGridDecide(string kind, IReadOnlyList<CardModel> cardsIn, Player player, object prefs, ref Task<IEnumerable<CardModel>> __result)
			{
				List<CardModel> list = new List<CardModel>();
				List<CardModel> origCards = new List<CardModel>();
				if (cardsIn != null)
				{
					for (int oi = 0; oi < cardsIn.Count; oi++)
					{
						origCards.Add(cardsIn[oi]);
					}
				}
				try
				{
					if (!LocalSquadManager5_209.IsAiBot(player))
					{
						ChoiceSuppressionPatches.LastP1ChoicePassThroughTime = DateTime.UtcNow;
						return true;
					}
					if (cardsIn != null)
					{
						foreach (CardModel item in cardsIn)
						{
							if (item == null)
							{
								continue;
							}
							if (item.Owner == null)
							{
								item.Owner = player;
							}
							else if (item.Owner.NetId != player.NetId)
							{
								if (!TurnCoordinator.IsInEventRoom())
								{
									BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] circuit-open: cross-owner-block candidate pool owner mismatch");
									AutopilotFuse.TripCircuit("choice-candidate-pool", "cross-owner-block");
									return true;
								}
								item.Owner = player;
							}
						}
					}
					List<string> list2 = new List<string>();
					if (cardsIn != null)
					{
						for (int i = 0; i < cardsIn.Count; i++)
						{
							if (cardsIn[i] != null)
							{
								list2.Add(cardsIn[i].Id.ToString());
							}
						}
					}
					string text = string.Join(",", list2.ToArray());
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-offer kind={0} owner=P2 cards={1}", kind, text));
					DateTime utcNow = DateTime.UtcNow;
					int requestedCount = ResolveRequestedSelectCount(prefs, 1);
					List<CardModel> pool = new List<CardModel>();
					if (cardsIn != null)
					{
						for (int i = 0; i < cardsIn.Count; i++)
						{
							if (cardsIn[i] != null)
							{
								pool.Add(cardsIn[i]);
							}
						}
					}
					string arg = "unavailable:no-cards";
					if (pool.Count > 0)
					{
						int targetCount = Math.Min(pool.Count, requestedCount);
						List<CardModel> ranked;
						try
						{
							ranked = SortCardsByDynamicValueDesc(pool, player, utcNow, 3.0);
							list = TakeDistinctInstances(ranked, null, targetCount, null);
							List<string> pickedIds = new List<string>();
							for (int pi = 0; pi < list.Count; pi++)
							{
								pickedIds.Add((list[pi] != null && list[pi].Id != null) ? list[pi].Id.ToString() : "none");
							}
							arg = "input=" + text + " output=" + ((pickedIds.Count > 0) ? string.Join(",", pickedIds.ToArray()) : "none");
						}
						catch (Exception ex)
						{
							arg = "core-error:" + ex.Message;
							list = TakeDistinctInstances(pool, null, targetCount, null);
						}
					}
					if (list.Count > 0)
					{
						List<string> pickStrList = new List<string>();
						for (int pi = 0; pi < list.Count; pi++)
						{
							if (list[pi] != null && list[pi].Id != null)
							{
								pickStrList.Add(list[pi].Id.ToString());
							}
						}
						string pickStr = (pickStrList.Count > 0) ? string.Join(",", pickStrList.ToArray()) : "none";
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-resolved kind={0} pick={1} count={2}/{3} reason=core source=core core-decision {4}", kind, pickStr, list.Count, requestedCount, arg));
						if (HybridCardSelectBridge.TryPassThrough(
							player,
							delegate { return PlayerChoiceResult.FromIndexes(HybridCardSelectBridge.ResolveSelectedIndexes(origCards, list)).ToNetData(); },
							kind,
							pickStr))
						{
							return true;
						}
						__result = Task.FromResult((IEnumerable<CardModel>)list);
						return false;
					}
					bool flag = true;
					try
					{
						PropertyInfo propertyInfo = ((prefs != null) ? prefs.GetType().GetProperty("MinSelect") : null);
						if (propertyInfo != null && (int)propertyInfo.GetValue(prefs, null) > 0)
						{
							flag = false;
						}
					}
					catch
					{
					}
					if (!flag && pool.Count > 0)
					{
						list = TakeDistinctInstances(pool, null, Math.Min(pool.Count, requestedCount), null);
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-resolved kind={0} pick={1} count={2}/{3} reason=forced-min-select source=fallback", kind, list[0].Id, list.Count, requestedCount));
					}
					else
					{
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] in-combat-choice-fallback-skip kind={0} cards={1}", kind, text));
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-resolved kind={0} pick=skip reason=empty-grid source=fallback", kind));
					}
					if (HybridCardSelectBridge.TryPassThrough(
						player,
						delegate { return PlayerChoiceResult.FromIndexes(HybridCardSelectBridge.ResolveSelectedIndexes(origCards, list)).ToNetData(); },
						kind,
						list.Count > 0 ? "forced-min-select" : "empty-grid"))
					{
						return true;
					}
					__result = Task.FromResult((IEnumerable<CardModel>)list);
					return false;
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] in-combat-choice-fallback-skip exception: " + ex);
					BattleTraceRecorder.SafePrint("[AiTeammate][Flow] in-combat-choice-fallback-skip");
					if (cardsIn != null && cardsIn.Count > 0)
					{
						List<CardModel> fallbackPool = new List<CardModel>();
						for (int i = 0; i < cardsIn.Count; i++)
						{
							if (cardsIn[i] != null)
							{
								fallbackPool.Add(cardsIn[i]);
							}
						}
						if (fallbackPool.Count > 0)
						{
							int fallbackCount = Math.Min(fallbackPool.Count, ResolveRequestedSelectCount(prefs, 1));
							list = TakeDistinctInstances(fallbackPool, null, fallbackCount, null);
						}
					}
					if (HybridCardSelectBridge.TryPassThrough(
						player,
						delegate { return PlayerChoiceResult.FromIndexes(HybridCardSelectBridge.ResolveSelectedIndexes(origCards, list)).ToNetData(); },
						kind,
						"exception-fallback"))
					{
						return true;
					}
					__result = Task.FromResult((IEnumerable<CardModel>)list);
					return false;
				}
			}
		}

		public static class RelicRewardOnSelectProbePatch
		{
			public static void Prefix(RelicReward __instance)
			{
				try
				{
					if (__instance != null && LocalSquadManager5_209.IsAiBot(__instance.Player))
					{
						string text = ((__instance.Relic != null) ? __instance.Relic.Id.ToString() : ((__instance.ClaimedRelic != null) ? __instance.ClaimedRelic.Id.ToString() : "relic"));
						GD.Print(string.Format("[AiTeammate][Flow] p2-choice-offer kind=relic path=C owner=P{0} relic={1}", __instance.Player.NetId, text));
						GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=relic path=C pick={0} reason=auto-claim source=fallback", text));
					}
				}
				catch
				{
				}
			}
		}

		public static class SharedEventAutoProxyPatch
		{
			public static void Postfix(object[] __args)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					if (__args != null && __args.Length > 0 && __args[0] != null)
					{
						object obj = __args[0];
						PropertyInfo propertyInfo = AccessTools.Property(obj.GetType(), "IsShared");
						if (propertyInfo != null && (bool)propertyInfo.GetValue(obj, null))
						{
							GD.Print("[AiTeammate][Flow] shared-event-auto-proxied");
						}
					}
				}
				catch
				{
				}
			}
		}

		public static class EventAutoSwitchPrefixPatch
		{
			public static bool Prefix(object[] __args)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				try
				{
					if (TurnCoordinator.IsEnteringRoom)
					{
						return false;
					}
					if (FlowCoordinator.P2EventManualTakeover)
					{
						return true;
					}
					if (!FlowCoordinator.AutoEventEnabled)
					{
						return true;
					}
					if (FlowCoordinator.IsSubPageManualInteracting)
					{
						return true;
					}
					Player player = FlowCoordinator.GetPlayer2();
					if (player == null)
					{
						return true;
					}
					object obj = null;
					if (RunManager.Instance != null)
					{
						obj = RunManager.Instance.EventSynchronizer;
					}
					if (obj == null)
					{
						return true;
					}
					if (FlowCoordinator.ResolveAllBotsPendingEvent(obj))
					{
						return false;
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] EventAutoSwitchPrefixPatch exception: " + ex);
				}
				return true;
			}
		}

		public static class EventSynchronizerPendingProbePatch
		{
			public static void Postfix(object __instance)
			{
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return;
				}
				try
				{
					if (!FlowCoordinator.AutoEventEnabled || __instance == null || FlowCoordinator.IsSubPageManualInteracting)
					{
						return;
					}
					int capturedRoomGen = ReloadGenerationWatchdog5_262.RoomGen;
					Callable.From(delegate
					{
						try
						{
							if (!ReloadGenerationWatchdog5_262.IsRoomGenCurrent(capturedRoomGen)) return;
							if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent()) return;
							if (!FlowCoordinator.AutoEventEnabled || FlowCoordinator.IsSubPageManualInteracting) return;
							if (RunManager.Instance == null || RunManager.Instance.EventSynchronizer == null) return;
							Player player = FlowCoordinator.GetPlayer2();
							if (player != null)
							{
								FlowCoordinator.ResolveAllBotsPendingEvent(RunManager.Instance.EventSynchronizer);
							}
						}
						catch (Exception exInner)
						{
							GD.PrintErr("[AiTeammate][Flow] Deferred EventSynchronizerPendingProbePatch exception: " + exInner);
						}
					}).CallDeferred();
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] EventSynchronizerPendingProbePatch exception: " + ex);
				}
			}
		}

		public static class RestSiteNextPlayerPatch
		{
			public static void Postfix(object synchronizer, ulong currentPlayerId, ref ulong nextPlayerId, ref bool __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					if (!FlowCoordinator.AutoRestSiteEnabled || ObserverMode.IsObserverOnlyActive() || !__result || !TurnCoordinator.IsManagedBotNetId(nextPlayerId))
					{
						return;
					}
					List<Player> managedBotPlayers = LocalSquadManager5_209.GetManagedBotPlayers(FlowCoordinator.GetRunState());
					Player player = null;
					for (int i = 0; i < managedBotPlayers.Count; i++)
					{
						if (managedBotPlayers[i] != null && managedBotPlayers[i].NetId == nextPlayerId)
						{
							player = managedBotPlayers[i];
							break;
						}
					}
					if (player == null)
					{
						player = FlowCoordinator.GetPlayer2();
					}
					if (player != null && player.NetId == nextPlayerId && FlowCoordinator.ResolveP2RestSite(synchronizer, player))
					{
						__result = false;
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] RestSiteNextPlayerPatch exception: " + ex);
				}
			}
		}

		public static class RestSiteAutoSwitchPrefixPatch
		{
			public static bool Prefix(ulong targetPlayerId)
			{
				if (LocalSquadManager5_209.IsAiBotNetId(targetPlayerId))
				{
					return false;
				}
				return true;
			}
		}

		public static class RestSiteProbePatch
		{
			public static void Postfix(object __instance, int index, object __result)
			{
				try
				{
					Player player = FlowCoordinator.GetPlayer2();
					if (player != null && __instance != null)
					{
						MethodInfo methodInfo = AccessTools.Method(__instance.GetType(), "GetOptionsForPlayer", new Type[1] { typeof(Player) });
						ICollection collection = ((methodInfo != null) ? (methodInfo.Invoke(__instance, new object[1] { player }) as ICollection) : null);
						int num = ((collection != null) ? collection.Count : 0);
						GD.Print(string.Format("[AiTeammate][Flow] probe: RestSite nextPlayerId==P2 options={0}", num));
					}
				}
				catch
				{
				}
			}
		}

		public static class CardSelectHybridCleanupPatch
		{
			public static void Postfix(object[] __args, Task __result)
			{
				HybridCardSelectBridge.CleanupIfSyncCompleted(__args, __result);
			}
		}

		internal static class HybridCardSelectBridge
		{
			private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _lastTokenBySlot =
				new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);

			public static string CanonicalChoiceSourceFamily(string source)
			{
				if (string.IsNullOrEmpty(source)) return "card-select";
				if (string.Equals(source, "CardSelectFromHandBotPatch", StringComparison.Ordinal)
					|| string.Equals(source, "FromHand", StringComparison.Ordinal)
					|| source.StartsWith("FromHand:", StringComparison.Ordinal))
				{
					return "FromHand";
				}
				if (string.Equals(source, "CardSelectFromSimpleGridPatch", StringComparison.Ordinal)
					|| string.Equals(source, "FromSimpleGrid", StringComparison.Ordinal)
					|| source.StartsWith("FromSimpleGrid:", StringComparison.Ordinal))
				{
					return "FromSimpleGrid";
				}
				if (string.Equals(source, "CardSelectFromSimpleGridForRewardsPatch", StringComparison.Ordinal)
					|| string.Equals(source, "FromSimpleGridForRewards", StringComparison.Ordinal)
					|| source.StartsWith("FromSimpleGridForRewards:", StringComparison.Ordinal))
				{
					return "FromSimpleGridForRewards";
				}
				if (string.Equals(source, "CardSelectFromChooseACardScreenPatch", StringComparison.Ordinal)
					|| string.Equals(source, "FromChooseACardScreen", StringComparison.Ordinal)
					|| source.StartsWith("FromChooseACardScreen:", StringComparison.Ordinal))
				{
					return "FromChooseACardScreen";
				}
				if (string.Equals(source, "FromCombatPile", StringComparison.Ordinal)
					|| source.StartsWith("FromCombatPile:", StringComparison.Ordinal))
				{
					return "FromCombatPile";
				}
				if (string.Equals(source, "FromDeckForUpgrade", StringComparison.Ordinal)
					|| source.StartsWith("FromDeckForUpgrade:", StringComparison.Ordinal))
				{
					return "FromDeckForUpgrade";
				}
				if (string.Equals(source, "FromDeckForEnchantment", StringComparison.Ordinal)
					|| source.StartsWith("FromDeckForEnchantment:", StringComparison.Ordinal))
				{
					return "FromDeckForEnchantment";
				}
				if (string.Equals(source, "FromDeckForRemoval", StringComparison.Ordinal)
					|| source.StartsWith("FromDeckForRemoval:", StringComparison.Ordinal))
				{
					return "FromDeckForRemoval";
				}
				if (string.Equals(source, "FromDeckForTransformation", StringComparison.Ordinal)
					|| source.StartsWith("FromDeckForTransformation:", StringComparison.Ordinal))
				{
					return "FromDeckForTransformation";
				}
				if (string.Equals(source, "FromDeckGeneric", StringComparison.Ordinal)
					|| source.StartsWith("FromDeckGeneric:", StringComparison.Ordinal))
				{
					return "FromDeckGeneric";
				}
				if (string.Equals(source, "FromChooseABundleScreen", StringComparison.Ordinal)
					|| source.StartsWith("FromChooseABundleScreen:", StringComparison.Ordinal))
				{
					return "FromChooseABundleScreen";
				}
				return source;
			}

			private static string BuildSlotKey(ulong botNetId, bool isCombatCard, string source)
			{
				return botNetId.ToString() + ":" + (isCombatCard ? "1" : "0") + ":" + CanonicalChoiceSourceFamily(source);
			}

			public static bool TryPassThrough(
				Player player,
				Func<MegaCrit.Sts2.Core.Entities.Multiplayer.NetPlayerChoiceResult> buildNetResult,
				string source,
				string summary)
			{
				if (player == null || !HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(player)) return false;
				// Key safety guard: LocalContext.NetId MUST NOT equal bot's NetId, or native CardSelectCmd opens UI on Host!
				if (LocalContext.NetId.HasValue && LocalContext.NetId.Value == player.NetId)
				{
					ulong hostId = TurnCoordinator.GetPlayer1NetId();
					if (hostId != 0UL && !ObserverMode.IsObserverOnlyActive())
					{
						LocalContext.NetId = hostId;
					}
				}
				try
				{
					var netRes = buildNetResult();
					bool isCombatCard = (netRes.type == MegaCrit.Sts2.Core.Entities.Models.PlayerChoiceType.CombatCard);
					string slotKey = BuildSlotKey(player.NetId, isCombatCard, source);
					int prevToken;
					if (_lastTokenBySlot.TryGetValue(slotKey, out prevToken) && prevToken > 0)
					{
						LocalDuoHost.DiscardUnconsumedPrecomputedChoice(player.NetId, prevToken);
					}
					int token = LocalDuoHost.EnqueueHybridPrecomputedChoice(player.NetId, netRes, source, summary, isCombatCard);
					if (token > 0)
					{
						_lastTokenBySlot[slotKey] = token;
					}
					else
					{
						int removed;
						_lastTokenBySlot.TryRemove(slotKey, out removed);
					}
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Hybrid] CardSelectCmd ToNetData failed (" + (source ?? "unknown") + "): " + ex.Message);
				}
				return true;
			}

			public static List<int> ResolveSelectedIndexes(IList<CardModel> pool, IList<CardModel> selected)
			{
				var idxs = new List<int>();
				if (pool == null || selected == null) return idxs;
				for (int si = 0; si < selected.Count; si++)
				{
					CardModel s = selected[si];
					if (s == null) continue;
					for (int pi = 0; pi < pool.Count; pi++)
					{
						if (object.ReferenceEquals(pool[pi], s))
						{
							idxs.Add(pi);
							break;
						}
					}
				}
				return idxs;
			}

			public static void ClearLastTokenIfMatch(ulong botNetId, int token)
			{
				if (botNetId == 0UL || token <= 0) return;
				string prefix = botNetId.ToString() + ":";
				foreach (KeyValuePair<string, int> kv in _lastTokenBySlot)
				{
					if (kv.Key != null && kv.Key.StartsWith(prefix, StringComparison.Ordinal) && kv.Value == token)
					{
						int removed;
						_lastTokenBySlot.TryRemove(kv.Key, out removed);
					}
				}
			}

			public static void ClearTokensForPlayer(ulong botNetId)
			{
				if (botNetId == 0UL) return;
				string prefix = botNetId.ToString() + ":";
				foreach (KeyValuePair<string, int> kv in _lastTokenBySlot)
				{
					if (kv.Key != null && kv.Key.StartsWith(prefix, StringComparison.Ordinal))
					{
						int removed;
						_lastTokenBySlot.TryRemove(kv.Key, out removed);
					}
				}
			}

			public static void ClearAllTokens()
			{
				_lastTokenBySlot.Clear();
			}

			public static bool TryGetLastTokenForTests(ulong botNetId, out int token)
			{
				token = 0;
				if (botNetId == 0UL) return false;
				string prefix = botNetId.ToString() + ":";
				foreach (KeyValuePair<string, int> kv in _lastTokenBySlot)
				{
					if (kv.Key != null && kv.Key.StartsWith(prefix, StringComparison.Ordinal) && kv.Value > 0)
					{
						token = kv.Value;
						return true;
					}
				}
				return false;
			}

			public static void CleanupIfSyncCompleted(object[] args, Task resultTask)
			{
				try
				{
					if (args == null || resultTask == null || !resultTask.IsCompleted) return;
					for (int i = 0; i < args.Length; i++)
					{
						Player p = args[i] as Player;
						if (p == null) continue;
						string prefix = p.NetId.ToString() + ":";
						foreach (KeyValuePair<string, int> kv in _lastTokenBySlot)
						{
							if (kv.Key != null && kv.Key.StartsWith(prefix, StringComparison.Ordinal))
							{
								int token;
								if (_lastTokenBySlot.TryRemove(kv.Key, out token) && token > 0)
								{
									LocalDuoHost.DiscardUnconsumedPrecomputedChoice(p.NetId, token);
								}
							}
						}
						break;
					}
				}
				catch { }
			}
		}

		public static class CardSelectFromDeckForTransformationPatch
		{
			public static bool IsCardEligibleForTransformation(CardModel card)
			{
				return card != null
					&& card.Type != MegaCrit.Sts2.Core.Entities.Cards.CardType.Quest
					&& card.IsTransformable;
			}

			public static bool Prefix(Player player, object prefs, Func<CardModel, MegaCrit.Sts2.Core.Entities.Cards.CardTransformation> cardToTransformation, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				DateTime utcNow = DateTime.UtcNow;
				try
				{
					if (player == null)
					{
						return true;
					}
					if (!LocalSquadManager5_209.IsAiBot(player))
					{
						ChoiceSuppressionPatches.LastP1ChoicePassThroughTime = DateTime.UtcNow;
						return true;
					}
					int num = ResolveRequestedSelectCount(prefs, 1);
					string fingerprint = "transform:p" + player.NetId + ":" + ((player.Deck != null && player.Deck.Cards != null) ? player.Deck.Cards.Count : 0) + ":n=" + num;
					if (!AutopilotFuse.TryBeginOffer("transform", fingerprint))
					{
						BattleTraceRecorder.SafePrint("[AiTeammate][Flow] transform circuit-open: fail-open to manual selection");
						return true;
					}
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-offer kind=transform owner=P{0}", player.NetId));
					List<CardModel> list = new List<CardModel>();
					List<CardModel> list2 = new List<CardModel>();
					bool flag = false;
					List<string> list3 = new List<string>();
					if (player.Deck != null && player.Deck.Cards != null)
					{
						Dictionary<string, int> dictionary = new Dictionary<string, int>();
						foreach (CardModel card in player.Deck.Cards)
						{
							if (card == null)
							{
								continue;
							}
							string cardId = card.Id.ToString();
							foreach (string cardTag in FlowCoordinator.GetCardTags(cardId))
							{
								if (dictionary.ContainsKey(cardTag))
								{
									dictionary[cardTag]++;
								}
								else
								{
									dictionary[cardTag] = 1;
								}
							}
						}
						string[] array = new string[3] { "vulnerable-source", "card-draw-engine", "block-scaling" };
						List<CardModel> list4 = new List<CardModel>();
						foreach (CardModel card2 in player.Deck.Cards)
						{
							if (!IsCardEligibleForTransformation(card2))
							{
								continue;
							}
							list4.Add(card2);
							string cardId = card2.Id.ToString();
							bool flag2 = false;
							string arg = null;
							foreach (string text in array)
							{
								if (FlowCoordinator.HasCardTag(cardId, text))
								{
									int value = 0;
									dictionary.TryGetValue(text, out value);
									if (value <= 1)
									{
										flag2 = true;
										arg = text;
										break;
									}
								}
							}
							if (flag2)
							{
								BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] transform-guard-blocked: card={0} tag={1} sole-source in deck, preserving", cardId, arg));
							}
							else
							{
								list2.Add(card2);
							}
						}
						List<CardModel> list5 = ((list2.Count > 0) ? list2 : list4);
						flag = false;
						string text2 = null;
						list3 = new List<string>();
						if (list5.Count == 0)
						{
							text2 = "zero-candidates";
						}
						else if ((DateTime.UtcNow - utcNow).TotalSeconds >= 2.0)
						{
							text2 = "timeout";
						}
						else
						{
							try
							{
								Assembly assembly = FlowCoordinator.FindLiveSpireStrategistAssembly();
								if (assembly == null)
								{
									text2 = "no-assembly";
								}
								else
								{
									Type type = assembly.GetType("SpireStrategist.Mod.SnapshotReader");
									Type type2 = assembly.GetType("SpireStrategist.Core.StrategicValue");
									if (type == null || type2 == null)
									{
										text2 = "types-missing";
									}
									else
									{
										MethodInfo methodInfo = null;
										MethodInfo methodInfo2 = null;
										MethodInfo[] methods = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
										foreach (MethodInfo methodInfo3 in methods)
										{
											if (methodInfo3.Name == "Read" && methodInfo3.GetParameters().Length == 2)
											{
												methodInfo = methodInfo3;
											}
											else if (methodInfo3.Name == "ReadCard" && methodInfo3.GetParameters().Length == 1)
											{
												methodInfo2 = methodInfo3;
											}
										}
										if (methodInfo == null || methodInfo2 == null)
										{
											text2 = "read-methods-missing";
										}
										else
										{
											IRunState runState = FlowCoordinator.GetRunState();
											object obj3 = ((runState != null) ? methodInfo.Invoke(null, new object[2] { runState, player }) : null);
											if (obj3 == null)
											{
												text2 = "no-snapshot";
											}
											else
											{
												FieldInfo fieldInfo = AccessTools.Field(obj3.GetType(), "<PlayerCount>k__BackingField");
												if (fieldInfo != null)
												{
													fieldInfo.SetValue(obj3, 1);
												}
												ConstructorInfo constructorInfo = type2.GetConstructor(new Type[1] { obj3.GetType() });
												if (constructorInfo == null)
												{
													ConstructorInfo[] constructors = type2.GetConstructors();
													foreach (ConstructorInfo constructorInfo2 in constructors)
													{
														if (constructorInfo2.GetParameters().Length == 1)
														{
															constructorInfo = constructorInfo2;
															break;
														}
													}
												}
												MethodInfo method = type2.GetMethod("Remove", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
												if (constructorInfo == null || method == null)
												{
													text2 = "strategic-value-reflection-failed";
												}
												else
												{
													object obj4 = constructorInfo.Invoke(new object[1] { obj3 });
													Dictionary<CardModel, double> removeScores = new Dictionary<CardModel, double>();
													bool flag3 = false;
													foreach (CardModel item in list5)
													{
														if (item == null)
														{
															continue;
														}
														if ((DateTime.UtcNow - utcNow).TotalSeconds >= 2.0)
														{
															text2 = "timeout";
															break;
														}
														object obj5 = methodInfo2.Invoke(null, new object[1] { item });
														if (obj5 != null)
														{
															object value2 = method.Invoke(obj4, new object[1] { obj5 });
															double num2 = Convert.ToDouble(value2);
															if (!double.IsNaN(num2) && !double.IsInfinity(num2))
															{
																double remUrg = DeckDietPolicy5_192.RemovalUrgency(item, list5, DeckDietPolicy5_192.ClassNameOf(player));
																double dsRem = MacroDeepSets5_198.ScoreRemovalMarginalResidual(item, player, runState as MegaCrit.Sts2.Core.Runs.RunState);
																removeScores[item] = num2 + remUrg * 0.05 + dsRem * 0.25;
																flag3 = true;
															}
														}
													}
													if (string.IsNullOrEmpty(text2))
													{
														if (!flag3 || removeScores.Count == 0)
														{
															text2 = "all-scores-invalid";
														}
														else
														{
															list5.Sort(delegate(CardModel a, CardModel b)
															{
																double value3 = (removeScores.ContainsKey(a) ? removeScores[a] : double.MinValue);
																return (removeScores.ContainsKey(b) ? removeScores[b] : double.MinValue).CompareTo(value3);
															});
															int targetCount = Math.Min(num, list5.Count);
															if (targetCount > 0)
															{
																list = TakeDistinctInstances(list5, null, targetCount, null);
															}
															int num3 = Math.Min(5, list5.Count);
															for (int k = 0; k < num3; k++)
															{
																CardModel cardModel = list5[k];
																double num4 = (removeScores.ContainsKey(cardModel) ? removeScores[cardModel] : double.NaN);
																list3.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1:F1}", cardModel.Id.ToString(), num4));
															}
															flag = true;
														}
													}
												}
											}
										}
									}
								}
							}
							catch (Exception ex)
							{
								text2 = ex.Message;
							}
						}
						bool snTransformUsed = false;
						if (!flag && SpireNetBrainAdapter.IsEnabled && list5.Count > 0)
						{
							RunState rsTf = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
							List<CardModel> snTfPicked;
							int tfTarget = Math.Min(num, list5.Count);
							if (tfTarget > 0 && SpireNetBrainAdapter.TryDecideCardSelectMulti(rsTf, player, SpireHost.Driver.CardSelectKind.DeckTransform, list5, tfTarget, tfTarget, false, out snTfPicked) && snTfPicked != null && snTfPicked.Count > 0)
							{
								list = snTfPicked;
								snTransformUsed = true;
							}
						}
						if (!flag && !snTransformUsed)
						{
							if (!string.IsNullOrEmpty(text2))
							{
								BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] transform-core-fallback reason={0}", text2));
							}
							list.Clear();
							list5.Sort(delegate(CardModel a, CardModel b)
							{
								double remScoreA = FlowCoordinator.GetDynamicRemovalScore(a, player, list5);
								double remScoreB = FlowCoordinator.GetDynamicRemovalScore(b, player, list5);
								return remScoreB.CompareTo(remScoreA);
							});
							int fallbackTarget = Math.Min(num, list5.Count);
							if (fallbackTarget > 0)
							{
								list = TakeDistinctInstances(list5, null, fallbackTarget, null);
							}
						}
					}
					AutopilotFuse.MarkResolved("transform", fingerprint);
					FlowCoordinator.LastChildCardChoiceCompleted = true;
					List<string> list6 = new List<string>();
					for (int k = 0; k < list.Count; k++)
					{
						list6.Add(list[k].Id.ToString());
					}
					string arg2 = string.Join(",", list6.ToArray());
					if (flag)
					{
						string arg3 = string.Join(",", list3.ToArray());
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=transform pick={0} count={1} reason=core-remove-benefit source=spire-strategist scores={2}", arg2, list.Count, arg3));
					}
					else if (SpireNetBrainAdapter.IsEnabled && list.Count > 0)
					{
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=transform pick={0} count={1} reason=spirenet source=spirenet:card_select", arg2, list.Count));
					}
					else
					{
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=transform pick={0} count={1} reason=card-score-lowest source=card_scores", arg2, list.Count));
					}
					if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromMutableDeckCards(list).ToNetData(); }, "FromDeckForTransformation", arg2))
					{
						return true;
					}
					__result = Task.FromResult((IEnumerable<CardModel>)list);
					return false;
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] CardSelectFromDeckForTransformationPatch exception: " + ex);
					return true;
				}
			}
		}

		public static class CardSelectFromDeckGenericPatch
		{
			private static void SortGenericCandidates(List<CardModel> candidates, Player player, bool pickHighest)
			{
				if (candidates == null || candidates.Count <= 1)
				{
					return;
				}
				if (pickHighest)
				{
					candidates.Sort(delegate(CardModel a, CardModel b)
					{
						double cardScore3 = FlowCoordinator.GetDynamicCardValue(a, player);
						return FlowCoordinator.GetDynamicCardValue(b, player).CompareTo(cardScore3);
					});
				}
				else
				{
					candidates.Sort(delegate(CardModel a, CardModel b)
					{
						double remA = FlowCoordinator.GetDynamicRemovalScore(a, player, candidates);
						double remB = FlowCoordinator.GetDynamicRemovalScore(b, player, candidates);
						return remB.CompareTo(remA);
					});
				}
			}

			public static bool ResolveGenericDeckSelectIsPositive(string promptLower)
			{
				string text = string.IsNullOrEmpty(promptLower) ? "" : promptLower.ToLowerInvariant();
				if (text.Contains("upgrade") || text.Contains("duplicate") || text.Contains("copy") ||
					text.Contains("enchant") || text.Contains("create") || text.Contains("clone") ||
					text.Contains("obtain") || text.Contains("升级") || text.Contains("复制") ||
					text.Contains("附魔") || text.Contains("生成") || text.Contains("创生"))
				{
					return true;
				}
				if (text.Contains("remove") || text.Contains("purge") || text.Contains("transform") ||
					text.Contains("discard") || text.Contains("exhaust") || text.Contains("移除") ||
					text.Contains("删除") || text.Contains("变化") || text.Contains("弃") ||
					text.Contains("消耗"))
				{
					return false;
				}
				return true;
			}

			public static bool Prefix(Player player, object prefs, Func<CardModel, bool> filter, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				DateTime utcNow = DateTime.UtcNow;
				try
				{
					if (player == null)
					{
						return true;
					}
					if (!LocalSquadManager5_209.IsAiBot(player))
					{
						ChoiceSuppressionPatches.LastP1ChoicePassThroughTime = DateTime.UtcNow;
						return true;
					}
					int num = ResolveRequestedSelectCount(prefs, 1);
					string text = LocalDuoHost.ExtractPrefsPromptText(prefs);
					bool flag = ResolveGenericDeckSelectIsPositive(text);
					string fingerprint = "generic:p" + player.NetId + ":" + ((player.Deck != null && player.Deck.Cards != null) ? player.Deck.Cards.Count : 0) + ":n=" + num + ":" + (flag ? "high" : "low");
					if (!AutopilotFuse.TryBeginOffer("generic", fingerprint))
					{
						BattleTraceRecorder.SafePrint("[AiTeammate][Flow] generic circuit-open: fail-open to manual selection");
						return true;
					}
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-offer kind=generic owner=P{0} intent={1}", player.NetId, flag ? "highest" : "lowest"));
					List<CardModel> list = new List<CardModel>();
					List<CardModel> list2 = new List<CardModel>();
					if (player.Deck != null && player.Deck.Cards != null)
					{
						Dictionary<string, int> dictionary = new Dictionary<string, int>();
						if (!flag)
						{
							foreach (CardModel card in player.Deck.Cards)
							{
								if (card == null)
								{
									continue;
								}
								string cardId = card.Id.ToString();
								foreach (string cardTag in FlowCoordinator.GetCardTags(cardId))
								{
									if (dictionary.ContainsKey(cardTag))
									{
										dictionary[cardTag]++;
									}
									else
									{
										dictionary[cardTag] = 1;
									}
								}
							}
						}
						string[] array = new string[3] { "vulnerable-source", "card-draw-engine", "block-scaling" };
						List<CardModel> list3 = new List<CardModel>();
						foreach (CardModel card2 in player.Deck.Cards)
						{
							if (card2 == null || (filter != null && !filter(card2)) || (flag && text.Contains("upgrade") && !card2.IsUpgradable))
							{
								continue;
							}
							list3.Add(card2);
							if (!flag)
							{
								string cardId = card2.Id.ToString();
								bool flag2 = false;
								string arg = null;
								foreach (string text2 in array)
								{
									if (FlowCoordinator.HasCardTag(cardId, text2))
									{
										int value2 = 0;
										dictionary.TryGetValue(text2, out value2);
										if (value2 <= 1)
										{
											flag2 = true;
											arg = text2;
											break;
										}
									}
								}
								if (flag2)
								{
									BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] generic-guard-blocked: card={0} tag={1} sole-source in deck, preserving", cardId, arg));
									continue;
								}
							}
							list2.Add(card2);
						}
						List<CardModel> list4 = ((list2.Count > 0) ? list2 : list3);
						bool snGenericUsed = false;
						if (SpireNetBrainAdapter.IsEnabled && list4.Count > 0)
						{
							RunState rsGen = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
							List<CardModel> snGenPicked;
							int genTarget = Math.Min(num, list4.Count);
							if (genTarget > 0 && SpireNetBrainAdapter.TryDecideCardSelectMulti(rsGen, player, SpireHost.Driver.CardSelectKind.DeckGeneric, list4, genTarget, genTarget, false, out snGenPicked) && snGenPicked != null && snGenPicked.Count > 0)
							{
								list = snGenPicked;
								snGenericUsed = true;
							}
						}
						if (!snGenericUsed)
						{
							SortGenericCandidates(list4, player, flag);
							if (list2.Count > 0 && list2.Count < num && list3.Count > list2.Count)
							{
								SortGenericCandidates(list3, player, flag);
								list = TakeDistinctInstances(list4, list3, Math.Min(num, list3.Count), null);
							}
							else if (list4.Count > 0)
							{
								list = TakeDistinctInstances(list4, null, Math.Min(num, list4.Count), null);
							}
						}
					}
					AutopilotFuse.MarkResolved("generic", fingerprint);
					FlowCoordinator.LastChildCardChoiceCompleted = true;
					List<string> list5 = new List<string>();
					for (int j = 0; j < list.Count; j++)
					{
						list5.Add(list[j].Id.ToString());
					}
					string arg2 = string.Join(",", list5.ToArray());
					string arg3 = (SpireNetBrainAdapter.IsEnabled && list.Count > 0) ? "spirenet" : (flag ? "card-score-highest" : "card-score-lowest");
					string genSrc = (SpireNetBrainAdapter.IsEnabled && list.Count > 0) ? "spirenet:card_select" : "card_scores";
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=generic pick={0} count={1} reason={2} source={3}", arg2, list.Count, arg3, genSrc));
					if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromMutableDeckCards(list).ToNetData(); }, "FromDeckGeneric", arg2))
					{
						return true;
					}
					__result = Task.FromResult((IEnumerable<CardModel>)list);
					return false;
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] CardSelectFromDeckGenericPatch exception: " + ex);
					return true;
				}
			}
		}

		public static class CardSelectFromDeckForUpgradePatch
		{
			public static bool IsExecutingRestUpgrade = false;

			public static CardModel LastUpgradeTargetCard = null;

			public static void CardCmdUpgradePostfix(CardModel card)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					if (card != null)
					{
						ulong player2NetId = TurnCoordinator.GetPlayer2NetId();
						if (player2NetId != 0 && card.Owner != null && card.Owner.NetId == player2NetId && (IsExecutingRestUpgrade || (LastUpgradeTargetCard != null && LastUpgradeTargetCard == card)))
						{
							IsExecutingRestUpgrade = false;
							string arg = ((card.Id != null) ? card.Id.ToString() : "unknown");
							GD.Print(string.Format("[AiTeammate][Flow] rest-upgrade-backend-confirmed owner=P2 card={0}", arg));
							GD.Print(string.Format("[AiTeammate][Flow] rest-upgrade-resolved owner=P2 card={0}", arg));
							LastUpgradeTargetCard = null;
						}
					}
				}
				catch
				{
				}
			}

			public static bool Prefix(Player player, object prefs, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				DateTime utcNow = DateTime.UtcNow;
				bool flag = false;
				bool flag2 = false;
				int requestedCount = 1;
				List<CardModel> list = new List<CardModel>();
				try
				{
					if (player == null)
					{
						return true;
					}
					flag = LocalSquadManager5_209.IsAiBot(player);
					flag2 = !flag && LocalDuoHost.IsAutoClimbP1Active;
					if (!flag && !flag2)
					{
						ChoiceSuppressionPatches.LastP1ChoicePassThroughTime = DateTime.UtcNow;
						return true;
					}
					requestedCount = ResolveRequestedSelectCount(prefs, 1);
					string arg = (flag ? ("P" + player.NetId) : "P1");
					if (player.Deck != null && player.Deck.Cards != null)
					{
						foreach (CardModel card in player.Deck.Cards)
						{
							if (IsUpgradablePredicate(card))
							{
								list.Add(card);
							}
						}
					}
					if (list.Count == 0)
					{
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] rest-upgrade-empty owner={0} reason=no-upgradable-cards -> returning empty selection", arg));
						if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromMutableDeckCards(new List<CardModel>()).ToNetData(); }, "FromDeckForUpgrade:empty", "empty"))
						{
							return true;
						}
						__result = Task.FromResult((IEnumerable<CardModel>)new List<CardModel>());
						return false;
					}
					int num = ((player.Deck != null && player.Deck.Cards != null) ? player.Deck.Cards.Count : 0);
					int targetCount = Math.Min(list.Count, requestedCount);
					string fingerprint = string.Format("upgrade:{0}:{1}:{2}:n={3}", arg, num, list.Count, targetCount);
					if (!AutopilotFuse.TryBeginOffer("upgrade", fingerprint, true))
					{
						List<CardModel> fallbackSelected = TakeDistinctInstances(list, null, targetCount, IsUpgradablePredicate);
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] upgrade circuit-open owner={0}: deterministic fallback count={1}/{2}", arg, fallbackSelected.Count, requestedCount));
						if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromMutableDeckCards(fallbackSelected).ToNetData(); }, "FromDeckForUpgrade:fuse", "fuse"))
						{
							return true;
						}
						__result = Task.FromResult((IEnumerable<CardModel>)fallbackSelected);
						return false;
					}
					Dictionary<CardModel, double> cardScores = new Dictionary<CardModel, double>();
					string text = null;
					string adUpgAttrExtra = null;
					if (AlphaDefectMacroEngine.IsActiveForPlayer(player))
					{
						try
						{
							MacroDecisionResult adUpg = AlphaDefectMacroEngine.EvaluateSmithUpgrade(player, FlowCoordinator.GetRunState() as RunState, list);
							if (adUpg.Success && adUpg.ChosenIndex >= 0 && adUpg.ChosenIndex < list.Count)
							{
								for (int ui = 0; ui < list.Count; ui++)
								{
									cardScores[list[ui]] = (adUpg.AllLogits != null && ui < adUpg.AllLogits.Length) ? adUpg.AllLogits[ui] : 0.0;
								}
								cardScores[list[adUpg.ChosenIndex]] = 1000000.0 + adUpg.ChosenLogit;
								text = "alphadefect_onnx";
								adUpgAttrExtra = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adUpg, player);
							}
						}
						catch (Exception exAdUpg)
						{
							string msg = "[AiTeammate][AlphaDefect] rest-upgrade evaluate fallback: " + exAdUpg.GetType().Name + ": " + exAdUpg.Message;
							HeadlessClimbRuntime.Log(msg);
							BattleTraceRecorder.SafePrintErr(msg);
						}
					}
					Assembly assembly = (text != "alphadefect_onnx") ? FlowCoordinator.FindLiveSpireStrategistAssembly() : null;
					if (assembly != null)
					{
						try
						{
							Type type = assembly.GetType("SpireStrategist.Mod.SnapshotReader");
							Type type2 = assembly.GetType("SpireStrategist.Core.CardMechanics");
							MethodInfo methodInfo = ((type != null) ? type.GetMethod("Read", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) : null);
							MethodInfo methodInfo2 = ((type != null) ? type.GetMethod("ReadCard", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic) : null);
							MethodInfo methodInfo3 = ((type2 != null) ? type2.GetMethod("Upgrade", BindingFlags.Static | BindingFlags.Public) : null);
							if (methodInfo != null && methodInfo2 != null && methodInfo3 != null)
							{
								IRunState runState = FlowCoordinator.GetRunState();
								object obj = methodInfo.Invoke(null, new object[2] { runState, player });
								if (obj != null)
								{
									FieldInfo field = obj.GetType().GetField("<PlayerCount>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
									if (field != null)
									{
										field.SetValue(obj, 1);
									}
									foreach (CardModel item in list)
									{
										object obj2 = methodInfo2.Invoke(null, new object[1] { item });
										double num2 = (double)methodInfo3.Invoke(null, new object[2] { obj, obj2 });
										cardScores[item] = num2 + LearnedValueStore.ScoreDeckUpgradeCard(player, item) * 0.25;
									}
									text = "spire-strategist";
								}
							}
						}
						catch (Exception ex)
						{
							BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] rest-upgrade-strategist-failed exception=" + ex);
						}
					}
					if (text != "spire-strategist" && text != "alphadefect_onnx")
					{
						text = "sts2_deck_eval";
						foreach (CardModel item2 in list)
						{
							cardScores[item2] = LearnedValueStore.ScoreDeckUpgradeCard(player, item2);
						}
					}
					list.Sort(delegate(CardModel a, CardModel b)
					{
						double value = (cardScores.ContainsKey(a) ? cardScores[a] : 0.0);
						int num4 = (cardScores.ContainsKey(b) ? cardScores[b] : 0.0).CompareTo(value);
						return (num4 != 0) ? num4 : string.Compare(a.Id.ToString(), b.Id.ToString(), StringComparison.Ordinal);
					});
					List<string> list2 = new List<string>();
					foreach (CardModel item3 in list)
					{
						double num3 = (cardScores.ContainsKey(item3) ? cardScores[item3] : 0.0);
						list2.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1:F2}", item3.Id, num3));
					}
					string arg2 = string.Join(",", list2.ToArray());
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] rest-upgrade-offer owner={0} candidates={1}", arg, arg2));
					List<CardModel> selected = TakeDistinctInstances(list, null, targetCount, IsUpgradablePredicate);
					CardModel cardModel = ((selected.Count > 0) ? selected[0] : list[0]);
					List<string> selectedIds = new List<string>();
					List<string> selectedEntries = new List<string>();
					for (int si = 0; si < selected.Count; si++)
					{
						CardModel sc = selected[si];
						if (sc != null)
						{
							string scId = ((sc.Id != null) ? sc.Id.ToString() : "unknown");
							selectedIds.Add(scId);
							selectedEntries.Add((sc.Id != null && !string.IsNullOrEmpty(sc.Id.Entry)) ? sc.Id.Entry : scId);
						}
					}
					string arg3 = string.Join(",", selectedIds.ToArray());
					AutopilotFuse.MarkResolved("upgrade", fingerprint);
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] rest-upgrade-submit owner={0} card={1} count={2}/{3} source={4}", arg, arg3, selected.Count, requestedCount, text));
					try
					{
						List<string> upgCands = new List<string>();
						for (int ui = 0; ui < list.Count; ui++)
						{
							if (list[ui] != null && list[ui].Id != null) upgCands.Add(list[ui].Id.Entry);
						}
						string chosenEntry = ((selectedEntries.Count > 0) ? string.Join(",", selectedEntries.ToArray()) : arg3);
						string domArch = DeckSynergyEvaluator.GetDominantArchetype(player);
						IRunState rsUpg = FlowCoordinator.GetRunState();
						int flrUpg = rsUpg != null ? rsUpg.TotalFloor : 0;
						LearnedValueStore.RecordRunMacroDecision("upgrade", domArch + ":" + chosenEntry, flrUpg);
						MacroTraceRecorder.RecordDecision(arg, "rest_upgrade", upgCands, chosenEntry, text ?? "macro_rl", adUpgAttrExtra);
					}
					catch { }
					FlowCoordinator.LastChildCardChoiceCompleted = true;
					IsExecutingRestUpgrade = true;
					LastUpgradeTargetCard = cardModel;
					if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromMutableDeckCards(selected).ToNetData(); }, "FromDeckForUpgrade", arg3))
					{
						return true;
					}
					__result = Task.FromResult((IEnumerable<CardModel>)selected);
					return false;
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] rest-upgrade error: " + ex);
					if ((flag || flag2) && list.Count > 0)
					{
						int errTargetCount = Math.Min(list.Count, Math.Max(1, requestedCount));
						List<CardModel> errSelected = TakeDistinctInstances(list, null, errTargetCount, IsUpgradablePredicate);
						if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromMutableDeckCards(errSelected).ToNetData(); }, "FromDeckForUpgrade:err", "err"))
						{
							return true;
						}
						__result = Task.FromResult((IEnumerable<CardModel>)errSelected);
						return false;
					}
					if (flag || flag2)
					{
						if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromMutableDeckCards(new List<CardModel>()).ToNetData(); }, "FromDeckForUpgrade:errEmpty", "errEmpty"))
						{
							return true;
						}
						__result = Task.FromResult((IEnumerable<CardModel>)new List<CardModel>());
						return false;
					}
					return true;
				}
			}
		}

		public static class RestSitePatch
		{
			public static int LastHandledRestSiteFloor = -1;

			public static void Postfix(NRestSiteRoom __instance)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					if (FlowCoordinator.AutoRestSiteEnabled)
					{
						FlowCoordinator.ResolvePendingP2RestSiteOnSettle("NRestSiteRoom.UpdateRestSiteOptions");
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] RestSitePatch error: " + ex);
				}
			}
		}

		public static class RestSiteSynchronizerPatches
		{
			/// <summary>
			/// M2.13 D2: a throw inside a Harmony POSTFIX escapes into RestSiteRoom.EnterInternal,
			/// which skips FadeIn() and leaves the room unrendered (black screen). Everything is
			/// swallowed and reported through SafePrintErr (a unit-test reachable path; GD.PrintErr
			/// there has produced 0xC0000005 in the offline harness).
			/// </summary>
			public static void BeginRestSitePostfix()
			{
				try
				{
					if (!ObserverMode.IsObserverOnlyActive())
					{
						Callable.From(delegate
						{
							FlowCoordinator.ResolvePendingP2RestSiteOnSettle("BeginRestSite");
						}).CallDeferred();
					}
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] begin-rest-site-postfix-failed exception=" + ex);
				}
			}

			public static void RoomReadyPostfix()
			{
				try
				{
					if (!ObserverMode.IsObserverOnlyActive())
					{
						Callable.From(delegate
						{
							FlowCoordinator.ResolvePendingP2RestSiteOnSettle("NRestSiteRoom._Ready");
						}).CallDeferred();
					}
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] room-ready-postfix-failed exception=" + ex);
				}
			}
		}

		public static class EventRoomPatch
		{
			public static int LastHandledEventFloor = -1;

			public static void Postfix(NEventRoom __instance)
			{
				try
				{
					if (!FlowCoordinator.AutoEventEnabled)
					{
						return;
					}
					Player player = FlowCoordinator.GetPlayer2();
					if (player == null)
					{
						return;
					}
					ulong num = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
					if (num != player.NetId)
					{
						return;
					}
					IRunState runState = FlowCoordinator.GetRunState();
					int num2 = ((runState != null) ? runState.TotalFloor : 0);
					if (LastHandledEventFloor == num2)
					{
						return;
					}
					NEventRoom nEventRoom = ((__instance != null) ? __instance : NEventRoom.Instance);
					if (nEventRoom == null)
					{
						return;
					}
					List<NEventOptionButton> list = new List<NEventOptionButton>();
					FieldInfo fieldInfo = AccessTools.Field(typeof(NEventRoom), "_eventLayout");
					NEventLayout nEventLayout = ((fieldInfo != null) ? (fieldInfo.GetValue(nEventRoom) as NEventLayout) : null);
					if (nEventLayout != null && nEventLayout.OptionButtons != null)
					{
						foreach (NEventOptionButton optionButton in nEventLayout.OptionButtons)
						{
							if (optionButton != null && optionButton.IsEnabled && optionButton.Option != null && !optionButton.Option.IsLocked)
							{
								list.Add(optionButton);
							}
						}
					}
					if (list.Count == 0)
					{
						return;
					}
					LastHandledEventFloor = num2;
					ModEntry.SuppressControlSwitchUi = true;
					GD.Print("[AiTeammate][Flow] p2-choice-offer kind=event owner=P2");
					NEventOptionButton chosenButton;
					string pickId;
					string source;
					FlowCoordinator.EvaluateEventOption(player, list, out chosenButton, out pickId, out source);
					if (chosenButton != null)
					{
						MethodInfo methodInfo = AccessTools.Method(typeof(NEventOptionButton), "OnRelease");
						if (methodInfo != null)
						{
							methodInfo.Invoke(chosenButton, null);
						}
						else
						{
							FlowActions.Invoke(nEventRoom, "OptionButtonClicked", chosenButton);
						}
						GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=event pick={0} source={1}", pickId, source));
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] EventRoomPatch exception: " + ex);
				}
				finally
				{
					ModEntry.SuppressControlSwitchUi = false;
				}
			}
		}

		public static class NeowPatch
		{
			public static bool NeowHandled = false;

			public static void Postfix(AncientEventModel __instance)
			{
				try
				{
					if (!FlowCoordinator.AutoNeowEnabled || NeowHandled)
					{
						return;
					}
					Player player = FlowCoordinator.GetPlayer2();
					if (player != null)
					{
						ulong num = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
						if (num == player.NetId)
						{
							NeowHandled = true;
							GD.Print("[AiTeammate][Flow] p2-choice-offer kind=neow owner=P2");
							GD.Print("[AiTeammate][Flow] p2-choice-resolved kind=neow pick=0 source=fallback");
						}
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] NeowPatch exception: " + ex);
				}
			}
		}

		public static class PackChoicePatch
		{
			public static double ScorePack(IEnumerable<CardModel> pack)
			{
				double num = 0.0;
				Player fallbackOwner = FlowCoordinator.GetPlayer2();
				if (pack != null)
				{
					foreach (CardModel item in pack)
					{
						if (item != null)
						{
							Player owner = item.Owner ?? fallbackOwner;
							num += FlowCoordinator.GetDynamicCardValue(item, owner);
						}
					}
				}
				return num;
			}

			public static void LogResolved(int index, IList<double> scores)
			{
				GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=pack pick={0} reason=pack-score-sum scores={1}", index, string.Join(",", scores)));
			}

			public static bool TryPick(IList<IEnumerable<CardModel>> packs, ref int index, ref List<double> scores)
			{
				if (packs == null || packs.Count == 0 || packs.Count > 32)
				{
					return false;
				}
				scores = new List<double>();
				double num = double.MinValue;
				int num2 = -1;
				for (int i = 0; i < packs.Count; i++)
				{
					double num3 = ScorePack(packs[i]);
					scores.Add(num3);
					if (num3 > num)
					{
						num = num3;
						num2 = i;
					}
				}
				if (num2 < 0)
				{
					return false;
				}
				index = num2;
				LogResolved(index, scores);
				return true;
			}

			public static bool PrefixIndex(object[] __args, ref Task<int> __result)
			{
				try
				{
					Player player = FlowCoordinator.GetPlayer2();
					if (player == null)
					{
						return true;
					}
					List<IEnumerable<CardModel>> list = new List<IEnumerable<CardModel>>();
					object[] array = __args ?? new object[0];
					foreach (object obj in array)
					{
						IEnumerable enumerable = obj as IEnumerable;
						if (enumerable == null || obj is string)
						{
							continue;
						}
						List<CardModel> list2 = new List<CardModel>();
						foreach (object item in enumerable)
						{
							CardModel cardModel = item as CardModel;
							if (cardModel != null)
							{
								list2.Add(cardModel);
							}
						}
						if (list2.Count > 0)
						{
							list.Add(list2);
						}
					}
					int index = 0;
					List<double> scores = null;
					if (TryPick(list, ref index, ref scores))
					{
						__result = Task.FromResult(index);
						return false;
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] pack unknown-shape fail-open: " + ex);
				}
				return true;
			}
		}

		public static class ShopRoomPatch
		{
			public static void Postfix(ulong playerId)
			{
				try
				{
					FlowCoordinator.OnRefreshShopRoom(playerId);
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Shop] ShopRoomPatch exception: " + ex);
				}
			}
		}

		public static class ShopFlowPatches
		{
			public static void MerchantRoomReadyPostfix(NMerchantRoom __instance)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					FlowCoordinator.OnMerchantRoomEnteredOrSettled("NMerchantRoom._Ready");
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Shop] MerchantRoomReadyPostfix exception: " + ex);
				}
			}

			/// <summary>
			/// M2.12 Task 1: MerchantRoom.BeforeExit does:
			///   if (TestMode.IsOn) return;
			///   var sync = RunManager.Instance.MerchantSynchronizer;
			///   sync.BeforeLocalMerchantExited();
			///   await sync.WaitForAllPlayersLeaving();   // waits for EVERY lobby PlayerId
			/// AI bots never send ExitingMerchantRoomMessage, so their TaskCompletionSource never
			/// completes and ExitCurrentRoom hangs forever (black screen, no EnterRoom / FadeIn).
			/// This prefix converges residual shop choices and then completes the bots' TCS entries.
			/// It ALWAYS returns true: the vanilla await (and the pure-human wait) is never altered.
			/// </summary>
			public static bool MerchantRoomBeforeExitPrefix()
			{
				try
				{
					if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
					{
						return true;
					}
					FlowCoordinator.ForceStopResidualShopPendingChoices("MerchantRoom.BeforeExit");
					FlowCoordinator.MarkAllManagedBotsLeaving("MerchantRoom.BeforeExit");
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Shop] MerchantRoomBeforeExitPrefix exception: " + ex.Message);
				}
				return true;
			}

			public static void RefreshShopRoomForPlayerPostfix(ulong playerId)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					FlowCoordinator.OnRefreshShopRoom(playerId);
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Shop] RefreshShopRoomForPlayerPostfix exception: " + ex);
				}
			}

			public static bool DoLocalMerchantCardRemovalPrefix(OneOffSynchronizer __instance, int goldCost, bool cancelable, ref Task<bool> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				try
				{
					if (FlowCoordinator.IsExecutingP2AutoRemoval)
					{
						Player player = FlowCoordinator.CurrentAutoRemovalPlayer ?? FlowCoordinator.GetPlayer2();
						if (player != null)
						{
							MethodInfo methodInfo = AccessTools.Method(typeof(OneOffSynchronizer), "DoMerchantCardRemoval", new Type[3]
							{
								typeof(Player),
								typeof(int),
								typeof(bool)
							});
							if (methodInfo != null)
							{
								__result = methodInfo.Invoke(__instance, new object[3] { player, goldCost, cancelable }) as Task<bool>;
								return false;
							}
						}
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Shop] DoLocalMerchantCardRemovalPrefix exception: " + ex);
				}
				return true;
			}

			public static bool OnCardRemovalUsedPrefix()
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				try
				{
					if (FlowCoordinator.IsExecutingP2AutoRemoval)
					{
						return false;
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Shop] OnCardRemovalUsedPrefix exception: " + ex);
				}
				return true;
			}
		}

		/// <summary>
		/// M2.13 D1/D2/D5: Harmony prefixes for the rest-site / event room exits.
		/// Every entry point returns `true` unconditionally: the vanilla awaits, the vanilla
		/// completion order and `__result` are never altered - only the bot TCS entries and the
		/// pending event tasks are converged beforehand.
		/// </summary>
		public static class RoomExitBarrierPatches
		{
			public static bool RestSiteRoomExitPrefix(IRunState runState)
			{
				try
				{
					FlowCoordinator.EnsureAllManagedBotsRestSiteCompletedOnExit("RestSiteRoom.Exit");
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Rest] RestSiteRoomExitPrefix exception=" + ex);
				}
				return true;
			}

			public static bool EventRoomExitPrefix(IRunState runState)
			{
				try
				{
					FlowCoordinator.EnsureAllManagedBotsEventChoicesResolvedOnExit("EventRoom.Exit");
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Event] EventRoomExitPrefix exception=" + ex);
				}
				return true;
			}

			/// <summary>
			/// M2.13 D5. Loopback-only: a hybrid room must NEVER skip the vanilla wait unilaterally
			/// (that would desync against a client without this mod). Singleplayer / observer /
			/// non-loopback and every "nothing pending" path return true with zero intrusion.
			/// </summary>
			public static bool AwaitPendingOptionTasksPrefix(EventSynchronizer __instance, ref Task __result)
			{
				try
				{
					if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
					{
						return true;
					}
					if (!LocalDuoHost.IsLocalDuoHostActive)
					{
						return true;
					}
					if (HybridRoomRoster.HasHybridRealMultiplayerBots())
					{
						return true;
					}
					if (__instance == null)
					{
						return true;
					}
					IList pending = FlowCoordinator.ReadPendingEventOptionTasks(__instance);
					if (pending == null || pending.Count == 0)
					{
						return true;
					}
					if (FlowCoordinator.CountIncompleteTasks(pending) == 0)
					{
						return true;
					}
					__result = FlowCoordinator.AwaitPendingEventTasksWithFuseAsync(
						__instance, pending, FlowCoordinator.EventExitFuseMilliseconds);
					return false;
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Event] AwaitPendingOptionTasksPrefix exception=" + ex);
					return true;
				}
			}
		}

		public static class DeckUpgradePatch
		{
			public static void Postfix(NDeckUpgradeSelectScreen __instance)
			{
				try
				{
					Player player = FlowCoordinator.GetPlayer2();
					if (player == null)
					{
						return;
					}
					ulong num = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
					if (num != player.NetId)
					{
						return;
					}
					CardModel cardModel = null;
					double num2 = double.MinValue;
					string upgSource = "macro_rl";
					string upgAttrExtra = null;
					RunState runState = ((RunManager.Instance != null) ? RunManager.Instance.DebugOnlyGetState() : null);
					if (AlphaDefectMacroEngine.IsActiveForPlayer(player) && player.Deck != null && player.Deck.Cards != null)
					{
						try
						{
							List<CardModel> adUpgList = new List<CardModel>();
							foreach (CardModel card in player.Deck.Cards)
							{
								if (card != null && card.IsUpgradable && !card.IsUpgraded) adUpgList.Add(card);
							}
							if (adUpgList.Count > 0)
							{
								MacroDecisionResult adUpg = AlphaDefectMacroEngine.EvaluateSmithUpgrade(player, runState, adUpgList);
								if (adUpg.Success && adUpg.ChosenIndex >= 0 && adUpg.ChosenIndex < adUpgList.Count)
								{
									cardModel = adUpgList[adUpg.ChosenIndex];
									num2 = adUpg.ChosenLogit;
									upgSource = "alphadefect_onnx";
									upgAttrExtra = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adUpg, player);
								}
							}
						}
						catch (Exception exAdUpg2)
						{
							string msg = "[AiTeammate][AlphaDefect] DeckUpgradePatch evaluate fallback: " + exAdUpg2.GetType().Name + ": " + exAdUpg2.Message;
							HeadlessClimbRuntime.Log(msg);
							BattleTraceRecorder.SafePrintErr(msg);
						}
					}
					if (cardModel == null && player.Deck != null && player.Deck.Cards != null)
					{
						foreach (CardModel card in player.Deck.Cards)
						{
							if (card != null && card.IsUpgradable)
							{
								double num3 = DeckSynergyEvaluator.ScoreCardUpgrade(card, player, runState);
								if (cardModel == null || num3 > num2)
								{
									num2 = num3;
									cardModel = card;
								}
							}
						}
					}
					if (cardModel == null)
					{
						return;
					}
					FlowActions.Invoke(__instance, "OnCardClicked", cardModel);
					FieldInfo fieldInfo = AccessTools.Field(typeof(NDeckUpgradeSelectScreen), "_singlePreviewConfirmButton");
					object obj = ((fieldInfo != null) ? fieldInfo.GetValue(__instance) : null);
					if (obj != null)
					{
						FlowActions.Invoke(__instance, "ConfirmSelection", obj);
					}
					string text = ((cardModel.Id != null) ? cardModel.Id.Entry : "unknown");
					GD.Print(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][Flow] p2-choice-resolved kind=upgrade pick={0} score={1:F1} ds_delta={2:F2} source={3}", cardModel.Id, num2, MacroDeepSets5_198.LastUpgradeDelta, upgSource));
					try
					{
						List<string> list = new List<string>();
						if (player.Deck != null && player.Deck.Cards != null)
						{
							foreach (CardModel card2 in player.Deck.Cards)
							{
								if (card2 != null && card2.IsUpgradable && card2.Id != null)
								{
									list.Add(card2.Id.Entry);
								}
							}
						}
						string dominantArchetype = DeckSynergyEvaluator.GetDominantArchetype(player);
						int floor = ((runState != null) ? runState.TotalFloor : 0);
						LearnedValueStore.RecordRunMacroDecision("upgrade", dominantArchetype + ":" + text, floor);
						MacroTraceRecorder.RecordDecision("P2", "rest_upgrade", list, text, upgSource, upgAttrExtra);
					}
					catch
					{
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] DeckUpgradePatch exception: " + ex);
				}
			}
		}

		public static class CardSelectFromDeckForRemovalPatch
		{
			public static bool Prefix(Player player, object prefs, object filter, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				DateTime utcNow = DateTime.UtcNow;
				try
				{
					if (player == null)
					{
						return true;
					}
					if (!LocalSquadManager5_209.IsAiBot(player))
					{
						ChoiceSuppressionPatches.LastP1ChoicePassThroughTime = DateTime.UtcNow;
						return true;
					}
					int num = ResolveRequestedSelectCount(prefs, 1);
					string fingerprint = "removal:p" + player.NetId + ":" + ((player.Deck != null && player.Deck.Cards != null) ? player.Deck.Cards.Count : 0) + ":n=" + num;
					if (!IsRemovalContextInProgress(player, prefs))
					{
						BattleTraceRecorder.SafePrint("[AiTeammate][Flow] removal-context-not-in-progress: fail-open to manual selection");
						return true;
					}
					if (!AutopilotFuse.TryBeginOffer("removal", fingerprint))
					{
						BattleTraceRecorder.SafePrint("[AiTeammate][Flow] removal circuit-open: fail-open to manual selection");
						return true;
					}
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-offer kind=removal owner=P{0}", player.NetId));
					List<CardModel> list = new List<CardModel>();
					List<CardModel> list2 = new List<CardModel>();
					List<CardModel> list3 = new List<CardModel>();
					CardModel cardModel = null;
					double num2 = double.MaxValue;
					if (player.Deck != null && player.Deck.Cards != null)
					{
						Dictionary<string, int> dictionary = new Dictionary<string, int>();
						foreach (CardModel card in player.Deck.Cards)
						{
							if (card == null)
							{
								continue;
							}
							string cardId = card.Id.ToString();
							foreach (string cardTag in FlowCoordinator.GetCardTags(cardId))
							{
								if (dictionary.ContainsKey(cardTag))
								{
									dictionary[cardTag]++;
								}
								else
								{
									dictionary[cardTag] = 1;
								}
							}
						}
						Func<CardModel, bool> filterFunc = filter as Func<CardModel, bool>;
						foreach (CardModel card2 in player.Deck.Cards)
						{
							if (card2 != null && FlowCoordinator.IsCardRemovable(card2) && (filterFunc == null || filterFunc(card2)))
							{
								list3.Add(card2);
							}
						}
						foreach (CardModel card3 in player.Deck.Cards)
						{
							if (card3 == null || !FlowCoordinator.IsCardRemovable(card3))
							{
								continue;
							}
							if (filter != null)
							{
								Func<CardModel, bool> func = filter as Func<CardModel, bool>;
								if (func != null && !func(card3))
								{
									continue;
								}
							}
							string cardId = card3.Id.ToString();
							bool flag = false;
							string arg = null;
							string[] array = new string[3] { "vulnerable-source", "card-draw-engine", "block-scaling" };
							foreach (string text in array)
							{
								if (FlowCoordinator.HasCardTag(cardId, text))
								{
									int value = 0;
									dictionary.TryGetValue(text, out value);
									if (value <= 1)
									{
										flag = true;
										arg = text;
										break;
									}
								}
							}
							if (flag)
							{
								BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] removal-guard-blocked: card={0} tag={1} sole-source in deck, preserving", cardId, arg));
								continue;
							}
						}
						List<CardModel> list4 = ((list2.Count > 0) ? list2 : list3);
						foreach (CardModel item2 in list4)
						{
							if (item2 == null)
							{
								continue;
							}
							double cardRemovalPriorityScore = FlowCoordinator.GetCardRemovalPriorityScore(item2, list4);
							bool flag2 = cardRemovalPriorityScore < num2;
							if (cardRemovalPriorityScore == num2 && cardModel != null)
							{
								bool flag3 = item2.Enchantment != null;
								bool flag4 = cardModel.Enchantment != null;
								if (flag3 != flag4)
								{
									flag2 = !flag3;
								}
								else
								{
									bool isUpgraded = item2.IsUpgraded;
									bool isUpgraded2 = cardModel.IsUpgraded;
									flag2 = ((isUpgraded == isUpgraded2) ? (string.Compare((item2.Id != null) ? item2.Id.ToString() : "", (cardModel.Id != null) ? cardModel.Id.ToString() : "", StringComparison.Ordinal) < 0) : (!isUpgraded));
								}
							}
							if (flag2)
							{
								num2 = cardRemovalPriorityScore;
								cardModel = item2;
							}
						}
						if (cardModel == null && list3.Count > 0)
						{
							cardModel = list3[0];
						}
					}
					double totalSeconds = (DateTime.UtcNow - utcNow).TotalSeconds;
					if (totalSeconds > 3.0 || cardModel == null)
					{
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] removal sub-choice timed out or unresolvable ({0:F2}s), resolving without manual handover", totalSeconds));
						// M2.12 T2.2: this prefix only ever runs for a managed AI bot. Handing the
						// selection back to the manual UI means NOBODY can click it (local loopback rooms
						// have no human at the bot's keyboard), so the shop coroutine and the room exit
						// both hang. Force-submit a safe pick (or an explicit cancel) instead.
						CardModel forcedCard = cardModel;
						if (forcedCard == null && list3.Count > 0)
						{
							forcedCard = list3[0];
						}
						if (forcedCard == null && list2.Count > 0)
						{
							forcedCard = list2[0];
						}
						List<CardModel> forcedList = new List<CardModel>();
						if (forcedCard != null)
						{
							forcedList.Add(forcedCard);
						}
						FlowCoordinator.LastChildCardChoiceCompleted = forcedList.Count > 0;
						AutopilotFuse.MarkResolved("removal", fingerprint);
						string forcedSummary = (forcedCard != null && forcedCard.Id != null) ? forcedCard.Id.ToString() : "cancel";
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] removal-bot-forced-submit owner=P{0} pick={1} count={2} timeout={3:F2}s reason=no-manual-handover",
							(player != null) ? player.NetId : 0UL, forcedSummary, forcedList.Count, totalSeconds));
						if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromMutableDeckCards(forcedList).ToNetData(); }, "FromDeckForRemoval", forcedSummary))
						{
							return true;
						}
						IEnumerable<CardModel> forcedResult = forcedList;
						__result = Task.FromResult(forcedResult);
						return false;
					}
					List<CardModel> ranked = new List<CardModel>((list2.Count > 0) ? list2 : list3);
					SortRemovalCandidatesAscending(ranked);
					List<string> list5 = new List<string>();
					for (int j = 0; j < ranked.Count && j < 3; j++)
					{
						CardModel cardModel2 = ranked[j];
						if (cardModel2 != null)
						{
							string text2 = ((cardModel2.Id != null) ? cardModel2.Id.ToString() : "?");
							bool flag5 = cardModel2.Enchantment != null;
							bool isUpgraded3 = cardModel2.IsUpgraded;
							double cardRemovalPriorityScore2 = FlowCoordinator.GetCardRemovalPriorityScore(cardModel2, ranked);
							list5.Add(string.Format("{0}[ench={1},upg={2}]={3:F1}", text2, flag5, isUpgraded3, cardRemovalPriorityScore2));
						}
					}
					BattleTraceRecorder.SafePrint("[AiTeammate][Flow] removal-candidates-ranked top3: " + string.Join(" | ", list5.ToArray()));
					if (FlowCoordinator.IsExecutingP2AutoRemoval && !string.IsNullOrEmpty(FlowCoordinator.LastShopRemovalTargetCardId))
					{
						for (int k = 0; k < ranked.Count; k++)
						{
							if (ranked[k] != null && ranked[k].Id.ToString() == FlowCoordinator.LastShopRemovalTargetCardId)
							{
								CardModel item = ranked[k];
								ranked.RemoveAt(k);
								ranked.Insert(0, item);
								break;
							}
						}
					}
					string p2RemSource = "macro_rl";
					string p2RemAttr = null;
					RunState runStateRem = FlowCoordinator.GetRunState() as RunState;
					if (ranked != null && ranked.Count > 0 && AlphaDefectSessionManager.IsShopCanaryEnabled() && AlphaDefectMacroEngine.IsActiveForPlayer(player))
					{
						try
						{
							MacroDecisionResult adP2Rem = AlphaDefectMacroEngine.EvaluateDeckCardSelect(
								player, runStateRem, ranked, 2 /* TO_REMOVE */, 1, 1, false, null);
							if (adP2Rem.Success && adP2Rem.ChosenIndex >= 0 && adP2Rem.ChosenIndex < ranked.Count && ranked[adP2Rem.ChosenIndex] != null)
							{
								CardModel adChosenRem = ranked[adP2Rem.ChosenIndex];
								ranked.RemoveAt(adP2Rem.ChosenIndex);
								ranked.Insert(0, adChosenRem);
								p2RemSource = "alphadefect_onnx";
								p2RemAttr = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adP2Rem, player);
							}
						}
						catch (Exception exAdP2Rem)
						{
							HeadlessClimbRuntime.Log("[AiTeammate][AlphaDefect] p2-removal evaluate fallback: " + exAdP2Rem.GetType().Name + ": " + exAdP2Rem.Message);
						}
					}
					for (int k = 0; k < ranked.Count; k++)
					{
						if (list.Count >= num)
						{
							break;
						}
						if (ranked[k] != null && !list.Contains(ranked[k]))
						{
							list.Add(ranked[k]);
						}
					}
					if (list.Count < num && list3.Count > list.Count)
					{
						SortRemovalCandidatesAscending(list3);
						list = TakeDistinctInstances(list, list3, Math.Min(num, list3.Count), null);
					}
					if (list.Count > 0 && list[0] != null)
					{
						try
						{
							string dominantArchetype = DeckSynergyEvaluator.GetDominantArchetype(player);
							string text3 = ((list[0].Id != null) ? list[0].Id.Entry : "unknown");
							RunState runState = runStateRem;
							int floor = ((runState != null) ? runState.TotalFloor : 0);
							string remDedupKey = floor + "|P" + (player != null ? player.NetId : 2UL) + "|" + fingerprint;
							if (FlowCoordinator.RecordedRemovalFingerprints.Add(remDedupKey))
							{
								List<string> list6 = new List<string>();
								for (int j = 0; j < ranked.Count; j++)
								{
									if (ranked[j] != null && ranked[j].Id != null)
									{
										list6.Add(ranked[j].Id.Entry);
									}
								}
								LearnedValueStore.RecordRunMacroDecision("card_removal", dominantArchetype + ":" + text3, floor);
								MacroTraceRecorder.RecordDecision("P" + (player != null ? player.NetId : 2UL), "card_removal", list6, text3, p2RemSource, p2RemAttr);
							}
						}
						catch
						{
						}
					}
					if (list.Count == 0)
					{
						if (!FlowCoordinator.IsExecutingP2AutoRemoval || list3.Count <= 0)
						{
							FlowCoordinator.TripSubPageAndHandover(player, "removal", fingerprint, "removal-no-candidates");
							return true;
						}
						list.Add(list3[0]);
					}
					string text4 = string.Join(",", list.ConvertAll((CardModel c) => c.Id.ToString()).ToArray());
					if (FlowCoordinator.IsExecutingP2AutoRemoval)
					{
						FlowCoordinator.LastShopRemovalTargetCardId = text4;
					}
					AutopilotFuse.MarkResolved("removal", fingerprint);
					string remLogSrc = SpireNetBrainAdapter.IsEnabled ? "spirenet:card_select" : (!string.IsNullOrEmpty(p2RemSource) ? p2RemSource : "card_scores");
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=removal pick={0} count={1}/{2} reason=card-score-lowest source={3}", text4, list.Count, num, remLogSrc));
					List<string> list7 = new List<string>();
					for (int l = 0; l < ranked.Count && l < 3; l++)
					{
						CardModel cardModel3 = ranked[l];
						if (cardModel3 != null)
						{
							string text5 = ((cardModel3.Id != null) ? cardModel3.Id.Entry : "?");
							list7.Add(string.Format("{0}[ench={1},upg={2}]={3:F1}", text5, cardModel3.Enchantment != null, cardModel3.IsUpgraded, FlowCoordinator.GetCardRemovalPriorityScore(cardModel3, ranked)));
						}
					}
					string arg2 = ((list.Count > 0 && list[0] != null && list[0].Id != null) ? list[0].Id.Entry : "none");
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] removal picked card={0} candidates(top3)={1}", arg2, string.Join(" | ", list7.ToArray())));
					FlowCoordinator.LastChildCardChoiceCompleted = true;
					if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromMutableDeckCards(list).ToNetData(); }, "FromDeckForRemoval", text4))
					{
						return true;
					}
					IEnumerable<CardModel> result = list;
					__result = Task.FromResult(result);
					return false;
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] CardSelectFromDeckForRemovalPatch exception: " + ex);
					return true;
				}
			}
		}

		public static class CardSelectFromHandBotPatch
		{
			public static bool Prefix(MethodBase __originalMethod, object[] __args, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				try
				{
					if (__originalMethod == null || __args == null)
					{
						return true;
					}
					Player player = null;
					Func<CardModel, bool> func = null;
					object prefsObj = null;
					for (int i = 0; i < __args.Length; i++)
					{
						if (__args[i] is Player)
						{
							player = (Player)__args[i];
						}
						Func<CardModel, bool> func2 = __args[i] as Func<CardModel, bool>;
						if (func2 != null)
						{
							func = func2;
						}
						if (__args[i] != null && __args[i].GetType().Name.IndexOf("CardSelectorPrefs", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							prefsObj = __args[i];
						}
					}
					if (player == null || !TurnCoordinator.IsManagedBotNetId(player.NetId))
					{
						return true;
					}
					CardPile pile = PileType.Hand.GetPile(player);
					if (pile == null || pile.Cards == null)
					{
						return true;
					}
					List<CardModel> list = new List<CardModel>();
					for (int i = 0; i < pile.Cards.Count; i++)
					{
						CardModel cardModel = pile.Cards[i];
						if (cardModel != null && (func == null || func(cardModel)))
						{
							list.Add(cardModel);
						}
					}
					if (list.Count == 0)
					{
						if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromMutableCombatCards(new List<CardModel>()).ToNetData(); }, "FromHand:empty", "empty"))
						{
							return true;
						}
						__result = Task.FromResult((IEnumerable<CardModel>)Array.Empty<CardModel>());
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] bot-fromhand-choice-resolved owner=P{0} card=empty candidates=0", player.NetId));
						return false;
					}
					int minSelect;
					int maxSelect;
					ResolveSelectBounds(prefsObj, 1, out minSelect, out maxSelect);
					if (minSelect > list.Count) minSelect = list.Count;
					if (maxSelect > list.Count) maxSelect = list.Count;
					if (maxSelect < minSelect) maxSelect = minSelect;

					string text = System.Environment.StackTrace ?? "";
					bool isDiscardHand = text.IndexOf("FromHandForDiscard", StringComparison.OrdinalIgnoreCase) >= 0;
					bool isUpgradeHand = text.IndexOf("FromHandForUpgrade", StringComparison.OrdinalIgnoreCase) >= 0;
					List<CardModel> list2 = null;
					bool snHandUsed = false;
					if (SpireNetBrainAdapter.IsEnabled && list.Count > 0)
					{
						RunState rsHand = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
						SpireHost.Driver.CardSelectKind hKind = isDiscardHand ? SpireHost.Driver.CardSelectKind.HandDiscard
							: (isUpgradeHand ? SpireHost.Driver.CardSelectKind.HandUpgrade : SpireHost.Driver.CardSelectKind.Hand);
						List<CardModel> snHandPicked;
						if (SpireNetBrainAdapter.TryDecideCardSelectMulti(rsHand, player, hKind, list, minSelect, maxSelect, true, out snHandPicked)
							&& snHandPicked != null)
						{
							list2 = snHandPicked;
							snHandUsed = true;
						}
					}
					if (!snHandUsed)
					{
						int targetCount = Math.Min(Math.Max(minSelect, 1), list.Count);
						if (minSelect == 0 && maxSelect == 0) targetCount = 0;
						list2 = new List<CardModel>(targetCount);
						if (targetCount > 0)
						{
							object runState = FlowCoordinator.GetRunState();
							var scored = new List<KeyValuePair<int, double>>(list.Count);
							for (int i = 0; i < list.Count; i++)
							{
								double sVal = 0.0;
								try { sVal = DeckSynergyEvaluator.ScoreCardDraft(list[i], player, runState as RunState); }
								catch { sVal = 0.0; }
								scored.Add(new KeyValuePair<int, double>(i, sVal));
							}
							if (isDiscardHand)
							{
								scored.Sort((a, b) => a.Value.CompareTo(b.Value));
							}
							else
							{
								scored.Sort((a, b) => b.Value.CompareTo(a.Value));
							}
							for (int k = 0; k < targetCount && k < scored.Count; k++)
							{
								list2.Add(list[scored[k].Key]);
							}
						}
					}
					string pickedHandCard = (list2.Count > 0 && list2[0] != null && list2[0].Id != null)
						? (list2.Count == 1 ? list2[0].Id.Entry : string.Join(",", list2.ConvertAll(c => c != null && c.Id != null ? c.Id.Entry : "unknown").ToArray()))
						: "empty";
					if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromMutableCombatCards(list2).ToNetData(); }, "FromHand", pickedHandCard))
					{
						return true;
					}
					__result = Task.FromResult((IEnumerable<CardModel>)list2);
					GD.Print(string.Format("[AiTeammate][Coord] bot-fromhand-choice-resolved owner=P{0} card={1} picked={2} range={3}..{4} candidates={5}", player.NetId, pickedHandCard, list2.Count, minSelect, maxSelect, list.Count));
					return false;
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate] CardSelectFromHandBotPatch error: " + ex.Message);
					return true;
				}
			}
		}

		public static class CardSelectCmdProbePatch
		{
			public static string ResolveProbePlayerRole(ulong targetNetId, ulong player1NetId, ulong player2NetId, Player player)
			{
				if (targetNetId == 0UL)
				{
					return "unknown";
				}
				if (player1NetId != 0UL && targetNetId == player1NetId)
				{
					return "P1";
				}
				if ((player2NetId != 0UL && targetNetId == player2NetId) || (player != null && TurnCoordinator.IsPlayer2(player)))
				{
					return "P2";
				}
				int hybridSlot = HybridRoomRoster.GetBotSlotNumber(targetNetId);
				if (hybridSlot > 0)
				{
					return "P" + (1 + hybridSlot);
				}
				if (LocalSquadManager5_209.IsAiBotNetId(targetNetId) || (player != null && LocalSquadManager5_209.IsAiBot(player)))
				{
					return "P" + targetNetId;
				}
				return "unknown";
			}

			public static void Prefix(MethodBase __originalMethod, object[] __args)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					if (__originalMethod == null)
					{
						return;
					}
					string name = __originalMethod.Name;
					string text = __originalMethod.ToString();
					Player player = null;
					object obj = null;
					object obj2 = null;
					List<CardModel> list = new List<CardModel>();
					ParameterInfo[] parameters = __originalMethod.GetParameters();
					for (int i = 0; i < parameters.Length; i++)
					{
						if (__args == null)
						{
							break;
						}
						if (i >= __args.Length)
						{
							break;
						}
						object obj3 = __args[i];
						string name2 = parameters[i].Name;
						if (obj3 is Player)
						{
							player = (Player)obj3;
						}
						else if (name2 == "context" || (obj3 != null && name2.IndexOf("context", StringComparison.OrdinalIgnoreCase) >= 0))
						{
							obj = obj3;
						}
						else if (name2 == "prefs" || (obj3 != null && name2.IndexOf("prefs", StringComparison.OrdinalIgnoreCase) >= 0))
						{
							obj2 = obj3;
						}
						if (obj3 is IEnumerable<CardModel> && !(obj3 is CardPile))
						{
							foreach (CardModel item in (IEnumerable<CardModel>)obj3)
							{
								if (item != null)
								{
									list.Add(item);
								}
							}
						}
						else if (obj3 is List<CardCreationResult>)
						{
							foreach (CardCreationResult item2 in (List<CardCreationResult>)obj3)
							{
								if (item2 != null && item2.Card != null)
								{
									list.Add(item2.Card);
								}
							}
						}
						else
						{
							if (!(obj3 is IReadOnlyList<IReadOnlyList<CardModel>>))
							{
								continue;
							}
							IReadOnlyList<IReadOnlyList<CardModel>> readOnlyList = (IReadOnlyList<IReadOnlyList<CardModel>>)obj3;
							for (int j = 0; j < readOnlyList.Count; j++)
							{
								if (readOnlyList[j] == null)
								{
									continue;
								}
								for (int k = 0; k < readOnlyList[j].Count; k++)
								{
									if (readOnlyList[j][k] != null)
									{
										list.Add(readOnlyList[j][k]);
									}
								}
							}
						}
					}
					if (string.Equals(name, "FromHand", StringComparison.Ordinal) && player != null)
					{
						Func<CardModel, bool> func = null;
						for (int l = 0; l < __args.Length; l++)
						{
							Func<CardModel, bool> func2 = __args[l] as Func<CardModel, bool>;
							if (func2 != null)
							{
								func = func2;
								break;
							}
						}
						try
						{
							CardPile pile = PileType.Hand.GetPile(player);
							if (pile != null && pile.Cards != null)
							{
								for (int m = 0; m < pile.Cards.Count; m++)
								{
									CardModel cardModel = pile.Cards[m];
									if (cardModel != null && (func == null || func(cardModel)))
									{
										list.Add(cardModel);
									}
								}
							}
						}
						catch
						{
						}
					}
					ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
					ulong player2NetId = TurnCoordinator.GetPlayer2NetId();
					ulong num = ((player != null) ? player.NetId : (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0));
					string text2 = ResolveProbePlayerRole(num, player1NetId, player2NetId, player);
					if (text2 == "P2" && player != null && list.Count > 0)
					{
						try
						{
							LocalDuoHost.RegisterP2CardSelectCandidates(player, list, name);
						}
						catch
						{
						}
					}
					List<string> list2 = new List<string>();
					for (int i = 0; i < list.Count; i++)
					{
						CardModel current = list[i];
						if (current != null)
						{
							list2.Add((current.Id != null) ? current.Id.ToString() : "unknown");
						}
					}
					string text3 = string.Join(",", list2.ToArray());
					string text4 = ((obj != null) ? obj.GetType().FullName : "null");
					string text5 = ((obj2 != null) ? obj2.GetType().FullName : "null");
					bool flag = TurnCoordinator.IsInEventRoom();
					MethodInfo methodInfo = __originalMethod as MethodInfo;
					string text6 = ((methodInfo != null && methodInfo.ReturnType != null) ? methodInfo.ReturnType.FullName : "void");
					string stackTrace = System.Environment.StackTrace;
					string[] array = stackTrace.Split(new char[2] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
					List<string> list3 = new List<string>();
					for (int i = 0; i < array.Length; i++)
					{
						if (list3.Count >= 5)
						{
							break;
						}
						string text7 = array[i].Trim();
						if (text7.IndexOf("CardSelectCmdProbePatch", StringComparison.OrdinalIgnoreCase) < 0 && text7.IndexOf("get_StackTrace", StringComparison.OrdinalIgnoreCase) < 0)
						{
							list3.Add(text7);
						}
					}
					string text8 = string.Join(" -> ", list3.ToArray());
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Probe] card-select-probe method={0} sig=\"{1}\" playerNetId={2} role={3} candidates={4} cards=[{5}] contextType={6} prefsType={7} inEvent={8} enteredPrefix=True returnType={9} stack=\"{10}\"", name, text, num, text2, list.Count, text3, text4, text5, flag, text6, text8));
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Probe] CardSelectCmdProbePatch exception: " + ex);
				}
			}
		}

		public static class CardSelectFromSimpleGridPatch
		{
			public static bool Prefix(object context, IEnumerable<CardModel> cardsIn, Player player, object prefs, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				try
				{
					if (player == null)
					{
						return true;
					}
					if (!LocalSquadManager5_209.IsAiBot(player))
					{
						return true;
					}
					List<CardModel> list = ((cardsIn != null) ? new List<CardModel>(cardsIn) : new List<CardModel>());
					if (list.Count == 0)
					{
						return true;
					}
					foreach (CardModel item in list)
					{
						if (item != null && item.Owner == null)
						{
							item.Owner = player;
						}
					}
					string arg = "unknown";
					if (context != null)
					{
						PropertyInfo propertyInfo = AccessTools.Property(context.GetType(), "ChoiceId") ?? AccessTools.Property(context.GetType(), "Id");
						if (propertyInfo != null)
						{
							object value = propertyInfo.GetValue(context, null);
							if (value != null)
							{
								arg = value.ToString();
							}
						}
					}
					string arg2 = FlowCoordinator.CurrentEventId ?? "event";
					int currentEventPage = FlowCoordinator.CurrentEventPage;
					List<string> list2 = new List<string>();
					for (int i = 0; i < list.Count; i++)
					{
						if (list[i] != null)
						{
							list2.Add(list[i].Id.ToString());
						}
					}
					string arg3 = string.Join(",", list2.ToArray());
					int minSelect;
					int maxSelect;
					ResolveSelectBounds(prefs, 1, out minSelect, out maxSelect);
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Event] event-card-grid-offer owner=P{0} event={1} page={2} cards={3} range={4}..{5}", player.NetId, arg2, currentEventPage, arg3, minSelect, maxSelect));
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-offer kind=grid owner=P{0} options={1} range={2}..{3}", player.NetId, list.Count, minSelect, maxSelect));
					List<CardModel> selected = null;
					string gridSource = "card_scores";
					string gridReason = "card-score-highest";
					if (SpireNetBrainAdapter.IsEnabled)
					{
						RunState rsGrid = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
						if (SpireNetBrainAdapter.TryDecideCardSelectMulti(rsGrid, player, SpireHost.Driver.CardSelectKind.SimpleGrid, list, minSelect, maxSelect, TurnCoordinator.IsInCombat(), out selected) && selected != null)
						{
							gridSource = "spirenet:card_select";
							gridReason = "spirenet";
						}
					}
					if (selected == null)
					{
						List<CardModel> sorted = SortCardsByDynamicValueDesc(list, player, DateTime.UtcNow, 0.0);
						selected = SelectCardsForOptionalGrid(sorted, player, minSelect, maxSelect, 3);
					}
					List<string> pickedIds = new List<string>();
					for (int si = 0; si < selected.Count; si++)
					{
						if (selected[si] != null && selected[si].Id != null)
						{
							pickedIds.Add(selected[si].Id.ToString());
						}
					}
					string text = ((pickedIds.Count > 0) ? string.Join(",", pickedIds.ToArray()) : "none");
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Event] event-card-grid-submit owner=P{0} choiceId={1} pick={2} count={3}/{4}..{5}", player.NetId, arg, text, selected.Count, minSelect, maxSelect));
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Event] event-card-grid-backend-confirmed owner=P{0} choiceId={1}", player.NetId, arg));
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=grid pick={0} count={1}/{2}..{3} reason={4} source={5}", text, selected.Count, minSelect, maxSelect, gridReason, gridSource));
					FlowCoordinator.LastChildCardChoiceCompleted = true;
					if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromIndexes(HybridCardSelectBridge.ResolveSelectedIndexes(list, selected)).ToNetData(); }, "FromSimpleGrid", text))
					{
						return true;
					}
					__result = Task.FromResult((IEnumerable<CardModel>)selected);
					return false;
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] CardSelectFromSimpleGridPatch exception: " + ex);
					return true;
				}
			}
		}

		public static class CardSelectFromSimpleGridForRewardsPatch
		{
			public static bool Prefix(object context, List<CardCreationResult> cards, Player player, object prefs, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				try
				{
					if (player == null)
					{
						return true;
					}
					if (!LocalSquadManager5_209.IsAiBot(player))
					{
						return true;
					}
					List<CardModel> list = new List<CardModel>();
					List<CardCreationResult> validOptions = new List<CardCreationResult>();
					if (cards != null)
					{
						for (int i = 0; i < cards.Count; i++)
						{
							if (cards[i] != null && cards[i].Card != null)
							{
								CardModel card = cards[i].Card;
								if (card.Owner == null)
								{
									card.Owner = player;
								}
								list.Add(card);
								validOptions.Add(cards[i]);
							}
						}
					}
					if (list.Count == 0)
					{
						return true;
					}
					string text = "unknown";
					if (context != null)
					{
						PropertyInfo propertyInfo = AccessTools.Property(context.GetType(), "ChoiceId") ?? AccessTools.Property(context.GetType(), "Id");
						if (propertyInfo != null)
						{
							object value = propertyInfo.GetValue(context, null);
							if (value != null)
							{
								text = value.ToString();
							}
						}
						if (text == "unknown")
						{
							FieldInfo fieldInfo = AccessTools.Field(context.GetType(), "ChoiceId") ?? AccessTools.Field(context.GetType(), "choiceId");
							if (fieldInfo != null)
							{
								object value = fieldInfo.GetValue(context);
								if (value != null)
								{
									text = value.ToString();
								}
							}
						}
					}
					string arg = FlowCoordinator.CurrentEventId ?? "event";
					int currentEventPage = FlowCoordinator.CurrentEventPage;
					List<string> list2 = new List<string>();
					for (int i = 0; i < list.Count; i++)
					{
						if (list[i] != null)
						{
							list2.Add(list[i].Id.ToString());
						}
					}
					string arg2 = string.Join(",", list2.ToArray());
					int minSelect;
					int maxSelect;
					ResolveSelectBounds(prefs, 1, out minSelect, out maxSelect);
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Event] event-card-grid-offer owner=P{0} event={1} page={2} cards={3} range={4}..{5}", player.NetId, arg, currentEventPage, arg2, minSelect, maxSelect));
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-offer kind=grid-rewards owner=P{0} options={1} range={2}..{3}", player.NetId, list.Count, minSelect, maxSelect));
					List<CardModel> selected = null;
					string decisionSource = "card_scores";
					string decisionReason = "card-score-highest";
					bool allowSkip = minSelect < maxSelect;
					if (AlphaDefectMacroEngine.IsActiveForPlayer(player) && list.Count <= 31)
					{
						try
						{
							MacroDecisionResult adRes = AlphaDefectMacroEngine.EvaluateCardRewardOptions(
								player, FlowCoordinator.GetRunState() as RunState, validOptions, allowSkip);
							if (adRes.Success && adRes.AllLogits != null && adRes.AllLogits.Length >= list.Count)
							{
								List<int> chosenIndices = SelectGridRewardIndicesFromAlphaDefectLogits(
									adRes.AllLogits, list.Count, minSelect, maxSelect, allowSkip, 3);
								selected = new List<CardModel>(chosenIndices.Count);
								List<string> traceCands = new List<string>(list.Count + 1);
								List<string> chosenEntries = new List<string>(chosenIndices.Count);
								List<string> chosenDetail = new List<string>(chosenIndices.Count);
								for (int ci = 0; ci < list.Count; ci++)
								{
									if (list[ci] != null && list[ci].Id != null)
									{
										traceCands.Add(list[ci].Id.Entry);
									}
								}
								if (allowSkip)
								{
									traceCands.Add("SKIP");
								}
								for (int si = 0; si < chosenIndices.Count; si++)
								{
									int idx = chosenIndices[si];
									if (idx >= 0 && idx < list.Count && list[idx] != null)
									{
										selected.Add(list[idx]);
										string entry = (list[idx].Id != null && !string.IsNullOrEmpty(list[idx].Id.Entry))
											? list[idx].Id.Entry
											: list[idx].ToString();
										chosenEntries.Add(entry);
										chosenDetail.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1:F3}", entry, adRes.AllLogits[idx]));
									}
								}
								bool isSpireNetGrid = adRes.ChosenLabel != null && adRes.ChosenLabel.StartsWith("spirenet:", StringComparison.Ordinal);
								decisionSource = isSpireNetGrid ? "spirenet:grid_rewards" : "alphadefect_onnx";
								decisionReason = (selected.Count == 0) ? (isSpireNetGrid ? "spirenet-skip" : "alphadefect-skip") : (isSpireNetGrid ? "spirenet-grid-rewards" : "alphadefect-grid-rewards");
								string skipLogitStr = (allowSkip && adRes.AllLogits.Length > list.Count)
									? string.Format(CultureInfo.InvariantCulture, "{0:F4}", adRes.AllLogits[list.Count])
									: "na";
								string pickedDetailStr = (chosenDetail.Count > 0) ? string.Join(",", chosenDetail.ToArray()) : "SKIP";
								BattleTraceRecorder.SafePrint(string.Format(
									CultureInfo.InvariantCulture,
									"[AiTeammate][AlphaDefect] grid-rewards owner=P{0} options={1} range={2}..{3} skipLogit={4} val={5:F4} oov={6} pick=[{7}]",
									player.NetId, list.Count, minSelect, maxSelect, skipLogitStr, adRes.StateValue, adRes.FrameOovCount, pickedDetailStr));
								try
								{
									string traceChosen = (chosenEntries.Count > 0) ? string.Join(",", chosenEntries.ToArray()) : "SKIP";
									string adAttrExtra = AlphaDefectMacroEngine.BuildAttributionFieldsJson(adRes, player);
									MacroTraceRecorder.RecordDecision("P" + player.NetId, "card_reward_grid", traceCands, traceChosen, "alphadefect_onnx", adAttrExtra);
								}
								catch
								{
								}
							}
						}
						catch (Exception exAdGrid)
						{
							string msg = "[AiTeammate][AlphaDefect] grid-rewards evaluate fallback: " + exAdGrid.GetType().Name + ": " + exAdGrid.Message;
							HeadlessClimbRuntime.Log(msg);
							BattleTraceRecorder.SafePrintErr(msg);
							selected = null;
						}
					}
					if (selected == null)
					{
						List<CardModel> sorted = SortCardsByDynamicValueDesc(list, player, DateTime.UtcNow, 0.0);
						selected = SelectCardsForOptionalGrid(sorted, player, minSelect, maxSelect, 3);
					}
					List<string> pickedIds = new List<string>();
					for (int si = 0; si < selected.Count; si++)
					{
						if (selected[si] != null && selected[si].Id != null)
						{
							pickedIds.Add(selected[si].Id.ToString());
						}
					}
					string text2 = ((pickedIds.Count > 0) ? string.Join(",", pickedIds.ToArray()) : "none");
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Event] event-card-grid-submit owner=P{0} choiceId={1} pick={2} count={3}/{4}..{5}", player.NetId, text, text2, selected.Count, minSelect, maxSelect));
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Event] event-card-grid-backend-confirmed owner=P{0} choiceId={1}", player.NetId, text));
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=grid-rewards pick={0} count={1}/{2}..{3} reason={4} source={5}", text2, selected.Count, minSelect, maxSelect, decisionReason, decisionSource));
					FlowCoordinator.LastChildCardChoiceCompleted = true;
					if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromIndexes(HybridCardSelectBridge.ResolveSelectedIndexes(list, selected)).ToNetData(); }, "FromSimpleGridForRewards", text2))
					{
						return true;
					}
					__result = Task.FromResult((IEnumerable<CardModel>)selected);
					return false;
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Event] CardSelectFromSimpleGridForRewardsPatch exception: " + ex);
					return true;
				}
			}
		}

		public static class CardSelectFromChooseABundleScreenPatch
		{
			private static readonly HashSet<string> HandledScrollboxKeys = new HashSet<string>();

			public static bool Prefix(Player player, IReadOnlyList<IReadOnlyList<CardModel>> bundles, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				try
				{
					if (player == null)
					{
						return true;
					}
					if (!LocalSquadManager5_209.IsAiBot(player))
					{
						return true;
					}
					if (bundles == null || bundles.Count == 0)
					{
						GD.Print("[AiTeammate][Neow] neow-scrollbox-fallback reason=empty-bundles");
						return true;
					}
					int count = bundles.Count;
					List<int> list = new List<int>();
					List<double> list2 = new List<double>();
					List<string> list3 = new List<string>();
					int num = 0;
					double num2 = double.MinValue;
					for (int i = 0; i < count; i++)
					{
						IReadOnlyList<CardModel> readOnlyList = bundles[i];
						list.Add((readOnlyList != null) ? readOnlyList.Count : 0);
						double num3 = 0.0;
						List<string> list4 = new List<string>();
						if (readOnlyList != null)
						{
							foreach (CardModel item in readOnlyList)
							{
								if (item != null)
								{
									if (item.Owner == null)
									{
										item.Owner = player;
									}
									num3 += FlowCoordinator.GetDynamicCardValue(item, player);
									list4.Add(item.Id.ToString());
								}
							}
						}
						list3.Add(string.Join(",", list4.ToArray()));
						list2.Add(num3);
						if (num3 > num2)
						{
							num2 = num3;
							num = i;
						}
					}
					string arg = FlowCoordinator.CurrentRunGeneration();
					string arg2 = string.Join(";", list3.ToArray());
					string text = string.Format("{0}|{1}|headless|{2}", arg, player.NetId, arg2);
					if (HandledScrollboxKeys.Contains(text))
					{
						GD.Print("[AiTeammate][Neow] neow-scrollbox-duplicate-suppressed key=" + text);
						if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromIndex(num).ToNetData(); }, "FromChooseABundleScreen:dup", "bundle:" + num))
						{
							return true;
						}
						__result = Task.FromResult((IEnumerable<CardModel>)(bundles[num] ?? new List<CardModel>()));
						return false;
					}
					HandledScrollboxKeys.Add(text);
					List<string> list5 = new List<string>();
					for (int i = 0; i < list.Count; i++)
					{
						list5.Add(list[i].ToString());
					}
					string text2 = string.Join(",", list5.ToArray());
					List<string> list6 = new List<string>();
					for (int i = 0; i < list2.Count; i++)
					{
						list6.Add(list2[i].ToString("F1"));
					}
					string text3 = string.Join(",", list6.ToArray());
					GD.Print(string.Format("[AiTeammate][Neow] neow-scrollbox-offer owner=P{0} pack-count={1} sizes={2} scores={3}", player.NetId, count, text2, text3));
					GD.Print(string.Format("[AiTeammate][Neow] neow-scrollbox-submit owner=P{0} pick={1}", player.NetId, num));
					if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromIndex(num).ToNetData(); }, "FromChooseABundleScreen", "bundle:" + num))
					{
						return true;
					}
					PlayerChoiceSynchronizer playerChoiceSynchronizer = null;
					if (RunManager.Instance != null)
					{
						playerChoiceSynchronizer = RunManager.Instance.PlayerChoiceSynchronizer;
					}
					if (playerChoiceSynchronizer != null)
					{
						uint choiceId = playerChoiceSynchronizer.ReserveChoiceId(player);
						PlayerChoiceResult result = PlayerChoiceResult.FromIndex(num);
						playerChoiceSynchronizer.SyncLocalChoice(player, choiceId, result);
					}
					try
					{
						MethodInfo method = typeof(CardSelectCmd).GetMethod("LogChoice", BindingFlags.Static | BindingFlags.NonPublic);
						if (method != null)
						{
							method.Invoke(null, new object[2]
							{
								player,
								bundles[num]
							});
						}
					}
					catch (Exception ex)
					{
						GD.Print("[AiTeammate][Neow] LogChoice reflection failed: " + ex.Message);
					}
					GD.Print(string.Format("[AiTeammate][Neow] neow-scrollbox-backend-confirmed owner=P{0}", player.NetId));
					GD.Print(string.Format("[AiTeammate][Neow] neow-scrollbox-resolved owner=P{0}", player.NetId));
					__result = Task.FromResult((IEnumerable<CardModel>)(bundles[num] ?? new List<CardModel>()));
					return false;
				}
				catch (Exception ex2)
				{
					GD.PrintErr("[AiTeammate][Neow] neow-scrollbox-fallback reason=" + ex2.Message);
					return true;
				}
			}
		}

		public static class CardSelectFromChooseACardScreenPatch
		{
			public static bool IsCrossPlayerTriggeredByP1(object context, Player choicePlayer)
			{
				if (choicePlayer == null || !LocalSquadManager5_209.IsAiBot(choicePlayer))
				{
					return false;
				}
				ulong p1NetId = TurnCoordinator.GetPlayer1NetId();
				if (TurnCoordinator.IsP1ActionExecuting)
				{
					return true;
				}
				if (p1NetId != 0UL && TurnCoordinator.CurrentExecutingActionOwnerNetId == p1NetId)
				{
					return true;
				}
				if (context != null && p1NetId != 0UL)
				{
					MegaCrit.Sts2.Core.GameActions.Multiplayer.GameActionPlayerChoiceContext gac = context as MegaCrit.Sts2.Core.GameActions.Multiplayer.GameActionPlayerChoiceContext;
					if (gac != null && gac.Action != null && gac.Action.OwnerId == p1NetId)
					{
						return true;
					}
					MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext pcc = context as MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext;
					if (pcc != null && pcc.OwnerId.HasValue && pcc.OwnerId.Value == p1NetId)
					{
						return true;
					}
				}
				return false;
			}

			public static bool Prefix(object context, IEnumerable<CardModel> cards, Player player, bool canSkip, ref Task<CardModel> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				DateTime utcNow = DateTime.UtcNow;
				try
				{
					if (player == null)
					{
						return true;
					}
					if (!LocalSquadManager5_209.IsAiBot(player))
					{
						ChoiceSuppressionPatches.LastP1ChoicePassThroughTime = DateTime.UtcNow;
						return true;
					}
					List<CardModel> list = ((cards != null) ? new List<CardModel>(cards) : new List<CardModel>());
					if (list.Count == 0)
					{
						return true;
					}
					for (int i = 0; i < list.Count; i++)
					{
						if (list[i] != null && list[i].Owner == null)
						{
							list[i].Owner = player;
						}
					}
					bool flag = TurnCoordinator.IsInEventRoom() || !TurnCoordinator.IsInCombat();
					bool triggeredByP1 = IsCrossPlayerTriggeredByP1(context, player);
					CardModel cardModel = null;
					double num = double.MinValue;
					string choiceSource = "card_scores";
					string choiceReason = "card-score-highest";
					if (SpireNetBrainAdapter.IsEnabled && list.Count > 0)
					{
						RunState rsCh = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
						int seatCh = SpireNetBrainAdapter.SeatOf(rsCh, player);
						SpireHost.Driver.LegalAction snCh;
						List<SpireHost.Driver.LegalAction> snChRanked;
						if (SpireNetBrainAdapter.TryDecideCardSelect(rsCh, seatCh, player, SpireHost.Driver.CardSelectKind.ChooseACard, list, 1, 1, null, !flag, out snCh, out snChRanked)
							&& snCh.Verb == SpireHost.Driver.Verb.SelectCard
							&& snCh.Source.Index >= 0 && snCh.Source.Index < list.Count && list[snCh.Source.Index] != null)
						{
							cardModel = list[snCh.Source.Index];
							choiceSource = "spirenet:card_select";
							choiceReason = "spirenet";
						}
					}
					bool hasKdCurseOption = false;
					if (cardModel == null && !flag)
					{
						for (int ki = 0; ki < list.Count; ki++)
						{
							CardModel kc = list[ki];
							if (kc != null && kc.Id != null && Act2BossTactics5_200.IsKnowledgeDemonCurseToken(SilentCardClassifier.NormalizeCardIdToken(kc.Id.Entry)))
							{
								hasKdCurseOption = true;
								break;
							}
						}
					}
					CombatState liveCsChoice = null;
					if (!flag)
					{
						try
						{
							CombatManager cmChoice = CombatManager.Instance;
							liveCsChoice = (cmChoice != null) ? cmChoice.DebugOnlyGetState() : null;
						}
						catch (Exception exCsChoice)
						{
							BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] choose-card CombatState read failed: " + exCsChoice.Message);
						}
					}
					int remEnergyChoice = 0;
					try
					{
						if (player.PlayerCombatState != null) remEnergyChoice = player.PlayerCombatState.Energy;
					}
					catch (Exception exEnChoice)
					{
						BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] choose-card Energy read failed: " + exEnChoice.Message);
					}
					if (cardModel == null)
					{
					foreach (CardModel item in list)
					{
						if (item != null)
						{
							double num2;
							if (!flag && hasKdCurseOption)
							{
								double kdScore = Act2BossTactics5_200.ScoreKnowledgeDemonCurseChoice(liveCsChoice, player, item);
								num2 = (Math.Abs(kdScore) > 1e-6) ? kdScore : LearnedValueStore.ScoreKnowledgeCurseChoice(player, item);
								choiceSource = "knowledge_demon_curse";
								choiceReason = "knowledge-demon-curse";
							}
							else if (!flag && liveCsChoice != null)
							{
								num2 = LearnedValueStore.ScoreInCombatCardChoice(liveCsChoice, player, item, "add_to_hand", remEnergyChoice);
								choiceSource = "in_combat_choice";
								choiceReason = "in-combat-score-highest";
							}
							else
							{
								num2 = DeckSynergyEvaluator.ScoreCardDraft(item, player, FlowCoordinator.GetRunState() as RunState);
							}
							if (num2 > num)
							{
								num = num2;
								cardModel = item;
							}
						}
					}
					}
					if (cardModel == null && list.Count > 0)
					{
						cardModel = list[0];
					}
					if (cardModel != null && cardModel.Owner == null)
					{
						cardModel.Owner = player;
					}
					string text = ((cardModel != null) ? cardModel.Id.ToString() : "none");
					if (flag)
					{
						string arg = FlowCoordinator.CurrentEventId ?? "event";
						int currentEventPage = FlowCoordinator.CurrentEventPage;
						List<string> list2 = new List<string>();
						for (int i = 0; i < list.Count; i++)
						{
							if (list[i] != null)
							{
								list2.Add(list[i].Id.ToString());
							}
						}
						string arg2 = string.Join(",", list2.ToArray());
						string arg3 = "unknown";
						if (context != null)
						{
							PropertyInfo propertyInfo = AccessTools.Property(context.GetType(), "ChoiceId") ?? AccessTools.Property(context.GetType(), "Id");
							if (propertyInfo != null)
							{
								object value = propertyInfo.GetValue(context, null);
								if (value != null)
								{
									arg3 = value.ToString();
								}
							}
						}
						GD.Print(string.Format("[AiTeammate][Event] event-card-grid-offer owner=P{0} event={1} page={2} cards={3}", player.NetId, arg, currentEventPage, arg2));
						GD.Print(string.Format("[AiTeammate][Flow] p2-choice-offer kind=grid owner=P{0} options={1}", player.NetId, list.Count));
						GD.Print(string.Format("[AiTeammate][Event] event-card-grid-submit owner=P{0} choiceId={1} pick={2}", player.NetId, arg3, text));
						GD.Print(string.Format("[AiTeammate][Event] event-card-grid-backend-confirmed owner=P{0} choiceId={1}", player.NetId, arg3));
						GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=grid pick={0} reason={1} source={2}", text, choiceReason, choiceSource));
						FlowCoordinator.LastChildCardChoiceCompleted = true;
						if (HybridCardSelectBridge.TryPassThrough(player, delegate() { int idx = list.IndexOf(cardModel); return PlayerChoiceResult.FromIndex(idx >= 0 ? idx : 0).ToNetData(); }, "FromChooseACardScreen:event", text))
						{
							return true;
						}
						__result = Task.FromResult(cardModel);
						return false;
					}
					string fingerprint = "choose-card:p" + player.NetId + ":" + list.Count + ":" + list[0].Id;
					bool allowFastRepeat = triggeredByP1 || TurnCoordinator.IsInCombat();
					if (!AutopilotFuse.TryBeginOffer("choose-card", fingerprint, allowFastRepeat))
					{
						if (TurnCoordinator.IsInCombat())
						{
							CardModel cardModel2 = list[0];
							if (cardModel2 != null && cardModel2.Owner == null)
							{
								cardModel2.Owner = player;
							}
							GD.Print("[AiTeammate][Flow] choose-card circuit-open in combat: auto-resolving fallback card=" + ((cardModel2 != null) ? cardModel2.Id.ToString() : "null"));
							if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromIndex(0).ToNetData(); }, "FromChooseACardScreen:fuse", "0"))
							{
								return true;
							}
							__result = Task.FromResult(cardModel2);
							return false;
						}
						GD.Print("[AiTeammate][Flow] choose-card circuit-open: fail-open to manual selection");
						return true;
					}
					GD.Print(string.Format("[AiTeammate][Flow] p2-choice-offer kind=choose-card owner=P{0} options={1} crossP1={2}", player.NetId, list.Count, triggeredByP1));
					double totalSeconds = (DateTime.UtcNow - utcNow).TotalSeconds;
					if (totalSeconds > 3.0 || cardModel == null)
					{
						if (TurnCoordinator.IsInCombat())
						{
							CardModel cardModel2 = cardModel ?? ((list.Count > 0) ? list[0] : null);
							if (cardModel2 != null && cardModel2.Owner == null)
							{
								cardModel2.Owner = player;
							}
							GD.Print(string.Format("[AiTeammate][Flow] choose-card sub-choice timed out ({0:F2}s) in combat: auto-resolving fallback card={1}", totalSeconds, (cardModel2 != null) ? cardModel2.Id.ToString() : "null"));
							AutopilotFuse.MarkResolved("choose-card", fingerprint);
							if (HybridCardSelectBridge.TryPassThrough(player, delegate() { int idx = list.IndexOf(cardModel2); return PlayerChoiceResult.FromIndex(idx >= 0 ? idx : 0).ToNetData(); }, "FromChooseACardScreen:timeout", "timeout"))
							{
								return true;
							}
							__result = Task.FromResult(cardModel2);
							return false;
						}
						GD.Print(string.Format("[AiTeammate][Flow] choose-card sub-choice timed out ({0:F2}s), tripping to manual", totalSeconds));
						FlowCoordinator.TripSubPageAndHandover(player, "choose-card", fingerprint, "choose-card-timeout");
						return true;
					}
					AutopilotFuse.MarkResolved("choose-card", fingerprint);
					if (!triggeredByP1)
					{
						TurnCoordinator.ActivePotionResolvedCard = text;
						GD.Print(string.Format("[AiTeammate][Coord] p2-potion-choice-resolved owner=P{0} card={1}", player.NetId, text));
					}
					else
					{
						GD.Print(string.Format("[AiTeammate][Coord] cross-player-potion-choice-resolved target=P{0} card={1} (ActivePotionResolvedCard untouched)", player.NetId, text));
					}
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=choose-card pick={0} reason={1} source={2}", text, choiceReason, choiceSource));
					if (HybridCardSelectBridge.TryPassThrough(player, delegate() { int idx = list.IndexOf(cardModel); return PlayerChoiceResult.FromIndex(idx >= 0 ? idx : 0).ToNetData(); }, "FromChooseACardScreen", text))
					{
						return true;
					}
					__result = Task.FromResult(cardModel);
					return false;
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrintErr("[AiTeammate][Flow] CardSelectFromChooseACardScreenPatch exception: " + ex);
					if (TurnCoordinator.IsInCombat() && LocalSquadManager5_209.IsAiBot(player) && cards != null)
					{
						foreach (CardModel card in cards)
						{
							if (card != null)
							{
								if (card.Owner == null)
								{
									card.Owner = player;
								}
								if (HybridCardSelectBridge.TryPassThrough(player, delegate() { return PlayerChoiceResult.FromIndex(0).ToNetData(); }, "FromChooseACardScreen:ex", "0"))
								{
									return true;
								}
								__result = Task.FromResult(card);
								return false;
							}
						}
					}
					return true;
				}
			}
		}

		public static class CardSelectFromDeckForEnchantmentPatch
		{
			private static readonly HashSet<string> ProbedEnchantFingerprints = new HashSet<string>();

			public static string MapEnchantmentToCoreKey(object enchantment)
			{
				if (enchantment == null)
				{
					return null;
				}
				string text = enchantment.GetType().Name.ToUpperInvariant();
				if (text.Contains("ADROIT"))
				{
					return "ADROIT";
				}
				if (text.Contains("NIMBLE"))
				{
					return "NIMBLE";
				}
				if (text.Contains("GOOPY"))
				{
					return "GOOPY";
				}
				if (text.Contains("SHARP"))
				{
					return "SHARP";
				}
				if (text.Contains("VIGOROUS"))
				{
					return "VIGOROUS";
				}
				if (text.Contains("SWIFT"))
				{
					return "SWIFT";
				}
				if (text.Contains("SOWN"))
				{
					return "SOWN";
				}
				if (text.Contains("CORRUPTED"))
				{
					return "CORRUPTED";
				}
				if (text.Contains("INSTINCT"))
				{
					return "INSTINCT";
				}
				if (text.Contains("SLITHER"))
				{
					return "SLITHER";
				}
				if (text.Contains("IMBUED"))
				{
					return "IMBUED";
				}
				if (text.Contains("STEADY"))
				{
					return "STEADY";
				}
				if (text.Contains("SPIRAL"))
				{
					return "SPIRAL";
				}
				if (text.Contains("CLONE"))
				{
					return "CLONE";
				}
				if (text.Contains("PERFECTFIT") || text.Contains("PERFECT_FIT"))
				{
					return "PERFECT_FIT";
				}
				if (text.Contains("SOULSPOWER") || text.Contains("SOULS_POWER"))
				{
					return "SOULS_POWER";
				}
				if (text.Contains("GLAM"))
				{
					return "GLAM";
				}
				if (text.Contains("INKY"))
				{
					return "INKY";
				}
				if (text.Contains("MOMENTUM"))
				{
					return "MOMENTUM";
				}
				if (text.Contains("ROYALLYAPPROVED") || text.Contains("ROYALLY_APPROVED"))
				{
					return "ROYALLY_APPROVED";
				}
				if (text.Contains("SLUMBERING") || text.Contains("SLUMBERINGESSENCE"))
				{
					return "SLUMBERING_ESSENCE";
				}
				if (text.Contains("TEZCATARAS") || text.Contains("TEZCATARASEMBER"))
				{
					return "TEZCATARAS_EMBER";
				}
				if (text.Contains("DEPRECATED"))
				{
					return "DEPRECATED";
				}
				return null;
			}

			/// <summary>
			/// #5.240 Task 1: Pure cost/draw/exhaust/mechanics awareness adjustment for Enchantment targets.
			/// </summary>
			public static double ScoreEnchantmentAdjustmentForSpecs(
				string enchantKey,
				int energyCost,
				bool hasCostGe2,
				bool isAttack,
				bool gainsBlock,
				bool isPower,
				bool exhausts,
				int hitCount)
			{
				if (string.IsNullOrEmpty(enchantKey)) return 0.0;
				string k = enchantKey.ToUpperInvariant();
				if (k == "SLITHER")
				{
					if (energyCost >= 3) return 60.0;
					if (energyCost == 2) return 25.0;
					return hasCostGe2 ? -80.0 : 0.0;
				}
				if (k == "SLUMBERING_ESSENCE" || k == "INSTINCT")
				{
					if (energyCost >= 3) return 45.0;
					if (energyCost == 2) return 24.0;
					if (energyCost <= 0) return -70.0;
					return hasCostGe2 ? -25.0 : 0.0;
				}
				if (k == "IMBUED")
				{
					if (energyCost >= 3) return 50.0;
					if (energyCost == 2) return 28.0;
					if (isPower) return 24.0;
					if (energyCost <= 0) return -45.0;
					return 0.0;
				}
				if (k == "TEZCATARAS_EMBER" || k == "GLAM" || k == "ROYALLY_APPROVED")
				{
					// Exhaust / one-shot / replay: avoid crippling repeatable core 0-cost cantrips unless needed
					if (k == "TEZCATARAS_EMBER" && energyCost >= 2) return 30.0;
					if (exhausts && (k == "GLAM" || k == "ROYALLY_APPROVED")) return -35.0;
					return 0.0;
				}
				if (k == "SWIFT" || k == "SOWN")
				{
					// Draw/energy on play: favors cheap cycling plays over heavy 3+ cost bricks.
					if (energyCost <= 1) return 18.0;
					if (energyCost >= 3) return -25.0;
					return 0.0;
				}
				if (k == "MOMENTUM")
				{
					if (!isAttack) return -80.0;
					if (exhausts) return -50.0;
					return energyCost <= 1 ? 22.0 : 0.0;
				}
				if (k == "SHARP" || k == "VIGOROUS" || k == "CORRUPTED" || k == "SPIRAL")
				{
					if (!isAttack) return -80.0;
					return hitCount >= 2 ? Math.Min(40.0, hitCount * 16.0) : 10.0;
				}
				if (k == "ADROIT" || k == "NIMBLE" || k == "GOOPY")
				{
					return gainsBlock ? 25.0 : -45.0;
				}
				return 0.0;
			}

			public static int GetCardEffectiveEnergyCost(CardModel card)
			{
				if (card == null) return 0;
				try
				{
					if (card.EnergyCost != null)
					{
						return card.EnergyCost.GetWithModifiers(MegaCrit.Sts2.Core.Entities.Cards.CostModifiers.All);
					}
				}
				catch { }
				try
				{
					if (card.EnergyCost != null) return card.EnergyCost.Canonical;
				}
				catch { }
				return 1;
			}

			public static double ScoreEnchantmentCandidateAdjustment(CardModel card, string enchantKey, bool hasCostGe2)
			{
				if (card == null) return 0.0;
				int cost = GetCardEffectiveEnergyCost(card);
				bool isAttack = card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Attack;
				bool isPower = card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power;
				bool gainsBlock = false;
				try { gainsBlock = card.GainsBlock; } catch { }
				bool exhausts = false;
				try { exhausts = card.Keywords != null && card.Keywords.Contains(MegaCrit.Sts2.Core.Entities.Cards.CardKeyword.Exhaust); } catch { }
				int hitCount = 1;
				try
				{
					if (card.DynamicVars != null && card.DynamicVars.ContainsKey("HitCount"))
					{
						hitCount = Math.Max(1, (int)card.DynamicVars["HitCount"].BaseValue);
					}
				}
				catch { }
				return ScoreEnchantmentAdjustmentForSpecs(enchantKey, cost, hasCostGe2, isAttack, gainsBlock, isPower, exhausts, hitCount);
			}

			public static bool IsThirdPartyEnchantment(object enchantment)
			{
				if (enchantment == null)
				{
					return false;
				}
				try
				{
					return enchantment.GetType().Assembly != typeof(MegaCrit.Sts2.Core.Models.EnchantmentModel).Assembly;
				}
				catch
				{
					return true;
				}
			}

			public static bool CanEnchantTargetStrict(object enchantment, CardModel card)
			{
				if (card == null || enchantment == null)
				{
					return false;
				}
				try
				{
					if (card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Curse
						|| card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Status
						|| card.Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Quest)
					{
						return false;
					}
				}
				catch
				{
					return false;
				}
				MegaCrit.Sts2.Core.Models.EnchantmentModel em = enchantment as MegaCrit.Sts2.Core.Models.EnchantmentModel;
				if (em != null)
				{
					try
					{
						return em.CanEnchant(card);
					}
					catch
					{
						return false;
					}
				}
				try
				{
					MethodInfo mCan = AccessTools.Method(enchantment.GetType(), "CanEnchant", new Type[1] { typeof(CardModel) });
					if (mCan == null)
					{
						return false;
					}
					object res = mCan.Invoke(enchantment, new object[1] { card });
					return (res is bool) && (bool)res;
				}
				catch
				{
					return false;
				}
			}

			private static bool SettleZeroLegalEnchantmentTargets(Player player2, string enchantTypeName, string fuseKey, ref Task<IEnumerable<CardModel>> __result)
			{
				AutopilotFuse.MarkResolved("enchant", fuseKey);
				FlowCoordinator.LastChildCardChoiceCompleted = true;
				if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(player2))
				{
					GD.Print(string.Format("[AiTeammate][Flow] enchant zero-legal-targets owner=P{0} type={1} hybrid=true -> passthrough-native-empty",
						(player2 != null) ? player2.NetId : 0UL, enchantTypeName ?? "unknown"));
					return true;
				}
				GD.Print(string.Format("[AiTeammate][Flow] enchant zero-legal-targets owner=P{0} type={1} hybrid=false -> return-empty",
					(player2 != null) ? player2.NetId : 0UL, enchantTypeName ?? "unknown"));
				__result = Task.FromResult((IEnumerable<CardModel>)new List<CardModel>());
				return false;
			}

			private static bool SolveEnchantment(Player player, IReadOnlyList<CardModel> cards, object enchantment, int amount, object additionalFilter, object prefs, ref Task<IEnumerable<CardModel>> __result)
			{
				DateTime utcNow = DateTime.UtcNow;
				try
				{
					if (player == null && cards != null && cards.Count > 0 && cards[0] != null)
					{
						player = cards[0].Owner;
					}
					if (player == null)
					{
						return true;
					}
					if (!LocalSquadManager5_209.IsAiBot(player))
					{
						ChoiceSuppressionPatches.LastP1ChoicePassThroughTime = DateTime.UtcNow;
						return true;
					}
					Player player2 = player;
					string text = ((enchantment != null) ? enchantment.GetType().Name : "unknown");
					string arg = ((enchantment != null) ? enchantment.GetType().FullName : "unknown");
					int num = ((player.Deck != null && player.Deck.Cards != null) ? player.Deck.Cards.Count : ((cards != null) ? cards.Count : 0));
					string text2 = "enchant:p" + player.NetId + ":" + text + ":" + num;
					if (!AutopilotFuse.TryBeginOffer("enchant", text2))
					{
						GD.Print("[AiTeammate][Flow] enchant circuit-open: fail-open to manual selection");
						return true;
					}
					if (ProbedEnchantFingerprints.Add(text2))
					{
						GD.Print(string.Format("[AiTeammate][Flow] enchant-core-probe type={0} full={1} amount={2}", text, arg, amount));
					}
					GD.Print(string.Format("[AiTeammate][Flow] p2-choice-offer kind=enchant owner=P{0}", player.NetId));
					IEnumerable<CardModel> enumerable = cards;
					if (enumerable == null && player2.Deck != null && player2.Deck.Cards != null)
					{
						enumerable = player2.Deck.Cards;
					}
					bool isThirdPartyEnchant = IsThirdPartyEnchantment(enchantment);
					List<CardModel> list = new List<CardModel>();
					List<CardModel> list2 = new List<CardModel>();
					List<CardModel> list3 = new List<CardModel>();
					if (enumerable != null)
					{
						Func<CardModel, bool> func = additionalFilter as Func<CardModel, bool>;
						foreach (CardModel item in enumerable)
						{
							if (item == null)
							{
								continue;
							}
							if (!InCombatHandSelectPatch.IsCardOwnedByPlayer(player2, item))
							{
								continue;
							}
							if (!CanEnchantTargetStrict(enchantment, item))
							{
								continue;
							}
							bool filterOk = true;
							if (func != null)
							{
								try
								{
									filterOk = func(item);
								}
								catch
								{
									filterOk = false;
								}
							}
							if (!filterOk)
							{
								continue;
							}
							list.Add(item);
							if (item.Type.ToString().IndexOf("attack", StringComparison.OrdinalIgnoreCase) >= 0)
							{
								list2.Add(item);
							}
							else
							{
								list3.Add(item);
							}
						}
					}
					if (isThirdPartyEnchant && enchantment != null)
					{
						string modAsmName = "unknown";
						try
						{
							modAsmName = enchantment.GetType().Assembly.GetName().Name ?? "unknown";
						}
						catch
						{
						}
						GD.Print(string.Format("[AiTeammate][ModCompat] third-party-enchant asm={0} type={1} legalCount={2}", modAsmName, arg, list.Count));
					}
					if (list.Count == 0)
					{
						return SettleZeroLegalEnchantmentTargets(player2, text, text2, ref __result);
					}
					int num2 = 1;
					try
					{
						if (prefs != null)
						{
							PropertyInfo propertyInfo = AccessTools.Property(prefs.GetType(), "MaxSelect");
							if (propertyInfo != null)
							{
								num2 = Math.Max(1, Convert.ToInt32(propertyInfo.GetValue(prefs, null)));
							}
						}
					}
					catch
					{
					}
					string text3 = isThirdPartyEnchant ? null : MapEnchantmentToCoreKey(enchantment);
					bool hasCostGe2 = false;
					for (int ci = 0; ci < list.Count; ci++)
					{
						if (GetCardEffectiveEnergyCost(list[ci]) >= 2)
						{
							hasCostGe2 = true;
							break;
						}
					}
					bool flag = false;
					string text4 = null;
					List<CardModel> list4 = new List<CardModel>();
					List<string> list5 = new List<string>();
					List<string> list6 = new List<string>();
					if (isThirdPartyEnchant)
					{
						text4 = "third-party-enchant type=" + text;
					}
					else if (string.IsNullOrEmpty(text3))
					{
						text4 = "unknown-enchant-type type=" + text;
					}
					else if (list.Count == 0)
					{
						text4 = "zero-candidates";
					}
					else if ((DateTime.UtcNow - utcNow).TotalSeconds >= 2.0)
					{
						text4 = "timeout";
					}
					else
					{
						try
						{
							Assembly assembly = FlowCoordinator.FindLiveSpireStrategistAssembly();
							if (assembly == null)
							{
								text4 = "no-assembly";
							}
							else
							{
								Type type = assembly.GetType("SpireStrategist.Mod.SnapshotReader");
								Type type2 = assembly.GetType("SpireStrategist.Core.StrategicValue");
								if (type == null || type2 == null)
								{
									text4 = "types-missing";
								}
								else
								{
									MethodInfo methodInfo = null;
									MethodInfo methodInfo2 = null;
									MethodInfo[] methods = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
									foreach (MethodInfo methodInfo3 in methods)
									{
										if (methodInfo3.Name == "Read" && methodInfo3.GetParameters().Length == 2)
										{
											methodInfo = methodInfo3;
										}
										else if (methodInfo3.Name == "ReadCard" && methodInfo3.GetParameters().Length == 1)
										{
											methodInfo2 = methodInfo3;
										}
									}
									if (methodInfo == null || methodInfo2 == null)
									{
										text4 = "read-methods-missing";
									}
									else
									{
										IRunState runState = FlowCoordinator.GetRunState();
										object obj2 = ((runState != null) ? methodInfo.Invoke(null, new object[2] { runState, player2 }) : null);
										if (obj2 == null)
										{
											text4 = "no-snapshot";
										}
										else
										{
											FieldInfo fieldInfo = AccessTools.Field(obj2.GetType(), "<PlayerCount>k__BackingField");
											if (fieldInfo != null)
											{
												fieldInfo.SetValue(obj2, 1);
											}
											ConstructorInfo constructorInfo = type2.GetConstructor(new Type[1] { obj2.GetType() });
											if (constructorInfo == null)
											{
												ConstructorInfo[] constructors = type2.GetConstructors();
												foreach (ConstructorInfo constructorInfo2 in constructors)
												{
													if (constructorInfo2.GetParameters().Length == 1)
													{
														constructorInfo = constructorInfo2;
														break;
													}
												}
											}
											MethodInfo methodInfo4 = null;
											methods = type2.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
											foreach (MethodInfo methodInfo3 in methods)
											{
												if (methodInfo3.Name == "Enchant" && methodInfo3.GetParameters().Length >= 2)
												{
													methodInfo4 = methodInfo3;
													break;
												}
											}
											if (constructorInfo == null || methodInfo4 == null)
											{
												text4 = "strategic-value-reflection-failed";
											}
											else
											{
												object obj3 = constructorInfo.Invoke(new object[1] { obj2 });
												Dictionary<CardModel, double> enchantScores = new Dictionary<CardModel, double>();
												bool flag2 = false;
												foreach (CardModel item2 in list)
												{
													if (item2 == null)
													{
														continue;
													}
													if ((DateTime.UtcNow - utcNow).TotalSeconds >= 2.0)
													{
														text4 = "timeout";
														break;
													}
													object obj4 = methodInfo2.Invoke(null, new object[1] { item2 });
													if (obj4 != null)
													{
														object[] parameters = ((methodInfo4.GetParameters().Length == 2) ? new object[2] { obj4, text3 } : new object[3]
														{
															obj4,
															text3,
															(double)amount
														});
														object value = methodInfo4.Invoke(obj3, parameters);
														double num3 = Convert.ToDouble(value);
														if (!double.IsNaN(num3) && !double.IsInfinity(num3))
														{
															enchantScores[item2] = num3 + ScoreEnchantmentCandidateAdjustment(item2, text3, hasCostGe2);
															flag2 = true;
														}
													}
												}
												if (string.IsNullOrEmpty(text4))
												{
													if (!flag2 || enchantScores.Count == 0)
													{
														text4 = "all-scores-invalid";
													}
													else
													{
														list.Sort(delegate(CardModel a, CardModel b)
														{
															double value2 = (enchantScores.ContainsKey(a) ? enchantScores[a] : double.MinValue);
															return (enchantScores.ContainsKey(b) ? enchantScores[b] : double.MinValue).CompareTo(value2);
														});
														for (int j = 0; j < list.Count; j++)
														{
															if (list4.Count >= num2)
															{
																break;
															}
															list4.Add(list[j]);
															list5.Add(list[j].Id.ToString());
														}
														int num4 = Math.Min(5, list.Count);
														for (int j = 0; j < num4; j++)
														{
															CardModel cardModel = list[j];
															double num3 = (enchantScores.ContainsKey(cardModel) ? enchantScores[cardModel] : double.NaN);
															list6.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1:F1}", cardModel.Id.ToString(), num3));
														}
														flag = true;
													}
												}
											}
										}
									}
								}
							}
						}
						catch (Exception ex)
						{
							text4 = ex.Message;
						}
					}
					if (!flag)
					{
						if (!string.IsNullOrEmpty(text4))
						{
							GD.Print(string.Format("[AiTeammate][Flow] enchant-core-fallback reason={0}", text4));
						}
						list4.Clear();
						list5.Clear();
						bool attackOnlyEnch = !isThirdPartyEnchant && (text3 == "SHARP" || text3 == "VIGOROUS" || text3 == "CORRUPTED" || text3 == "SPIRAL" || text3 == "MOMENTUM");
						List<CardModel> list7 = isThirdPartyEnchant
							? new List<CardModel>(list)
							: ((attackOnlyEnch && list2.Count > 0) ? new List<CardModel>(list2) : new List<CardModel>(list));
						list7.Sort(delegate(CardModel a, CardModel b)
						{
							double scoreA = FlowCoordinator.GetDynamicCardValue(a, player2) + (isThirdPartyEnchant ? 0.0 : ScoreEnchantmentCandidateAdjustment(a, text3, hasCostGe2));
							double scoreB = FlowCoordinator.GetDynamicCardValue(b, player2) + (isThirdPartyEnchant ? 0.0 : ScoreEnchantmentCandidateAdjustment(b, text3, hasCostGe2));
							return scoreB.CompareTo(scoreA);
						});
						if (list7.Count == 0)
						{
							return SettleZeroLegalEnchantmentTargets(player2, text, text2, ref __result);
						}
						string enchantSrc = isThirdPartyEnchant ? "mod_compat_legal_subset" : "card_scores";
						string enchantReason = "card-score-highest";
						if (!isThirdPartyEnchant && SpireNetBrainAdapter.IsEnabled)
						{
							List<CardModel> legalEnch = new List<CardModel>(list7.Count);
							for (int ej = 0; ej < list7.Count; ej++)
							{
								if (CanEnchantTargetStrict(enchantment, list7[ej])) legalEnch.Add(list7[ej]);
							}
							RunState rsEnch = RunManager.Instance != null ? RunManager.Instance.DebugOnlyGetState() : null;
							List<CardModel> snEnchPicked;
							int enchTarget = Math.Min(num2, legalEnch.Count);
							if (enchTarget > 0 && SpireNetBrainAdapter.TryDecideCardSelectMulti(rsEnch, player2, SpireHost.Driver.CardSelectKind.DeckEnchant, legalEnch, enchTarget, enchTarget, false, out snEnchPicked) && snEnchPicked != null && snEnchPicked.Count > 0)
							{
								for (int si = 0; si < snEnchPicked.Count; si++)
								{
									list4.Add(snEnchPicked[si]);
									list5.Add(snEnchPicked[si].Id.ToString());
								}
								enchantSrc = "spirenet:card_select";
								enchantReason = "spirenet";
							}
						}
						if (list4.Count == 0)
						{
							for (int j = 0; j < list7.Count; j++)
							{
								if (list4.Count >= num2)
								{
									break;
								}
								if (CanEnchantTargetStrict(enchantment, list7[j]))
								{
									list4.Add(list7[j]);
									list5.Add(list7[j].Id.ToString());
								}
							}
						}
						if (list4.Count == 0)
						{
							return SettleZeroLegalEnchantmentTargets(player2, text, text2, ref __result);
						}
						string arg2 = string.Join(",", list5.ToArray());
						AutopilotFuse.MarkResolved("enchant", text2);
						GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=enchant target={0} pick={0} reason={1} source={2}", arg2, enchantReason, enchantSrc));
						FlowCoordinator.LastChildCardChoiceCompleted = true;
						if (HybridCardSelectBridge.TryPassThrough(player2, delegate() { return PlayerChoiceResult.FromMutableDeckCards(list4).ToNetData(); }, "FromDeckForEnchantment:fallback", arg2))
						{
							return true;
						}
						__result = Task.FromResult((IEnumerable<CardModel>)list4);
						return false;
					}
					// PR-A5 secondary legality assertion before final commit
					for (int vi = list4.Count - 1; vi >= 0; vi--)
					{
						if (!CanEnchantTargetStrict(enchantment, list4[vi]))
						{
							list4.RemoveAt(vi);
						}
					}
					if (list4.Count == 0)
					{
						return SettleZeroLegalEnchantmentTargets(player2, text, text2, ref __result);
					}
					list5.Clear();
					for (int vi = 0; vi < list4.Count; vi++)
					{
						list5.Add(list4[vi].Id.ToString());
					}
					string arg3 = string.Join(",", list5.ToArray());
					string arg4 = string.Join(",", list6.ToArray());
					AutopilotFuse.MarkResolved("enchant", text2);
					GD.Print(string.Format("[AiTeammate][Flow] p2-choice-resolved kind=enchant pick={0} reason=core-enchant-benefit source=spire-strategist scores={1}", arg3, arg4));
					FlowCoordinator.LastChildCardChoiceCompleted = true;
					if (HybridCardSelectBridge.TryPassThrough(player2, delegate() { return PlayerChoiceResult.FromMutableDeckCards(list4).ToNetData(); }, "FromDeckForEnchantment", arg3))
					{
						return true;
					}
					__result = Task.FromResult((IEnumerable<CardModel>)list4);
					return false;
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] CardSelectFromDeckForEnchantmentPatch exception: " + ex);
					return true;
				}
			}

			public static bool PrefixPlayer(Player player, object enchantment, int amount, object prefs, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				return SolveEnchantment(player, null, enchantment, amount, null, prefs, ref __result);
			}

			public static bool PrefixPlayerFilter(Player player, object enchantment, int amount, object additionalFilter, object prefs, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				return SolveEnchantment(player, null, enchantment, amount, additionalFilter, prefs, ref __result);
			}

			public static bool PrefixCards(IReadOnlyList<CardModel> cards, object enchantment, int amount, object prefs, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				return SolveEnchantment(null, cards, enchantment, amount, null, prefs, ref __result);
			}
		}

		public static class InCombatHandSelectPatch
		{
			public static bool PileContainsCard(CardPile pile, CardModel card)
			{
				if (pile == null || pile.Cards == null || card == null)
				{
					return false;
				}
				for (int i = 0; i < pile.Cards.Count; i++)
				{
					CardModel cardModel = pile.Cards[i];
					if (cardModel == card || (cardModel != null && cardModel.Id == card.Id))
					{
						return true;
					}
				}
				return false;
			}

			public static bool DeckContainsCard(Player player, CardModel card)
			{
				if (player == null || player.Deck == null || player.Deck.Cards == null || card == null)
				{
					return false;
				}
				for (int i = 0; i < player.Deck.Cards.Count; i++)
				{
					CardModel cardModel = player.Deck.Cards[i];
					if (cardModel == card || (cardModel != null && cardModel.Id == card.Id))
					{
						return true;
					}
				}
				return false;
			}

			public static bool IsCardOwnedByPlayer(Player player, CardModel card)
			{
				if (player == null || card == null)
				{
					return false;
				}
				if (card.Owner != null && (card.Owner == player || card.Owner.NetId == player.NetId))
				{
					return true;
				}
				if (DeckContainsCard(player, card))
				{
					return true;
				}
				if (PileContainsCard(PileType.Hand.GetPile(player), card))
				{
					return true;
				}
				if (PileContainsCard(PileType.Draw.GetPile(player), card))
				{
					return true;
				}
				if (PileContainsCard(PileType.Discard.GetPile(player), card))
				{
					return true;
				}
				if (PileContainsCard(PileType.Exhaust.GetPile(player), card))
				{
					return true;
				}
				return false;
			}

			public static bool ValidateSelectedCardInPile(Player player, CardPile expectedPile, CardModel sc)
			{
				if (player == null || sc == null)
				{
					return false;
				}
				if (!IsCardOwnedByPlayer(player, sc))
				{
					return false;
				}
				return PileContainsCard(expectedPile, sc);
			}

			public static string BuildInCombatHandFingerprint(string actorTag, string srcName, string methodTag, int roundNum, string pileTag, PlayerChoiceContext context, List<CardModel> candidates)
			{
				int num = ((context != null) ? RuntimeHelpers.GetHashCode(context) : 0);
				int num2 = ((candidates != null) ? candidates.Count : 0);
				string text = ((candidates != null && num2 > 0 && candidates[0] != null && candidates[0].Id != null) ? candidates[0].Id.Entry : "none");
				return string.Format("in-combat-hand:{0}:{1}:{2}:r{3}:p{4}:ctx{5}:n{6}:{7}", actorTag, srcName, methodTag, roundNum, pileTag, num, num2, text);
			}

			public static List<CardModel> BuildSafeInCombatHandFallback(List<CardModel> candidates, CardSelectorPrefs prefs, string methodTag)
			{
				List<CardModel> list = new List<CardModel>();
				if (candidates == null || candidates.Count == 0)
				{
					return list;
				}
				int num = ((prefs.MinSelect > 0) ? Math.Min(candidates.Count, prefs.MinSelect) : ((methodTag == "FromHandForUpgrade") ? 1 : 0));
				if (prefs.MaxSelect > 0 && num > prefs.MaxSelect)
				{
					num = prefs.MaxSelect;
				}
				bool isNegativeIntent = false;
				if (methodTag == "FromHandForDiscard")
				{
					isNegativeIntent = true;
				}
				else if (methodTag != "FromHandForUpgrade")
				{
					string promptLower = LocalDuoHost.ExtractPrefsPromptText(prefs);
					if (promptLower.Contains("discard") || promptLower.Contains("exhaust") ||
						promptLower.Contains("transform") || promptLower.Contains("弃") ||
						promptLower.Contains("消耗") || promptLower.Contains("变化"))
					{
						isNegativeIntent = true;
					}
				}
				if (!isNegativeIntent)
				{
					for (int i = 0; i < candidates.Count && list.Count < num; i++)
					{
						CardModel c = candidates[i];
						if (c != null && !LocalDuoHost.IsCurseOrStatusOrUnplayableCard(c))
						{
							list.Add(c);
						}
					}
				}
				for (int i = 0; i < candidates.Count && list.Count < num; i++)
				{
					CardModel c = candidates[i];
					if (c != null && !list.Contains(c))
					{
						list.Add(c);
					}
				}
				return list;
			}

			public static List<CardModel> InCombatHandDecide(PlayerChoiceContext context, Player player, CardSelectorPrefs prefs, Func<CardModel, bool> filter, AbstractModel source, CardPile customPile, string methodTag)
			{
				DateTime utcNow = DateTime.UtcNow;
				bool flag = false;
				bool flag2 = false;
				List<CardModel> list = new List<CardModel>();
				try
				{
					if (player == null)
					{
						return null;
					}
					bool flag3 = LocalSquadManager5_209.IsAiBot(player);
					flag = flag3 && ObserverMode.IsAiControlledPlayer(player);
					flag2 = !flag3 && LocalDuoHost.IsAutoClimbP1Active && CombatManager.Instance != null && CombatManager.Instance.IsInProgress;
					if (!flag && !flag2)
					{
						ChoiceSuppressionPatches.LastP1ChoicePassThroughTime = DateTime.UtcNow;
						return null;
					}
					string text = (flag ? ("P" + player.NetId) : "P1");
					string text2 = ((source != null) ? source.Id.ToString() : methodTag);
					if (customPile != null && customPile.Cards != null)
					{
						for (int i = 0; i < customPile.Cards.Count; i++)
						{
							if (customPile.Cards[i] != null)
							{
								list.Add(customPile.Cards[i]);
							}
						}
					}
					else
					{
						CardPile pile = PileType.Hand.GetPile(player);
						if (pile != null && pile.Cards != null)
						{
							for (int i = 0; i < pile.Cards.Count; i++)
							{
								if (pile.Cards[i] != null)
								{
									list.Add(pile.Cards[i]);
								}
							}
						}
					}
					if (methodTag == "FromHandForUpgrade")
					{
						List<CardModel> list2 = new List<CardModel>();
						for (int i = 0; i < list.Count; i++)
						{
							CardModel cardModel = list[i];
							if (cardModel != null && cardModel != source && cardModel.IsUpgradable && !cardModel.IsUpgraded && IsCardOwnedByPlayer(player, cardModel))
							{
								list2.Add(cardModel);
							}
						}
						list = list2;
					}
					if (filter != null)
					{
						List<CardModel> list3 = new List<CardModel>();
						for (int i = 0; i < list.Count; i++)
						{
							CardModel cardModel = list[i];
							try
							{
								if (cardModel != null && filter(cardModel))
								{
									list3.Add(cardModel);
								}
							}
							catch
							{
							}
						}
						list = list3;
					}
					List<CardModel> list4 = new List<CardModel>();
					for (int i = 0; i < list.Count; i++)
					{
						CardModel cardModel = list[i];
						if (cardModel != null)
						{
							if (!IsCardOwnedByPlayer(player, cardModel))
							{
								GD.PrintErr(string.Format("[AiTeammate][Coord] candidate-owner-mismatch: card {0} owner={1} expected={2} - excluding", cardModel.Id, (cardModel.Owner != null) ? cardModel.Owner.NetId.ToString() : "null", player.NetId));
							}
							else
							{
								list4.Add(cardModel);
							}
						}
					}
					list = list4;
					CombatState combatState = ((CombatManager.Instance != null) ? CombatManager.Instance.DebugOnlyGetState() : null);
					int roundNum = ((combatState != null) ? combatState.RoundNumber : 0);
					string pileTag = ((customPile != null) ? customPile.Type.ToString() : "Hand");
					string text3 = BuildInCombatHandFingerprint(text, text2, methodTag, roundNum, pileTag, context, list);
					bool allowFastRepeatAfterResolved = true;
					if (!AutopilotFuse.TryBeginOffer("in-combat-hand", text3, allowFastRepeatAfterResolved))
					{
						GD.PrintErr(string.Format("[AiTeammate][Coord] in-combat-hand circuit blocked (fingerprint={0}) -> deterministic safe fallback for {1}", text3, text));
						return BuildSafeInCombatHandFallback(list, prefs, methodTag);
					}
					if (list.Count == 0)
					{
						AutopilotFuse.MarkResolved("in-combat-hand", text3);
						GD.Print(string.Format("[AiTeammate][Coord] p2-choice-resolved kind=in-combat-hand pick=none reason=empty-candidates source={0}", text2));
						return new List<CardModel>();
					}
					List<string> list5 = new List<string>();
					for (int i = 0; i < list.Count; i++)
					{
						if (list[i] != null)
						{
							list5.Add(list[i].Id.ToString());
						}
					}
					GD.Print(string.Format("[AiTeammate][Coord] p2-choice-offer kind=in-combat-hand source={0} candidates={1}", text2, string.Join(",", list5.ToArray())));
					bool flag4 = false;
					if (methodTag == "FromHandForDiscard")
					{
						flag4 = true;
					}
					else if (methodTag == "FromHandForUpgrade" || customPile != null)
					{
						flag4 = false;
					}
					else
					{
						try
						{
							if (prefs.Prompt != null && !string.IsNullOrEmpty(prefs.Prompt.LocEntryKey))
							{
								string locEntryKey = prefs.Prompt.LocEntryKey;
								if (locEntryKey.IndexOf("exhaust", StringComparison.OrdinalIgnoreCase) >= 0 || locEntryKey.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0 || locEntryKey.IndexOf("transform", StringComparison.OrdinalIgnoreCase) >= 0)
								{
									flag4 = true;
								}
							}
						}
						catch
						{
						}
						if (!flag4 && source != null)
						{
							try
							{
								string text4 = source.Id.ToString();
								if (text4.IndexOf("exhaust", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("BURNING_PACT", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("TRUE_GRIT", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("FIEND_FIRE", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("SEVER_SOUL", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("PURGE", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("SURVIVOR", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("PREPARED", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("transform", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("BEGONE", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("RECYCLE", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("PURITY", StringComparison.OrdinalIgnoreCase) >= 0)
								{
									flag4 = true;
								}
							}
							catch
							{
							}
						}
					}
					CombatState combatState2 = ((CombatManager.Instance != null && CombatManager.Instance.IsInProgress) ? CombatManager.Instance.DebugOnlyGetState() : null);
					int num = ((player.PlayerCombatState != null) ? player.PlayerCombatState.Energy : 0);
					int unblockedIncoming = LearnedValueStore.EstimateUnblockedIncoming(combatState2, player);
					string text5 = "add_to_hand";
					if (methodTag == "FromHandForUpgrade")
					{
						text5 = "upgrade";
					}
					else if (flag4)
					{
						bool flag5 = false;
						try
						{
							if (prefs.Prompt != null && !string.IsNullOrEmpty(prefs.Prompt.LocEntryKey) && prefs.Prompt.LocEntryKey.IndexOf("exhaust", StringComparison.OrdinalIgnoreCase) >= 0)
							{
								flag5 = true;
							}
							else if (source != null && source.Id.ToString().IndexOf("exhaust", StringComparison.OrdinalIgnoreCase) >= 0)
							{
								flag5 = true;
							}
						}
						catch
						{
						}
						text5 = (flag5 ? "exhaust" : "discard");
					}
					Dictionary<CardModel, double> combatChoiceScores = new Dictionary<CardModel, double>();
					for (int j = 0; j < list.Count; j++)
					{
						CardModel cardModel2 = list[j];
						double num2 = LearnedValueStore.ScoreInCombatCardChoice(combatState2, player, cardModel2, text5, num);
						combatChoiceScores[cardModel2] = num2;
						GD.Print(string.Format(CultureInfo.InvariantCulture, "[AiTeammate][Coord] combat-card-eval owner={0} kind={1} purpose={2} remEn={3} card={4} score={5:F1}", text, methodTag, text5, num, cardModel2.Id, num2));
					}
					list.Sort(delegate(CardModel a, CardModel b)
					{
						int num4 = combatChoiceScores[b].CompareTo(combatChoiceScores[a]);
						return (num4 != 0) ? num4 : string.Compare(a.Id.ToString(), b.Id.ToString(), StringComparison.Ordinal);
					});
					int num3 = ((prefs.MaxSelect <= 0) ? 1 : prefs.MaxSelect);
					if (num3 > list.Count)
					{
						num3 = list.Count;
					}
					List<CardModel> list6 = new List<CardModel>();
					for (int i = 0; i < num3; i++)
					{
						list6.Add(list[i]);
					}
					if (list6.Count > 0 && list6[0] != null)
					{
						int turn = ((combatState2 != null) ? combatState2.RoundNumber : 0);
						string chosenCardId = ((list6[0].Id != null) ? list6[0].Id.ToString() : "unknown");
						BattleTraceRecorder.OnInCombatCardSelect(text, turn, text5, num, unblockedIncoming, list5, chosenCardId);
					}
					CardPile pile2 = PileType.Hand.GetPile(player);
					CardPile cardPile = ((customPile != null) ? customPile : pile2);
					List<CardModel> list7 = new List<CardModel>();
					for (int i = 0; i < list6.Count; i++)
					{
						CardModel cardModel3 = list6[i];
						if (ValidateSelectedCardInPile(player, cardPile, cardModel3))
						{
							list7.Add(cardModel3);
							continue;
						}
						bool flag6 = PileContainsCard(cardPile, cardModel3);
						string text6 = ((cardModel3 != null && cardModel3.Owner != null) ? cardModel3.Owner.NetId.ToString() : "null");
						string text7 = ((cardModel3 != null) ? cardModel3.Id.ToString() : "null");
						GD.PrintErr(string.Format("[AiTeammate][Coord] {0}-card-select-assert-failed: card={1} owner={2} in_expected_pile={3} method={4}", text, text7, text6, flag6, methodTag));
					}
					if (list7.Count == 0 && methodTag == "FromHandForUpgrade" && pile2 != null && pile2.Cards != null)
					{
						for (int i = 0; i < pile2.Cards.Count; i++)
						{
							CardModel cardModel = pile2.Cards[i];
							if (cardModel != null && cardModel != source && cardModel.IsUpgradable && !cardModel.IsUpgraded && IsCardOwnedByPlayer(player, cardModel))
							{
								list7.Add(cardModel);
								break;
							}
						}
					}
					list6 = list7;
					double totalSeconds = (DateTime.UtcNow - utcNow).TotalSeconds;
					if (totalSeconds > 3.0)
					{
						GD.PrintErr(string.Format("[AiTeammate][Coord] circuit-open: in-combat-hand decision timed out ({0:F2}s > 3.0s) -> deterministic safe fallback", totalSeconds));
						AutopilotFuse.TripCircuit("in-combat-hand", text3);
						return BuildSafeInCombatHandFallback(list, prefs, methodTag);
					}
					AutopilotFuse.MarkResolved("in-combat-hand", text3);
					List<string> list8 = new List<string>();
					List<string> list9 = new List<string>();
					for (int i = 0; i < list6.Count; i++)
					{
						CardModel cardModel3 = list6[i];
						list8.Add(cardModel3.Id.ToString());
						list9.Add(combatChoiceScores.ContainsKey(cardModel3) ? combatChoiceScores[cardModel3].ToString("F1") : "0.0");
					}
					string text8 = ((list6.Count > 0 && combatChoiceScores.ContainsKey(list6[0])) ? combatChoiceScores[list6[0]].ToString("F1") : "0.0");
					GD.Print("[AiTeammate][Coord] combat-choice-resolved kind=in-combat-hand owner=" + text + " purpose=" + text5 + " pick=" + string.Join(",", list8.ToArray()) + " source=combat_rl score=" + text8 + " scores=" + string.Join(",", list9.ToArray()));
					return list6;
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Coord] circuit-open: in-combat-hand exception: " + ex);
					if (flag || flag2)
					{
						return BuildSafeInCombatHandFallback(list, prefs, methodTag);
					}
					return null;
				}
			}

			public static bool EvaluateP2CombatHandCards(Player player, IList cards, string kind, PlayerChoiceContext context, bool preferLowest, out Dictionary<CardModel, double> scores, out string reason, out int imputedCount)
			{
				scores = new Dictionary<CardModel, double>();
				reason = "unavailable";
				imputedCount = 0;
				if (player == null || player.NetId != TurnCoordinator.GetPlayer2NetId())
				{
					reason = "owner-not-P2";
					return false;
				}
				try
				{
					Assembly assembly = FlowCoordinator.FindLiveSpireStrategistAssembly();
					if (assembly == null)
					{
						reason = "assembly-missing";
						return false;
					}
					Type type = assembly.GetType("SpireStrategist.Mod.SnapshotReader");
					Type type2 = assembly.GetType("SpireStrategist.Core.Policy");
					Type type3 = assembly.GetType("SpireStrategist.Core.DecisionOption");
					if (type == null || type2 == null || type3 == null)
					{
						reason = "types-missing";
						return false;
					}
					MethodInfo methodInfo = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.Name == "Read" && m.GetParameters().Length == 2);
					MethodInfo methodInfo2 = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.Name == "ReadCard" && m.GetParameters().Length == 1);
					if (methodInfo == null || methodInfo2 == null)
					{
						reason = "read-signature-missing";
						return false;
					}
					object obj = methodInfo.Invoke(null, new object[2]
					{
						FlowCoordinator.GetRunState(),
						player
					});
					if (obj == null)
					{
						reason = "snapshot-null";
						return false;
					}
					FieldInfo field = obj.GetType().GetField("<PlayerCount>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
					if (field != null && field.FieldType == typeof(int))
					{
						field.SetValue(obj, 1);
					}
					Type type4 = typeof(List<>).MakeGenericType(type3);
					IList list = Activator.CreateInstance(type4) as IList;
					Dictionary<string, CardModel> dictionary = new Dictionary<string, CardModel>();
					foreach (object card in cards)
					{
						CardModel cardModel = card as CardModel;
						if (cardModel == null || !IsCardOwnedByPlayer(player, cardModel))
						{
							reason = "candidate-owner-mismatch";
							return false;
						}
						object obj2 = methodInfo2.Invoke(null, new object[1] { cardModel });
						if (obj2 == null)
						{
							reason = "card-snapshot-null";
							return false;
						}
						string text = string.Concat("hand:", cardModel.Id, ":", RuntimeHelpers.GetHashCode(cardModel));
						dictionary[text] = cardModel;
						list.Add(Activator.CreateInstance(type3, text, cardModel.Id.ToString(), "card", true, obj2, 0.0, 1, null));
					}
					object obj3 = FlowCoordinator.TryGetStrategistPolicy(assembly) ?? FlowCoordinator.CreatePolicyInstance(type2);
					MethodInfo methodInfo3 = type2.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault((MethodInfo m) => m.Name == "Evaluate" && m.GetParameters().Length == 2);
					if (obj3 == null || methodInfo3 == null)
					{
						reason = "policy-signature-missing";
						return false;
					}
					object obj4 = methodInfo3.Invoke(obj3, new object[2] { obj, list });
					if (obj4 == null)
					{
						reason = "evaluate-null";
						return false;
					}
					PropertyInfo property = obj4.GetType().GetProperty("Options");
					IEnumerable enumerable = ((property != null) ? (property.GetValue(obj4, null) as IEnumerable) : null);
					if (enumerable == null)
					{
						reason = "options-missing";
						return false;
					}
					foreach (object item in enumerable)
					{
						if (item != null)
						{
							PropertyInfo property2 = item.GetType().GetProperty("Key");
							PropertyInfo property3 = item.GetType().GetProperty("Score");
							string text = ((property2 != null) ? (property2.GetValue(item, null) as string) : null);
							object obj5 = ((property3 != null) ? property3.GetValue(item, null) : null);
							if (text != null && obj5 != null && dictionary.ContainsKey(text))
							{
								scores[dictionary[text]] = Convert.ToDouble(obj5);
							}
						}
					}
					if (scores.Count != dictionary.Count)
					{
						if (scores.Count == 0)
						{
							reason = "candidate-score-missing";
							scores.Clear();
							imputedCount = 0;
							return false;
						}
						double num = 0.0;
						double num2 = 0.0;
						bool flag = false;
						foreach (double value2 in scores.Values)
						{
							double num3 = value2;
							if (!flag)
							{
								num = num3;
								num2 = num3;
								flag = true;
								continue;
							}
							if (num3 < num)
							{
								num = num3;
							}
							if (num3 > num2)
							{
								num2 = num3;
							}
						}
						int num4 = 0;
						foreach (CardModel value3 in dictionary.Values)
						{
							if (value3 == null || scores.ContainsKey(value3))
							{
								continue;
							}
							bool flag2 = false;
							try
							{
								string text2 = ((value3.Id != null) ? value3.Id.ToString().ToUpperInvariant() : "");
								if (text2.IndexOf("ASCENDERS_BANE", StringComparison.Ordinal) >= 0)
								{
									flag2 = true;
								}
								if (!flag2)
								{
									PropertyInfo property4 = typeof(CardModel).GetProperty("Keywords", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
									IEnumerable enumerable2 = ((property4 != null) ? (property4.GetValue(value3, null) as IEnumerable) : null);
									if (enumerable2 != null)
									{
										foreach (object item2 in enumerable2)
										{
											if (item2 != null && item2.ToString().IndexOf("Eternal", StringComparison.OrdinalIgnoreCase) >= 0)
											{
												flag2 = true;
												break;
											}
										}
									}
								}
							}
							catch
							{
							}
							double value;
							string text3;
							if (flag2)
							{
								value = (preferLowest ? (num2 + 1000000.0) : (num - 1000000.0));
								text3 = "eternal-guard";
							}
							else
							{
								double num5 = 50.0;
								try
								{
									Player cardOwner = value3.Owner ?? FlowCoordinator.GetPlayer2();
									num5 = FlowCoordinator.GetDynamicCardValue(value3, cardOwner);
									if (preferLowest)
									{
										string cidUp = (value3.Id != null && value3.Id.Entry != null) ? value3.Id.Entry : "";
										if (DeckDietPolicy5_192.IsBasicStrike(cidUp) || DeckDietPolicy5_192.IsBasicDefend(cidUp))
										{
											num5 = Math.Min(num5, 18.0);
										}
									}
								}
								catch
								{
								}
								bool flag3 = false;
								try
								{
									string text4 = value3.Type.ToString();
									flag3 = text4.IndexOf("Curse", StringComparison.OrdinalIgnoreCase) >= 0 || text4.IndexOf("Status", StringComparison.OrdinalIgnoreCase) >= 0;
								}
								catch
								{
								}
								if (flag3 || num5 <= 20.0)
								{
									value = num - 5.0;
									text3 = "static-low";
								}
								else
								{
									double num6 = Math.Max(6.0, num2 - num);
									double num7 = Math.Min(1.0, Math.Max(0.1, (num5 - 20.0) / 60.0));
									value = num + num6 * num7;
									text3 = "static-scaled";
								}
							}
							scores[value3] = value;
							num4++;
							GD.Print(string.Concat("[AiTeammate][Coord] p2-card-eval-imputed owner=P2 kind=", kind, " card=", value3.Id, " value=", value.ToString("F1"), " reason=core-unscored", flag2 ? " eternal-guard=true" : "", " tier=", text3));
						}
						imputedCount = num4;
						reason = "ok-partial";
						return true;
					}
					imputedCount = 0;
					reason = "ok";
					return true;
				}
				catch (Exception ex)
				{
					scores.Clear();
					reason = "exception-" + ex.GetType().Name;
					return false;
				}
			}

			public static bool FromHandPrefix(PlayerChoiceContext context, Player player, CardSelectorPrefs prefs, Func<CardModel, bool> filter, AbstractModel source, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				if (player == null || (!LocalSquadManager5_209.IsAiBot(player) && (!LocalDuoHost.IsAutoClimbP1Active || HybridRoomRoster.HasHybridRealMultiplayerBots())))
				{
					return true;
				}
				List<CardModel> list = InCombatHandDecide(context, player, prefs, filter, source, null, "FromHand");
				if (list != null)
				{
					if (HybridCardSelectBridge.TryPassThrough(
						player,
						delegate { return PlayerChoiceResult.FromMutableCombatCards(list).ToNetData(); },
						"FromHand",
						"count=" + list.Count))
					{
						return true;
					}
					IEnumerable<CardModel> result = list;
					__result = Task.FromResult(result);
					return false;
				}
				return true;
			}

			public static bool FromHandForDiscardPrefix(PlayerChoiceContext context, Player player, CardSelectorPrefs prefs, Func<CardModel, bool> filter, AbstractModel source, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				if (player == null || (!LocalSquadManager5_209.IsAiBot(player) && (!LocalDuoHost.IsAutoClimbP1Active || HybridRoomRoster.HasHybridRealMultiplayerBots())))
				{
					return true;
				}
				List<CardModel> list = InCombatHandDecide(context, player, prefs, filter, source, null, "FromHandForDiscard");
				if (list != null)
				{
					if (HybridCardSelectBridge.TryPassThrough(
						player,
						delegate { return PlayerChoiceResult.FromMutableCombatCards(list).ToNetData(); },
						"FromHandForDiscard",
						"count=" + list.Count))
					{
						return true;
					}
					IEnumerable<CardModel> result = list;
					__result = Task.FromResult(result);
					return false;
				}
				return true;
			}

			public static bool FromHandForUpgradePrefix(PlayerChoiceContext context, Player player, AbstractModel source, ref Task<CardModel> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				try
				{
					CardModel cardModel = source as CardModel;
					ulong num = ((cardModel != null && cardModel.Owner != null) ? cardModel.Owner.NetId : 0);
					GameAction currentExecutingActionInstance = TurnCoordinator.CurrentExecutingActionInstance;
					ulong num2 = ((currentExecutingActionInstance != null) ? currentExecutingActionInstance.OwnerId : 0);
					if (num2 == 0)
					{
						num2 = TurnCoordinator.CurrentExecutingActionOwnerNetId;
					}
					if (num2 == 0 && num != 0)
					{
						num2 = num;
					}
					ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
					ulong player2NetId = TurnCoordinator.GetPlayer2NetId();
					Player player2 = FlowCoordinator.GetPlayer1();
					Player player3 = FlowCoordinator.GetPlayer2();
					bool flag = false;
					PlayCardAction playCardAction = currentExecutingActionInstance as PlayCardAction;
					if (player != null && LocalSquadManager5_209.IsAiBot(player))
					{
						flag = true;
					}
					else if (TurnCoordinator.IsManagedBotNetId(num2) || TurnCoordinator.IsP2Target(num2) || (playCardAction != null && (LocalSquadManager5_209.IsAiBot(playCardAction.Player) || TurnCoordinator.IsPlayer2(playCardAction.Player))))
					{
						flag = true;
					}
					else if (cardModel != null && (TurnCoordinator.IsManagedBotNetId(num) || TurnCoordinator.IsP2Target(num) || LocalSquadManager5_209.IsAiBot(cardModel.Owner) || TurnCoordinator.IsPlayer2(cardModel.Owner)))
					{
						flag = true;
					}
					else if (player != null && (TurnCoordinator.IsP2Target(player.NetId) || TurnCoordinator.IsPlayer2(player)))
					{
						flag = true;
					}
					if (flag)
					{
						if (player == null || !LocalSquadManager5_209.IsAiBot(player))
						{
							if (playCardAction != null && playCardAction.Player != null && LocalSquadManager5_209.IsAiBot(playCardAction.Player))
							{
								player = playCardAction.Player;
							}
							else if (cardModel != null && cardModel.Owner != null && LocalSquadManager5_209.IsAiBot(cardModel.Owner))
							{
								player = cardModel.Owner;
							}
							else
							{
								player = player3 ?? FlowCoordinator.GetPlayer2() ?? player;
							}
						}
						ulong targetBotNetId = ((player != null) ? player.NetId : player2NetId);
						CardPile pile = ((player != null) ? PileType.Hand.GetPile(player) : ((player3 != null) ? PileType.Hand.GetPile(player3) : null));
						List<CardModel> list = InCombatHandDecide(context, player, default(CardSelectorPrefs), null, source, null, "FromHandForUpgrade");
						CardModel cardModel2 = ((list != null && list.Count > 0) ? list[0] : null);
						ulong num4 = ((cardModel2 != null && cardModel2.Owner != null) ? cardModel2.Owner.NetId : ((cardModel2 != null) ? targetBotNetId : 0));
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] p2-upgrade-owner-check actionOwner={0} choicePlayer={1} selectedOwner={2}", num2, targetBotNetId, num4));
						if (cardModel2 != null)
						{
							bool flag2 = PileContainsCard(pile, cardModel2);
							bool flag3 = cardModel2.Owner == null || cardModel2.Owner.NetId == targetBotNetId || TurnCoordinator.IsManagedBotNetId(cardModel2.Owner.NetId) || TurnCoordinator.IsPlayer2(cardModel2.Owner);
							bool flag4 = num2 == 0 || num2 == targetBotNetId || TurnCoordinator.IsManagedBotNetId(num2) || TurnCoordinator.IsP2Target(num2);
							bool flag5 = targetBotNetId == player2NetId || TurnCoordinator.IsManagedBotNetId(targetBotNetId) || TurnCoordinator.IsP2Target(targetBotNetId);
							if (!flag3 || !flag2 || !flag4 || !flag5)
							{
								BattleTraceRecorder.SafePrintErr(string.Format("[AiTeammate][Coord] p2-upgrade-owner-mismatch-blocked actionOwner={0} choicePlayer={1} selectedOwner={2} inHand={3} reason=owner-inconsistent fail-closed", num2, targetBotNetId, num4, flag2));
								ActionQueueOwnerPatch.TryCancelAction(currentExecutingActionInstance);
								if (HybridCardSelectBridge.TryPassThrough(
									player,
									delegate { return PlayerChoiceResult.FromMutableCombatCard((CardModel)null).ToNetData(); },
									"FromHandForUpgrade",
									"mismatch-null"))
								{
									return true;
								}
								__result = Task.FromResult<CardModel>(null);
								return false;
							}
						}
						if (HybridCardSelectBridge.TryPassThrough(
							player,
							delegate { return PlayerChoiceResult.FromMutableCombatCard(cardModel2).ToNetData(); },
							"FromHandForUpgrade",
							cardModel2 != null ? cardModel2.Id.ToString() : "none"))
						{
							return true;
						}
						__result = Task.FromResult(cardModel2);
						return false;
					}
					if (player == null || !LocalSquadManager5_209.IsAiBot(player))
					{
						if (!LocalDuoHost.IsAutoClimbP1Active || HybridRoomRoster.HasHybridRealMultiplayerBots())
						{
							ChoiceSuppressionPatches.LastP1ChoicePassThroughTime = DateTime.UtcNow;
							return true;
						}
					}
					CardPile cardPile = ((player != null) ? PileType.Hand.GetPile(player) : ((player2 != null) ? PileType.Hand.GetPile(player2) : null));
					int num5 = 0;
					if (cardPile != null && cardPile.Cards != null)
					{
						for (int i = 0; i < cardPile.Cards.Count; i++)
						{
							CardModel cardModel3 = cardPile.Cards[i];
							if (cardModel3 != null && cardModel3 != source && cardModel3.IsUpgradable && !cardModel3.IsUpgraded && (cardModel3.Owner == null || cardModel3.Owner.NetId == player1NetId || !TurnCoordinator.IsPlayer2(cardModel3.Owner)))
							{
								num5++;
							}
						}
					}
					if (num5 == 0)
					{
						ulong num6 = ((player != null) ? player.NetId : player1NetId);
						GD.Print(string.Format("[AiTeammate][Coord] p1-upgrade-zero-candidates actionOwner={0} player={1}: skipping native choice", num2, num6));
						__result = Task.FromResult<CardModel>(null);
						return false;
					}
					if (LocalDuoHost.IsAutoClimbP1Active && CombatManager.Instance != null && CombatManager.Instance.IsInProgress)
					{
						Player player4 = player2 ?? FlowCoordinator.GetPlayer1() ?? player;
						List<CardModel> list2 = InCombatHandDecide(context, player4, default(CardSelectorPrefs), null, source, null, "FromHandForUpgrade");
						CardModel result = ((list2 != null && list2.Count > 0) ? list2[0] : null);
						__result = Task.FromResult(result);
						return false;
					}
					ChoiceSuppressionPatches.LastP1ChoicePassThroughTime = DateTime.UtcNow;
					return true;
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Coord] FromHandForUpgradePrefix fail-closed exception: " + ex);
					__result = Task.FromResult<CardModel>(null);
					return false;
				}
			}

			public static bool FromCombatPile4Prefix(PlayerChoiceContext context, CardPile pile, Player player, CardSelectorPrefs prefs, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				if (player == null || (!LocalSquadManager5_209.IsAiBot(player) && (!LocalDuoHost.IsAutoClimbP1Active || HybridRoomRoster.HasHybridRealMultiplayerBots())))
				{
					return true;
				}
				List<CardModel> list = InCombatHandDecide(context, player, prefs, null, null, pile, "FromCombatPile");
				if (list != null)
				{
					if (HybridCardSelectBridge.TryPassThrough(
						player,
						delegate { return PlayerChoiceResult.FromMutableCombatCards(list).ToNetData(); },
						"FromCombatPile",
						"count=" + list.Count))
					{
						return true;
					}
					IEnumerable<CardModel> result = list;
					__result = Task.FromResult(result);
					return false;
				}
				if (player != null && TurnCoordinator.IsManagedBotNetId(player.NetId))
				{
					List<CardModel> emptyList = new List<CardModel>();
					if (HybridCardSelectBridge.TryPassThrough(
						player,
						delegate { return PlayerChoiceResult.FromMutableCombatCards(emptyList).ToNetData(); },
						"FromCombatPile",
						"empty"))
					{
						return true;
					}
					__result = Task.FromResult((IEnumerable<CardModel>)emptyList);
					return false;
				}
				return true;
			}

			public static bool FromCombatPile5Prefix(PlayerChoiceContext context, CardPile pile, Player player, CardSelectorPrefs prefs, Func<CardModel, bool> filter, ref Task<IEnumerable<CardModel>> __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				if (player == null || (!LocalSquadManager5_209.IsAiBot(player) && (!LocalDuoHost.IsAutoClimbP1Active || HybridRoomRoster.HasHybridRealMultiplayerBots())))
				{
					return true;
				}
				List<CardModel> list = InCombatHandDecide(context, player, prefs, filter, null, pile, "FromCombatPile");
				if (list != null)
				{
					if (HybridCardSelectBridge.TryPassThrough(
						player,
						delegate { return PlayerChoiceResult.FromMutableCombatCards(list).ToNetData(); },
						"FromCombatPile",
						"count=" + list.Count))
					{
						return true;
					}
					IEnumerable<CardModel> result = list;
					__result = Task.FromResult(result);
					return false;
				}
				if (player != null && TurnCoordinator.IsManagedBotNetId(player.NetId))
				{
					List<CardModel> emptyList = new List<CardModel>();
					if (HybridCardSelectBridge.TryPassThrough(
						player,
						delegate { return PlayerChoiceResult.FromMutableCombatCards(emptyList).ToNetData(); },
						"FromCombatPile",
						"empty"))
					{
						return true;
					}
					__result = Task.FromResult((IEnumerable<CardModel>)emptyList);
					return false;
				}
				return true;
			}
		}

		public static class PlayerChoiceReservePatch
		{
			public static void Postfix(Player player, uint __result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				try
				{
					if (player != null)
					{
						if (LocalSquadManager5_209.IsAiBot(player))
						{
							TurnCoordinator.ReserveP2PendingChoice(player.NetId);
						}
						ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
						if (player.NetId == player1NetId || TurnCoordinator.IsPlayer1(player))
						{
							TurnCoordinator.RegisterP1Choice(__result, "ReserveChoiceId");
						}
					}
				}
				catch
				{
				}
			}
		}

		public static class PlayerChoiceSyncLocalPatch
		{
			public static bool Prefix(Player player, uint choiceId, PlayerChoiceResult result)
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return true;
				}
				try
				{
					if (player != null)
					{
						ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
						if (player.NetId == player1NetId || TurnCoordinator.IsPlayer1(player))
						{
							TurnCoordinator.ReleaseP1Choice(choiceId, "sync-local-choice");
							if (result != null)
							{
								IEnumerable<CardModel> enumerable = null;
								try
								{
									string text = result.ChoiceType.ToString();
									if (text.IndexOf("Combat", StringComparison.OrdinalIgnoreCase) >= 0)
									{
										enumerable = result.AsCombatCards();
									}
									else if (text.IndexOf("Deck", StringComparison.OrdinalIgnoreCase) >= 0)
									{
										enumerable = result.AsDeckCards();
									}
									else if (text.IndexOf("Canonical", StringComparison.OrdinalIgnoreCase) >= 0)
									{
										enumerable = result.AsCanonicalCards();
									}
									else if (text.IndexOf("Mutable", StringComparison.OrdinalIgnoreCase) >= 0)
									{
										enumerable = result.AsMutableCards();
									}
								}
								catch
								{
									enumerable = null;
								}
								if (enumerable != null)
								{
									foreach (CardModel item in enumerable)
									{
										if (item == null || InCombatHandSelectPatch.IsCardOwnedByPlayer(player, item))
										{
											continue;
										}
										string arg = ((item.Owner != null) ? item.Owner.NetId.ToString() : "null");
										GD.PrintErr(string.Format("[AiTeammate][Coord] circuit-open: cross-owner-block rejected P1 choiceId={0} card={1} (card owner={2}, submitting player=P1)", choiceId, item.Id, arg));
										AutopilotFuse.TripCircuit("choice-submission", "cross-owner-block-p1");
										return false;
									}
								}
							}
						}
						if (LocalSquadManager5_209.IsAiBot(player))
						{
							TurnCoordinator.ConsumeP2PendingChoiceForPlayer(player.NetId, "sync-local-choice");
							if (result != null)
							{
								IEnumerable<CardModel> enumerable2 = null;
								try
								{
									string text2 = result.ChoiceType.ToString();
									if (text2.IndexOf("Combat", StringComparison.OrdinalIgnoreCase) >= 0)
									{
										enumerable2 = result.AsCombatCards();
									}
									else if (text2.IndexOf("Deck", StringComparison.OrdinalIgnoreCase) >= 0)
									{
										enumerable2 = result.AsDeckCards();
									}
									else if (text2.IndexOf("Canonical", StringComparison.OrdinalIgnoreCase) >= 0)
									{
										enumerable2 = result.AsCanonicalCards();
									}
									else if (text2.IndexOf("Mutable", StringComparison.OrdinalIgnoreCase) >= 0)
									{
										enumerable2 = result.AsMutableCards();
									}
								}
								catch
								{
									enumerable2 = null;
								}
								if (enumerable2 != null)
								{
									foreach (CardModel item2 in enumerable2)
									{
										if (item2 == null || InCombatHandSelectPatch.IsCardOwnedByPlayer(player, item2))
										{
											continue;
										}
										GD.PrintErr(string.Format("[AiTeammate][Coord] circuit-open: cross-owner-block rejected choiceId={0} card={1} (card owner={2}, submitting player={3})", choiceId, item2.Id, (item2.Owner != null) ? item2.Owner.NetId.ToString() : "null", player.NetId));
										AutopilotFuse.TripCircuit("choice-submission", "cross-owner-block");
										TurnFlowPatches.SwitchControlToPlayer(player.NetId, "cross-owner-block", false);
										return false;
									}
								}
							}
						}
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Coord] PlayerChoiceSyncLocalPatch error: " + ex);
				}
				return true;
			}
		}

		public static class RoomChangePatch
		{
			public static void Postfix()
			{
				try
				{
					if (ObserverMode.IsObserverOnlyActive())
					{
						TurnCoordinator.TraceEndBattleOnRoomExit();
					}
				}
				catch
				{
				}
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return;
				}
				try
				{
					TurnCoordinator.OnRoomEnterBegin("RunState.PushRoom");
					TurnCoordinator.ResetP2PendingChoiceCount("RunState.PushRoom");
					TurnCoordinator.RoomEnterTime = DateTime.UtcNow;
					TurnCoordinator.IsPreCombatOrLoading = true;
					TurnCoordinator.TurnStartTime = DateTime.MinValue;
					TurnCoordinator.StallRecalcTriggered = false;
					TurnCoordinator.StallRecalcTime = DateTime.MinValue;
					TurnCoordinator.StallForceEndTurnTriggered = false;
					TurnCoordinator.PotionRebuildMs = 0.0;
					TurnCoordinator.RelicRebuildMs = 0.0;
					TurnCoordinator.TopBarRebuildMs = 0.0;
					FlowCoordinator.ResetRewardRouteState();
					FlowCoordinator.HasPurchasedShopRemovalThisRoom = false;
					FlowCoordinator.IsSubPageManualInteracting = false;
					NeowPatch.NeowHandled = false;
					RestSitePatch.LastHandledRestSiteFloor = -1;
					EventRoomPatch.LastHandledEventFloor = -1;
				}
				catch
				{
				}
			}
		}

		public static class NEventRoomReadyGuardPatch
		{
			public static void Prefix(NEventRoom __instance)
			{
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return;
				}
				try
				{
					ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
					ulong num = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
					GD.Print(string.Format("[AiTeammate][Event] control-context-assert room=event expected=P1 actual={0}", num));
					if (player1NetId != 0 && num != player1NetId)
					{
						TurnFlowPatches.SwitchControlToPlayer(player1NetId, "wakuu-p1-restore:event-entry", false);
						GD.Print(string.Format("[AiTeammate][Event] event-entry-p1 restored target={0}", player1NetId));
					}
					else
					{
						GD.Print(string.Format("[AiTeammate][Event] event-entry-p1 confirmed target={0}", player1NetId));
					}
					if (__instance == null)
					{
						return;
					}
					FieldInfo fieldInfo = AccessTools.Field(typeof(NEventRoom), "_event");
					if (!(fieldInfo != null))
					{
						return;
					}
					EventModel eventModel = fieldInfo.GetValue(__instance) as EventModel;
					if (eventModel == null || eventModel.Node == null)
					{
						return;
					}
					GD.PrintErr("[AiTeammate][Flow] room-node-conflict: NEventRoom._Ready detected event already has a node, resetting node reference to allow safe recreation and fail-open to manual");
					FieldInfo fieldInfo2 = AccessTools.Field(typeof(EventModel), "<Node>k__BackingField");
					if (fieldInfo2 != null)
					{
						fieldInfo2.SetValue(eventModel, null);
					}
					else
					{
						MethodInfo methodInfo = AccessTools.PropertySetter(typeof(EventModel), "Node");
						if (methodInfo != null)
						{
							object[] parameters = new object[1];
							methodInfo.Invoke(eventModel, parameters);
						}
					}
					FlowCoordinator.IsSubPageManualInteracting = true;
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] NEventRoomReadyGuardPatch Prefix error: " + ex);
				}
			}

			public static Exception Finalizer(Exception __exception, NEventRoom __instance)
			{
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return __exception;
				}
				try
				{
					if (__exception != null)
					{
						string text = __exception.Message ?? "";
						if (text.Contains("already has a node"))
						{
							GD.PrintErr("[AiTeammate][Flow] room-node-conflict: " + text + " (fail-open to manual, suppressing crash)");
							FlowCoordinator.IsSubPageManualInteracting = true;
							TurnCoordinator.OnRoomSettled("room-node-conflict-failopen");
							return null;
						}
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] NEventRoomReadyGuardPatch Finalizer error: " + ex);
				}
				return __exception;
			}

			public static void Postfix(NEventRoom __instance)
			{
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return;
				}
				try
				{
					ulong player1NetId = TurnCoordinator.GetPlayer1NetId();
					ulong num = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
					string arg = ((player1NetId != 0 && num == player1NetId) ? "P1" : num.ToString());
					GD.Print(string.Format("[AiTeammate][Event] event-room-enter expected=P1 actual={0}", arg));
					GD.Print(string.Format("[AiTeammate][Event] control-context-assert room=event expected=P1 actual={0}", num));
					if (player1NetId != 0 && num != player1NetId)
					{
						TurnFlowPatches.SwitchControlToPlayer(player1NetId, "wakuu-p1-restore:event-entry-settle", false);
						GD.Print(string.Format("[AiTeammate][Event] event-auto-next-p1-restore target={0}", player1NetId));
					}
					else
					{
						GD.Print(string.Format("[AiTeammate][Event] event-entry-p1 settled target={0}", player1NetId));
					}
					ulong num2 = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
					string arg2 = ((num == player1NetId || (player1NetId != 0 && num2 == player1NetId)) ? "P1" : num.ToString());
					GD.Print(string.Format("[AiTeammate][Event] event-room-final-controller expected=P1 actual={0}", arg2));
					TurnCoordinator.OnRoomSettled("NEventRoom._Ready");
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] NEventRoomReadyGuardPatch Postfix error: " + ex);
				}
			}
		}

		/// <summary>
		/// M2.13 D6 (read-only observation). `isRestoringRoomStackBase` is NOT a RunManager member -
		/// v0.115.0 keeps it as a captured local of RunManager+&lt;EnterRoomInternal&gt;d__229 and passes
		/// it straight into AbstractRoom.Enter(IRunState, bool) -> EnterInternal(bool), which throws
		/// "&lt;Room&gt; does not support room stack reconstruction." for Combat/RestSite/Merchant rooms.
		/// Logging here is the earliest point that still sees the flag; control flow is untouched.
		/// </summary>
		public static bool IsRoomStackRestoreUnsupportedRoom(AbstractRoom room)
		{
			if (room == null)
			{
				return false;
			}
			return (room is CombatRoom) || (room is RestSiteRoom) || (room is MerchantRoom);
		}

		public static void LogRoomStackRestoreUnsupported(AbstractRoom room)
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
				{
					return;
				}
				if (!IsRoomStackRestoreUnsupportedRoom(room))
				{
					return;
				}
				BattleTraceRecorder.SafePrint(string.Format(
					"[AiTeammate][Flow] room-stack-restore-unsupported room={0}", room.GetType().Name));
			}
			catch
			{
			}
		}

		public static class RoomEnterLifecyclePatches
		{
			public static void RunManagerEnterRoomPrefix(AbstractRoom room)
			{
				try
				{
					if (ObserverMode.IsObserverOnlyActive())
					{
						TurnCoordinator.TraceEndBattleOnRoomExit();
						return;
					}
					if (!ObserverMode.IsVanillaSingleplayerSilent())
					{
						TurnCoordinator.CheckAndRecoverRunIdentity("RunManager.EnterRoom");
						TurnCoordinator.GuardPendingChoicesBeforeLeave("RunManager.EnterRoom");
						TurnCoordinator.OnRoomEnterBegin("RunManager.EnterRoom");
						try { HextechCompatBridge.EnsureHooksInstalledIfLoaded(); } catch { }
						try { ModAdaptiveLedger.FlushIfDirty("room-enter", false); } catch { }
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] RunManagerEnterRoomPrefix exception: " + ex);
				}
			}

			public static void RunManagerEnterRoomPostfix(AbstractRoom room)
			{
				try
				{
					if (!ObserverMode.IsObserverOnlyActive() && !ObserverMode.IsVanillaSingleplayerSilent())
					{
						TurnCoordinator.OnRoomSettled("RunManager.EnterRoom");
						if (room is MerchantRoom)
						{
							FlowCoordinator.OnMerchantRoomEnteredOrSettled("RunManager.EnterRoom");
						}
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] RunManagerEnterRoomPostfix exception: " + ex);
				}
			}

			public static void AbstractRoomEnterPrefix(AbstractRoom __instance, bool isRestoringRoomStackBase)
			{
				try
				{
					// M2.13 D6: observation only (never mutates the restore path).
					if (isRestoringRoomStackBase)
					{
						LogRoomStackRestoreUnsupported(__instance);
					}
					if (ObserverMode.IsObserverOnlyActive())
					{
						TurnCoordinator.TraceEndBattleOnRoomExit();
						return;
					}
					if (!ObserverMode.IsVanillaSingleplayerSilent())
					{
						TurnCoordinator.GuardPendingChoicesBeforeLeave("AbstractRoom.Enter");
						TurnCoordinator.OnRoomEnterBegin("AbstractRoom.Enter");
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] AbstractRoomEnterPrefix exception: " + ex);
				}
			}

			public static void AbstractRoomEnterPostfix(AbstractRoom __instance)
			{
				try
				{
					if (!ObserverMode.IsObserverOnlyActive() && !ObserverMode.IsVanillaSingleplayerSilent())
					{
						TurnCoordinator.OnRoomSettled("AbstractRoom.Enter");
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Flow] AbstractRoomEnterPostfix exception: " + ex);
				}
			}
		}

		internal static void ResolveSelectBounds(object prefs, int defaultCount, out int minSelect, out int maxSelect)
		{
			int fallback = Math.Max(1, defaultCount);
			minSelect = fallback;
			maxSelect = fallback;
			if (prefs == null)
			{
				return;
			}
			try
			{
				Type prefsType = prefs.GetType();
				int rawMax;
				bool hasMax = TryReadIntMember(prefs, prefsType, "MaxSelect", out rawMax);
				int rawMin;
				bool hasMin = TryReadIntMember(prefs, prefsType, "MinSelect", out rawMin);
				if (hasMax && rawMax > 0)
				{
					maxSelect = rawMax;
					minSelect = hasMin ? Math.Max(0, Math.Min(rawMin, maxSelect)) : maxSelect;
					return;
				}
				if (hasMin && rawMin > 0)
				{
					minSelect = rawMin;
					maxSelect = rawMin;
					return;
				}
			}
			catch
			{
			}
		}

		private static bool TryReadIntMember(object instance, Type type, string name, out int result)
		{
			result = 0;
			if (instance == null || type == null)
			{
				return false;
			}
			PropertyInfo prop = AccessTools.Property(type, name);
			if (prop != null)
			{
				object val = prop.GetValue(instance, null);
				if (val != null)
				{
					result = Convert.ToInt32(val);
					return true;
				}
			}
			FieldInfo field = AccessTools.Field(type, name);
			if (field != null)
			{
				object val2 = field.GetValue(instance);
				if (val2 != null)
				{
					result = Convert.ToInt32(val2);
					return true;
				}
			}
			return false;
		}

		internal static List<int> SelectGridRewardIndicesFromAlphaDefectLogits(
			float[] allLogits,
			int cardCount,
			int minSelect,
			int maxSelect,
			bool allowSkip,
			int optionalCap)
		{
			List<int> selected = new List<int>();
			if (allLogits == null || cardCount <= 0 || allLogits.Length < cardCount)
			{
				return selected;
			}
			int clampedMax = Math.Min(cardCount, Math.Max(0, maxSelect));
			int clampedMin = Math.Min(clampedMax, Math.Max(0, minSelect));
			if (clampedMax <= 0)
			{
				return selected;
			}
			List<int> order = new List<int>(cardCount);
			for (int i = 0; i < cardCount; i++)
			{
				order.Add(i);
			}
			order.Sort(delegate(int a, int b)
			{
				int cmp = allLogits[b].CompareTo(allLogits[a]);
				return (cmp != 0) ? cmp : a.CompareTo(b);
			});
			if (clampedMin >= clampedMax)
			{
				for (int i = 0; i < order.Count && selected.Count < clampedMax; i++)
				{
					selected.Add(order[i]);
				}
				return selected;
			}
			int hardCap = Math.Min(clampedMax, Math.Max(clampedMin, Math.Max(1, optionalCap)));
			bool hasSkipLogit = allowSkip && allLogits.Length > cardCount;
			float skipLogit = hasSkipLogit ? allLogits[cardCount] : float.NegativeInfinity;
			for (int i = 0; i < order.Count; i++)
			{
				if (selected.Count >= hardCap)
				{
					break;
				}
				int idx = order[i];
				if (selected.Count < clampedMin)
				{
					selected.Add(idx);
					continue;
				}
				float margin = selected.Count * 0.35f;
				if (!hasSkipLogit || allLogits[idx] > skipLogit + margin)
				{
					selected.Add(idx);
				}
				else
				{
					break;
				}
			}
			return selected;
		}

		internal static List<CardModel> SelectCardsForOptionalGrid(
			IList<CardModel> rankedDesc,
			Player player,
			int minSelect,
			int maxSelect,
			int optionalDeckCap)
		{
			List<CardModel> selected = new List<CardModel>();
			if (rankedDesc == null || rankedDesc.Count == 0)
			{
				return selected;
			}
			int clampedMax = Math.Min(rankedDesc.Count, Math.Max(0, maxSelect));
			int clampedMin = Math.Min(clampedMax, Math.Max(0, minSelect));
			if (clampedMin >= clampedMax)
			{
				return TakeDistinctInstances(rankedDesc, null, clampedMax, null);
			}
			int hardCap = Math.Min(clampedMax, Math.Max(clampedMin, Math.Max(1, optionalDeckCap)));
			int deckSize = (player != null && player.Deck != null && player.Deck.Cards != null) ? player.Deck.Cards.Count : 15;
			for (int i = 0; i < rankedDesc.Count; i++)
			{
				if (selected.Count >= hardCap)
				{
					break;
				}
				CardModel card = rankedDesc[i];
				if (card == null || selected.Contains(card))
				{
					continue;
				}
				if (selected.Count < clampedMin)
				{
					selected.Add(card);
					continue;
				}
				double score = FlowCoordinator.GetDynamicCardValue(card, player);
				double threshold = 58.0 + Math.Max(0, deckSize - 15) * 1.2 + selected.Count * 8.0;
				if (score >= threshold)
				{
					selected.Add(card);
				}
				else
				{
					break;
				}
			}
			return selected;
		}

		internal static int ResolveRequestedSelectCount(object prefs, int defaultCount)
		{
			int fallback = Math.Max(1, defaultCount);
			if (prefs == null)
			{
				return fallback;
			}
			try
			{
				Type prefsType = prefs.GetType();
				int maxSelect = ReadIntMember(prefs, prefsType, "MaxSelect");
				if (maxSelect > 0)
				{
					return maxSelect;
				}
				int minSelect = ReadIntMember(prefs, prefsType, "MinSelect");
				if (minSelect > 0)
				{
					return minSelect;
				}
			}
			catch
			{
			}
			return fallback;
		}

		private static int ReadIntMember(object instance, Type type, string name)
		{
			if (instance == null || type == null)
			{
				return 0;
			}
			PropertyInfo prop = AccessTools.Property(type, name);
			if (prop != null)
			{
				object val = prop.GetValue(instance, null);
				if (val != null)
				{
					return Convert.ToInt32(val);
				}
			}
			FieldInfo field = AccessTools.Field(type, name);
			if (field != null)
			{
				object val = field.GetValue(instance);
				if (val != null)
				{
					return Convert.ToInt32(val);
				}
			}
			return 0;
		}

		internal static List<CardModel> TakeDistinctInstances(IList<CardModel> primary, IList<CardModel> backfill, int requestedCount, Func<CardModel, bool> predicate)
		{
			int target = Math.Max(1, requestedCount);
			List<CardModel> selected = new List<CardModel>();
			AppendDistinctInstances(selected, primary, target, predicate);
			if (selected.Count < target && backfill != null)
			{
				AppendDistinctInstances(selected, backfill, target, predicate);
			}
			return selected;
		}

		private static void AppendDistinctInstances(List<CardModel> selected, IList<CardModel> source, int target, Func<CardModel, bool> predicate)
		{
			if (source == null || selected.Count >= target)
			{
				return;
			}
			for (int i = 0; i < source.Count; i++)
			{
				if (selected.Count >= target)
				{
					break;
				}
				CardModel card = source[i];
				if (card == null)
				{
					continue;
				}
				if (predicate != null && !predicate(card))
				{
					continue;
				}
				bool alreadySelected = false;
				for (int j = 0; j < selected.Count; j++)
				{
					if (object.ReferenceEquals(selected[j], card))
					{
						alreadySelected = true;
						break;
					}
				}
				if (!alreadySelected)
				{
					selected.Add(card);
				}
			}
		}

		private static bool IsUpgradablePredicate(CardModel card)
		{
			return card != null && card.IsUpgradable && !card.IsUpgraded;
		}

		internal static List<CardModel> SortCardsByDynamicValueDesc(IList<CardModel> candidates, Player player, DateTime startUtc, double timeoutSeconds)
		{
			List<CardModel> sorted = new List<CardModel>();
			if (candidates == null || candidates.Count == 0)
			{
				return sorted;
			}
			for (int i = 0; i < candidates.Count; i++)
			{
				if (candidates[i] != null)
				{
					sorted.Add(candidates[i]);
				}
			}
			if (sorted.Count <= 1)
			{
				return sorted;
			}
			Dictionary<CardModel, double> scores = new Dictionary<CardModel, double>();
			for (int i = 0; i < sorted.Count; i++)
			{
				if (timeoutSeconds > 0.0 && (DateTime.UtcNow - startUtc).TotalSeconds >= timeoutSeconds)
				{
					break;
				}
				CardModel c = sorted[i];
				if (!scores.ContainsKey(c))
				{
					scores[c] = FlowCoordinator.GetDynamicCardValue(c, player);
				}
			}
			sorted.Sort(delegate(CardModel a, CardModel b)
			{
				double sa = scores.ContainsKey(a) ? scores[a] : double.MinValue;
				double sb = scores.ContainsKey(b) ? scores[b] : double.MinValue;
				int cmp = sb.CompareTo(sa);
				if (cmp != 0)
				{
					return cmp;
				}
				string aId = ((a != null && a.Id != null) ? a.Id.ToString() : "");
				string bId = ((b != null && b.Id != null) ? b.Id.ToString() : "");
				return string.Compare(aId, bId, StringComparison.Ordinal);
			});
			return sorted;
		}

		internal static void SortRemovalCandidatesAscending(List<CardModel> candidates)
		{
			if (candidates == null || candidates.Count <= 1)
			{
				return;
			}
			Dictionary<CardModel, double> scores = new Dictionary<CardModel, double>();
			for (int i = 0; i < candidates.Count; i++)
			{
				CardModel c = candidates[i];
				if (c != null && !scores.ContainsKey(c))
				{
					scores[c] = FlowCoordinator.GetCardRemovalPriorityScore(c, candidates);
				}
			}
			candidates.Sort(delegate(CardModel a, CardModel b)
			{
				double sa = ((a != null && scores.ContainsKey(a)) ? scores[a] : double.MaxValue);
				double sb = ((b != null && scores.ContainsKey(b)) ? scores[b] : double.MaxValue);
				int cmp = sa.CompareTo(sb);
				if (cmp != 0)
				{
					return cmp;
				}
				bool enchA = a != null && a.Enchantment != null;
				bool enchB = b != null && b.Enchantment != null;
				if (enchA != enchB)
				{
					return enchA ? 1 : (-1);
				}
				bool upgA = a != null && a.IsUpgraded;
				bool upgB = b != null && b.IsUpgraded;
				if (upgA != upgB)
				{
					return upgA ? 1 : (-1);
				}
				string aId = ((a != null && a.Id != null) ? a.Id.ToString() : "");
				string bId = ((b != null && b.Id != null) ? b.Id.ToString() : "");
				return string.Compare(aId, bId, StringComparison.Ordinal);
			});
		}

		public static bool IsRemovalContextInProgress(Player player, object prefs)
		{
			if (FlowCoordinator.IsExecutingP2AutoRemoval)
			{
				return true;
			}
			try
			{
				bool isAiBotWithPrefs = (player != null && LocalSquadManager5_209.IsAiBot(player) && prefs != null);
				object[] array = isAiBotWithPrefs
					? new object[1] { prefs }
					: new object[2]
					{
						(RunManager.Instance != null) ? RunManager.Instance.EventSynchronizer : null,
						prefs
					};
				string[] array3 = new string[4] { "IsInProgress", "InProgress", "IsActive", "Active" };
				foreach (object obj in array)
				{
					if (obj == null)
					{
						continue;
					}
					foreach (string name in array3)
					{
						PropertyInfo propertyInfo = AccessTools.Property(obj.GetType(), name);
						if (propertyInfo != null && propertyInfo.PropertyType == typeof(bool) && !(bool)propertyInfo.GetValue(obj, null))
						{
							return false;
						}
					}
				}
			}
			catch
			{
			}
			return true;
		}
	}

	public static class TimingPatches
	{
		public static void PotionRebuildPrefix(out DateTime __state)
		{
			__state = DateTime.UtcNow;
			if (ObserverMode.IsObserverOnlyActive())
			{
				return;
			}
			TurnCoordinator.P1InputLockDepth++;
			BattleTraceRecorder.SafePrint("[AiTeammate][Coord] input-lock-window begin=potion");
		}

		public static void PotionRebuildPostfix(DateTime __state)
		{
			if (!ObserverMode.IsObserverOnlyActive())
			{
				double totalMilliseconds = (DateTime.UtcNow - __state).TotalMilliseconds;
				TurnCoordinator.P1InputLockDepth = Math.Max(0, TurnCoordinator.P1InputLockDepth - 1);
				BattleTraceRecorder.SafePrint("[AiTeammate][Coord] input-lock-window end=potion");
				TurnCoordinator.PotionRebuildMs += totalMilliseconds;
			}
		}

		public static void RelicRebuildPrefix(out DateTime __state)
		{
			__state = DateTime.UtcNow;
			if (!ObserverMode.IsObserverOnlyActive())
			{
			}
		}

		public static void RelicRebuildPostfix(DateTime __state)
		{
			if (!ObserverMode.IsObserverOnlyActive())
			{
				double totalMilliseconds = (DateTime.UtcNow - __state).TotalMilliseconds;
				TurnCoordinator.RelicRebuildMs += totalMilliseconds;
			}
		}

		public static void TopBarRebuildPrefix(out DateTime __state)
		{
			__state = DateTime.UtcNow;
			if (!ObserverMode.IsObserverOnlyActive())
			{
			}
		}

		public static void TopBarRebuildPostfix(DateTime __state)
		{
			if (!ObserverMode.IsObserverOnlyActive())
			{
				double totalMilliseconds = (DateTime.UtcNow - __state).TotalMilliseconds;
				TurnCoordinator.TopBarRebuildMs += totalMilliseconds;
			}
		}
	}

}
