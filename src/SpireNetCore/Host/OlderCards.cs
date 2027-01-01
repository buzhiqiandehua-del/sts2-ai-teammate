#nullable enable
using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;

namespace SpireHost;

/// <summary>
/// v0.111.1 only: the number of hits of a card. In v0.115.0, which the network was taught with, it is printed on every such card under one name, "HitCount". In v0.111.1 it is
/// printed as "Repeat", or it stands only in words on the card ("twice"). The network gets it under the name it knows. Everything else on a card (cost, damage, block, kind)
/// is read from the game itself, so a card that has other numbers in the older version is seen with those.
/// </summary>
public static class OlderCards
{
    public const string HitCount = "HitCount", Repeat = "Repeat", CalculatedHits = "CalculatedHits";

    /// <summary>The number has the name "Repeat" in the older version.</summary>
    private static readonly HashSet<string> Repeats = new(StringComparer.Ordinal)
    {
        "CELESTIAL_MIGHT", "CONFLAGRATION", "EXTERMINATE", "FIGHT_ME", "GUNK_UP", "PECK", "RICOCHET", "SEVEN_STARS", "SOVEREIGN_BLADE", "SPITE", "SWORD_BOOMERANG",
    };

    /// <summary>The number is always two and no number of the card.</summary>
    private static readonly HashSet<string> Twice = new(StringComparer.Ordinal)
    {
        "ASTRAL_PULSE", "DAGGER_SPRAY", "DISMANTLE", "MAUL", "REFRACT", "RIP_AND_TEAR", "THRASH", "TWIN_STRIKE", "UPROAR",
    };

    /// <summary>The printed numbers of a card as v0.115.0 prints them, given those of v0.111.1.</summary>
    public static string[] Printed(string card, string[] names)
    {
        if (Versions.New)
        {
            return names;
        }
        string? more = Repeats.Contains(card) || Twice.Contains(card) ? HitCount : card == "FIEND_FIRE" ? CalculatedHits : null;
        if (more == null)
        {
            return names;
        }
        var all = new List<string>(names);
        int at = Repeats.Contains(card) ? all.IndexOf(Repeat) : -1;
        if (at >= 0)
        {
            all[at] = more;
        }
        else
        {
            all.Insert(Math.Max(0, all.IndexOf("Damage")) + 1, more); // behind the damage, as in v0.115.0
        }
        return all.ToArray();
    }

    /// <summary>The value of a printed number that the older version does not have under this name.</summary>
    public static bool Number(CardModel card, string name, out int shown, out int plain, out int enchanted, out bool upgraded)
    {
        shown = plain = enchanted = 0;
        upgraded = false;
        if (Versions.New)
        {
            return false;
        }
        string id = card.Id.Entry;
        if (name == HitCount && Repeats.Contains(id) && card.DynamicVars.TryGetValue(Repeat, out DynamicVar? r))
        {
            (shown, plain, enchanted, upgraded) = ((int)r.PreviewValue, (int)r.BaseValue, (int)r.EnchantedValue, r.WasJustUpgraded);
            return true;
        }
        if (name == HitCount && Twice.Contains(id))
        {
            shown = plain = enchanted = 2;
            return true;
        }
        if (name == CalculatedHits && card is FiendFire)
        {
            shown = OthersInHand(card);
            return true;
        }
        return false;
    }

    /// <summary>The hits of this card where the older version does not name them "HitCount"; null: it does not have several, or says so in another way.</summary>
    public static int? Hits(CardModel card) => Number(card, HitCount, out _, out int plain, out _, out _) ? plain : null;

    private static int OthersInHand(CardModel card)
    {
        if (CombatManager.Instance?.IsInProgress != true || card.CombatState == null || card.Owner?.PlayerCombatState is not { } state)
        {
            return 0;
        }
        int n = 0;
        foreach (CardModel c in state.Hand.Cards)
        {
            n += ReferenceEquals(c, card) ? 0 : 1;
        }
        return n;
    }
}
