// The input modules: What all three want to know first.
#nullable disable
using System;

namespace SpireNet.Brain;

/// <summary>Places in <see cref="Facts.Orbs"/>. "Front" is the orb that is evoked next, "last" the one at the other end.</summary>
internal static class OrbSum
{
    internal const int Count = 0, Frost = 1, Lightning = 2, Dark = 3, Plasma = 4, Glass = 5, // how many
        FrostPassive = 6, LightningPassive = 7, DarkEvoke = 8, GlassPassive = 9,             // what they give, added up
        FrontFrost = 10, FrontLightning = 11, FrontDark = 12, FrontPlasma = 13, FrontGlass = 14, FrontEvoke = 15, FrontDarkEvoke = 16, FrontFrostEvoke = 17,
        LastEvoke = 18, Length = 19;
}

/// <summary>
/// What all three input modules want to know first about a question: who acts, how he stands, whose powers, relics, cards and potions the rows are.
/// Read anew for every question, nothing is kept.
/// If nobody acts (the screen of a finished fight, for instance) the player number is 0 and his own numbers are 0, but the relics, orbs and cards
/// of player 0 still count. The network was taught that way, so it stays.
/// </summary>
internal sealed class Facts
{
    private const int NoSeat = 999;

    private readonly int[] _orbIds;                 // frost, lightning, dark, plasma, glass: the order of OrbSum
    private readonly float[] _orbs = new float[OrbSum.Length];
    private byte[] _role = Array.Empty<byte>();
    private RowEncoder _q;

    internal Facts(Func<string, string, int> id)
    {
        _orbIds = new[] { Named(id, "orb", "FROST_ORB"), Named(id, "orb", "LIGHTNING_ORB"), Named(id, "orb", "DARK_ORB"), Named(id, "orb", "PLASMA_ORB"), Named(id, "orb", "GLASS_ORB") };
    }

    /// <summary>Number of the player who acts, 0 if nobody does.</summary>
    internal int Seat { get; private set; }

    internal bool HasSeat { get; private set; }

    /// <summary>Is there a calculation of what the end of this turn brings?</summary>
    internal bool HasTurn { get; private set; }

    // Of the player who acts, exactly as the rows say (below 0 = unknown); 0 if nobody acts
    internal float Hp, MaxHp, Block, Energy, Hand, CardsPlayed, AttacksPlayed, Gold, OrbSlots, PotionSlots, Stars, StarsGained, Arrows, Draw, Exhausted;

    /// <summary>Notes of the melody already played, one bit each: 1, 2, 4.</summary>
    internal int Melody;

    // What the end of the turn brings: damage of the enemies, block gained, damage from own cards and powers, life lost if the turn ended now.
    // Added up over ALL players who have such a row, not only the acting one (the network was taught that way).
    internal float Incoming, EndBlock, EndDamage, LossNow;

    /// <summary>1 = the creature of the player who acts, 2 = a living enemy, 0 = anything else.</summary>
    internal byte Role(int token) => (uint)token < (uint)_q.Tokens ? _role[token] : (byte)0;

    /// <summary>The row a power, a card number or a calculated row belongs to, if that is one of the main rows; -1 otherwise.</summary>
    internal int Owner(int row) => (uint)_q.Rel[3 * row] < (uint)_q.Tokens ? _q.Rel[3 * row] : -1;

    /// <summary>The orbs of the player who acts; places in <see cref="OrbSum"/>.</summary>
    internal ReadOnlySpan<float> Orbs => _orbs;

    /// <summary>A relic the acting player owns and that is not used up.</summary>
    internal bool OwnRelic(int row) => Is(row, Kind.Relic) && At(row, Slot.RelicZone) == Code.Owned && At(row, Slot.RelicSeat) == Seat && (At(row, Slot.RelicFlags) & Code.RelicUsedUp) == 0;

    internal bool InHand(int row) => Is(row, Kind.Card) && At(row, Slot.CardZone) == Code.HandPile && At(row, Slot.CardSeat) == Seat;

    internal bool OwnPotion(int row) => Is(row, Kind.Potion) && At(row, Slot.PotionZone) == Code.Owned && At(row, Slot.PotionSeat) == Seat;

    internal bool UsablePotion(int row) => OwnPotion(row) && (At(row, Slot.PotionFlags) & Code.PotionUsable) != 0;

    /// <summary>
    /// The number of a name, or one that no row can hold if the game no longer has it: rows use 0 and -1 for "none", and a missing name must not match those.
    /// </summary>
    internal static int Named(Func<string, string, int> id, string category, string name) => id(category, name) is > 0 and var n ? n : int.MinValue;

    internal void Read(RowEncoder q)
    {
        _q = q;
        ReadSeats();
        ReadTurn();
        ReadCreatures();
        ReadOrbs();
    }

    private int At(int row, int slot) => _q.Raw[row * RowEncoder.Width + slot];

    private bool Is(int row, int kind) => row < _q.Tokens && _q.Types[row] == kind;

    private void ReadSeats()
    {
        int lowest = NoSeat; // several players may act at the same time; the lowest number speaks for them
        for (int i = 0; i < _q.Tokens; i++)
        {
            if (Is(i, Kind.Seat) && (At(i, Slot.SeatActs) & Code.SeatActs) != 0)
            {
                lowest = Math.Min(lowest, At(i, Slot.SeatNumber));
            }
        }
        HasSeat = lowest < NoSeat;
        Seat = HasSeat ? lowest : 0;
        (Hp, MaxHp, Block, Energy, Hand, CardsPlayed, AttacksPlayed, Gold) = (0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f);
        (OrbSlots, PotionSlots, Stars, StarsGained, Arrows, Draw, Exhausted, Melody) = (0f, 0f, 0f, 0f, 0f, 0f, 0f, 0);
        for (int i = 0; i < _q.Tokens; i++)
        {
            if (!Is(i, Kind.Seat) || (At(i, Slot.SeatActs) & Code.SeatActs) == 0 || At(i, Slot.SeatNumber) != Seat)
            {
                continue;
            }
            Hp = At(i, Slot.SeatHp);
            MaxHp = At(i, Slot.SeatMaxHp);
            Block = At(i, Slot.SeatBlock);
            Energy = At(i, Slot.SeatEnergy);
            Hand = At(i, Slot.SeatHand);
            CardsPlayed = At(i, Slot.SeatCardsPlayed);
            AttacksPlayed = At(i, Slot.SeatAttacksPlayed);
            Gold = At(i, Slot.SeatGold);
            OrbSlots = At(i, Slot.SeatOrbSlots);
            PotionSlots = At(i, Slot.SeatPotionSlots);
            Stars = At(i, Slot.SeatStars);
            StarsGained = At(i, Slot.SeatStarsGained);
            Arrows = At(i, Slot.SeatArrows);
            Draw = At(i, Slot.SeatDraw);
            Exhausted = At(i, Slot.SeatExhausted);
            Melody = At(i, Slot.SeatMelody) & 7;
            break; // a player has one row
        }
    }

    private void ReadTurn()
    {
        HasTurn = false;
        (Incoming, EndBlock, EndDamage, LossNow) = (0f, 0f, 0f, 0f);
        for (int i = _q.Tokens; i < _q.Tokens + _q.Kids; i++)
        {
            if (_q.Types[i] == Kind.Turn && Owner(i) >= 0)
            {
                HasTurn = true;
                Incoming += At(i, Slot.TurnIncoming);
                EndBlock += At(i, Slot.TurnEndBlock);
                EndDamage += At(i, Slot.TurnEndDamage);
                LossNow += At(i, Slot.TurnLossNow);
            }
        }
    }

    private void ReadCreatures()
    {
        if (_role.Length < _q.Tokens)
        {
            _role = new byte[2 * _q.Tokens];
        }
        for (int i = 0; i < _q.Tokens; i++)
        {
            bool creature = Is(i, Kind.Creature);
            int side = creature ? At(i, Slot.CreatureKind) : 0;
            _role[i] = side == Code.Player && At(i, Slot.CreatureSeat) == Seat ? (byte)1 : side == Code.Enemy && At(i, Slot.CreatureAlive) == 1 ? (byte)2 : (byte)0;
        }
    }

    private void ReadOrbs()
    {
        Array.Clear(_orbs);
        int last = -1;
        for (int i = 0; i < _q.Tokens; i++)
        {
            if (OwnOrb(i))
            {
                last = Math.Max(last, At(i, Slot.OrbPosition));
            }
        }
        for (int i = 0; i < _q.Tokens; i++)
        {
            if (!OwnOrb(i))
            {
                continue;
            }
            int place = At(i, Slot.OrbPosition), type = Array.IndexOf(_orbIds, At(i, Slot.OrbId)); // -1: none of the five
            float passive = Math.Max(At(i, Slot.OrbPassive), 0), evoke = Math.Max(At(i, Slot.OrbEvoke), 0);
            bool front = place == 0;
            _orbs[OrbSum.Count]++;
            if (type >= 0)
            {
                _orbs[OrbSum.Frost + type]++;
                _orbs[OrbSum.FrontFrost + type] += front ? 1f : 0f;
            }
            switch (OrbSum.Frost + type)
            {
                case OrbSum.Frost:
                    _orbs[OrbSum.FrostPassive] += passive;
                    _orbs[OrbSum.FrontFrostEvoke] += front ? evoke : 0f;
                    break;
                case OrbSum.Lightning:
                    _orbs[OrbSum.LightningPassive] += passive;
                    break;
                case OrbSum.Dark:
                    _orbs[OrbSum.DarkEvoke] += evoke;
                    _orbs[OrbSum.FrontDarkEvoke] += front ? evoke : 0f;
                    break;
                case OrbSum.Glass:
                    _orbs[OrbSum.GlassPassive] += passive;
                    break;
            }
            _orbs[OrbSum.FrontEvoke] += front ? evoke : 0f;
            _orbs[OrbSum.LastEvoke] += place == last && last >= 0 ? evoke : 0f;
        }
    }

    private bool OwnOrb(int row) => Is(row, Kind.Orb) && At(row, Slot.OrbSeat) == Seat;
}
