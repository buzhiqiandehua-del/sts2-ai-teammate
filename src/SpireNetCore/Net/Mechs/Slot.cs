// The input modules: Names for the numbers in the rows.
#nullable disable
using System;
using System.IO;

namespace SpireNet.Brain;

/// <summary>What a row of the question describes. The numbers are fixed by the format the network was taught with.</summary>
internal static class Kind
{
    internal const int Global = 1, Seat = 3, Card = 4, Creature = 5, Relic = 6, Potion = 7, Orb = 8, Arrow = 9, MapNode = 10, Option = 11,
        Power = 13, Var = 16, Forecast = 20, Turn = 21;
}

/// <summary>Numbers with a meaning inside the rows: piles, sides, single bits of the flags.</summary>
internal static class Code
{
    internal const int HandPile = 1;                                        // card: which pile it lies in
    internal const int Owned = 1, Offered = 2;                              // relic, potion: in the bag of a player, or on the screen to be taken
    internal const int Player = 1, Pet = 2, Enemy = 3;                      // creature
    internal const int PotionTable = 7;                                     // option: the thing it is about is a potion
    // single bits
    internal const int SeatActs = 1, RelicUsedUp = 1, PotionUsable = 1, CardCanPlay = 1, VarFromEnchantment = 4;
}

/// <summary>
/// Where a value stands among the 32 numbers of a row. Written out as constants because the loops of the three modules read better that way;
/// <see cref="Check"/> compares every one with the settings of the network file, so a changed row format stops the program instead of
/// giving wrong advice in silence.
/// </summary>
internal static class Slot
{
    internal const int GlobalKind = 0;

    internal const int SeatNumber = 0, SeatHp = 4, SeatMaxHp = 5, SeatBlock = 6, SeatGold = 7, SeatPotionSlots = 8, SeatEnergy = 9, SeatStars = 11,
        SeatOrbSlots = 12, SeatHand = 13, SeatDraw = 14, SeatExhausted = 16, SeatArrows = 21, SeatMelody = 22, SeatCardsPlayed = 23,
        SeatAttacksPlayed = 24, SeatStarsGained = 29, SeatActs = 31;

    internal const int CardZone = 0, CardSeat = 1, CardId = 3, CardUpgrade = 10, CardKeywords = 14, CardReplay = 17, CardHandFlags = 18;

    internal const int CreatureKind = 0, CreatureSeat = 1, CreatureHp = 5, CreatureMaxHp = 6, CreatureBlock = 7, CreatureAlive = 8,
        CreatureHittable = 9, CreaturePoisonNext = 10, CreatureModel = 13;

    internal const int RelicSeat = 0, RelicZone = 1, RelicId = 2, RelicStatus = 3, RelicCounter = 5, RelicFlags = 6;

    internal const int PotionSeat = 0, PotionZone = 1, PotionId = 3, PotionFlags = 4;

    internal const int OrbSeat = 0, OrbPosition = 1, OrbId = 2, OrbPassive = 3, OrbEvoke = 4;

    internal const int ArrowSeat = 0, ArrowStatus = 2;

    internal const int MapType = 1, MapState = 2, MapFlags = 5;

    internal const int OptionKind = 0, OptionFlags = 4, OptionPrice = 5, OptionTable = 7, OptionKey = 8;

    internal const int PowerId = 0, PowerAmount = 3;

    internal const int VarId = 0, VarShown = 2, VarFlags = 5, VarTarget = 6;

    internal const int ForecastHits = 2, ForecastDamage = 4, ForecastAhead = 9, ForecastChance = 11;

    internal const int TurnLossNow = 0, TurnIncoming = 2, TurnEndBlock = 5, TurnEndDamage = 6;

    /// <summary>Throws if the network was taught with rows of another shape. Settings: "kind.(kind)" and "slot.(kind).(column)", names as in training.</summary>
    internal static void Check(NetFile f)
    {
        (string Name, int Here)[] all =
        {
            ("kind.global", Kind.Global), ("kind.seat", Kind.Seat), ("kind.card", Kind.Card), ("kind.creature", Kind.Creature), ("kind.relic", Kind.Relic),
            ("kind.potion", Kind.Potion), ("kind.orb", Kind.Orb), ("kind.arrow", Kind.Arrow), ("kind.map_node", Kind.MapNode), ("kind.option", Kind.Option),
            ("kind.power", Kind.Power), ("kind.var", Kind.Var), ("kind.forecast", Kind.Forecast), ("kind.turn", Kind.Turn),
            ("global.kind", GlobalKind),
            ("seat.seat", SeatNumber), ("seat.hp", SeatHp), ("seat.max_hp", SeatMaxHp), ("seat.block", SeatBlock), ("seat.gold", SeatGold),
            ("seat.potion_slots", SeatPotionSlots), ("seat.energy", SeatEnergy), ("seat.stars", SeatStars), ("seat.orb_capacity", SeatOrbSlots),
            ("seat.hand_count", SeatHand), ("seat.draw_count", SeatDraw), ("seat.exhaust_count", SeatExhausted), ("seat.arrows_available", SeatArrows),
            ("seat.melody_bits", SeatMelody), ("seat.cards_played_turn", SeatCardsPlayed), ("seat.attacks_played_turn", SeatAttacksPlayed),
            ("seat.stars_gained_turn", SeatStarsGained), ("seat.acts", SeatActs),
            ("card.zone", CardZone), ("card.seat", CardSeat), ("card.card_id", CardId), ("card.upgrade_level", CardUpgrade), ("card.keyword_bits", CardKeywords),
            ("card.replay_count", CardReplay), ("card.hand_flags", CardHandFlags),
            ("creature.kind", CreatureKind), ("creature.seat", CreatureSeat), ("creature.hp", CreatureHp), ("creature.max_hp", CreatureMaxHp),
            ("creature.block", CreatureBlock), ("creature.alive", CreatureAlive), ("creature.hittable", CreatureHittable),
            ("creature.poison_next_turn", CreaturePoisonNext), ("creature.model", CreatureModel),
            ("relic.seat", RelicSeat), ("relic.zone", RelicZone), ("relic.relic_id", RelicId), ("relic.status", RelicStatus), ("relic.counter", RelicCounter),
            ("relic.flags", RelicFlags),
            ("potion.seat", PotionSeat), ("potion.zone", PotionZone), ("potion.potion_id", PotionId), ("potion.flags", PotionFlags),
            ("orb.seat", OrbSeat), ("orb.pos", OrbPosition), ("orb.orb_id", OrbId), ("orb.passive", OrbPassive), ("orb.evoke", OrbEvoke),
            ("arrow.seat", ArrowSeat), ("arrow.status", ArrowStatus),
            ("map_node.point_type", MapType), ("map_node.state", MapState), ("map_node.flags", MapFlags),
            ("option.kind", OptionKind), ("option.flags", OptionFlags), ("option.price", OptionPrice), ("option.ref_table", OptionTable), ("option.key", OptionKey),
            ("power.power_id", PowerId), ("power.amount", PowerAmount),
            ("var.var_id", VarId), ("var.shown", VarShown), ("var.flags", VarFlags), ("var.target_row", VarTarget),
            ("forecast.hits", ForecastHits), ("forecast.dmg_seat0", ForecastDamage), ("forecast.ahead", ForecastAhead), ("forecast.prob", ForecastChance),
            ("turn.hp_loss_now", TurnLossNow), ("turn.incoming", TurnIncoming), ("turn.end_block", TurnEndBlock), ("turn.end_dmg", TurnEndDamage),
        };
        foreach ((string name, int here) in all)
        {
            if (f.Int(name.StartsWith("kind.", StringComparison.Ordinal) ? name : "slot." + name) != here)
            {
                throw new InvalidDataException($"the network was taught with other rows: {name} is not at place {here}");
            }
        }
    }
}
