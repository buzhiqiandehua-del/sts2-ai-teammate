#nullable enable
using System.Collections.Generic;
using System.Text;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Runs;

namespace SpireHost.Driver.Combat;

/// <summary>
/// The "engine is waiting for combat input" predicate.
/// There is no explicit signal in the game; the predicate is evaluated at a quiescent point with an empty
/// decision stack (a pending selection prompt always comes first).
///
/// All conditions are here, split into the engine-wide ones and the per-seat ones, plus
/// four that make "what is offered will be accepted" checkable instead of assumed: the executor is not
/// paused, the seat's queue is neither paused nor cancelling, and the local "actions disabled" flag is clear.
/// Allocation-free: private state is read through the publicized reference (no LINQ, no list copies).
/// </summary>
public static class CombatReadiness
{
    /// <summary>Engine-wide conditions. On success <paramref name="state"/> is the live combat state.</summary>
    public static NotReady Engine(CombatManager cm, RunManager rm, out CombatState? state)
    {
        state = null;
        CombatTurnState? turn = cm._turnState;
        if (turn == null || !turn.IsInProgress)
        {
            return NotReady.NoCombat;
        }
        state = turn.State;
        if (cm.IsOverOrEnding)
        {
            return NotReady.CombatOverOrEnding;
        }
        if (state.CurrentSide != CombatSide.Player)
        {
            return NotReady.EnemySide;
        }
        if (turn.EndingPlayerTurnPhaseOne || turn.EndingPlayerTurnPhaseTwo)
        {
            return NotReady.EndingPlayerTurn;
        }
        if (rm.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase)
        {
            return NotReady.SynchronizerNotPlayPhase;
        }
        ActionExecutor executor = rm.ActionExecutor;
        if (executor.IsPaused)
        {
            return NotReady.ExecutorPaused;
        }
        if (executor.IsRunning || executor.CurrentlyRunningAction != null)
        {
            return NotReady.ExecutorRunning;
        }
        if (!rm.ActionQueueSet.IsEmpty)
        {
            return NotReady.QueueNotEmpty;
        }
        return NotReady.Ready;
    }

    /// <summary>Per-seat conditions for playing cards, using potions and ending the turn. Call only when <see cref="Engine"/> is Ready.</summary>
    public static NotReady Seat(CombatManager cm, RunManager rm, Player player, bool isLocalSeat)
    {
        PlayerCombatState? pcs = player.PlayerCombatState;
        if (pcs == null)
        {
            return NotReady.NoCombatState;
        }
        if (!player.Creature.IsAlive)
        {
            return NotReady.Dead;
        }
        CombatTurnState turn = cm._turnState!;
        List<Player> extra = turn.PlayersTakingExtraTurn;
        if (extra.Count > 0 && !extra.Contains(player))
        {
            return NotReady.NotInExtraTurn;
        }
        if (turn.PlayersReadyToEndTurn.Contains(player))
        {
            return NotReady.ReadyToEndTurn;
        }
        if (pcs.Phase != PlayerTurnPhase.Play)
        {
            return NotReady.PhaseNotPlay;
        }
        if (cm.IsExecutingCardOrPotionEffect(player))
        {
            return NotReady.ExecutingEffect;
        }
        if (isLocalSeat && cm.PlayerActionsDisabled)
        {
            return NotReady.ActionsDisabledLocally;
        }
        ActionQueueSet.ActionQueue? queue = FindQueue(rm.ActionQueueSet, player.NetId);
        if (queue == null)
        {
            return NotReady.QueueCancelling;
        }
        if (queue.isPaused)
        {
            return NotReady.QueuePaused;
        }
        if (queue.IsCancellingPlayCardActions || queue.isCancellingPlayerDrivenCombatActions || queue.isCancellingCombatActions)
        {
            return NotReady.QueueCancelling;
        }
        return NotReady.Ready;
    }

    /// <summary>
    /// UNDO_END_TURN (several-player model only): the seat has ended its turn, may take it back
    /// (CombatManager.CanUnEndTurn) and not everybody is ready yet.
    /// Call only when <see cref="Engine"/> is Ready.
    /// </summary>
    public static bool CanUndoEndTurn(CombatManager cm, Player player, int seatCount)
    {
        if (seatCount <= 1 || player.PlayerCombatState == null)
        {
            return false;
        }
        CombatTurnState turn = cm._turnState!;
        if (!turn.PlayersReadyToEndTurn.Contains(player) || turn.PlayersReadyToEndTurn.Count == turn.State.Players.Count)
        {
            return false;
        }
        return Versions.CanTakeBackEndTurn(cm, player);
    }

    internal static ActionQueueSet.ActionQueue? FindQueue(ActionQueueSet set, ulong ownerId)
    {
        List<ActionQueueSet.ActionQueue> queues = set._actionQueues;
        for (int i = 0; i < queues.Count; i++)
        {
            if (queues[i].ownerId == ownerId)
            {
                return queues[i];
            }
        }
        return null;
    }

}
