#nullable enable
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace SpireHost.Driver.Combat;

/// <summary>
/// Every move a player can make in a fight now: his cards with their targets, his potions, throwing a potion away, the end of
/// the turn. A move counts when the game itself would carry it out (the card can be played, the target is valid) and its
/// screen would let the player do it (the target can be hit; a player who has ended the turn does nothing any more).
/// Nothing is tried out: only the game's own questions "can this be played", "is this a valid target" are asked.
/// </summary>
public static class CombatHandler
{
    /// <summary>
    /// Fills <paramref name="info"/> and the moves of <paramref name="d"/> for every player who can act.
    /// Says why not when nobody can: the enemies' turn, an action still running, no fight.
    /// <paramref name="whileOthersAct"/>: a queue of actions that is not empty is no reason to refuse (between two actions).
    /// </summary>
    public static NotReady Enumerate(CombatManager cm, RunManager rm, IReadOnlyList<Player> seats, Player local, CombatContext info, Decision d, RunContext ctx, bool whileOthersAct = false)
    {
        NotReady engine = CombatReadiness.Engine(cm, rm, out CombatState? state);
        if (engine != NotReady.Ready && !(whileOthersAct && engine is NotReady.ExecutorRunning or NotReady.QueueNotEmpty))
        {
            return engine;
        }
        if (state == null)
        {
            return NotReady.NoCombat;
        }
        info.State = state;
        List<Creature> allies = state._allies;
        List<Creature> enemies = state._enemies;
        info.Creatures.Clear();
        info.Hittable.Clear();
        info.AllyCount = allies.Count;
        for (int i = 0; i < allies.Count; i++)
        {
            info.Creatures.Add(allies[i]);
            info.Hittable.Add(0);
        }
        for (int i = 0; i < enemies.Count; i++)
        {
            info.Creatures.Add(enemies[i]);
            info.Hittable.Add(0);
        }

        // CanPlay of every hand card with the combat's hook listeners enumerated once per enumeration;
        // the engine is quiescent and the enumeration writes no game state, so the listener set is constant until End.
        s_hooks.Begin(ctx.Run, state);
        try
        {
            EnumerateSeats(cm, rm, seats, local, info, d, ctx);
        }
        finally
        {
            s_hooks.End();
        }
        return NotReady.Ready;
    }

    /// <summary>Main thread only (one enumeration at a time).</summary>
    private static readonly GameNumbers s_hooks = new GameNumbers();

    private static void EnumerateSeats(CombatManager cm, RunManager rm, IReadOnlyList<Player> seats, Player local, CombatContext info, Decision d, RunContext ctx)
    {
        for (int s = 0; s < seats.Count; s++)
        {
            Player p = seats[s];
            CombatSeatInfo seat = info.SeatSlot(s, p);
            NotReady why = CombatReadiness.Seat(cm, rm, p, ReferenceEquals(p, local));
            seat.State = why;
            seat.ReadyToEndTurn = why == NotReady.ReadyToEndTurn;
            if (why == NotReady.Ready)
            {
                EnumerateSeat(rm, info, seat, d, ctx);
            }
            else if (why == NotReady.ReadyToEndTurn && CombatReadiness.CanUndoEndTurn(cm, p, seats.Count) && ctx.OfferUndoEndTurn)
            {
                seat.CanUndoEndTurn = true;
                d.Add(Verb.UndoEndTurn, s);
            }
        }
    }

    // -----------------------------------------------------------------------------------------------------
    //  Enumeration for one seat that can act
    // -----------------------------------------------------------------------------------------------------

    private static void EnumerateSeat(RunManager rm, CombatContext info, CombatSeatInfo seat, Decision d, RunContext ctx)
    {
        int s = seat.Seat;
        Player player = seat.Player;
        Creature self = player.Creature;
        List<Creature> creatures = info.Creatures;
        int allyCount = info.AllyCount;

        // ---- cards: hand order is the public ordinal ----
        IReadOnlyList<CardModel> hand = player.PlayerCombatState!.Hand.Cards;
        for (int i = 0; i < hand.Count; i++)
        {
            CardModel card = hand[i];
            bool playable = s_hooks.CanPlay(card, out UnplayableReason reason, out AbstractModel? preventer);
            seat.HandPlayable.Add(playable);
            seat.HandReason.Add(reason);
            seat.HandPreventer.Add(preventer);
            if (!playable)
            {
                continue;
            }
            GameRef source = GameRef.OfCard(card, i);
            switch (card.TargetType)
            {
                case TargetType.AnyEnemy:
                    // UI: only hittable enemies can be aimed at.
                    for (int c = allyCount; c < creatures.Count; c++)
                    {
                        Creature target = creatures[c];
                        if (card.IsValidTarget(target) && IsHittable(info, c))
                        {
                            d.Add(Verb.PlayCard, s, source, GameRef.OfCreature(target, c));
                        }
                    }
                    break;
                case TargetType.AnyAlly:
                    // UI: another living player, never yourself, never a pet.
                    for (int c = 0; c < allyCount; c++)
                    {
                        Creature target = creatures[c];
                        if (target.IsPlayer && !ReferenceEquals(target, self) && card.IsValidTarget(target) && IsHittable(info, c))
                        {
                            d.Add(Verb.PlayCard, s, source, GameRef.OfCreature(target, c));
                        }
                    }
                    break;
                default:
                    // Every other target type is played with a null target; a creature would be rejected.
                    if (card.IsValidTarget(null))
                    {
                        d.Add(Verb.PlayCard, s, source);
                    }
                    break;
            }
        }

        // ---- potions: NPotionPopup rules ----
        IReadOnlyList<PotionModel?> slots = player.PotionSlots;
        bool beltOpen = player.CanUseOrRemovePotions && !Versions.PotionsLocked(rm); // owner alive: guaranteed by the seat predicate
        for (int i = 0; i < slots.Count; i++)
        {
            PotionModel? potion = slots[i];
            bool usable = false;
            bool discardable = false;
            // "Queued" = the owner's own popup state: the potion's flag for the local seat, the client's flag for a remote seat.
            if (potion != null && beltOpen && !ctx.IsPotionQueued(potion))
            {
                discardable = true;
                GameRef slot = GameRef.OfPotionSlot(player, i);
                d.Add(Verb.DiscardPotion, s, slot);
                PotionUsage usage = potion.Usage;
                // canUseInCombatNow is implied by the seat predicate; Automatic potions are never usable.
                if ((usage == PotionUsage.CombatOnly || usage == PotionUsage.AnyTime) && potion.PassesCustomUsabilityCheck)
                {
                    int before = d.Actions.Count;
                    AddPotionUses(info, d, s, player, potion, slot);
                    usable = d.Actions.Count > before;
                }
            }
            seat.PotionUsable.Add(usable);
            seat.PotionDiscardable.Add(discardable);
        }

        d.Add(Verb.EndTurn, s);
    }

    /// <summary>
    /// Targets as the real UI offers them,
    /// each checked with the execution-time predicate PotionModel.IsValidTarget.
    /// </summary>
    private static void AddPotionUses(CombatContext info, Decision d, int s, Player player, PotionModel potion, GameRef slot)
    {
        Creature self = player.Creature;
        List<Creature> creatures = info.Creatures;
        int allyCount = info.AllyCount;
        TargetType type = potion.TargetType;
        switch (type)
        {
            case TargetType.AnyEnemy:
                for (int c = allyCount; c < creatures.Count; c++)
                {
                    Creature target = creatures[c];
                    if (potion.IsValidTarget(target) && IsHittable(info, c))
                    {
                        d.Add(Verb.UsePotion, s, slot, GameRef.OfCreature(target, c));
                    }
                }
                break;
            case TargetType.AnyPlayer:
                if (potion.CanThrowAtAlly())
                {
                    // Several players, in combat: any living player, yourself included.
                    for (int c = 0; c < allyCount; c++)
                    {
                        Creature target = creatures[c];
                        if (target.IsPlayer && potion.IsValidTarget(target))
                        {
                            d.Add(Verb.UsePotion, s, slot, GameRef.OfCreature(target, c));
                        }
                    }
                }
                else if (potion.IsValidTarget(self))
                {
                    // One player: the UI passes null and EnqueueManualUse completes it to the owner.
                    d.Add(Verb.UsePotion, s, slot, GameRef.OfCreature(self, IndexOf(creatures, self)));
                }
                break;
            case TargetType.Self:
                if (potion.IsValidTarget(self))
                {
                    d.Add(Verb.UsePotion, s, slot, GameRef.OfCreature(self, IndexOf(creatures, self)));
                }
                break;
            case TargetType.AnyAlly:
            case TargetType.TargetedNoCreature:
                // AnyAlly: no such potion in v0.113; the UI path would enqueue a use that cancels itself
                // (completes the target to the owner, which AnyAlly rejects).
                // TargetedNoCreature: FoulPotion outside combat only (the merchant is the target).
                break;
            default:
                // AllEnemies and the other untargeted types: null (FoulPotion in combat, ExplosiveAmpoule ...).
                if (potion.IsValidTarget(null))
                {
                    d.Add(Verb.UsePotion, s, slot);
                }
                break;
        }
    }

    private static bool IsHittable(CombatContext info, int index)
    {
        byte v = info.Hittable[index];
        if (v == 0)
        {
            v = s_hooks.IsHittable(info.Creatures[index]) ? (byte)1 : (byte)2; // one hook dispatch per creature per decision (cached listeners)
            info.Hittable[index] = v;
        }
        return v == 1;
    }

    private static int IndexOf(List<Creature> creatures, Creature creature)
    {
        for (int i = 0; i < creatures.Count; i++)
        {
            if (ReferenceEquals(creatures[i], creature))
            {
                return i;
            }
        }
        return -1;
    }

    // -----------------------------------------------------------------------------------------------------
    //  Apply
    // -----------------------------------------------------------------------------------------------------

}
