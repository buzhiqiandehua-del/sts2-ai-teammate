#nullable enable
using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers.Models;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

namespace SpireHost.Driver;

/// <summary>
/// The numbers a player sees on cards, creatures and intents, always asked from the game itself. This class contains no
/// arithmetic of the game: every method is one call of a public game method. It is quick because, between
/// <see cref="Begin"/> and <see cref="End"/>, the game's list of listeners is remembered (<see cref="ListenerScope"/>).
/// </summary>
internal sealed class GameNumbers
{
    private readonly ListenerScope _scope = new ListenerScope();

    /// <summary>Holds every listener; used for a single number when nothing is remembered.</summary>
    private readonly ListenerScope _single = new ListenerScope(keepAll: true);

    /// <summary>The game stands still from here to <see cref="End"/>.</summary>
    public void Begin(IRunState? run, ICombatState? combat)
    {
        End();
        _scope.Open(run, combat);
    }

    public void End() => _scope.Close();

    // ---------------------------------------------------------------------------------------------- cards

    public int EnergyCost(CardModel card) => card.EnergyCost.GetWithModifiers(CostModifiers.All);

    public int StarCost(CardModel card) => card.GetStarCostWithModifiers();

    public CardCostColor EnergyColor(CardModel card, ICombatState? combat) => CardCostHelper.GetEnergyCostColor(card, combat);

    public CardCostColor StarColor(CardModel card, ICombatState? combat) => CardCostHelper.GetStarCostColor(card, combat);

    /// <summary>One bit per keyword 1..7. Retain and Sly also count when the card has them only for this turn, as its text shows them.</summary>
    public int KeywordBits(CardModel card)
    {
        IReadOnlySet<CardKeyword> words = card.Keywords;
        int bits = 0;
        foreach (CardKeyword word in words)
        {
            int k = (int)word;
            if (k >= 1 && k <= 7)
            {
                bits |= 1 << (k - 1);
            }
        }
        if (card.HasSingleTurnRetain)
        {
            bits |= 1 << ((int)CardKeyword.Retain - 1);
        }
        if (card.HasSingleTurnSly)
        {
            bits |= 1 << ((int)CardKeyword.Sly - 1);
        }
        return bits;
    }

    public bool CanPlay(CardModel card, out UnplayableReason reason, out AbstractModel? preventer)
    {
        return card.CanPlay(out reason, out preventer);
    }

    /// <summary>Writes the numbers printed on the card, for this target, into <paramref name="set"/>.</summary>
    public void UpdateDynamicVarPreview(CardModel card, CardPreviewMode mode, Creature? target, DynamicVarSet set) => card.UpdateDynamicVarPreview(mode, target, set);

    // ---------------------------------------------------------------------------------------------- creatures and players

    public int MaxEnergy(PlayerCombatState player) => player.MaxEnergy;

    public bool IsHittable(Creature creature)
    {
        return creature.IsHittable;
    }

    public int PoisonDamageNextTurn(PoisonPower poison) => poison.CalculateTotalDamageNextTurn();

    public int SingleDamage(AttackIntent attack, IEnumerable<Creature> targets, Creature owner) => attack.GetSingleDamage(targets, owner);

    // ---------------------------------------------------------------------------------------------- "what if" numbers

    public decimal ModifyDamage(IRunState run, ICombatState? combat, Creature? target, Creature? dealer, decimal damage, ValueProp props, CardModel? card, CardPlay? play, ModifyDamageHookType steps, CardPreviewMode mode)
        => Hook.ModifyDamage(run, combat, target, dealer, damage, props, card, play, steps, mode, out _);

    public decimal ModifyBlock(ICombatState combat, Creature target, decimal block, ValueProp props, CardModel? card, CardPlay? play)
        => Hook.ModifyBlock(combat, target, block, props, card, play, out _);

    public decimal ModifyPowerAmountGiven(ICombatState combat, PowerModel power, Creature giver, decimal amount, Creature? target, CardModel? card)
        => Hook.ModifyPowerAmountGiven(combat, power, giver, amount, target, card, out _);

    public decimal ModifySummonAmount(ICombatState combat, Player summoner, decimal amount, AbstractModel? source)
        => Hook.ModifySummonAmount(combat, summoner, amount, source);

    // ---------------------------------------------------------------------------------------------- the same without bonuses that count once

    // Bonuses for the next card only. The advisor needs the number with and without them: they are gone after one card.
    public const int OnceDmgSkipPhantomBlades = 1 << 0;
    public const int OnceDmgSkipVigor = 1 << 1;
    public const int OnceDmgSkipAim = 1 << 2;
    public const int OnceDmgSkipLethality = 1 << 3;
    public const int OnceDmgSkipPenNib = 1 << 4;
    public const int OnceDmgSkipGigantification = 1 << 5;
    public const int OnceDmgSkipQuietus = 1 << 6;
    public const int OnceBlkSkipStretch = 1 << 8;
    public const int OnceBlkSkipUnmovable = 1 << 9;
    public const int OnceBlkSkipVambrace = 1 << 10;
    public const int OnceBlkSkipPaelsLegion = 1 << 11;

    private static readonly Func<AbstractModel, int, bool> s_isLeftOut = (model, which) => (which & BitOf(model)) != 0;

    private static int BitOf(AbstractModel model) => model switch
    {
        PhantomBladesPower => OnceDmgSkipPhantomBlades,
        VigorPower => OnceDmgSkipVigor,
        LethalityPower => OnceDmgSkipLethality,
        PenNib => OnceDmgSkipPenNib,
        GigantificationPower => OnceDmgSkipGigantification,
        UnmovablePower => OnceBlkSkipUnmovable,
        Vambrace => OnceBlkSkipVambrace,
        PaelsLegion => OnceBlkSkipPaelsLegion,
        _ => Versions.OncePower(model) switch
        {
            Versions.Once.Aim => OnceDmgSkipAim,
            Versions.Once.Quietus => OnceDmgSkipQuietus,
            Versions.Once.Stretch => OnceBlkSkipStretch,
            _ => 0,
        },
    };

    /// <summary>The damage as if the listeners named in <paramref name="without"/> were not there.</summary>
    public decimal ModifyDamageSkipping(IRunState run, ICombatState? combat, Creature? target, Creature? dealer, decimal damage, ValueProp props, CardModel? card, int without)
    {
        ListenerScope scope = ScopeFor(run, combat, without);
        try
        {
            return ModifyDamage(run, combat, target, dealer, damage, props, card, null, ModifyDamageHookType.All, CardPreviewMode.Normal);
        }
        finally
        {
            Leave(scope);
        }
    }

    /// <summary>The block as if the listeners named in <paramref name="without"/> were not there.</summary>
    public decimal ModifyBlockSkipping(ICombatState combat, Creature target, decimal block, ValueProp props, CardModel? card, int without)
    {
        ListenerScope scope = ScopeFor(combat.RunState, combat, without);
        try
        {
            return ModifyBlock(combat, target, block, props, card, null);
        }
        finally
        {
            Leave(scope);
        }
    }

    private ListenerScope ScopeFor(IRunState run, ICombatState? combat, int without)
    {
        ListenerScope scope = _scope;
        if (!scope.IsOpenFor(combat))
        {
            scope = _single;
            scope.Open(run, combat);
        }
        scope.LeaveOut(without, s_isLeftOut);
        return scope;
    }

    private void Leave(ListenerScope scope)
    {
        scope.LeaveNobodyOut();
        if (ReferenceEquals(scope, _single))
        {
            scope.Close();
        }
    }
}
