#nullable enable
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;

namespace SpireHost.Driver.Rooms;

// =========================================================================================================
//  Out-of-combat potions on room-level frames
//
//  One IRoomFrameExtension for every non-nested MAP / SHOP / REST / EVENT / REWARD / TREASURE decision (the core
//  never calls it for nested selection frames). The rules are the real UI's:
//    popup can open NPotionHolder.OpenPotionPopup: holder usable (local belt), potion present,
//                        !RunState.IsGameOver, holder not disabled until the potion is removed (a use / discard
//                        already requested)
//    both buttons off NPotionPopup._Ready / RefreshButtons: potion queued, owner
//                        dead, !Owner.CanUseOrRemovePotions, RunManager.IsPotionUseLocked
//    use button CanEnableUseButton: PassesCustomUsabilityCheck and Usage == AnyTime out of combat
//                        (CombatOnly needs a combat, Automatic never)
//    use = target NPotionHolder.UsePotion: AnyEnemy / TargetedNoCreature / CanThrowAtAlly ->
//                        targeting (out of combat only the merchant button exists, for TargetedNoCreature); else
//                        Self -> own creature, other -> null; PotionModel.EnqueueManualUse
//    discard NPotionPopup.OnDiscardButtonPressed: DiscardPotionGameAction(owner, slot, inCombat)
//  Plus the execution-time check of UsePotionAction.ExecuteAction: out of combat the target creature is
//  the target player's (or the owner's unless TargetedNoCreature) and must pass PotionModel.IsValidTarget, else the
//  action cancels itself - which throws in TestMode. That predicate is evaluated here.
// =========================================================================================================

/// <summary>
/// Outside a fight the player can also drink or throw away a potion. Those moves come after the room's own ones.
/// </summary>
internal static class OutOfCombatPotions
{
    public static void Extend(RunContext ctx, Decision decision)
    {
        if (decision.Nested)
        {
            return; // never on nested selection frames (the core does not call us for them anyway)
        }
        if (CombatManager.Instance.IsInProgress)
        {
            return; // in-combat potions belong to the moves of a fight (CombatOnly usability, combat targets)
        }
        RunState run = ctx.Run;
        if (run.IsGameOver || Versions.PotionsLocked(ctx.RunManager))
        {
            return;
        }
        if (decision.ActingSeat >= 0)
        {
            ExtendSeat(ctx, decision, decision.ActingSeat);
        }
        else
        {
            for (int seat = 0; seat < ctx.SeatCount; seat++)
            {
                ExtendSeat(ctx, decision, seat);
            }
        }
    }

    private static void ExtendSeat(RunContext ctx, Decision decision, int seat)
    {
        Player player = ctx.Seats[seat];
        if (player.Creature.IsDead || !player.CanUseOrRemovePotions)
        {
            return;
        }
        IReadOnlyList<PotionModel?> slots = player.PotionSlots;
        for (int i = 0; i < slots.Count; i++)
        {
            PotionModel? p = slots[i];
            if (p == null || ctx.IsPotionQueued(p) || p.HasBeenRemovedFromState)
            {
                continue;
            }
            decision.Add(Verb.DiscardPotion, seat, GameRef.OfPotionSlot(player, i));
            if (TryUiUse(p, player))
            {
                decision.Add(Verb.UsePotion, seat, GameRef.OfPotionSlot(player, i));
            }
        }
    }

    /// <summary>The UI's use button + target for an out-of-combat potion; false when it cannot be used now.</summary>
    internal static bool TryUiUse(PotionModel p, Player owner)
    {
        if (p.Usage != PotionUsage.AnyTime || !p.PassesCustomUsabilityCheck)
        {
            return false;
        }
        TargetType tt = p.TargetType;
        Creature self = owner.Creature;
        if (tt == TargetType.AnyEnemy || p.CanThrowAtAlly())
        {
            // Targeting mode needs an enemy / ally node; out of combat there is none (CanThrowAtAlly requires a combat).
            return false;
        }
        Creature? uiTarget = tt == TargetType.Self ? self : null; // TargetedNoCreature: the merchant button -> null
        // EnqueueManualUse: a null target becomes the owner when the owner is a valid target.
        Creature? enqueued = uiTarget ?? (p.IsValidTarget(self) ? self : null);
        // UsePotionAction.ExecuteAction out of combat: the target player's creature, else the owner unless TargetedNoCreature.
        Creature? atExecution = enqueued != null ? enqueued.Player!.Creature : (tt != TargetType.TargetedNoCreature ? self : null);
        if (!p.IsValidTarget(atExecution))
        {
            return false;
        }
        return true;
    }

}
