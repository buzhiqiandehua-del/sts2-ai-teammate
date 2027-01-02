#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

namespace SpireHost;

/// <summary>
/// One DLL for two versions of the game. It is compiled against v0.115.0. Everything of the game that v0.111.1 does not have, or has with other parameters, is used in this class
/// (and in <c>NewStorage</c>) and nowhere else, and each use stands in a method of its own that is not inlined: .NET looks a name of the game up when it compiles the method in which
/// the name stands, so a method that is never called on v0.111.1 may name what is not there. On v0.115.0 every method here does what the code did before.
/// </summary>
public static class Versions
{
    public const string Older = "v0.111.1";
    public const string Newer = "v0.115.0";

    /// <summary>The members of v0.115.0 are there. Asked of the game's library itself, not of its version text.</summary>
    public static readonly bool New = typeof(CardModel).Assembly.GetType("MegaCrit.Sts2.Core.Entities.FoolArrows.ArrowSlot") != null;

    private const MethodImplOptions Apart = MethodImplOptions.NoInlining;

    // ------------------------------------------------------------------------------------------------------------- the Fool, his arrows and melodies

    /// <summary>Free and all places for arrows. Nobody has any before v0.115.0.</summary>
    public static (int All, int Free) Arrows(PlayerCombatState pcs) => New ? ArrowsN(pcs) : (0, 0);

    [MethodImpl(Apart)]
    private static (int, int) ArrowsN(PlayerCombatState pcs)
    {
        int all = 0, free = 0;
        foreach (var a in pcs._arrows)
        {
            all++;
            if (a.IsAvailable)
            {
                free++;
            }
        }
        return (all, free);
    }

    /// <summary>The state of the arrow in this place.</summary>
    [MethodImpl(Apart)]
    public static int ArrowStatus(PlayerCombatState pcs, int slot) => (int)pcs._arrows[slot].Status;

    /// <summary>The list of the game's values with this name that only the newer version has; null: it is not there.</summary>
    public static Type? ArrowStatusType => New ? ArrowStatusTypeN() : null;

    [MethodImpl(Apart)]
    private static Type ArrowStatusTypeN() => typeof(MegaCrit.Sts2.Core.Entities.FoolArrows.ArrowStatus);

    public static bool HasAnyArrows(Player p) => New && HasAnyArrowsN(p);

    [MethodImpl(Apart)]
    private static bool HasAnyArrowsN(Player p) => ArrowCmd.PlayerHasAnyArrows(p);

    public static bool HasWah(Player p) => New && HasWahN(p);

    [MethodImpl(Apart)]
    private static bool HasWahN(Player p) => MelodyCmd.HasWahMelody(p);

    public static bool HasCho(Player p) => New && HasChoN(p);

    [MethodImpl(Apart)]
    private static bool HasChoN(Player p) => MelodyCmd.HasChoMelody(p);

    public static bool HasKi(Player p) => New && HasKiN(p);

    [MethodImpl(Apart)]
    private static bool HasKiN(Player p) => MelodyCmd.HasKiMelody(p);

    /// <summary>How many arrows of <paramref name="from"/> this power holds; -1: it is another power.</summary>
    public static int StuckArrows(PowerModel power, Creature from) => New ? StuckArrowsN(power, from) : -1;

    [MethodImpl(Apart)]
    private static int StuckArrowsN(PowerModel power, Creature from) => power is ImpaledPower i && ReferenceEquals(i.Applier, from) ? i.Arrows.Count : -1;

    // ------------------------------------------------------------------------------------------------------------- cards, powers, relics, potions, events of v0.115.0

    public static bool IsTheMoon(CardModel? c) => New && IsTheMoonN(c);

    [MethodImpl(Apart)]
    private static bool IsTheMoonN(CardModel? c) => c is TheMoon;

    public static bool IsChoLimbs(CardModel? c) => New && IsChoLimbsN(c);

    [MethodImpl(Apart)]
    private static bool IsChoLimbsN(CardModel? c) => c is ChoLimbs;

    public static bool IsChoFirm(CardModel? c) => New && IsChoFirmN(c);

    [MethodImpl(Apart)]
    private static bool IsChoFirmN(CardModel? c) => c is ChoFirm;

    public static bool IsChoKi(CardModel? c) => New && IsChoKiN(c);

    [MethodImpl(Apart)]
    private static bool IsChoKiN(CardModel? c) => c is ChoKi;

    public static bool IsWahBlast(CardModel? c) => New && IsWahBlastN(c);

    [MethodImpl(Apart)]
    private static bool IsWahBlastN(CardModel? c) => c is WahBlast;

    public static bool IsJudgement(CardModel? c) => New && IsJudgementN(c);

    [MethodImpl(Apart)]
    private static bool IsJudgementN(CardModel? c) => c is Judgement;

    public static bool IsBounce(CardModel? c) => New && IsBounceN(c);

    [MethodImpl(Apart)]
    private static bool IsBounceN(CardModel? c) => c is Bounce;

    /// <summary>A nail, which only hurts an enemy with an arrow in it, and this one has none.</summary>
    public static bool IsNailWithoutArrow(CardModel? c, Creature foe) => New && IsNailWithoutArrowN(c, foe);

    [MethodImpl(Apart)]
    private static bool IsNailWithoutArrowN(CardModel? c, Creature foe) => c is Nail && !ArrowCmd.CreatureIsImpaledByArrow(foe);

    /// <summary>Memento Mori finds the enemy with the least HP by itself. In the older version the player chooses the enemy, as with any other attack.</summary>
    public static bool IsMementoMori(CardModel? c) => New && c is MementoMori;

    public static bool EnchantmentGainsBlock(EnchantmentModel? e) => New && e != null && EnchantmentGainsBlockN(e);

    [MethodImpl(Apart)]
    private static bool EnchantmentGainsBlockN(EnchantmentModel e) => e.GainsBlock;

    public enum Once { None, Aim, Quietus, Stretch }

    public static Once OncePower(AbstractModel m) => New ? OncePowerN(m) : Once.None;

    [MethodImpl(Apart)]
    private static Once OncePowerN(AbstractModel m) => m switch
    {
        AimPower => Once.Aim,
        QuietusPower => Once.Quietus,
        StretchPower => Once.Stretch,
        _ => Once.None,
    };

    public static int Explosive(Creature c) => New ? ExplosiveN(c) : 0;

    [MethodImpl(Apart)]
    private static int ExplosiveN(Creature c) => c.GetPowerAmount<ExplosivePower>();

    /// <summary>The amount of this power if it hits all enemies at the start of the turn; 0: it is another power.</summary>
    public static int GodByrd(PowerModel p) => New ? GodByrdN(p) : 0;

    [MethodImpl(Apart)]
    private static int GodByrdN(PowerModel p) => p is GodByrdPower g ? g.Amount : 0;

    /// <summary>The conductor's baton that has not worked in this fight yet.</summary>
    public static bool FreshBaton(RelicModel r) => New && FreshBatonN(r);

    [MethodImpl(Apart)]
    private static bool FreshBatonN(RelicModel r) => r is ConductorsBaton b && b._triggeredCompletions.Count == 0;

    public static bool IsObsidianVice(RelicModel r) => New && IsObsidianViceN(r);

    [MethodImpl(Apart)]
    private static bool IsObsidianViceN(RelicModel r) => r is ObsidianVice;

    public static bool IsPrecision(PotionModel p) => New && IsPrecisionN(p);

    [MethodImpl(Apart)]
    private static bool IsPrecisionN(PotionModel p) => p is PrecisionPotion;

    public static bool IsEuphoria(PotionModel p) => New && IsEuphoriaN(p);

    [MethodImpl(Apart)]
    private static bool IsEuphoriaN(PotionModel p) => p is CrystallineEuphoria;

    public static bool IsWuppyInTrouble(EventModel? e) => New && IsWuppyInTroubleN(e);

    [MethodImpl(Apart)]
    private static bool IsWuppyInTroubleN(EventModel? e) => e is WuppyInTrouble;

    public static bool IsThermae(EventModel? e) => New && IsThermaeN(e);

    [MethodImpl(Apart)]
    private static bool IsThermaeN(EventModel? e) => e is ThermaeNonupeipe;

    [MethodImpl(Apart)]
    public static RelicModel? ThermaeDrink(EventModel e) => ((ThermaeNonupeipe)e)._drinkRelic;

    public static bool IsUpgradeReward(Reward? r) => New && IsUpgradeRewardN(r);

    [MethodImpl(Apart)]
    private static bool IsUpgradeRewardN(Reward? r) => r is CardUpgradeReward;

    // ------------------------------------------------------------------------------------------------------------- the dread mode

    /// <summary>A custom run of the older version is an ordinary run for the network, which does not know the word.</summary>
    public static string? NameOf(string list, string? name) => !New && list == "enum:GameMode" && name == "Custom" ? "Standard" : name;

    /// <summary>The number 3 means a custom run in the older version.</summary>
    public static bool IsDread(IRunState run) => New && run.GameMode == GameMode.Dread;

    /// <summary>The name of the dominion's class; null: there is none.</summary>
    public static string? Dominion(RunState run) => New ? DominionN(run) : null;

    [MethodImpl(Apart)]
    private static string? DominionN(RunState run) => run.Dominion?.GetType().Name;

    public static string? Dominion(CombatState? fight) => New && fight != null ? DominionN(fight) : null;

    [MethodImpl(Apart)]
    private static string? DominionN(CombatState fight) => fight.Dominion?.GetType().Name;

    // ------------------------------------------------------------------------------------------------------------- what the older version does in another way

    /// <summary>The number of hits is written on the card as such, and other things may change it.</summary>
    public static bool IsHitCount(MegaCrit.Sts2.Core.Localization.DynamicVars.DynamicVar v) => New && IsHitCountN(v);

    [MethodImpl(Apart)]
    private static bool IsHitCountN(MegaCrit.Sts2.Core.Localization.DynamicVars.DynamicVar v) =>
        v is MegaCrit.Sts2.Core.Localization.DynamicVars.HitCountVar or MegaCrit.Sts2.Core.Localization.DynamicVars.CalculatedHitCountVar;

    private static readonly Action<CardModel>? s_upgradeOld = New ? null : typeof(CardModel).GetMethod("UpgradeInternal", Type.EmptyTypes)!.CreateDelegate<Action<CardModel>>();

    public static void Upgrade(CardModel card)
    {
        if (New)
        {
            UpgradeN(card);
        }
        else
        {
            s_upgradeOld!(card);
        }
    }

    [MethodImpl(Apart)]
    private static void UpgradeN(CardModel card) => card.UpgradeInternal();

    /// <summary>What a hit of this size does to the creature and, in front of it, to its pet; nothing happens to them.</summary>
    public static List<DamageResult> PreviewDamage(IRunState run, ICombatState? fight, Creature target, decimal damage, ValueProp props, Creature? dealer, CardModel? card) =>
        New ? PreviewDamageN(run, fight, target, damage, props, dealer, card) : PreviewDamageOld(run, fight, target, damage, props, dealer, card);

    [MethodImpl(Apart)]
    private static List<DamageResult> PreviewDamageN(IRunState run, ICombatState? fight, Creature target, decimal damage, ValueProp props, Creature? dealer, CardModel? card) =>
        CreatureCmd.GetDamageResultsPreview(run, fight, target, damage, props, dealer, card, DamagePreviewTiming.Immediate);

    private delegate decimal HpLossOld(IRunState run, ICombatState? fight, Creature target, decimal amount, ValueProp props, Creature? dealer, CardModel? card, HpLossHookPhase phases, out IEnumerable<AbstractModel> by);

    private static readonly HpLossOld? s_hpLossOld = New ? null : typeof(Hook).GetMethod("ModifyHpLost",
        new[] { typeof(IRunState), typeof(ICombatState), typeof(Creature), typeof(decimal), typeof(ValueProp), typeof(Creature), typeof(CardModel), typeof(HpLossHookPhase), typeof(IEnumerable<AbstractModel>).MakeByRefType() })!
        .CreateDelegate<HpLossOld>();

    // the numbers of these two values in the older version; the compiler would write those of the newer one
    private const HpLossHookPhase BeforeOstyOld = (HpLossHookPhase)1;
    private const HpLossHookPhase AfterOstyOld = (HpLossHookPhase)2;

    /// <summary>v0.111.1 has no preview of a hit. The steps are those of its CreatureCmd.Damage, without doing anything to anybody.</summary>
    private static List<DamageResult> PreviewDamageOld(IRunState run, ICombatState? fight, Creature target, decimal damage, ValueProp props, Creature? dealer, CardModel? card)
    {
        Creature blocker = target.PetOwner?.Creature ?? target;
        decimal blocked = props.HasFlag(ValueProp.Unblockable) ? 0m : Math.Min(blocker.Block, damage);
        decimal through = s_hpLossOld!(run, fight, target, Math.Max(damage - blocked, 0m), props, dealer, card, BeforeOstyOld, out _);
        Creature hit = fight == null ? target : Hook.ModifyUnblockedDamageTarget(fight, target, through, props, dealer);
        through = s_hpLossOld(run, fight, hit, through, props, dealer, card, AfterOstyOld, out _);
        if (ReferenceEquals(hit, target))
        {
            return new List<DamageResult>(1) { Lost(target, through, props, blocked) };
        }
        DamageResult first = Lost(hit, through, props, 0m);
        decimal rest = s_hpLossOld(run, fight, target, first.OverkillDamage, props, dealer, card, AfterOstyOld, out _);
        return new List<DamageResult>(2) { first, Lost(target, Math.Max(rest, 0m), props, blocked) };
    }

    private static DamageResult Lost(Creature c, decimal amount, ValueProp props, decimal blocked)
    {
        int hp = c.CurrentHp, loss = (int)Math.Clamp(amount, 0m, 999999999m);
        bool dead = hp > 0 && amount >= hp;
        return new DamageResult(c, props) { BlockedDamage = (int)blocked, UnblockedDamage = hp - Math.Max(hp - loss, 0), WasTargetKilled = dead, OverkillDamage = dead ? Math.Max(loss - hp, 0) : 0 };
    }

    private static readonly Func<MerchantRoom, List<MerchantInventory>>? s_inventoriesOld =
        New ? null : typeof(MerchantRoom).GetProperty("Inventories")!.GetMethod!.CreateDelegate<Func<MerchantRoom, List<MerchantInventory>>>();

    /// <summary>What this player can buy in the shop the players are in; null: they are in none.</summary>
    public static MerchantInventory? ShopOf(RunManager? rm, Player p)
    {
        if (New)
        {
            return ShopOfN(rm, p);
        }
        if (rm?.State?.CurrentRoom is MerchantRoom room)
        {
            foreach (MerchantInventory inv in s_inventoriesOld!(room))
            {
                if (ReferenceEquals(inv.Player, p))
                {
                    return inv;
                }
            }
        }
        return null;
    }

    [MethodImpl(Apart)]
    private static MerchantInventory? ShopOfN(RunManager? rm, Player p) => rm?.MerchantSynchronizer?.GetInventoryFor(p);

    /// <summary>Everything in the shop, in the game's own order.</summary>
    public static List<MerchantEntry> Entries(MerchantInventory inv)
    {
        if (New)
        {
            return EntriesN(inv);
        }
        var all = new List<MerchantEntry>();
        all.AddRange(inv.CardEntries);
        all.AddRange(inv.RelicEntries);
        all.AddRange(inv.PotionEntries);
        if (inv.CardRemovalEntry != null)
        {
            all.Add(inv.CardRemovalEntry);
        }
        return all;
    }

    [MethodImpl(Apart)]
    private static List<MerchantEntry> EntriesN(MerchantInventory inv) => inv.AllEntries;

    /// <summary>A purchase is being carried out. The older version does not say so.</summary>
    public static bool Buying(MerchantInventory inv) => New && BuyingN(inv);

    [MethodImpl(Apart)]
    private static bool BuyingN(MerchantInventory inv) => inv._purchaseInFlight;

    /// <summary>All have voted for the next place on the map, or are on the way there. In the older version the votes themselves say it: they stay until the next place is reached.</summary>
    public static bool MapClosed(MapSelectionSynchronizer ms) => New && MapClosedN(ms);

    [MethodImpl(Apart)]
    private static bool MapClosedN(MapSelectionSynchronizer ms) => ms._votingClosed || ms._isMoving;

    /// <summary>The round of a chest with more than one; always 0 in the older version.</summary>
    public static int ChestRound(TreasureRoomRelicSynchronizer t) => New ? ChestRoundN(t) : 0;

    [MethodImpl(Apart)]
    private static int ChestRoundN(TreasureRoomRelicSynchronizer t) => t._currentRound;

    /// <summary>No potion can be used now, because the players change rooms or a fight begins. The buttons of the older version do not ask that.</summary>
    public static bool PotionsLocked(RunManager rm) => New && PotionsLockedN(rm);

    [MethodImpl(Apart)]
    private static bool PotionsLockedN(RunManager rm) => rm.IsPotionUseLocked;

    public static bool CanTakeBackEndTurn(CombatManager cm, Player p) => New ? CanTakeBackEndTurnN(cm, p) : !p.Creature.IsDead;

    [MethodImpl(Apart)]
    private static bool CanTakeBackEndTurnN(CombatManager cm, Player p) => cm.CanUnEndTurn(p);

    /// <summary>A choice of another player in this context gets a context of its own. The older version always makes one.</summary>
    public static bool HasActionType(PlayerChoiceContext c) => !New || HasActionTypeN(c);

    [MethodImpl(Apart)]
    private static bool HasActionTypeN(PlayerChoiceContext c) => c.GameActionType.HasValue;
}
