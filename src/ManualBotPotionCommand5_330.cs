using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace AiTeammate
{
    public enum ManualPotionTargetUiMode
    {
        Disabled = 0,
        PickPlayer = 1,
        PickAllyOnly = 2,
        PickEnemy = 3,
        SelfOnly = 4,
        DirectNoTarget = 5
    }

    public enum ManualPotionUndoPhase
    {
        Idle = 0,
        WaitUndoEndTurn = 1,
        WaitPotionResolved = 2,
        ReEndTurn = 3
    }

    public enum ManualPotionSequenceStepAction
    {
        None = 0,
        EnqueuePotion = 1,
        EnqueueReEndTurn = 2,
        AbortAndClear = 3,
        CompleteAndClear = 4
    }

    public sealed class ManualBotSlotInfo
    {
        public int DisplayNumber;
        public ulong BotNetId;
        public string CharacterName;
        public int PotionCount;
        public bool IsAlive;
        public bool IsEndedTurn;
        public bool CanUnEndTurn;
        public bool Disabled;
        public string ButtonText;
    }

    public sealed class ManualBotPotionSlotInfo
    {
        public int SlotIndex;
        public string PotionName;
        public ManualPotionTargetUiMode TargetUiMode;
        public bool Disabled;
        public string DisabledReason;
        public string ButtonText;
    }

    public sealed class ManualPotionTargetOption
    {
        public string Label;
        public ulong? TargetPlayerNetId;
        public uint? TargetEnemyCombatId;
        public bool IsDirectNoTarget;
    }

    /// <summary>
    /// dev/v1.5.0: Manual UI command backend for instructing host-managed AI teammates
    /// to throw/drink potions in both LocalDuoHost and Hybrid real-multiplayer rooms.
    /// Zero-intrusion in Headless, 1P vanilla, ObserverMode, and remote Client sessions.
    /// Never modifies auto-AI decision weights or releases HumanFirstTurnGate.
    /// </summary>
    public static class ManualBotPotionCommand5_330
    {
        public const long DebounceMinMs = 350L;
        public const long UndoSequenceTimeoutMs = 3000L;

        private sealed class PendingUndoThrowState
        {
            public ManualPotionUndoPhase Phase;
            public ulong BotNetId;
            public int SlotIndex;
            public PotionModel PotionRef;
            public ulong? TargetPlayerNetId;
            public uint? TargetEnemyCombatId;
            public int CombatGen;
            public int RoundNumber;
            public object RoomRef;
            public long PhaseStartedAtUtcMs;
        }

        private static readonly object _execLock = new object();
        private static long _lastExecuteAtUtcMs = 0L;
        private static PendingUndoThrowState _pendingUndoThrow = null;

        // ================================================================
        // Pure offline-testable classifiers (zero live Godot dependencies)
        // ================================================================

        public static ManualPotionTargetUiMode ClassifyManualPotionUiModePure(
            int targetType,
            int usage,
            bool inCombat,
            bool passesCustomCheck,
            bool isQueued,
            bool hasBeenRemoved,
            bool canUsePotions,
            bool potionUseLocked,
            out string disabledReason)
        {
            disabledReason = "";
            if (usage == (int)PotionUsage.Automatic)
            {
                disabledReason = "自动触发";
                return ManualPotionTargetUiMode.Disabled;
            }
            if (isQueued)
            {
                disabledReason = "队列中";
                return ManualPotionTargetUiMode.Disabled;
            }
            if (hasBeenRemoved)
            {
                disabledReason = "已失效";
                return ManualPotionTargetUiMode.Disabled;
            }
            if (!canUsePotions || potionUseLocked)
            {
                disabledReason = "当前禁用";
                return ManualPotionTargetUiMode.Disabled;
            }
            if (usage == (int)PotionUsage.CombatOnly && !inCombat)
            {
                disabledReason = "仅限战斗";
                return ManualPotionTargetUiMode.Disabled;
            }
            if (usage == (int)PotionUsage.None)
            {
                disabledReason = "当前不可用";
                return ManualPotionTargetUiMode.Disabled;
            }
            if (!passesCustomCheck)
            {
                disabledReason = "当前不可用";
                return ManualPotionTargetUiMode.Disabled;
            }

            switch (targetType)
            {
                case (int)TargetType.AnyPlayer:
                    return ManualPotionTargetUiMode.PickPlayer;
                case (int)TargetType.AnyAlly:
                    return ManualPotionTargetUiMode.PickAllyOnly;
                case (int)TargetType.AnyEnemy:
                    if (!inCombat)
                    {
                        disabledReason = "仅限战斗";
                        return ManualPotionTargetUiMode.Disabled;
                    }
                    return ManualPotionTargetUiMode.PickEnemy;
                case (int)TargetType.Self:
                    return ManualPotionTargetUiMode.SelfOnly;
                case (int)TargetType.AllEnemies:
                    if (!inCombat)
                    {
                        disabledReason = "仅限战斗";
                        return ManualPotionTargetUiMode.Disabled;
                    }
                    return ManualPotionTargetUiMode.DirectNoTarget;
                case (int)TargetType.TargetedNoCreature:
                    return ManualPotionTargetUiMode.DirectNoTarget;
                case (int)TargetType.RandomEnemy:
                    if (!inCombat)
                    {
                        disabledReason = "仅限战斗";
                        return ManualPotionTargetUiMode.Disabled;
                    }
                    return ManualPotionTargetUiMode.DirectNoTarget;
                case (int)TargetType.AllAllies:
                    return ManualPotionTargetUiMode.DirectNoTarget;
                default:
                    disabledReason = "不支持目标";
                    return ManualPotionTargetUiMode.Disabled;
            }
        }

        /// <summary>
        /// Aligns strictly with sts2.dll PotionModel.IsValidTarget and UsePotionAction constructor:
        /// - AllEnemies(3) / TargetedNoCreature(8) MUST pass target==null (non-null rejected);
        /// - In combat, any non-null target MUST have CombatId assigned;
        /// - Out of combat, non-null targets are only allowed for AnyPlayer/AnyAlly/Self on living players.
        /// </summary>
        public static bool IsManualPotionTargetValidPure(
            int targetType,
            bool targetIsNull,
            bool targetIsAlive,
            bool targetIsPlayer,
            bool targetIsSameSide,
            bool targetIsSelf,
            bool inCombat,
            bool targetHasCombatId)
        {
            if (targetIsNull)
            {
                if (targetType == (int)TargetType.TargetedNoCreature)
                {
                    return true;
                }
                if (targetType == (int)TargetType.AllEnemies || targetType == (int)TargetType.RandomEnemy)
                {
                    return inCombat;
                }
                if (targetType == (int)TargetType.AllAllies)
                {
                    return true;
                }
                return false;
            }

            if (!targetIsAlive)
            {
                return false;
            }

            if (inCombat && !targetHasCombatId)
            {
                return false;
            }

            if (!inCombat && !targetIsPlayer)
            {
                return false;
            }

            switch (targetType)
            {
                case (int)TargetType.AnyEnemy:
                    return inCombat && !targetIsSameSide;
                case (int)TargetType.AnyPlayer:
                    return targetIsPlayer;
                case (int)TargetType.AnyAlly:
                    return targetIsSameSide && !targetIsSelf;
                case (int)TargetType.Self:
                    return targetIsSelf;
                case (int)TargetType.AllEnemies:
                case (int)TargetType.TargetedNoCreature:
                case (int)TargetType.RandomEnemy:
                case (int)TargetType.AllAllies:
                default:
                    return false;
            }
        }

        public static bool CanShowManualPotionUiPure(
            bool isHeadless,
            bool isObserverOnly,
            bool isVanillaSingleplayer,
            bool hasAnyManagedAiBot,
            bool runInProgress,
            bool runGameOver,
            int playerCount)
        {
            if (isHeadless || isObserverOnly || isVanillaSingleplayer) return false;
            if (!hasAnyManagedAiBot) return false;
            if (!runInProgress || runGameOver) return false;
            return playerCount >= 2;
        }

        public static bool ComputeWasEnqueuedInCombatPure(bool combatInProgress)
        {
            return combatInProgress;
        }

        public static bool IsDebounceBlockedPure(long lastExecuteAtMs, long nowMs, long minIntervalMs)
        {
            if (lastExecuteAtMs <= 0L || minIntervalMs <= 0L) return false;
            long delta = nowMs - lastExecuteAtMs;
            return delta >= 0L && delta < minIntervalMs;
        }

        public static bool IsBlockingOutOfCombatOverlayNamePure(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return false;
            if (typeName.IndexOf("CardRewardSelection", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (typeName.IndexOf("CardGrid", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (typeName.IndexOf("ChooseACard", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (typeName.IndexOf("ChooseARelic", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (typeName.IndexOf("DeckUpgradeSelect", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (typeName.IndexOf("RewardsScreen", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (typeName.IndexOf("SelectionScreen", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (typeName.IndexOf("GameOver", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (typeName.IndexOf("Transition", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        /// <summary>
        /// Pure predicate determining whether an already-ended bot in combat can trigger
        /// the 3-step auto undo-end-turn -> throw-potion -> re-end-turn sequence.
        /// </summary>
        public static bool CanUndoAndThrowPotionPure(
            bool inCombat,
            bool isPlayPhase,
            bool isOverOrEnding,
            bool endingTurnPhaseOne,
            bool endingTurnPhaseTwo,
            bool isEnemyTurnStarted,
            bool isPlayerSide,
            bool isTerminalCombatFinalized,
            bool queueIsEmpty,
            bool isPlayerReadyToEndTurn,
            bool canUnEndTurn)
        {
            if (!inCombat) return false;
            if (!isPlayPhase) return false;
            if (isOverOrEnding || isTerminalCombatFinalized) return false;
            if (endingTurnPhaseOne || endingTurnPhaseTwo || isEnemyTurnStarted) return false;
            if (!isPlayerSide) return false;
            if (!queueIsEmpty) return false;
            if (!isPlayerReadyToEndTurn) return false;
            return canUnEndTurn;
        }

        /// <summary>
        /// Pure Level-1 bot slot status formatter aligning UI button state with CanUnEndTurn.
        /// </summary>
        public static void FormatBotSlotStatusPure(
            bool inCombat,
            bool isAlive,
            int potionCount,
            bool isEndedTurn,
            bool canUnEndTurn,
            bool isBusyWithManualPotion,
            out bool disabled,
            out string suffix)
        {
            if (!isAlive)
            {
                disabled = true;
                suffix = "(已阵亡)";
                return;
            }
            if (isBusyWithManualPotion)
            {
                disabled = true;
                suffix = "(投药中...)";
                return;
            }
            if (potionCount <= 0)
            {
                disabled = true;
                suffix = "(无药)";
                return;
            }
            if (inCombat && isEndedTurn)
            {
                if (canUnEndTurn)
                {
                    disabled = false;
                    suffix = string.Format("({0}药·已结束)", potionCount);
                }
                else
                {
                    disabled = true;
                    suffix = "(无法撤回)";
                }
                return;
            }
            disabled = false;
            suffix = string.Format("({0}药)", potionCount);
        }

        /// <summary>
        /// Pure 3-step state machine transition evaluator (WaitUndoEndTurn -> WaitPotionResolved -> ReEndTurn).
        /// </summary>
        public static ManualPotionSequenceStepAction EvaluateUndoThrowSequenceStepPure(
            ManualPotionUndoPhase phase,
            bool elapsedTimedOut,
            bool contextMismatch,
            bool queueIsEmpty,
            bool potionConsumed,
            bool isOverOrEnding,
            bool isTerminalCombatFinalized,
            bool hasLivingEnemies,
            bool isPlayPhase,
            bool isPlayerSide,
            bool endingTurnPhaseOneOrTwo,
            bool isEnemyTurnStarted,
            bool botIsAlive,
            bool botIsReadyToEndTurn,
            out ManualPotionUndoPhase nextPhase,
            out string reason)
        {
            nextPhase = phase;
            reason = "";

            if (phase == ManualPotionUndoPhase.Idle)
            {
                nextPhase = ManualPotionUndoPhase.Idle;
                reason = "idle";
                return ManualPotionSequenceStepAction.None;
            }
            if (elapsedTimedOut)
            {
                nextPhase = ManualPotionUndoPhase.Idle;
                reason = "timeout";
                return ManualPotionSequenceStepAction.AbortAndClear;
            }
            if (contextMismatch)
            {
                nextPhase = ManualPotionUndoPhase.Idle;
                reason = "context-changed";
                return ManualPotionSequenceStepAction.AbortAndClear;
            }

            if (phase == ManualPotionUndoPhase.WaitUndoEndTurn)
            {
                if (isOverOrEnding || isTerminalCombatFinalized || !botIsAlive || !isPlayerSide || endingTurnPhaseOneOrTwo || isEnemyTurnStarted)
                {
                    nextPhase = ManualPotionUndoPhase.Idle;
                    reason = "combat-state-invalid-during-undo";
                    return ManualPotionSequenceStepAction.AbortAndClear;
                }
                if (!queueIsEmpty || !isPlayPhase || botIsReadyToEndTurn)
                {
                    nextPhase = ManualPotionUndoPhase.WaitUndoEndTurn;
                    reason = "waiting-undo-complete";
                    return ManualPotionSequenceStepAction.None;
                }
                nextPhase = ManualPotionUndoPhase.WaitPotionResolved;
                reason = "undo-complete-enqueue-potion";
                return ManualPotionSequenceStepAction.EnqueuePotion;
            }

            if (phase == ManualPotionUndoPhase.WaitPotionResolved)
            {
                if (isOverOrEnding || isTerminalCombatFinalized || !hasLivingEnemies)
                {
                    nextPhase = ManualPotionUndoPhase.Idle;
                    reason = "combat-ended-skip-reendturn";
                    return ManualPotionSequenceStepAction.CompleteAndClear;
                }
                if (!potionConsumed || !queueIsEmpty)
                {
                    nextPhase = ManualPotionUndoPhase.WaitPotionResolved;
                    reason = "waiting-potion-resolved";
                    return ManualPotionSequenceStepAction.None;
                }
                if (!botIsAlive || !isPlayPhase || !isPlayerSide || endingTurnPhaseOneOrTwo || isEnemyTurnStarted || botIsReadyToEndTurn)
                {
                    nextPhase = ManualPotionUndoPhase.Idle;
                    reason = "skip-reendturn-state-changed";
                    return ManualPotionSequenceStepAction.CompleteAndClear;
                }
                nextPhase = ManualPotionUndoPhase.ReEndTurn;
                reason = "potion-resolved-enqueue-reendturn";
                return ManualPotionSequenceStepAction.EnqueueReEndTurn;
            }

            if (phase == ManualPotionUndoPhase.ReEndTurn)
            {
                if (botIsReadyToEndTurn || isOverOrEnding || isTerminalCombatFinalized || !hasLivingEnemies || !botIsAlive || !isPlayPhase || !isPlayerSide || endingTurnPhaseOneOrTwo || isEnemyTurnStarted)
                {
                    nextPhase = ManualPotionUndoPhase.Idle;
                    reason = "reendturn-confirmed";
                    return ManualPotionSequenceStepAction.CompleteAndClear;
                }
                nextPhase = ManualPotionUndoPhase.ReEndTurn;
                reason = "waiting-reendturn-confirm";
                return ManualPotionSequenceStepAction.None;
            }

            nextPhase = ManualPotionUndoPhase.Idle;
            reason = "unknown-phase";
            return ManualPotionSequenceStepAction.AbortAndClear;
        }

        // ================================================================
        // Pending 3-step sequence suspension queries & lifecycle
        // ================================================================

        public static bool HasPendingUndoThrowSequence()
        {
            lock (_execLock)
            {
                return _pendingUndoThrow != null && _pendingUndoThrow.Phase != ManualPotionUndoPhase.Idle;
            }
        }

        public static bool IsBotBusyWithManualPotion(ulong botNetId)
        {
            if (botNetId == 0UL) return false;
            lock (_execLock)
            {
                return _pendingUndoThrow != null
                    && _pendingUndoThrow.Phase != ManualPotionUndoPhase.Idle
                    && _pendingUndoThrow.BotNetId == botNetId;
            }
        }

        public static void ClearPendingUndoThrowSequence(string reason)
        {
            ulong clearedBot = 0UL;
            ManualPotionUndoPhase prevPhase = ManualPotionUndoPhase.Idle;
            lock (_execLock)
            {
                if (_pendingUndoThrow != null)
                {
                    clearedBot = _pendingUndoThrow.BotNetId;
                    prevPhase = _pendingUndoThrow.Phase;
                    _pendingUndoThrow = null;
                }
            }
            if (clearedBot != 0UL)
            {
                try
                {
                    LocalDuoHost.ClearHybridUndoEndTurnKeyForBot(clearedBot);
                }
                catch (Exception exClear)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] ClearHybridUndoEndTurnKeyForBot error: " + exClear.Message);
                }
                BattleTraceRecorder.SafePrint(string.Format(
                    "[AiTeammate][ManualPotion] undo-throw-seq cleared bot=P{0} prevPhase={1} reason={2}",
                    clearedBot, prevPhase, reason ?? "unknown"));
            }
        }

        // ================================================================
        // Lightweight visibility & context-change queries (zero potion scan)
        // ================================================================

        public static bool CanShowManualPotionUi()
        {
            try
            {
                if (HeadlessClimbRuntime.IsHeadlessActive) return false;
                if (ObserverMode.IsObserverOnlyActive()) return false;
                if (ObserverMode.IsVanillaSingleplayerSilent()) return false;
                if (!HybridRoomRoster.HasAnyManagedAiBot()) return false;
                RunManager rm = RunManager.Instance;
                if (rm == null || !rm.IsInProgress || rm.IsGameOver) return false;
                RunState rs = rm.DebugOnlyGetState();
                int playerCount = (rs != null && rs.Players != null) ? rs.Players.Count : 0;
                return CanShowManualPotionUiPure(false, false, false, true, true, false, playerCount);
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] CanShowManualPotionUi error: " + ex.Message);
                return false;
            }
        }

        public static void CaptureMenuContextTokens(
            out int combatGen,
            out bool inCombat,
            out int combatRound,
            out object roomRef)
        {
            combatGen = ReloadGenerationWatchdog5_262.CombatGen;
            inCombat = false;
            combatRound = -1;
            roomRef = null;
            try
            {
                CombatManager cm = CombatManager.Instance;
                if (cm != null && cm.IsInProgress)
                {
                    inCombat = true;
                    CombatState cs = cm.DebugOnlyGetState();
                    if (cs != null)
                    {
                        combatRound = cs.RoundNumber;
                    }
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] CaptureMenuContextTokens combat probe error: " + ex.Message);
            }
            try
            {
                RunManager rm = RunManager.Instance;
                RunState rs = (rm != null) ? rm.DebugOnlyGetState() : null;
                if (rs != null)
                {
                    roomRef = rs.CurrentRoom;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] CaptureMenuContextTokens room probe error: " + ex.Message);
            }
        }

        public static bool HasMenuContextChanged(
            int prevCombatGen,
            bool prevInCombat,
            int prevCombatRound,
            object prevRoomRef)
        {
            int curCombatGen;
            bool curInCombat;
            int curCombatRound;
            object curRoomRef;
            CaptureMenuContextTokens(out curCombatGen, out curInCombat, out curCombatRound, out curRoomRef);
            if (curCombatGen != prevCombatGen) return true;
            if (curInCombat != prevInCombat) return true;
            if (curCombatRound != prevCombatRound) return true;
            if (!object.ReferenceEquals(curRoomRef, prevRoomRef)) return true;
            return false;
        }

        // ================================================================
        // On-demand UI snapshot builders (invoked ONLY on button click)
        // ================================================================

        public static List<ManualBotSlotInfo> QueryManagedBotSlots()
        {
            List<ManualBotSlotInfo> result = new List<ManualBotSlotInfo>();
            if (!CanShowManualPotionUi()) return result;
            try
            {
                RunManager rm = RunManager.Instance;
                RunState rs = (rm != null) ? rm.DebugOnlyGetState() : null;
                if (rs == null || rs.Players == null) return result;
                CombatManager cm = CombatManager.Instance;
                bool inCombat = cm != null && cm.IsInProgress;
                int displayNum = 0;
                for (int i = 0; i < rs.Players.Count; i++)
                {
                    Player p = rs.Players[i];
                    if (p == null || !HybridRoomRoster.IsHostManagedBot(p.NetId)) continue;
                    displayNum++;
                    bool isAlive = p.Creature != null && p.Creature.IsAlive && p.Creature.CurrentHp > 0;
                    bool isEndedTurn = false;
                    bool canUnEndTurn = false;
                    if (inCombat && isAlive)
                    {
                        try
                        {
                            isEndedTurn = cm.IsPlayerReadyToEndTurn(p);
                            if (isEndedTurn)
                            {
                                canUnEndTurn = cm.CanUnEndTurn(p);
                            }
                        }
                        catch (Exception exReady)
                        {
                            BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] IsPlayerReadyToEndTurn/CanUnEndTurn error: " + exReady.Message);
                            canUnEndTurn = false;
                        }
                    }
                    int potCount = CountActivePotions(p);
                    string charName = GetShortCharacterLabel(p);
                    bool isBusy = IsBotBusyWithManualPotion(p.NetId);
                    bool disabled;
                    string suffix;
                    FormatBotSlotStatusPure(inCombat, isAlive, potCount, isEndedTurn, canUnEndTurn, isBusy, out disabled, out suffix);
                    ManualBotSlotInfo info = new ManualBotSlotInfo();
                    info.DisplayNumber = displayNum;
                    info.BotNetId = p.NetId;
                    info.CharacterName = charName;
                    info.PotionCount = potCount;
                    info.IsAlive = isAlive;
                    info.IsEndedTurn = isEndedTurn;
                    info.CanUnEndTurn = canUnEndTurn;
                    info.Disabled = disabled;
                    info.ButtonText = string.Format("{0}号 · {1} {2}", displayNum, charName, suffix);
                    result.Add(info);
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] QueryManagedBotSlots error: " + ex.Message);
            }
            return result;
        }

        public static List<ManualBotPotionSlotInfo> QueryBotPotions(ulong botNetId)
        {
            List<ManualBotPotionSlotInfo> result = new List<ManualBotPotionSlotInfo>();
            if (!CanShowManualPotionUi() || !HybridRoomRoster.IsHostManagedBot(botNetId)) return result;
            try
            {
                RunManager rm = RunManager.Instance;
                RunState rs = (rm != null) ? rm.DebugOnlyGetState() : null;
                Player bot = FindPlayerByNetId(rs, botNetId);
                if (bot == null || bot.PotionSlots == null) return result;

                CombatManager cm = CombatManager.Instance;
                bool inCombat = cm != null && cm.IsInProgress;
                bool potionUseLocked = rm.IsPotionUseLocked;
                bool canUsePotions = bot.CanUseOrRemovePotions;

                for (int slotIdx = 0; slotIdx < bot.PotionSlots.Count; slotIdx++)
                {
                    PotionModel pot = bot.PotionSlots[slotIdx];
                    if (pot == null) continue;
                    string potName = GetFriendlyPotionName(pot);
                    bool passesCustom = false;
                    try
                    {
                        passesCustom = pot.PassesCustomUsabilityCheck;
                    }
                    catch (Exception exCustom)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] PassesCustomUsabilityCheck error: " + exCustom.Message);
                        passesCustom = false;
                    }
                    string disabledReason;
                    ManualPotionTargetUiMode mode = ClassifyManualPotionUiModePure(
                        (int)pot.TargetType,
                        (int)pot.Usage,
                        inCombat,
                        passesCustom,
                        pot.IsQueued,
                        pot.HasBeenRemovedFromState,
                        canUsePotions,
                        potionUseLocked,
                        out disabledReason);

                    ManualBotPotionSlotInfo info = new ManualBotPotionSlotInfo();
                    info.SlotIndex = slotIdx;
                    info.PotionName = potName;
                    info.TargetUiMode = mode;
                    info.Disabled = (mode == ManualPotionTargetUiMode.Disabled);
                    info.DisabledReason = disabledReason;
                    info.ButtonText = info.Disabled
                        ? string.Format("{0} ({1})", potName, string.IsNullOrEmpty(disabledReason) ? "不可用" : disabledReason)
                        : potName;
                    result.Add(info);
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] QueryBotPotions error: " + ex.Message);
            }
            return result;
        }

        public static List<ManualPotionTargetOption> QueryPotionTargets(
            ulong botNetId,
            int slotIndex,
            out string failReason)
        {
            List<ManualPotionTargetOption> result = new List<ManualPotionTargetOption>();
            failReason = null;
            if (!CanShowManualPotionUi() || !HybridRoomRoster.IsHostManagedBot(botNetId))
            {
                failReason = "当前不可用";
                return result;
            }
            try
            {
                RunManager rm = RunManager.Instance;
                RunState rs = (rm != null) ? rm.DebugOnlyGetState() : null;
                Player bot = FindPlayerByNetId(rs, botNetId);
                if (bot == null || bot.Creature == null || !bot.Creature.IsAlive || bot.Creature.CurrentHp <= 0)
                {
                    failReason = "该AI已阵亡";
                    return result;
                }
                if (bot.PotionSlots == null || slotIndex < 0 || slotIndex >= bot.PotionSlots.Count)
                {
                    failReason = "药水槽位无效";
                    return result;
                }
                PotionModel pot = bot.PotionSlots[slotIndex];
                if (pot == null || !object.ReferenceEquals(pot.Owner, bot))
                {
                    failReason = "药水已不存在";
                    return result;
                }

                CombatManager cm = CombatManager.Instance;
                bool inCombat = cm != null && cm.IsInProgress;
                CombatState cs = inCombat ? cm.DebugOnlyGetState() : null;
                bool passesCustom = false;
                try
                {
                    passesCustom = pot.PassesCustomUsabilityCheck;
                }
                catch (Exception exCustom)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] QueryPotionTargets custom check error: " + exCustom.Message);
                    passesCustom = false;
                }
                string disabledReason;
                ManualPotionTargetUiMode mode = ClassifyManualPotionUiModePure(
                    (int)pot.TargetType,
                    (int)pot.Usage,
                    inCombat,
                    passesCustom,
                    pot.IsQueued,
                    pot.HasBeenRemovedFromState,
                    bot.CanUseOrRemovePotions,
                    rm.IsPotionUseLocked,
                    out disabledReason);
                if (mode == ManualPotionTargetUiMode.Disabled)
                {
                    failReason = string.IsNullOrEmpty(disabledReason) ? "当前不可用" : disabledReason;
                    return result;
                }

                if (mode == ManualPotionTargetUiMode.SelfOnly)
                {
                    ManualPotionTargetOption selfOpt = new ManualPotionTargetOption();
                    selfOpt.Label = "对自己使用";
                    selfOpt.TargetPlayerNetId = bot.NetId;
                    selfOpt.TargetEnemyCombatId = null;
                    selfOpt.IsDirectNoTarget = false;
                    result.Add(selfOpt);
                    return result;
                }

                if (mode == ManualPotionTargetUiMode.DirectNoTarget)
                {
                    ManualPotionTargetOption directOpt = new ManualPotionTargetOption();
                    directOpt.Label = "立即使用";
                    directOpt.TargetPlayerNetId = null;
                    directOpt.TargetEnemyCombatId = null;
                    directOpt.IsDirectNoTarget = true;
                    result.Add(directOpt);
                    return result;
                }

                if (mode == ManualPotionTargetUiMode.PickPlayer || mode == ManualPotionTargetUiMode.PickAllyOnly)
                {
                    bool excludeSelf = (mode == ManualPotionTargetUiMode.PickAllyOnly);
                    ulong hostNetId = ResolveHostNetId(rs);
                    List<Player> orderedPlayers = BuildOrderedPlayersHostFirst(rs, hostNetId);
                    for (int i = 0; i < orderedPlayers.Count; i++)
                    {
                        Player targetPlayer = orderedPlayers[i];
                        if (targetPlayer == null || targetPlayer.Creature == null) continue;
                        if (excludeSelf && targetPlayer.NetId == bot.NetId) continue;
                        Creature tc = targetPlayer.Creature;
                        bool hasCombatId = tc.CombatId.HasValue;
                        bool sameSide = (tc.Side == bot.Creature.Side);
                        bool isSelf = object.ReferenceEquals(tc, bot.Creature);
                        if (!IsManualPotionTargetValidPure(
                            (int)pot.TargetType,
                            false,
                            tc.IsAlive && tc.CurrentHp > 0,
                            tc.IsPlayer,
                            sameSide,
                            isSelf,
                            inCombat,
                            hasCombatId))
                        {
                            continue;
                        }
                        int pNum = i + 1;
                        string roleTag;
                        if (targetPlayer.NetId == hostNetId)
                        {
                            roleTag = "房主(P1)";
                        }
                        else if (targetPlayer.NetId == bot.NetId)
                        {
                            roleTag = string.Format("自己(P{0})", pNum);
                        }
                        else
                        {
                            roleTag = string.Format("队友(P{0})", pNum);
                        }
                        string hpPart = string.Format("{0}/{1}", tc.CurrentHp, tc.MaxHp);
                        string label = (inCombat && tc.Block > 0)
                            ? string.Format("{0} {1} +{2}甲", roleTag, hpPart, tc.Block)
                            : string.Format("{0} {1}", roleTag, hpPart);

                        ManualPotionTargetOption opt = new ManualPotionTargetOption();
                        opt.Label = label;
                        opt.TargetPlayerNetId = targetPlayer.NetId;
                        opt.TargetEnemyCombatId = null;
                        opt.IsDirectNoTarget = false;
                        result.Add(opt);
                    }
                    if (result.Count == 0)
                    {
                        failReason = excludeSelf ? "无可用队友" : "无可用目标";
                    }
                    return result;
                }

                if (mode == ManualPotionTargetUiMode.PickEnemy)
                {
                    if (!inCombat || cs == null || cs.Enemies == null)
                    {
                        failReason = "仅限战斗";
                        return result;
                    }
                    Dictionary<Creature, string> enemyNames = LearnedValueStore.BuildDisambiguatedEnemyNames(cs);
                    for (int i = 0; i < cs.Enemies.Count; i++)
                    {
                        Creature enemy = cs.Enemies[i];
                        if (enemy == null || !enemy.IsAlive || enemy.CurrentHp <= 0 || !enemy.CombatId.HasValue) continue;
                        bool sameSide = (enemy.Side == bot.Creature.Side);
                        if (!IsManualPotionTargetValidPure(
                            (int)pot.TargetType,
                            false,
                            true,
                            enemy.IsPlayer,
                            sameSide,
                            false,
                            true,
                            true))
                        {
                            continue;
                        }
                        string eName;
                        if (!enemyNames.TryGetValue(enemy, out eName) || string.IsNullOrEmpty(eName))
                        {
                            eName = LearnedValueStore.GetLocalizedMonsterTitle(enemy);
                        }
                        string label = (enemy.Block > 0)
                            ? string.Format("{0} {1}/{2} +{3}甲", eName, enemy.CurrentHp, enemy.MaxHp, enemy.Block)
                            : string.Format("{0} {1}/{2}", eName, enemy.CurrentHp, enemy.MaxHp);

                        ManualPotionTargetOption opt = new ManualPotionTargetOption();
                        opt.Label = label;
                        opt.TargetPlayerNetId = null;
                        opt.TargetEnemyCombatId = enemy.CombatId.Value;
                        opt.IsDirectNoTarget = false;
                        result.Add(opt);
                    }
                    if (result.Count == 0)
                    {
                        failReason = "无存活敌人";
                    }
                    return result;
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] QueryPotionTargets error: " + ex.Message);
                failReason = "读取目标失败";
            }
            return result;
        }

        // ================================================================
        // Unified safe execution entry point
        // ================================================================

        public static bool TryExecuteManualBotPotion(
            ulong botNetId,
            int slotIndex,
            ulong? targetPlayerNetId,
            uint? targetEnemyCombatId,
            out string failReason)
        {
            bool startedUndoSequence;
            return TryExecuteManualBotPotion(
                botNetId,
                slotIndex,
                targetPlayerNetId,
                targetEnemyCombatId,
                out failReason,
                out startedUndoSequence);
        }

        public static bool TryExecuteManualBotPotion(
            ulong botNetId,
            int slotIndex,
            ulong? targetPlayerNetId,
            uint? targetEnemyCombatId,
            out string failReason,
            out bool startedUndoSequence)
        {
            failReason = null;
            startedUndoSequence = false;
            try
            {
                // 1. Strict zero-intrusion guards
                if (HeadlessClimbRuntime.IsHeadlessActive
                    || ObserverMode.IsObserverOnlyActive()
                    || ObserverMode.IsVanillaSingleplayerSilent()
                    || !HybridRoomRoster.HasAnyManagedAiBot())
                {
                    failReason = "当前模式不可用";
                    return false;
                }

                // 2. Host-managed bot identity guard (never control Host or remote human)
                if (botNetId == 0UL || !HybridRoomRoster.IsHostManagedBot(botNetId))
                {
                    failReason = "仅可操控AI队友";
                    return false;
                }

                // 3. Global anti-double-click debounce (>= 350ms) + active sequence check + queue/review checks
                long nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                lock (_execLock)
                {
                    if (_pendingUndoThrow != null && _pendingUndoThrow.Phase != ManualPotionUndoPhase.Idle)
                    {
                        failReason = "正在撤回并投药中";
                        return false;
                    }
                    if (IsDebounceBlockedPure(_lastExecuteAtUtcMs, nowMs, DebounceMinMs))
                    {
                        failReason = "操作过快";
                        return false;
                    }
                }

                RunManager rm = RunManager.Instance;
                if (rm == null || !rm.IsInProgress || rm.IsGameOver)
                {
                    failReason = "未在局内";
                    return false;
                }
                ActionQueueSynchronizer aqs = rm.ActionQueueSynchronizer;
                ActionQueueSet aqsSet = rm.ActionQueueSet;
                if (aqs == null || aqsSet == null)
                {
                    failReason = "队列未就绪";
                    return false;
                }
                if (!aqsSet.IsEmpty)
                {
                    failReason = "动作队列忙碌";
                    return false;
                }
                if (FlowCoordinator.IsCombatReviewFrozen)
                {
                    failReason = "审阅暂停中";
                    return false;
                }
                if (rm.IsPotionUseLocked)
                {
                    failReason = "药水使用已锁定";
                    return false;
                }

                RunState rs = rm.DebugOnlyGetState();
                Player bot = FindPlayerByNetId(rs, botNetId);
                if (bot == null || !HybridRoomRoster.IsHostManagedBot(bot.NetId))
                {
                    failReason = "未找到目标AI";
                    return false;
                }
                if (bot.Creature == null || !bot.Creature.IsAlive || bot.Creature.CurrentHp <= 0)
                {
                    failReason = "该AI已阵亡";
                    return false;
                }

                // 4. Real-time combat vs out-of-combat split
                CombatManager cm = CombatManager.Instance;
                bool inCombat = ComputeWasEnqueuedInCombatPure(cm != null && cm.IsInProgress);
                CombatState cs = null;
                bool needsUndoEndTurnSequence = false;
                if (inCombat)
                {
                    if (cm.IsOverOrEnding)
                    {
                        failReason = "战斗正在结束";
                        return false;
                    }
                    cs = cm.DebugOnlyGetState();
                    if (cs == null || cs.CurrentSide != CombatSide.Player)
                    {
                        failReason = "非玩家回合";
                        return false;
                    }
                    if (cm.EndingPlayerTurnPhaseOne || cm.EndingPlayerTurnPhaseTwo || cm.IsEnemyTurnStarted)
                    {
                        failReason = "回合正在结束";
                        return false;
                    }
                    if (aqs.CombatState != ActionSynchronizerCombatState.PlayPhase)
                    {
                        failReason = "非出牌阶段";
                        return false;
                    }
                    if (TurnCoordinator.IsTerminalCombatFinalized)
                    {
                        failReason = "战斗已终结";
                        return false;
                    }
                    bool botReadyToEnd = false;
                    bool botCanUnEnd = false;
                    try
                    {
                        botReadyToEnd = cm.IsPlayerReadyToEndTurn(bot);
                        if (botReadyToEnd)
                        {
                            botCanUnEnd = cm.CanUnEndTurn(bot);
                        }
                    }
                    catch (Exception exReadyCheck)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] IsPlayerReadyToEndTurn/CanUnEndTurn check error: " + exReadyCheck.Message);
                        failReason = "回合状态检查失败";
                        return false;
                    }
                    if (botReadyToEnd)
                    {
                        if (!CanUndoAndThrowPotionPure(
                            true,
                            aqs.CombatState == ActionSynchronizerCombatState.PlayPhase,
                            cm.IsOverOrEnding,
                            cm.EndingPlayerTurnPhaseOne,
                            cm.EndingPlayerTurnPhaseTwo,
                            cm.IsEnemyTurnStarted,
                            cs.CurrentSide == CombatSide.Player,
                            TurnCoordinator.IsTerminalCombatFinalized,
                            aqsSet.IsEmpty,
                            botReadyToEnd,
                            botCanUnEnd))
                        {
                            failReason = "该AI已结束且无法撤回";
                            return false;
                        }
                        needsUndoEndTurnSequence = true;
                    }
                    string gateReason;
                    if (!TurnCoordinator.ShouldAllowCombatActionEnqueueNow(out gateReason))
                    {
                        failReason = "当前不可入队";
                        return false;
                    }
                    // Note: intentionally allowed while HumanFirstTurnGate.IsWaitingForP1 is true,
                    // and intentionally NEVER releases HumanFirstTurnGate.
                }
                else
                {
                    if (aqs.CombatState != ActionSynchronizerCombatState.NotInCombat)
                    {
                        failReason = "战斗状态切换中";
                        return false;
                    }
                    if (rm.IsChangingRooms)
                    {
                        failReason = "正在切换房间";
                        return false;
                    }
                    if (rm.ActionExecutor != null && rm.ActionExecutor.IsRunning)
                    {
                        failReason = "动作执行中";
                        return false;
                    }
                    if (HasBlockingOutOfCombatOverlay())
                    {
                        failReason = "请先完成当前界面";
                        return false;
                    }
                }

                // 5. Potion entity & target hard validation
                if (bot.PotionSlots == null || slotIndex < 0 || slotIndex >= bot.PotionSlots.Count)
                {
                    failReason = "药水槽位无效";
                    return false;
                }
                PotionModel potion = bot.PotionSlots[slotIndex];
                if (potion == null)
                {
                    failReason = "槽位无药水";
                    return false;
                }
                if (!object.ReferenceEquals(potion.Owner, bot) || bot.GetPotionSlotIndex(potion) < 0)
                {
                    failReason = "药水归属异常";
                    return false;
                }
                if (potion.HasBeenRemovedFromState)
                {
                    failReason = "药水已失效";
                    return false;
                }
                if (potion.IsQueued)
                {
                    failReason = "药水已在队列中";
                    return false;
                }
                if (!bot.CanUseOrRemovePotions || rm.IsPotionUseLocked)
                {
                    failReason = "当前禁用药水";
                    return false;
                }
                bool passesCustom = false;
                try
                {
                    passesCustom = potion.PassesCustomUsabilityCheck;
                }
                catch (Exception exCustom)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] PassesCustomUsabilityCheck threw: " + exCustom.Message);
                    failReason = "药水当前不可用";
                    return false;
                }
                string modeDisabledReason;
                ManualPotionTargetUiMode uiMode = ClassifyManualPotionUiModePure(
                    (int)potion.TargetType,
                    (int)potion.Usage,
                    inCombat,
                    passesCustom,
                    potion.IsQueued,
                    potion.HasBeenRemovedFromState,
                    bot.CanUseOrRemovePotions,
                    rm.IsPotionUseLocked,
                    out modeDisabledReason);
                if (uiMode == ManualPotionTargetUiMode.Disabled)
                {
                    failReason = string.IsNullOrEmpty(modeDisabledReason) ? "药水不可用" : modeDisabledReason;
                    return false;
                }

                Creature resolvedTarget = null;
                if (uiMode == ManualPotionTargetUiMode.DirectNoTarget)
                {
                    if (targetPlayerNetId.HasValue || targetEnemyCombatId.HasValue)
                    {
                        failReason = "无目标药水不可指定目标";
                        return false;
                    }
                    resolvedTarget = null;
                }
                else if (uiMode == ManualPotionTargetUiMode.SelfOnly)
                {
                    if (targetEnemyCombatId.HasValue || (targetPlayerNetId.HasValue && targetPlayerNetId.Value != bot.NetId))
                    {
                        failReason = "仅可对自己使用";
                        return false;
                    }
                    resolvedTarget = bot.Creature;
                }
                else if (uiMode == ManualPotionTargetUiMode.PickPlayer || uiMode == ManualPotionTargetUiMode.PickAllyOnly)
                {
                    if (!targetPlayerNetId.HasValue || targetEnemyCombatId.HasValue)
                    {
                        failReason = "请选择目标玩家";
                        return false;
                    }
                    Player targetPlayer = FindPlayerByNetId(rs, targetPlayerNetId.Value);
                    if (targetPlayer == null || targetPlayer.Creature == null)
                    {
                        failReason = "目标玩家不存在";
                        return false;
                    }
                    resolvedTarget = targetPlayer.Creature;
                }
                else if (uiMode == ManualPotionTargetUiMode.PickEnemy)
                {
                    if (!inCombat || cs == null || cs.Enemies == null || !targetEnemyCombatId.HasValue || targetPlayerNetId.HasValue)
                    {
                        failReason = "请选择目标敌人";
                        return false;
                    }
                    resolvedTarget = FindEnemyByCombatId(cs, targetEnemyCombatId.Value);
                    if (resolvedTarget == null)
                    {
                        failReason = "目标敌人已失效";
                        return false;
                    }
                }

                bool targetIsNull = (resolvedTarget == null);
                bool targetIsAlive = !targetIsNull && resolvedTarget.IsAlive && resolvedTarget.CurrentHp > 0;
                bool targetIsPlayer = !targetIsNull && resolvedTarget.IsPlayer;
                bool targetIsSameSide = !targetIsNull && resolvedTarget.Side == bot.Creature.Side;
                bool targetIsSelf = !targetIsNull && object.ReferenceEquals(resolvedTarget, bot.Creature);
                bool targetHasCombatId = !targetIsNull && resolvedTarget.CombatId.HasValue;

                if (!IsManualPotionTargetValidPure(
                    (int)potion.TargetType,
                    targetIsNull,
                    targetIsAlive,
                    targetIsPlayer,
                    targetIsSameSide,
                    targetIsSelf,
                    inCombat,
                    targetHasCombatId))
                {
                    failReason = "目标不合法";
                    return false;
                }

                bool engineValid = false;
                try
                {
                    engineValid = potion.IsValidTarget(resolvedTarget);
                }
                catch (Exception exValid)
                {
                    BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] IsValidTarget threw: " + exValid.Message);
                    engineValid = false;
                }
                if (!engineValid)
                {
                    failReason = "目标校验未通过";
                    return false;
                }

                // 6. Ended-turn combat path: start 3-step auto UndoEndTurn -> UsePotion -> ReEndTurn sequence
                if (needsUndoEndTurnSequence)
                {
                    int combatGen = ReloadGenerationWatchdog5_262.CombatGen;
                    int undoTurnNumber = LocalDuoHost.ResolvePlayerTurnNumber(bot, cs);
                    bool undoEnqueued = EnqueueUndoEndTurnForBotSafe(bot, combatGen, cs.RoundNumber, undoTurnNumber, aqs);
                    if (!undoEnqueued)
                    {
                        failReason = "撤回结束回合入队失败";
                        return false;
                    }

                    TurnCoordinator.ClearPerBotEndTurnStateForBot(bot.NetId, "manual-bot-potion-undo");
                    TurnCoordinator.InvalidateHybridEndTurnKey(TurnCoordinator.CombatGeneration, cs.RoundNumber, bot.NetId);
                    LocalDuoHost.InvalidateBotCombatPlans("manual-bot-potion-undo");

                    PendingUndoThrowState seq = new PendingUndoThrowState();
                    seq.Phase = ManualPotionUndoPhase.WaitUndoEndTurn;
                    seq.BotNetId = bot.NetId;
                    seq.SlotIndex = slotIndex;
                    seq.PotionRef = potion;
                    seq.TargetPlayerNetId = targetPlayerNetId;
                    seq.TargetEnemyCombatId = targetEnemyCombatId;
                    seq.CombatGen = combatGen;
                    seq.RoundNumber = cs.RoundNumber;
                    seq.RoomRef = (rs != null) ? rs.CurrentRoom : null;
                    seq.PhaseStartedAtUtcMs = nowMs;

                    lock (_execLock)
                    {
                        _pendingUndoThrow = seq;
                        _lastExecuteAtUtcMs = nowMs;
                    }

                    startedUndoSequence = true;
                    string seqPotId = (potion.Id != null && !string.IsNullOrEmpty(potion.Id.Entry)) ? potion.Id.Entry : potion.GetType().Name;
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][ManualPotion] undo-throw-seq step1=UndoEndTurn bot=P{0} slot={1} potion={2} turn={3} mode={4}",
                        bot.NetId,
                        slotIndex,
                        seqPotId,
                        undoTurnNumber,
                        HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(bot) ? "hybrid" : "local"));
                    return true;
                }

                // 7. Direct path (not ended turn in combat, or out-of-combat AnyTime):
                // Construct UsePotionAction with real-time inCombat flag (NEVER hardcoded true)
                UsePotionAction action = new UsePotionAction(potion, resolvedTarget, inCombat);

                // Dual-mode safe enqueue:
                // - Hybrid multiplayer (!CanSwapLocalContextForManualBotAction): NEVER touch LocalContext.NetId;
                //   RequestEnqueue routes through ActionQueueOwnerPatch -> HybridVirtualPeerPump.
                // - LocalDuoHost (CanSwapLocalContextForManualBotAction): safely swap & restore LocalContext.NetId.
                bool allowCtxSwap = LocalDuoHost.CanSwapLocalContextForManualBotAction(bot);
                ulong? prevNetId = allowCtxSwap ? LocalContext.NetId : (ulong?)null;
                bool swappedCtx = false;
                try
                {
                    if (allowCtxSwap)
                    {
                        LocalContext.NetId = bot.NetId;
                        swappedCtx = true;
                    }
                    aqs.RequestEnqueue(action);
                }
                finally
                {
                    if (swappedCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                    {
                        LocalContext.NetId = prevNetId;
                    }
                }

                lock (_execLock)
                {
                    _lastExecuteAtUtcMs = nowMs;
                }

                // 8. Invalidate cached bot plans & mark search tree UI dirty
                LocalDuoHost.InvalidateBotCombatPlans("manual-bot-potion");
                AiTeammateUiToggleOverlay.MarkSearchTreeDirty();

                string potId = (potion.Id != null && !string.IsNullOrEmpty(potion.Id.Entry)) ? potion.Id.Entry : potion.GetType().Name;
                string targetDesc = resolvedTarget != null ? (resolvedTarget.Name ?? "creature") : "none";
                BattleTraceRecorder.SafePrint(string.Format(
                    "[AiTeammate][ManualPotion] enqueued bot=P{0} slot={1} potion={2} target={3} inCombat={4} mode={5}",
                    bot.NetId,
                    slotIndex,
                    potId,
                    targetDesc,
                    inCombat,
                    allowCtxSwap ? "local" : "hybrid"));
                return true;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] TryExecuteManualBotPotion error: " + ex.Message);
                failReason = "执行异常";
                return false;
            }
        }

        // ================================================================
        // 3-step state machine driver (invoked safely from LocalDuoHost Tick)
        // ================================================================

        public static void TickPendingUndoThrowSequence()
        {
            PendingUndoThrowState seq;
            lock (_execLock)
            {
                seq = _pendingUndoThrow;
            }
            if (seq == null || seq.Phase == ManualPotionUndoPhase.Idle) return;

            try
            {
                if (HeadlessClimbRuntime.IsHeadlessActive
                    || ObserverMode.IsObserverOnlyActive()
                    || ObserverMode.IsVanillaSingleplayerSilent()
                    || !HybridRoomRoster.HasAnyManagedAiBot()
                    || !HybridRoomRoster.IsHostManagedBot(seq.BotNetId))
                {
                    ClearPendingUndoThrowSequence("mode-or-roster-changed");
                    return;
                }

                long nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                bool elapsedTimedOut = (nowMs - seq.PhaseStartedAtUtcMs) >= UndoSequenceTimeoutMs;

                RunManager rm = RunManager.Instance;
                RunState rs = (rm != null) ? rm.DebugOnlyGetState() : null;
                CombatManager cm = CombatManager.Instance;
                bool inCombat = (cm != null && cm.IsInProgress);
                CombatState cs = inCombat ? cm.DebugOnlyGetState() : null;
                ActionQueueSynchronizer aqs = (rm != null) ? rm.ActionQueueSynchronizer : null;
                ActionQueueSet aqsSet = (rm != null) ? rm.ActionQueueSet : null;

                bool contextMismatch = (rm == null || !rm.IsInProgress || rm.IsGameOver || rm.IsChangingRooms
                    || rs == null || !inCombat || cs == null || aqs == null || aqsSet == null
                    || ReloadGenerationWatchdog5_262.CombatGen != seq.CombatGen
                    || cs.RoundNumber != seq.RoundNumber
                    || !object.ReferenceEquals(rs.CurrentRoom, seq.RoomRef));

                Player bot = (!contextMismatch) ? FindPlayerByNetId(rs, seq.BotNetId) : null;
                if (bot == null)
                {
                    contextMismatch = true;
                }

                bool queueIsEmpty = (!contextMismatch) && aqsSet.IsEmpty;
                bool isOverOrEnding = (!contextMismatch) && cm.IsOverOrEnding;
                bool isTerminalFinalized = TurnCoordinator.IsTerminalCombatFinalized;
                bool hasLivingEnemies = (!contextMismatch) && HasAnyLivingEnemy(cs);
                bool isPlayPhase = (!contextMismatch) && (aqs.CombatState == ActionSynchronizerCombatState.PlayPhase);
                bool isPlayerSide = (!contextMismatch) && (cs.CurrentSide == CombatSide.Player);
                bool endingTurnPhaseOneOrTwo = (!contextMismatch) && (cm.EndingPlayerTurnPhaseOne || cm.EndingPlayerTurnPhaseTwo);
                bool isEnemyTurnStarted = (!contextMismatch) && cm.IsEnemyTurnStarted;
                bool botIsAlive = (!contextMismatch) && bot.Creature != null && bot.Creature.IsAlive && bot.Creature.CurrentHp > 0;
                bool botIsReadyToEndTurn = false;
                if (!contextMismatch && botIsAlive)
                {
                    try
                    {
                        botIsReadyToEndTurn = cm.IsPlayerReadyToEndTurn(bot);
                    }
                    catch (Exception exReady)
                    {
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] Tick IsPlayerReadyToEndTurn error: " + exReady.Message);
                        ClearPendingUndoThrowSequence("ready-probe-exception");
                        return;
                    }
                }

                bool potionConsumed = false;
                if (!contextMismatch && seq.Phase == ManualPotionUndoPhase.WaitPotionResolved)
                {
                    PotionModel pRef = seq.PotionRef;
                    if (pRef == null || pRef.HasBeenRemovedFromState)
                    {
                        potionConsumed = true;
                    }
                    else
                    {
                        int curIdx = bot.GetPotionSlotIndex(pRef);
                        if (curIdx < 0)
                        {
                            potionConsumed = true;
                        }
                    }
                }

                ManualPotionUndoPhase nextPhase;
                string stepReason;
                ManualPotionSequenceStepAction stepAction = EvaluateUndoThrowSequenceStepPure(
                    seq.Phase,
                    elapsedTimedOut,
                    contextMismatch,
                    queueIsEmpty,
                    potionConsumed,
                    isOverOrEnding,
                    isTerminalFinalized,
                    hasLivingEnemies,
                    isPlayPhase,
                    isPlayerSide,
                    endingTurnPhaseOneOrTwo,
                    isEnemyTurnStarted,
                    botIsAlive,
                    botIsReadyToEndTurn,
                    out nextPhase,
                    out stepReason);

                if (stepAction == ManualPotionSequenceStepAction.None)
                {
                    return;
                }
                if (stepAction == ManualPotionSequenceStepAction.AbortAndClear)
                {
                    BattleTraceRecorder.SafePrintErr(string.Format(
                        "[AiTeammate][ManualPotion] undo-throw-seq aborted bot=P{0} phase={1} reason={2}",
                        seq.BotNetId, seq.Phase, stepReason));
                    // Directive #5.332 (C-4): If aborted/timed out while bot is still not ready to end turn, roll back ledger.
                    if (bot != null && !botIsReadyToEndTurn)
                    {
                        TurnCoordinator.ClearPerBotEndTurnStateForBot(bot.NetId, "manual-bot-potion-abort:" + (stepReason ?? "timeout"));
                    }
                    ClearPendingUndoThrowSequence(stepReason);
                    return;
                }
                if (stepAction == ManualPotionSequenceStepAction.CompleteAndClear)
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][ManualPotion] undo-throw-seq completed bot=P{0} phase={1} reason={2}",
                        seq.BotNetId, seq.Phase, stepReason));
                    ClearPendingUndoThrowSequence(stepReason);
                    return;
                }

                if (stepAction == ManualPotionSequenceStepAction.EnqueuePotion)
                {
                    LocalDuoHost.ClearHybridUndoEndTurnKeyForBot(bot.NetId);
                    PotionModel livePotion;
                    Creature resolvedTarget;
                    string revalFail;
                    if (!TryRevalidatePotionAndTargetForStep2(
                        rm, rs, cm, cs, bot, seq.SlotIndex, seq.PotionRef,
                        seq.TargetPlayerNetId, seq.TargetEnemyCombatId,
                        out livePotion, out resolvedTarget, out revalFail))
                    {
                        BattleTraceRecorder.SafePrintErr(string.Format(
                            "[AiTeammate][ManualPotion] undo-throw-seq step2 revalidation failed bot=P{0} reason={1}",
                            bot.NetId, revalFail ?? "unknown"));
                        ClearPendingUndoThrowSequence("step2-revalidation-failed:" + (revalFail ?? "unknown"));
                        return;
                    }

                    bool inCombatNow = ComputeWasEnqueuedInCombatPure(cm.IsInProgress);
                    UsePotionAction potAction = new UsePotionAction(livePotion, resolvedTarget, inCombatNow);
                    bool allowCtxSwap = LocalDuoHost.CanSwapLocalContextForManualBotAction(bot);
                    ulong? prevNetId = allowCtxSwap ? LocalContext.NetId : (ulong?)null;
                    bool swappedCtx = false;
                    try
                    {
                        if (allowCtxSwap)
                        {
                            LocalContext.NetId = bot.NetId;
                            swappedCtx = true;
                        }
                        aqs.RequestEnqueue(potAction);
                    }
                    finally
                    {
                        if (swappedCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                        {
                            LocalContext.NetId = prevNetId;
                        }
                    }

                    LocalDuoHost.InvalidateBotCombatPlans("manual-bot-potion");
                    AiTeammateUiToggleOverlay.MarkSearchTreeDirty();

                    lock (_execLock)
                    {
                        if (object.ReferenceEquals(_pendingUndoThrow, seq))
                        {
                            seq.PotionRef = livePotion;
                            seq.Phase = nextPhase;
                            seq.PhaseStartedAtUtcMs = nowMs;
                        }
                    }
                    string potId = (livePotion.Id != null && !string.IsNullOrEmpty(livePotion.Id.Entry)) ? livePotion.Id.Entry : livePotion.GetType().Name;
                    string targetDesc = resolvedTarget != null ? (resolvedTarget.Name ?? "creature") : "none";
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][ManualPotion] undo-throw-seq step2=UsePotion bot=P{0} slot={1} potion={2} target={3} inCombat={4} mode={5}",
                        bot.NetId, seq.SlotIndex, potId, targetDesc, inCombatNow, allowCtxSwap ? "local" : "hybrid"));
                    return;
                }

                if (stepAction == ManualPotionSequenceStepAction.EnqueueReEndTurn)
                {
                    int endTurnNumber = LocalDuoHost.ResolvePlayerTurnNumber(bot, cs);
                    EndPlayerTurnAction endAct = new EndPlayerTurnAction(bot, endTurnNumber);
                    // Directive #5.332 (C-4): Check end-turn gate BEFORE registering ledger; if blocked, wait next frame under 3s timeout.
                    if (!TurnCoordinator.CheckP2EndTurnGate(bot, "manual-bot-potion-reend", endAct))
                    {
                        return;
                    }

                    string dedupReason;
                    if (!TurnCoordinator.TryRegisterP2EndTurnForRound(bot.NetId, cs.RoundNumber, "manual-bot-potion-reend", out dedupReason, true))
                    {
                        BattleTraceRecorder.SafePrint(string.Format(
                            "[AiTeammate][ManualPotion] undo-throw-seq step3=ReEndTurn skipped bot=P{0} reason={1}",
                            bot.NetId, dedupReason ?? "dedup"));
                        return;
                    }

                    bool allowEndCtxSwap = LocalDuoHost.CanSwapLocalContextForManualBotAction(bot);
                    ulong? prevEndNetId = allowEndCtxSwap ? LocalContext.NetId : (ulong?)null;
                    bool swappedEndCtx = false;
                    try
                    {
                        if (allowEndCtxSwap)
                        {
                            LocalContext.NetId = bot.NetId;
                            swappedEndCtx = true;
                        }
                        aqs.RequestEnqueue(endAct);
                    }
                    catch (Exception exReEnd)
                    {
                        TurnCoordinator.ClearPerBotEndTurnStateForBot(bot.NetId, "manual-bot-potion-reend-exception");
                        BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] step3 RequestEnqueue error: " + exReEnd.Message);
                        return;
                    }
                    finally
                    {
                        if (swappedEndCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                        {
                            LocalContext.NetId = prevEndNetId;
                        }
                    }

                    LocalDuoHost.InvalidateBotCombatPlans("manual-bot-potion-reend");
                    TurnCoordinator.RefreshP1EndTurnButtonState("manual-bot-potion-reend");

                    lock (_execLock)
                    {
                        if (object.ReferenceEquals(_pendingUndoThrow, seq))
                        {
                            seq.Phase = nextPhase;
                            seq.PhaseStartedAtUtcMs = nowMs;
                        }
                    }
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][ManualPotion] undo-throw-seq step3=ReEndTurn bot=P{0} turn={1} mode={2}",
                        bot.NetId, endTurnNumber, allowEndCtxSwap ? "local" : "hybrid"));
                }
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] TickPendingUndoThrowSequence error: " + ex.Message);
                ClearPendingUndoThrowSequence("tick-exception");
            }
        }

        private static bool EnqueueUndoEndTurnForBotSafe(
            Player bot,
            int combatGen,
            int roundNumber,
            int undoTurnNumber,
            ActionQueueSynchronizer aqs)
        {
            if (bot == null || aqs == null) return false;
            if (HybridRoomRoster.HasHybridRealMultiplayerBotForPlayer(bot))
            {
                if (!LocalDuoHost.TryReserveHybridUndoEndTurnKey(combatGen, roundNumber, bot.NetId))
                {
                    BattleTraceRecorder.SafePrint(string.Format(
                        "[AiTeammate][ManualPotion] hybrid undo deduped bot=P{0} gen={1} round={2}",
                        bot.NetId, combatGen, roundNumber));
                    return false;
                }
                UndoEndPlayerTurnAction hybridUndoAct = new UndoEndPlayerTurnAction(bot, undoTurnNumber);
                if (!HybridVirtualPeerPump.EnqueueBotActionToHost(bot.NetId, hybridUndoAct, "ManualBotPotionUndoEndTurn"))
                {
                    LocalDuoHost.ClearHybridUndoEndTurnKeyForBot(bot.NetId);
                    return false;
                }
                return true;
            }

            bool allowUndoCtxSwap = LocalDuoHost.CanSwapLocalContextForManualBotAction(bot);
            ulong? prevNetId = allowUndoCtxSwap ? LocalContext.NetId : (ulong?)null;
            bool swappedUndoCtx = false;
            try
            {
                if (allowUndoCtxSwap)
                {
                    LocalContext.NetId = bot.NetId;
                    swappedUndoCtx = true;
                }
                UndoEndPlayerTurnAction localUndoAct = new UndoEndPlayerTurnAction(bot, undoTurnNumber);
                aqs.RequestEnqueue(localUndoAct);
                return true;
            }
            finally
            {
                if (swappedUndoCtx && !ObserverMode.IsObserverOnlyActive() && !HybridRoomRoster.HasHybridRealMultiplayerBots())
                {
                    LocalContext.NetId = prevNetId;
                }
            }
        }

        private static bool TryRevalidatePotionAndTargetForStep2(
            RunManager rm,
            RunState rs,
            CombatManager cm,
            CombatState cs,
            Player bot,
            int slotIndex,
            PotionModel expectedPotion,
            ulong? targetPlayerNetId,
            uint? targetEnemyCombatId,
            out PotionModel livePotion,
            out Creature resolvedTarget,
            out string failReason)
        {
            livePotion = null;
            resolvedTarget = null;
            failReason = null;

            if (rm == null || rs == null || cm == null || cs == null || bot == null)
            {
                failReason = "state-null";
                return false;
            }
            if (rm.IsPotionUseLocked || !bot.CanUseOrRemovePotions)
            {
                failReason = "potion-locked";
                return false;
            }
            if (bot.PotionSlots == null || slotIndex < 0 || slotIndex >= bot.PotionSlots.Count)
            {
                failReason = "slot-invalid";
                return false;
            }
            PotionModel pot = bot.PotionSlots[slotIndex];
            if (pot == null || (expectedPotion != null && !object.ReferenceEquals(pot, expectedPotion)))
            {
                failReason = "potion-changed-or-missing";
                return false;
            }
            if (!object.ReferenceEquals(pot.Owner, bot) || bot.GetPotionSlotIndex(pot) < 0)
            {
                failReason = "potion-owner-invalid";
                return false;
            }
            if (pot.HasBeenRemovedFromState || pot.IsQueued)
            {
                failReason = "potion-removed-or-queued";
                return false;
            }
            bool passesCustom = false;
            try
            {
                passesCustom = pot.PassesCustomUsabilityCheck;
            }
            catch (Exception exCustom)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] Step2 PassesCustomUsabilityCheck threw: " + exCustom.Message);
                failReason = "custom-check-exception";
                return false;
            }
            string modeDisabledReason;
            ManualPotionTargetUiMode uiMode = ClassifyManualPotionUiModePure(
                (int)pot.TargetType,
                (int)pot.Usage,
                true,
                passesCustom,
                pot.IsQueued,
                pot.HasBeenRemovedFromState,
                bot.CanUseOrRemovePotions,
                rm.IsPotionUseLocked,
                out modeDisabledReason);
            if (uiMode == ManualPotionTargetUiMode.Disabled)
            {
                failReason = string.IsNullOrEmpty(modeDisabledReason) ? "potion-disabled" : modeDisabledReason;
                return false;
            }

            if (uiMode == ManualPotionTargetUiMode.DirectNoTarget)
            {
                if (targetPlayerNetId.HasValue || targetEnemyCombatId.HasValue)
                {
                    failReason = "unexpected-target-for-notarget";
                    return false;
                }
                resolvedTarget = null;
            }
            else if (uiMode == ManualPotionTargetUiMode.SelfOnly)
            {
                resolvedTarget = bot.Creature;
            }
            else if (uiMode == ManualPotionTargetUiMode.PickPlayer || uiMode == ManualPotionTargetUiMode.PickAllyOnly)
            {
                if (!targetPlayerNetId.HasValue || targetEnemyCombatId.HasValue)
                {
                    failReason = "missing-player-target";
                    return false;
                }
                Player targetPlayer = FindPlayerByNetId(rs, targetPlayerNetId.Value);
                if (targetPlayer == null || targetPlayer.Creature == null)
                {
                    failReason = "player-target-missing";
                    return false;
                }
                resolvedTarget = targetPlayer.Creature;
            }
            else if (uiMode == ManualPotionTargetUiMode.PickEnemy)
            {
                if (!targetEnemyCombatId.HasValue || targetPlayerNetId.HasValue)
                {
                    failReason = "missing-enemy-target";
                    return false;
                }
                resolvedTarget = FindEnemyByCombatId(cs, targetEnemyCombatId.Value);
                if (resolvedTarget == null)
                {
                    failReason = "enemy-target-missing";
                    return false;
                }
            }

            bool targetIsNull = (resolvedTarget == null);
            bool targetIsAlive = !targetIsNull && resolvedTarget.IsAlive && resolvedTarget.CurrentHp > 0;
            bool targetIsPlayer = !targetIsNull && resolvedTarget.IsPlayer;
            bool targetIsSameSide = !targetIsNull && resolvedTarget.Side == bot.Creature.Side;
            bool targetIsSelf = !targetIsNull && object.ReferenceEquals(resolvedTarget, bot.Creature);
            bool targetHasCombatId = !targetIsNull && resolvedTarget.CombatId.HasValue;

            if (!IsManualPotionTargetValidPure(
                (int)pot.TargetType,
                targetIsNull,
                targetIsAlive,
                targetIsPlayer,
                targetIsSameSide,
                targetIsSelf,
                true,
                targetHasCombatId))
            {
                failReason = "target-invalid-pure";
                return false;
            }

            bool engineValid = false;
            try
            {
                engineValid = pot.IsValidTarget(resolvedTarget);
            }
            catch (Exception exValid)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] Step2 IsValidTarget threw: " + exValid.Message);
                engineValid = false;
            }
            if (!engineValid)
            {
                failReason = "target-invalid-engine";
                return false;
            }

            livePotion = pot;
            return true;
        }

        private static bool HasAnyLivingEnemy(CombatState cs)
        {
            if (cs == null || cs.Enemies == null) return false;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e != null && e.IsAlive && e.CurrentHp > 0)
                {
                    return true;
                }
            }
            return false;
        }

        // ================================================================
        // Internal helpers
        // ================================================================

        private static bool HasBlockingOutOfCombatOverlay()
        {
            try
            {
                if (FlowCoordinator.IsSubPageManualInteracting) return true;
            }
            catch (Exception exSub)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] IsSubPageManualInteracting check error: " + exSub.Message);
            }
            try
            {
                NOverlayStack stack = NOverlayStack.Instance;
                if (stack == null || !GodotObject.IsInstanceValid(stack) || stack.ScreenCount <= 0)
                {
                    return false;
                }
                object top = stack.Peek();
                if (top == null) return false;
                Type t = top.GetType();
                if (typeof(NCardGridSelectionScreen).IsAssignableFrom(t)) return true;
                return IsBlockingOutOfCombatOverlayNamePure(t.Name);
            }
            catch (Exception exOverlay)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] HasBlockingOutOfCombatOverlay error: " + exOverlay.Message);
                return false;
            }
        }

        private static int CountActivePotions(Player p)
        {
            if (p == null || p.PotionSlots == null) return 0;
            int count = 0;
            for (int i = 0; i < p.PotionSlots.Count; i++)
            {
                PotionModel pot = p.PotionSlots[i];
                if (pot != null && !pot.HasBeenRemovedFromState)
                {
                    count++;
                }
            }
            return count;
        }

        private static Player FindPlayerByNetId(RunState rs, ulong netId)
        {
            if (rs == null || rs.Players == null || netId == 0UL) return null;
            for (int i = 0; i < rs.Players.Count; i++)
            {
                Player p = rs.Players[i];
                if (p != null && p.NetId == netId) return p;
            }
            return null;
        }

        private static Creature FindEnemyByCombatId(CombatState cs, uint combatId)
        {
            if (cs == null || cs.Enemies == null) return null;
            for (int i = 0; i < cs.Enemies.Count; i++)
            {
                Creature e = cs.Enemies[i];
                if (e != null && e.CombatId.HasValue && e.CombatId.Value == combatId)
                {
                    return e;
                }
            }
            return null;
        }

        private static ulong ResolveHostNetId(RunState rs)
        {
            try
            {
                ulong p1 = TurnCoordinator.GetPlayer1NetId();
                if (p1 != 0UL) return p1;
            }
            catch (Exception ex)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] ResolveHostNetId GetPlayer1NetId error: " + ex.Message);
            }
            if (LocalContext.NetId.HasValue && LocalContext.NetId.Value != 0UL)
            {
                return LocalContext.NetId.Value;
            }
            if (rs != null && rs.Players != null)
            {
                for (int i = 0; i < rs.Players.Count; i++)
                {
                    Player p = rs.Players[i];
                    if (p != null && !HybridRoomRoster.IsHostManagedBot(p.NetId))
                    {
                        return p.NetId;
                    }
                }
                if (rs.Players.Count > 0 && rs.Players[0] != null)
                {
                    return rs.Players[0].NetId;
                }
            }
            return 1UL;
        }

        private static List<Player> BuildOrderedPlayersHostFirst(RunState rs, ulong hostNetId)
        {
            List<Player> ordered = new List<Player>(4);
            if (rs == null || rs.Players == null) return ordered;
            for (int i = 0; i < rs.Players.Count; i++)
            {
                Player p = rs.Players[i];
                if (p != null && p.NetId == hostNetId)
                {
                    ordered.Add(p);
                    break;
                }
            }
            for (int i = 0; i < rs.Players.Count; i++)
            {
                Player p = rs.Players[i];
                if (p != null && p.NetId != hostNetId)
                {
                    ordered.Add(p);
                }
            }
            return ordered;
        }

        private static string GetShortCharacterLabel(Player p)
        {
            if (p == null) return "AI";
            try
            {
                if (p.Character != null && p.Character.ShortTitle != null)
                {
                    string st = p.Character.ShortTitle.GetFormattedText();
                    if (!string.IsNullOrWhiteSpace(st)) return st.Trim();
                }
            }
            catch (Exception exShort)
            {
                BattleTraceRecorder.SafePrintErr("[AiTeammate][ManualPotion] Character.ShortTitle error: " + exShort.Message);
            }
            string title = LearnedValueStore.GetLocalizedCharacterTitle(p);
            if (!string.IsNullOrWhiteSpace(title) && !string.Equals(title, "?", StringComparison.Ordinal))
            {
                return title.Trim();
            }
            return "AI";
        }

        private static string GetFriendlyPotionName(PotionModel pot)
        {
            if (pot == null) return "药水";
            string title = LearnedValueStore.GetLocalizedPotionTitle(pot);
            if (!string.IsNullOrWhiteSpace(title))
            {
                return title.Trim();
            }
            if (pot.Id != null && !string.IsNullOrEmpty(pot.Id.Entry))
            {
                return pot.Id.Entry;
            }
            return pot.GetType().Name;
        }
    }
}
