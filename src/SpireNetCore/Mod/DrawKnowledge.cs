using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Runs;
using SpireHost;
using SpireHost.Driver;
using Known = SpireHost.Driver.DrawPileKnowledgePatches;

namespace SpireCoach;

/// <summary>
/// Which cards every player can know to lie on top or at the bottom of a draw pile (a card put there, a pile looked at).
/// The network was taught with it. The book-keeping itself is in <see cref="Known"/>; here are the places in the game where
/// it looks on, all in one set, and the two promises the running game needs:
///   * nothing the game does may change. A sequence of cards can be lazy: whoever reads it runs its code, and with random
///     numbers inside a second reading could make this game differ from the other players' games. Such a sequence is left
///     alone and what was known so far is forgotten instead ("unknown" is always true);
///   * an error must not reach the game: the book-keeping then switches itself off and everything is unknown.
/// </summary>
internal static class DrawKnowledge
{
    private static bool _installed, _off;
    internal static int Calls, Lazy;
    private static int _mostKnown;

    /// <summary>What an "after" needs from its "before".</summary>
    private struct Kept
    {
        internal bool Called;
        internal Known.DrawOpContext Before;
    }

    internal static void Install(Harmony h)
    {
        if (_installed)
        {
            return;
        }
        _installed = true;
        try
        {
            // the places where cards come into a draw pile, leave it or change in it
            Patch(h, typeof(CardPile), nameof(CardPile.RandomizeOrderInternal), null, nameof(Randomized), typeof(Player), typeof(Rng), Versions.New ? typeof(ICombatState) : typeof(CombatState));
            Patch(h, typeof(Hook), nameof(Hook.ModifyShuffleOrder), nameof(ShuffleBefore), nameof(ShuffleAfter), typeof(ICombatState), typeof(Player), typeof(List<CardModel>), typeof(bool));
            Patch(h, typeof(CardPileCmd), nameof(CardPileCmd.Add), nameof(AddBefore), nameof(AddAfter), typeof(IEnumerable<CardModel>), typeof(CardPile), typeof(CardPilePosition), typeof(AbstractModel), typeof(bool), typeof(bool));
            Patch(h, typeof(CardCmd), nameof(CardCmd.Transform), nameof(TransformBefore), nameof(TransformAfter), typeof(IEnumerable<CardTransformation>), typeof(Rng), typeof(CardPreviewStyle));
            Patch(h, typeof(CardPile), nameof(CardPile.AddInternal), nameof(PileAddBefore), nameof(PileAddAfter), typeof(CardModel), typeof(int), typeof(bool));
            Patch(h, typeof(CardPile), nameof(CardPile.RemoveInternal), nameof(PileRemoveBefore), null, typeof(CardModel), typeof(bool));
            Patch(h, typeof(CardPile), nameof(CardPile.MoveToTopInternal), null, nameof(MovedToTop), typeof(CardModel));
            Patch(h, typeof(CardPile), nameof(CardPile.MoveToBottomInternal), null, nameof(MovedToBottom), typeof(CardModel));
            Patch(h, typeof(CardCmd), nameof(CardCmd.Upgrade), nameof(UpgradeBefore), nameof(UpgradeAfter), typeof(IEnumerable<CardModel>), typeof(CardPreviewStyle));
            Patch(h, typeof(CardCmd), nameof(CardCmd.Preview), nameof(PreviewBefore), null, typeof(CardModel), typeof(float), typeof(CardPreviewStyle));
            // these four only note which operation is running (drawing, playing from the pile, or neither), so that a card that
            // leaves the pile is known to come from its top
            Patch(h, typeof(CardPileCmd), "DrawInternal", nameof(DrawBefore), nameof(MarkAfter), typeof(PlayerChoiceContext), typeof(decimal), typeof(Player), typeof(bool));
            Patch(h, typeof(Hook), nameof(Hook.AfterCardDrawn), nameof(OtherBefore), nameof(MarkAfter), typeof(ICombatState), typeof(PlayerChoiceContext), typeof(CardModel), typeof(bool));
            Patch(h, typeof(CardPileCmd), nameof(CardPileCmd.AutoPlayFromDrawPile), nameof(AutoPlayBefore), nameof(MarkAfter),
                Versions.New ? [typeof(PlayerChoiceContext), typeof(Player), typeof(int), typeof(CardPilePosition), typeof(bool), typeof(Action<CardModel>)]
                    : [typeof(PlayerChoiceContext), typeof(Player), typeof(int), typeof(CardPilePosition), typeof(bool)]);   // v0.111.1 has only this one
            Patch(h, typeof(CardCmd), nameof(CardCmd.AutoPlay), nameof(OtherBefore), nameof(MarkAfter),
                typeof(PlayerChoiceContext), typeof(CardModel), typeof(Creature), typeof(AutoPlayType), typeof(bool), typeof(bool));
        }
        catch (Exception e)
        {
            TurnOff("not installed", e);
        }
    }

    private static void Patch(Harmony h, Type where, string method, string before, string after, params Type[] signature)
    {
        MethodBase target = AccessTools.Method(where, method, signature) ?? throw new MissingMethodException($"{where.Name}.{method} was not found");
        h.Patch(target, before == null ? null : new HarmonyMethod(typeof(DrawKnowledge), before), after == null ? null : new HarmonyMethod(typeof(DrawKnowledge), after));
    }

    private static void DrawBefore(Player player, out Kept __state)
    {
        __state = default;
        if (!_off)
        {
            try
            {
                Known.DrawInternalPrefix(player, out __state.Before);
                __state.Called = true;
            }
            catch (Exception e)
            {
                TurnOff(nameof(DrawBefore), e);
            }
        }
    }

    private static void AutoPlayBefore(Player player, CardPilePosition position, out Kept __state)
    {
        __state = default;
        if (!_off)
        {
            try
            {
                Known.AutoPlayFromDrawPilePrefix(player, position, out __state.Before);
                __state.Called = true;
            }
            catch (Exception e)
            {
                TurnOff(nameof(AutoPlayBefore), e);
            }
        }
    }

    private static void OtherBefore(out Kept __state)
    {
        __state = default;
        if (!_off)
        {
            try
            {
                Known.ClearOpPrefix(out __state.Before);
                __state.Called = true;
            }
            catch (Exception e)
            {
                TurnOff(nameof(OtherBefore), e);
            }
        }
    }

    /// <summary>All of them put the mark back that was there before.</summary>
    private static void MarkAfter(Kept __state)
    {
        if (__state.Called)
        {
            try
            {
                Known.ClearOpPostfix(__state.Before);
            }
            catch (Exception e)
            {
                TurnOff(nameof(MarkAfter), e);
            }
        }
    }

    private static void TurnOff(string what, Exception e)
    {
        _off = true;
        Forget();
        Log.Warn($"[{Entry.Id}] known draw-pile positions are not followed any more ({what}); the advice goes on without them: {e.GetBaseException()}", 1);
    }

    private static void Forget() => RunContext.Current?.DrawKnowledge.Clear();

    private static bool Ready => !_off && RunContext.Current is { } ctx && RunManager.Instance?.State is { } run && ReferenceEquals(run, ctx.Run);

    private static bool IsLazy<T>(IEnumerable<T> s) => s is not null and not ICollection<T> and not IReadOnlyCollection<T>;

    private static void Randomized(CardPile __instance, Player player)
    {
        if (Ready)
        {
            try
            {
                Calls++;
                Known.RandomizeOrderPostfix(__instance, player);
            }
            catch (Exception e)
            {
                TurnOff(nameof(Randomized), e);
            }
        }
    }

    private static void ShuffleBefore(Player player, List<CardModel> cards, bool isInitialShuffle, out Known.ShufflePreState __state)
    {
        __state = null;
        if (Ready)
        {
            try
            {
                Calls++;
                Known.ModifyShuffleOrderPrefix(player, cards, isInitialShuffle, out __state);
            }
            catch (Exception e)
            {
                TurnOff(nameof(ShuffleBefore), e);
            }
        }
    }

    private static void ShuffleAfter(Player player, List<CardModel> cards, bool isInitialShuffle, Known.ShufflePreState __state)
    {
        if (Ready)
        {
            try
            {
                Calls++;
                Known.ModifyShuffleOrderPostfix(player, cards, isInitialShuffle, __state);
            }
            catch (Exception e)
            {
                TurnOff(nameof(ShuffleAfter), e);
            }
        }
    }

    private static void AddBefore(IEnumerable<CardModel> cards, CardPile newPile, CardPilePosition position, bool skipVisuals, out Kept __state)
    {
        __state = default;
        if (!Ready)
        {
            return;
        }
        if (newPile?.Type == PileType.Draw && IsLazy(cards))
        {
            Lazy++;
            Forget();
            return;
        }
        try
        {
            Calls++;
            __state.Called = true;
            Known.CmdAddPrefix(cards, newPile, position, skipVisuals, out __state.Before);
        }
        catch (Exception e)
        {
            TurnOff(nameof(AddBefore), e);
        }
    }

    private static void AddAfter(Kept __state)
    {
        if (__state.Called)
        {
            try
            {
                Known.CmdAddPostfix(__state.Before);
            }
            catch (Exception e)
            {
                TurnOff(nameof(AddAfter), e);
            }
        }
    }

    private static void TransformBefore(IEnumerable<CardTransformation> transformations, out Kept __state)
    {
        __state = default;
        if (!Ready)
        {
            return;
        }
        if (IsLazy(transformations))
        {
            Lazy++;
            if (CombatManager.Instance?.IsInProgress == true)
            {
                Forget();
            }
            return;
        }
        try
        {
            Calls++;
            __state.Called = true;
            Known.TransformPrefix(transformations, out __state.Before);
        }
        catch (Exception e)
        {
            TurnOff(nameof(TransformBefore), e);
        }
    }

    private static void TransformAfter(Kept __state)
    {
        if (__state.Called)
        {
            try
            {
                Known.TransformPostfix(__state.Before);
            }
            catch (Exception e)
            {
                TurnOff(nameof(TransformAfter), e);
            }
        }
    }

    private static void PileAddBefore(CardPile __instance, out int __state) => __state = __instance.Type == PileType.Draw ? __instance.Cards.Count : 0;

    private static void PileAddAfter(CardPile __instance, CardModel card, int index, int __state)
    {
        if (__instance.Type == PileType.Draw && Ready)
        {
            try
            {
                Calls++;
                Known.PileAddPostfix(__instance, card, index, __state);
            }
            catch (Exception e)
            {
                TurnOff(nameof(PileAddAfter), e);
            }
        }
    }

    private static void PileRemoveBefore(CardPile __instance, CardModel card)
    {
        if (__instance.Type == PileType.Draw && Ready)
        {
            try
            {
                Calls++;
                Known.PileRemovePrefix(__instance, card);
            }
            catch (Exception e)
            {
                TurnOff(nameof(PileRemoveBefore), e);
            }
        }
    }

    private static void MovedToTop(CardPile __instance, CardModel card)
    {
        if (Ready)
        {
            try
            {
                Calls++;
                Known.MoveToTopPostfix(__instance, card);
            }
            catch (Exception e)
            {
                TurnOff(nameof(MovedToTop), e);
            }
        }
    }

    private static void MovedToBottom(CardPile __instance, CardModel card)
    {
        if (Ready)
        {
            try
            {
                Calls++;
                Known.MoveToBottomPostfix(__instance, card);
            }
            catch (Exception e)
            {
                TurnOff(nameof(MovedToBottom), e);
            }
        }
    }

    private static void UpgradeBefore(IEnumerable<CardModel> cards, out List<Known.UpgradeSnapshot> __state)
    {
        __state = null;
        if (!Ready || CombatManager.Instance?.IsInProgress != true)
        {
            return;
        }
        if (IsLazy(cards))
        {
            Lazy++;
            Forget();
            return;
        }
        try
        {
            Calls++;
            Known.UpgradePrefix(cards, out __state);
        }
        catch (Exception e)
        {
            TurnOff(nameof(UpgradeBefore), e);
        }
    }

    private static void UpgradeAfter(List<Known.UpgradeSnapshot> __state)
    {
        if (__state != null && Ready)
        {
            try
            {
                Calls++;
                Known.UpgradePostfix(__state);
            }
            catch (Exception e)
            {
                TurnOff(nameof(UpgradeAfter), e);
            }
        }
    }

    private static void PreviewBefore(CardModel card)
    {
        if (card?.Pile?.Type == PileType.Draw && Ready)
        {
            try
            {
                Calls++;
                Known.PreviewPrefix(card);
            }
            catch (Exception e)
            {
                TurnOff(nameof(PreviewBefore), e);
            }
        }
    }

    /// <summary>For the statistics line: how many cards are known now, and whether each lies where it should.</summary>
    internal static string Stats()
    {
        int known = 0, wrong = 0;
        if (Ready)
        {
            foreach (Player p in RunContext.Current!.Run.Players)
            {
                PlayerDrawKnowledge k = RunContext.Current.DrawKnowledge.TryGet(p);
                IReadOnlyList<CardModel> live = p.PlayerCombatState?.DrawPile.Cards;
                if (k == null || live == null)
                {
                    continue;
                }
                for (int i = 0; i < k.Top.Count; i++)
                {
                    known++;
                    wrong += i < live.Count && ReferenceEquals(live[i], k.Top[i].Card) ? 0 : 1;
                }
                for (int i = 0; i < k.Bottom.Count; i++)
                {
                    known++;
                    int at = live.Count - k.Bottom.Count + i;
                    wrong += at >= 0 && at < live.Count && ReferenceEquals(live[at], k.Bottom[i].Card) ? 0 : 1;
                }
            }
        }
        _mostKnown = Math.Max(_mostKnown, known);
        return $"draw pile: known {known} (most {_mostKnown}), wrong {wrong}, calls {Calls}, left alone {Lazy}, violations {DrawPileKnowledge.InvariantViolations}{(_off ? ", OFF" : "")}";
    }
}
