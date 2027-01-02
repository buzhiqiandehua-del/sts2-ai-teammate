using Godot;
using Godot.Collections;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AiTeammate
{
	public static class TurnCoordinator
	{
		public struct DeferredSwitchRequest
		{
			public ulong TargetNetId;

			public string Source;

			public bool SuppressUi;
		}

		public struct P2ActionSenderScope : IDisposable
		{
			private bool _active;

			private bool _swappedLocalContext;

			private bool _hadPrevious;

			private ulong _previous;

			private bool _previousSuppressUi;

			private string _tag;

			public P2ActionSenderScope(string tag)
			{
				_tag = tag ?? "p2-scope";
				_swappedLocalContext = false;
				if (ObserverMode.IsObserverOnlyActive())
				{
					_active = false;
					_hadPrevious = false;
					_previous = 0uL;
					_previousSuppressUi = false;
					return;
				}
				ulong player2NetId = GetPlayer2NetId();
				if (FixedP1CombatControl && player2NetId != 0)
				{
					_active = true;
					_hadPrevious = LocalContext.NetId.HasValue;
					_previous = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
					_previousSuppressUi = ModEntry.SuppressControlSwitchUi;
					P2ActionSenderScopeDepth++;
					ModEntry.SuppressControlSwitchUi = true;
					if (!ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
					{
						LocalContext.NetId = player2NetId;
						_swappedLocalContext = true;
					}
					BattleTraceRecorder.SafePrint("[AiTeammate][Coord] p2-action-sender-scope begin owner=P2 tag=" + _tag + (_swappedLocalContext ? "" : " (hybrid-no-ctx-swap)"));
				}
				else
				{
					_active = false;
					_hadPrevious = false;
					_previous = 0uL;
					_previousSuppressUi = false;
				}
			}

			public void Dispose()
			{
				if (!_active)
				{
					return;
				}
				_active = false;
				if (_swappedLocalContext && !ObserverMode.IsObserverOnlyActive())
				{
					if (_hadPrevious)
					{
						LocalContext.NetId = _previous;
					}
					else
					{
						LocalContext.NetId = null;
					}
				}
				ModEntry.SuppressControlSwitchUi = _previousSuppressUi;
				if (P2ActionSenderScopeDepth > 0)
				{
					P2ActionSenderScopeDepth--;
				}
				MarkP1RestoreAfterP2Scope("scope=" + _tag);
				if (P2ActionSenderScopeDepth == 0)
				{
					QueueP1RestoreAfterP2Scope();
				}
				BattleTraceRecorder.SafePrint("[AiTeammate][Coord] p2-action-sender-scope end owner=P2 tag=" + _tag);
			}
		}

		public const int MaxPotionContinuationRetries = 20;

		public const double MaxPotionContinuationSeconds = 2.0;

		public const double PlanEmptyRecoveryHardCapSeconds = 8.5;

		public const double P2PostDeployContinuationTimeoutSeconds = 5.0;

		private const int MaxRunStartRecoverCount = 3;

		public const int OptimalSolverTimeLimitSeconds = 4;

		public const int OptimalSolverMaxExpandedNodes = 2500;

		public const bool OptimalSolverEarlyTurnExploration = false;

		public const int SolverLogArchiveKeepCount = 10;

		public static bool IsWaiting = false;

		public static bool UseNativeCombatEngine = true;

		public static bool VerboseHotPathLogs = System.Environment.GetEnvironmentVariable("AITEAMMATE_VERBOSE_LOGS") == "1";

		private static volatile bool _holdKillEnabled = false;

		public static bool IsDeploying = false;

		public static bool HasReleasedThisTurn = false;

		public static string LastReleaseTrigger = null;

		public static DateTime WaitStartTime = DateTime.MinValue;

		public static int CheapestP1DebuffCost = int.MaxValue;

		public static int LastRoundNumber = -1;

		public static object CachedSolverController = null;

		public static MethodInfo DeployCurrentTurnMethod = null;

		public static MethodInfo RequestSearchMethod = null;

		public static MethodInfo CancelDeploymentMethod = null;

		public static FieldInfo DeploymentField = null;

		public static FieldInfo CombatField = null;

		public static object[] CachedDeployArgs = null;

		public static object CachedDeployResult = null;

		public static MethodInfo CachedDeployMethod = null;

		public static string CachedDeployMethodName = null;

		public static int CachedDeployParamCount = 0;

		public static string[] CachedDeployParamTypes = null;

		public static string CachedDeploySource = null;

		public static int CachedDeployTurn = -1;

		public static MethodInfo StartDeploymentMethod = null;

		public static MethodInfo StartFullAutoDeploymentMethod = null;

		public static DateTime LastProcessCheckTime = DateTime.MinValue;

		public static bool IsSuppressingCancelHook = false;

		public static DateTime ReleaseRequestedTime = DateTime.MinValue;

		public static bool RecalcSucceeded = false;

		public static int CurrentRecalcGeneration = 0;

		public static DateTime DeployStartTime = DateTime.MinValue;

		public static bool Watchdog3sFired = false;

		public static double WaitTimeoutSeconds = 20.0;

		private static readonly object LifelineGate = new object();

		public static DateTime MidDeployStartTime = DateTime.MinValue;

		public static bool MidDeployHangTimeoutTriggered = false;

		public static bool MidDeployHangCriticalTriggered = false;

		public static DateTime SearchAliveStartTime = DateTime.MinValue;

		public static DateTime LastSearchHeartbeatTime = DateTime.MinValue;

		private static MethodInfo IsDeployingGetter = null;

		private static MethodInfo IsSearchingGetter = null;

		public static volatile bool IsEnteringRoom = false;

		public static DateTime RoomEnteringStartedTime = DateTime.MinValue;

		public static DateTime RoomSettleTime = DateTime.MinValue;

		public static readonly List<DeferredSwitchRequest> DeferredModControlSwitches = new List<DeferredSwitchRequest>();

		public static bool IsPreCombatOrLoading = true;

		public static DateTime RoomEnterTime = DateTime.MinValue;

		public static double PotionRebuildMs = 0.0;

		public static bool IsP1ActionExecuting = false;

		public static int P1InputLockDepth = 0;

		public static object P1ActionExecutingInstance = null;

		public static bool IsP2TurnBootstrapping = false;

		public static double RelicRebuildMs = 0.0;

		public static double TopBarRebuildMs = 0.0;

		public static string LastKickTrigger = null;

		public static DateTime LastKickTime = DateTime.MinValue;

		public static DateTime TurnStartTime = DateTime.MinValue;

		public static bool HasEnteredDeployPrefixThisTurn = false;

		public static bool StallRecalcTriggered = false;

		public static DateTime StallRecalcTime = DateTime.MinValue;

		public static bool StallForceEndTurnTriggered = false;

		public static bool HasCompletedDeploymentThisTurn = false;

		public static bool RecalcRequestedThisTurn = false;

		public static bool HasSelfHealedHandThisTurn = false;

		public static int TotalHandRebindHeals = 0;

		public static int TurnNumber = 1;

		public static int P2TurnStartEnergy = -1;

		public static int P2PlayedCardsThisTurn = 0;

		public static int P2PlanLengthThisTurn = -1;

		private static bool _handVisualsDirty = false;

		private static int _lastObservedP1Energy = -1;

		private static int _lastObservedP1HandCount = -1;

		private static bool _actionQueueSetLookupDone = false;

		private static FieldInfo _fieldActionQueueSetActionQueues = null;

		private static Type _cachedActionQueueEntryType = null;

		private static FieldInfo _fieldActionQueueOwnerId = null;

		private static FieldInfo _fieldActionQueueActions = null;

		private static bool _p2QueueActionQueuesLookupDone = false;

		private static FieldInfo _fieldP2QueueActionQueues = null;

		private static Type _cachedP2QueueValueType = null;

		private static PropertyInfo _propP2QueueValueCount = null;

		public static void MarkPlayerHandVisualsDirty()
		{
			_handVisualsDirty = true;
		}

		public static int P2PlannedCardActionsThisTurn = 0;

		public static int P2EnqueuedCardActionsThisTurn = 0;

		public static int P2ExecutedCardActionsThisTurn = 0;

		public static int P2EndTurnGatedCountThisTurn = 0;

		public static bool IsStartingDeployment = false;

		public static DateTime StartDeploymentEnteredAt = DateTime.MinValue;

		public static bool HasEnteredDeployCurrentTurnThisSession = false;

		public static bool PendingPotionContinuation = false;

		public static bool PotionContinuationScheduled = false;

		public static int PotionContinuationRetryCount = 0;

		private static DateTime _lastPotionAttemptTime = DateTime.MinValue;

		private static DateTime _lastPotionDeferredLogTime = DateTime.MinValue;

		public static string ActivePotionId = null;

		public static string ActivePotionResolvedCard = null;

		public static string LastPotionContinuationMarker = null;

		public static int PotionContinuationTurn = 0;

		public static DateTime PotionContinuationRequestTime = DateTime.MinValue;

		public static bool HasTriggeredPotionContinuationThisTurn = false;

		public static bool PotionContinuationExecutedPlayThisTurn = false;

		public static bool PotionContinuationDeployedThisTurn = false;

		public static bool LifelineContinuationAttemptedThisTurn = false;

		public static bool PlanEmptyRecoveryAttemptedThisTurn = false;

		public static bool PlanEmptyRecoveryInProgress = false;

		public static DateTime PlanEmptyRecoveryStartTime = DateTime.MinValue;

		public static bool PlanEmptyRecalcRequestedThisTurn = false;

		public static bool PlanEmptyFallbackRequestedThisTurn = false;

		public static int P2PlayedCardsAtRecalcStart = 0;

		public static bool P2PendingPostDeployContinuation = false;

		public static DateTime P2PendingPostDeployContinuationSince = DateTime.MinValue;

		public static int P2PendingPostDeployContinuationTurn = -1;

		public static bool P2PostFallbackGreedyContinuationUsedThisTurn = false;

		public static bool P2SuspectTruncatedAfterOneCardThisTurn = false;

		public static string P2SearchStatusThisTurn = "unknown";

		public static long P2SearchNodesThisTurn = -1L;

		public static bool P2PlanHasAttackThisTurn = false;

		public static bool P2PlanHasCardActionThisTurn = false;

		public static bool HasRetriedSolverEarlyEndThisTurn = false;

		public static bool SolverEarlyEndReportedThisTurn = false;

		public static bool P2FallbackGreedyUsedThisTurn = false;

		public static bool IsEnqueuingFallbackBatch = false;

		public static string P2TurnEndReason = "normal";

		public static int EndTurnGateDepth = 0;

		public static int P2SummaryLoggedTurn = -1;

		public static int P2TurnStartHandCount = 0;

		public static int P2TelemetryTurn = -1;

		public static ulong P2TelemetryOwnerNetId = 0uL;

		public static int P2SolverActionCountThisTurn = -1;

		public static int P2FullAutoActionCountThisTurn = -1;

		public static int P2DeployStartActionCountThisTurn = -1;

		public static bool P2DeployHookObservedThisTurn = false;

		public static bool P2ZeroActionRetryUsedThisTurn = false;

		public static bool P2SummaryFinalizedThisTurn = false;

		public static bool P2FallbackActionPendingThisTurn = false;

		public static bool P2FallbackActionEnqueuedThisTurn = false;

		public static int CombatGeneration = 0;

		public static readonly HashSet<string> P2EndTurnEnqueuedKeys = new HashSet<string>();

		private static readonly object P2EndTurnStateLock = new object();

		public static readonly System.Collections.Generic.Dictionary<ulong, int> P2EndTurnEnqueuedTurnByBot = new System.Collections.Generic.Dictionary<ulong, int>();

		public static readonly System.Collections.Generic.Dictionary<ulong, int> P2EndTurnEnqueuedCountByBot = new System.Collections.Generic.Dictionary<ulong, int>();

		public static readonly System.Collections.Generic.Dictionary<ulong, int> P2EndTurnSeenTurnByBot = new System.Collections.Generic.Dictionary<ulong, int>();

		public static readonly System.Collections.Generic.Dictionary<ulong, int> P2EndTurnConfirmedTurnByBot = new System.Collections.Generic.Dictionary<ulong, int>();

		public static readonly System.Collections.Generic.Dictionary<ulong, int> P2EndTurnRetryCountByBot = new System.Collections.Generic.Dictionary<ulong, int>();

		public static readonly System.Collections.Generic.Dictionary<ulong, int> P2EndTurnFailedOpenTurnByBot = new System.Collections.Generic.Dictionary<ulong, int>();

		public static volatile bool P1RestorePendingForPhaseAdvance = false;

		public static volatile bool IsTerminalCombatFinalized = false;

		private static bool HasLoggedTerminalCombatFinalized = false;

		public static int P2CardPileOpInFlightCount = 0;

		public static int P2PotionOpInFlightCount = 0;

		private static readonly object _potionFlightLock = new object();
		private static readonly HashSet<MegaCrit.Sts2.Core.GameActions.UsePotionAction> _trackedInFlightPotions =
			new HashSet<MegaCrit.Sts2.Core.GameActions.UsePotionAction>();
		private static readonly System.Collections.Generic.Dictionary<ulong, int> _potionOpInFlightCountByBot = new System.Collections.Generic.Dictionary<ulong, int>();
		private static long _potionInFlightSinceTicks = 0;

		public static bool IsTrackedPotionOp(MegaCrit.Sts2.Core.GameActions.UsePotionAction action)
		{
			if (action == null) return false;
			lock (_potionFlightLock)
			{
				return _trackedInFlightPotions.Contains(action);
			}
		}

		public static bool TryBeginTrackedPotionOp(MegaCrit.Sts2.Core.GameActions.UsePotionAction action)
		{
			if (action == null) return false;
			lock (_potionFlightLock)
			{
				if (_trackedInFlightPotions.Add(action))
				{
					if (P2PotionOpInFlightCount == 0)
					{
						_potionInFlightSinceTicks = System.Diagnostics.Stopwatch.GetTimestamp();
					}
					P2PotionOpInFlightCount++;
					ulong ownerId = action.OwnerId;
					if (ownerId != 0UL)
					{
						int curCnt = 0;
						_potionOpInFlightCountByBot.TryGetValue(ownerId, out curCnt);
						_potionOpInFlightCountByBot[ownerId] = curCnt + 1;
					}
					return true;
				}
				return false;
			}
		}

		public static bool TryEndTrackedPotionOp(MegaCrit.Sts2.Core.GameActions.UsePotionAction action)
		{
			if (action == null) return false;
			lock (_potionFlightLock)
			{
				if (_trackedInFlightPotions.Remove(action))
				{
					if (P2PotionOpInFlightCount > 0) P2PotionOpInFlightCount--;
					if (P2PotionOpInFlightCount == 0) _potionInFlightSinceTicks = 0;
					ulong ownerId = action.OwnerId;
					if (ownerId != 0UL)
					{
						int curCnt = 0;
						if (_potionOpInFlightCountByBot.TryGetValue(ownerId, out curCnt))
						{
							if (curCnt <= 1) _potionOpInFlightCountByBot.Remove(ownerId);
							else _potionOpInFlightCountByBot[ownerId] = curCnt - 1;
						}
					}
					return true;
				}
				return false;
			}
		}

		public static bool HasPotionOpInFlightForBot(ulong botNetId)
		{
			lock (_potionFlightLock)
			{
				if (P2PotionOpInFlightCount <= 0) return false;
				if (botNetId == 0UL)
				{
					return true;
				}
				int botCnt = 0;
				if (_potionOpInFlightCountByBot.TryGetValue(botNetId, out botCnt) && botCnt > 0)
				{
					return true;
				}
				// If tracked ops exist for OTHER bots only, do not block this bot.
				if (_trackedInFlightPotions.Count > 0)
				{
					return false;
				}
				return true;
			}
		}

		public static bool HasPendingPotionContinuationForBot(ulong botNetId)
		{
			if (!PendingPotionContinuation) return false;
			if (botNetId == 0UL)
			{
				return true;
			}
			if (_activePotionContinuationOwnerNetId != 0UL && _activePotionContinuationOwnerNetId != botNetId)
			{
				return false;
			}
			return true;
		}

		public static void ResetTrackedPotionOps(string reason)
		{
			lock (_potionFlightLock)
			{
				_trackedInFlightPotions.Clear();
				_potionOpInFlightCountByBot.Clear();
				P2PotionOpInFlightCount = 0;
				_potionInFlightSinceTicks = 0;
			}
		}

		public static void WatchdogCheckPotionInFlight()
		{
			lock (_potionFlightLock)
			{
				if (P2PotionOpInFlightCount <= 0) return;
				if (_potionInFlightSinceTicks <= 0)
				{
					_potionInFlightSinceTicks = System.Diagnostics.Stopwatch.GetTimestamp();
					return;
				}
				double elapsedSec = (double)(System.Diagnostics.Stopwatch.GetTimestamp() - _potionInFlightSinceTicks) / (double)Math.Max(1L, System.Diagnostics.Stopwatch.Frequency);
				if (elapsedSec < 15.0) return;

				bool hasLive = false;
				try
				{
					if (RunManager.Instance != null && RunManager.Instance.ActionExecutor != null &&
						RunManager.Instance.ActionExecutor.CurrentlyRunningAction is MegaCrit.Sts2.Core.GameActions.UsePotionAction)
					{
						hasLive = true;
					}
				}
				catch { }
				if (!hasLive)
				{
					BattleTraceRecorder.SafePrintErr(string.Format(
						"[AiTeammate][WARN] P2PotionOpInFlightCount stuck={0} for {1:F1}s with no live UsePotionAction -> force reset to 0",
						P2PotionOpInFlightCount, elapsedSec));
					_trackedInFlightPotions.Clear();
					_potionOpInFlightCountByBot.Clear();
					P2PotionOpInFlightCount = 0;
					_potionInFlightSinceTicks = 0;
				}
			}
		}

		public static bool IsP2HandOrUiTransitioning = false;

		public static bool PendingDeferredHandCheckAfterP2 = false;

		public static DateTime HandMismatchStartTime = DateTime.MinValue;

		public static int ConsecutiveHandMismatchFrames = 0;

		public static DateTime P2ResidueStartTime = DateTime.MinValue;

		public static int ConsecutiveP2ResidueFrames = 0;

		public static DateTime BlankHandStartTime = DateTime.MinValue;

		public static int ConsecutiveBlankHandFrames = 0;

		public static string LastHandOwnershipDeferredReason = null;

		public static DateTime LastHandOwnershipDeferredLogTime = DateTime.MinValue;

		public static int LastFullAutoEnsureTurn = -1;

		private static FieldInfo _fieldCurrentCardPlay;

		private static FieldInfo _fieldDraggedHolderIndex;

		private static FieldInfo _fieldHoldersAwaitingQueue;

		private static FieldInfo _fieldSelectedCards;

		public static bool P2FallbackActionExecutedThisTurn = false;

		public static int P2PlanEmptyRecalcCountThisTurn = 0;

		public static bool P2FallbackExecutedThisTurn = false;

		public static bool P2PostFallbackRecalcAttemptedThisTurn = false;

		public static bool P2FallbackExhaustedThisTurn = false;

		public static bool P2PendingEndTurnWakeup = false;

		public static readonly System.Collections.Generic.Dictionary<ulong, int> P2FallbackEndTurnQueuedTurnByBot = new System.Collections.Generic.Dictionary<ulong, int>();

		public static bool P2FallbackEndTurnBlockUsedThisTurn = false;

		public static bool P2ZeroActionProtectionFinalizedThisTurn = false;

		public static bool P2DeployHookMissLoggedThisTurn = false;

		public static readonly System.Collections.Generic.Dictionary<int, int> P2PlayedCardsByTurn = new System.Collections.Generic.Dictionary<int, int>();

		public static int LeakStackDumpCount = 0;

		public static int FullAutoDisabledDumpCount = 0;

		public static bool HasAutonomousEvaluatedThisTurn = false;

		public static DateTime LastDivergenceHealTime = DateTime.MinValue;

		public static int P2PendingChoiceCount = 0;

		private static readonly System.Collections.Generic.Dictionary<ulong, int> _p2PendingChoiceByPlayer = new System.Collections.Generic.Dictionary<ulong, int>();

		private static readonly object _p2PendingChoiceCountLock = new object();

		public static int P1PendingChoiceCount = 0;

		public static bool IsP1GatheringChoice = false;

		public static readonly HashSet<uint> ActiveP1ChoiceIds = new HashSet<uint>();

		public static readonly object P1ChoiceLock = new object();

		public static DateTime LastChoiceReservedTime = DateTime.MinValue;

		public static string LastP1ChoiceCheckLog = null;

		public static DateTime LastP1ChoiceCheckLogTime = DateTime.MinValue;

		public static GameAction CurrentExecutingActionInstance = null;

		public static ulong LastHandledPotionActionId = 0uL;

		public static bool ForcedResolveOnLeaveInProgress = false;

		public static DateTime LastForcedResolveOnLeave = DateTime.MinValue;

		public static DateTime LastDivergenceDeferLogTime = DateTime.MinValue;

		public static int ConsecutiveDivergenceTicks = 0;

		public static int TransientIgnoredCount = 0;

		public static DateTime LastActionExecutedTime = DateTime.MinValue;

		public static DateTime LastTransientLogTime = DateTime.MinValue;

		public static bool HasRetriedEmptyPlanThisTurn = false;

		public static bool HasExecutedActionInDeployment = false;

		public static bool HasEvaluatedThisTurn = false;

		public static string EvaluatedPath = null;

		public static bool DeploySeenThisTurn = false;

		public static bool HoldActive = false;

		public static DateTime HoldStartTime = DateTime.MinValue;

		public static bool PendingP2EndTurn = false;

		public static bool HasReleasedHoldThisTurn = false;

		public static int MidturnReplanCount = 0;

		public static DateTime LastMidturnReplanTime = DateTime.MinValue;

		public static DateTime DeploymentEndTime = DateTime.MinValue;

		public static System.Collections.Generic.Dictionary<uint, int> EnemyTurnStartHp = new System.Collections.Generic.Dictionary<uint, int>();

		public static System.Collections.Generic.Dictionary<uint, string> EnemyTurnStartIntents = new System.Collections.Generic.Dictionary<uint, string>();

		public static string TurnStartIntentsSummary = "intents=[attack×0, non-attack×0]";

		public static bool RawCoordinationEnabled = false;

		public static bool RawWaitEnabled = false;

		public static bool RawHoldEnabled = false;

		public static bool RawMidturnEnabled = false;

		public static bool FixedP1CombatControl = true;

		public static int P2ActionSenderScopeDepth = 0;

		public static bool PendingNativeChoiceContinuation = false;

		public static DateTime NativeChoiceFailureTime = DateTime.MinValue;

		public static bool HasRetriedNativeChoiceRecoveryThisTurn = false;

		public static string P2GreedyTriggerHint = null;

		public static string P2GreedyTriggerLoggedKey = null;

		public static string P2LastSolverEventTag = "none";

		private static readonly object P1RestoreGate = new object();

		private static bool P1RestorePendingAfterP2Scope = false;

		private static bool P1RestoreDeferredQueued = false;

		private static string P1RestorePendingSource = null;

		public static ulong CurrentExecutingActionOwnerNetId = 0uL;

		private static bool _runStartIdentityResetDone = false;

		private static int _runStartRecoverCount = 0;

		private static ulong LastIdentityLogP1 = 0uL;

		private static ulong LastIdentityLogP2 = 0uL;

		private static readonly string[] DebuffCardWhitelist = new string[30]
		{
			"Bash", "Uppercut", "Shockwave", "Clothesline", "Neutralize", "SuckerPunch", "CripplingCloud", "CripplingPoison", "LegSweep", "Terror",
			"Trip", "Blind", "BeamCell", "GoForTheEyes", "CrushJoints", "CrushUnder", "BASH", "UPPERCUT", "SHOCKWAVE", "CLOTHESLINE",
			"NEUTRALIZE", "SUCKER_PUNCH", "CRIPPLING_CLOUD", "LEG_SWEEP", "TERROR", "TRIP", "BLIND", "BEAM_CELL", "GO_FOR_THE_EYES", "CRUSH_JOINTS"
		};

		private static readonly string[] EnemyDebuffWhitelist = new string[31]
		{
			"Bash", "Uppercut", "Shockwave", "Clothesline", "Disarm", "Intimidate", "Lariat", "Neutralize", "SuckerPunch", "LegSweep",
			"CripplingCloud", "BouncingFlask", "NoxiousFumes", "DeadlyPoison", "PoisonedStab", "Catalyst", "CorpseExplosion", "Malaise", "Terror", "BeamCell",
			"GoForTheEyes", "Trip", "Blind", "WaveOfTheHand", "TalkToTheHand", "CrushJoints", "SashWhip", "BowlingForBoulders", "Judgement", "Tantrum",
			"FearNoEvil"
		};

		private static readonly string[] AllyBuffWhitelist = new string[18]
		{
			"BelieveInYou", "TagTeam", "Rally", "Cover", "Cheer", "Teamwork", "ProtectTeammate", "ShareKnowledge", "BattleHymn", "Warcry",
			"BELIEVE_IN_YOU", "TAG_TEAM", "RALLY", "COVER", "CHEER", "TEAMWORK", "PROTECT_TEAMMATE", "SHARE_KNOWLEDGE"
		};

		private static readonly string[] AllyEnergyCardWhitelist = new string[12]
		{
			"BelieveInYou", "TagTeam", "Rally", "Cover", "Cheer", "Teamwork", "BELIEVE_IN_YOU", "TAG_TEAM", "RALLY", "COVER",
			"CHEER", "TEAMWORK"
		};

		public static DateTime LastHandHealTime = DateTime.MinValue;

		public static int ConsecutiveCountMismatchTicks = 0;

		private static bool _isHealingEndTurnButton = false;

		public static DateTime LastEndTurnAnimInUtc = DateTime.MinValue;

		private static DateTime _lastSolverSettingsDiskSync = DateTime.MinValue;

		private static bool _solverSettingsEnforcedLogged = false;

		private static readonly HashSet<string> _solverLogArchivedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		private static bool _wasInCombatForLogArchive = false;

		private static int _combatLogArchivePendingTicks = 0;

		private static bool _watchdogArmedForCombat = false;

		public static bool HoldKillEnabled
		{
			get
			{
				return _holdKillEnabled && !ObserverMode.IsObserverOnlyActive();
			}
			set
			{
				_holdKillEnabled = value;
			}
		}

		public static bool P1InputLockedByOverlap
		{
			get
			{
				return P1InputLockDepth > 0;
			}
		}

		public static bool P2EndTurnEnqueuedThisTurn
		{
			get
			{
				lock (P2EndTurnStateLock)
				{
					return P2EndTurnEnqueuedTurnByBot.Count > 0;
				}
			}
		}

		public static int P2EndTurnEnqueuedCountThisTurn
		{
			get
			{
				lock (P2EndTurnStateLock)
				{
					int num = 0;
					foreach (KeyValuePair<ulong, int> item in P2EndTurnEnqueuedCountByBot)
					{
						num += item.Value;
					}
					return num;
				}
			}
		}

		public static bool P2EndTurnConfirmedThisTurn
		{
			get
			{
				lock (P2EndTurnStateLock)
				{
					return P2EndTurnConfirmedTurnByBot.Count > 0;
				}
			}
		}

		public static bool P2FallbackEndTurnQueuedThisTurn
		{
			get
			{
				lock (P2EndTurnStateLock)
				{
					return P2FallbackEndTurnQueuedTurnByBot.Count > 0;
				}
			}
		}

		public static bool CoordinationEnabled
		{
			get
			{
				return RawCoordinationEnabled && !ObserverMode.IsObserverOnlyActive();
			}
			set
			{
				RawCoordinationEnabled = value;
			}
		}

		public static bool WaitEnabled
		{
			get
			{
				return RawCoordinationEnabled && RawWaitEnabled && !ObserverMode.IsObserverOnlyActive();
			}
			set
			{
				RawWaitEnabled = value;
			}
		}

		public static bool HoldEnabled
		{
			get
			{
				return RawCoordinationEnabled && RawHoldEnabled && !ObserverMode.IsObserverOnlyActive();
			}
			set
			{
				RawHoldEnabled = value;
			}
		}

		public static bool MidturnEnabled
		{
			get
			{
				return RawCoordinationEnabled && RawMidturnEnabled && !ObserverMode.IsObserverOnlyActive();
			}
			set
			{
				RawMidturnEnabled = value;
			}
		}

		public static void ResetHoldKillForCombatEnd(string reason)
		{
			if (_holdKillEnabled)
			{
				_holdKillEnabled = false;
				try
				{
					BattleTraceRecorder.SafePrint("[AiTeammate][Coord] hold-kill auto-reset reason=" + (reason ?? "combat-end"));
				}
				catch
				{
				}
				try
				{
					AiTeammateUiToggleOverlay.UpdateButtons();
				}
				catch
				{
				}
			}
		}

		public static bool ShouldUseMultiBotSerialEngine(bool hasAnyManagedAiBot, bool observerOnlyActive)
		{
			if (observerOnlyActive)
			{
				return false;
			}
			return hasAnyManagedAiBot;
		}

		public static bool ShouldUseMultiBotSerialEngine()
		{
			return ShouldUseMultiBotSerialEngine(HybridRoomRoster.HasAnyManagedAiBot(), ObserverMode.IsObserverOnlyActive());
		}

		public static bool IsPureNativeMode()
		{
			return UseNativeCombatEngine || System.Environment.GetEnvironmentVariable("AITEAMMATE_PURE_NATIVE") == "1" || ShouldUseMultiBotSerialEngine();
		}

		public static bool IsTurnBootstrapSource(string source)
		{
			if (string.IsNullOrEmpty(source))
			{
				return false;
			}
			int result;
			switch (source)
			{
			default:
				result = (source.StartsWith("p2-turn-bootstrap") ? 1 : 0);
				break;
			case "auto-end-turn-next-playable":
			case "auto-end-turn-all-vakuu-no-cards":
			case "auto-end-turn-fallback":
			case "no-playable-cards":
			case "wakuu-no-playable-cards-tick":
			case "wakuu-autoplay-loop":
				result = 1;
				break;
			}
			return (byte)result != 0;
		}

		public static bool IsPerBotEndTurnRegisteredForRound(ulong netId, int round, System.Collections.Generic.Dictionary<ulong, int> map)
		{
			if (netId == 0 || map == null)
			{
				return false;
			}
			lock (P2EndTurnStateLock)
			{
				int value;
				return map.TryGetValue(netId, out value) && value == round;
			}
		}

		public static bool IsP2EndTurnEnqueuedForRound(ulong netId, int round)
		{
			return IsPerBotEndTurnRegisteredForRound(netId, round, P2EndTurnEnqueuedTurnByBot);
		}

		public static bool IsP2EndTurnSeenForRound(ulong netId, int round)
		{
			return IsPerBotEndTurnRegisteredForRound(netId, round, P2EndTurnSeenTurnByBot);
		}

		public static bool IsP2TurnConfirmedForRound(ulong netId, int round)
		{
			return IsPerBotEndTurnRegisteredForRound(netId, round, P2EndTurnConfirmedTurnByBot);
		}

		public static int GetP2EndTurnEnqueuedCountForRound(ulong netId, int round)
		{
			if (netId == 0)
			{
				return 0;
			}
			lock (P2EndTurnStateLock)
			{
				int value;
				return (round > 0 && P2EndTurnEnqueuedCountByBot.TryGetValue(netId, out value) && IsP2EndTurnEnqueuedForRound(netId, round)) ? value : 0;
			}
		}

		public static int GetP2EndTurnRetryCountForRound(ulong netId, int round)
		{
			if (netId == 0)
			{
				return 0;
			}
			lock (P2EndTurnStateLock)
			{
				int value;
				return P2EndTurnRetryCountByBot.TryGetValue(netId, out value) ? value : 0;
			}
		}

		public static bool IsP2EndTurnFailedOpenForRound(ulong netId, int round)
		{
			return IsPerBotEndTurnRegisteredForRound(netId, round, P2EndTurnFailedOpenTurnByBot);
		}

		public static bool TryRegisterP2EndTurnForRound(ulong netId, int round, string caller, out string reason, bool isRetry = false)
		{
			reason = "registered";
			if (netId == 0 || round <= 0)
			{
				reason = "invalid-owner-or-round";
				return false;
			}
			lock (P2EndTurnStateLock)
			{
				int value;
				if (!isRetry && P2EndTurnEnqueuedTurnByBot.TryGetValue(netId, out value) && value == round)
				{
					reason = "already-enqueued";
					return false;
				}
				P2EndTurnEnqueuedTurnByBot[netId] = round;
				int value2;
				P2EndTurnEnqueuedCountByBot.TryGetValue(netId, out value2);
				P2EndTurnEnqueuedCountByBot[netId] = value2 + 1;
				P2EndTurnSeenTurnByBot[netId] = round;
				P2EndTurnEnqueuedKeys.Add(GetP2EndTurnKey(round, netId));
				return true;
			}
		}

		public static void MarkP2EndTurnSeenForRound(ulong netId, int round)
		{
			if (netId == 0 || round <= 0)
			{
				return;
			}
			lock (P2EndTurnStateLock)
			{
				P2EndTurnSeenTurnByBot[netId] = round;
			}
		}

		public static void MarkP2TurnConfirmedForRound(ulong netId, int round)
		{
			if (netId == 0 || round <= 0)
			{
				return;
			}
			lock (P2EndTurnStateLock)
			{
				P2EndTurnConfirmedTurnByBot[netId] = round;
			}
		}

		public static void IncrementP2EndTurnRetryForRound(ulong netId, int round)
		{
			if (netId == 0 || round <= 0)
			{
				return;
			}
			lock (P2EndTurnStateLock)
			{
				int value;
				P2EndTurnRetryCountByBot.TryGetValue(netId, out value);
				P2EndTurnRetryCountByBot[netId] = value + 1;
			}
		}

		public static void MarkP2EndTurnFailedOpenForRound(ulong netId, int round)
		{
			if (netId == 0 || round <= 0)
			{
				return;
			}
			lock (P2EndTurnStateLock)
			{
				P2EndTurnFailedOpenTurnByBot[netId] = round;
			}
		}

		public static void ClearPerBotEndTurnStateForBot(ulong netId, string source)
		{
			if (netId == 0)
			{
				return;
			}
			lock (P2EndTurnStateLock)
			{
				P2EndTurnEnqueuedTurnByBot.Remove(netId);
				P2EndTurnEnqueuedCountByBot.Remove(netId);
				P2EndTurnSeenTurnByBot.Remove(netId);
				P2EndTurnConfirmedTurnByBot.Remove(netId);
				P2EndTurnRetryCountByBot.Remove(netId);
				P2EndTurnFailedOpenTurnByBot.Remove(netId);
				P2FallbackEndTurnQueuedTurnByBot.Remove(netId);
				List<string> list = new List<string>();
				foreach (string p2EndTurnEnqueuedKey in P2EndTurnEnqueuedKeys)
				{
					if (p2EndTurnEnqueuedKey.EndsWith(":owner=" + netId, StringComparison.Ordinal))
					{
						list.Add(p2EndTurnEnqueuedKey);
					}
				}
				for (int i = 0; i < list.Count; i++)
				{
					P2EndTurnEnqueuedKeys.Remove(list[i]);
				}
			}
		}

		private static readonly HashSet<string> _hybridEndTurnSentKeys = new HashSet<string>();

		public static bool TryReserveHybridEndTurnKey(int combatGen, int roundNumber, ulong botNetId, bool isRetry)
		{
			string key = combatGen + ":" + roundNumber + ":" + botNetId;
			lock (P2EndTurnStateLock)
			{
				if (isRetry)
				{
					_hybridEndTurnSentKeys.Add(key);
					return true;
				}
				return _hybridEndTurnSentKeys.Add(key);
			}
		}

		public static void InvalidateHybridEndTurnKey(int combatGen, int roundNumber, ulong botNetId)
		{
			string key = combatGen + ":" + roundNumber + ":" + botNetId;
			lock (P2EndTurnStateLock)
			{
				_hybridEndTurnSentKeys.Remove(key);
			}
		}

		public static void ClearPerBotEndTurnState(string source)
		{
			lock (P2EndTurnStateLock)
			{
				_hybridEndTurnSentKeys.Clear();
				P2EndTurnEnqueuedTurnByBot.Clear();
				P2EndTurnEnqueuedCountByBot.Clear();
				P2EndTurnSeenTurnByBot.Clear();
				P2EndTurnConfirmedTurnByBot.Clear();
				P2EndTurnRetryCountByBot.Clear();
				P2EndTurnFailedOpenTurnByBot.Clear();
				P2FallbackEndTurnQueuedTurnByBot.Clear();
				P2EndTurnEnqueuedKeys.Clear();
			}
		}

		public static string GetCurrentCombatPhaseString()
		{
			try
			{
				CombatManager instance = CombatManager.Instance;
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				if (combatState == null)
				{
					return "null-state";
				}
				object obj = GetMemberValue(combatState, "CombatPhase") ?? GetMemberValue(combatState, "Phase") ?? GetMemberValue(instance, "Phase");
				return (obj != null) ? obj.ToString() : "unknown";
			}
			catch
			{
				return "unknown";
			}
		}

		public static bool GetPlayerReadyToEndTurn(Player p)
		{
			try
			{
				CombatManager instance = CombatManager.Instance;
				return instance != null && p != null && instance.IsPlayerReadyToEndTurn(p);
			}
			catch
			{
				return false;
			}
		}

		public static bool IsP2TurnSettled()
		{
			Player player = FlowCoordinator.GetPlayer2();
			return IsP2TurnSettledForBot(player);
		}

		public static bool IsP2TurnSettledForBot(Player bot)
		{
			try
			{
				if (bot == null)
				{
					return false;
				}
				int round = ((TurnNumber <= 0) ? 1 : TurnNumber);
				if (IsP2TurnConfirmedForRound(bot.NetId, round))
				{
					return true;
				}
				return GetPlayerReadyToEndTurn(bot);
			}
			catch
			{
				return false;
			}
		}

		public static void ExecuteFixedP1UiRestore(string phase, string source)
		{
			try
			{
				if (VerboseHotPathLogs)
				{
					GD.Print(string.Format("[AiTeammate][Coord] fixed-p1-ui-restore phase={0} source={1}", phase ?? "unknown", source ?? "unknown"));
				}
				TurnFlowPatches.RestorePlayer1ControlIfActive("wakuu-p1-restore-fixed:" + source);
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] ExecuteFixedP1UiRestore error: " + ex);
			}
		}

		public static void LogTerminalCombatFinalized(string reason)
		{
			IsTerminalCombatFinalized = true;
			ResetHoldKillForCombatEnd(reason ?? "terminal-combat-finalized");
			if (!HasLoggedTerminalCombatFinalized)
			{
				HasLoggedTerminalCombatFinalized = true;
				GD.Print(string.Format("[AiTeammate][Coord] terminal-combat-finalized reason={0}", reason ?? "all-players-dead"));
			}
		}

		public static void ClearTerminalCombatFinalized(string reason)
		{
			bool isTerminalCombatFinalized = IsTerminalCombatFinalized;
			IsTerminalCombatFinalized = false;
			HasLoggedTerminalCombatFinalized = false;
			if (isTerminalCombatFinalized)
			{
				BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] terminal-combat-self-healed reason={0}", reason ?? "unknown"));
			}
		}

		public static bool ShouldFinalizeAllPlayersDead(bool cmInProgress, bool cmOverOrEnding, bool anyLivingPlayer, bool allResolvedPlayersDead)
		{
			if (anyLivingPlayer)
			{
				return false;
			}
			if (!allResolvedPlayersDead)
			{
				return false;
			}
			if ((!cmInProgress || cmOverOrEnding) && !cmOverOrEnding)
			{
				return false;
			}
			return true;
		}

		public static bool EvaluateAllPlayersDead(IList<Player> players, bool cmInProgress, bool cmOverOrEnding, out bool p1Dead, out bool p2Dead)
		{
			p1Dead = false;
			p2Dead = false;
			if (players == null || players.Count == 0)
			{
				return false;
			}
			int num = 0;
			bool anyLivingPlayer = false;
			bool allResolvedPlayersDead = true;
			for (int i = 0; i < players.Count; i++)
			{
				Player player = players[i];
				bool flag = false;
				if (player != null && player.Creature != null)
				{
					num++;
					flag = !player.Creature.IsAlive && player.Creature.CurrentHp <= 0;
					if (player.Creature.IsAlive && player.Creature.CurrentHp > 0)
					{
						anyLivingPlayer = true;
					}
				}
				if (!flag)
				{
					allResolvedPlayersDead = false;
				}
				if (i == 0)
				{
					p1Dead = flag;
				}
				if (i == players.Count - 1)
				{
					p2Dead = flag;
				}
			}
			if (num == 0)
			{
				return false;
			}
			return ShouldFinalizeAllPlayersDead(cmInProgress, cmOverOrEnding, anyLivingPlayer, allResolvedPlayersDead);
		}

		public static bool ShouldSelfHealTerminalCombat(bool isTerminalFinalized, bool cmInProgress, bool cmOverOrEnding, bool inPlayPhase, bool anyPlayerAlive)
		{
			if (!isTerminalFinalized)
			{
				return false;
			}
			if (!anyPlayerAlive)
			{
				return false;
			}
			if (!cmInProgress)
			{
				return false;
			}
			if (cmOverOrEnding)
			{
				return false;
			}
			return inPlayPhase;
		}

		public static bool AreAllPlayersDead(out bool p1Dead, out bool p2Dead)
		{
			p1Dead = false;
			p2Dead = false;
			try
			{
				CombatManager instance = CombatManager.Instance;
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				List<Player> list = new List<Player>();
				if (combatState != null && combatState.Players != null && combatState.Players.Count > 0)
				{
					for (int i = 0; i < combatState.Players.Count; i++)
					{
						list.Add(combatState.Players[i]);
					}
				}
				try
				{
					IRunState runState = FlowCoordinator.GetRunState();
					if (runState != null && runState.Players != null)
					{
						for (int i = 0; i < runState.Players.Count; i++)
						{
							Player player = runState.Players[i];
							if (player == null)
							{
								continue;
							}
							bool flag = false;
							for (int j = 0; j < list.Count; j++)
							{
								if (list[j] != null && list[j].NetId == player.NetId)
								{
									flag = true;
									break;
								}
							}
							if (!flag)
							{
								list.Add(player);
							}
						}
					}
				}
				catch
				{
				}
				if (list.Count == 0)
				{
					Player player2 = null;
					Player player3 = null;
					try
					{
						player2 = FlowCoordinator.GetPlayer1();
					}
					catch
					{
					}
					try
					{
						player3 = FlowCoordinator.GetPlayer2();
					}
					catch
					{
					}
					if (player2 != null)
					{
						list.Add(player2);
					}
					if (player3 != null && (player2 == null || player3.NetId != player2.NetId))
					{
						list.Add(player3);
					}
				}
				if (list.Count == 0)
				{
					return false;
				}
				bool cmInProgress = instance != null && instance.IsInProgress;
				bool cmOverOrEnding = instance != null && instance.IsOverOrEnding;
				return EvaluateAllPlayersDead(list, cmInProgress, cmOverOrEnding, out p1Dead, out p2Dead);
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] AreAllPlayersDead exception: " + ex);
				return false;
			}
		}

		public static bool AreAllPlayersDead()
		{
			bool p1Dead;
			bool p2Dead;
			return AreAllPlayersDead(out p1Dead, out p2Dead);
		}

		public static bool AnyPlayerAlive()
		{
			try
			{
				CombatManager instance = CombatManager.Instance;
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				if (combatState != null && combatState.Players != null)
				{
					for (int i = 0; i < combatState.Players.Count; i++)
					{
						Player player = combatState.Players[i];
						if (player != null && player.Creature != null && player.Creature.IsAlive && player.Creature.CurrentHp > 0)
						{
							return true;
						}
					}
				}
				try
				{
					IRunState runState = FlowCoordinator.GetRunState();
					if (runState != null && runState.Players != null)
					{
						for (int i = 0; i < runState.Players.Count; i++)
						{
							Player player = runState.Players[i];
							if (player != null && player.Creature != null && player.Creature.IsAlive && player.Creature.CurrentHp > 0)
							{
								return true;
							}
						}
					}
				}
				catch
				{
				}
				Player player2 = null;
				Player player3 = null;
				try
				{
					player2 = FlowCoordinator.GetPlayer1();
				}
				catch
				{
				}
				try
				{
					player3 = FlowCoordinator.GetPlayer2();
				}
				catch
				{
				}
				if (player2 != null && player2.Creature != null && player2.Creature.IsAlive && player2.Creature.CurrentHp > 0)
				{
					return true;
				}
				if (player3 != null && player3.Creature != null && player3.Creature.IsAlive && player3.Creature.CurrentHp > 0)
				{
					return true;
				}
				return false;
			}
			catch
			{
				return true;
			}
		}

		public static bool IsInP2HandDeferredPeriod(out string reason)
		{
			reason = null;
			NPlayerHand instance = NPlayerHand.Instance;
			if (instance != null && IsPlayer1HandBusy(instance))
			{
				reason = "p1-card-play-in-progress";
				return true;
			}
			if (P2ActionSenderScopeDepth > 0)
			{
				reason = "scope-depth";
				return true;
			}
			if (CurrentExecutingActionOwnerNetId != 0 && IsP2Target(CurrentExecutingActionOwnerNetId))
			{
				reason = "executing-action-p2";
				return true;
			}
			if (P2PendingChoiceCount > 0 || FlowCoordinator.IsSubPageManualInteracting)
			{
				reason = "p2-player-choice";
				return true;
			}
			if (P2CardPileOpInFlightCount > 0)
			{
				reason = "cardpile-op-in-flight";
				return true;
			}
			if (P2PotionOpInFlightCount > 0)
			{
				reason = "potion-op-in-flight";
				return true;
			}
			if (IsP2HandOrUiTransitioning || P1RestorePendingAfterP2Scope || P1RestoreDeferredQueued)
			{
				reason = "p2-ui-transitioning";
				return true;
			}
			return false;
		}

		public static string ComputeP1ModelHandFingerprint(Player p1)
		{
			if (p1 == null)
			{
				return "none";
			}
			try
			{
				CardPile pile = PileType.Hand.GetPile(p1);
				if (pile == null || pile.Cards == null || pile.Cards.Count == 0)
				{
					return "empty";
				}
				List<string> list = new List<string>();
				for (int i = 0; i < pile.Cards.Count; i++)
				{
					CardModel cardModel = pile.Cards[i];
					if (cardModel != null)
					{
						list.Add(cardModel.Id.ToString());
					}
				}
				list.Sort();
				return string.Join(",", list.ToArray());
			}
			catch
			{
				return "error";
			}
		}

		public static string ComputeUiHolderFingerprint(NPlayerHand hand)
		{
			if (hand == null)
			{
				return "none";
			}
			try
			{
				IReadOnlyList<NHandCardHolder> activeHolders = hand.ActiveHolders;
				if (activeHolders == null || activeHolders.Count == 0)
				{
					return "empty";
				}
				List<string> list = new List<string>();
				for (int i = 0; i < activeHolders.Count; i++)
				{
					NHandCardHolder nHandCardHolder = activeHolders[i];
					if (nHandCardHolder != null && nHandCardHolder.CardModel != null && nHandCardHolder.CardModel.Owner != null && !IsP2Target(nHandCardHolder.CardModel.Owner.NetId))
					{
						list.Add(nHandCardHolder.CardModel.Id.ToString());
					}
				}
				list.Sort();
				return string.Join(",", list.ToArray());
			}
			catch
			{
				return "error";
			}
		}

		private static PropertyInfo _propHandHasDraggedHolder;
		private static PropertyInfo _propHandCurrentMode;
		private static FieldInfo _fieldHandDraggedHolder;
		private static FieldInfo _fieldHandPlayer;
		private static PropertyInfo _propHandPlayer;
		private static bool _handReflectionInit = false;

		private static void EnsureHandReflectionCached(Type handType)
		{
			if (_handReflectionInit || handType == null) return;
			_handReflectionInit = true;
			_propHandHasDraggedHolder = handType.GetProperty("HasDraggedHolder", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			_propHandCurrentMode = handType.GetProperty("CurrentMode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			_fieldHandDraggedHolder = AccessTools.Field(handType, "_draggedHolder");
			_fieldHandPlayer = AccessTools.Field(handType, "_player");
			_propHandPlayer = handType.GetProperty("Player", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		}

		public static bool ShouldAllowCancelAllCardPlayOnRebind(bool isMobilePlatform, bool isHandBusy, bool handConfirmedBoundToBot)
		{
			if (isHandBusy) return false;
			if (isMobilePlatform) return false;
			if (!handConfirmedBoundToBot) return false;
			return true;
		}

		private static bool IsHandConfirmedBoundToBot(NPlayerHand hand)
		{
			if (hand == null) return false;
			try
			{
				EnsureHandReflectionCached(hand.GetType());
				Player bound = null;
				if (_fieldHandPlayer != null)
				{
					bound = _fieldHandPlayer.GetValue(hand) as Player;
				}
				if (bound == null && _propHandPlayer != null)
				{
					bound = _propHandPlayer.GetValue(hand, null) as Player;
				}
				if (bound != null && LocalSquadManager5_209.IsAiBot(bound))
				{
					return true;
				}
			}
			catch { }
			return false;
		}

		public static bool IsPlayer1HandBusy(NPlayerHand hand)
		{
			if (hand == null)
			{
				return false;
			}
			try
			{
				EnsureHandReflectionCached(hand.GetType());
				if (hand.InCardPlay)
				{
					return true;
				}
				if (hand.IsInCardSelection)
				{
					return true;
				}
				if (_propHandHasDraggedHolder != null)
				{
					object value = _propHandHasDraggedHolder.GetValue(hand, null);
					if (value is bool && (bool)value)
					{
						return true;
					}
				}
				if (_fieldHandDraggedHolder != null && _fieldHandDraggedHolder.GetValue(hand) != null)
				{
					return true;
				}
				if (_fieldCurrentCardPlay == null)
				{
					_fieldCurrentCardPlay = AccessTools.Field(hand.GetType(), "_currentCardPlay");
				}
				if (_fieldCurrentCardPlay != null && _fieldCurrentCardPlay.GetValue(hand) != null)
				{
					return true;
				}
				if (_fieldDraggedHolderIndex == null)
				{
					_fieldDraggedHolderIndex = AccessTools.Field(hand.GetType(), "_draggedHolderIndex");
				}
				if (_fieldDraggedHolderIndex != null)
				{
					object value2 = _fieldDraggedHolderIndex.GetValue(hand);
					if (value2 is int && (int)value2 >= 0)
					{
						return true;
					}
				}
				if (_fieldHoldersAwaitingQueue == null)
				{
					_fieldHoldersAwaitingQueue = AccessTools.Field(hand.GetType(), "_holdersAwaitingQueue");
				}
				if (_fieldHoldersAwaitingQueue != null)
				{
					ICollection collection = _fieldHoldersAwaitingQueue.GetValue(hand) as ICollection;
					if (collection != null && collection.Count > 0)
					{
						return true;
					}
				}
				if (_fieldSelectedCards == null)
				{
					_fieldSelectedCards = AccessTools.Field(hand.GetType(), "_selectedCards");
				}
				if (_fieldSelectedCards != null)
				{
					ICollection collection2 = _fieldSelectedCards.GetValue(hand) as ICollection;
					if (collection2 != null && collection2.Count > 0)
					{
						return true;
					}
				}
				if (_propHandCurrentMode != null)
				{
					object value3 = _propHandCurrentMode.GetValue(hand, null);
					if (value3 != null)
					{
						string text = value3.ToString();
						if (text == "SimpleSelect" || text == "UpgradeSelect")
						{
							return true;
						}
					}
				}
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] IsPlayer1HandBusy exception: " + ex.Message);
			}
			return false;
		}

		public static int GetActionQueueCount(ulong ownerId)
		{
			try
			{
				if (RunManager.Instance != null && RunManager.Instance.ActionQueueSet != null)
				{
					ActionQueueSet actionQueueSet = RunManager.Instance.ActionQueueSet;
					if (!_actionQueueSetLookupDone)
					{
						_fieldActionQueueSetActionQueues = AccessTools.Field(actionQueueSet.GetType(), "_actionQueues");
						_actionQueueSetLookupDone = true;
					}
					FieldInfo fieldInfo = _fieldActionQueueSetActionQueues;
					if (fieldInfo != null)
					{
						IList list = fieldInfo.GetValue(actionQueueSet) as IList;
						if (list != null)
						{
							foreach (object item in list)
							{
								if (item == null)
								{
									continue;
								}
								Type itemType = item.GetType();
								if (_cachedActionQueueEntryType != itemType)
								{
									_fieldActionQueueOwnerId = AccessTools.Field(itemType, "ownerId");
									_fieldActionQueueActions = AccessTools.Field(itemType, "actions");
									_cachedActionQueueEntryType = itemType;
								}
								FieldInfo fieldInfo2 = _fieldActionQueueOwnerId;
								FieldInfo fieldInfo3 = _fieldActionQueueActions;
								if (fieldInfo2 != null && fieldInfo3 != null)
								{
									ulong num = (ulong)fieldInfo2.GetValue(item);
									if (num == ownerId)
									{
										IList list2 = fieldInfo3.GetValue(item) as IList;
										return (list2 != null) ? list2.Count : 0;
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
			return 0;
		}

		public static string GetSolverUiToggleStatus()
		{
			try
			{
				object cachedSolverController = CachedSolverController;
				if (cachedSolverController != null)
				{
					bool flag = false;
					PropertyInfo propertyInfo = AccessTools.Property(cachedSolverController.GetType(), "SolverDisabled");
					if (propertyInfo != null)
					{
						flag = (bool)propertyInfo.GetValue(cachedSolverController, null);
					}
					bool flag2 = true;
					PropertyInfo propertyInfo2 = AccessTools.Property(cachedSolverController.GetType(), "AutomaticCalculationEnabled");
					if (propertyInfo2 != null)
					{
						flag2 = (bool)propertyInfo2.GetValue(cachedSolverController, null);
					}
					return string.Format("solverEnabled={0},autoCalc={1}", !flag, flag2);
				}
			}
			catch
			{
			}
			return "unknown";
		}

		public static string GetSolverSessionStatus()
		{
			try
			{
				object cachedSolverController = CachedSolverController;
				if (cachedSolverController != null)
				{
					FieldInfo fieldInfo = AccessTools.Field(cachedSolverController.GetType(), "_combat");
					object obj = ((fieldInfo != null) ? fieldInfo.GetValue(cachedSolverController) : null);
					return (obj != null) ? "active" : "none";
				}
			}
			catch
			{
			}
			return "unknown";
		}

		public static string GetSolverSearchStatus()
		{
			try
			{
				object cachedSolverController = CachedSolverController;
				if (cachedSolverController != null)
				{
					PropertyInfo propertyInfo = AccessTools.Property(cachedSolverController.GetType(), "IsSearching");
					if (propertyInfo != null && (bool)propertyInfo.GetValue(cachedSolverController, null))
					{
						return "searching";
					}
					FieldInfo fieldInfo = AccessTools.Field(cachedSolverController.GetType(), "_search");
					object obj = ((fieldInfo != null) ? fieldInfo.GetValue(cachedSolverController) : null);
					if (obj != null)
					{
						PropertyInfo propertyInfo2 = AccessTools.Property(obj.GetType(), "WorkerCompletion");
						Task task = ((propertyInfo2 != null) ? (propertyInfo2.GetValue(obj, null) as Task) : null);
						if (task != null)
						{
							return task.Status.ToString();
						}
						return "active";
					}
					return "idle";
				}
			}
			catch
			{
			}
			return "unknown";
		}

		public static string GetSolverDeploymentStatus()
		{
			try
			{
				object cachedSolverController = CachedSolverController;
				if (cachedSolverController != null)
				{
					PropertyInfo propertyInfo = AccessTools.Property(cachedSolverController.GetType(), "IsDeploying");
					if (propertyInfo != null && (bool)propertyInfo.GetValue(cachedSolverController, null))
					{
						return "deploying";
					}
					FieldInfo fieldInfo = AccessTools.Field(cachedSolverController.GetType(), "_deployment");
					object obj = ((fieldInfo != null) ? fieldInfo.GetValue(cachedSolverController) : null);
					if (obj != null)
					{
						PropertyInfo propertyInfo2 = AccessTools.Property(obj.GetType(), "Operation");
						Task task = ((propertyInfo2 != null) ? (propertyInfo2.GetValue(obj, null) as Task) : null);
						if (task != null)
						{
							return task.Status.ToString();
						}
						return "active";
					}
					return "idle";
				}
			}
			catch
			{
			}
			return "unknown";
		}

		public static bool IsP2FallbackEndTurnQueuedForRound(ulong netId, int round)
		{
			return IsPerBotEndTurnRegisteredForRound(netId, round, P2FallbackEndTurnQueuedTurnByBot);
		}

		public static void MarkP2FallbackEndTurnQueuedForRound(ulong netId, int round)
		{
			if (netId == 0 || round <= 0)
			{
				return;
			}
			lock (P2EndTurnStateLock)
			{
				P2FallbackEndTurnQueuedTurnByBot[netId] = round;
			}
		}

		public static void RegisterP1Choice(uint choiceId, string source)
		{
			lock (P1ChoiceLock)
			{
				ActiveP1ChoiceIds.Add(choiceId);
				P1PendingChoiceCount = ActiveP1ChoiceIds.Count;
				IsP1GatheringChoice = ActiveP1ChoiceIds.Count > 0;
				LastChoiceReservedTime = DateTime.UtcNow;
			}
			GD.Print(string.Format("[AiTeammate][Coord] p1-choice-reserved choiceId={0} activeCount={1} source={2}", choiceId, P1PendingChoiceCount, source ?? "unknown"));
		}

		public static bool ReleaseP1Choice(uint choiceId, string reason)
		{
			bool flag = false;
			int num = 0;
			lock (P1ChoiceLock)
			{
				flag = ActiveP1ChoiceIds.Remove(choiceId);
				P1PendingChoiceCount = ActiveP1ChoiceIds.Count;
				IsP1GatheringChoice = ActiveP1ChoiceIds.Count > 0;
				num = P1PendingChoiceCount;
			}
			if (flag)
			{
				GD.Print(string.Format("[AiTeammate][Coord] p1-choice-released choiceId={0} reason={1} remaining={2}", choiceId, reason ?? "unknown", num));
				if (num == 0)
				{
					Callable.From(delegate
					{
						OnPlayer1ChoiceCompletedWakeup();
					}).CallDeferred();
				}
			}
			return flag;
		}

		public static void ClearAllP1Choices(string reason)
		{
			int num = 0;
			lock (P1ChoiceLock)
			{
				num = ActiveP1ChoiceIds.Count;
				ActiveP1ChoiceIds.Clear();
				P1PendingChoiceCount = 0;
				IsP1GatheringChoice = false;
			}
			if (num > 0)
			{
				GD.Print(string.Format("[AiTeammate][Coord] p1-choices-cleared count={0} reason={1}", num, reason ?? "unknown"));
				Callable.From(delegate
				{
					OnPlayer1ChoiceCompletedWakeup();
				}).CallDeferred();
			}
		}

		public static bool HasActiveP1ChoiceOverlay(out string screenName)
		{
			screenName = "none";
			try
			{
				if (NOverlayStack.Instance != null)
				{
					FieldInfo fieldInfo = AccessTools.Field(typeof(NOverlayStack), "_overlays");
					IList list = ((fieldInfo != null) ? (fieldInfo.GetValue(NOverlayStack.Instance) as IList) : null);
					if (list != null && list.Count > 0)
					{
						ulong player1NetId = GetPlayer1NetId();
						ulong player2NetId = GetPlayer2NetId();
						for (int num = list.Count - 1; num >= 0; num--)
						{
							object obj = list[num];
							if (obj == null || ChoiceSuppressionPatches.IsTerminalGameOverScreen(obj))
							{
								continue;
							}
							Player player = ChoiceSuppressionPatches.ExtractScreenOwner(obj);
							if (player != null)
							{
								if (player.NetId == player1NetId || IsPlayer1(player))
								{
									screenName = obj.GetType().Name;
									return true;
								}
								if (player.NetId == player2NetId || IsPlayer2(player))
								{
									continue;
								}
							}
							string name = obj.GetType().Name;
							if (name.IndexOf("Choice", StringComparison.OrdinalIgnoreCase) < 0 && name.IndexOf("CardSelect", StringComparison.OrdinalIgnoreCase) < 0 && name.IndexOf("Reward", StringComparison.OrdinalIgnoreCase) < 0 && name.IndexOf("Choose", StringComparison.OrdinalIgnoreCase) < 0)
							{
								continue;
							}
							screenName = name;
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

		public static bool GuardPendingChoicesBeforeLeave(string reason)
		{
			if (ForcedResolveOnLeaveInProgress)
			{
				return true;
			}
			try
			{
				// M2.12 T4.1: cover EVERY managed bot (P2/P3/P4). The P2-only version let a 4-player
				// local squad leave the room with P3/P4 choices still pending -> room transition hang.
				MegaCrit.Sts2.Core.Runs.IRunState runState = FlowCoordinator.GetRunState();
				Player legacyPlayer2 = FlowCoordinator.GetPlayer2();
				List<Player> bots = LocalSquadManager5_209.GetManagedBotPlayers(runState);
				if (bots.Count == 0)
				{
					if (legacyPlayer2 == null)
					{
						return true;
					}
					bots.Add(legacyPlayer2);
				}
				bool pending = P2PendingChoiceCount > 0;
				if (!pending)
				{
					for (int i = 0; i < bots.Count; i++)
					{
						if (bots[i] != null && FlowCoordinator.HasPendingP2Choice(bots[i]))
						{
							pending = true;
							break;
						}
					}
				}
				if (!pending)
				{
					return true;
				}
				ForcedResolveOnLeaveInProgress = true;
				LastForcedResolveOnLeave = DateTime.UtcNow;
				GD.Print(string.Format("[AiTeammate][Flow] forced-resolve-on-leave begin reason={0} pendingChoice={1} bots={2}", reason ?? "unknown", P2PendingChoiceCount, bots.Count));
				bool flag = FlowCoordinator.ResolveAllPendingP2Choices("forced-resolve-on-leave:" + (reason ?? "unknown"));
				if (flag)
				{
					P2PendingChoiceCount = 0;
				}
				GD.Print(string.Format("[AiTeammate][Flow] forced-resolve-on-leave {0} reason={1}", flag ? "resolved" : "fail-open", reason ?? "unknown"));
				return true;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Flow] forced-resolve-on-leave exception: " + ex);
				return true;
			}
			finally
			{
				ForcedResolveOnLeaveInProgress = false;
			}
		}

		public static bool IsPlayer1InChoiceScreen()
		{
			bool flag = false;
			bool flag2 = false;
			bool flag3 = !IsPlayer1Dead();
			int num = 0;
			bool flag4 = false;
			string text = "";
			string screenName = "none";
			try
			{
				if (!flag3)
				{
					ClearAllP1Choices("p1-dead");
					flag = false;
				}
				else
				{
					ulong player1NetId = GetPlayer1NetId();
					if (player1NetId != 0 && RunManager.Instance != null && RunManager.Instance.ActionQueueSet != null)
					{
						flag4 = RunManager.Instance.ActionQueueSet.ActionQueueIsPaused(player1NetId);
					}
					bool flag5 = HasActiveP1ChoiceOverlay(out screenName);
					CombatManager instance = CombatManager.Instance;
					Player player = FlowCoordinator.GetPlayer1();
					if (instance != null && player != null)
					{
						flag2 = instance.IsPlayerReadyToEndTurn(player);
					}
					uint[] array;
					lock (P1ChoiceLock)
					{
						array = new uint[ActiveP1ChoiceIds.Count];
						ActiveP1ChoiceIds.CopyTo(array);
						num = array.Length;
					}
					string[] array2 = new string[array.Length];
					for (int i = 0; i < array.Length; i++)
					{
						array2[i] = array[i].ToString();
					}
					text = string.Join(",", array2);
					bool flag6 = (DateTime.UtcNow - LastChoiceReservedTime).TotalSeconds < 1.0 && !flag2;
					if (flag4 || flag5)
					{
						flag = true;
					}
					else if (num > 0 && flag6)
					{
						flag = true;
					}
					else
					{
						if (num > 0)
						{
							ClearAllP1Choices("stale-no-queue-pause-no-overlay");
							num = 0;
							text = "";
						}
						flag = false;
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] IsPlayer1InChoiceScreen exception: " + ex);
			}
			string text2 = string.Format("[AiTeammate][Coord] p1-choice-check choice-active={0} p1-ready={1} p1-alive={2} choiceCount={3} queuePaused={4} activeIds=[{5}] screen={6}", flag, flag2, flag3, num, flag4, text, screenName);
			DateTime utcNow = DateTime.UtcNow;
			if (text2 != LastP1ChoiceCheckLog || (utcNow - LastP1ChoiceCheckLogTime).TotalMilliseconds >= 500.0)
			{
				LastP1ChoiceCheckLog = text2;
				LastP1ChoiceCheckLogTime = utcNow;
				GD.Print(text2);
			}
			return flag;
		}

		public static void OnPlayer1ChoiceCompletedWakeup()
		{
			try
			{
				if (!IsInCombat() || !IsPlayPhase())
				{
					return;
				}
				Player player = FlowCoordinator.GetPlayer2();
				CombatManager instance = CombatManager.Instance;
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				if (player == null || combatState == null)
				{
					return;
				}
				GD.Print("[AiTeammate][Coord] p1-choice-completed-wakeup owner=P2");
				if (P2PendingEndTurnWakeup)
				{
					P2PendingEndTurnWakeup = false;
					GD.Print("[AiTeammate][Coord] p1-choice-completed-wakeup: waking up P2 finish-up flow");
					EnqueueP2EndTurn(player);
					return;
				}
				bool hasAttack;
				bool flag = P2HasUsableCard(player, out hasAttack);
				int num = ((player.PlayerCombatState != null) ? player.PlayerCombatState.Energy : 0);
				int p2QueuePlayCardCount = GetP2QueuePlayCardCount(player.NetId);
				if (flag && p2QueuePlayCardCount == 0 && !IsPlayer2ActionInFlight() && !IsSolverSearching() && !IsSolverDeploying() && !IsDeploying)
				{
					GD.Print(string.Format("[AiTeammate][Coord] p1-choice-completed-wakeup: kicking solver recalculation hand={0} energy={1}", GetPlayerHandCardCount(player), num));
					KickSolverRecalculation(combatState, "p1-choice-completed");
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] OnPlayer1ChoiceCompletedWakeup error: " + ex);
			}
		}

		public static bool ShouldFireIndependentLifeline(DateTime now, DateTime armedAt, DateTime lastHeartbeat, bool searchWatchArmed, out string reason)
		{
			reason = null;
			if (armedAt != DateTime.MinValue && (now - armedAt).TotalSeconds >= 20.0)
			{
				reason = "timeout-20s";
				return true;
			}
			if (searchWatchArmed && lastHeartbeat != DateTime.MinValue && (now - lastHeartbeat).TotalSeconds > 5.0)
			{
				reason = "search-heartbeat-missed";
				return true;
			}
			return false;
		}

		public static void ArmIndependentP2Lifeline(string source)
		{
		}

		public static void DisarmIndependentP2Lifeline(string reason)
		{
		}

		public static void ArmIndependentSearchHeartbeat(string source)
		{
		}

		public static void RecordIndependentSearchHeartbeat(DateTime now, string source)
		{
		}

		public static void DisarmIndependentSearchHeartbeat(string reason)
		{
		}

		public static bool IsP2ActionGatheringChoice(ulong p2NetId)
		{
			try
			{
				RunManager instance = RunManager.Instance;
				if (instance != null)
				{
					ActionQueueSet actionQueueSet = instance.ActionQueueSet;
					if (actionQueueSet != null && actionQueueSet.ActionQueueIsPaused(p2NetId))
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

		public static bool IsPlayer1(Player p)
		{
			if (p == null)
			{
				return false;
			}
			ulong player1NetId = GetPlayer1NetId();
			if (player1NetId != 0 && p.NetId == player1NetId)
			{
				return true;
			}
			return false;
		}

		public static bool IsPlayer2(Player p)
		{
			if (p == null)
			{
				return false;
			}
			if (IsManagedBotNetId(p.NetId))
			{
				return true;
			}
			ulong player2NetId = GetPlayer2NetId();
			if (player2NetId != 0 && p.NetId == player2NetId)
			{
				return true;
			}
			return FlowCoordinator.IsPlayer2Owner(p.NetId);
		}

		public static bool IsManagedBotNetId(ulong netId)
		{
			if (netId == 0 || ObserverMode.IsObserverOnlyActive())
			{
				return false;
			}
			return HybridRoomRoster.IsHostManagedBot(netId);
		}

		public static void NoteSolverEvent(string tag)
		{
			try
			{
				P2LastSolverEventTag = (string.IsNullOrEmpty(tag) ? "none" : tag);
			}
			catch
			{
			}
		}

		public static void LogFallbackExhaustedSet(string reasonName)
		{
			try
			{
				GD.Print(string.Format("[AiTeammate][Coord] fallback-exhausted-set turn={0} reason={1}", TurnNumber, reasonName));
			}
			catch
			{
			}
		}

		public static bool IsPlayPhase()
		{
			try
			{
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return false;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null || combatState.Players == null || combatState.Players.Count == 0)
				{
					return false;
				}
				Player player = combatState.Players[0];
				if (player == null || player.PlayerCombatState == null)
				{
					return false;
				}
				return player.PlayerCombatState.Phase == PlayerTurnPhase.Play;
			}
			catch
			{
				return false;
			}
		}

		public static void CheckNativeChoiceContinuation(string source)
		{
			try
			{
				if (!PendingNativeChoiceContinuation || P2ActionSenderScopeDepth > 0)
				{
					return;
				}
				if (!IsInCombat())
				{
					PendingNativeChoiceContinuation = false;
					return;
				}
				CombatManager instance = CombatManager.Instance;
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				Player player = FlowCoordinator.GetPlayer2();
				if (player != null && combatState != null)
				{
					PendingNativeChoiceContinuation = false;
					bool hasAttack;
					bool flag = P2HasUsableCard(player, out hasAttack);
					int num = ((player.PlayerCombatState != null) ? player.PlayerCombatState.Energy : 0);
					if (!flag || num <= 0)
					{
						GD.Print("[AiTeammate][Coord] solver-native-choice-recovery: no playable cards remaining, ending P2 turn");
						EnqueueP2EndTurn(player);
					}
					else if (!HasRetriedNativeChoiceRecoveryThisTurn)
					{
						HasRetriedNativeChoiceRecoveryThisTurn = true;
						GD.Print("[AiTeammate][Coord] solver-native-choice-recovery: kicking recalculation turn=" + TurnNumber);
						KickSolverRecalculation(combatState, "native-choice-recovery");
					}
					else
					{
						GD.Print("[AiTeammate][Coord] solver-native-choice-recovery: retry already used, running greedy fallback turn=" + TurnNumber);
						TryFallbackGreedy(player);
						EnqueueP2EndTurn(player);
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckNativeChoiceContinuation error: " + ex);
			}
		}

		public static P2ActionSenderScope EnterP2ActionSenderScope(string tag)
		{
			return new P2ActionSenderScope(tag);
		}

		public static void MarkP1RestoreAfterP2Scope(string source)
		{
			lock (P1RestoreGate)
			{
				P1RestorePendingAfterP2Scope = true;
				P1RestorePendingSource = source ?? "p2-scope";
			}
			if (P2ActionSenderScopeDepth == 0)
			{
				QueueP1RestoreAfterP2Scope();
			}
		}

		public static void QueueP1RestoreAfterP2Scope()
		{
			if (!LocalDuoHost.IsGodotNativeLoaded())
			{
				return;
			}
			bool lockTaken = false;
			object p1RestoreGate = default(object);
			try
			{
				Monitor.Enter(p1RestoreGate = P1RestoreGate, ref lockTaken);
				if (!P1RestorePendingAfterP2Scope || P1RestoreDeferredQueued || P2ActionSenderScopeDepth > 0)
				{
					return;
				}
				P1RestoreDeferredQueued = true;
			}
			finally
			{
				if (lockTaken)
				{
					Monitor.Exit(p1RestoreGate);
				}
			}
			try
			{
				Callable.From(delegate
				{
					ExecuteP1RestoreAfterP2Scope();
				}).CallDeferred();
			}
			catch (Exception ex)
			{
				bool lockTaken2 = false;
				try
				{
					Monitor.Enter(p1RestoreGate = P1RestoreGate, ref lockTaken2);
					P1RestoreDeferredQueued = false;
				}
				finally
				{
					if (lockTaken2)
					{
						Monitor.Exit(p1RestoreGate);
					}
				}
				GD.PrintErr("[AiTeammate][Coord] p1-restore-defer failed: " + ex.Message);
			}
		}

		private static void ExecuteP1RestoreAfterP2Scope()
		{
			string text;
			lock (P1RestoreGate)
			{
				P1RestoreDeferredQueued = false;
				if (P2ActionSenderScopeDepth > 0 || !P1RestorePendingAfterP2Scope)
				{
					return;
				}
				P1RestorePendingAfterP2Scope = false;
				text = P1RestorePendingSource ?? "p2-scope";
				P1RestorePendingSource = null;
			}
			GD.Print("[AiTeammate][Coord] p1-restore-after-p2-scope begin source=" + text + " scopeDepth=" + P2ActionSenderScopeDepth);
			bool suppressControlSwitchUi = ModEntry.SuppressControlSwitchUi;
			try
			{
				ModEntry.SuppressControlSwitchUi = false;
				TurnFlowPatches.RestorePlayer1ControlIfActive("wakuu-p1-restore-after-p2-scope:" + text);
			}
			finally
			{
				ModEntry.SuppressControlSwitchUi = suppressControlSwitchUi;
			}
		}

		public static bool IsP1RecoverySource(string source)
		{
			return !string.IsNullOrEmpty(source) && (source.StartsWith("wakuu-p1-restore", StringComparison.OrdinalIgnoreCase) || source.StartsWith("wakuu-p2-scope-restore", StringComparison.OrdinalIgnoreCase) || source.StartsWith("run-start", StringComparison.OrdinalIgnoreCase) || source.StartsWith("run-launch", StringComparison.OrdinalIgnoreCase));
		}

		public static void ResetRunStartIdentityState()
		{
			_runStartIdentityResetDone = false;
			_runStartRecoverCount = 0;
		}

		public static string FormatPlayerLabel(ulong netId, ulong p1Id, ulong p2Id)
		{
			if (netId != 0)
			{
				if (p1Id != 0 && netId == p1Id)
				{
					return "P1";
				}
				if (p2Id != 0 && netId == p2Id)
				{
					return "P2";
				}
				return netId.ToString();
			}
			return "None";
		}

		public static ulong GetCurrentSenderId()
		{
			if (LocalDuoHost.IsActive)
			{
				return LocalDuoHost.CurrentSenderId;
			}
			return LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0;
		}

		public static void SetCurrentSenderId(ulong senderId)
		{
			if (!ObserverMode.IsObserverOnlyActive() && LocalDuoHost.IsActive)
			{
				LocalDuoHost.CurrentSenderId = senderId;
			}
		}

		public static ulong GetVisiblePotionOwnerId()
		{
			try
			{
				NRun instance = NRun.Instance;
				if (instance != null && GodotObject.IsInstanceValid(instance))
				{
					NGlobalUi globalUi = instance.GlobalUi;
					if (globalUi != null && GodotObject.IsInstanceValid(globalUi))
					{
						NTopBar topBar = globalUi.TopBar;
						if (topBar != null && GodotObject.IsInstanceValid(topBar))
						{
							NPotionContainer potionContainer = topBar.PotionContainer;
							if (potionContainer != null && GodotObject.IsInstanceValid(potionContainer))
							{
								FieldInfo fieldInfo = AccessTools.Field(typeof(NPotionContainer), "_player");
								Player player = ((fieldInfo != null) ? (fieldInfo.GetValue(potionContainer) as Player) : null);
								if (player != null)
								{
									return player.NetId;
								}
							}
						}
					}
				}
			}
			catch
			{
			}
			return 0uL;
		}

		public static void ResetRunStartIdentityToP1(string source)
		{
			if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
			{
				return;
			}
			try
			{
				ulong player1NetId = GetPlayer1NetId();
				ulong player2NetId = GetPlayer2NetId();
				if (player1NetId == 0)
				{
					return;
				}
				ulong num = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
				if (_runStartIdentityResetDone && (player2NetId == 0 || num == player1NetId))
				{
					return;
				}
				if (_runStartRecoverCount >= 3)
				{
					GD.PrintErr(string.Format("[AiTeammate][Coord] run-start-identity-reset budget exceeded source={0}", source));
					return;
				}
				_runStartRecoverCount++;
				ulong netId = num;
				ulong currentSenderId = GetCurrentSenderId();
				ulong visiblePotionOwnerId = GetVisiblePotionOwnerId();
				GD.Print(string.Format("[AiTeammate][Coord] run-start-identity-before localNetId={0} sender={1} potionOwner={2}", FormatPlayerLabel(netId, player1NetId, player2NetId), FormatPlayerLabel(currentSenderId, player1NetId, player2NetId), FormatPlayerLabel(visiblePotionOwnerId, player1NetId, player2NetId)));
				GD.Print("[AiTeammate][Coord] run-start-identity-forced-p1 localNetId=P1 sender=P1");
				if (!ObserverMode.IsObserverOnlyActive())
				{
					LocalContext.NetId = player1NetId;
				}
				SetCurrentSenderId(player1NetId);
				ResetState("RunStart");
				TurnFlowPatches.SwitchControlToPlayer(player1NetId, "run-start-forced-p1", false);
				FlowCoordinator.EnsureP1PotionUiBound("run-start");
				_runStartIdentityResetDone = true;
				ulong netId2 = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
				ulong currentSenderId2 = GetCurrentSenderId();
				ulong visiblePotionOwnerId2 = GetVisiblePotionOwnerId();
				GD.Print(string.Format("[AiTeammate][Coord] run-start-identity-after localNetId={0} sender={1} potionOwner={2}", FormatPlayerLabel(netId2, player1NetId, player2NetId), FormatPlayerLabel(currentSenderId2, player1NetId, player2NetId), FormatPlayerLabel(visiblePotionOwnerId2, player1NetId, player2NetId)));
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] ResetRunStartIdentityToP1 error: " + ex);
			}
		}

		public static bool EnforceLocalPlayer1Identity(string source)
		{
			return EnforceLocalPlayer1Identity(source, 0uL);
		}

		public static bool EnforceLocalPlayer1Identity(string source, ulong explicitP1NetId)
		{
			if (ObserverMode.IsObserverOnlyActive())
			{
				return false;
			}
			try
			{
				ulong num = ((explicitP1NetId != 0) ? explicitP1NetId : GetPlayer1NetId());
				if (num == 0)
				{
					return false;
				}
				if (explicitP1NetId == 0 && GetPlayer2NetId() == 0)
				{
					return false;
				}
				ulong num2 = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
				if (num2 == num)
				{
					return false;
				}
				if (!ObserverMode.IsObserverOnlyActive())
				{
					LocalContext.NetId = num;
				}
				LocalDuoHost.LogInfo(string.Format("[AiTeammate][Coord] enforced-p1-local-context source={0} prev={1} new={2}", source ?? "unknown", num2, num));
				return true;
			}
			catch
			{
				return false;
			}
		}

		public static bool CheckAndRecoverRunIdentity(string contextSource)
		{
			if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
			{
				return true;
			}
			try
			{
				ulong player1NetId = GetPlayer1NetId();
				ulong player2NetId = GetPlayer2NetId();
				if (player1NetId == 0 || player2NetId == 0)
				{
					return true;
				}
				ulong num = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
				if (num == player2NetId)
				{
					GD.PrintErr(string.Format("[AiTeammate][Coord] run-identity-drift-detected source={0} localNetId=P2 -> forcing P1 recovery", contextSource ?? "unknown"));
					ResetRunStartIdentityToP1("drift-recovery:" + (contextSource ?? "unknown"));
					return false;
				}
			}
			catch
			{
			}
			return true;
		}

		public static void ResetP1RestoreState()
		{
			lock (P1RestoreGate)
			{
				P1RestorePendingAfterP2Scope = false;
				P1RestoreDeferredQueued = false;
				P1RestorePendingSource = null;
			}
		}

		public static ulong ResolveEndedTurnOwner()
		{
			try
			{
				if (CurrentExecutingActionOwnerNetId != 0)
				{
					return CurrentExecutingActionOwnerNetId;
				}
				ulong player2NetId = GetPlayer2NetId();
				if (P2ActionSenderScopeDepth > 0)
				{
					return player2NetId;
				}
				if (LocalContext.NetId.HasValue && LocalContext.NetId.Value != 0)
				{
					return LocalContext.NetId.Value;
				}
				return 0uL;
			}
			catch
			{
				return 0uL;
			}
		}

		public static bool IsFixedP1CombatControlActive()
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return false;
				}
				return FixedP1CombatControl && IsInCombat() && !IsPlayer1Dead();
			}
			catch
			{
				return false;
			}
		}

		public static bool IsFullRunP1ControlLockActive()
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return false;
				}
				if (!FixedP1CombatControl)
				{
					return false;
				}
				ulong player1NetId = GetPlayer1NetId();
				ulong player2NetId = GetPlayer2NetId();
				if (player1NetId == 0 || player2NetId == 0)
				{
					return false;
				}
				return !IsInCombat() || !IsPlayer1Dead();
			}
			catch
			{
				return false;
			}
		}

		public static bool IsP2Target(ulong playerId)
		{
			ulong player2NetId = GetPlayer2NetId();
			return player2NetId != 0 && playerId == player2NetId;
		}

		public static void LogFixedP1StateCheck(string source, ulong targetId = 0uL)
		{
			try
			{
				ulong player1NetId = GetPlayer1NetId();
				ulong num = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
				if (VerboseHotPathLogs)
				{
					GD.Print(string.Format("[AiTeammate][Coord] fixed-p1-state-check source={0} active={1} p1={2} current={3} target={4} local={5}", source ?? "unknown", IsFixedP1CombatControlActive(), player1NetId, num, targetId, LocalContext.NetId.HasValue ? LocalContext.NetId.Value.ToString() : "none"));
				}
			}
			catch
			{
			}
		}

		public static void LogIdentity(string source, ulong p1, ulong p2)
		{
			if (p1 != LastIdentityLogP1 || p2 != LastIdentityLogP2)
			{
				LastIdentityLogP1 = p1;
				LastIdentityLogP2 = p2;
				BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Identity] identity-source={0} p1={1} p2={2}", source, p1, p2));
			}
		}

		public static ulong GetPlayer1NetId()
		{
			try
			{
				Player player = FlowCoordinator.GetPlayer1();
				if (player != null && player.NetId != 0)
				{
					ulong p = ((FlowCoordinator.GetPlayer2() != null) ? FlowCoordinator.GetPlayer2().NetId : 0);
					LogIdentity("runstate", player.NetId, p);
					return player.NetId;
				}
				CombatManager instance = CombatManager.Instance;
				if (instance != null)
				{
					CombatState combatState = instance.DebugOnlyGetState();
					if (combatState != null && combatState.Players != null && combatState.Players.Count > 0)
					{
						Player player2 = combatState.Players[0];
						if (player2 != null && player2.NetId != 0)
						{
							ulong p2 = ((combatState.Players.Count > 1 && combatState.Players[1] != null) ? combatState.Players[1].NetId : 0);
							LogIdentity("combat", player2.NetId, p2);
							return player2.NetId;
						}
					}
				}
			}
			catch
			{
			}
			return 0uL;
		}

		public static ulong TestPlayer2NetIdOverride = 0uL;

		public static ulong GetPlayer2NetId()
		{
			if (TestPlayer2NetIdOverride != 0uL)
			{
				return TestPlayer2NetIdOverride;
			}
			try
			{
				Player player = FlowCoordinator.GetPlayer2();
				if (player != null && player.NetId != 0)
				{
					ulong p = ((FlowCoordinator.GetPlayer1() != null) ? FlowCoordinator.GetPlayer1().NetId : 0);
					LogIdentity("runstate", p, player.NetId);
					return player.NetId;
				}
				CombatManager instance = CombatManager.Instance;
				if (instance != null)
				{
					CombatState combatState = instance.DebugOnlyGetState();
					if (combatState != null && combatState.Players != null && combatState.Players.Count > 1)
					{
						Player player2 = combatState.Players[1];
						if (player2 != null && player2.NetId != 0)
						{
							ulong p2 = ((combatState.Players.Count > 0 && combatState.Players[0] != null) ? combatState.Players[0].NetId : 0);
							LogIdentity("combat", p2, player2.NetId);
							return player2.NetId;
						}
					}
				}
			}
			catch
			{
			}
			return 0uL;
		}

		public static bool IsInCombat()
		{
			try
			{
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return false;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null)
				{
					return false;
				}
				if (combatState.Players == null || combatState.Players.Count < 1)
				{
					return false;
				}
				return true;
			}
			catch
			{
				return false;
			}
		}

		public static bool IsCombatActuallyLive()
		{
			try
			{
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return false;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				int num = 0;
				if (combatState != null && combatState.Enemies != null)
				{
					for (int i = 0; i < combatState.Enemies.Count; i++)
					{
						Creature creature = combatState.Enemies[i];
						if (creature != null && creature.IsAlive && creature.CurrentHp > 0)
						{
							num++;
						}
					}
				}
				bool allPlayersDead = false;
				try
				{
					allPlayersDead = AreAllPlayersDead();
				}
				catch
				{
				}
				return PostCombatStallPolicy5_190.IsCombatLive(true, instance.IsInProgress, instance.IsOverOrEnding, allPlayersDead, num);
			}
			catch
			{
				return false;
			}
		}

		public static bool IsInEventRoom()
		{
			try
			{
				if (NEventRoom.Instance != null && GodotObject.IsInstanceValid(NEventRoom.Instance))
				{
					return true;
				}
				object obj = ((RunManager.Instance != null) ? RunManager.Instance.DebugOnlyGetState() : null);
				if (obj != null)
				{
					PropertyInfo propertyInfo = AccessTools.Property(obj.GetType(), "CurrentRoom");
					object obj2 = ((propertyInfo != null) ? propertyInfo.GetValue(obj, null) : null);
					if (obj2 != null)
					{
						string name = obj2.GetType().Name;
						if (name.IndexOf("Event", StringComparison.OrdinalIgnoreCase) >= 0)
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

		public static bool IsAutoEventSource(string source)
		{
			if (string.IsNullOrEmpty(source))
			{
				return false;
			}
			if (IsInEventRoom() && (string.Equals(source, "rewards-offer", StringComparison.OrdinalIgnoreCase) || string.Equals(source, "merged-rewards-offer", StringComparison.OrdinalIgnoreCase) || string.Equals(source, "merged-rewards-offer-from-rewardsset", StringComparison.OrdinalIgnoreCase) || source.StartsWith("rewards-offer", StringComparison.OrdinalIgnoreCase)))
			{
				return true;
			}
			return string.Equals(source, "event-auto-next", StringComparison.OrdinalIgnoreCase) || string.Equals(source, "event-proceed-next-player", StringComparison.OrdinalIgnoreCase) || string.Equals(source, "event-finished-next-player", StringComparison.OrdinalIgnoreCase) || string.Equals(source, "event-shared-serial-execution", StringComparison.OrdinalIgnoreCase) || string.Equals(source, "wakuu-subpage-manual", StringComparison.OrdinalIgnoreCase) || source.StartsWith("event-auto", StringComparison.OrdinalIgnoreCase) || source.StartsWith("event-proceed", StringComparison.OrdinalIgnoreCase) || source.StartsWith("event-finished", StringComparison.OrdinalIgnoreCase);
		}

		public static bool IsInWhitelist(string name)
		{
			if (string.IsNullOrEmpty(name))
			{
				return false;
			}
			string text = name;
			if (text.StartsWith("CARD.", StringComparison.OrdinalIgnoreCase))
			{
				text = text.Substring(5);
			}
			text = text.Replace("_", "");
			for (int i = 0; i < DebuffCardWhitelist.Length; i++)
			{
				string text2 = DebuffCardWhitelist[i];
				string text3 = text2.Replace("_", "");
				if (string.Equals(text2, name, StringComparison.OrdinalIgnoreCase) || string.Equals(text3, text, StringComparison.OrdinalIgnoreCase) || text.IndexOf(text3, StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return true;
				}
			}
			return false;
		}

		public static bool IsPlayer1Dead()
		{
			try
			{
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return false;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null || combatState.Players == null || combatState.Players.Count == 0)
				{
					return false;
				}
				Player player = combatState.Players[0];
				return player == null || player.Creature == null || !player.Creature.IsAlive;
			}
			catch
			{
				return false;
			}
		}

		public static bool IsPlayer2Dead()
		{
			try
			{
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return false;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null || combatState.Players == null || combatState.Players.Count < 2)
				{
					return false;
				}
				Player player = combatState.Players[combatState.Players.Count - 1];
				return player == null || player.Creature == null || !player.Creature.IsAlive;
			}
			catch
			{
				return false;
			}
		}

		public static CombatState ResolveStateFromArgs(object[] args)
		{
			try
			{
				if (args != null)
				{
					foreach (object obj in args)
					{
						if (obj is CombatState)
						{
							return (CombatState)obj;
						}
					}
				}
			}
			catch
			{
			}
			try
			{
				return (CombatManager.Instance != null) ? CombatManager.Instance.DebugOnlyGetState() : null;
			}
			catch
			{
				return null;
			}
		}

		public static object ResolveResultFromArgs(object[] args)
		{
			if (args == null)
			{
				return null;
			}
			for (int num = args.Length - 1; num >= 0; num--)
			{
				object obj = args[num];
				if (obj != null && !(obj is CombatState))
				{
					try
					{
						if (GetMemberValue(obj, "BestNode") != null || GetMemberValue(obj, "Actions") != null || GetMemberValue(obj, "ActionCount") != null)
						{
							return obj;
						}
					}
					catch
					{
					}
				}
			}
			return null;
		}

		public static void TraceEndBattleOnRoomExit()
		{
			if (BattleTraceRecorder.IsRecording)
			{
				bool p1Dead;
				bool p2Dead;
				BattleTraceRecorder.EndBattle(AreAllPlayersDead(out p1Dead, out p2Dead) ? "lose" : "abandoned", null);
			}
		}

		public static void OnRoomEnterBegin(string reason)
		{
			if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
			{
				return;
			}
			try
			{
				IsEnteringRoom = true;
				FlowCoordinator.ResetInFlightEventState();
				RoomEnteringStartedTime = DateTime.UtcNow;
				try
				{
					TraceEndBattleOnRoomExit();
				}
				catch
				{
				}
				GD.Print("[AiTeammate][Coord] room-enter-window-begin: reason=" + reason);
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] OnRoomEnterBegin error: " + ex);
			}
		}

		public static void OnRoomSettled(string reason)
		{
			if (ObserverMode.IsObserverOnlyActive() || ObserverMode.IsVanillaSingleplayerSilent())
			{
				return;
			}
			try
			{
				if (!IsEnteringRoom)
				{
					return;
				}
				IsEnteringRoom = false;
				RoomSettleTime = DateTime.UtcNow;
				GD.Print("[AiTeammate][Coord] room-enter-window-settled: reason=" + reason);
				DrainDeferredModSwitches();
				if (IsInEventRoom() || NEventRoom.Instance != null || (reason != null && reason.IndexOf("Event", StringComparison.OrdinalIgnoreCase) >= 0))
				{
					ulong player1NetId = GetPlayer1NetId();
					ulong num = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
					string arg = ((player1NetId != 0 && num == player1NetId) ? "P1" : num.ToString());
					GD.Print(string.Format("[AiTeammate][Event] event-room-enter expected=P1 actual={0}", arg));
					GD.Print(string.Format("[AiTeammate][Event] control-context-assert room=event expected=P1 actual={0}", num));
					if (player1NetId != 0 && num != player1NetId)
					{
						TurnFlowPatches.SwitchControlToPlayer(player1NetId, "wakuu-p1-restore:event-room-settled", false);
						GD.Print(string.Format("[AiTeammate][Event] event-auto-next-p1-restore target={0}", player1NetId));
					}
					else
					{
						GD.Print(string.Format("[AiTeammate][Event] event-entry-p1 confirmed-room-settled target={0}", player1NetId));
					}
				}
				if (NMerchantRoom.Instance != null || (reason != null && reason.IndexOf("Merchant", StringComparison.OrdinalIgnoreCase) >= 0))
				{
					FlowCoordinator.OnMerchantRoomEnteredOrSettled("room-settle:" + (reason ?? "unknown"));
				}
				if (RunManager.Instance != null && RunManager.Instance.EventSynchronizer != null)
				{
					FlowCoordinator.ResolveAllBotsPendingEvent(RunManager.Instance.EventSynchronizer);
				}
				FlowCoordinator.ResolvePendingP2RestSiteOnSettle("room-settle:" + (reason ?? "unknown"));
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] OnRoomSettled error: " + ex);
			}
		}

		public static void QueueDeferredModSwitch(ulong targetNetId, string source, bool suppressUi)
		{
			lock (DeferredModControlSwitches)
			{
				DeferredModControlSwitches.Add(new DeferredSwitchRequest
				{
					TargetNetId = targetNetId,
					Source = source,
					SuppressUi = suppressUi
				});
			}
		}

		public static void DrainDeferredModSwitches()
		{
			List<DeferredSwitchRequest> list = null;
			lock (DeferredModControlSwitches)
			{
				if (DeferredModControlSwitches.Count > 0)
				{
					list = new List<DeferredSwitchRequest>(DeferredModControlSwitches);
					DeferredModControlSwitches.Clear();
				}
			}
			if (list == null || list.Count <= 0)
			{
				return;
			}
			foreach (DeferredSwitchRequest item in list)
			{
				GD.Print(string.Format("[AiTeammate][Coord] releasing deferred mod control switch: target={0} source={1}", item.TargetNetId, item.Source));
				TurnFlowPatches.SwitchControlToPlayer(item.TargetNetId, item.Source, item.SuppressUi);
			}
		}

		public static bool ShouldResetTurnStateRouteToSetupPlayerTurn(string source)
		{
			if (string.IsNullOrEmpty(source)) return false;
			if (source == "SetupPlayerTurn" || source == "CombatStart" || source == "RoundStart") return true;
			// Directive #5.332 (B-2): Exclude OnEndedTurnLocally and any "OnEndedTurnLocally:*" suffix
			// so a single bot ending turn never wipes all bots' end-turn ledgers.
			if (source.StartsWith("OnEndedTurnLocally", StringComparison.Ordinal)) return false;
			return source.IndexOf("Turn", StringComparison.OrdinalIgnoreCase) >= 0;
		}

		public static void ResetTurnState(string source)
		{
			if (string.Equals(source, "SetupPlayerTurn", StringComparison.Ordinal) && AnyPlayerAlive() && IsTerminalCombatFinalized)
			{
				IsTerminalCombatFinalized = false;
				HasLoggedTerminalCombatFinalized = false;
				BattleTraceRecorder.SafePrint("[AiTeammate][Coord] terminal-combat-self-healed reason=living-player-in-setup-player-turn");
			}
			IsP1ActionExecuting = false;
			NativeTacticalRlEngine.ResetExecutedStepsForTurn();
			PendingNativeChoiceContinuation = false;
			NativeChoiceFailureTime = DateTime.MinValue;
			HasRetriedNativeChoiceRecoveryThisTurn = false;
			P2GreedyTriggerHint = null;
			P2GreedyTriggerLoggedKey = null;
			P2LastSolverEventTag = "none";
			PendingPotionContinuation = false;
			PotionContinuationScheduled = false;
			PotionContinuationRetryCount = 0;
			_lastPotionAttemptTime = DateTime.MinValue;
			_lastPotionDeferredLogTime = DateTime.MinValue;
			PlanEmptyRecoveryAttemptedThisTurn = false;
			PlanEmptyRecoveryInProgress = false;
			PlanEmptyRecoveryStartTime = DateTime.MinValue;
			PlanEmptyRecalcRequestedThisTurn = false;
			PlanEmptyFallbackRequestedThisTurn = false;
			P2PlayedCardsAtRecalcStart = 0;
			P2PendingPostDeployContinuation = false;
			P2PendingPostDeployContinuationSince = DateTime.MinValue;
			P2PendingPostDeployContinuationTurn = -1;
			P1ActionExecutingInstance = null;
			IsWaiting = false;
			IsDeploying = false;
			HasReleasedThisTurn = false;
			LastReleaseTrigger = null;
			CheapestP1DebuffCost = int.MaxValue;
			WaitStartTime = DateTime.MinValue;
			MidDeployStartTime = DateTime.MinValue;
			MidDeployHangTimeoutTriggered = false;
			MidDeployHangCriticalTriggered = false;
			SearchAliveStartTime = DateTime.MinValue;
			LastSearchHeartbeatTime = DateTime.MinValue;
			ReleaseRequestedTime = DateTime.MinValue;
			DeployStartTime = DateTime.MinValue;
			Watchdog3sFired = false;
			RecalcSucceeded = false;
			CachedDeployArgs = null;
			CachedDeployResult = null;
			CachedDeployMethod = null;
			CachedDeployMethodName = null;
			CachedDeployParamCount = 0;
			CachedDeployParamTypes = null;
			CachedDeploySource = null;
			CachedDeployTurn = -1;
			CurrentRecalcGeneration = 0;
			HasSelfHealedHandThisTurn = false;
			ConsecutiveDivergenceTicks = 0;
			TransientIgnoredCount = 0;
			HasRetriedEmptyPlanThisTurn = false;
			HasExecutedActionInDeployment = false;
			HasEvaluatedThisTurn = false;
			EvaluatedPath = null;
			DeploySeenThisTurn = false;
			HoldActive = false;
			PendingP2EndTurn = false;
			HasReleasedHoldThisTurn = false;
			MidturnReplanCount = 0;
			LastMidturnReplanTime = DateTime.MinValue;
			switch (source)
			{
			default:
				if (!ShouldResetTurnStateRouteToSetupPlayerTurn(source))
				{
					break;
				}
				goto case "SetupPlayerTurn";
			case "SetupPlayerTurn":
			case "CombatStart":
			case "RoundStart":
				P1RestorePendingForPhaseAdvance = false;
				ClearPerBotEndTurnState(source);
				P2ZeroActionProtectionFinalizedThisTurn = false;
				P2SummaryFinalizedThisTurn = false;
				P2FallbackGreedyUsedThisTurn = false;
				P2FallbackActionPendingThisTurn = false;
				P2FallbackActionEnqueuedThisTurn = false;
				P2FallbackActionExecutedThisTurn = false;
				P2PlanEmptyRecalcCountThisTurn = 0;
				P2FallbackExecutedThisTurn = false;
				P2PostFallbackRecalcAttemptedThisTurn = false;
				P2FallbackExhaustedThisTurn = false;
				P2PostFallbackGreedyContinuationUsedThisTurn = false;
				P2SuspectTruncatedAfterOneCardThisTurn = false;
				P2PendingEndTurnWakeup = false;
				P2TelemetryTurn = -1;
				FlowCoordinator.ResolveOrClearP2ChoiceOverlays("turn-switch:" + source);
				EnemyTurnStartHp.Clear();
				EnemyTurnStartIntents.Clear();
				TurnStartIntentsSummary = "intents=[attack×0, non-attack×0]";
				TurnStartTime = DateTime.UtcNow;
				HasEnteredDeployPrefixThisTurn = false;
				StallRecalcTriggered = false;
				StallRecalcTime = DateTime.MinValue;
				StallForceEndTurnTriggered = false;
				HasCompletedDeploymentThisTurn = false;
				RecalcRequestedThisTurn = false;
				HasAutonomousEvaluatedThisTurn = false;
				LastDivergenceHealTime = DateTime.MinValue;
				LastActionExecutedTime = DateTime.MinValue;
				LastTransientLogTime = DateTime.MinValue;
				try
				{
					CombatManager instance = CombatManager.Instance;
					CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
					if (combatState == null)
					{
						break;
					}
					TurnNumber = combatState.RoundNumber;
					if (TurnNumber == 1)
					{
						LeakStackDumpCount = 0;
						SwitchSourceAuditor.ResetForCombat();
					}
					if (combatState.Players != null && combatState.Players.Count >= 2)
					{
						Player player = combatState.Players[combatState.Players.Count - 1];
						if (player != null && player.PlayerCombatState != null)
						{
							P2TurnStartEnergy = player.PlayerCombatState.Energy;
							P2TurnStartHandCount = ((player.PlayerCombatState.Hand != null && player.PlayerCombatState.Hand.Cards != null) ? player.PlayerCombatState.Hand.Cards.Count : 0);
						}
					}
				}
				catch
				{
				}
				break;
			}
			IsEnqueuingFallbackBatch = false;
			if (source == "CompleteDeployment" || source == "OnEndedTurnLocally" || source == "StallWatchdog")
			{
				HasCompletedDeploymentThisTurn = true;
			}
			switch (source)
			{
			default:
				if (!(source == "OnEndedTurnLocally"))
				{
					break;
				}
				goto case "SetupPlayerTurn";
			case "SetupPlayerTurn":
			case "CombatStart":
			case "RoundStart":
			case "SetUpCombat":
				if (P2ActionSenderScopeDepth > 0)
				{
					GD.Print(string.Format("[AiTeammate][Coord] p2-scope-self-heal source={0} leaked_depth={1}", source, P2ActionSenderScopeDepth));
					AttributionPatches.ClearAllP2SenderScopes();
					P2ActionSenderScopeDepth = 0;
					ulong player1NetId = GetPlayer1NetId();
					if (player1NetId != 0 && !ObserverMode.IsObserverOnlyActive())
					{
						LocalContext.NetId = player1NetId;
					}
					TurnFlowPatches.RestorePlayer1ControlIfActive("p2-scope-self-heal", false);
				}
				break;
			}
			BattleTraceRecorder.SafePrint("[AiTeammate][Coord] Coordinator state reset via " + source);
		}

		public static void ResetState(string source)
		{
			ResetTurnState(source);
			bool flag = source == "RunStart" || source == "ReturnToMainMenu" || source == "AutoClimbReset" || source == "LocalDuoRoomRestartSL";
			int num;
			switch (source)
			{
			default:
				num = ((source == "OnEndedTurnLocally") ? 1 : 0);
				break;
			case "SetupPlayerTurn":
			case "SetUpCombat":
			case "CombatStart":
			case "RoundStart":
				num = 1;
				break;
			}
			bool flag2 = (byte)num != 0;
			if (flag2 || flag)
			{
				IsTerminalCombatFinalized = false;
				HasLoggedTerminalCombatFinalized = false;
				ResetTrackedPotionOps(source);
				_handVisualsDirty = false;
				_lastObservedP1Energy = -1;
				_lastObservedP1HandCount = -1;
			}
			if (source == "SetUpCombat" || source == "CombatStart" || flag)
			{
				CombatGeneration++;
				ClearPerBotEndTurnState(source);
				_solverSettingsEnforcedLogged = false;
				if (!flag)
				{
					EnsureOptimalCombatSolverSettings();
				}
				ClearAllP1Choices(source);
				LocalDuoHost.ClearAllHybridUndoEndTurnKeys();
				if (source == "SetUpCombat" || source == "CombatStart" || source == "ResetForNewRun" || source == "RunCleanUp")
				{
					LocalDuoHost.ClearP2PendingChoices(source);
				}
				P1InputLockDepth = 0;
				P2CardPileOpInFlightCount = 0;
				IsDeploying = false;
			}
			bool flag3 = !IsPlayer2ActionInFlight(false);
			if (P2ActionSenderScopeDepth > 0 && (flag2 || flag || flag3))
			{
				BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] p2-scope-self-heal source={0} leaked_depth={1}", source, P2ActionSenderScopeDepth));
				AttributionPatches.ClearAllP2SenderScopes();
				P2ActionSenderScopeDepth = 0;
				ulong player1NetId = GetPlayer1NetId();
				if (player1NetId != 0 && !ObserverMode.IsObserverOnlyActive())
				{
					LocalContext.NetId = player1NetId;
				}
				TurnFlowPatches.RestorePlayer1ControlIfActive("p2-scope-self-heal", false);
			}
		}

		public static bool ShouldAllowCombatActionEnqueue(bool isInCombat, bool cmInProgress, bool cmOverOrEnding, ActionSynchronizerCombatState syncCombatState)
		{
			if (!isInCombat)
			{
				return false;
			}
			if (!cmInProgress)
			{
				return false;
			}
			if (cmOverOrEnding)
			{
				return false;
			}
			return syncCombatState == ActionSynchronizerCombatState.PlayPhase;
		}

		public static bool ShouldAllowCombatActionEnqueueNow(out string reason)
		{
			reason = null;
			try
			{
				bool flag = IsInCombat();
				CombatManager instance = CombatManager.Instance;
				bool flag2 = instance != null && instance.IsInProgress;
				bool flag3 = instance != null && instance.IsOverOrEnding;
				ActionSynchronizerCombatState actionSynchronizerCombatState = ActionSynchronizerCombatState.NotInCombat;
				if (RunManager.Instance != null && RunManager.Instance.ActionQueueSynchronizer != null)
				{
					actionSynchronizerCombatState = RunManager.Instance.ActionQueueSynchronizer.CombatState;
				}
				bool flag4 = ShouldAllowCombatActionEnqueue(flag, flag2, flag3, actionSynchronizerCombatState);
				if (!flag4)
				{
					reason = string.Format("inCombat={0} cmInProgress={1} cmOverOrEnding={2} sync={3}", flag, flag2, flag3, actionSynchronizerCombatState);
				}
				return flag4;
			}
			catch (Exception ex)
			{
				reason = "gate-exception:" + ex.GetType().Name;
				return false;
			}
		}

		public static void ReserveP2PendingChoice(ulong playerNetId)
		{
			try
			{
				lock (_p2PendingChoiceCountLock)
				{
					P2PendingChoiceCount++;
					if (playerNetId != 0UL)
					{
						int cur;
						_p2PendingChoiceByPlayer.TryGetValue(playerNetId, out cur);
						_p2PendingChoiceByPlayer[playerNetId] = cur + 1;
					}
				}
			}
			catch
			{
			}
		}

		public static void ConsumeP2PendingChoiceForPlayer(ulong playerNetId, string reason)
		{
			try
			{
				int remaining;
				lock (_p2PendingChoiceCountLock)
				{
					if (playerNetId != 0UL)
					{
						int cur;
						if (_p2PendingChoiceByPlayer.TryGetValue(playerNetId, out cur) && cur > 0)
						{
							if (cur == 1) _p2PendingChoiceByPlayer.Remove(playerNetId);
							else _p2PendingChoiceByPlayer[playerNetId] = cur - 1;
						}
					}
					if (P2PendingChoiceCount > 0)
					{
						P2PendingChoiceCount--;
						remaining = P2PendingChoiceCount;
					}
					else
					{
						P2PendingChoiceCount = 0;
						remaining = -1;
					}
				}
				if (remaining >= 0)
				{
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] p2-pending-choice-consumed owner=P{0} reason={1} remaining={2}", playerNetId, reason ?? "unknown", remaining));
				}
			}
			catch
			{
			}
		}

		public static void ResetP2PendingChoiceCountForPlayer(ulong playerNetId, string reason)
		{
			if (playerNetId == 0UL)
			{
				ResetP2PendingChoiceCount(reason);
				return;
			}
			try
			{
				int cleared = 0;
				int remaining = 0;
				lock (_p2PendingChoiceCountLock)
				{
					if (_p2PendingChoiceByPlayer.TryGetValue(playerNetId, out cleared))
					{
						_p2PendingChoiceByPlayer.Remove(playerNetId);
						if (cleared > 0)
						{
							P2PendingChoiceCount = Math.Max(0, P2PendingChoiceCount - cleared);
						}
					}
					remaining = P2PendingChoiceCount;
				}
				if (cleared > 0)
				{
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] p2-pending-choice-reset-player owner=P{0} reason={1} cleared={2} remaining={3}", playerNetId, reason ?? "unknown", cleared, remaining));
				}
			}
			catch
			{
			}
		}

		public static void ConsumeP2PendingChoice(string reason)
		{
			try
			{
				if (P2PendingChoiceCount > 0)
				{
					P2PendingChoiceCount--;
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] p2-pending-choice-consumed reason={0} remaining={1}", reason ?? "unknown", P2PendingChoiceCount));
				}
				else
				{
					P2PendingChoiceCount = 0;
				}
			}
			catch
			{
			}
		}

		public static void ResetP2PendingChoiceCount(string reason)
		{
			try
			{
				int p2PendingChoiceCount;
				lock (_p2PendingChoiceCountLock)
				{
					p2PendingChoiceCount = P2PendingChoiceCount;
					P2PendingChoiceCount = 0;
					_p2PendingChoiceByPlayer.Clear();
				}
				if (p2PendingChoiceCount > 0)
				{
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] p2-pending-choice-reset reason={0} cleared={1}", reason ?? "unknown", p2PendingChoiceCount));
				}
			}
			catch
			{
			}
		}

		public static void ResetCombatRuntimeState(string reason)
		{
			TurnStartTime = DateTime.MinValue;
			StallRecalcTriggered = false;
			StallRecalcTime = DateTime.MinValue;
			StallForceEndTurnTriggered = false;
			IsDeploying = false;
			_handVisualsDirty = false;
			_lastObservedP1Energy = -1;
			_lastObservedP1HandCount = -1;
			ResetP2PendingChoiceCount(reason ?? "combat-end");
		}

		public static void FreezeReviewWatchdogTimers(DateTime now)
		{
			TurnStartTime = now;
			StallRecalcTriggered = false;
			StallRecalcTime = now;
			StallForceEndTurnTriggered = false;
			LastSearchHeartbeatTime = now;
			SearchAliveStartTime = now;
			PlanEmptyRecoveryStartTime = now;
			LastActionExecutedTime = now;
			PotionContinuationRequestTime = now;
			ReleaseRequestedTime = DateTime.MinValue;
			Watchdog3sFired = false;
			DeployStartTime = DateTime.MinValue;
			MidDeployStartTime = DateTime.MinValue;
			NativeChoiceFailureTime = DateTime.MinValue;
		}

		public static void ResetWatchdogTimersOnReviewApprove()
		{
			DateTime dateTime = (TurnStartTime = DateTime.UtcNow);
			StallRecalcTriggered = false;
			StallRecalcTime = DateTime.MinValue;
			StallForceEndTurnTriggered = false;
			LastSearchHeartbeatTime = dateTime;
			SearchAliveStartTime = DateTime.MinValue;
			PlanEmptyRecoveryStartTime = dateTime;
			LastActionExecutedTime = dateTime;
			PotionContinuationRequestTime = dateTime;
			ReleaseRequestedTime = DateTime.MinValue;
			Watchdog3sFired = false;
			DeployStartTime = DateTime.MinValue;
			MidDeployStartTime = DateTime.MinValue;
			NativeChoiceFailureTime = DateTime.MinValue;
			P2FallbackGreedyUsedThisTurn = false;
		}

		public static bool IsAttack(CardModel card)
		{
			if (card == null)
			{
				return false;
			}
			try
			{
				return card.Type == CardType.Attack;
			}
			catch
			{
				return false;
			}
		}

		public static bool CardIsTeamSetup(CardModel card, out string setupType)
		{
			setupType = "";
			if (card == null)
			{
				return false;
			}
			try
			{
				TargetType targetType = TargetType.None;
				try
				{
					targetType = card.TargetType;
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Coord] CardIsTeamSetup target lookup error: " + ex.Message);
				}
				if (targetType == TargetType.AnyAlly || targetType == TargetType.AllAllies || targetType == TargetType.AnyPlayer)
				{
					setupType = "buff-ally";
					return true;
				}
				if (IsAllyBuffWhitelist(card))
				{
					setupType = "buff-ally";
					return true;
				}
				if (targetType != TargetType.Self && targetType != TargetType.AnyAlly && targetType != TargetType.AllAllies && CardDebuffsEnemy(card))
				{
					setupType = "debuff-enemy";
					return true;
				}
			}
			catch (Exception ex2)
			{
				GD.PrintErr("[AiTeammate][Coord] CardIsTeamSetup error: " + ex2.Message);
			}
			return false;
		}

		public static bool CardDebuffsEnemy(CardModel card)
		{
			if (card == null)
			{
				return false;
			}
			try
			{
				DynamicVarSet dynamicVars = card.DynamicVars;
				if (dynamicVars != null)
				{
					if (dynamicVars.Vulnerable != null && dynamicVars.Vulnerable.BaseValue > 0m)
					{
						return true;
					}
					if (dynamicVars.Weak != null && dynamicVars.Weak.BaseValue > 0m)
					{
						return true;
					}
					if (dynamicVars.ContainsKey("Vulnerable") || dynamicVars.ContainsKey("Weak"))
					{
						return true;
					}
					foreach (KeyValuePair<string, DynamicVar> item in dynamicVars)
					{
						string key = item.Key;
						if (!string.IsNullOrEmpty(key) && (key.IndexOf("Vulnerable", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("Weak", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("Frail", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("Poison", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("StrengthDown", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("Shackled", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("Disarm", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("Constricted", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("CorpseExplosion", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("Doom", StringComparison.OrdinalIgnoreCase) >= 0))
						{
							return true;
						}
						DynamicVar value = item.Value;
						if (value != null)
						{
							Type type = value.GetType();
							string text = type.FullName ?? type.Name;
							if (text.IndexOf("Vulnerable", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Weak", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Frail", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Poison", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("StrengthDown", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Shackled", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Disarm", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Constricted", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("CorpseExplosion", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Doom", StringComparison.OrdinalIgnoreCase) >= 0)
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
			try
			{
				PropertyInfo property = card.GetType().GetProperty("CanonicalVars", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (property != null)
				{
					IEnumerable enumerable = property.GetValue(card) as IEnumerable;
					if (enumerable != null)
					{
						foreach (object item2 in enumerable)
						{
							if (item2 == null)
							{
								continue;
							}
							Type type = item2.GetType();
							string text = type.FullName ?? type.Name;
							if (text.IndexOf("Vulnerable", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Weak", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Frail", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Poison", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("StrengthDown", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Shackled", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Disarm", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Constricted", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("CorpseExplosion", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Doom", StringComparison.OrdinalIgnoreCase) >= 0)
							{
								return true;
							}
							PropertyInfo property2 = type.GetProperty("Name");
							if (property2 != null)
							{
								string text2 = property2.GetValue(item2) as string;
								if (!string.IsNullOrEmpty(text2) && (text2.IndexOf("Vulnerable", StringComparison.OrdinalIgnoreCase) >= 0 || text2.IndexOf("Weak", StringComparison.OrdinalIgnoreCase) >= 0 || text2.IndexOf("Frail", StringComparison.OrdinalIgnoreCase) >= 0 || text2.IndexOf("Poison", StringComparison.OrdinalIgnoreCase) >= 0 || text2.IndexOf("StrengthDown", StringComparison.OrdinalIgnoreCase) >= 0 || text2.IndexOf("Shackled", StringComparison.OrdinalIgnoreCase) >= 0 || text2.IndexOf("Disarm", StringComparison.OrdinalIgnoreCase) >= 0 || text2.IndexOf("Constricted", StringComparison.OrdinalIgnoreCase) >= 0 || text2.IndexOf("CorpseExplosion", StringComparison.OrdinalIgnoreCase) >= 0 || text2.IndexOf("Doom", StringComparison.OrdinalIgnoreCase) >= 0))
								{
									return true;
								}
							}
						}
					}
				}
			}
			catch
			{
			}
			string text3 = card.Id.ToString();
			string name = card.GetType().Name;
			if (IsInWhitelist(text3) || IsInWhitelist(name) || IsEnemyDebuffWhitelist(text3) || IsEnemyDebuffWhitelist(name))
			{
				GD.Print("[AiTeammate][Coord] Whitelist matched for debuff card: " + text3);
				return true;
			}
			return false;
		}

		public static bool AppliesEnemyDebuff(CardModel card)
		{
			return CardDebuffsEnemy(card);
		}

		public static bool IsEnemyDebuffWhitelist(string name)
		{
			if (string.IsNullOrEmpty(name))
			{
				return false;
			}
			string text = name;
			if (text.StartsWith("CARD.", StringComparison.OrdinalIgnoreCase))
			{
				text = text.Substring(5);
			}
			text = text.Replace("_", "");
			for (int i = 0; i < EnemyDebuffWhitelist.Length; i++)
			{
				string text2 = EnemyDebuffWhitelist[i];
				string text3 = text2.Replace("_", "");
				if (string.Equals(text2, name, StringComparison.OrdinalIgnoreCase) || string.Equals(text3, text, StringComparison.OrdinalIgnoreCase) || text.IndexOf(text3, StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return true;
				}
			}
			return false;
		}

		public static bool IsAllyBuffWhitelist(CardModel card)
		{
			if (card == null)
			{
				return false;
			}
			string name = card.Id.ToString();
			string name2 = card.GetType().Name;
			return IsAllyBuffWhitelistName(name) || IsAllyBuffWhitelistName(name2);
		}

		public static bool IsAllyBuffWhitelistName(string name)
		{
			if (string.IsNullOrEmpty(name))
			{
				return false;
			}
			string text = name;
			if (text.StartsWith("CARD.", StringComparison.OrdinalIgnoreCase))
			{
				text = text.Substring(5);
			}
			text = text.Replace("_", "");
			for (int i = 0; i < AllyBuffWhitelist.Length; i++)
			{
				string text2 = AllyBuffWhitelist[i];
				string text3 = text2.Replace("_", "");
				if (string.Equals(text2, name, StringComparison.OrdinalIgnoreCase) || string.Equals(text3, text, StringComparison.OrdinalIgnoreCase) || text.IndexOf(text3, StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return true;
				}
			}
			return false;
		}

		public static bool IsAllyEnergyWhitelist(string name)
		{
			if (string.IsNullOrEmpty(name))
			{
				return false;
			}
			string text = name;
			if (text.StartsWith("CARD.", StringComparison.OrdinalIgnoreCase))
			{
				text = text.Substring(5);
			}
			text = text.Replace("_", "");
			for (int i = 0; i < AllyEnergyCardWhitelist.Length; i++)
			{
				string text2 = AllyEnergyCardWhitelist[i];
				string text3 = text2.Replace("_", "");
				if (string.Equals(text2, name, StringComparison.OrdinalIgnoreCase) || string.Equals(text3, text, StringComparison.OrdinalIgnoreCase) || text.IndexOf(text3, StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return true;
				}
			}
			return false;
		}

		public static bool CardGrantsAllyEnergy(CardModel card)
		{
			if (card == null)
			{
				return false;
			}
			try
			{
				TargetType targetType;
				try
				{
					targetType = card.TargetType;
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Coord] CardGrantsAllyEnergy target lookup error (unknown-target): " + ex.Message);
					return false;
				}
				if (targetType == TargetType.AnyEnemy || targetType == TargetType.AllEnemies || targetType == TargetType.RandomEnemy || targetType == TargetType.Self)
				{
					return false;
				}
				string text = card.Id.ToString();
				string name = card.GetType().Name;
				if (IsAllyEnergyWhitelist(text) || IsAllyEnergyWhitelist(name))
				{
					return true;
				}
				if (targetType == TargetType.AnyAlly || targetType == TargetType.AllAllies || targetType == TargetType.AnyPlayer)
				{
					DynamicVarSet dynamicVars = card.DynamicVars;
					if (dynamicVars != null)
					{
						foreach (KeyValuePair<string, DynamicVar> item in dynamicVars)
						{
							string key = item.Key;
							if (!string.IsNullOrEmpty(key) && (key.IndexOf("Energy", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("Draw", StringComparison.OrdinalIgnoreCase) >= 0 || key.IndexOf("Card", StringComparison.OrdinalIgnoreCase) >= 0))
							{
								return true;
							}
						}
					}
					return true;
				}
				if (targetType == TargetType.None || targetType == TargetType.TargetedNoCreature || targetType == TargetType.Osty)
				{
					return false;
				}
				GD.Print(string.Concat("[AiTeammate][Coord] CardGrantsAllyEnergy: unknown-target for ", text, " (target=", targetType, ")"));
				return false;
			}
			catch (Exception ex2)
			{
				GD.PrintErr("[AiTeammate][Coord] CardGrantsAllyEnergy error (unknown-target): " + ex2.Message);
				return false;
			}
		}

		public static int GetCardEnergyCost(CardModel card)
		{
			if (card == null)
			{
				return 0;
			}
			try
			{
				CardEnergyCost energyCost = card.EnergyCost;
				if (energyCost != null)
				{
					if (energyCost.CostsX)
					{
						return 0;
					}
					return energyCost.GetAmountToSpend();
				}
			}
			catch
			{
			}
			try
			{
				PropertyInfo property = typeof(CardModel).GetProperty("CanonicalEnergyCost", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (property != null)
				{
					CardEnergyCost energyCost = property.GetValue(card) as CardEnergyCost;
					if (energyCost != null)
					{
						if (energyCost.CostsX)
						{
							return 0;
						}
						return energyCost.GetAmountToSpend();
					}
				}
			}
			catch
			{
			}
			return 0;
		}

		public static bool CheckIsPlayable(CardModel card)
		{
			return CheckIsPlayable(card, true);
		}

		public static bool CheckIsPlayable(CardModel card, bool nativeGuards)
		{
			if (card == null)
			{
				return false;
			}
			if (card.Type == CardType.Quest)
			{
				return false;
			}
			string text = ((card.Id != null) ? card.Id.ToString() : "");
			if (text.IndexOf("ASCENDERS_BANE", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return false;
			}
			if (!StatusCardSemanticRegistry.PassesPlayabilityGate(card))
			{
				return false;
			}
			try
			{
				PropertyInfo property = typeof(CardModel).GetProperty("Keywords", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				IEnumerable enumerable = ((property != null) ? (property.GetValue(card, null) as IEnumerable) : null);
				if (enumerable != null)
				{
					foreach (object item in enumerable)
					{
						if (item != null && item.ToString().IndexOf("Unplayable", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							return false;
						}
					}
				}
			}
			catch
			{
			}
			if (!nativeGuards)
			{
				return true;
			}
			try
			{
				if (!AfflictionSemanticRegistry.PassesAfflictionGate(card, true))
				{
					return false;
				}
			}
			catch
			{
			}
			try
			{
				if (!SpecialCardSemanticRegistry.PassesLiveGate(card))
				{
					return false;
				}
			}
			catch
			{
			}
			try
			{
				MethodInfo method = typeof(CardModel).GetMethod("CanPlay", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
				if (method != null)
				{
					object obj4 = method.Invoke(card, null);
					if (obj4 is bool && !(bool)obj4)
					{
						return false;
					}
				}
			}
			catch
			{
			}
			try
			{
				MethodInfo[] methods = typeof(CardModel).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				foreach (MethodInfo methodInfo in methods)
				{
					if (methodInfo.Name == "CanPlay" && methodInfo.GetParameters().Length == 1)
					{
						object[] array = new object[1];
						object[] parameters = array;
						object obj4 = methodInfo.Invoke(card, parameters);
						if (obj4 is bool && !(bool)obj4)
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
				PropertyInfo property2 = typeof(CardModel).GetProperty("IsPlayable", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (property2 != null)
				{
					object value = property2.GetValue(card, null);
					if (value is bool && !(bool)value)
					{
						return false;
					}
				}
			}
			catch
			{
			}
			return true;
		}

		public static bool IsAffordable(CardModel card, Player player)
		{
			if (card == null || player == null)
			{
				return false;
			}
			try
			{
				if (!CheckIsPlayable(card))
				{
					return false;
				}
				PlayerCombatState playerCombatState = player.PlayerCombatState;
				if (playerCombatState == null)
				{
					return false;
				}
				try
				{
					UnplayableReason reason;
					if (!playerCombatState.HasEnoughResourcesFor(card, out reason))
					{
						return false;
					}
				}
				catch
				{
					int energy = playerCombatState.Energy;
					int num = GetCardEnergyCost(card) + AfflictionSemanticRegistry.GetEffectiveCostDelta(card);
					if (num > energy)
					{
						return false;
					}
					try
					{
						int currentStarCost = card.CurrentStarCost;
						if (currentStarCost > 0 && playerCombatState.Stars < currentStarCost)
						{
							return false;
						}
					}
					catch
					{
					}
				}
				int energy2 = playerCombatState.Energy;
				if (energy2 <= 0)
				{
					int num = GetCardEnergyCost(card) + AfflictionSemanticRegistry.GetEffectiveCostDelta(card);
					if (num > 0)
					{
						return false;
					}
					try
					{
						int currentStarCost = card.CurrentStarCost;
						if (currentStarCost > 0 && playerCombatState.Stars < currentStarCost)
						{
							return false;
						}
					}
					catch
					{
					}
				}
				return true;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] IsAffordable error: " + ex.Message);
				return false;
			}
		}

		public static bool CanCardBePlayedByPlayer(CardModel card, Player player)
		{
			if (card == null || player == null)
			{
				return false;
			}
			if (!CheckIsPlayable(card))
			{
				return false;
			}
			if (!IsAffordable(card, player))
			{
				return false;
			}
			if (IsInCombat())
			{
				try
				{
					if (!card.CanPlay())
					{
						return false;
					}
				}
				catch
				{
				}
			}
			return true;
		}

		public static bool HasEnemyHarmfulStatus(CombatState state)
		{
			if (state == null || state.Enemies == null)
			{
				return false;
			}
			try
			{
				foreach (Creature enemy in state.Enemies)
				{
					if (enemy == null || !enemy.IsAlive)
					{
						continue;
					}
					IReadOnlyList<PowerModel> powers = enemy.Powers;
					if (powers == null)
					{
						continue;
					}
					foreach (PowerModel item in powers)
					{
						if (item != null && item.Amount > 0)
						{
							string name = item.GetType().Name;
							if (name.IndexOf("Vulnerable", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Weak", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Frail", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Poison", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("StrengthDown", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Shackled", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Disarm", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Constricted", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("CorpseExplosion", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Doom", StringComparison.OrdinalIgnoreCase) >= 0)
							{
								return true;
							}
						}
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] HasEnemyHarmfulStatus error: " + ex.Message);
			}
			return false;
		}

		public static bool HasEnemyDebuff(CombatState state)
		{
			return HasEnemyHarmfulStatus(state);
		}

		public static bool HasP2ReceivedBuffOrResources(CombatState state, Player player2)
		{
			if (player2 == null)
			{
				return false;
			}
			try
			{
				Creature creature = player2.Creature;
				if (creature != null)
				{
					if (creature.Block > 0)
					{
						return true;
					}
					if (creature.Powers != null)
					{
						foreach (PowerModel power in creature.Powers)
						{
							if (power != null && power.Amount > 0)
							{
								string name = power.GetType().Name;
								if (name.IndexOf("Strength", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Buffer", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("PlatedArmor", StringComparison.OrdinalIgnoreCase) >= 0)
								{
									return true;
								}
							}
						}
					}
				}
				PlayerCombatState playerCombatState = player2.PlayerCombatState;
				if (playerCombatState != null)
				{
					if (P2TurnStartEnergy >= 0 && playerCombatState.Energy > P2TurnStartEnergy)
					{
						return true;
					}
					if (P2TurnStartHandCount > 0 && playerCombatState.Hand != null && playerCombatState.Hand.Cards != null && playerCombatState.Hand.Cards.Count > P2TurnStartHandCount)
					{
						return true;
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] HasP2ReceivedBuffOrResources error: " + ex.Message);
			}
			return false;
		}

		public static int GetCardBaseDamage(CardModel card)
		{
			if (card == null)
			{
				return 0;
			}
			try
			{
				DynamicVarSet dynamicVars = card.DynamicVars;
				if (dynamicVars != null)
				{
					if (dynamicVars.Damage != null)
					{
						return Convert.ToInt32(dynamicVars.Damage.BaseValue);
					}
					if (dynamicVars.CalculatedDamage != null)
					{
						return Convert.ToInt32(dynamicVars.CalculatedDamage.BaseValue);
					}
					if (dynamicVars.ContainsKey("Damage"))
					{
						DynamicVar dynamicVar = dynamicVars["Damage"];
						if (dynamicVar != null)
						{
							return Convert.ToInt32(dynamicVar.BaseValue);
						}
					}
				}
			}
			catch
			{
			}
			try
			{
				PropertyInfo property = card.GetType().GetProperty("CanonicalVars", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (property != null)
				{
					IEnumerable enumerable = property.GetValue(card) as IEnumerable;
					if (enumerable != null)
					{
						foreach (object item in enumerable)
						{
							if (item == null)
							{
								continue;
							}
							PropertyInfo property2 = item.GetType().GetProperty("Name");
							if (!(property2 != null))
							{
								continue;
							}
							string a = property2.GetValue(item) as string;
							if (string.Equals(a, "Damage", StringComparison.OrdinalIgnoreCase))
							{
								PropertyInfo property3 = item.GetType().GetProperty("BaseValue");
								if (property3 != null)
								{
									return Convert.ToInt32(property3.GetValue(item));
								}
							}
						}
					}
				}
			}
			catch
			{
			}
			return 0;
		}

		public static int CalculateMaxAffordableDamageWithEnergy(Player player, int availableEnergy)
		{
			if (player == null || availableEnergy <= 0)
			{
				return 0;
			}
			try
			{
				CardPile pile = PileType.Hand.GetPile(player);
				IReadOnlyList<CardModel> readOnlyList = ((pile != null && pile.Cards != null) ? pile.Cards : null);
				if (readOnlyList == null || readOnlyList.Count == 0)
				{
					return 0;
				}
				List<KeyValuePair<int, int>> list = new List<KeyValuePair<int, int>>();
				foreach (CardModel item in readOnlyList)
				{
					if (item != null && IsAttack(item) && CheckIsPlayable(item))
					{
						int key = Math.Max(0, GetCardEnergyCost(item));
						int cardBaseDamage = GetCardBaseDamage(item);
						if (cardBaseDamage > 0)
						{
							list.Add(new KeyValuePair<int, int>(key, cardBaseDamage));
						}
					}
				}
				if (list.Count == 0)
				{
					return 0;
				}
				int[] array = new int[availableEnergy + 1];
				for (int i = 0; i < list.Count; i++)
				{
					int key = list[i].Key;
					int cardBaseDamage = list[i].Value;
					for (int num = availableEnergy; num >= key; num--)
					{
						if (array[num - key] + cardBaseDamage > array[num])
						{
							array[num] = array[num - key] + cardBaseDamage;
						}
					}
				}
				return array[availableEnergy];
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CalculateMaxAffordableDamageWithEnergy error: " + ex);
				return 0;
			}
		}

		public static int CalculateMaxAffordableDamage(Player player)
		{
			if (player == null || player.PlayerCombatState == null)
			{
				return 0;
			}
			return CalculateMaxAffordableDamageWithEnergy(player, player.PlayerCombatState.Energy);
		}

		public static bool IsEnemyVulnerable(Creature enemy)
		{
			if (enemy == null || enemy.Powers == null)
			{
				return false;
			}
			try
			{
				foreach (PowerModel power in enemy.Powers)
				{
					if (power != null && power.Amount > 0)
					{
						string name = power.GetType().Name;
						if (name.IndexOf("Vulnerable", StringComparison.OrdinalIgnoreCase) >= 0)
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

		public static bool CheckJointLethalPush(CombatState state, Player player1, Player player2, out string lethalInfo)
		{
			lethalInfo = "";
			if (state == null || state.Enemies == null || player1 == null || player2 == null)
			{
				return false;
			}
			if (player1.Creature == null || !player1.Creature.IsAlive)
			{
				return false;
			}
			if (player2.Creature == null || !player2.Creature.IsAlive)
			{
				return false;
			}
			try
			{
				int num = CalculateMaxAffordableDamage(player2);
				if (num <= 0)
				{
					return false;
				}
				int num2 = CalculateMaxAffordableDamage(player1);
				foreach (Creature enemy in state.Enemies)
				{
					if (enemy != null && enemy.IsAlive && enemy.CurrentHp > 0)
					{
						double num3 = (IsEnemyVulnerable(enemy) ? 1.5 : 1.0);
						int num4 = (int)Math.Floor((double)num2 * num3) + (int)Math.Floor((double)num * num3);
						if (num4 >= enemy.CurrentHp)
						{
							lethalInfo = string.Format("enemy={0} est_p1={1} est_p2={2} mult={3} hp={4}", enemy.CombatId, num2, num, num3.ToString("0.0", CultureInfo.InvariantCulture), enemy.CurrentHp);
							GD.Print(string.Format("[AiTeammate][Coord] joint-lethal-push {0}", lethalInfo));
							return true;
						}
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckJointLethalPush error: " + ex);
			}
			return false;
		}

		public static CoordinatorDecision EvaluateDecision(CombatManager cm, CombatState state, Player player1, Player player2, out string reason)
		{
			reason = "";
			if (player1 == null || player2 == null)
			{
				reason = "missing player";
				return CoordinatorDecision.Immediate;
			}
			if (player1.Creature == null || !player1.Creature.IsAlive)
			{
				reason = "player 1 dead";
				return CoordinatorDecision.Immediate;
			}
			if (player2.Creature == null || !player2.Creature.IsAlive)
			{
				reason = "player 2 dead";
				return CoordinatorDecision.Immediate;
			}
			bool flag = false;
			if (state != null && state.Enemies != null)
			{
				foreach (Creature enemy in state.Enemies)
				{
					if (enemy != null && enemy.IsAlive)
					{
						flag = true;
						break;
					}
				}
			}
			if (!flag)
			{
				reason = "no living enemies";
				return CoordinatorDecision.Immediate;
			}
			string lethalInfo;
			if (CheckJointLethalPush(state, player1, player2, out lethalInfo))
			{
				reason = "joint-lethal-push: " + lethalInfo;
				return CoordinatorDecision.Immediate;
			}
			try
			{
				if (state != null && state.RoundNumber != LastRoundNumber)
				{
					LastRoundNumber = state.RoundNumber;
					HasReleasedThisTurn = false;
					IsWaiting = false;
				}
				PlayerCombatState playerCombatState = player1.PlayerCombatState;
				PlayerCombatState playerCombatState2 = player2.PlayerCombatState;
				if (playerCombatState == null || playerCombatState2 == null)
				{
					reason = "missing player combat state";
					return CoordinatorDecision.Immediate;
				}
				IReadOnlyList<CardModel> readOnlyList = ((playerCombatState.Hand != null) ? playerCombatState.Hand.Cards : null);
				IReadOnlyList<CardModel> readOnlyList2 = ((playerCombatState2.Hand != null) ? playerCombatState2.Hand.Cards : null);
				string setupType;
				try
				{
					List<string> list = new List<string>();
					if (readOnlyList != null)
					{
						int num = 0;
						foreach (CardModel item in readOnlyList)
						{
							if (item != null)
							{
								string arg = item.Id.ToString();
								string arg2 = (CardIsTeamSetup(item, out setupType) ? ("setup:Y(" + setupType + ")") : "setup:N");
								bool flag2 = IsAffordable(item, player1);
								list.Add(string.Format("{0}({1}/可付:{2})", arg, arg2, flag2 ? "Y" : "N"));
								num++;
								if (num >= 8)
								{
									break;
								}
							}
						}
					}
					List<string> list2 = new List<string>();
					if (readOnlyList2 != null)
					{
						int num = 0;
						foreach (CardModel item2 in readOnlyList2)
						{
							if (item2 != null)
							{
								string arg = item2.Id.ToString();
								bool flag3 = IsAttack(item2);
								string arg2 = (CardIsTeamSetup(item2, out setupType) ? ("setup:Y(" + setupType + ")") : "setup:N");
								list2.Add(string.Format("{0}(attack:{1}/{2})", arg, flag3 ? "Y" : "N", arg2));
								num++;
								if (num >= 8)
								{
									break;
								}
							}
						}
					}
					GD.Print("[AiTeammate][Coord] Hand Audit: P1=[" + string.Join(", ", list) + "], P2=[" + string.Join(", ", list2) + "]");
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Coord] Hand audit log error: " + ex.Message);
				}
				bool flag4 = false;
				if (readOnlyList2 != null)
				{
					foreach (CardModel item3 in readOnlyList2)
					{
						if (item3 != null && IsAttack(item3) && IsAffordable(item3, player2))
						{
							flag4 = true;
							break;
						}
					}
				}
				bool flag5 = false;
				if (readOnlyList2 != null)
				{
					foreach (CardModel item4 in readOnlyList2)
					{
						if (item4 != null && CardIsTeamSetup(item4, out setupType) && IsAffordable(item4, player2))
						{
							flag5 = true;
							break;
						}
					}
				}
				bool flag6 = false;
				string text = "";
				int num2 = int.MaxValue;
				if (readOnlyList != null)
				{
					foreach (CardModel item5 in readOnlyList)
					{
						if (item5 != null && CheckIsPlayable(item5) && CardIsTeamSetup(item5, out setupType))
						{
							int cardEnergyCost = GetCardEnergyCost(item5);
							if (cardEnergyCost < num2)
							{
								num2 = cardEnergyCost;
							}
							if (IsAffordable(item5, player1))
							{
								flag6 = true;
								text = setupType;
							}
						}
					}
				}
				CheapestP1DebuffCost = num2;
				if (flag6 && flag4)
				{
					reason = "P1 has affordable setup (" + text + ") and P2 has affordable attack";
					return CoordinatorDecision.Wait;
				}
				if (!flag6 && flag5)
				{
					reason = "ai-setup";
					return CoordinatorDecision.ImmediateSetup;
				}
				reason = "conditions not met (p1Setup=" + flag6 + ", p2Attack=" + flag4 + ", p2Setup=" + flag5 + ", p1Debuff=" + flag6 + ", p2Debuff=" + flag5 + ")";
				return CoordinatorDecision.Immediate;
			}
			catch (Exception ex2)
			{
				GD.PrintErr("[AiTeammate][Coord] EvaluateDecision exception, fail-open to Immediate: " + ex2);
				reason = "exception: " + ex2.Message;
				return CoordinatorDecision.Immediate;
			}
		}

		public static void CleanHangingDeployment()
		{
			try
			{
				IsSuppressingCancelHook = true;
				Type type = AccessTools.TypeByName("CombatSolver.SolverController");
				if (CancelDeploymentMethod == null && type != null)
				{
					CancelDeploymentMethod = AccessTools.Method(type, "CancelDeployment");
				}
				if (CancelDeploymentMethod != null)
				{
					CancelDeploymentMethod.Invoke(null, null);
				}
				else if (type != null)
				{
					if (DeploymentField == null)
					{
						DeploymentField = AccessTools.Field(type, "_deployment");
					}
					if (DeploymentField != null)
					{
						DeploymentField.SetValue(null, null);
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CleanHangingDeployment error: " + ex.Message);
			}
			finally
			{
				IsSuppressingCancelHook = false;
				IsDeploying = false;
			}
		}

		public static bool IsFullAutoEnabled()
		{
			try
			{
				Type type = AccessTools.TypeByName("CombatSolver.SolverController");
				if (type == null)
				{
					return true;
				}
				if (CombatField == null)
				{
					CombatField = AccessTools.Field(type, "_combat");
				}
				if (CombatField != null)
				{
					object value = CombatField.GetValue(null);
					if (value != null)
					{
						MethodInfo methodInfo = AccessTools.PropertyGetter(value.GetType(), "FullAutoEnabled") ?? AccessTools.Method(value.GetType(), "get_FullAutoEnabled", Type.EmptyTypes);
						if (methodInfo != null)
						{
							return (bool)methodInfo.Invoke(value, null);
						}
					}
				}
			}
			catch
			{
			}
			return true;
		}

		public static void EnsureFullAutoEnabled()
		{
			try
			{
				Type type = AccessTools.TypeByName("CombatSolver.SolverController");
				if (type == null)
				{
					return;
				}
				if (CombatField == null)
				{
					CombatField = AccessTools.Field(type, "_combat");
				}
				if (CombatField != null)
				{
					object value = CombatField.GetValue(null);
					if (value != null)
					{
						MethodInfo methodInfo = AccessTools.PropertySetter(value.GetType(), "FullAutoEnabled") ?? AccessTools.Method(value.GetType(), "set_FullAutoEnabled", new Type[1] { typeof(bool) });
						if (methodInfo != null)
						{
							methodInfo.Invoke(value, new object[1] { true });
							return;
						}
					}
				}
				object cachedSolverController = CachedSolverController;
				if (cachedSolverController == null)
				{
					return;
				}
				MethodInfo methodInfo2 = AccessTools.Method(cachedSolverController.GetType(), "SetFullAuto");
				if (methodInfo2 != null)
				{
					ParameterInfo[] parameters = methodInfo2.GetParameters();
					if (parameters.Length == 1 && parameters[0].ParameterType == typeof(bool))
					{
						methodInfo2.Invoke(cachedSolverController, new object[1] { true });
					}
					else if (parameters.Length == 2)
					{
						CombatManager instance = CombatManager.Instance;
						CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
						methodInfo2.Invoke(cachedSolverController, new object[2] { combatState, true });
					}
					else if (parameters.Length == 3)
					{
						CombatManager instance = CombatManager.Instance;
						CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
						methodInfo2.Invoke(cachedSolverController, new object[3] { null, combatState, true });
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] EnsureFullAutoEnabled error: " + ex.Message);
			}
		}

		public static void CheckFullAutoGuard()
		{
			try
			{
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null || combatState.Players == null || combatState.Players.Count < 2 || FlowCoordinator.CheckCombatReviewPause(combatState))
				{
					return;
				}
				Player player = combatState.Players[combatState.Players.Count - 1];
				if (player == null || player.Creature == null || !player.Creature.IsAlive)
				{
					return;
				}
				if (!IsFullAutoEnabled() && LastFullAutoEnsureTurn != TurnNumber && FlowCoordinator.AutoCardRewardEnabled)
				{
					LastFullAutoEnsureTurn = TurnNumber;
					EnsureFullAutoEnabled();
					GD.Print("[AiTeammate][Coord] full-auto-reenabled turn=" + TurnNumber);
				}
				string reason;
				if ((PendingDeferredHandCheckAfterP2 || P2ResidueStartTime != DateTime.MinValue || BlankHandStartTime != DateTime.MinValue) && !IsInP2HandDeferredPeriod(out reason))
				{
					CheckHandOwnershipGuard(DateTime.UtcNow);
					if (P2ResidueStartTime == DateTime.MinValue && BlankHandStartTime == DateTime.MinValue)
					{
						PendingDeferredHandCheckAfterP2 = false;
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckFullAutoGuard error: " + ex.Message);
			}
		}

		public static void CheckAutonomousTurnEvaluation(DateTime now)
		{
			try
			{
				if (!WaitEnabled || HasAutonomousEvaluatedThisTurn || HasEvaluatedThisTurn || IsPreCombatOrLoading || TurnStartTime == DateTime.MinValue)
				{
					return;
				}
				CombatState cs = ((CombatManager.Instance != null) ? CombatManager.Instance.DebugOnlyGetState() : null);
				if (FlowCoordinator.CheckCombatReviewPause(cs))
				{
					FreezeReviewWatchdogTimers(now);
				}
				else
				{
					if ((now - TurnStartTime).TotalSeconds < 2.5 || DeploySeenThisTurn || HasEnteredDeployPrefixThisTurn || IsDeploying || HasCompletedDeploymentThisTurn)
					{
						return;
					}
					CombatManager instance = CombatManager.Instance;
					if (instance == null)
					{
						return;
					}
					CombatState combatState = instance.DebugOnlyGetState();
					if (combatState == null || combatState.Players == null || combatState.Players.Count < 2 || FlowCoordinator.CheckCombatReviewPause(combatState))
					{
						return;
					}
					Player player = combatState.Players[0];
					Player player2 = combatState.Players[combatState.Players.Count - 1];
					if (player == null || player2 == null || player2.Creature == null || !player2.Creature.IsAlive)
					{
						return;
					}
					HasAutonomousEvaluatedThisTurn = true;
					HasEvaluatedThisTurn = true;
					EvaluatedPath = "gatekeeper";
					string reason;
					CoordinatorDecision coordinatorDecision = EvaluateDecision(instance, combatState, player, player2, out reason);
					GD.Print(string.Concat("[AiTeammate][Coord] eval-path=gatekeeper decision=", coordinatorDecision, " (", reason, ")"));
					if (coordinatorDecision == CoordinatorDecision.Wait)
					{
						if (HasEnemyDebuff(combatState))
						{
							GD.Print("[AiTeammate][Coord] eval-path=gatekeeper: enemy already debuffed, skipping wait and kicking recalculation");
							KickSolverRecalculation(combatState, "autonomous-enemy-already-debuffed");
							return;
						}
						IsWaiting = true;
						WaitStartTime = now;
						HasReleasedThisTurn = false;
						CleanHangingDeployment();
						GD.Print("[AiTeammate][Coord] Autonomous wait armed (trigger=autonomous-wait, timeout=" + WaitTimeoutSeconds.ToString("F1") + "s)");
					}
					else
					{
						string text = ((reason != null && reason.IndexOf("joint-lethal-push", StringComparison.OrdinalIgnoreCase) >= 0) ? "autonomous-joint-lethal-push" : "autonomous-immediate");
						GD.Print("[AiTeammate][Coord] eval-path=gatekeeper: kicking search with deployWhenReady=true (" + text + ")");
						KickSolverRecalculation(combatState, text);
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckAutonomousTurnEvaluation error: " + ex.Message);
			}
		}

		public static MethodInfo FindRequestSearchMethod(Type solverControllerType)
		{
			if (solverControllerType == null)
			{
				return null;
			}
			MethodInfo[] methods = solverControllerType.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
			MethodInfo[] array = methods;
			foreach (MethodInfo methodInfo in array)
			{
				if (methodInfo.Name == "RequestSearch")
				{
					return methodInfo;
				}
			}
			return null;
		}

		public static void ResetSolverStateBeforeSearch()
		{
			try
			{
				Type type = AccessTools.TypeByName("CombatSolver.SolverController");
				if (type == null)
				{
					return;
				}
				if (CombatField == null)
				{
					CombatField = AccessTools.Field(type, "_combat");
				}
				if (CombatField != null)
				{
					object value = CombatField.GetValue(null);
					if (value != null)
					{
						MethodInfo methodInfo = AccessTools.PropertySetter(value.GetType(), "RouteFrozen") ?? AccessTools.Method(value.GetType(), "set_RouteFrozen", new Type[1] { typeof(bool) });
						if (methodInfo != null)
						{
							methodInfo.Invoke(value, new object[1] { false });
						}
						MethodInfo methodInfo2 = AccessTools.PropertySetter(value.GetType(), "AutomaticSearchPaused") ?? AccessTools.Method(value.GetType(), "set_AutomaticSearchPaused", new Type[1] { typeof(bool) });
						if (methodInfo2 != null)
						{
							methodInfo2.Invoke(value, new object[1] { false });
						}
					}
				}
				MethodInfo methodInfo3 = AccessTools.Method(type, "CancelSearch");
				if (methodInfo3 != null)
				{
					methodInfo3.Invoke(null, null);
				}
				MethodInfo methodInfo4 = AccessTools.Method(type, "CancelDeferredSearch");
				if (methodInfo4 != null)
				{
					methodInfo4.Invoke(null, null);
				}
				CleanHangingDeployment();
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] ResetSolverStateBeforeSearch error: " + ex.Message);
			}
		}

		public static void TryInvokeResetCore()
		{
			try
			{
				Type type = AccessTools.TypeByName("CombatSolver.SolverController");
				if (!(type != null))
				{
					return;
				}
				MethodInfo methodInfo = AccessTools.Method(type, "ResetCore");
				if (methodInfo != null)
				{
					ParameterInfo[] parameters = methodInfo.GetParameters();
					if (parameters.Length == 0)
					{
						methodInfo.Invoke(null, null);
						GD.Print("[AiTeammate][Coord] ResetCore invoked successfully.");
					}
					else if (parameters.Length == 1 && parameters[0].ParameterType.IsEnum)
					{
						object obj = Enum.ToObject(parameters[0].ParameterType, 0);
						methodInfo.Invoke(null, new object[1] { obj });
						GD.Print("[AiTeammate][Coord] ResetCore(0) invoked successfully.");
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] TryInvokeResetCore error: " + ex);
			}
		}

		public static MethodInfo ResolveLiveRequestSearchMethod()
		{
			try
			{
				NGame instance = NGame.Instance;
				Type type = ((instance != null) ? instance.GetType() : typeof(NGame));
				Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
				foreach (Assembly assembly in assemblies)
				{
					if (!(assembly.GetName().Name == "CombatSolver"))
					{
						continue;
					}
					Type type2 = assembly.GetType("CombatSolver.SolverController");
					if (!(type2 != null))
					{
						continue;
					}
					MethodInfo[] methods = type2.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
					MethodInfo[] array = methods;
					foreach (MethodInfo methodInfo in array)
					{
						if (methodInfo.Name == "RequestSearch")
						{
							ParameterInfo[] parameters = methodInfo.GetParameters();
							if (parameters.Length >= 4 && parameters[0].ParameterType == type)
							{
								return methodInfo;
							}
						}
					}
				}
				assemblies = AppDomain.CurrentDomain.GetAssemblies();
				foreach (Assembly assembly in assemblies)
				{
					if (!(assembly.GetName().Name == "CombatSolver"))
					{
						continue;
					}
					Type type2 = assembly.GetType("CombatSolver.SolverController");
					if (!(type2 != null))
					{
						continue;
					}
					MethodInfo[] methods = type2.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
					MethodInfo[] array = methods;
					foreach (MethodInfo methodInfo in array)
					{
						if (methodInfo.Name == "RequestSearch")
						{
							ParameterInfo[] parameters = methodInfo.GetParameters();
							if (parameters.Length >= 4 && parameters[0].ParameterType.Assembly == type.Assembly)
							{
								return methodInfo;
							}
						}
					}
				}
				assemblies = AppDomain.CurrentDomain.GetAssemblies();
				foreach (Assembly assembly in assemblies)
				{
					if (!(assembly.GetName().Name == "CombatSolver"))
					{
						continue;
					}
					Type type2 = assembly.GetType("CombatSolver.SolverController");
					if (!(type2 != null))
					{
						continue;
					}
					MethodInfo[] methods = type2.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
					MethodInfo[] array = methods;
					foreach (MethodInfo methodInfo in array)
					{
						if (methodInfo.Name == "RequestSearch")
						{
							return methodInfo;
						}
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] ResolveLiveRequestSearchMethod error: " + ex.Message);
			}
			return RequestSearchMethod;
		}

		public static bool InvokeLiveRequestSearch(CombatState state, string trigger)
		{
			try
			{
				if (state == null)
				{
					CombatManager instance = CombatManager.Instance;
					if (instance != null)
					{
						state = instance.DebugOnlyGetState();
					}
				}
				try
				{
					ShadowCoordinator.OnSearchRequested(state, TurnNumber);
				}
				catch
				{
				}
				try
				{
					DualSimKernelProbe.TryRunProbe(state);
				}
				catch
				{
				}
				MethodInfo methodInfo = ResolveLiveRequestSearchMethod();
				if (methodInfo != null && state != null)
				{
					ParameterInfo[] parameters = methodInfo.GetParameters();
					object[] array = new object[parameters.Length];
					for (int i = 0; i < parameters.Length; i++)
					{
						ParameterInfo parameterInfo = parameters[i];
						Type parameterType = parameterInfo.ParameterType;
						if (parameterType.Name == "CombatState" || parameterType.IsAssignableFrom(typeof(CombatState)) || parameterType.Name.Contains("CombatState"))
						{
							array[i] = state;
						}
						else if (parameterType.Name == "NGame" || typeof(Node).IsAssignableFrom(parameterType) || parameterInfo.Name == "host")
						{
							object obj3 = null;
							if (parameterType == typeof(NGame))
							{
								obj3 = NGame.Instance;
							}
							else
							{
								try
								{
									PropertyInfo property = parameterType.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy);
									if (property != null)
									{
										obj3 = property.GetValue(null, null);
									}
									if (obj3 == null)
									{
										FieldInfo fieldInfo = parameterType.GetField("<Instance>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy) ?? parameterType.GetField("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy);
										if (fieldInfo != null)
										{
											obj3 = fieldInfo.GetValue(null);
										}
									}
								}
								catch
								{
								}
								if (obj3 == null)
								{
									obj3 = NGame.Instance;
								}
							}
							array[i] = obj3 ?? CombatManager.Instance;
						}
						else if (parameterType.IsEnum || parameterInfo.Name.Contains("reason") || parameterType.Name.Contains("Reason"))
						{
							object obj5 = null;
							try
							{
								foreach (object value in Enum.GetValues(parameterType))
								{
									if (value.ToString().IndexOf("Manual", StringComparison.OrdinalIgnoreCase) >= 0)
									{
										obj5 = value;
										break;
									}
								}
							}
							catch
							{
							}
							array[i] = obj5 ?? Enum.ToObject(parameterType, 0);
						}
						else if (parameterType == typeof(bool))
						{
							array[i] = true;
						}
						else
						{
							array[i] = null;
						}
					}
					methodInfo.Invoke(null, array);
					RecalcSucceeded = true;
					return true;
				}
				GD.PrintErr("[AiTeammate][Coord] KickSolverRecalculation failed: missing method or controller, attempting ResetCore");
				TryInvokeResetCore();
				return false;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] KickSolverRecalculation exception: " + ex);
				TryInvokeResetCore();
				return false;
			}
		}

		public static void KickSolverRecalculation(CombatState state, string trigger)
		{
		}

		public static void RefreshPlayerHandVisuals(CombatState state)
		{
			try
			{
				if (IsDeploying || LocalContext.NetId != GetPlayer1NetId())
				{
					return;
				}
				bool suppressControlSwitchUi = ModEntry.SuppressControlSwitchUi;
				ModEntry.SuppressControlSwitchUi = true;
				try
				{
					if (state == null)
					{
						CombatManager instance = CombatManager.Instance;
						if (instance != null)
						{
							state = instance.DebugOnlyGetState();
						}
					}
					NPlayerHand instance2 = NPlayerHand.Instance;
					if (instance2 == null)
					{
						return;
					}
					if (IsPlayer1HandBusy(instance2))
					{
						_handVisualsDirty = true;
						return;
					}
					ulong player1NetId = GetPlayer1NetId();
					IReadOnlyList<NHandCardHolder> activeHolders = instance2.ActiveHolders;
					if (activeHolders == null)
					{
						return;
					}
					foreach (NHandCardHolder item in activeHolders)
					{
						if (item != null)
						{
							NHandCardHolder nHandCardHolder = item;
							if (nHandCardHolder != null && nHandCardHolder.CardModel != null && nHandCardHolder.CardModel.Owner != null && nHandCardHolder.CardModel.Owner.NetId == player1NetId)
							{
								nHandCardHolder.UpdateCard();
							}
						}
					}
					_handVisualsDirty = false;
				}
				finally
				{
					ModEntry.SuppressControlSwitchUi = suppressControlSwitchUi;
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate] RefreshPlayerHandVisuals error: " + ex.Message);
			}
		}

		public static void CheckHandOwnershipGuard(DateTime now)
		{
			try
			{
				if (IsDeploying)
				{
					return;
				}
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null || combatState.Players == null || combatState.Players.Count < 2)
				{
					return;
				}
				Player player = combatState.Players[0];
				if (player == null || player.Creature == null)
				{
					return;
				}
				ulong netId = player.NetId;
				bool flag = !player.Creature.IsAlive;
				NPlayerHand instance2 = NPlayerHand.Instance;
				if (instance2 == null)
				{
					return;
				}
				if (!flag && IsPlayer1HandBusy(instance2))
				{
					HandMismatchStartTime = DateTime.MinValue;
					ConsecutiveHandMismatchFrames = 0;
					P2ResidueStartTime = DateTime.MinValue;
					ConsecutiveP2ResidueFrames = 0;
					BlankHandStartTime = DateTime.MinValue;
					ConsecutiveBlankHandFrames = 0;
					LastHandOwnershipDeferredReason = "p1-card-play-in-progress";
					return;
				}
				string reason;
				if (IsInP2HandDeferredPeriod(out reason))
				{
					if (reason != LastHandOwnershipDeferredReason || (now - LastHandOwnershipDeferredLogTime).TotalMilliseconds >= 500.0)
					{
						LastHandOwnershipDeferredReason = reason;
						LastHandOwnershipDeferredLogTime = now;
						GD.Print(string.Format("[AiTeammate][Coord] hand-ownership-check-deferred owner=P2 reason={0}", reason));
					}
					HandMismatchStartTime = DateTime.MinValue;
					ConsecutiveHandMismatchFrames = 0;
					P2ResidueStartTime = DateTime.MinValue;
					ConsecutiveP2ResidueFrames = 0;
					BlankHandStartTime = DateTime.MinValue;
					ConsecutiveBlankHandFrames = 0;
					return;
				}
				IReadOnlyList<NHandCardHolder> activeHolders = instance2.ActiveHolders;
				bool flag2 = false;
				if (activeHolders != null)
				{
					for (int i = 0; i < activeHolders.Count; i++)
					{
						NHandCardHolder nHandCardHolder = activeHolders[i];
						if (nHandCardHolder != null && nHandCardHolder.CardModel != null && nHandCardHolder.CardModel.Owner != null && IsP2Target(nHandCardHolder.CardModel.Owner.NetId))
						{
							flag2 = true;
							break;
						}
					}
				}
				if (flag2)
				{
					BlankHandStartTime = DateTime.MinValue;
					ConsecutiveBlankHandFrames = 0;
					if (P2ResidueStartTime == DateTime.MinValue)
					{
						P2ResidueStartTime = now;
					}
					ConsecutiveP2ResidueFrames++;
					double totalMilliseconds = (now - P2ResidueStartTime).TotalMilliseconds;
					if (!(totalMilliseconds >= 250.0) || ConsecutiveP2ResidueFrames < 3)
					{
						return;
					}
					P2ResidueStartTime = DateTime.MinValue;
					ConsecutiveP2ResidueFrames = 0;
					HasSelfHealedHandThisTurn = true;
					LastHandHealTime = now;
					TotalHandRebindHeals++;
					List<NHandCardHolder> list = new List<NHandCardHolder>();
					int num = 0;
					if (activeHolders != null)
					{
						for (int i = 0; i < activeHolders.Count; i++)
						{
							NHandCardHolder nHandCardHolder = activeHolders[i];
							if (nHandCardHolder != null && nHandCardHolder.CardModel != null && nHandCardHolder.CardModel.Owner != null)
							{
								if (IsP2Target(nHandCardHolder.CardModel.Owner.NetId))
								{
									list.Add(nHandCardHolder);
								}
								else
								{
									num++;
								}
							}
						}
					}
					if (list.Count > 0 && num > 0)
					{
						GD.Print(string.Format("[AiTeammate][Coord] p2-card-residue-pruned count={0} p1HoldersRemaining={1}", list.Count, num));
						foreach (NHandCardHolder item in list)
						{
							try
							{
								instance2.RemoveCardHolder(item);
								item.QueueFree();
							}
							catch
							{
							}
						}
						try
						{
							RefreshPlayerHandVisuals(combatState);
							return;
						}
						catch
						{
							return;
						}
					}
					GD.Print(string.Format("[AiTeammate][Coord] p2-card-residue-leak detected in P1 hand, rebinding to P1 (duration={0:F0}ms frames={1})", totalMilliseconds, ConsecutiveP2ResidueFrames));
					RebindHandContainerToPlayer1(instance, combatState, player);
					return;
				}
				P2ResidueStartTime = DateTime.MinValue;
				ConsecutiveP2ResidueFrames = 0;
				int num2 = ((activeHolders != null) ? activeHolders.Count : 0);
				int num3 = 0;
				try
				{
					CardPile pile = PileType.Hand.GetPile(player);
					if (pile != null && pile.Cards != null)
					{
						num3 = pile.Cards.Count;
					}
				}
				catch
				{
				}
				if (num2 > 0)
				{
					BlankHandStartTime = DateTime.MinValue;
					ConsecutiveBlankHandFrames = 0;
					HandMismatchStartTime = DateTime.MinValue;
					ConsecutiveHandMismatchFrames = 0;
					LastHandOwnershipDeferredReason = null;
				}
				else if (num3 > 0 && !flag && !IsPlayer1HandBusy(instance2))
				{
					if (BlankHandStartTime == DateTime.MinValue)
					{
						BlankHandStartTime = now;
					}
					ConsecutiveBlankHandFrames++;
					double totalMilliseconds2 = (now - BlankHandStartTime).TotalMilliseconds;
					if (totalMilliseconds2 >= 500.0 && ConsecutiveBlankHandFrames >= 5)
					{
						BlankHandStartTime = DateTime.MinValue;
						ConsecutiveBlankHandFrames = 0;
						HasSelfHealedHandThisTurn = true;
						LastHandHealTime = now;
						TotalHandRebindHeals++;
						GD.Print(string.Format("[AiTeammate][Coord] blank-hand-leak detected (modelCards={0}, uiHolders=0), rebinding to P1 (duration={1:F0}ms frames={2})", num3, totalMilliseconds2, ConsecutiveBlankHandFrames));
						RebindHandContainerToPlayer1(instance, combatState, player);
					}
				}
				else
				{
					BlankHandStartTime = DateTime.MinValue;
					ConsecutiveBlankHandFrames = 0;
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckHandOwnershipGuard error: " + ex);
			}
		}

		public static void RebindHandContainerToPlayer1(CombatManager cm, CombatState state, Player player1)
		{
			if (IsTerminalCombatFinalized || AreAllPlayersDead())
			{
				LogTerminalCombatFinalized("all-players-dead");
				return;
			}
			if (player1 != null && player1.Creature != null && player1.Creature.IsAlive)
			{
				NPlayerHand instance = NPlayerHand.Instance;
				if (instance != null && IsPlayer1HandBusy(instance))
				{
					GD.Print("[AiTeammate][Coord] RebindHandContainerToPlayer1 deferred: P1 card play in progress");
					return;
				}
			}
			P1InputLockDepth++;
			GD.Print("[AiTeammate][Coord] input-lock-window begin=hand-rebuild");
			bool suppressControlSwitchUi = ModEntry.SuppressControlSwitchUi;
			ModEntry.SuppressControlSwitchUi = false;
			try
			{
				if (player1 == null)
				{
					return;
				}
				bool flag = player1.Creature == null || !player1.Creature.IsAlive;
				NPlayerHand instance2 = NPlayerHand.Instance;
				if (instance2 == null)
				{
					return;
				}
				try
				{
					bool handBusyNow = IsPlayer1HandBusy(instance2);
					bool boundToBot = IsHandConfirmedBoundToBot(instance2);
					if (ShouldAllowCancelAllCardPlayOnRebind(FlowCoordinator.IsMobilePlatform(), handBusyNow, boundToBot))
					{
						instance2.CancelAllCardPlay();
					}
				}
				catch
				{
				}
				List<Node> list = new List<Node>();
				try
				{
					IReadOnlyList<NHandCardHolder> activeHolders = instance2.ActiveHolders;
					if (activeHolders != null)
					{
						foreach (NHandCardHolder item in activeHolders)
						{
							if (item != null && GodotObject.IsInstanceValid(item) && !list.Contains(item))
							{
								list.Add(item);
							}
						}
					}
				}
				catch
				{
				}
				try
				{
					PropertyInfo propertyInfo = AccessTools.Property(instance2.GetType(), "Holders");
					IEnumerable enumerable = ((propertyInfo != null) ? (propertyInfo.GetValue(instance2, null) as IEnumerable) : null);
					if (enumerable != null)
					{
						foreach (object item2 in enumerable)
						{
							Node node = item2 as Node;
							if (node != null && GodotObject.IsInstanceValid(node) && !list.Contains(node))
							{
								list.Add(node);
							}
						}
					}
				}
				catch
				{
				}
				Control cardHolderContainer = instance2.CardHolderContainer;
				if (cardHolderContainer != null && GodotObject.IsInstanceValid(cardHolderContainer))
				{
					try
					{
						Array<Node> children = cardHolderContainer.GetChildren();
						if (children != null)
						{
							foreach (Node item3 in children)
							{
								if (item3 != null && GodotObject.IsInstanceValid(item3) && !list.Contains(item3))
								{
									list.Add(item3);
								}
							}
						}
					}
					catch
					{
					}
				}
				try
				{
					Array<Node> children2 = instance2.GetChildren();
					if (children2 != null)
					{
						foreach (Node item4 in children2)
						{
							if (item4 != null && GodotObject.IsInstanceValid(item4))
							{
								string name = item4.GetType().Name;
								if ((item4 is NHandCardHolder || name == "NCardPlay" || name.Contains("CardHolder")) && !list.Contains(item4))
								{
									list.Add(item4);
								}
							}
						}
					}
				}
				catch
				{
				}
				try
				{
					FieldInfo fieldInfo = AccessTools.Field(instance2.GetType(), "_holdersAwaitingQueue");
					if (fieldInfo != null)
					{
						IEnumerable enumerable2 = fieldInfo.GetValue(instance2) as IEnumerable;
						if (enumerable2 != null)
						{
							foreach (object item5 in enumerable2)
							{
								Node node2 = item5 as Node;
								if (node2 != null && GodotObject.IsInstanceValid(node2) && !list.Contains(node2))
								{
									list.Add(node2);
								}
							}
						}
					}
					FieldInfo fieldInfo2 = AccessTools.Field(instance2.GetType(), "_selectedHandCardContainer");
					if (fieldInfo2 != null)
					{
						Node node3 = fieldInfo2.GetValue(instance2) as Node;
						if (node3 != null && GodotObject.IsInstanceValid(node3))
						{
							Array<Node> children3 = node3.GetChildren();
							if (children3 != null)
							{
								foreach (Node item6 in children3)
								{
									if (item6 != null && GodotObject.IsInstanceValid(item6) && !list.Contains(item6))
									{
										list.Add(item6);
									}
								}
							}
						}
					}
				}
				catch
				{
				}
				int count = list.Count;
				foreach (Node item7 in list)
				{
					try
					{
						if (item7 == null || !GodotObject.IsInstanceValid(item7))
						{
							continue;
						}
						NHandCardHolder nHandCardHolder = item7 as NHandCardHolder;
						if (nHandCardHolder != null)
						{
							try
							{
								instance2.RemoveCardHolder(nHandCardHolder);
							}
							catch
							{
							}
						}
						if (GodotObject.IsInstanceValid(item7))
						{
							Node parent = item7.GetParent();
							if (parent != null)
							{
								parent.RemoveChild(item7);
							}
							item7.QueueFree();
						}
					}
					catch
					{
					}
				}
				try
				{
					FieldInfo fieldInfo = AccessTools.Field(instance2.GetType(), "_holdersAwaitingQueue");
					if (fieldInfo != null)
					{
						IList list2 = fieldInfo.GetValue(instance2) as IList;
						if (list2 != null)
						{
							list2.Clear();
						}
					}
					if (!instance2.InCardPlay)
					{
						FieldInfo fieldInfo3 = AccessTools.Field(instance2.GetType(), "_currentCardPlay");
						if (fieldInfo3 != null)
						{
							fieldInfo3.SetValue(instance2, null);
						}
					}
				}
				catch
				{
				}
				if (!flag)
				{
					try
					{
						if (!ObserverMode.IsObserverOnlyActive())
						{
							LocalContext.NetId = player1.NetId;
						}
					}
					catch
					{
					}
				}
				CardPile pile = PileType.Hand.GetPile(player1);
				int num = ((!flag && pile != null && pile.Cards != null) ? pile.Cards.Count : 0);
				int num2 = ((instance2.ActiveHolders != null) ? instance2.ActiveHolders.Count : 0);
				if (!flag && num2 != num)
				{
					try
					{
						if (instance2.ActiveHolders != null && instance2.ActiveHolders.Count > 0)
						{
							List<NHandCardHolder> list3 = new List<NHandCardHolder>(instance2.ActiveHolders);
							foreach (NHandCardHolder item8 in list3)
							{
								if (item8 != null && GodotObject.IsInstanceValid(item8))
								{
									try
									{
										instance2.RemoveCardHolder(item8);
									}
									catch
									{
									}
									try
									{
										item8.QueueFree();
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
					if (pile != null && pile.Cards != null)
					{
						foreach (CardModel card in pile.Cards)
						{
							if (card != null)
							{
								NCard nCard = NCard.Create(card);
								if (nCard != null)
								{
									instance2.Add(nCard);
								}
							}
						}
					}
				}
				instance2.ForceRefreshCardIndices();
				NCombatRoom instance3 = NCombatRoom.Instance;
				NCombatUi nCombatUi = ((instance3 != null) ? instance3.Ui : null);
				if (nCombatUi != null)
				{
					if (!flag)
					{
						try
						{
							string[] array = new string[3] { "DrawPile", "DiscardPile", "ExhaustPile" };
							for (int i = 0; i < array.Length; i++)
							{
								PropertyInfo propertyInfo2 = AccessTools.Property(nCombatUi.GetType(), array[i]);
								object obj14 = ((propertyInfo2 != null) ? propertyInfo2.GetValue(nCombatUi, null) : null);
								if (obj14 != null)
								{
									MethodInfo methodInfo = AccessTools.Method(obj14.GetType(), "Initialize", new Type[1] { typeof(Player) });
									if (methodInfo != null)
									{
										methodInfo.Invoke(obj14, new object[1] { player1 });
									}
								}
							}
						}
						catch
						{
						}
					}
					if (nCombatUi.EndTurnButton != null)
					{
						FieldInfo fieldInfo4 = AccessTools.Field(nCombatUi.EndTurnButton.GetType(), "_playerHand");
						if (fieldInfo4 != null)
						{
							fieldInfo4.SetValue(nCombatUi.EndTurnButton, flag ? null : pile);
						}
					}
				}
				if (!flag)
				{
					RefreshPlayerHandVisuals(state);
				}
				try
				{
					instance2.ForceRefreshCardIndices();
					if (instance2.ActiveHolders != null)
					{
						foreach (NHandCardHolder activeHolder in instance2.ActiveHolders)
						{
							if (activeHolder == null || !GodotObject.IsInstanceValid(activeHolder))
							{
								continue;
							}
							try
							{
								MethodInfo methodInfo2 = AccessTools.Method(typeof(NHandCardHolder), "StopAnimations");
								if (methodInfo2 != null)
								{
									methodInfo2.Invoke(activeHolder, null);
								}
								activeHolder.SetDefaultTargets();
								activeHolder.Position = activeHolder.TargetPosition;
								activeHolder.SetAngleInstantly(activeHolder.TargetAngle);
								activeHolder.SetScaleInstantly(Vector2.One);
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
				int num3 = ((instance2.ActiveHolders != null) ? instance2.ActiveHolders.Count : 0);
				GD.Print(string.Format("[AiTeammate][Coord] hand-holder-purge-rebuild purged={0} rebuilt={1} p1={2} dead={3}", count, num3, player1.NetId, flag));
				GD.Print("[AiTeammate][Coord] Hand container successfully rebound to Player 1 (" + player1.NetId + "). alive=" + !flag + " cardCount=" + num3 + " purgedNodes=" + count);
				MarkPlayerHandVisualsDirty();
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] RebindHandContainerToPlayer1 error: " + ex);
			}
			finally
			{
				ModEntry.SuppressControlSwitchUi = suppressControlSwitchUi;
				P1InputLockDepth = Math.Max(0, P1InputLockDepth - 1);
				GD.Print("[AiTeammate][Coord] input-lock-window end=hand-rebuild");
			}
		}

		public static bool IsBotControlDiverged(bool isObserverOnly, bool isHybridRoom, ulong localNetId, ulong p1NetId)
		{
			if (isObserverOnly || isHybridRoom) return false;
			if (localNetId == 0UL || localNetId == p1NetId) return false;
			return LocalSquadManager5_209.IsAiBotNetId(localNetId);
		}

		public static void CheckControlDivergenceGuard(DateTime now)
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive() || HybridRoomRoster.HasHybridRealMultiplayerBots())
				{
					ConsecutiveDivergenceTicks = 0;
					TransientIgnoredCount = 0;
					return;
				}
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null || combatState.Players == null || combatState.Players.Count < 2 || FlowCoordinator.CheckCombatReviewPause(combatState))
				{
					return;
				}
				Player player = combatState.Players[0];
				if (player == null || player.Creature == null || !player.Creature.IsAlive)
				{
					ConsecutiveDivergenceTicks = 0;
					TransientIgnoredCount = 0;
					return;
				}
				ulong netId = player.NetId;
				ulong num2 = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
				if (IsBotControlDiverged(ObserverMode.IsObserverOnlyActive(), HybridRoomRoster.HasHybridRealMultiplayerBots(), num2, netId))
				{
					if (P2PendingChoiceCount > 0 || IsP2ActionGatheringChoice(num2))
					{
						ConsecutiveDivergenceTicks = 0;
						TransientIgnoredCount = 0;
						if ((now - LastDivergenceDeferLogTime).TotalSeconds >= 1.5)
						{
							LastDivergenceDeferLogTime = now;
							GD.Print(string.Format("[AiTeammate][Coord] divergence-deferred-during-pending-choice: owner=P{0} pendingChoice={1} gatheringChoice={2}", num2, P2PendingChoiceCount, IsP2ActionGatheringChoice(num2)));
						}
						return;
					}
					ConsecutiveDivergenceTicks++;
					bool flag = ConsecutiveDivergenceTicks >= 3;
					bool flag2 = LastActionExecutedTime == DateTime.MinValue || (now - LastActionExecutedTime).TotalSeconds > 2.0;
					if (!flag || !flag2 || IsDeploying)
					{
						TransientIgnoredCount++;
						if ((now - LastTransientLogTime).TotalSeconds >= 1.5)
						{
							LastTransientLogTime = now;
							GD.Print(string.Format("[AiTeammate][Coord] divergence-transient-ignored x{0}", TransientIgnoredCount));
						}
					}
					else if ((now - LastDivergenceHealTime).TotalSeconds >= 1.0)
					{
						LastDivergenceHealTime = now;
						BattleTraceRecorder.SafePrintErr(string.Format("[AiTeammate][Coord] control-divergence detected (localContext={0}, p1={1}), persistent >=1.5s, recovering control to P1 (logic unsuppressed, UI suppressed)", num2, netId));
						TurnFlowPatches.SwitchControlToPlayer(netId, "wakuu-divergence-heal");
						TurnFlowPatches.RefreshPlayer1CombatUiMinimal();
						ConsecutiveDivergenceTicks = 0;
						TransientIgnoredCount = 0;
					}
				}
				else
				{
					ConsecutiveDivergenceTicks = 0;
					TransientIgnoredCount = 0;
				}
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] CheckControlDivergenceGuard error: " + ex);
			}
		}

		public static int GetPlayerHandCardCount(Player player)
		{
			if (player == null)
			{
				return 0;
			}
			try
			{
				CardPile pile = PileType.Hand.GetPile(player);
				if (pile != null && pile.Cards != null)
				{
					return pile.Cards.Count;
				}
			}
			catch
			{
			}
			try
			{
				PropertyInfo property = player.GetType().GetProperty("Hand", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (property != null)
				{
					ICollection collection = property.GetValue(player) as ICollection;
					if (collection != null)
					{
						return collection.Count;
					}
				}
			}
			catch
			{
			}
			return 0;
		}

		public static int GetPlanActionCount(object[] args)
		{
			if (args == null)
			{
				return -1;
			}
			foreach (object obj in args)
			{
				if (obj == null)
				{
					continue;
				}
				try
				{
					PropertyInfo property = obj.GetType().GetProperty("BestNode", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					if (property != null)
					{
						object value = property.GetValue(obj);
						if (value != null)
						{
							int num = ExtractCountFromPlan(value);
							if (num >= 0)
							{
								return num;
							}
						}
					}
					int num2 = ExtractCountFromPlan(obj);
					if (num2 >= 0)
					{
						return num2;
					}
				}
				catch
				{
				}
			}
			return -1;
		}

		private static object FindPlanObject(object[] args)
		{
			if (args == null)
			{
				return null;
			}
			foreach (object obj in args)
			{
				if (obj == null)
				{
					continue;
				}
				try
				{
					object memberValue = GetMemberValue(obj, "BestNode");
					if (memberValue != null && (GetMemberValue(memberValue, "Actions") != null || GetMemberValue(memberValue, "ActionCount") != null))
					{
						return memberValue;
					}
					if (GetMemberValue(obj, "Actions") != null || GetMemberValue(obj, "Plan") != null || GetMemberValue(obj, "ActionCount") != null)
					{
						return obj;
					}
				}
				catch
				{
				}
			}
			return null;
		}

		private static IEnumerable GetPlanActions(object planObj)
		{
			if (planObj == null)
			{
				return null;
			}
			object obj = GetMemberValue(planObj, "Actions") ?? GetMemberValue(planObj, "Plan");
			return obj as IEnumerable;
		}

		public static void RecordPlanTelemetry(object[] args, string source)
		{
			try
			{
				int planActionCount = GetPlanActionCount(args);
				if (planActionCount >= 0)
				{
					P2PlanLengthThisTurn = planActionCount;
				}
				object obj = FindPlanObject(args);
				IEnumerable planActions = GetPlanActions(obj);
				if (planActions == null)
				{
					UpdateSearchTelemetry(source);
					GD.Print(string.Format("[AiTeammate][Coord] p2-plan-observed turn={0} plan-len={1} plan-card={2} plan-attack={3} search-status={4} search-nodes={5} source={6} plan-unavailable=1", TurnNumber, P2PlanLengthThisTurn, P2PlanHasCardActionThisTurn, P2PlanHasAttackThisTurn, P2SearchStatusThisTurn, P2SearchNodesThisTurn, source ?? "unknown"));
					return;
				}
				P2PlanHasAttackThisTurn = false;
				P2PlanHasCardActionThisTurn = false;
				int num = 0;
				int num2 = -1;
				int num3 = 0;
				List<string> list = new List<string>();
				if (planActions != null)
				{
					foreach (object item in planActions)
					{
						if (item == null)
						{
							num++;
							continue;
						}
						string text = ((GetMemberValue(item, "Kind") != null) ? GetMemberValue(item, "Kind").ToString() : item.GetType().Name);
						bool flag = false;
						object memberValue = GetMemberValue(item, "EndsPlayerTurn");
						if (memberValue is bool)
						{
							flag = (bool)memberValue;
						}
						bool flag2 = text.IndexOf("PlayCard", StringComparison.OrdinalIgnoreCase) >= 0;
						bool flag3 = flag || text.IndexOf("EndTurn", StringComparison.OrdinalIgnoreCase) >= 0;
						int num4 = num2;
						if (flag2)
						{
							num3++;
							if (num4 < 0)
							{
								P2PlanHasCardActionThisTurn = true;
								object memberValue2 = GetMemberValue(item, "CardId");
								string text2 = ((memberValue2 != null) ? memberValue2.ToString() : null);
								if (string.IsNullOrEmpty(text2))
								{
									CardModel cardModel = (GetMemberValue(item, "Card") as CardModel) ?? (GetMemberValue(item, "CardModel") as CardModel);
									text2 = ((cardModel != null && cardModel.Id != null) ? cardModel.Id.ToString() : ("card_" + num));
									if (cardModel != null && IsAttack(cardModel))
									{
										P2PlanHasAttackThisTurn = true;
									}
								}
								list.Add(text2);
							}
						}
						if (flag3 && num2 < 0)
						{
							num2 = num;
						}
						num++;
					}
				}
				P2PlannedCardActionsThisTurn = list.Count;
				string text3 = ((list.Count > 0) ? string.Join(",", list.ToArray()) : "none");
				GD.Print(string.Format("[AiTeammate][Coord] solver-plan-inspect turn={0} planned-card-actions={1} end-turn-index={2} total-plan-card-actions={3}", TurnNumber, text3, num2, num3));
				try
				{
					ShadowCoordinator.OnSolverPlanReady(obj, TurnNumber, -1L);
				}
				catch
				{
				}
				UpdateSearchTelemetry(source);
				GD.Print(string.Format("[AiTeammate][Coord] p2-plan-observed turn={0} plan-len={1} plan-card={2} plan-attack={3} search-status={4} search-nodes={5} source={6}", TurnNumber, P2PlanLengthThisTurn, P2PlanHasCardActionThisTurn, P2PlanHasAttackThisTurn, P2SearchStatusThisTurn, P2SearchNodesThisTurn, source ?? "unknown"));
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] p2-plan-observed failed: " + ex.Message);
			}
		}

		private static bool ReadBoolMember(object obj, string name)
		{
			object memberValue = GetMemberValue(obj, name);
			return memberValue is bool && (bool)memberValue;
		}

		private static long ReadLongMember(object obj, string[] names)
		{
			if (obj == null)
			{
				return -1L;
			}
			for (int i = 0; i < names.Length; i++)
			{
				try
				{
					object memberValue = GetMemberValue(obj, names[i]);
					if (memberValue == null)
					{
						continue;
					}
					return Convert.ToInt64(memberValue);
				}
				catch
				{
				}
			}
			return -1L;
		}

		private static string ReadTextMember(object obj, string[] names)
		{
			if (obj == null)
			{
				return null;
			}
			for (int i = 0; i < names.Length; i++)
			{
				object memberValue = GetMemberValue(obj, names[i]);
				if (memberValue != null)
				{
					return memberValue.ToString();
				}
			}
			return null;
		}

		public static void UpdateSearchTelemetry(string source)
		{
			try
			{
				Type type = AccessTools.TypeByName("CombatSolver.SolverController");
				object obj = null;
				if (type != null)
				{
					FieldInfo fieldInfo = AccessTools.Field(type, "_search");
					if (fieldInfo != null)
					{
						obj = fieldInfo.GetValue(null);
					}
				}
				object memberValue = GetMemberValue(obj, "Interaction");
				object memberValue2 = GetMemberValue(memberValue, "Progress");
				object memberValue3 = GetMemberValue(memberValue, "StoppedResult");
				object obj2 = GetMemberValue(obj, "LatestResult") ?? memberValue3 ?? GetMemberValue(memberValue2, "CurrentBestResult");
				bool flag = ReadBoolMember(obj, "TimedOut") || ReadBoolMember(obj, "IsTimedOut") || ReadBoolMember(memberValue, "TimedOut") || ReadBoolMember(memberValue, "IsTimedOut") || ReadBoolMember(memberValue2, "TimedOut") || ReadBoolMember(memberValue2, "IsTimedOut") || ReadBoolMember(obj2, "TimedOut") || ReadBoolMember(obj2, "IsTimedOut");
				string text = ReadTextMember(obj, new string[4] { "SearchStatus", "Status", "CompletionReason", "TerminationReason" }) ?? ReadTextMember(memberValue, new string[4] { "SearchStatus", "Status", "CompletionReason", "TerminationReason" }) ?? ReadTextMember(obj2, new string[4] { "SearchStatus", "Status", "CompletionReason", "TerminationReason" });
				bool flag2 = ReadBoolMember(obj, "IsSearching") || ReadBoolMember(memberValue, "IsSearching");
				if (flag || (!string.IsNullOrEmpty(text) && text.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0))
				{
					P2SearchStatusThisTurn = "timeout";
				}
				else if (flag2)
				{
					P2SearchStatusThisTurn = "searching";
				}
				else if (obj2 != null || memberValue3 != null)
				{
					P2SearchStatusThisTurn = "complete";
				}
				else if (!string.IsNullOrEmpty(text) && text.IndexOf("complete", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					P2SearchStatusThisTurn = "complete";
				}
				else
				{
					P2SearchStatusThisTurn = "unknown";
				}
				long num = ReadLongMember(memberValue2, new string[6] { "Nodes", "NodeCount", "ExpandedNodes", "ExpandedNodeCount", "NodesExpanded", "TotalNodes" });
				if (num < 0)
				{
					num = ReadLongMember(memberValue, new string[6] { "Nodes", "NodeCount", "ExpandedNodes", "ExpandedNodeCount", "NodesExpanded", "TotalNodes" });
				}
				if (num < 0)
				{
					num = ReadLongMember(obj, new string[6] { "Nodes", "NodeCount", "ExpandedNodes", "ExpandedNodeCount", "NodesExpanded", "TotalNodes" });
				}
				if (num >= 0)
				{
					P2SearchNodesThisTurn = num;
				}
			}
			catch
			{
				P2SearchStatusThisTurn = "unknown";
			}
		}

		private static int ExtractCountFromPlan(object planObj)
		{
			if (planObj == null)
			{
				return -1;
			}
			try
			{
				PropertyInfo property = planObj.GetType().GetProperty("ActionCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (property != null)
				{
					return Convert.ToInt32(property.GetValue(planObj));
				}
			}
			catch
			{
			}
			try
			{
				PropertyInfo property2 = planObj.GetType().GetProperty("Actions", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				if (property2 != null)
				{
					object value = property2.GetValue(planObj);
					if (value is ICollection)
					{
						return ((ICollection)value).Count;
					}
					if (value is IEnumerable)
					{
						int num = 0;
						foreach (object item in (IEnumerable)value)
						{
							num++;
						}
						return num;
					}
				}
			}
			catch
			{
			}
			return -1;
		}

		public static bool CheckEmptyPlanRecovery(CombatState state, Player player2, object[] args, ref Task resultTask)
		{
			int playerHandCardCount = GetPlayerHandCardCount(player2);
			int num = GetPlanActionCount(args);
			if (num < 0)
			{
				if (P2DeployStartActionCountThisTurn >= 0)
				{
					num = P2DeployStartActionCountThisTurn;
				}
				else if (P2FullAutoActionCountThisTurn >= 0)
				{
					num = P2FullAutoActionCountThisTurn;
				}
			}
			bool hasAttack;
			bool flag = P2HasUsableCard(player2, out hasAttack);
			int num2 = ((player2 != null && player2.PlayerCombatState != null) ? player2.PlayerCombatState.Energy : 0);
			if (num == 0 && (!flag || num2 <= 0))
			{
				GD.Print(string.Format("[AiTeammate][Coord] p2-zero-action-legal turn={0} reason={1} hand={2} energy={3}", TurnNumber, (num2 <= 0) ? "zero-energy" : "no-playable-card", playerHandCardCount, num2));
				P2TurnEndReason = ((num2 <= 0) ? "zero-energy" : "no-playable-card");
				P2ZeroActionProtectionFinalizedThisTurn = true;
				return true;
			}
			if (playerHandCardCount > 0 && num == 0 && flag)
			{
				if (!P2ZeroActionRetryUsedThisTurn)
				{
					P2ZeroActionRetryUsedThisTurn = true;
					HasRetriedEmptyPlanThisTurn = true;
					IsWaiting = false;
					HasReleasedThisTurn = true;
					LastReleaseTrigger = "empty-plan-retry";
					RecalcSucceeded = false;
					CachedDeployResult = null;
					GD.Print(string.Format("[AiTeammate][Coord] p2-zero-action-retry turn={0} physicalHand={1} energy={2} actionCount=0", TurnNumber, playerHandCardCount, num2));
					CleanHangingDeployment();
					RequestRecalculation(state, "empty-plan-retry");
					resultTask = Task.CompletedTask;
					return false;
				}
				GD.Print(string.Format("[AiTeammate][Coord] p2-zero-action-retry-exhausted turn={0} physicalHand={1} energy={2}, entering fallback", TurnNumber, playerHandCardCount, num2));
				if (!P2FallbackGreedyUsedThisTurn && TryFallbackGreedy(player2))
				{
					P2TurnEndReason = "fallback-greedy";
					resultTask = Task.CompletedTask;
					GD.Print("[AiTeammate][Coord] p2-zero-action-fallback-greedy-enqueued turn=" + TurnNumber);
					return false;
				}
				P2TurnEndReason = "fallback-failed";
				P2ZeroActionProtectionFinalizedThisTurn = true;
				GD.Print("[AiTeammate][Coord] p2-zero-action-fallback-failed turn=" + TurnNumber + " allowing finite failure state");
			}
			return true;
		}

		public static void CacheDeploymentCall(MethodInfo method, object[] args, string source, int turn, object instance)
		{
			try
			{
				if (instance != null)
				{
					CachedSolverController = instance;
				}
				if (method == null && args != null)
				{
					if (args.Length == 3 && StartDeploymentMethod != null)
					{
						method = StartDeploymentMethod;
					}
					else if (args.Length == 6 && DeployCurrentTurnMethod != null)
					{
						method = DeployCurrentTurnMethod;
					}
				}
				CachedDeployMethod = method;
				CachedDeployArgs = ((args != null) ? ((object[])args.Clone()) : null);
				CachedDeployMethodName = ((method != null) ? method.Name : ((args == null) ? "unknown" : ((args.Length == 3) ? "StartDeployment" : ((args.Length == 6) ? "DeployCurrentTurn" : "unknown"))));
				CachedDeployParamCount = ((args != null) ? args.Length : 0);
				string[] array;
				if (args != null)
				{
					array = new string[args.Length];
					for (int i = 0; i < args.Length; i++)
					{
						array[i] = ((args[i] != null) ? args[i].GetType().Name : "null");
					}
				}
				else
				{
					array = new string[0];
				}
				CachedDeployParamTypes = array;
				CachedDeploySource = source ?? "unknown";
				CachedDeployTurn = turn;
				object obj = ResolveResultFromArgs(args);
				if (obj != null)
				{
					CachedDeployResult = obj;
				}
				string text = ((CachedDeployParamTypes != null) ? string.Join(",", CachedDeployParamTypes) : "");
				GD.Print(string.Format("[AiTeammate][Coord] deploy-args-cached method={0} params={1} types=[{2}] source={3} turn={4}", CachedDeployMethodName, CachedDeployParamCount, text, CachedDeploySource, CachedDeployTurn));
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CacheDeploymentCall error: " + ex);
			}
		}

		public static void LogEndTurnButtonStateAudit(string state, string reason, string source, NEndTurnButton btn = null)
		{
			try
			{
				ulong num = (LocalContext.NetId.HasValue ? LocalContext.NetId.Value : 0);
				bool flag = !IsPlayer1Dead();
				bool flag2 = !IsPlayer2Dead();
				CombatManager instance = CombatManager.Instance;
				bool flag3 = P1InputLockDepth > 0 || (instance != null && instance.PlayerActionsDisabled);
				bool isDeploying = IsDeploying;
				bool flag4 = false;
				Player player = FlowCoordinator.GetPlayer1();
				Player player2 = FlowCoordinator.GetPlayer2();
				int num2 = ((player != null) ? GetP2QueuePlayCardCount(player.NetId) : 0);
				int num3 = ((player2 != null) ? GetP2QueuePlayCardCount(player2.NetId) : 0);
				if (string.IsNullOrEmpty(reason) || reason == "auto")
				{
					reason = ((!IsPlayPhase()) ? "non-playphase" : ((!flag && flag2) ? "p1-dead-p2-active" : (flag3 ? "input-lock-disabled" : ((num2 <= 0 && num3 <= 0) ? "native-state-check" : "queue-has-actions"))));
				}
				string what = string.Format("[AiTeammate][Coord] endturn-state-audit state={0} LocalContext={1} P1Alive={2} P2Alive={3} PlayerActionsDisabled={4} IsDeploying={5} solverRecalculating={6} p1Queue={7} p2Queue={8} reason={9} source={10}", state ?? "unknown", (num != 0) ? num.ToString() : "none", flag, flag2, flag3, isDeploying, flag4, num2, num3, reason, source ?? "unknown");
				GD.Print(what);
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] LogEndTurnButtonStateAudit error: " + ex);
			}
		}

		public static void RefreshP1EndTurnButtonState(string caller)
		{
			if (ObserverMode.IsObserverOnlyActive())
			{
				return;
			}
			try
			{
				CombatManager instance = CombatManager.Instance;
				if (instance == null || !instance.IsInProgress || instance.IsOverOrEnding)
				{
					return;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null || combatState.CurrentSide != CombatSide.Player)
				{
					return;
				}
				Player player = FlowCoordinator.GetPlayer1();
				if (player == null || player.Creature == null || !player.Creature.IsAlive || instance.IsPlayerReadyToEndTurn(player))
				{
					return;
				}
				if (!LocalContext.NetId.HasValue || LocalContext.NetId.Value != player.NetId)
				{
					// Do not refresh P1's button while LocalContext is temporarily pointing elsewhere unless it's safe;
					// if LocalContext is host, proceed; otherwise skip to avoid misattributing remote client UI.
					ulong hostId = (RunManager.Instance != null && RunManager.Instance.NetService != null) ? RunManager.Instance.NetService.NetId : 0UL;
					if (hostId == 0UL || player.NetId != hostId) return;
				}
				NEndTurnButton nEndTurnButton = LocalDuoHost.FindLiveNodeByType<NEndTurnButton>();
				if (nEndTurnButton == null || !GodotObject.IsInstanceValid(nEndTurnButton))
				{
					return;
				}
				MethodInfo methodInfo = AccessTools.Method(typeof(NEndTurnButton), "RefreshEnabled");
				if (methodInfo != null)
				{
					methodInfo.Invoke(nEndTurnButton, null);
				}
				Type type = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Combat.NEndTurnButton+State");
				if (type != null)
				{
					MethodInfo methodInfo2 = AccessTools.Method(typeof(NEndTurnButton), "SetState", new Type[1] { type });
					if (methodInfo2 != null)
					{
						object obj = Enum.ToObject(type, 0);
						methodInfo2.Invoke(nEndTurnButton, new object[1] { obj });
					}
				}
			}
			catch
			{
			}
		}

		private static FieldInfo _etbStateField;
		private static PropertyInfo _etbStateProp;
		private static PropertyInfo _etbCanTurnBeEndedProp;
		private static PropertyInfo _etbShowPosProp;
		private static MethodInfo _etbSetStateMethod;
		private static Type _etbSetStateParamType;
		private static MethodInfo _etbAnimInMethod;
		private static bool _etbReflectionInit = false;

		private static void EnsureEndTurnButtonReflectionCached(Type btnType)
		{
			if (_etbReflectionInit || btnType == null) return;
			_etbReflectionInit = true;
			_etbStateField = AccessTools.Field(btnType, "_state");
			_etbStateProp = AccessTools.Property(btnType, "State");
			_etbCanTurnBeEndedProp = AccessTools.Property(btnType, "CanTurnBeEnded");
			_etbShowPosProp = AccessTools.Property(btnType, "ShowPos");
			_etbSetStateMethod = AccessTools.Method(btnType, "SetState");
			if (_etbSetStateMethod != null)
			{
				ParameterInfo[] ps = _etbSetStateMethod.GetParameters();
				if (ps.Length > 0) _etbSetStateParamType = ps[0].ParameterType;
			}
			_etbAnimInMethod = AccessTools.Method(btnType, "AnimIn");
		}

		public static void HealEndTurnButtonIfMisplaced(NEndTurnButton btn, string caller)
		{
			if (_isHealingEndTurnButton)
			{
				return;
			}
			try
			{
				_isHealingEndTurnButton = true;
				if (btn == null || !GodotObject.IsInstanceValid(btn) || !IsInCombat() || !IsPlayPhase())
				{
					return;
				}
				bool flag = IsPlayer1Dead();
				Player player = FlowCoordinator.GetPlayer1();
				CombatManager instance = CombatManager.Instance;
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				bool flag2 = combatState != null && combatState.CurrentSide == CombatSide.Player;
				if (flag || player == null || instance == null || instance.IsPlayerReadyToEndTurn(player) || !flag2)
				{
					return;
				}
				EnsureEndTurnButtonReflectionCached(btn.GetType());
				object obj = ((_etbStateField != null) ? _etbStateField.GetValue(btn) : ((_etbStateProp != null) ? _etbStateProp.GetValue(btn, null) : null));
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
				object obj3 = ((_etbCanTurnBeEndedProp != null) ? _etbCanTurnBeEndedProp.GetValue(btn, null) : null);
				bool flag3 = obj3 is bool && (bool)obj3;
				object obj4 = ((_etbShowPosProp != null) ? _etbShowPosProp.GetValue(btn, null) : null);
				Vector2 vector = ((obj4 is Vector2) ? ((Vector2)obj4) : Vector2.Zero);
				bool flag4 = (DateTime.UtcNow - LastEndTurnAnimInUtc).TotalMilliseconds < 650.0;
				float num2 = ((vector != Vector2.Zero) ? (btn.Position - vector).Length() : 0f);
				bool flag5 = !flag4 && vector != Vector2.Zero && num2 > 20f;
				bool flag6 = num == 2;
				bool flag7 = flag3 && num != 0;
				bool flag8 = !flag4 && (!btn.Visible || btn.Modulate.A < 0.9f);
				if (!flag6 && !flag7 && !flag5 && !flag8)
				{
					return;
				}
				LastEndTurnAnimInUtc = DateTime.UtcNow;
				btn.Visible = true;
				Color modulate = btn.Modulate;
				if (modulate.A < 0.9f)
				{
					modulate.A = 1f;
					btn.Modulate = modulate;
				}
				if (_etbStateField != null)
				{
					_etbStateField.SetValue(btn, Enum.ToObject(_etbStateField.FieldType, 2));
				}
				if (_etbSetStateMethod != null && _etbSetStateParamType != null)
				{
					if (flag3)
					{
						_etbSetStateMethod.Invoke(btn, new object[1] { Enum.ToObject(_etbSetStateParamType, 0) });
					}
					else
					{
						if (_etbAnimInMethod != null)
						{
							_etbAnimInMethod.Invoke(btn, null);
						}
						_etbSetStateMethod.Invoke(btn, new object[1] { Enum.ToObject(_etbSetStateParamType, 1) });
					}
				}
				string text = ((_etbStateField != null) ? (_etbStateField.GetValue(btn) ?? "unknown").ToString() : ((_etbStateProp != null) ? (_etbStateProp.GetValue(btn, null) ?? "unknown").ToString() : "unknown"));
				BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] endturn-button-refresh-anim-healed caller={0} state={1} pos={2} showPos={3}", caller, text, btn.Position, vector));
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] HealEndTurnButtonIfMisplaced error: " + ex.Message);
			}
			finally
			{
				_isHealingEndTurnButton = false;
			}
		}

		public static bool CheckDeadP1ZeroProgressFallback(string source)
		{
			try
			{
				if (!IsInCombat() || !IsPlayPhase())
				{
					return false;
				}
				if (AreAllPlayersDead() || IsTerminalCombatFinalized)
				{
					return false;
				}
				if (!IsPlayer1Dead())
				{
					return false;
				}
				Player player = FlowCoordinator.GetPlayer2();
				if (player == null || player.Creature == null || !player.Creature.IsAlive)
				{
					return false;
				}
				if (IsPlayer2ActionInFlight())
				{
					return false;
				}
				if (GetP2QueuePlayCardCount(player.NetId) > 0)
				{
					return false;
				}
				if (P2PendingChoiceCount > 0 || FlowCoordinator.HasPendingP2Choice(player) || IsPlayer1InChoiceScreen())
				{
					return false;
				}
				CombatManager instance = CombatManager.Instance;
				if (instance != null && instance.IsPlayerReadyToEndTurn(player))
				{
					return false;
				}
				GD.Print(string.Format("[AiTeammate][Coord] dead-p1-zero-progress-check source={0} turn={1} p2={2}", source, TurnNumber, player.NetId));
				int num = ((player.PlayerCombatState != null) ? player.PlayerCombatState.Energy : 0);
				bool hasAttack;
				bool flag = P2HasUsableCard(player, out hasAttack);
				if (num > 0 && flag && !P2FallbackGreedyUsedThisTurn)
				{
					GD.Print(string.Format("[AiTeammate][Coord] dead-p1-zero-progress fallback=greedy turn={0}", TurnNumber));
					if (TryFallbackGreedy(player))
					{
						return true;
					}
				}
				GD.Print(string.Format("[AiTeammate][Coord] dead-p1-zero-progress fallback=endturn turn={0} source={1}", TurnNumber, source));
				P2FallbackExhaustedThisTurn = true;
				LogFallbackExhaustedSet("dead-p1-zero-progress");
				PlanEmptyRecoveryInProgress = false;
				return EnqueueP2EndTurn(player);
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckDeadP1ZeroProgressFallback exception: " + ex);
				return false;
			}
		}

		public static void RequestRecalculation(CombatState state, string trigger)
		{
			try
			{
				CombatState cs = state ?? ((CombatManager.Instance != null) ? CombatManager.Instance.DebugOnlyGetState() : null);
				if (FlowCoordinator.CheckCombatReviewPause(cs))
				{
					return;
				}
				if ((trigger == null || !trigger.StartsWith("midturn-replan")) && RecalcRequestedThisTurn && trigger != "empty-plan-retry" && trigger != "plan-empty-retry" && trigger != "deploy-hook-missed-recovery" && trigger != "enemy-already-debuffed" && trigger != "lifeline-cards-affordable" && trigger != "p1-dead-recovery" && (trigger == null || !trigger.StartsWith("solver-early-end", StringComparison.OrdinalIgnoreCase) || HasRetriedSolverEarlyEndThisTurn))
				{
					GD.Print("[AiTeammate][Coord] RequestRecalculation blocked: already requested once this turn (trigger=" + trigger + ")");
					if (IsPlayer1Dead())
					{
						CheckDeadP1ZeroProgressFallback("recalc-blocked-dead-p1");
						return;
					}
					Player player = FlowCoordinator.GetPlayer2();
					ulong num = ((player != null) ? player.NetId : 0);
					bool flag = num != 0 && GetP2QueuePlayCardCount(num) > 0;
					if (P2FallbackGreedyUsedThisTurn || P2FallbackExecutedThisTurn || HasCompletedDeploymentThisTurn || flag)
					{
						GD.Print(string.Format("[AiTeammate][Coord] TriggerCachedDeployment skipped: fallback or deployment active (fallbackGreedy={0} fallbackExecuted={1} completedDeploy={2} queuedCards={3})", P2FallbackGreedyUsedThisTurn, P2FallbackExecutedThisTurn, HasCompletedDeploymentThisTurn, flag));
					}
					else
					{
						TriggerCachedDeployment();
					}
					return;
				}
				RecalcRequestedThisTurn = true;
				if (trigger != null && trigger.StartsWith("solver-early-end", StringComparison.OrdinalIgnoreCase))
				{
					HasRetriedSolverEarlyEndThisTurn = true;
				}
				if (trigger == "empty-plan-retry")
				{
					CachedDeployResult = null;
				}
				CurrentRecalcGeneration++;
				ReleaseRequestedTime = DateTime.UtcNow;
				RecalcSucceeded = false;
				Watchdog3sFired = false;
				ResetSolverStateBeforeSearch();
				EnsureOptimalCombatSolverSettings();
				HasCompletedDeploymentThisTurn = false;
				SolverEarlyEndReportedThisTurn = false;
				try
				{
					CombatManager instance = CombatManager.Instance;
					if (instance != null && instance.PlayerActionsDisabled && P1InputLockDepth <= 0 && !IsDeploying)
					{
						TurnFlowPatches.SetPlayerActionsDisabled(instance, false);
						GD.Print("[AiTeammate][Coord] recalc-actions-reenabled trigger=" + trigger + " turn=" + TurnNumber);
					}
				}
				catch
				{
				}
				EnsureFullAutoEnabled();
				object cachedSolverController = CachedSolverController;
				if (cachedSolverController == null)
				{
					Type type = AccessTools.TypeByName("CombatSolver.SolverController");
					if (type != null)
					{
						PropertyInfo propertyInfo = AccessTools.Property(type, "Instance");
						if (propertyInfo != null)
						{
							cachedSolverController = propertyInfo.GetValue(null);
							CachedSolverController = cachedSolverController;
						}
					}
				}
				if (state == null)
				{
					CombatManager instance2 = CombatManager.Instance;
					if (instance2 != null)
					{
						state = instance2.DebugOnlyGetState();
					}
				}
				GD.Print("[AiTeammate][Coord] recalc-requested trigger=" + trigger + " time=" + ReleaseRequestedTime.ToString("HH:mm:ss.fff"));
				if (!InvokeLiveRequestSearch(state, trigger))
				{
					GD.PrintErr(string.Format("[AiTeammate][Coord] Cannot request recalculation: state={0}; falling back to cached deploy.", state == null));
					if (IsPlayer1Dead())
					{
						CheckDeadP1ZeroProgressFallback("recalc-failed-dead-p1");
					}
					else
					{
						TriggerCachedDeployment();
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] RequestRecalculation exception, fail-open to cached deploy: " + ex);
				if (IsPlayer1Dead())
				{
					CheckDeadP1ZeroProgressFallback("recalc-exception-dead-p1");
				}
				else
				{
					TriggerCachedDeployment();
				}
			}
		}

		public static void ReleaseWait(string trigger)
		{
			if (IsWaiting)
			{
				IsWaiting = false;
				HasReleasedThisTurn = true;
				LastReleaseTrigger = trigger;
				GD.Print("[AiTeammate][Coord] Release trigger fired: trigger=" + trigger);
				CombatManager instance = CombatManager.Instance;
				CombatState state = ((instance != null) ? instance.DebugOnlyGetState() : null);
				if (!RecalcRequestedThisTurn)
				{
					RequestRecalculation(state, trigger);
					return;
				}
				GD.Print("[AiTeammate][Coord] Recalculation already requested this turn, deploying plan for trigger=" + trigger);
				TriggerCachedDeployment();
			}
		}

		public static void TriggerCachedDeployment()
		{
			try
			{
				MethodInfo cachedDeployMethod = CachedDeployMethod;
				object[] cachedDeployArgs = CachedDeployArgs;
				object obj = ((cachedDeployMethod != null && cachedDeployMethod.IsStatic) ? null : CachedSolverController);
				bool flag = false;
				if (cachedDeployMethod != null && cachedDeployArgs != null)
				{
					ParameterInfo[] parameters = cachedDeployMethod.GetParameters();
					if (parameters.Length == cachedDeployArgs.Length)
					{
						bool flag2 = true;
						for (int i = 0; i < parameters.Length; i++)
						{
							if (cachedDeployArgs[i] != null && !parameters[i].ParameterType.IsAssignableFrom(cachedDeployArgs[i].GetType()))
							{
								flag2 = false;
								break;
							}
						}
						if (flag2)
						{
							flag = true;
						}
					}
				}
				if (flag)
				{
					IsDeploying = true;
					DeployStartTime = DateTime.UtcNow;
					GD.Print("[AiTeammate][Coord] Invoking " + cachedDeployMethod.Name + " (" + cachedDeployArgs.Length + " params) on cached SolverController with verified cached args.");
					object obj2 = cachedDeployMethod.Invoke(obj, cachedDeployArgs);
					Task task = obj2 as Task;
					if (task != null)
					{
						TaskHelper.RunSafely(task);
					}
					return;
				}
				int num = ((cachedDeployMethod != null) ? cachedDeployMethod.GetParameters().Length : (-1));
				int num2 = ((cachedDeployArgs != null) ? cachedDeployArgs.Length : (-1));
				GD.PrintErr("[AiTeammate][Coord] Cannot trigger cached deployment: parameter count mismatch (method expects " + num + ", cached args " + ((num2 >= 0) ? num2.ToString() : "null") + ")!");
				CombatState combatState = null;
				if (cachedDeployArgs != null)
				{
					combatState = ResolveStateFromArgs(cachedDeployArgs);
				}
				if (combatState == null && CombatManager.Instance != null)
				{
					combatState = CombatManager.Instance.DebugOnlyGetState();
				}
				object obj3 = CachedDeployResult;
				if (obj3 == null && cachedDeployArgs != null)
				{
					obj3 = ResolveResultFromArgs(cachedDeployArgs);
				}
				object obj4 = ((cachedDeployArgs != null && cachedDeployArgs.Length > 0 && cachedDeployArgs[0] is NGame) ? cachedDeployArgs[0] : (((object)NGame.Instance) ?? ((object)CombatManager.Instance)));
				MethodInfo methodInfo = StartDeploymentMethod ?? StartFullAutoDeploymentMethod;
				if (methodInfo != null && obj4 != null && combatState != null && obj3 != null)
				{
					ParameterInfo[] parameters2 = methodInfo.GetParameters();
					if (parameters2.Length == 3)
					{
						object[] parameters3 = new object[3] { obj4, combatState, obj3 };
						IsDeploying = true;
						DeployStartTime = DateTime.UtcNow;
						GD.Print("[AiTeammate][Coord] deploy-args-reconstructed method=" + methodInfo.Name + " params=3 source=reconstruct turn=" + TurnNumber);
						object obj2 = methodInfo.Invoke(methodInfo.IsStatic ? null : CachedSolverController, parameters3);
						Task task = obj2 as Task;
						if (task != null)
						{
							TaskHelper.RunSafely(task);
						}
						return;
					}
				}
				GD.PrintErr("[AiTeammate][Coord] deploy-args-recovery-failed reason=cannot-reconstruct turn=" + TurnNumber);
				if (IsPlayer1Dead())
				{
					CheckDeadP1ZeroProgressFallback("deploy-reconstruction-failed");
				}
				else
				{
					TurnFlowPatches.RestorePlayer1ControlIfActive("wakuu-coord-failopen");
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] TriggerCachedDeployment error: " + ex);
				if (IsPlayer1Dead())
				{
					CheckDeadP1ZeroProgressFallback("deploy-exception-failopen");
					return;
				}
				try
				{
					TurnFlowPatches.RestorePlayer1ControlIfActive("wakuu-coord-failopen");
				}
				catch
				{
				}
			}
		}

		public static void CheckTriggers(string sourceContext)
		{
			if (!IsWaiting)
			{
				return;
			}
			try
			{
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null || combatState.Players == null || combatState.Players.Count < 2 || FlowCoordinator.CheckCombatReviewPause(combatState))
				{
					return;
				}
				Player player = combatState.Players[0];
				Player player2 = combatState.Players[combatState.Players.Count - 1];
				string lethalInfo;
				if (CheckJointLethalPush(combatState, player, player2, out lethalInfo))
				{
					ReleaseWait("joint-lethal-push");
					return;
				}
				if (HasEnemyHarmfulStatus(combatState))
				{
					ReleaseWait("enemy-debuffed");
					return;
				}
				if (HasP2ReceivedBuffOrResources(combatState, player2))
				{
					ReleaseWait("p2-buff-received");
					return;
				}
				int num = int.MaxValue;
				bool flag = false;
				if (player != null && player.PlayerCombatState != null && player.PlayerCombatState.Hand != null)
				{
					IReadOnlyList<CardModel> cards = player.PlayerCombatState.Hand.Cards;
					if (cards != null)
					{
						foreach (CardModel item in cards)
						{
							string setupType;
							if (item != null && CheckIsPlayable(item) && CardIsTeamSetup(item, out setupType))
							{
								flag = true;
								int cardEnergyCost = GetCardEnergyCost(item);
								if (cardEnergyCost < num)
								{
									num = cardEnergyCost;
								}
							}
						}
					}
				}
				if (num != int.MaxValue)
				{
					CheapestP1DebuffCost = num;
				}
				if (player != null && player.PlayerCombatState != null)
				{
					int energy = player.PlayerCombatState.Energy;
					if (flag && num != int.MaxValue && energy < num)
					{
						ReleaseWait("p1-energy-insufficient");
						return;
					}
				}
				string reason;
				CoordinatorDecision coordinatorDecision = EvaluateDecision(instance, combatState, player, player2, out reason);
				if (coordinatorDecision != CoordinatorDecision.Wait)
				{
					ReleaseWait("re-evaluation-unmet");
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckTriggers exception, releasing wait fail-open: " + ex);
				ReleaseWait("re-evaluation-unmet");
			}
		}

		public static bool IsSolverDeploying()
		{
			return false;
		}

		public static bool IsSolverSearching()
		{
			return false;
		}

		public static void CheckMidDeploymentAndSearchWatchdog(DateTime now)
		{
			if (IsPreCombatOrLoading || TurnStartTime == DateTime.MinValue)
			{
				return;
			}
			CombatManager instance = CombatManager.Instance;
			CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
			if (combatState == null)
			{
				return;
			}
			if (FlowCoordinator.CheckCombatReviewPause(combatState))
			{
				FreezeReviewWatchdogTimers(now);
				return;
			}
			Player player = null;
			if (combatState.Players != null && combatState.Players.Count > 1)
			{
				player = combatState.Players[combatState.Players.Count - 1];
			}
			if (player == null || player.Creature == null || !player.Creature.IsAlive)
			{
				return;
			}
			if (IsSolverDeploying() || IsDeploying)
			{
				if (MidDeployStartTime == DateTime.MinValue)
				{
					MidDeployStartTime = now;
					MidDeployHangTimeoutTriggered = false;
					MidDeployHangCriticalTriggered = false;
				}
				double totalSeconds = (now - MidDeployStartTime).TotalSeconds;
				if (totalSeconds > 20.0 && !MidDeployHangTimeoutTriggered)
				{
					MidDeployHangTimeoutTriggered = true;
					GD.PrintErr(string.Format("[AiTeammate][Coord] deploy-hang-timeout: deployment hung for {0:F1}s, cancelling deployment and triggering recalc", totalSeconds));
					try
					{
						if (CancelDeploymentMethod != null)
						{
							CancelDeploymentMethod.Invoke(null, null);
						}
						IsDeploying = false;
						CleanHangingDeployment();
					}
					catch (Exception ex)
					{
						GD.PrintErr("[AiTeammate][Coord] deploy-hang-timeout cancel exception: " + ex);
					}
					RequestRecalculation(combatState, "deploy-hang-timeout");
				}
				if (totalSeconds > 35.0 && !MidDeployHangCriticalTriggered)
				{
					MidDeployHangCriticalTriggered = true;
					GD.PrintErr("[AiTeammate][Coord] CRITICAL deploy-hang: >35s elapsed without deployment completion, forcing EndTurn for Player 2");
					try
					{
						ForceEndTurnForPlayer2(instance, combatState, player);
					}
					catch (Exception ex)
					{
						GD.PrintErr("[AiTeammate][Coord] CRITICAL deploy-hang force-end-turn exception: " + ex);
					}
				}
			}
			else
			{
				MidDeployStartTime = DateTime.MinValue;
				MidDeployHangTimeoutTriggered = false;
				MidDeployHangCriticalTriggered = false;
			}
			if (IsSolverSearching())
			{
				ArmIndependentSearchHeartbeat("process-tick-search-detected");
				if (SearchAliveStartTime == DateTime.MinValue)
				{
					SearchAliveStartTime = now;
					LastSearchHeartbeatTime = now;
				}
				if ((now - LastSearchHeartbeatTime).TotalSeconds >= 5.0)
				{
					LastSearchHeartbeatTime = now;
					double totalSeconds2 = (now - SearchAliveStartTime).TotalSeconds;
					GD.Print(string.Format("[AiTeammate][Coord] search-alive: elapsed={0:F1}s search thread alive", totalSeconds2));
					RecordIndependentSearchHeartbeat(now, "process-tick");
				}
			}
			else
			{
				SearchAliveStartTime = DateTime.MinValue;
				LastSearchHeartbeatTime = DateTime.MinValue;
				DisarmIndependentSearchHeartbeat("search-inactive");
			}
		}

		public static bool GuardWatchdogForReviewPause(CombatState state, DateTime now)
		{
			if (FlowCoordinator.CheckCombatReviewPause(state))
			{
				FreezeReviewWatchdogTimers(now);
				return true;
			}
			return false;
		}

		public static void CheckSolverStallWatchdog(DateTime now)
		{
			CombatManager instance = CombatManager.Instance;
			CombatState state = ((instance != null) ? instance.DebugOnlyGetState() : null);
			if (GuardWatchdogForReviewPause(state, now))
			{
				return;
			}
			string reason = null;
			if (IsTerminalCombatFinalized || !ShouldAllowCombatActionEnqueueNow(out reason))
			{
				if (_watchdogArmedForCombat)
				{
					_watchdogArmedForCombat = false;
					BattleTraceRecorder.SafePrint("[AiTeammate][Coord] watchdog-disarmed reason=" + (IsTerminalCombatFinalized ? "terminal-combat-finalized" : (reason ?? "unknown")));
				}
			}
			else
			{
				_watchdogArmedForCombat = true;
				if (!IsPreCombatOrLoading && !(TurnStartTime == DateTime.MinValue) && !HasCompletedDeploymentThisTurn && !IsDeploying)
				{
				}
			}
		}

		public static object GetMemberValue(object obj, string name)
		{
			if (obj == null || string.IsNullOrEmpty(name))
			{
				return null;
			}
			try
			{
				Type type = obj.GetType();
				PropertyInfo propertyInfo = AccessTools.Property(type, name);
				if (propertyInfo != null)
				{
					return propertyInfo.GetValue(obj, null);
				}
				FieldInfo fieldInfo = AccessTools.Field(type, name) ?? AccessTools.Field(type, "<" + name + ">k__BackingField");
				if (fieldInfo != null)
				{
					return fieldInfo.GetValue(obj);
				}
			}
			catch
			{
			}
			return null;
		}

		public static int GetSolverResultActionCount(object solverResult)
		{
			if (solverResult == null)
			{
				return 0;
			}
			try
			{
				object obj = null;
				object memberValue = GetMemberValue(solverResult, "BestNode");
				if (memberValue != null)
				{
					obj = GetMemberValue(memberValue, "Actions");
				}
				if (obj == null)
				{
					obj = GetMemberValue(solverResult, "Actions") ?? GetMemberValue(solverResult, "Plan");
				}
				ICollection collection = obj as ICollection;
				if (collection != null)
				{
					return collection.Count;
				}
				IEnumerable enumerable = obj as IEnumerable;
				if (enumerable != null)
				{
					int num = 0;
					foreach (object item in enumerable)
					{
						num++;
					}
					return num;
				}
			}
			catch
			{
			}
			return 0;
		}

		public static bool TryDeployCheckpointOrInterimPlan(CombatManager cm, CombatState state, Player player2)
		{
			try
			{
				Type type = AccessTools.TypeByName("CombatSolver.SolverController");
				if (type == null)
				{
					return false;
				}
				object obj = null;
				string text = null;
				int num = 0;
				if (CombatField == null)
				{
					CombatField = AccessTools.Field(type, "_combat");
				}
				object obj2 = ((CombatField != null) ? CombatField.GetValue(null) : null);
				if (obj2 != null)
				{
					object memberValue = GetMemberValue(obj2, "LatestResult");
					int solverResultActionCount = GetSolverResultActionCount(memberValue);
					if (solverResultActionCount > 0)
					{
						obj = memberValue;
						text = "combat.LatestResult";
						num = solverResultActionCount;
					}
					else
					{
						object memberValue2 = GetMemberValue(obj2, "ContinuationSource");
						solverResultActionCount = GetSolverResultActionCount(memberValue2);
						if (solverResultActionCount > 0)
						{
							obj = memberValue2;
							text = "combat.ContinuationSource";
							num = solverResultActionCount;
						}
					}
				}
				if (obj == null)
				{
					FieldInfo fieldInfo = AccessTools.Field(type, "_search");
					object obj3 = ((fieldInfo != null) ? fieldInfo.GetValue(null) : null);
					if (obj3 != null)
					{
						object memberValue3 = GetMemberValue(obj3, "Interaction");
						if (memberValue3 != null)
						{
							object memberValue4 = GetMemberValue(memberValue3, "Progress");
							if (memberValue4 != null)
							{
								object memberValue5 = GetMemberValue(memberValue4, "CurrentBestResult");
								int solverResultActionCount = GetSolverResultActionCount(memberValue5);
								if (solverResultActionCount > 0)
								{
									obj = memberValue5;
									text = "search.CurrentBestResult";
									num = solverResultActionCount;
								}
							}
							if (obj == null)
							{
								object memberValue6 = GetMemberValue(memberValue3, "StoppedResult");
								int solverResultActionCount = GetSolverResultActionCount(memberValue6);
								if (solverResultActionCount > 0)
								{
									obj = memberValue6;
									text = "search.StoppedResult";
									num = solverResultActionCount;
								}
							}
						}
					}
				}
				if (obj == null)
				{
					FieldInfo fieldInfo2 = AccessTools.Field(type, "<LastCompletedResultForTesting>k__BackingField") ?? AccessTools.Field(type, "_lastCompletedResultForTesting");
					if (fieldInfo2 != null)
					{
						object value = fieldInfo2.GetValue(null);
						int solverResultActionCount = GetSolverResultActionCount(value);
						if (solverResultActionCount > 0)
						{
							obj = value;
							text = "LastCompletedResultForTesting";
							num = solverResultActionCount;
						}
					}
				}
				if (obj == null || num <= 0)
				{
					return false;
				}
				MethodInfo methodInfo = AccessTools.Method(type, "StartDeployment") ?? AccessTools.Method(type, "StartFullAutoDeployment");
				if (methodInfo == null)
				{
					return false;
				}
				object cachedSolverController = CachedSolverController;
				ParameterInfo[] parameters = methodInfo.GetParameters();
				object[] array = new object[parameters.Length];
				for (int i = 0; i < parameters.Length; i++)
				{
					Type parameterType = parameters[i].ParameterType;
					if (parameterType.IsAssignableFrom(typeof(CombatState)) || parameterType.Name.Contains("CombatState"))
					{
						array[i] = state;
					}
					else if (parameterType.IsAssignableFrom(obj.GetType()) || parameterType.Name.Contains("SolverResult"))
					{
						array[i] = obj;
					}
					else if (typeof(Node).IsAssignableFrom(parameterType))
					{
						object obj4 = null;
						try
						{
							PropertyInfo property = parameterType.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public);
							if (property != null)
							{
								obj4 = property.GetValue(null, null);
							}
						}
						catch
						{
						}
						if (obj4 == null)
						{
							try
							{
								obj4 = NGame.Instance;
							}
							catch
							{
							}
						}
						array[i] = obj4 ?? cm;
					}
					else
					{
						array[i] = null;
					}
				}
				GD.Print("[AiTeammate][Coord] CRITICAL recovery-tier=checkpoint-deploy source=" + text + " actions=" + num);
				HasReleasedThisTurn = true;
				LastReleaseTrigger = "checkpoint-deploy";
				IsDeploying = true;
				DeployStartTime = DateTime.UtcNow;
				Watchdog3sFired = false;
				if (player2 != null)
				{
					TurnFlowPatches.SwitchControlToPlayer(player2.NetId, "wakuu-checkpoint-deploy");
					TurnFlowPatches.SetPlayerActionsDisabled(cm, true);
				}
				object obj7 = methodInfo.Invoke(methodInfo.IsStatic ? null : cachedSolverController, array);
				Task task = obj7 as Task;
				if (task != null)
				{
					TaskHelper.RunSafely(task);
				}
				return true;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] TryDeployCheckpointOrInterimPlan error: " + ex);
				return false;
			}
		}

		public static string ExtractPotionIdFromAction(UsePotionAction action)
		{
			if (action == null)
			{
				return "unknown";
			}
			try
			{
				string text = action.ToString();
				if (!string.IsNullOrEmpty(text))
				{
					int num = text.IndexOf("POTION.");
					if (num >= 0)
					{
						int num2 = text.IndexOf(' ', num);
						if (num2 > num)
						{
							return text.Substring(num, num2 - num);
						}
						return text.Substring(num);
					}
				}
				Player player = action.Player ?? FlowCoordinator.GetPlayer2();
				if (player != null && player.PotionSlots != null)
				{
					int potionIndex = (int)action.PotionIndex;
					if (potionIndex >= 0 && potionIndex < player.PotionSlots.Count)
					{
						PotionModel potionModel = player.PotionSlots[potionIndex];
						if (potionModel != null && potionModel.Id != null)
						{
							return potionModel.Id.ToString();
						}
					}
				}
			}
			catch
			{
			}
			return "unknown";
		}

		public static void HandlePotionActionCompleted(UsePotionAction action, string status, Exception ex)
		{
			try
			{
				if (action == null)
				{
					return;
				}
				if (!TryEndTrackedPotionOp(action))
				{
					return;
				}
				if (!IsP2Target(action.OwnerId) && !LocalSquadManager5_209.IsAiBotNetId(action.OwnerId))
				{
					return;
				}
				if (action.Id.HasValue)
				{
					LastHandledPotionActionId = action.Id.Value;
					LastPotionContinuationMarker = string.Format("turn={0}|action={1}", TurnNumber, action.Id);
				}
				ActivePotionId = null;
				ActivePotionResolvedCard = null;
				Player player = ResolveContinuationBotPlayer(action.OwnerId);
				if (player != null)
				{
					if (status == "completed")
					{
						IReadOnlyList<CardModel> readOnlyList = ((player.PlayerCombatState != null && player.PlayerCombatState.Hand != null) ? player.PlayerCombatState.Hand.Cards : null);
						int num = ((readOnlyList != null) ? readOnlyList.Count : 0);
						int num2 = ((player.PlayerCombatState != null) ? player.PlayerCombatState.Energy : 0);
						GD.Print(string.Format("[AiTeammate][Coord] p2-potion-effect-complete owner=P{0} hand={1} energy={2} actionId={3}", player.NetId, num, num2, action.Id));
						ScheduleP2PotionContinuation(player, action.Id.ToString());
					}
					else
					{
						GD.Print(string.Format("[AiTeammate][Coord] p2-potion-action-{0} actionId={1} owner=P{2} reason={3}", status, action.Id, player.NetId, (ex != null) ? ex.Message : "canceled"));
						PendingPotionContinuation = false;
						PotionContinuationScheduled = false;
					}
				}
			}
			catch (Exception ex2)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] HandlePotionActionCompleted error: " + ex2);
			}
		}

		private static ulong _activePotionContinuationOwnerNetId = 0UL;

		public static Player ResolveContinuationBotPlayer(ulong ownerNetId)
		{
			if (ownerNetId != 0UL)
			{
				try
				{
					RunState rs = (RunManager.Instance != null) ? RunManager.Instance.DebugOnlyGetState() : null;
					if (rs != null && rs.Players != null)
					{
						for (int i = 0; i < rs.Players.Count; i++)
						{
							Player cand = rs.Players[i];
							if (cand != null && cand.NetId == ownerNetId) return cand;
						}
					}
					CombatManager cm = CombatManager.Instance;
					CombatState cs = (cm != null) ? cm.DebugOnlyGetState() : null;
					if (cs != null && cs.Players != null)
					{
						for (int i = 0; i < cs.Players.Count; i++)
						{
							Player cand = cs.Players[i];
							if (cand != null && cand.NetId == ownerNetId) return cand;
						}
					}
				}
				catch { }
			}
			return FlowCoordinator.GetPlayer2();
		}

		public static void OnP2PotionEffectComplete(UsePotionAction action)
		{
			HandlePotionActionCompleted(action, "completed", null);
			AiTeammateUiToggleOverlay.MarkSearchTreeDirty();
		}

		public static void CheckPotionContinuation(string source)
		{
			try
			{
				if (!PendingPotionContinuation)
				{
					return;
				}
				if (!IsInCombat() || !IsPlayPhase())
				{
					PendingPotionContinuation = false;
					PotionContinuationScheduled = false;
				}
				else if (!PotionContinuationScheduled)
				{
					PotionContinuationScheduled = true;
					Callable.From(delegate
					{
						ExecuteP2PotionContinuation();
					}).CallDeferred();
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckPotionContinuation exception: " + ex);
				PotionContinuationScheduled = false;
			}
		}

		public static void ScheduleP2PotionContinuation(Player p2, string potionId)
		{
			try
			{
				if (p2 == null || !IsInCombat() || !IsPlayPhase())
				{
					return;
				}
				if (PotionContinuationScheduled)
				{
					GD.Print("[AiTeammate][Coord] p2-potion-continuation-scheduled=false reason=already-scheduled");
					return;
				}
				string text = string.Format("turn={0}|potion={1}", TurnNumber, potionId ?? "unknown");
				if (LastPotionContinuationMarker == text)
				{
					GD.Print("[AiTeammate][Coord] p2-potion-continuation already scheduled for " + text);
					return;
				}
				LastPotionContinuationMarker = text;
				_activePotionContinuationOwnerNetId = p2.NetId;
				PendingPotionContinuation = true;
				PotionContinuationTurn = TurnNumber;
				PotionContinuationRequestTime = DateTime.UtcNow;
				PotionContinuationRetryCount = 0;
				PotionContinuationScheduled = true;
				HasTriggeredPotionContinuationThisTurn = true;
				PotionContinuationExecutedPlayThisTurn = false;
				PotionContinuationDeployedThisTurn = false;
				Callable.From(delegate
				{
					ExecuteP2PotionContinuation();
				}).CallDeferred();
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] ScheduleP2PotionContinuation exception: " + ex);
				PotionContinuationScheduled = false;
			}
		}

		public static void ExecuteP2PotionContinuation()
		{
			try
			{
				if (!IsInCombat() || !IsPlayPhase())
				{
					PendingPotionContinuation = false;
					PotionContinuationScheduled = false;
					_activePotionContinuationOwnerNetId = 0UL;
					return;
				}
				Player player = ResolveContinuationBotPlayer(_activePotionContinuationOwnerNetId);
				CombatManager instance = CombatManager.Instance;
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				if (player == null || combatState == null)
				{
					PendingPotionContinuation = false;
					PotionContinuationScheduled = false;
					_activePotionContinuationOwnerNetId = 0UL;
					return;
				}
				PotionContinuationRetryCount++;
				DateTime utcNow = DateTime.UtcNow;
				double totalSeconds = (utcNow - PotionContinuationRequestTime).TotalSeconds;
				if (PotionContinuationRetryCount > 20 || totalSeconds > 2.0)
				{
					PendingPotionContinuation = false;
					PotionContinuationScheduled = false;
					PotionContinuationExecutedPlayThisTurn = true;
					GD.Print(string.Format("[AiTeammate][Coord] p2-potion-continuation-aborted reason=retry-budget-exhausted attempt={0}", PotionContinuationRetryCount));
					bool hasAttack;
					bool flag = P2HasUsableCard(player, out hasAttack);
					int num = ((player.PlayerCombatState != null) ? player.PlayerCombatState.Energy : 0);
					if (flag && num > 0)
					{
						GD.Print("[AiTeammate][Coord] p2-potion-continuation-aborted: running greedy fallback turn=" + TurnNumber);
						TryFallbackGreedy(player);
					}
					else
					{
						GD.Print("[AiTeammate][Coord] p2-potion-continuation-aborted: no playable cards, ending P2 turn");
						EnqueueP2EndTurn(player);
					}
					return;
				}
				if (P2PotionOpInFlightCount > 0 || IsPlayer2ActionInFlight())
				{
					if ((utcNow - _lastPotionDeferredLogTime).TotalSeconds >= 1.0)
					{
						_lastPotionDeferredLogTime = utcNow;
						GD.Print(string.Format("[AiTeammate][Coord] p2-potion-continuation-retry attempt={0}", PotionContinuationRetryCount));
					}
					PotionContinuationScheduled = false;
					return;
				}
				int p2QueuePlayCardCount = GetP2QueuePlayCardCount(player.NetId);
				if (p2QueuePlayCardCount > 0)
				{
					if ((utcNow - _lastPotionDeferredLogTime).TotalSeconds >= 1.0)
					{
						_lastPotionDeferredLogTime = utcNow;
						GD.Print(string.Format("[AiTeammate][Coord] p2-potion-continuation-retry attempt={0}", PotionContinuationRetryCount));
					}
					PotionContinuationScheduled = false;
					return;
				}
				bool flag2 = false;
				CardPile pile = PileType.Hand.GetPile(player);
				if (pile != null && pile.Cards != null)
				{
					foreach (CardModel card in pile.Cards)
					{
						if (card != null && CheckIsPlayable(card) && IsAffordable(card, player))
						{
							flag2 = true;
							if (IsAttack(card))
							{
								bool flag3 = true;
							}
							break;
						}
					}
				}
				if (!flag2)
				{
					PendingPotionContinuation = false;
					PotionContinuationScheduled = false;
					GD.Print("[AiTeammate][Coord] p2-potion-continuation: no playable cards remaining, ending P2 turn");
					EnqueueP2EndTurn(player);
					return;
				}
				GD.Print(string.Format("[AiTeammate][Coord] p2-continuation-requested owner=P{0} reason=potion-complete", player.NetId));
				CleanHangingDeployment();
				IsDeploying = false;
				MidDeployStartTime = DateTime.MinValue;
				ArmIndependentP2Lifeline("potion-continuation");
				PendingPotionContinuation = false;
				PotionContinuationScheduled = false;
				_activePotionContinuationOwnerNetId = 0UL;
				KickSolverRecalculation(combatState, "potion-complete");
			}
			catch (Exception ex)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] ExecuteP2PotionContinuation exception: " + ex);
				PendingPotionContinuation = false;
				PotionContinuationScheduled = false;
				_activePotionContinuationOwnerNetId = 0UL;
			}
		}

		public static void ClearStaleSolverState(string reason)
		{
		}

		public static void EnsureOptimalCombatSolverSettings()
		{
			EnsureOptimalCombatSolverSettings(false);
		}

		public static void EnsureOptimalCombatSolverSettings(bool forceDiskSync)
		{
			bool flag = false;
			bool flag2 = false;
			string text = "unknown";
			string text2 = "unknown";
			string text3 = "unknown";
			try
			{
				Assembly assembly = FindCombatSolverAssembly();
				if (assembly != null)
				{
					Type type = assembly.GetType("CombatSolver.SolverSettings");
					Type type2 = assembly.GetType("CombatSolver.SolverSettingsData");
					if (type != null && type2 != null)
					{
						PropertyInfo property = type.GetProperty("Current", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
						object obj = ((property != null) ? property.GetValue(null, null) : null);
						if (obj != null)
						{
							PropertyInfo property2 = type2.GetProperty("SearchTimeLimitSeconds", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
							if (property2 != null)
							{
								text = DescribeSolverPropType(property2);
								double value;
								bool flag3 = TryReadSolverNumericSetting(property2, obj, out value);
								if ((!flag3 || value < 3.5 || value > 4.5) && WriteSolverNumericSetting(property2, obj, 4.0))
								{
									flag = true;
									GD.Print(string.Format("[AiTeammate] [Diag] solver-settings-runtime-fix field=SearchTimeLimitSeconds declared={0} from={1} to={2}", text, flag3 ? value.ToString("0.###", CultureInfo.InvariantCulture) : "null", 4));
								}
							}
							PropertyInfo property3 = type2.GetProperty("UseEarlyTurnExploration", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
							if (property3 != null)
							{
								text3 = DescribeSolverPropType(property3);
								object value2 = property3.GetValue(obj, null);
								bool flag4 = value2 is bool && (bool)value2;
								if (flag4)
								{
									property3.SetValue(obj, false, null);
									flag = true;
									GD.Print(string.Format("[AiTeammate] [Diag] solver-settings-runtime-fix field=UseEarlyTurnExploration from={0} to={1}", flag4, false));
								}
							}
							PropertyInfo property4 = type2.GetProperty("SearchMaxExpandedNodes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
							if (property4 != null)
							{
								text2 = DescribeSolverPropType(property4);
								double value3;
								bool flag5 = TryReadSolverNumericSetting(property4, obj, out value3);
								if ((!flag5 || value3 > 2500.0 || value3 < 1500.0) && WriteSolverNumericSetting(property4, obj, 2500.0))
								{
									flag = true;
									GD.Print(string.Format("[AiTeammate] [Diag] solver-settings-runtime-fix field=SearchMaxExpandedNodes declared={0} from={1} to={2}", text2, flag5 ? value3.ToString("0.###", CultureInfo.InvariantCulture) : "null", 2500));
								}
							}
						}
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate] [Diag] solver-settings-runtime-fix failed: " + ex.Message);
			}
			try
			{
				if (forceDiskSync || _lastSolverSettingsDiskSync == DateTime.MinValue || (DateTime.UtcNow - _lastSolverSettingsDiskSync).TotalSeconds >= 30.0)
				{
					_lastSolverSettingsDiskSync = DateTime.UtcNow;
					flag2 = SyncCombatSolverSettingsFile();
				}
			}
			catch (Exception ex2)
			{
				GD.PrintErr("[AiTeammate] [Diag] solver-settings-disk-sync failed: " + ex2.Message);
			}
			if (!_solverSettingsEnforcedLogged)
			{
				_solverSettingsEnforcedLogged = true;
				GD.Print("[AiTeammate] [Diag] solver-settings-enforced timeLimitSec=4 maxNodes=2500 earlyTurnExploration=False");
				GD.Print("[AiTeammate] [Diag] solver-settings-declared-types timeLimitSeconds=" + text + " maxExpandedNodes=" + text2 + " earlyTurnExploration=" + text3);
			}
			if (flag || flag2)
			{
				GD.Print(string.Format("[AiTeammate] [Diag] solver-settings-applied runtimeFixed={0} diskFixed={1}", flag, flag2));
			}
		}

		private static Type SolverSettingUnderlyingType(PropertyInfo prop)
		{
			if (prop == null)
			{
				return null;
			}
			try
			{
				return Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
			}
			catch
			{
				return null;
			}
		}

		private static string DescribeSolverPropType(PropertyInfo prop)
		{
			try
			{
				if (prop == null)
				{
					return "missing";
				}
				Type underlyingType = Nullable.GetUnderlyingType(prop.PropertyType);
				return (underlyingType != null) ? ("Nullable<" + underlyingType.Name + ">") : prop.PropertyType.Name;
			}
			catch
			{
				return "unknown";
			}
		}

		private static bool TryReadSolverNumericSetting(PropertyInfo prop, object target, out double value)
		{
			value = 0.0;
			try
			{
				if (prop == null || target == null)
				{
					return false;
				}
				object value2 = prop.GetValue(target, null);
				if (value2 == null)
				{
					return false;
				}
				value = Convert.ToDouble(value2, CultureInfo.InvariantCulture);
				return true;
			}
			catch
			{
				return false;
			}
		}

		private static bool WriteSolverNumericSetting(PropertyInfo prop, object target, double value)
		{
			try
			{
				if (prop == null || target == null)
				{
					return false;
				}
				Type type = SolverSettingUnderlyingType(prop);
				if (type == null)
				{
					return false;
				}
				object value2 = Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
				prop.SetValue(target, value2, null);
				return true;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate] [Diag] solver-settings-numeric-write-failed field=" + ((prop != null) ? prop.Name : "?") + " reason=" + ex.Message);
				return false;
			}
		}

		public static Assembly FindCombatSolverAssembly()
		{
			try
			{
				Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
				foreach (Assembly assembly in assemblies)
				{
					if (!(assembly == null))
					{
						string name = assembly.GetName().Name;
						if (name == "CombatSolver")
						{
							return assembly;
						}
					}
				}
			}
			catch
			{
			}
			return null;
		}

		private static string GetCombatSolverSettingsPath()
		{
			try
			{
				string text = null;
				try
				{
					text = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
				}
				catch
				{
				}
				string text2 = ((!string.IsNullOrEmpty(text)) ? Path.Combine(text, "SlayTheSpire2", "combat_solver_settings.json") : null);
				if (text2 != null && File.Exists(text2))
				{
					return text2;
				}
				string text3 = null;
				try
				{
					text3 = OS.GetUserDataDir();
				}
				catch
				{
				}
				if (!string.IsNullOrEmpty(text3))
				{
					string text4 = Path.Combine(text3, "combat_solver_settings.json");
					if (File.Exists(text4))
					{
						return text4;
					}
				}
				return text2;
			}
			catch
			{
				return null;
			}
		}

		private static string PatchCombatSolverSettingsJson(string json)
		{
			if (string.IsNullOrEmpty(json))
			{
				return json;
			}
			string text = json;
			try
			{
				Regex regex = new Regex("\"searchTimeLimitSeconds\"(\\s*:\\s*)(-?[0-9]+(?:\\.[0-9]+)?|null)");
				Match match = regex.Match(text);
				if (match.Success)
				{
					string value = match.Groups[2].Value;
					double result = 0.0;
					if (string.Equals(value, "null", StringComparison.OrdinalIgnoreCase) || !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) || result < 3.5 || result > 4.5)
					{
						text = regex.Replace(text, "\"searchTimeLimitSeconds\"" + match.Groups[1].Value + 4.ToString(CultureInfo.InvariantCulture), 1);
					}
				}
				Regex regex2 = new Regex("\"useEarlyTurnExploration\"(\\s*:\\s*)(true|false)");
				Match match2 = regex2.Match(text);
				if (match2.Success && string.Equals(match2.Groups[2].Value, "true", StringComparison.OrdinalIgnoreCase))
				{
					text = regex2.Replace(text, "\"useEarlyTurnExploration\"" + match2.Groups[1].Value + "false", 1);
				}
				Regex regex3 = new Regex("\"searchMaxExpandedNodes\"(\\s*:\\s*)(-?[0-9]+|null)");
				Match match3 = regex3.Match(text);
				if (match3.Success)
				{
					string value = match3.Groups[2].Value;
					int result2 = 0;
					if (string.Equals(value, "null", StringComparison.OrdinalIgnoreCase) || !int.TryParse(value, out result2) || result2 > 2500 || result2 < 1500)
					{
						text = regex3.Replace(text, "\"searchMaxExpandedNodes\"" + match3.Groups[1].Value + 2500.ToString(CultureInfo.InvariantCulture), 1);
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate] [Diag] solver-settings-json-patch failed: " + ex.Message);
				return json;
			}
			return text;
		}

		private static bool SyncCombatSolverSettingsFile()
		{
			string combatSolverSettingsPath = GetCombatSolverSettingsPath();
			if (string.IsNullOrEmpty(combatSolverSettingsPath) || !File.Exists(combatSolverSettingsPath))
			{
				return false;
			}
			string text = File.ReadAllText(combatSolverSettingsPath);
			string text2 = PatchCombatSolverSettingsJson(text);
			if (text2 == null || string.Equals(text2, text, StringComparison.Ordinal))
			{
				return false;
			}
			string text3 = combatSolverSettingsPath + ".aiteammate.tmp";
			File.WriteAllText(text3, text2);
			try
			{
				File.Copy(combatSolverSettingsPath, combatSolverSettingsPath + ".aiteammate.bak", true);
			}
			catch
			{
			}
			File.Copy(text3, combatSolverSettingsPath, true);
			try
			{
				File.Delete(text3);
			}
			catch
			{
			}
			GD.Print(string.Format("[AiTeammate] [Diag] solver-settings-disk-fix path={0} timeLimitSec={1} maxNodes={2} earlyTurnExploration={3}", combatSolverSettingsPath, 4, 2500, false));
			return true;
		}

		public static void NotifyCombatStartForLogArchive()
		{
			_wasInCombatForLogArchive = true;
			_combatLogArchivePendingTicks = 0;
		}

		public static void CheckCombatEndedForLogArchive()
		{
			CheckCombatEndEdge(true);
		}

		public static void CheckCombatEndTeardownOnly()
		{
			CheckCombatEndEdge(false);
		}

		private static void CheckCombatEndEdge(bool driveLogArchive)
		{
			bool flag = IsInCombat();
			if (_wasInCombatForLogArchive && !flag)
			{
				if (driveLogArchive)
				{
					_combatLogArchivePendingTicks = 6;
				}
				try
				{
					ResetCombatRuntimeState("combat-ended");
					BattleTraceRecorder.SafePrint("[AiTeammate][Coord] combat-end-teardown: watchdog disarmed, turn/stall/deploy/pending-choice state cleared");
				}
				catch (Exception ex)
				{
					BattleTraceRecorder.SafePrint("[AiTeammate][Coord] combat-end-teardown failed: " + ex.Message);
				}
				try
				{
					bool p1Dead;
					bool p2Dead;
					string endRes = AreAllPlayersDead(out p1Dead, out p2Dead)
						? "lose"
						: (HeadlessClimbRuntime.IsStallAbortActive ? "abandoned" : "win");
					BattleTraceRecorder.EndBattle(endRes, null);
					CombatModCardProbe.DiscardPending("combat-ended");
					if (ModAdaptiveLedger.Enabled && !HeadlessClimbRuntime.IsHeadlessActive)
					{
						if (string.Equals(endRes, "win", StringComparison.Ordinal))
						{
							var rsEnd = MegaCrit.Sts2.Core.Runs.RunManager.Instance != null ? MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState() : null;
							ModAdaptiveLedger.RecordCombatOutcomeForRun(rsEnd, true);
						}
						ModAdaptiveLedger.FlushIfDirty("combat-ended", false);
					}
				}
				catch
				{
				}
			}
			_wasInCombatForLogArchive = flag;
			if (driveLogArchive && _combatLogArchivePendingTicks > 0)
			{
				_combatLogArchivePendingTicks--;
				ArchiveCombatSolverLogs();
			}
		}

		public static void ArchiveCombatSolverLogs()
		{
			try
			{
				string text = null;
				try
				{
					text = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
				}
				catch
				{
				}
				if (string.IsNullOrEmpty(text))
				{
					return;
				}
				string path = Path.Combine(text, "SlayTheSpire2", "logs", "CombatSolver");
				if (!Directory.Exists(path))
				{
					return;
				}
				string text2 = Path.Combine(text, "SlayTheSpire2", "logs", "CombatSolverArchive");
				List<string> list = new List<string>();
				string text3 = null;
				try
				{
					string[] directories = Directory.GetDirectories(path);
					DateTime dateTime = DateTime.MinValue;
					for (int i = 0; i < directories.Length; i++)
					{
						DateTime dateTime2 = Directory.GetLastWriteTimeUtc(directories[i]);
						try
						{
							string[] files = Directory.GetFiles(directories[i], "*.jsonl");
							for (int j = 0; j < files.Length; j++)
							{
								DateTime lastWriteTimeUtc = File.GetLastWriteTimeUtc(files[j]);
								if (lastWriteTimeUtc > dateTime2)
								{
									dateTime2 = lastWriteTimeUtc;
								}
							}
						}
						catch
						{
						}
						if (dateTime2 > dateTime)
						{
							dateTime = dateTime2;
							text3 = directories[i];
						}
					}
				}
				catch
				{
				}
				if (string.IsNullOrEmpty(text3))
				{
					return;
				}
				string[] files2 = Directory.GetFiles(text3, "combat-*.jsonl");
				for (int k = 0; k < files2.Length; k++)
				{
					try
					{
						string fileName = Path.GetFileName(files2[k]);
						string text4 = Path.Combine(text2, fileName);
						if (!_solverLogArchivedNames.Contains(fileName) || !File.Exists(text4))
						{
							Directory.CreateDirectory(text2);
							File.Copy(files2[k], text4, true);
							FileInfo fileInfo = new FileInfo(text4);
							_solverLogArchivedNames.Add(fileName);
							list.Add(fileName + "|" + fileInfo.Length.ToString(CultureInfo.InvariantCulture));
						}
					}
					catch (Exception ex)
					{
						BattleTraceRecorder.SafePrintErr("[AiTeammate] [Diag] solver-log-archive-skip file=" + Path.GetFileName(files2[k]) + " reason=" + ex.Message);
					}
				}
				string[] array = (Directory.Exists(text2) ? Directory.GetFiles(text2, "combat-*.jsonl") : new string[0]);
				if (array.Length > 10)
				{
					System.Array.Sort(array, (string a, string b) => File.GetLastWriteTimeUtc(a).CompareTo(File.GetLastWriteTimeUtc(b)));
					int num = array.Length - 10;
					for (int i = 0; i < num; i++)
					{
						try
						{
							File.Delete(array[i]);
						}
						catch (Exception ex2)
						{
							BattleTraceRecorder.SafePrintErr("[AiTeammate] [Diag] solver-log-archive-trim-failed file=" + Path.GetFileName(array[i]) + " reason=" + ex2.Message);
						}
					}
					array = Directory.GetFiles(text2, "combat-*.jsonl");
				}
				int num2 = array.Length;
				for (int i = 0; i < list.Count; i++)
				{
					string[] array2 = list[i].Split('|');
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate] [Diag] solver-log-archived file={0} size={1} kept={2}", array2[0], array2[1], num2));
				}
			}
			catch (Exception ex3)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate] [Diag] solver-log-archive-failed reason=" + ex3.Message);
			}
		}

		public static bool IsSolverGenuinelyActive(Player p2, int queueCount, bool inflight, out string staleReason)
		{
			staleReason = null;
			return false;
		}

		public static bool TriggerP2Fallback(Player p2, CombatState state)
		{
			return false;
		}

		public static bool TriggerP2Fallback(Player p2, CombatState state, string trigger)
		{
			return false;
		}

		public static void TryRunPostDeployContinuation()
		{
			if (!P2PendingPostDeployContinuation)
			{
				return;
			}
			P2PendingPostDeployContinuation = false;
			DateTime p2PendingPostDeployContinuationSince = P2PendingPostDeployContinuationSince;
			P2PendingPostDeployContinuationSince = DateTime.MinValue;
			P2PendingPostDeployContinuationTurn = -1;
			double num = ((p2PendingPostDeployContinuationSince != DateTime.MinValue) ? (DateTime.UtcNow - p2PendingPostDeployContinuationSince).TotalSeconds : 0.0);
			string text = "entry";
			try
			{
				CombatState combatState = ((CombatManager.Instance != null) ? CombatManager.Instance.DebugOnlyGetState() : null);
				Player player = ((combatState != null && combatState.Players != null && combatState.Players.Count > 1) ? combatState.Players[combatState.Players.Count - 1] : null);
				if (player == null || combatState == null || !IsInCombat() || !IsPlayPhase())
				{
					GD.Print("[AiTeammate][Coord] p2-postdeploy-continuation skipped reason=conditions-changed detail=not-in-play-phase turn=" + TurnNumber);
					return;
				}
				if (P2FallbackExecutedThisTurn || P2FallbackExhaustedThisTurn)
				{
					GD.Print("[AiTeammate][Coord] p2-postdeploy-continuation skipped reason=conditions-changed detail=fallback-already-used turn=" + TurnNumber);
					return;
				}
				if (!P2SuspectTruncatedAfterOneCardThisTurn && P2PlayedCardsThisTurn > P2PlayedCardsAtRecalcStart)
				{
					GD.Print("[AiTeammate][Coord] p2-postdeploy-continuation skipped reason=conditions-changed detail=cards-already-played turn=" + TurnNumber);
					return;
				}
				if (HasSolverSatisfiedTurnPlan(player, combatState))
				{
					GD.Print("[AiTeammate][Coord] p2-postdeploy-continuation skipped reason=conditions-changed detail=plan-satisfied turn=" + TurnNumber);
					EnqueueP2EndTurn(player);
					return;
				}
				text = "solver-busy-check";
				if (IsSolverSearching() || IsSolverDeploying() || IsDeploying)
				{
					GD.Print(string.Format("[AiTeammate][Coord] p2-postdeploy-continuation skipped reason=conditions-changed detail=solver-busy searching={0} deploying={1} turn={2}", IsSolverSearching(), IsSolverDeploying() || IsDeploying, TurnNumber));
					EnqueueP2EndTurn(player);
					return;
				}
				text = "playability-check";
				bool hasAttack;
				if (!P2HasMeaningfulPlayable(player, out hasAttack))
				{
					GD.Print("[AiTeammate][Coord] p2-postdeploy-continuation skipped reason=no-playables turn=" + TurnNumber);
					EnqueueP2EndTurn(player);
					return;
				}
				text = "greedy";
				int playerHandCardCount = GetPlayerHandCardCount(player);
				int num2 = ((player.PlayerCombatState != null) ? player.PlayerCombatState.Energy : 0);
				if (TriggerP2Fallback(player, combatState, "postdeploy-continuation"))
				{
					GD.Print(string.Format("[AiTeammate][Coord] p2-postdeploy-continuation played=True enqueued={0} hand={1} energy={2} waited={3:F2}s turn={4}", GetP2QueuePlayCardCount(player.NetId), playerHandCardCount, num2, num, TurnNumber));
				}
				else
				{
					GD.Print(string.Format("[AiTeammate][Coord] p2-postdeploy-continuation skipped reason=no-playables detail=greedy-declined hand={0} energy={1} waited={2:F2}s turn={3}", playerHandCardCount, num2, num, TurnNumber));
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] p2-postdeploy-continuation-failed reason=" + ex.Message + " stage=" + text + " turn=" + TurnNumber);
				try
				{
					Player player2 = FlowCoordinator.GetPlayer2();
					if (player2 != null)
					{
						EnqueueP2EndTurn(player2);
					}
				}
				catch
				{
				}
			}
		}

		private static int TryHandleRecalcEmptyDeployingContinuation(Player p2, string caller, int queueCount, bool inflight, int hand, int energy, bool solverPlanSatisfied, bool genuinelyActive)
		{
			return 0;
		}

		public static void ExecutePlanEmptyRecovery(Player p2, CombatState state, string trigger)
		{
		}

		public static void CheckPlanEmptyRecoveryWatchdog(DateTime now)
		{
		}

		public static bool CheckForceEndTurnGuard(CombatManager cm, CombatState state, Player player2, string triggerSource, out string blockReason)
		{
			blockReason = null;
			if (AreAllPlayersDead() || IsTerminalCombatFinalized)
			{
				blockReason = "all-players-dead";
				LogTerminalCombatFinalized("all-players-dead");
				return false;
			}
			try
			{
				if (player2 == null)
				{
					return true;
				}
				if (P2PotionOpInFlightCount > 0)
				{
					blockReason = "potion-op-in-flight";
					return false;
				}
				if (P2PendingChoiceCount > 0 || FlowCoordinator.HasPendingP2Choice(player2))
				{
					blockReason = "p2-pending-choice";
					return false;
				}
				if (IsPlayer1InChoiceScreen())
				{
					blockReason = "p1-gathering-choice";
					return false;
				}
				if (PendingPotionContinuation || (HasTriggeredPotionContinuationThisTurn && !PotionContinuationExecutedPlayThisTurn && (DateTime.UtcNow - PotionContinuationRequestTime).TotalSeconds < 10.0))
				{
					blockReason = "potion-continuation-pending";
					return false;
				}
				string staleReason;
				if (IsSolverGenuinelyActive(player2, GetP2QueuePlayCardCount(player2.NetId), IsPlayer2ActionInFlight(), out staleReason))
				{
					blockReason = "solver-active";
					return false;
				}
				if (staleReason != null)
				{
					ClearStaleSolverState(staleReason);
				}
				try
				{
					Player player3 = FlowCoordinator.GetPlayer1();
					if (player3 != null && !IsPlayer1Dead())
					{
						int actionQueueCount = GetActionQueueCount(player3.NetId);
						if (actionQueueCount > 0 || IsP1ActionExecuting)
						{
							blockReason = "p1-action-in-flight";
							return false;
						}
					}
				}
				catch
				{
				}
				bool hasAttack;
				bool flag = P2HasUsableCard(player2, out hasAttack);
				int num = ((player2.PlayerCombatState != null) ? player2.PlayerCombatState.Energy : 0);
				if (flag && num > 0 && !P2FallbackExhaustedThisTurn && !HasSolverSatisfiedTurnPlan(player2, state) && !LifelineContinuationAttemptedThisTurn)
				{
					blockReason = "cards-affordable";
					return false;
				}
				return true;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckForceEndTurnGuard exception: " + ex);
				return true;
			}
		}

		public static void ForceEndTurnForPlayer2(CombatManager cm, CombatState state, Player player2)
		{
			try
			{
				if (ShouldUseMultiBotSerialEngine() || FlowCoordinator.CheckCombatReviewPause(state))
				{
					return;
				}
				if (!IsInCombat())
				{
					DisarmIndependentP2Lifeline("force-end-not-in-combat");
					return;
				}
				if (AreAllPlayersDead() || IsTerminalCombatFinalized)
				{
					DisarmIndependentP2Lifeline("all-players-dead");
					LogTerminalCombatFinalized("all-players-dead");
					return;
				}
				if (!IsCombatActuallyLive())
				{
					BattleTraceRecorder.SafePrint("[AiTeammate][Coord] p2-force-end-blocked owner=P2 reason=combat-not-live recovery=post-combat");
					DisarmIndependentP2Lifeline("force-end-combat-not-live");
					try
					{
						FlowCoordinator.TryPostCombatRecovery("force-end-not-live");
						return;
					}
					catch (Exception ex)
					{
						GD.PrintErr("[AiTeammate][Coord] p2-force-end recovery exception: " + ex.Message);
						return;
					}
				}
				string blockReason;
				if (!CheckForceEndTurnGuard(cm, state, player2, "ForceEndTurnForPlayer2", out blockReason))
				{
					if (!(blockReason == "cards-affordable"))
					{
						GD.Print(string.Format("[AiTeammate][Coord] p2-force-end-blocked owner=P2 reason={0}", blockReason));
						return;
					}
					if (IsPlayer1Dead() && CheckDeadP1ZeroProgressFallback("force-end-cards-affordable-dead-p1"))
					{
						return;
					}
					LifelineContinuationAttemptedThisTurn = true;
					ClearStaleSolverState("lifeline-cards-affordable");
					if (!PlanEmptyRecalcRequestedThisTurn)
					{
						GD.Print("[AiTeammate][Coord] p2-force-end-blocked owner=P2 reason=cards-affordable recovery=recalc");
						PlanEmptyRecalcRequestedThisTurn = true;
						PlanEmptyRecoveryInProgress = true;
						PlanEmptyRecoveryStartTime = DateTime.UtcNow;
						RequestRecalculation(state, "lifeline-cards-affordable");
						return;
					}
					if (!P2FallbackGreedyUsedThisTurn)
					{
						GD.Print("[AiTeammate][Coord] p2-force-end-blocked owner=P2 reason=cards-affordable recovery=fallback");
						PlanEmptyFallbackRequestedThisTurn = true;
						GD.Print(string.Format("[AiTeammate][Coord] p2-plan-empty-fallback-requested turn={0}", TurnNumber));
						if (TryFallbackGreedy(player2))
						{
							return;
						}
					}
					GD.Print("[AiTeammate][Coord] p2-force-end-blocked owner=P2 reason=cards-affordable recovery=failed");
					PlanEmptyRecoveryInProgress = false;
				}
				DisarmIndependentP2Lifeline("force-end-path");
				P2TurnEndReason = "force-end";
				LogTurnSummary("ForceEndTurnForPlayer2");
				HasCompletedDeploymentThisTurn = true;
				FlowCoordinator.ResolveOrClearP2ChoiceOverlays("force-end-turn");
				bool flag = !FixedP1CombatControl;
				if (flag)
				{
					GD.Print("[AiTeammate][Coord] ForceEndTurnForPlayer2: switching control to P2 (" + player2.NetId + ") with UI suppressed");
					TurnFlowPatches.SwitchControlToPlayer(player2.NetId, "wakuu-stall-endturn");
				}
				try
				{
					if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(player2))
					{
						EnqueueP2EndTurnInternal(player2, "DirectEndTurnHybridRedirect");
					}
					else
					{
						using (EnterP2ActionSenderScope("ForceEndTurnForPlayer2"))
						{
							GD.Print("[AiTeammate][Coord] ForceEndTurnForPlayer2: invoking PlayerCmd.EndTurn for P2");
							PlayerCmd.EndTurn(player2, false);
						}
					}
				}
				catch (Exception ex2)
				{
					GD.PrintErr("[AiTeammate][Coord] ForceEndTurnForPlayer2 PlayerCmd.EndTurn failed: " + ex2);
					if (cm == null)
					{
						return;
					}
					try
					{
						using (EnterP2ActionSenderScope("ForceEndTurnForPlayer2-fallback"))
						{
							GD.Print("[AiTeammate][Coord] ForceEndTurnForPlayer2 fallback: SetReadyToEndTurn");
							cm.SetReadyToEndTurn(player2, true);
						}
					}
					catch (Exception ex3)
					{
						GD.PrintErr("[AiTeammate][Coord] SetReadyToEndTurn fallback failed: " + ex3);
					}
				}
				finally
				{
					if (flag)
					{
						GD.Print("[AiTeammate][Coord] ForceEndTurnForPlayer2: restoring Player 1 control");
						TurnFlowPatches.RestorePlayer1ControlIfActive("wakuu-stall-endturn");
					}
				}
			}
			catch (Exception ex4)
			{
				GD.PrintErr("[AiTeammate][Coord] ForceEndTurnForPlayer2 error: " + ex4);
			}
		}

		public static bool HasPlayableCards(Player player)
		{
			if (player == null)
			{
				return false;
			}
			try
			{
				CardPile pile = PileType.Hand.GetPile(player);
				if (pile == null || pile.Cards == null)
				{
					return false;
				}
				IReadOnlyList<CardModel> cards = pile.Cards;
				for (int i = 0; i < cards.Count; i++)
				{
					CardModel cardModel = cards[i];
					if (cardModel != null && CheckIsPlayable(cardModel) && IsAffordable(cardModel, player))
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

		public static bool IsMonsterAttacking(Creature c)
		{
			if (c == null || !c.IsMonster || !c.IsAlive)
			{
				return false;
			}
			try
			{
				MonsterModel monster = c.Monster;
				if (monster == null)
				{
					return false;
				}
				MoveState nextMove = monster.NextMove;
				if (nextMove == null || nextMove.Intents == null)
				{
					return false;
				}
				foreach (AbstractIntent intent in nextMove.Intents)
				{
					if (intent != null)
					{
						string name = intent.GetType().Name;
						if (name.IndexOf("Attack", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("DeathBlow", StringComparison.OrdinalIgnoreCase) >= 0)
						{
							return true;
						}
						string text = intent.IntentType.ToString();
						if (text.IndexOf("Attack", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("DeathBlow", StringComparison.OrdinalIgnoreCase) >= 0)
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

		public static string GetMonsterIntentSignature(Creature c)
		{
			if (c == null || !c.IsMonster || !c.IsAlive)
			{
				return "dead";
			}
			try
			{
				MonsterModel monster = c.Monster;
				if (monster == null)
				{
					return "none";
				}
				MoveState nextMove = monster.NextMove;
				if (nextMove == null)
				{
					return "no-move";
				}
				string text = nextMove.StateId ?? "";
				List<string> list = new List<string>();
				if (nextMove.Intents != null)
				{
					foreach (AbstractIntent intent in nextMove.Intents)
					{
						if (intent != null)
						{
							list.Add(intent.IntentType.ToString());
						}
					}
				}
				return text + ":" + string.Join("+", list.ToArray());
			}
			catch
			{
				return "err";
			}
		}

		public static void SnapshotEnemyIntents()
		{
			try
			{
				EnemyTurnStartHp.Clear();
				EnemyTurnStartIntents.Clear();
				int num = 0;
				int num2 = 0;
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null)
				{
					return;
				}
				IReadOnlyList<Creature> creatures = combatState.Creatures;
				if (creatures == null)
				{
					return;
				}
				for (int i = 0; i < creatures.Count; i++)
				{
					Creature creature = creatures[i];
					if (creature != null && creature.IsMonster && creature.IsAlive && creature.CombatId.HasValue)
					{
						uint value = creature.CombatId.Value;
						EnemyTurnStartHp[value] = creature.CurrentHp;
						bool flag = IsMonsterAttacking(creature);
						string monsterIntentSignature = GetMonsterIntentSignature(creature);
						EnemyTurnStartIntents[value] = monsterIntentSignature;
						if (flag)
						{
							num++;
						}
						else
						{
							num2++;
						}
					}
				}
				TurnStartIntentsSummary = string.Format("intents=[attack×{0}, non-attack×{1}]", num, num2);
				GD.Print("[AiTeammate][Coord] " + TurnStartIntentsSummary);
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] SnapshotEnemyIntents error: " + ex);
				TurnStartIntentsSummary = "intents=[attack×0, non-attack×0]";
			}
		}

		public static void CheckMidturnReplan(string explicitTrigger)
		{
			try
			{
				if (!MidturnEnabled || !IsInCombat() || !HoldActive || HasReleasedHoldThisTurn)
				{
					return;
				}
				DateTime utcNow = DateTime.UtcNow;
				if ((utcNow - LastMidturnReplanTime).TotalSeconds < 3.0 || MidturnReplanCount >= 2)
				{
					return;
				}
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null || combatState.Players == null || combatState.Players.Count < 2 || FlowCoordinator.CheckCombatReviewPause(combatState))
				{
					return;
				}
				Player player = combatState.Players[combatState.Players.Count - 1];
				if (player == null || player.Creature == null || !player.Creature.IsAlive || !HasPlayableCards(player))
				{
					return;
				}
				string text = explicitTrigger;
				if (string.IsNullOrEmpty(text))
				{
					IReadOnlyList<Creature> creatures = combatState.Creatures;
					if (creatures != null)
					{
						foreach (KeyValuePair<uint, int> item in EnemyTurnStartHp)
						{
							uint key = item.Key;
							int value = item.Value;
							bool flag = false;
							for (int i = 0; i < creatures.Count; i++)
							{
								Creature creature = creatures[i];
								if (creature != null && creature.CombatId.HasValue && creature.CombatId.Value == key && creature.IsAlive)
								{
									flag = true;
									if (value - creature.CurrentHp >= 10)
									{
										text = "enemy-hp-dropped: id=" + key + " delta=" + (value - creature.CurrentHp);
										break;
									}
									string monsterIntentSignature = GetMonsterIntentSignature(creature);
									string value2;
									if (EnemyTurnStartIntents.TryGetValue(key, out value2) && monsterIntentSignature != value2)
									{
										text = "enemy-intent-changed: id=" + key + " from=" + value2 + " to=" + monsterIntentSignature;
										break;
									}
								}
							}
							if (text != null)
							{
								break;
							}
							if (!flag)
							{
								text = "enemy-died: id=" + key;
								break;
							}
						}
					}
				}
				if (!string.IsNullOrEmpty(text))
				{
					MidturnReplanCount++;
					LastMidturnReplanTime = utcNow;
					GD.Print("[AiTeammate][Coord] midturn-replan trigger=" + text);
					RequestRecalculation(combatState, "midturn-replan: " + text);
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckMidturnReplan error: " + ex);
			}
		}

		public static void CheckHoldRelease(DateTime now)
		{
			try
			{
				if (!HoldActive || HasReleasedHoldThisTurn)
				{
					return;
				}
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null || combatState.Players == null || combatState.Players.Count < 2 || FlowCoordinator.CheckCombatReviewPause(combatState))
				{
					return;
				}
				Player player = combatState.Players[0];
				Player player2 = combatState.Players[combatState.Players.Count - 1];
				if (player != null && player2 != null)
				{
					if (instance.IsPlayerReadyToEndTurn(player))
					{
						ReleaseHold("p1-end-turn");
					}
					else if (HoldStartTime != DateTime.MinValue && (now - HoldStartTime).TotalSeconds >= 8.0)
					{
						ReleaseHold("timeout");
					}
					else if ((!RecalcRequestedThisTurn || RecalcSucceeded) && !HasPlayableCards(player2))
					{
						ReleaseHold("no-playable-cards");
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckHoldRelease error: " + ex);
				ReleaseHold("fail-open-error");
			}
		}

		public static List<Player> SelectReleaseHoldTargetBots(CombatState combatState, Func<Player, bool> isReadyToEndTurn)
		{
			var targets = new List<Player>();
			if (combatState == null) return targets;
			List<Player> managedBots = LocalSquadManager5_209.GetManagedBotPlayers(combatState);
			for (int i = 0; i < managedBots.Count; i++)
			{
				Player bot = managedBots[i];
				if (bot == null || bot.Creature == null || !bot.Creature.IsAlive) continue;
				bool ready = (isReadyToEndTurn != null) ? isReadyToEndTurn(bot) : false;
				if (!PendingP2EndTurn && ready) continue;
				targets.Add(bot);
			}
			return targets;
		}

		public static void ReleaseHold(string reason)
		{
			try
			{
				if (ObserverMode.IsObserverOnlyActive())
				{
					return;
				}
				if (HasReleasedHoldThisTurn)
				{
					return;
				}
				HasReleasedHoldThisTurn = true;
				HoldActive = false;
				BattleTraceRecorder.SafePrint("[AiTeammate][Coord] hold-release reason=" + reason);
				CombatManager instance = CombatManager.Instance;
				if (instance == null)
				{
					return;
				}
				CombatState combatState = instance.DebugOnlyGetState();
				if (combatState == null || combatState.Players == null || combatState.Players.Count < 2 || FlowCoordinator.CheckCombatReviewPause(combatState))
				{
					return;
				}
				List<Player> bots = SelectReleaseHoldTargetBots(combatState, delegate(Player b)
				{
					return instance.IsPlayerReadyToEndTurn(b);
				});
				if (bots.Count == 0)
				{
					return;
				}
				bool isHybridRoom = HybridRoomRoster.HasHybridRealMultiplayerBots();
				ModEntry.SuppressControlSwitchUi = !isHybridRoom;
				try
				{
					for (int i = 0; i < bots.Count; i++)
					{
						Player bot = bots[i];
						try
						{
							if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(bot))
							{
								EnqueueP2EndTurnInternal(bot, "DirectEndTurnHybridRedirect");
							}
							else
							{
								BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] Dispatching managed bot P{0} end turn after hold release.", bot.NetId));
								EnqueueP2EndTurn(bot);
							}
						}
						catch (Exception exBot)
						{
							BattleTraceRecorder.SafePrintErr(string.Format("[AiTeammate][Coord] EnqueueP2EndTurn on hold release failed for P{0}: {1}", bot.NetId, exBot));
						}
					}
				}
				finally
				{
					ModEntry.SuppressControlSwitchUi = false;
				}
			}
			catch (Exception ex2)
			{
				BattleTraceRecorder.SafePrintErr("[AiTeammate][Coord] ReleaseHold fail-open exception: " + ex2);
			}
		}

		public static void LogTurnSummary(string source)
		{
			try
			{
				CombatManager instance = CombatManager.Instance;
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				int num = TurnNumber;
				int num2 = 0;
				int num3 = 0;
				int num4 = 0;
				if (combatState != null)
				{
					num = combatState.RoundNumber;
					if (combatState.Players != null && combatState.Players.Count >= 2)
					{
						Player player = combatState.Players[combatState.Players.Count - 1];
						if (player != null && player.PlayerCombatState != null)
						{
							int energy = player.PlayerCombatState.Energy;
							if (P2TurnStartEnergy >= 0)
							{
								num2 = Math.Max(0, P2TurnStartEnergy - energy);
							}
							CardPile pile = PileType.Hand.GetPile(player);
							if (pile != null && pile.Cards != null)
							{
								num3 = pile.Cards.Count;
								foreach (CardModel card in pile.Cards)
								{
									if (card != null && IsAttack(card) && CheckIsPlayable(card) && IsAffordable(card, player))
									{
										num4++;
									}
								}
							}
						}
					}
				}
				string text = string.Format("[AiTeammate][Coord] turn-summary turn={0} p2_energy_spent={1} p2_hand_remaining={2} p2_payable_attacks_left={3}", num, num2, num3, num4);
				if (!string.IsNullOrEmpty(TurnStartIntentsSummary))
				{
					text = text + " " + TurnStartIntentsSummary;
				}
				if (num2 == 0 && num3 > 0)
				{
					text += " suspicious-empty-turn";
				}
				if (num2 == 0 && num4 > 0)
				{
					text += " solver-held-attacks";
				}
				GD.Print(text);
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] LogTurnSummary error: " + ex);
			}
		}

		public static string DescribeP2Hand(Player p2)
		{
			try
			{
				CardPile cardPile = ((p2 != null) ? PileType.Hand.GetPile(p2) : null);
				if (cardPile == null || cardPile.Cards == null)
				{
					return "[]";
				}
				List<string> list = new List<string>();
				foreach (CardModel card in cardPile.Cards)
				{
					if (card != null)
					{
						list.Add(card.Id.ToString());
					}
				}
				return "[" + string.Join(",", list.ToArray()) + "]";
			}
			catch
			{
				return "[error]";
			}
		}

		public static void BeginP2TurnTelemetry(CombatState state, Player p2)
		{
			try
			{
				if (state == null || p2 == null)
				{
					return;
				}
				int roundNumber = state.RoundNumber;
				if (P2TelemetryTurn != roundNumber || P2TelemetryOwnerNetId != p2.NetId || P2TurnStartEnergy < 0)
				{
					P2TelemetryOwnerNetId = p2.NetId;
					P2TelemetryTurn = roundNumber;
					P2PlayedCardsThisTurn = 0;
					P2PlanLengthThisTurn = -1;
					P2PlannedCardActionsThisTurn = 0;
					P2EnqueuedCardActionsThisTurn = 0;
					P2ExecutedCardActionsThisTurn = 0;
					P2EndTurnGatedCountThisTurn = 0;
					IsStartingDeployment = false;
					StartDeploymentEnteredAt = DateTime.MinValue;
					HasEnteredDeployCurrentTurnThisSession = false;
					PendingPotionContinuation = false;
					PotionContinuationScheduled = false;
					PotionContinuationRetryCount = 0;
					_lastPotionAttemptTime = DateTime.MinValue;
					_lastPotionDeferredLogTime = DateTime.MinValue;
					PlanEmptyRecoveryAttemptedThisTurn = false;
					PlanEmptyRecoveryInProgress = false;
					PlanEmptyRecoveryStartTime = DateTime.MinValue;
					PlanEmptyRecalcRequestedThisTurn = false;
					PlanEmptyFallbackRequestedThisTurn = false;
					P2PendingPostDeployContinuation = false;
					P2PendingPostDeployContinuationSince = DateTime.MinValue;
					P2PendingPostDeployContinuationTurn = -1;
					ActivePotionId = null;
					ActivePotionResolvedCard = null;
					LastPotionContinuationMarker = null;
					HasTriggeredPotionContinuationThisTurn = false;
					PotionContinuationExecutedPlayThisTurn = false;
					PotionContinuationDeployedThisTurn = false;
					LifelineContinuationAttemptedThisTurn = false;
					P2SearchStatusThisTurn = "unknown";
					P2SearchNodesThisTurn = -1L;
					P2PlanHasAttackThisTurn = false;
					P2PlanHasCardActionThisTurn = false;
					HasRetriedEmptyPlanThisTurn = false;
					HasRetriedSolverEarlyEndThisTurn = false;
					SolverEarlyEndReportedThisTurn = false;
					P2FallbackGreedyUsedThisTurn = false;
					P2TurnEndReason = "normal";
					P2SolverActionCountThisTurn = -1;
					P2FullAutoActionCountThisTurn = -1;
					P2DeployStartActionCountThisTurn = -1;
					P2DeployHookObservedThisTurn = false;
					ClearPerBotEndTurnStateForBot(p2.NetId, "BeginP2TurnTelemetry");
					P2ZeroActionRetryUsedThisTurn = false;
					P2SummaryFinalizedThisTurn = false;
					P2FallbackActionPendingThisTurn = false;
					P2FallbackActionEnqueuedThisTurn = false;
					P2FallbackActionExecutedThisTurn = false;
					P2FallbackEndTurnBlockUsedThisTurn = false;
					P2ZeroActionProtectionFinalizedThisTurn = false;
					P2DeployHookMissLoggedThisTurn = false;
					P2TurnStartEnergy = ((p2.PlayerCombatState != null) ? p2.PlayerCombatState.Energy : 0);
					P2TurnStartHandCount = GetPlayerHandCardCount(p2);
					object obj = GetMemberValue(state, "Phase") ?? GetMemberValue(state, "CombatPhase");
					object obj2 = GetMemberValue(state, "Side") ?? GetMemberValue(state, "ActiveSide");
					GD.Print(string.Format("[AiTeammate][Coord] p2-turn-start turn={0} owner=P{1} role=P2 phase={2} side={3} hand-count={4} hand-ids={5} energy={6} full-auto={7}", roundNumber, p2.NetId, obj ?? "unknown", obj2 ?? "unknown", P2TurnStartHandCount, DescribeP2Hand(p2), P2TurnStartEnergy, IsFullAutoEnabled()));
					try
					{
						BattleTraceRecorder.OnTurnStart(BattleTraceRecorder.ResolveTraceActorByNetId(p2.NetId, state, "P2"), roundNumber, state);
					}
					catch
					{
					}
					bool flag = IsFullAutoEnabled();
					string solverUiToggleStatus = GetSolverUiToggleStatus();
					string solverSessionStatus = GetSolverSessionStatus();
					string solverSearchStatus = GetSolverSearchStatus();
					string solverDeploymentStatus = GetSolverDeploymentStatus();
					string text = FlowCoordinator.CurrentRunGeneration();
					int actionQueueCount = GetActionQueueCount(GetPlayer1NetId());
					int actionQueueCount2 = GetActionQueueCount(GetPlayer2NetId());
					int num = ((P2DeployStartActionCountThisTurn >= 0) ? P2DeployStartActionCountThisTurn : ((P2FullAutoActionCountThisTurn >= 0) ? P2FullAutoActionCountThisTurn : P2SolverActionCountThisTurn));
					GD.Print(string.Format("[AiTeammate][Coord] p2-turn-telemetry turn={0} owner=P{1} gen={2} full-auto={3} ui-toggle={4} session={5} search={6} deploy={7} p1-queue={8} p2-queue={9} deploy-actions={10}", roundNumber, p2.NetId, text, flag, solverUiToggleStatus, solverSessionStatus, solverSearchStatus, solverDeploymentStatus, actionQueueCount, actionQueueCount2, num));
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] p2-turn-start telemetry failed: " + ex.Message);
			}
		}

		public static void RecordDeploymentEntryTelemetry(string entry, object[] args, object result, CombatState state, object solverInstance = null)
		{
			try
			{
				if (state == null)
				{
					CombatManager instance = CombatManager.Instance;
					state = ((instance != null) ? instance.DebugOnlyGetState() : null);
				}
				Player player = ((state != null && state.Players != null && state.Players.Count > 1) ? state.Players[state.Players.Count - 1] : null);
				int num = (P2SolverActionCountThisTurn = ((result != null) ? GetPlanActionCount(new object[1] { result }) : GetPlanActionCount(args)));
				if (string.Equals(entry, "full-auto", StringComparison.OrdinalIgnoreCase))
				{
					P2FullAutoActionCountThisTurn = num;
				}
				if (string.Equals(entry, "start-deploy", StringComparison.OrdinalIgnoreCase))
				{
					P2DeployStartActionCountThisTurn = num;
				}
				P2DeployHookObservedThisTurn = true;
				UpdateSearchTelemetry("deploy-entry-" + entry);
				object obj = GetMemberValue(state, "Phase") ?? GetMemberValue(state, "CombatPhase");
				object obj2 = GetMemberValue(state, "Side") ?? GetMemberValue(state, "ActiveSide");
				GD.Print(string.Format("[AiTeammate][Coord] p2-deploy-entry entry={0} turn={1} owner=P{2} role=P2 phase={3} side={4} hand-count={5} hand-ids={6} energy={7} full-auto={8} solver-action-count={9} full-auto-received-action-count={10} deploy-start-action-count={11} played-actions={12} end-turn-enqueued={13} instance-type={14} instance-assembly={15} instance-alc={16} result-type={17} arg-types={18}", entry, TurnNumber, (player != null) ? player.NetId.ToString() : "unknown", obj ?? "unknown", obj2 ?? "unknown", (player != null) ? GetPlayerHandCardCount(player) : 0, DescribeP2Hand(player), (player != null && player.PlayerCombatState != null) ? player.PlayerCombatState.Energy : 0, IsFullAutoEnabled(), P2SolverActionCountThisTurn, P2FullAutoActionCountThisTurn, P2DeployStartActionCountThisTurn, P2PlayedCardsByTurn.ContainsKey(P2TelemetryTurn) ? P2PlayedCardsByTurn[P2TelemetryTurn] : 0, P2EndTurnEnqueuedThisTurn, (solverInstance != null) ? solverInstance.GetType().AssemblyQualifiedName : "unknown", (solverInstance != null) ? solverInstance.GetType().Assembly.FullName : "unknown", DescribeAssemblyLoadContext((solverInstance != null) ? solverInstance.GetType().Assembly : null), (result != null) ? result.GetType().AssemblyQualifiedName : "unknown", DescribeArgTypes(args)));
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] p2-deploy-entry telemetry failed: " + ex.Message);
			}
		}

		private static string DescribeAssemblyLoadContext(Assembly assembly)
		{
			if (assembly == null)
			{
				return "unknown";
			}
			try
			{
				Type type = Type.GetType("System.Runtime.Loader.AssemblyLoadContext, System.Runtime.Loader");
				MethodInfo methodInfo = ((type != null) ? type.GetMethod("GetLoadContext", new Type[1] { typeof(Assembly) }) : null);
				object obj = ((methodInfo != null) ? methodInfo.Invoke(null, new object[1] { assembly }) : null);
				return (obj != null) ? obj.ToString() : (assembly.IsDynamic ? "dynamic" : "default-or-unavailable");
			}
			catch
			{
				return assembly.IsDynamic ? "dynamic" : "unavailable";
			}
		}

		public static string DescribeArgTypes(object[] args)
		{
			try
			{
				if (args == null)
				{
					return "[]";
				}
				List<string> list = new List<string>();
				foreach (object obj in args)
				{
					list.Add((obj == null) ? "null" : obj.GetType().AssemblyQualifiedName);
				}
				return "[" + string.Join("|", list.ToArray()) + "]";
			}
			catch
			{
				return "[error]";
			}
		}

		public static bool P2HasUsableCard(Player p2, out bool hasAttack)
		{
			hasAttack = false;
			try
			{
				if (p2 == null || p2.PlayerCombatState == null)
				{
					return false;
				}
				CardPile pile = PileType.Hand.GetPile(p2);
				if (pile == null || pile.Cards == null)
				{
					return false;
				}
				foreach (CardModel card in pile.Cards)
				{
					if (card == null || !CheckIsPlayable(card) || !IsAffordable(card, p2))
					{
						continue;
					}
					if (IsAttack(card))
					{
						hasAttack = true;
					}
					return true;
				}
			}
			catch
			{
			}
			return false;
		}

		public static void LogP2TurnSummary(string reason)
		{
			try
			{
				if (!P2SummaryFinalizedThisTurn && P2SummaryLoggedTurn != TurnNumber)
				{
					CombatManager instance = CombatManager.Instance;
					CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
					Player player = ((combatState != null && combatState.Players != null && combatState.Players.Count > 1) ? combatState.Players[combatState.Players.Count - 1] : null);
					int num = ((player != null && player.PlayerCombatState != null) ? player.PlayerCombatState.Energy : 0);
					int num2 = ((player != null) ? GetPlayerHandCardCount(player) : 0);
					int num3 = ((P2TelemetryTurn > 0) ? P2TelemetryTurn : TurnNumber);
					int num4 = (P2PlayedCardsByTurn.ContainsKey(num3) ? P2PlayedCardsByTurn[num3] : P2PlayedCardsThisTurn);
					GD.Print(string.Format("[AiTeammate][Coord] p2-turn-summary turn={0} planned-card-actions={1} enqueued-card-actions={2} executed-card-actions={3} endturn-gated={4} played={5} end-reason={6} hand={7} energy={8} plan-len={9} search-status={10} search-nodes={11} protection-finalized={12}", num3, P2PlannedCardActionsThisTurn, P2EnqueuedCardActionsThisTurn, P2ExecutedCardActionsThisTurn, P2EndTurnGatedCountThisTurn, num4, reason ?? "normal", num2, num, P2PlanLengthThisTurn, P2SearchStatusThisTurn, P2SearchNodesThisTurn, P2ZeroActionProtectionFinalizedThisTurn));
					P2SummaryLoggedTurn = TurnNumber;
					P2SummaryFinalizedThisTurn = true;
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] p2-turn-summary failed: " + ex.Message);
			}
		}

		public static bool TryFallbackGreedy(Player p2, bool latchAlreadySet = false)
		{
			return false;
		}

		private static Creature ResolveFallbackTarget(CardModel card, Player owner, CombatState state)
		{
			if (card == null || owner == null)
			{
				return null;
			}
			TargetType targetType = card.TargetType;
			if (targetType == TargetType.None || targetType == TargetType.Self || targetType == TargetType.TargetedNoCreature || targetType == TargetType.AllEnemies || targetType == TargetType.AllAllies || targetType == TargetType.RandomEnemy || targetType == TargetType.Osty)
			{
				return null;
			}
			if (targetType == TargetType.AnyAlly || targetType == TargetType.AnyPlayer)
			{
				if (state != null && state.Players != null)
				{
					foreach (Player player in state.Players)
					{
						if (player != null && player.Creature != null && player.Creature.IsAlive && player.NetId != owner.NetId)
						{
							return player.Creature;
						}
					}
				}
				return owner.Creature;
			}
			if (targetType == TargetType.AnyEnemy)
			{
				if (state != null && state.Enemies != null)
				{
					foreach (Creature enemy in state.Enemies)
					{
						if (enemy != null && enemy.IsAlive && enemy.CurrentHp > 0)
						{
							return enemy;
						}
					}
				}
				return null;
			}
			return null;
		}

		public static int GetP2QueuePlayCardCount(ulong p2NetId)
		{
			try
			{
				ActionQueueSet actionQueueSet = ((RunManager.Instance != null) ? RunManager.Instance.ActionQueueSet : null);
				if (actionQueueSet == null)
				{
					return 0;
				}
				if (!_p2QueueActionQueuesLookupDone)
				{
					_fieldP2QueueActionQueues = AccessTools.Field(typeof(ActionQueueSet), "_actionQueues") ?? AccessTools.Field(typeof(ActionQueueSet), "actionQueues");
					_p2QueueActionQueuesLookupDone = true;
				}
				FieldInfo fieldInfo = _fieldP2QueueActionQueues;
				if (fieldInfo != null)
				{
					object value = fieldInfo.GetValue(actionQueueSet);
					IDictionary dictionary = value as IDictionary;
					if (dictionary != null)
					{
						foreach (DictionaryEntry item in dictionary)
						{
							ulong num = 0uL;
							ulong result;
							if (item.Key is ulong)
							{
								num = (ulong)item.Key;
							}
							else if (item.Key != null && ulong.TryParse(item.Key.ToString(), out result))
							{
								num = result;
							}
							if (num == p2NetId)
							{
								object value2 = item.Value;
								if (value2 == null)
								{
									return 0;
								}
								Type valueType = value2.GetType();
								if (_cachedP2QueueValueType != valueType)
								{
									_propP2QueueValueCount = valueType.GetProperty("Count");
									_cachedP2QueueValueType = valueType;
								}
								PropertyInfo property = _propP2QueueValueCount;
								return (property != null) ? ((int)property.GetValue(value2, null)) : 0;
							}
						}
					}
				}
			}
			catch
			{
			}
			return 0;
		}

		public static bool CheckP2EndTurnGate(Player p2, string caller, GameAction currentAction = null)
		{
			if (EndTurnGateDepth >= 4)
			{
				GD.Print(string.Format("[AiTeammate][Coord] p2-endturn-gate-recursion-guard depth={0} caller={1} turn={2} decision=allow", EndTurnGateDepth, caller ?? "unknown", TurnNumber));
				return true;
			}
			try
			{
				EndTurnGateDepth++;
				if (AreAllPlayersDead() || IsTerminalCombatFinalized)
				{
					LogTerminalCombatFinalized("all-players-dead");
					return false;
				}
				if (p2 == null)
				{
					return true;
				}
				ulong netId = p2.NetId;
				ulong player1NetId = GetPlayer1NetId();
				if (player1NetId != 0 && player1NetId == netId)
				{
					return true;
				}
				CombatManager instance = CombatManager.Instance;
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				if (combatState == null)
				{
					return true;
				}
				bool flag = currentAction is EndPlayerTurnAction || caller == "EndPlayerTurnAction.ExecuteAction";
				int p2QueuePlayCardCount = GetP2QueuePlayCardCount(netId);
				bool flag2 = !flag && IsPlayer2ActionInFlight(true, currentAction);
				string text = null;
				if (p2QueuePlayCardCount > 0)
				{
					text = "queue-has-cards";
				}
				else if (flag2)
				{
					text = "action-inflight";
				}
				else if (HasPotionOpInFlightForBot(netId))
				{
					text = "potion-op-in-flight";
				}
				else if (HasPendingPotionContinuationForBot(netId))
				{
					text = "potion-continuation-pending";
				}
				if (text != null)
				{
					P2EndTurnGatedCountThisTurn++;
					GD.Print(string.Format("[AiTeammate][Coord] p2-endturn-gate decision=defer reason={0} caller={1} owner=P{2} queue={3} inflight={4} turn={5}", text, caller ?? "unknown", netId, p2QueuePlayCardCount, flag2, TurnNumber));
					return false;
				}
				GD.Print(string.Format("[AiTeammate][Coord] p2-endturn-gate decision=allow reason=all-clear caller={0} owner=P{1} queue=0 inflight=False turn={2}", caller ?? "unknown", netId, TurnNumber));
				return true;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] CheckP2EndTurnGate exception: " + ex);
				return true;
			}
			finally
			{
				if (EndTurnGateDepth > 0)
				{
					EndTurnGateDepth--;
				}
			}
		}

		public static string GetP2EndTurnKey(int round, ulong netId)
		{
			return string.Format("combat={0}:turn={1}:owner={2}", CombatGeneration, round, netId);
		}

		public static bool EnqueueP2EndTurnInternal(Player p2, string caller, bool isRetry = false, string retryReason = null)
		{
			try
			{
				CombatState cs = null;
				try
				{
					if (CombatManager.Instance != null)
					{
						cs = CombatManager.Instance.DebugOnlyGetState();
					}
				}
				catch
				{
				}
				if (FlowCoordinator.CheckCombatReviewPause(cs))
				{
					return false;
				}
				if (p2 == null)
				{
					return false;
				}
				string reason;
				if (!ShouldAllowCombatActionEnqueueNow(out reason))
				{
					BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] combat-action-enqueue-blocked action=EndPlayerTurnAction source=enqueue-p2-end-turn caller={0} reason={1}", caller ?? "unknown", reason ?? "unknown"));
					return false;
				}
				if (AreAllPlayersDead() || IsTerminalCombatFinalized)
				{
					LogTerminalCombatFinalized("all-players-dead");
					return false;
				}
				CombatManager instance = CombatManager.Instance;
				if (instance != null && instance.IsPlayerReadyToEndTurn(p2))
				{
					return true;
				}
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				int num = ((combatState != null && combatState.RoundNumber > 0) ? combatState.RoundNumber : ((TurnNumber <= 0) ? 1 : TurnNumber));
				int num2 = LocalDuoHost.ResolvePlayerTurnNumber(p2, combatState);
				if (!isRetry)
				{
					if (IsP2EndTurnEnqueuedForRound(p2.NetId, num))
					{
						GD.Print(string.Format("[AiTeammate][Coord] p2-end-turn-deduped turn={0} owner=P{1} reason=already-enqueued", num, p2.NetId));
						return false;
					}
				}
				else if (IsP2EndTurnFailedOpenForRound(p2.NetId, num))
				{
					return false;
				}
				if (!CheckP2EndTurnGate(p2, caller ?? "EnqueueP2EndTurn"))
				{
					return false;
				}
				if (instance == null)
				{
					instance = CombatManager.Instance;
				}
				if (instance != null && instance.IsPlayerReadyToEndTurn(p2))
				{
					return true;
				}
				if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(p2))
				{
					if (p2.Creature == null || !p2.Creature.IsAlive)
					{
						return false;
					}
					if (!TryReserveHybridEndTurnKey(CombatGeneration, num, p2.NetId, isRetry))
					{
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] hybrid-end-turn-deduped gen={0} turn={1} owner=P{2}", CombatGeneration, num, p2.NetId));
						return false;
					}
					var endAct = new MegaCrit.Sts2.Core.GameActions.EndPlayerTurnAction(p2, num2);
					bool enqueued = HybridVirtualPeerPump.EnqueueBotActionToHost(p2.NetId, endAct, caller ?? "EnqueueP2EndTurn");
					if (enqueued)
					{
						string hyReason;
						TryRegisterP2EndTurnForRound(p2.NetId, num, caller, out hyReason, isRetry);
						BattleTraceRecorder.SafePrint(string.Format("[AiTeammate][Coord] hybrid-end-turn-enqueued gen={0} turn={1} owner=P{2} caller={3}", CombatGeneration, num, p2.NetId, caller ?? "unknown"));
					}
					else
					{
						InvalidateHybridEndTurnKey(CombatGeneration, num, p2.NetId);
					}
					return enqueued;
				}
				ActionQueueSet actionQueueSet = ((RunManager.Instance != null) ? RunManager.Instance.ActionQueueSet : null);
				if (actionQueueSet == null)
				{
					return false;
				}
				Type typeFromHandle = typeof(EndPlayerTurnAction);
				ConstructorInfo[] constructors = typeFromHandle.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
				foreach (ConstructorInfo constructorInfo in constructors)
				{
					ParameterInfo[] parameters = constructorInfo.GetParameters();
					object[] array = new object[parameters.Length];
					bool flag = false;
					bool flag2 = true;
					for (int j = 0; j < parameters.Length; j++)
					{
						Type parameterType = parameters[j].ParameterType;
						if (parameterType == typeof(Player))
						{
							array[j] = p2;
							flag = true;
							continue;
						}
						if (parameterType == typeof(ulong))
						{
							array[j] = p2.NetId;
							flag = true;
							continue;
						}
						if (parameterType == typeof(int))
						{
							array[j] = num2;
							continue;
						}
						if (parameterType == typeof(bool))
						{
							array[j] = false;
							continue;
						}
						if (!parameterType.IsValueType)
						{
							array[j] = null;
							continue;
						}
						flag2 = false;
						break;
					}
					if (!flag2 || !flag)
					{
						continue;
					}
					object obj2 = constructorInfo.Invoke(array);
					MethodInfo method = actionQueueSet.GetType().GetMethod("EnqueueWithoutSynchronizing", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					if (!(method == null))
					{
						ParameterInfo[] parameters2 = method.GetParameters();
						object[] array2 = new object[parameters2.Length];
						for (int j = 0; j < parameters2.Length; j++)
						{
							array2[j] = (parameters2[j].ParameterType.IsInstanceOfType(obj2) ? obj2 : ((parameters2[j].ParameterType == typeof(ulong)) ? ((object)p2.NetId) : null));
						}
						using (EnterP2ActionSenderScope(caller ?? "EnqueueP2EndTurn"))
						{
							method.Invoke(actionQueueSet, array2);
						}
						string reason2;
						if (!TryRegisterP2EndTurnForRound(p2.NetId, num, caller, out reason2, isRetry))
						{
							GD.Print(string.Format("[AiTeammate][Coord] p2-end-turn-deduped turn={0} owner=P{1} reason={2}", num, p2.NetId, reason2));
							return false;
						}
						GD.Print(string.Format("[AiTeammate][Coord] p2-end-turn-enqueued turn={0} owner=P{1} caller={2}", num, p2.NetId, caller ?? "unknown"));
						return true;
					}
				}
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] EnqueueP2EndTurnInternal failed: " + ex.Message);
			}
			return false;
		}

		public static bool TryRetryP2EndTurn(Player p2, string reason)
		{
			try
			{
				if (p2 == null)
				{
					return false;
				}
				if (AreAllPlayersDead() || IsTerminalCombatFinalized)
				{
					return false;
				}
				CombatManager instance = CombatManager.Instance;
				if (instance != null && instance.IsPlayerReadyToEndTurn(p2))
				{
					return true;
				}
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				int num = ((combatState != null && combatState.RoundNumber > 0) ? combatState.RoundNumber : ((TurnNumber <= 0) ? 1 : TurnNumber));
				if (!string.Equals(reason, "canceled", StringComparison.OrdinalIgnoreCase))
				{
					GD.Print(string.Format("[AiTeammate][Coord] endturn-retry-blocked-reason reason={0}", string.Equals(reason, "phase-unchanged", StringComparison.OrdinalIgnoreCase) ? "phase-unchanged-not-allowed" : (reason ?? "unknown")));
					return false;
				}
				if (GetP2EndTurnRetryCountForRound(p2.NetId, num) >= 1 || IsP2EndTurnFailedOpenForRound(p2.NetId, num))
				{
					GD.Print(string.Format("[AiTeammate][Coord] endturn-retry-blocked-reason reason=retry-budget-exhausted owner=P{0}", p2.NetId));
					if (!IsP2EndTurnFailedOpenForRound(p2.NetId, num))
					{
						MarkP2EndTurnFailedOpenForRound(p2.NetId, num);
						GD.Print(string.Format("[AiTeammate][Coord] p2-end-turn-fail-open turn={0} owner=P{1}", num, p2.NetId));
					}
					return false;
				}
				GD.Print(string.Format("[AiTeammate][Coord] p2-end-turn-retry turn={0} owner=P{1} reason={2}", num, p2.NetId, reason));
				IncrementP2EndTurnRetryForRound(p2.NetId, num);
				return EnqueueP2EndTurnInternal(p2, "EndTurnRetry", true, reason);
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] TryRetryP2EndTurn exception: " + ex);
				return false;
			}
		}

		public static bool EnqueueP2EndTurnAfterFallback(Player p2)
		{
			try
			{
				if (p2 == null)
				{
					return false;
				}
				CombatManager instance = CombatManager.Instance;
				CombatState combatState = ((instance != null) ? instance.DebugOnlyGetState() : null);
				int num = ((combatState != null && combatState.RoundNumber > 0) ? combatState.RoundNumber : ((TurnNumber <= 0) ? 1 : TurnNumber));
				if (IsP2FallbackEndTurnQueuedForRound(p2.NetId, num) || !P2FallbackActionExecutedThisTurn)
				{
					return false;
				}
				MarkP2FallbackEndTurnQueuedForRound(p2.NetId, num);
				bool flag = EnqueueP2EndTurnInternal(p2, "EnqueueP2EndTurnAfterFallback");
				if (flag)
				{
					GD.Print(string.Format("[AiTeammate][Coord] fallback-greedy-end-turn-enqueued turn={0} owner=P{1}", num, p2.NetId));
				}
				return flag;
			}
			catch (Exception ex)
			{
				GD.PrintErr("[AiTeammate][Coord] fallback-greedy-end-turn enqueue failed: " + ex.Message);
				return false;
			}
		}

		public static bool EnqueueP2EndTurn(Player p2)
		{
			return EnqueueP2EndTurnInternal(p2, "EnqueueP2EndTurn");
		}

		public static bool HasPlayableAttackOrSkill(Player p2, out bool hasAttack)
		{
			hasAttack = false;
			try
			{
				if (p2 == null || p2.PlayerCombatState == null)
				{
					return false;
				}
				CardPile pile = PileType.Hand.GetPile(p2);
				if (pile == null || pile.Cards == null)
				{
					return false;
				}
				foreach (CardModel card in pile.Cards)
				{
					if (card != null && CheckIsPlayable(card) && IsAffordable(card, p2))
					{
						if (IsAttack(card))
						{
							hasAttack = true;
							return true;
						}
						object memberValue = GetMemberValue(card, "Type");
						string text = ((memberValue == null) ? "" : memberValue.ToString());
						string text2 = card.GetType().Name + " " + Convert.ToString(card.Id);
						if (text.IndexOf("Skill", StringComparison.OrdinalIgnoreCase) >= 0 || (text2.IndexOf("Status", StringComparison.OrdinalIgnoreCase) < 0 && text2.IndexOf("Curse", StringComparison.OrdinalIgnoreCase) < 0 && !IsDefense(card)))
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

		public static void BeginStartDeploymentCleanupWindow(string source)
		{
			IsStartingDeployment = true;
			StartDeploymentEnteredAt = DateTime.UtcNow;
			HasEnteredDeployCurrentTurnThisSession = false;
			GD.Print("[AiTeammate][Coord] start-deployment-window-open source=" + (source ?? "unknown"));
		}

		public static void EndStartDeploymentCleanupWindow(string source)
		{
			if (IsStartingDeployment)
			{
				IsStartingDeployment = false;
				GD.Print("[AiTeammate][Coord] start-deployment-window-close source=" + (source ?? "unknown"));
			}
		}

		public static bool IsStartDeploymentCleanupWindowActive()
		{
			if (!IsStartingDeployment)
			{
				return false;
			}
			if (StartDeploymentEnteredAt != DateTime.MinValue && (DateTime.UtcNow - StartDeploymentEnteredAt).TotalSeconds > 5.0)
			{
				IsStartingDeployment = false;
				StartDeploymentEnteredAt = DateTime.MinValue;
				GD.Print("[AiTeammate][Coord] start-deployment-window-expired");
				return false;
			}
			return true;
		}

		private static bool ContainsDormantWord(string s)
		{
			if (string.IsNullOrEmpty(s))
			{
				return false;
			}
			return s.IndexOf("SLEEP", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("ASLEEP", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("DORMANT", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("SNOOZE", StringComparison.OrdinalIgnoreCase) >= 0;
		}

		public static bool IsCreatureTrulyDormant(Creature c)
		{
			if (c == null || !c.IsAlive)
			{
				return false;
			}
			try
			{
				MonsterModel monster = c.Monster;
				if (monster != null)
				{
					MoveState nextMove = monster.NextMove;
					if (nextMove != null)
					{
						if (ContainsDormantWord(nextMove.StateId))
						{
							return true;
						}
						if (nextMove.Intents != null)
						{
							foreach (AbstractIntent intent in nextMove.Intents)
							{
								if (intent == null)
								{
									continue;
								}
								if (ContainsDormantWord(intent.GetType().Name))
								{
									return true;
								}
								try
								{
									if (ContainsDormantWord(intent.IntentType.ToString()))
									{
										return true;
									}
								}
								catch
								{
								}
							}
						}
					}
				}
				if (c.Powers != null)
				{
					foreach (PowerModel power in c.Powers)
					{
						if (power != null && power.Amount > 0)
						{
							string name = power.GetType().Name;
							if (name.IndexOf("Asleep", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Sleep", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Dormant", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Snooze", StringComparison.OrdinalIgnoreCase) >= 0)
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

		public static bool AllLivingEnemiesDormant(CombatState cs)
		{
			try
			{
				if (cs == null || cs.Enemies == null)
				{
					return false;
				}
				int num = 0;
				foreach (Creature enemy in cs.Enemies)
				{
					if (enemy != null && enemy.IsAlive)
					{
						num++;
						if (!IsCreatureTrulyDormant(enemy))
						{
							return false;
						}
					}
				}
				return num > 0;
			}
			catch
			{
				return false;
			}
		}

		public static bool IsPureBlockCard(CardModel card)
		{
			try
			{
				if (card == null || card.Type != CardType.Skill)
				{
					return false;
				}
				return IsDefense(card);
			}
			catch
			{
				return false;
			}
		}

		public static bool P2HasMeaningfulPlayable(Player p2, out bool hasAttack)
		{
			hasAttack = false;
			try
			{
				if (p2 == null || p2.PlayerCombatState == null)
				{
					return false;
				}
				CardPile pile = PileType.Hand.GetPile(p2);
				if (pile == null || pile.Cards == null)
				{
					return false;
				}
				foreach (CardModel card in pile.Cards)
				{
					if (card != null && CanCardBePlayedByPlayer(card, p2))
					{
						if (card.Type == CardType.Attack)
						{
							hasAttack = true;
							return true;
						}
						if (card.Type == CardType.Power)
						{
							return true;
						}
						if (card.Type == CardType.Skill && !IsPureBlockCard(card))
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

		public static bool HasSolverSatisfiedTurnPlan(Player p2, CombatState cs)
		{
			try
			{
				if (P2PlanLengthThisTurn <= 0)
				{
					return false;
				}
				if (cs == null)
				{
					CombatManager instance = CombatManager.Instance;
					cs = ((instance != null) ? instance.DebugOnlyGetState() : null);
				}
				int p2PlannedCardActionsThisTurn = P2PlannedCardActionsThisTurn;
				int num = Math.Max(P2EnqueuedCardActionsThisTurn, P2PlayedCardsThisTurn);
				int num2 = Math.Max(0, p2PlannedCardActionsThisTurn - num);
				bool hasAttack = false;
				bool flag = P2HasMeaningfulPlayable(p2, out hasAttack);
				int num3 = ((p2 != null && p2.PlayerCombatState != null) ? p2.PlayerCombatState.Energy : 0);
				if (p2PlannedCardActionsThisTurn > 0)
				{
					if (num < p2PlannedCardActionsThisTurn || num2 > 0)
					{
						return false;
					}
					if (p2PlannedCardActionsThisTurn >= 2)
					{
						return true;
					}
					if (num3 <= 0)
					{
						return true;
					}
					if (!flag)
					{
						return true;
					}
					if (PlanEmptyRecoveryAttemptedThisTurn)
					{
						return true;
					}
					P2SuspectTruncatedAfterOneCardThisTurn = true;
					GD.Print(string.Format("[AiTeammate][Coord] solver-plan-suspect-truncated reason=planned-one-with-playables plan-len={0} planned={1} played={2} energy={3} hand={4} attack={5} turn={6}", P2PlanLengthThisTurn, p2PlannedCardActionsThisTurn, num, num3, GetPlayerHandCardCount(p2), hasAttack, TurnNumber));
					return false;
				}
				if (P2PlayedCardsThisTurn > 0)
				{
					return false;
				}
				if (AllLivingEnemiesDormant(cs))
				{
					GD.Print(string.Format("[AiTeammate][Coord] solver-plan-satisfied reason=enemy-dormant plan-len={0} turn={1}", P2PlanLengthThisTurn, TurnNumber));
					return true;
				}
				if (!string.IsNullOrEmpty(TurnStartIntentsSummary) && TurnStartIntentsSummary.StartsWith("intents=[attack×0,", StringComparison.Ordinal))
				{
					if (!flag)
					{
						return true;
					}
					GD.Print(string.Format("[AiTeammate][Coord] solver-plan-not-satisfied reason=non-attack-turn-with-playables plan-len={0} energy={1} hand={2} attack={3} turn={4}", P2PlanLengthThisTurn, num3, GetPlayerHandCardCount(p2), hasAttack, TurnNumber));
				}
				return false;
			}
			catch
			{
				return false;
			}
		}

		public static bool HasP2DeploymentBacklog(Player p2)
		{
			try
			{
				if (P2PlannedCardActionsThisTurn > 0)
				{
					return true;
				}
				if (P2EnqueuedCardActionsThisTurn > 0)
				{
					return true;
				}
				if (IsPlayer2ActionInFlight())
				{
					return true;
				}
				if (p2 != null && GetP2QueuePlayCardCount(p2.NetId) > 0)
				{
					return true;
				}
			}
			catch
			{
			}
			return false;
		}

		public static string DetectSolverEarlyEnd(Player p2, out bool hasPlayable, out bool hasAttack)
		{
			hasPlayable = HasPlayableAttackOrSkill(p2, out hasAttack);
			if (!hasPlayable)
			{
				return null;
			}
			if (HasSolverSatisfiedTurnPlan(p2, null))
			{
				GD.Print(string.Format("[AiTeammate][Coord] solver-early-end-suppressed reason=plan-satisfied plan-len={0} planned={1} played={2} enqueued={3}", P2PlanLengthThisTurn, P2PlannedCardActionsThisTurn, P2PlayedCardsThisTurn, P2EnqueuedCardActionsThisTurn));
				return null;
			}
			if (P2PlayedCardsThisTurn > 0)
			{
				return null;
			}
			if (HasP2DeploymentBacklog(p2))
			{
				GD.Print(string.Format("[AiTeammate][Coord] solver-early-end-suppressed reason=deployment-backlog plan-len={0} plan-card={1} enqueued={2} played={3}", P2PlanLengthThisTurn, P2PlannedCardActionsThisTurn, P2EnqueuedCardActionsThisTurn, P2PlayedCardsThisTurn));
				return null;
			}
			if (P2PlanLengthThisTurn <= 0)
			{
				return (P2SearchStatusThisTurn == "timeout") ? "search-timeout" : "plan-empty";
			}
			if (hasAttack && P2PlanHasCardActionThisTurn && !P2PlanHasAttackThisTurn)
			{
				return "objective";
			}
			return null;
		}

		private static bool IsDefense(CardModel c)
		{
			try
			{
				string text = c.GetType().Name + " " + c.Id;
				return text.IndexOf("Block", StringComparison.OrdinalIgnoreCase) >= 0 || text.IndexOf("Defend", StringComparison.OrdinalIgnoreCase) >= 0;
			}
			catch
			{
				return false;
			}
		}

		private static List<ulong> CollectManagedBotNetIdsForInFlight(ulong fallbackPlayer2NetId)
		{
			List<ulong> ids = new List<ulong>(4);
			if (HybridRoomRoster.HasHybridRealMultiplayerBots())
			{
				List<ulong> registered = HybridRoomRoster.GetRegisteredBotNetIds();
				if (registered != null)
				{
					for (int i = 0; i < registered.Count; i++)
					{
						if (registered[i] != 0UL && !ids.Contains(registered[i]))
						{
							ids.Add(registered[i]);
						}
					}
				}
			}
			else if (LocalDuoHost.IsLocalDuoHostActive)
			{
				int squadSize = LocalSquadManager5_209.ResolveActivePartySize();
				ulong[] localIds = LocalSquadManager5_209.GetBotNetIds(squadSize);
				if (localIds != null)
				{
					for (int i = 0; i < localIds.Length; i++)
					{
						if (localIds[i] != 0UL && !ids.Contains(localIds[i]))
						{
							ids.Add(localIds[i]);
						}
					}
				}
			}
			if (ids.Count == 0 && fallbackPlayer2NetId != 0UL)
			{
				ids.Add(fallbackPlayer2NetId);
			}
			return ids;
		}

		public static bool IsPlayer2ActionInFlight(bool checkScopeDepth, GameAction currentAction)
		{
			try
			{
				ulong player2NetId = GetPlayer2NetId();
				if (currentAction is EndPlayerTurnAction)
				{
					ulong targetBotId = (currentAction.OwnerId != 0UL && LocalSquadManager5_209.IsAiBotNetId(currentAction.OwnerId))
						? currentAction.OwnerId
						: player2NetId;
					if (targetBotId == 0UL)
					{
						return false;
					}
					ActionQueueSet actionQueueSet = ((RunManager.Instance != null) ? RunManager.Instance.ActionQueueSet : null);
					if (actionQueueSet != null && actionQueueSet.ActionQueueIsPaused(targetBotId))
					{
						return true;
					}
					int p2QueuePlayCardCount = GetP2QueuePlayCardCount(targetBotId);
					return p2QueuePlayCardCount > 0;
				}
				if (checkScopeDepth)
				{
					int num = P2ActionSenderScopeDepth;
					if (currentAction != null && AttributionPatches.HasP2SenderScope(currentAction))
					{
						num--;
					}
					if (num > 0)
					{
						return true;
					}
				}
				List<ulong> botNetIds = CollectManagedBotNetIdsForInFlight(player2NetId);
				if (botNetIds.Count == 0)
				{
					return false;
				}
				ActionQueueSet actionQueueSet2 = ((RunManager.Instance != null) ? RunManager.Instance.ActionQueueSet : null);
				for (int i = 0; i < botNetIds.Count; i++)
				{
					ulong botId = botNetIds[i];
					if (CurrentExecutingActionOwnerNetId == botId && (currentAction == null || CurrentExecutingActionInstance == null || !object.ReferenceEquals(CurrentExecutingActionInstance, currentAction)))
					{
						return true;
					}
					if (actionQueueSet2 != null && actionQueueSet2.ActionQueueIsPaused(botId))
					{
						return true;
					}
					int actionQueueCount = GetActionQueueCount(botId);
					if (actionQueueCount > 0)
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

		public static bool IsPlayer2ActionInFlight(bool checkScopeDepth)
		{
			return IsPlayer2ActionInFlight(checkScopeDepth, null);
		}

		public static bool IsPlayer2ActionInFlight()
		{
			return IsPlayer2ActionInFlight(true, null);
		}

		private static ulong _lastProcessTickFrame = ulong.MaxValue;
		private static DateTime _lastFrontPollUtc = DateTime.MinValue;

		public static bool ShouldSkipDuplicateProcessTickFrame(ulong currentFrame)
		{
			if (currentFrame != 0UL && currentFrame == _lastProcessTickFrame)
			{
				return true;
			}
			_lastProcessTickFrame = currentFrame;
			return false;
		}

		public static void ResetProcessTickFrameDedupForTests()
		{
			_lastProcessTickFrame = ulong.MaxValue;
			_lastFrontPollUtc = DateTime.MinValue;
		}

		public static void OnProcessTick()
		{
			try
			{
				ulong curFrame = 0UL;
				try
				{
					if (BattleTraceRecorder.IsGodotInitialized())
					{
						curFrame = Engine.GetProcessFrames();
					}
				}
				catch
				{
				}
				if (ShouldSkipDuplicateProcessTickFrame(curFrame))
				{
					return;
				}
				try
				{
					CheckCombatEndTeardownOnly();
				}
				catch
				{
				}
				if (P1RestorePendingForPhaseAdvance && IsInCombat() && !IsPlayPhase())
				{
					P1RestorePendingForPhaseAdvance = false;
					ExecuteFixedP1UiRestore(GetCurrentCombatPhaseString(), "phase-advance");
				}
				DateTime utcNow = DateTime.UtcNow;
				if ((utcNow - _lastFrontPollUtc).TotalMilliseconds < 150.0)
				{
					return;
				}
				_lastFrontPollUtc = utcNow;
				try
				{
					FlowCoordinator.CheckPostCombatStallRecovery(utcNow);
				}
				catch
				{
				}
				if (!IsInCombat())
				{
					if (IsFullRunP1ControlLockActive())
					{
						ulong player2NetId = GetPlayer2NetId();
						if (player2NetId != 0 && LocalContext.NetId.HasValue && LocalContext.NetId.Value == player2NetId)
						{
							TurnFlowPatches.RestorePlayer1ControlIfActive("out-of-combat-tick-guard");
						}
					}
					return;
				}
				CombatState state = null;
				try
				{
					if (CombatManager.Instance != null)
					{
						state = CombatManager.Instance.DebugOnlyGetState();
					}
				}
				catch
				{
				}
				if (GuardWatchdogForReviewPause(state, utcNow))
				{
					return;
				}
				if (IsEnteringRoom && (utcNow - RoomEnteringStartedTime).TotalSeconds > 5.0)
				{
					OnRoomSettled("timeout-failopen");
				}
				if ((utcNow - LastProcessCheckTime).TotalMilliseconds < 450.0)
				{
					return;
				}
				LastProcessCheckTime = utcNow;
				if (P2ActionSenderScopeDepth > 0 && !IsPlayer2ActionInFlight(false))
				{
					GD.Print(string.Format("[AiTeammate][Coord] p2-scope-self-heal source=OnProcessTick leaked_depth={0}", P2ActionSenderScopeDepth));
					AttributionPatches.ClearAllP2SenderScopes();
					P2ActionSenderScopeDepth = 0;
					ulong player1NetId = GetPlayer1NetId();
					if (player1NetId != 0 && !ObserverMode.IsObserverOnlyActive())
					{
						LocalContext.NetId = player1NetId;
					}
					TurnFlowPatches.RestorePlayer1ControlIfActive("p2-scope-self-heal", false);
				}
				try
				{
					CheckSolverStallWatchdog(utcNow);
					CheckMidDeploymentAndSearchWatchdog(utcNow);
					CheckNativeChoiceContinuation("process-tick");
					if (PendingPotionContinuation && !PotionContinuationScheduled && (utcNow - _lastPotionAttemptTime).TotalMilliseconds >= 150.0)
					{
						_lastPotionAttemptTime = utcNow;
						CheckPotionContinuation("process-tick");
					}
					CheckPlanEmptyRecoveryWatchdog(utcNow);
					if (HasRetriedNativeChoiceRecoveryThisTurn && !IsDeploying && !IsSolverSearching() && NativeChoiceFailureTime != DateTime.MinValue && (utcNow - NativeChoiceFailureTime).TotalSeconds >= 2.5 && P2ActionSenderScopeDepth == 0)
					{
						Player player = FlowCoordinator.GetPlayer2();
						CombatManager instance = CombatManager.Instance;
						if (player != null && instance != null && !instance.IsPlayerReadyToEndTurn(player))
						{
							GD.Print("[AiTeammate][Coord] solver-native-choice-recovery: 2.5s recalc timeout, running greedy fallback turn=" + TurnNumber);
							NativeChoiceFailureTime = DateTime.MinValue;
							TryFallbackGreedy(player);
							EnqueueP2EndTurn(player);
						}
					}
				}
				catch (Exception ex)
				{
					GD.PrintErr("[AiTeammate][Coord] CheckSolverStallWatchdog error: " + ex);
				}
				if (IsDeploying && HasExecutedActionInDeployment && P2ActionSenderScopeDepth == 0 && LastActionExecutedTime != DateTime.MinValue && (utcNow - LastActionExecutedTime).TotalSeconds > 1.8 && !IsPlayer2ActionInFlight())
				{
					P2GreedyTriggerHint = "draw-stall-fast-finish";
					NoteSolverEvent("deployment-draw-stall-fast-finish");
					GD.Print(string.Format("[AiTeammate][Coord] deployment-draw-stall-fast-finish: elapsed={0:F2}s after action execution, finishing deployment and running greedy continuation trigger=draw-stall-fast-finish", (utcNow - LastActionExecutedTime).TotalSeconds));
					IsDeploying = false;
					HoldActive = false;
					HasCompletedDeploymentThisTurn = true;
					DeployStartTime = DateTime.MinValue;
					CleanHangingDeployment();
					CombatManager instance2 = CombatManager.Instance;
					CombatState combatState = ((instance2 != null) ? instance2.DebugOnlyGetState() : null);
					Player player2 = ((combatState != null && combatState.Players != null && combatState.Players.Count > 1) ? combatState.Players[combatState.Players.Count - 1] : FlowCoordinator.GetPlayer2());
					if (FixedP1CombatControl)
					{
						TurnFlowPatches.RefreshPlayer1CombatUiMinimal();
					}
					TurnFlowPatches.RestorePlayer1ControlIfActive("deployment-draw-stall-finish");
					if (player2 != null && instance2 != null && !instance2.IsPlayerReadyToEndTurn(player2))
					{
						bool hasAttack;
						if (P2HasUsableCard(player2, out hasAttack))
						{
							TryFallbackGreedy(player2);
						}
						if (!instance2.IsPlayerReadyToEndTurn(player2))
						{
							EnqueueP2EndTurn(player2);
						}
					}
				}
				CheckFullAutoGuard();
				CheckAutonomousTurnEvaluation(utcNow);
				CheckControlDivergenceGuard(utcNow);
				if (IsDeploying && DeployStartTime != DateTime.MinValue && (utcNow - DeployStartTime).TotalSeconds >= 1.0 && !HasExecutedActionInDeployment && !HasRetriedEmptyPlanThisTurn)
				{
					CombatManager instance2 = CombatManager.Instance;
					CombatState combatState = ((instance2 != null) ? instance2.DebugOnlyGetState() : null);
					if (combatState != null && combatState.Players != null && combatState.Players.Count >= 2)
					{
						Player player2 = combatState.Players[combatState.Players.Count - 1];
						int playerHandCardCount = GetPlayerHandCardCount(player2);
						if (playerHandCardCount > 0)
						{
							HasRetriedEmptyPlanThisTurn = true;
							GD.PrintErr("[AiTeammate][Coord] empty-plan-with-cards (1s without DEPLOY_ACTION, physicalHand=" + playerHandCardCount + "), aborting empty deployment and requesting recalculation");
							IsDeploying = false;
							DeployStartTime = DateTime.MinValue;
							CleanHangingDeployment();
							RequestRecalculation(combatState, "empty-plan-retry");
							return;
						}
					}
				}
				if (HoldActive && !HasReleasedHoldThisTurn)
				{
					CheckMidturnReplan(null);
					CheckHoldRelease(utcNow);
				}
				if (IsDeploying && DeployStartTime != DateTime.MinValue && (utcNow - DeployStartTime).TotalSeconds >= 10.0)
				{
					GD.PrintErr("[AiTeammate][Coord] CRITICAL stall: deployment timed out after 10s without CompleteDeployment/CancelDeployment, restoring Player 1 control.");
					IsDeploying = false;
					DeployStartTime = DateTime.MinValue;
					CleanHangingDeployment();
					TurnFlowPatches.RestorePlayer1ControlIfActive("wakuu-stall-watchdog");
					ResetTurnState("StallWatchdog");
					return;
				}
				if (!IsDeploying && HasReleasedThisTurn && !RecalcSucceeded && ReleaseRequestedTime != DateTime.MinValue && !Watchdog3sFired && (utcNow - ReleaseRequestedTime).TotalSeconds >= 3.0)
				{
					Watchdog3sFired = true;
					GD.PrintErr("[AiTeammate][Coord] Fresh recalc watchdog timeout: watchdog-fire (no deployment 3s after release trigger=" + (LastReleaseTrigger ?? "none") + ", falling back to TriggerCachedDeployment)");
					RecalcSucceeded = true;
					TriggerCachedDeployment();
					return;
				}
				CheckHandOwnershipGuard(utcNow);
				if (!IsDeploying && LocalContext.NetId == GetPlayer1NetId())
				{
					ulong p1NetIdForDirty = GetPlayer1NetId();
					if (state != null && state.Players != null)
					{
						for (int pi = 0; pi < state.Players.Count; pi++)
						{
							Player p1Candidate = state.Players[pi];
							if (p1Candidate != null && p1Candidate.NetId == p1NetIdForDirty && p1Candidate.PlayerCombatState != null)
							{
								int p1Energy = p1Candidate.PlayerCombatState.Energy;
								int p1HandCount = (p1Candidate.PlayerCombatState.Hand != null && p1Candidate.PlayerCombatState.Hand.Cards != null) ? p1Candidate.PlayerCombatState.Hand.Cards.Count : -1;
								if (p1Energy != _lastObservedP1Energy || p1HandCount != _lastObservedP1HandCount)
								{
									_lastObservedP1Energy = p1Energy;
									_lastObservedP1HandCount = p1HandCount;
									_handVisualsDirty = true;
								}
								break;
							}
						}
					}
					if (_handVisualsDirty)
					{
						RefreshPlayerHandVisuals(state);
					}
				}
				if (IsWaiting)
				{
					if (WaitStartTime == DateTime.MinValue)
					{
						WaitStartTime = utcNow;
					}
					else if ((utcNow - WaitStartTime).TotalSeconds >= WaitTimeoutSeconds)
					{
						GD.Print("[AiTeammate][Coord] Wait timeout reached (" + WaitTimeoutSeconds.ToString("F1") + "s), releasing wait (trigger=timeout).");
						ReleaseWait("timeout");
						return;
					}
					CheckTriggers("process-tick");
				}
			}
			catch (Exception ex2)
			{
				GD.PrintErr("[AiTeammate][Coord] OnProcessTick exception: " + ex2);
				if (IsWaiting)
				{
					ReleaseWait("timeout");
				}
			}
		}
	}

}
