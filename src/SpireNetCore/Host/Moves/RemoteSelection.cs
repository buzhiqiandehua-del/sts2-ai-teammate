#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;

namespace SpireHost.Driver.Combat;

/// <summary>
/// The cards a prompt lets the player choose from, worked out from what the entry point of the game was given: which cards
/// fit and in which order the screen shows them.
/// </summary>
public static class RemoteCandidates
{
    /// <summary>The offered cards in the order of the screen. Null = this question shows no list of cards.</summary>
    public static List<CardModel>? Rebuild(SelectionPrompt p)
    {
        CardSelectEntry entry = p.InnerEntry;
        if (entry == CardSelectEntry.SimpleGridForRewards)
        {
            return p.GivenResults?.Select(result => result.Card).ToList();
        }
        IEnumerable<CardModel>? offered = entry switch
        {
            // the question brought its cards along
            CardSelectEntry.ChooseACardScreen or CardSelectEntry.SimpleGrid or CardSelectEntry.DeckForEnchantmentCards => p.GivenCards,
            CardSelectEntry.CombatPileFiltered => p.Pile?.Cards,
            CardSelectEntry.DeckForUpgrade or CardSelectEntry.DeckForTransformation or CardSelectEntry.DeckGeneric => PileType.Deck.GetPile(p.Player).Cards,
            CardSelectEntry.Hand or CardSelectEntry.HandForUpgrade => PileType.Hand.GetPile(p.Player).Cards,
            _ => null,
        };
        if (offered == null)
        {
            return null;
        }
        List<CardModel> list = offered.Where(card => MayBeChosen(entry, p, card)).ToList();
        return InScreenOrder(entry, p, list);
    }

    private static bool MayBeChosen(CardSelectEntry entry, SelectionPrompt p, CardModel card) => entry switch
    {
        CardSelectEntry.DeckForUpgrade or CardSelectEntry.HandForUpgrade => card.IsUpgradable,
        CardSelectEntry.DeckForTransformation => card.IsTransformable && card.Type != CardType.Quest,
        CardSelectEntry.CombatPileFiltered or CardSelectEntry.DeckGeneric or CardSelectEntry.Hand => p.Filter == null || p.Filter(card),
        _ => true,
    };

    private static List<CardModel> InScreenOrder(CardSelectEntry entry, SelectionPrompt p, List<CardModel> list)
    {
        if (entry == CardSelectEntry.CombatPileFiltered && p.Pile!.Type == PileType.Draw)
        {
            // the order of the draw pile is a secret of the game: it is shown sorted
            return list.OrderBy(card => card.Rarity).ThenBy(card => card).ToList();
        }
        if (entry == CardSelectEntry.DeckGeneric && p.SortingOrder != null)
        {
            return list.OrderBy(p.SortingOrder).ToList();
        }
        if (entry == CardSelectEntry.DeckForEnchantmentCards && list.Count > 1)
        {
            List<CardModel> deck = PileType.Deck.GetPile(list[0].Owner).Cards.ToList();
            return list.OrderBy(deck.IndexOf).ToList();
        }
        return list;
    }

    /// <summary>The first position at which the two lists differ; -1 = identical (same instances, same order).</summary>
    public static int FirstDifference(IReadOnlyList<CardModel> rebuilt, IReadOnlyList<CardModel> game)
    {
        int n = Math.Min(rebuilt.Count, game.Count);
        for (int i = 0; i < n; i++)
        {
            if (!ReferenceEquals(rebuilt[i], game[i]))
            {
                return i;
            }
        }
        return rebuilt.Count == game.Count ? -1 : n;
    }

}
