using System;

namespace SpireNet.Brain;

/// <summary>
/// What a player works out in his head before he moves: which powers matter now, what the enemies will do in the next two turns, what lies ahead on the map,
/// what an event or the shop offers and whether he can pay for it.
/// Fills columns 161 to 261 of powers, places on the map, options and forecasts, and sums 99 to 146 of the question.
/// </summary>
internal sealed class TacticalMech
{
    private const int Powers = 448, PowerTags = 20, Events = 384, EventTags = 20; // rows and columns of the tag tables in the network file

    // Columns of a power. Behind its tags: is the amount 0, 1, 2 or below 0; who has it; then one column per amount from -4 to 16, with one more at each end
    private const int PowerAt = 161, AmountIsZero = 181, AmountIsOne = 182, AmountIsTwo = 183, AmountIsNegative = 184, PowerOnMe = 185, PowerOnEnemy = 186, AmountAt = 187;
    private const int LowestAmount = -4, HighestAmount = 16;

    private const int PlaceAt = 210; // 16 columns of a place on the map

    // Columns of an option
    private const int EventAt = 226, ShopEntry = 246, CanPay = 247, GoldLeft = 248, ShareOfGold = 249, CanStillRemoveCard = 250, OnSale = 251, MawBankWorks = 252, FoulPotionReady = 253;
    private const int EventOption = 1, ShopOption = 4;    // kinds of options
    private const int OnSaleFlag = 4, StockedFlag = 8;    // bits of their flags
    private const float PriceOfRemoval = 75f;

    // Columns of a forecast (an attack an enemy may make in one of the next turns)
    private const int ExpectedDamage = 254, FullDamage = 255, Chance = 256, SeveralHits = 257, NextTurn = 258, TurnAfter = 259, ExpectedIsHigh = 260, FullIsHigh = 261;

    // Kinds of questions
    private const int CardReward = 5, Shop = 7, Rest = 8;

    private const int SlyKeyword = 1 << 5; // bit of the keyword "Sly" on a card

    // Sums 99 to 146: 23 powers, poison, 6 of the forecast, 4 of the map, 14 others
    private const int FirstSum = 99, PoisonSum = FirstSum + 23, ForecastSums = PoisonSum + 1, MapSums = ForecastSums + 6, OtherSums = MapSums + 4;

    // Tags of powers used here by name; the table comes from the texts of the powers
    private const int ReplaysCards = 2, FreeCards = 3, LimitsCards = 4, EveryFewCards = 5, CountsDown = 6, KeepsBlock = 8, HurtsAttackers = 9, ComesBack = 10, WithOrbs = 13, WithExhaust = 14;

    private enum When
    {
        OnMe,
        LastOnMe,        // on the acting player, amount 1: the last use or the last turn
        OnEnemy,
        LastOnEnemy,
        UsedUpOnEnemy,   // on an enemy, amount 0 or below
    }

    private readonly float[] _powerTags, _eventTags;
    private readonly int _firstEvent; // where the options of events begin among all names of options
    private readonly bool[] _asked;   // powers x sums 99 to 121: does this power count for that sum?
    private readonly When[] _when;    // and in which state

    private readonly int _intangible, _buffer, _slippery, _hardToKill, _hardenedShell;                                    // powers
    private readonly int _mawBank, _paelsWing, _goldCables, _regalPillow, _stoneHumidifier, _dreamCatcher, _tinyMailbox; // relics
    private readonly int _foulPotion, _shiv;
    private readonly MapWalk _map;

    // The enemy a dark orb would hit: the weakest one. Found anew for every question
    private int _target;
    private float _targetLife, _targetBlock, _mostLifeLost;
    private bool _targetIntangible, _targetBuffer, _targetSlippery;

    // What the acting player carries, as far as shop, card reward and campfire are concerned
    private bool _mawBankWorks, _paelsWingReady, _hasGoldCables, _campfireGivesMore, _foulPotionReady;

    internal TacticalMech(NetFile f, Func<string, string, int> id)
    {
        _powerTags = f.F("mech.power.tags", Powers, PowerTags).ToArray();
        _eventTags = f.F("mech.event.tags", Events, EventTags).ToArray();
        _firstEvent = f.Int("mech.event_offset");
        _map = new MapWalk(id);

        int Power(string name) => Facts.Named(id, "power", name + "_POWER");
        int Relic(string name) => Facts.Named(id, "relic", name);
        (_intangible, _buffer, _slippery) = (Power("INTANGIBLE"), Power("BUFFER"), Power("SLIPPERY"));
        (_hardToKill, _hardenedShell) = (Power("HARD_TO_KILL"), Power("HARDENED_SHELL"));
        (_mawBank, _paelsWing, _goldCables) = (Relic("MAW_BANK"), Relic("PAELS_WING"), Relic("GOLD_PLATED_CABLES"));
        (_regalPillow, _stoneHumidifier, _dreamCatcher, _tinyMailbox) = (Relic("REGAL_PILLOW"), Relic("STONE_HUMIDIFIER"), Relic("DREAM_CATCHER"), Relic("TINY_MAILBOX"));
        (_foulPotion, _shiv) = (Facts.Named(id, "potion", "FOUL_POTION"), Facts.Named(id, "card", "SHIV"));

        // Sums 99 to 121: is there a power of this name, or with this tag, in this state? The order is that of the network
        const int NoTag = -1;
        (int Power, int Tag, When When)[] sums =
        {
            (_intangible, NoTag, When.OnMe), (_buffer, NoTag, When.OnMe), (_buffer, NoTag, When.LastOnMe), (Power("ARTIFACT"), NoTag, When.OnMe),
            (0, ReplaysCards, When.OnMe), (0, FreeCards, When.OnMe), (0, LimitsCards, When.OnMe), (0, KeepsBlock, When.OnMe),
            (Power("CORRUPTION"), NoTag, When.OnMe), (0, EveryFewCards, When.LastOnMe),
            (Power("WEAK"), NoTag, When.LastOnMe), (Power("VULNERABLE"), NoTag, When.LastOnMe), (Power("FRAIL"), NoTag, When.LastOnMe),
            (0, WithExhaust, When.OnMe), (0, WithOrbs, When.OnMe),
            (_intangible, NoTag, When.OnEnemy), (_hardenedShell, NoTag, When.UsedUpOnEnemy), (Power("ARTIFACT"), NoTag, When.OnEnemy),
            (0, HurtsAttackers, When.OnEnemy), (Power("IMPALED"), NoTag, When.LastOnEnemy), (0, CountsDown, When.LastOnEnemy),
            (0, ComesBack, When.OnEnemy), (Power("VULNERABLE"), NoTag, When.LastOnEnemy),
        };
        _when = new When[sums.Length];
        _asked = new bool[Powers * sums.Length];
        for (int k = 0; k < sums.Length; k++)
        {
            _when[k] = sums[k].When;
            for (int power = 0; power < Powers; power++)
            {
                _asked[power * sums.Length + k] = sums[k].Tag == NoTag ? power == sums[k].Power : _powerTags[power * PowerTags + sums[k].Tag] > 0.5f;
            }
        }
    }

    internal void Fill(RowEncoder q, Facts a, Sheet s)
    {
        FindTarget(q, a);
        ReadPowers(q, a, s);
        ReadEnemyPoison(q, a, s);
        ReadForecasts(q, a, s);
        ReadMap(q, s);
        ReadBag(q, a);
        ReadOptions(q, a, s);
        AddOthers(q, a, s);
    }

    /// <summary>A dark orb hits the enemy with the least life; of several the first in the order of the rows, as the game does it.</summary>
    private void FindTarget(RowEncoder q, Facts a)
    {
        (_target, _targetLife, _targetBlock, _mostLifeLost) = (-1, 0f, 0f, float.PositiveInfinity);
        (_targetIntangible, _targetBuffer, _targetSlippery) = (false, false, false);
        for (int i = 0; i < q.Tokens; i++)
        {
            if (a.Role(i) != 2)
            {
                continue;
            }
            ReadOnlySpan<short> r = Row(q, i);
            int life = r[Slot.CreatureHp];
            if (r[Slot.CreatureHittable] == 1 && life > 0 && (_target < 0 || life < _targetLife))
            {
                (_target, _targetLife, _targetBlock) = (i, life, Math.Max((int)r[Slot.CreatureBlock], 0));
            }
        }
    }

    private void ReadPowers(RowEncoder q, Facts a, Sheet s)
    {
        for (int i = q.Tokens; i < q.Tokens + q.Kids; i++)
        {
            int owner = q.Types[i] == Kind.Power ? a.Owner(i) : -1;
            if (owner < 0)
            {
                continue;
            }
            ReadOnlySpan<short> r = Row(q, i);
            int id = r[Slot.PowerId], amount = r[Slot.PowerAmount], power = Math.Clamp(id, 0, Powers - 1);
            bool onMe = a.Role(owner) == 1, onEnemy = a.Role(owner) == 2;
            s.Set(i, PowerAt, _powerTags.AsSpan(power * PowerTags, PowerTags));
            s.Set(i, AmountIsZero, amount == 0);
            s.Set(i, AmountIsOne, amount == 1);
            s.Set(i, AmountIsTwo, amount == 2);
            s.Set(i, AmountIsNegative, amount < 0);
            s.Set(i, PowerOnMe, onMe);
            s.Set(i, PowerOnEnemy, onEnemy);
            s.Set(i, AmountAt + Math.Clamp(amount, LowestAmount - 1, HighestAmount + 1) - (LowestAmount - 1), 1f);
            for (int k = 0; k < _when.Length; k++)
            {
                if (_asked[power * _when.Length + k] && Fits(_when[k], onMe, onEnemy, amount))
                {
                    s.Sum[FirstSum + k] = 1f;
                }
            }
            if (owner == _target)
            {
                ReadPowerOfTarget(id, amount);
            }
        }
    }

    private static bool Fits(When when, bool onMe, bool onEnemy, int amount) => when switch
    {
        When.OnMe => onMe,
        When.LastOnMe => onMe && amount == 1,
        When.OnEnemy => onEnemy,
        When.LastOnEnemy => onEnemy && amount == 1,
        _ => onEnemy && amount <= 0,
    };

    /// <summary>Powers that keep the weakest enemy from losing the full damage of the orb.</summary>
    private void ReadPowerOfTarget(int id, int amount)
    {
        if (amount > 0)
        {
            _targetIntangible |= id == _intangible;
            _targetBuffer |= id == _buffer;
            _targetSlippery |= id == _slippery;
        }
        // A hardened shell with amount 0 lets nothing through any more this turn
        if ((id == _hardToKill && amount > 0) || (id == _hardenedShell && amount >= 0))
        {
            _mostLifeLost = Math.Min(_mostLifeLost, amount);
        }
    }

    private static void ReadEnemyPoison(RowEncoder q, Facts a, Sheet s)
    {
        float poison = 0f;
        for (int i = 0; i < q.Tokens; i++)
        {
            if (a.Role(i) == 2)
            {
                poison += Math.Max((int)Row(q, i)[Slot.CreaturePoisonNext], 0);
            }
        }
        s.Sum[PoisonSum] = Log(poison);
    }

    /// <summary>An intent shows the damage of one hit; what counts is all hits together, times the chance that this move comes.</summary>
    private static void ReadForecasts(RowEncoder q, Facts a, Sheet s)
    {
        float expectedNext = 0f, worstNext = 0f, expectedAfter = 0f;
        int severalHitsNext = 0;
        for (int i = q.Tokens; i < q.Tokens + q.Kids; i++)
        {
            if (q.Types[i] != Kind.Forecast || a.Owner(i) < 0)
            {
                continue;
            }
            ReadOnlySpan<short> r = Row(q, i);
            int damage = r[Slot.ForecastDamage], hits = r[Slot.ForecastHits], ahead = r[Slot.ForecastAhead];
            bool attack = damage >= 0, several = attack && hits > 1;
            float full = attack ? damage * (float)Math.Max(hits, 1) : 0f;
            float chance = Math.Clamp((int)r[Slot.ForecastChance], 0, 10000) * 0.0001f, expected = full * chance;
            s.Set(i, ExpectedDamage, Log(expected));
            s.Set(i, FullDamage, Log(full));
            s.Set(i, Chance, chance);
            s.Set(i, SeveralHits, several);
            s.Set(i, NextTurn, ahead == 1);
            s.Set(i, TurnAfter, ahead == 2);
            s.Set(i, ExpectedIsHigh, expected >= 15f);
            s.Set(i, FullIsHigh, full >= 25f);
            if (ahead == 1)
            {
                expectedNext += expected;
                worstNext = Math.Max(worstNext, full);
                severalHitsNext += several ? 1 : 0;
            }
            else if (ahead == 2)
            {
                expectedAfter += expected;
            }
        }
        float life = Math.Max(a.Hp, 0f);
        Span<float> sum = s.Sum.AsSpan(ForecastSums);
        sum[0] = Log(expectedNext);
        sum[1] = Log(worstNext);
        sum[2] = Log(expectedAfter);
        sum[3] = Is(life > 0f && expectedNext >= life);
        sum[4] = Is(life > 0f && expectedNext >= 0.5f * life);
        sum[5] = Math.Min(severalHitsNext, 4) * 0.25f;
    }

    private void ReadMap(RowEncoder q, Sheet s)
    {
        _map.Run(q);
        for (int i = 0; _map.Any && i < q.Tokens; i++)
        {
            if (q.Types[i] != Kind.MapNode)
            {
                continue;
            }
            ReadOnlySpan<float> way = _map.Node(i);
            float mostElites = Math.Min(way[Way.MostElites] * 0.25f, 2f), mostCampfires = Math.Min(way[Way.MostCampfires] * 0.25f, 2f);
            bool questAhead = way[Way.ToQuest] < MapWalk.Far, flight = _map.NeedsFlight(i);
            s.Set(i, PlaceAt, mostElites);
            s.Set(i, PlaceAt + 1, Math.Min(way[Way.FewestElites] * 0.25f, 2f));
            s.Set(i, PlaceAt + 2, mostCampfires);
            s.Set(i, PlaceAt + 3, Math.Min(way[Way.MostShops] * 0.25f, 2f));
            s.Set(i, PlaceAt + 4, Math.Min(way[Way.MostUnknown] * 0.15f, 2f));
            s.Set(i, PlaceAt + 5, Math.Min(way[Way.MostQuests] * 0.5f, 2f));
            s.Set(i, PlaceAt + 6, Math.Min(way[Way.MostFights] * 0.1f, 2f));
            s.Set(i, PlaceAt + 7, Steps(way[Way.ToElite]));
            s.Set(i, PlaceAt + 8, way[Way.ToElite] < MapWalk.Far);
            s.Set(i, PlaceAt + 9, Steps(way[Way.ToCampfire]));
            s.Set(i, PlaceAt + 10, way[Way.ToCampfire] < MapWalk.Far);
            s.Set(i, PlaceAt + 11, Steps(way[Way.ToShop])); // for shops no column says whether there is one at all: "none" reads like "here"
            s.Set(i, PlaceAt + 12, Steps(way[Way.ToQuest]));
            s.Set(i, PlaceAt + 13, questAhead);
            s.Set(i, PlaceAt + 14, way[Way.CampfireFirst]);
            s.Set(i, PlaceAt + 15, flight);
            if (_map.Reachable(i))
            {
                Span<float> sum = s.Sum.AsSpan(MapSums);
                sum[0] = Math.Max(sum[0], mostElites);
                sum[1] = Math.Max(sum[1], mostCampfires);
                sum[2] = Math.Max(sum[2], Is(questAhead));
                sum[3] = Math.Max(sum[3], Is(flight));
            }
        }
    }

    private static float Steps(float steps) => steps < MapWalk.Far ? steps * 0.1f : 0f;

    /// <summary>Relics and potions of the acting player that change what a shop, a card reward or a campfire is worth.</summary>
    private void ReadBag(RowEncoder q, Facts a)
    {
        (_mawBankWorks, _paelsWingReady, _hasGoldCables, _campfireGivesMore, _foulPotionReady) = (false, false, false, false, false);
        for (int i = 0; i < q.Tokens; i++)
        {
            ReadOnlySpan<short> r = Row(q, i);
            if (a.OwnRelic(i))
            {
                int relic = r[Slot.RelicId];
                _mawBankWorks |= relic == _mawBank;
                _paelsWingReady |= relic == _paelsWing && r[Slot.RelicCounter] == 1;
                _hasGoldCables |= relic == _goldCables;
                _campfireGivesMore |= relic == _regalPillow || relic == _stoneHumidifier || relic == _dreamCatcher || relic == _tinyMailbox;
            }
            else if (a.UsablePotion(i))
            {
                _foulPotionReady |= r[Slot.PotionId] == _foulPotion; // the merchant pays for it
            }
        }
    }

    private void ReadOptions(RowEncoder q, Facts a, Sheet s)
    {
        float gold = Math.Max(a.Gold, 0f);
        for (int i = 0; i < q.Tokens; i++)
        {
            if (q.Types[i] != Kind.Option)
            {
                continue;
            }
            ReadOnlySpan<short> r = Row(q, i);
            if (r[Slot.OptionKind] == EventOption)
            {
                int option = Math.Clamp(r[Slot.OptionKey] - _firstEvent, 0, Events - 1);
                s.Set(i, EventAt, _eventTags.AsSpan(option * EventTags, EventTags));
            }
            else if (r[Slot.OptionKind] == ShopOption && r[Slot.OptionPrice] >= 0)
            {
                float price = r[Slot.OptionPrice], left = Math.Max(gold - price, 0f);
                bool canPay = gold >= price && (r[Slot.OptionFlags] & StockedFlag) != 0;
                s.Set(i, ShopEntry, true);
                s.Set(i, CanPay, canPay);
                s.Set(i, GoldLeft, canPay ? Log(left) : 0f);
                s.Set(i, ShareOfGold, Math.Min(price / Math.Max(gold, 1f), 2f));
                s.Set(i, CanStillRemoveCard, canPay && left >= PriceOfRemoval);
                s.Set(i, OnSale, (r[Slot.OptionFlags] & OnSaleFlag) != 0);
                s.Set(i, MawBankWorks, _mawBankWorks); // it breaks as soon as something is bought
                s.Set(i, FoulPotionReady, _foulPotionReady);
            }
        }
    }

    /// <summary>The last 14 sums: orbs, cards in hand, block, and relics that matter on this screen.</summary>
    private void AddOthers(RowEncoder q, Facts a, Sheet s)
    {
        ReadOnlySpan<float> orbs = a.Orbs;
        float known = 0f, sorts = 0f; // orbs of the five known sorts; how many different ones
        for (int sort = OrbSum.Frost; sort <= OrbSum.Glass; sort++)
        {
            known += orbs[sort];
            sorts += Is(orbs[sort] > 0f);
        }
        bool full = a.OrbSlots > 0f && known >= a.OrbSlots; // the next orb pushes the front one out

        bool sly = false;
        int shivs = 0, screen = 0;
        for (int i = 0; i < q.Tokens; i++)
        {
            ReadOnlySpan<short> r = Row(q, i);
            if (a.InHand(i))
            {
                sly |= (r[Slot.CardKeywords] & SlyKeyword) != 0;
                shivs += r[Slot.CardId] == _shiv ? 1 : 0;
            }
            else if (q.Types[i] == Kind.Global)
            {
                screen = r[Slot.GlobalKind];
            }
        }
        int helpsHere = screen switch
        {
            Shop => (_mawBankWorks ? 1 : 0) + (_foulPotionReady ? 1 : 0),
            CardReward => _paelsWingReady ? 1 : 0,
            Rest => _campfireGivesMore ? 1 : 0,
            _ => 0,
        };

        Span<float> sum = s.Sum.AsSpan(OtherSums);
        sum[0] = Log(orbs[OrbSum.GlassPassive]);
        sum[1] = Math.Min(orbs[OrbSum.FrontGlass], 1f);
        sum[2] = Is(DarkOrbKills(orbs[OrbSum.FrontDarkEvoke]));
        sum[3] = Log(orbs[OrbSum.LastEvoke]);
        sum[4] = sorts * 0.2f;
        sum[5] = full ? Log(orbs[OrbSum.FrontFrostEvoke]) : 0f;
        sum[6] = Is(full && orbs[OrbSum.FrontPlasma] > 0f);
        sum[7] = Is(_hasGoldCables);
        sum[8] = Is(sly);
        sum[9] = Is(a.Draw == 0f);
        sum[10] = Math.Min(shivs, 10) * 0.1f;
        sum[11] = Log(Math.Max(a.Block, 0f));
        sum[12] = Log(Math.Max(a.Exhausted, 0f));
        sum[13] = helpsHere;
    }

    /// <summary>Would evoking the front orb, a dark one, kill the weakest enemy? In the order in which the game takes the damage down.</summary>
    private bool DarkOrbKills(float damage)
    {
        if (_target < 0 || damage <= 0f)
        {
            return false;
        }
        float lost = Math.Max((_targetIntangible ? 1f : damage) - _targetBlock, 0f);
        lost = Math.Min(lost, _mostLifeLost);
        if (_targetSlippery)
        {
            lost = Math.Min(lost, 1f);
        }
        return !_targetBuffer && lost >= _targetLife;
    }

    private static ReadOnlySpan<short> Row(RowEncoder q, int row) => q.Raw.AsSpan(row * RowEncoder.Width, RowEncoder.Width);

    /// <summary>Numbers grow like a logarithm, so that 200 damage does not drown everything else. Nothing here is below 0.</summary>
    private static float Log(float v) => (float)Math.Log(1.0 + v);

    private static float Is(bool yes) => yes ? 1f : 0f;
}
